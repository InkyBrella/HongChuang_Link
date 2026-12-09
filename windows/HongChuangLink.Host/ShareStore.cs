using System.Buffers;
using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace HongChuangLink.Host;

public sealed record ShareOffer(string OfferId, string FileName, long Size, string Sha256, int ChunkSize,
    IReadOnlyList<string>? ChunkSha256 = null);

public sealed record ShareStatus(string State, string? OfferId = null, string? FileName = null,
    long? Size = null, string? Sha256 = null, int? ChunkSize = null)
{
    public static ShareStatus None { get; } = new("none");

    public static ShareStatus Active(ShareOffer offer) =>
        new("active", offer.OfferId, offer.FileName, offer.Size, offer.Sha256, offer.ChunkSize);
}

public sealed class ShareException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

/// <summary>
/// A rented buffer plus its valid length. Disposing returns the buffer to the shared pool so callers can
/// stream chunks without copying while reusing allocations across requests.
/// </summary>
public readonly struct PooledChunk : IDisposable
{
    public PooledChunk(byte[] buffer, int length)
    {
        Buffer = buffer;
        Length = length;
    }

    public byte[] Buffer { get; }
    public int Length { get; }

    public ReadOnlyMemory<byte> Memory => Buffer.AsMemory(0, Length);

    public void Dispose()
    {
        if (Buffer is { Length: > 0 })
        {
            ArrayPool<byte>.Shared.Return(Buffer);
        }
    }
}

public sealed class ShareStore : IDisposable
{
    public const int ChunkSize = 1024 * 1024;
    public const long MaxFileSize = 8L * 1024 * 1024 * 1024;

    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly object _stateGate = new();
    private readonly HashSet<string> _retiredOfferIds = new(StringComparer.Ordinal);
    private ShareEntry? _active;
    private bool _disposed;

    /// <summary>
    /// Raised after a publish or cancel operation. Receives the resulting public status.
    /// </summary>
    public event Action<ShareStatus>? Changed;

    public ShareStatus GetStatus()
    {
        lock (_stateGate)
        {
            if (_active is null)
            {
                return ShareStatus.None;
            }

            if (!SourceMatches(_active))
            {
                RetireLocked(_active);
                return ShareStatus.None;
            }

            return ShareStatus.Active(_active.Offer);
        }
    }

    public IReadOnlyList<ShareOffer> GetOffers()
    {
        lock (_stateGate)
        {
            if (_active is null)
            {
                return [];
            }

            if (!SourceMatches(_active))
            {
                RetireLocked(_active);
                return [];
            }

            // The list summary stays compact: the full per-chunk manifest is only returned for a single offer.
            return [_active.Offer];
        }
    }

    public ShareOffer GetOffer(string? offerId)
    {
        lock (_stateGate)
        {
            var active = GetActiveLocked(offerId);
            return active.DetailedOffer;
        }
    }

    public async Task<ShareStatus> PublishAsync(string selectedFilePath,
        CancellationToken cancellationToken = default)
    {
        var staged = await PrepareAsync(selectedFilePath, cancellationToken);
        await _operations.WaitAsync(cancellationToken);
        ShareStatus result;
        try
        {
            lock (_stateGate)
            {
                ThrowIfDisposed();
                if (_active is { } previous)
                {
                    RetireLocked(previous);
                }

                _active = staged;
                result = ShareStatus.Active(staged.Offer);
            }
        }
        finally
        {
            _operations.Release();
        }

        NotifyChanged(result);
        return result;
    }

    public async Task<ShareStatus> CancelAsync(CancellationToken cancellationToken = default)
    {
        await _operations.WaitAsync(cancellationToken);
        ShareStatus result;
        try
        {
            lock (_stateGate)
            {
                if (_active is { } active)
                {
                    RetireLocked(active);
                }

                result = ShareStatus.None;
            }
        }
        finally
        {
            _operations.Release();
        }

        NotifyChanged(result);
        return result;
    }

    private void NotifyChanged(ShareStatus status)
    {
        try
        {
            Changed?.Invoke(status);
        }
        catch (Exception)
        {
            // Observers must not break share bookkeeping.
        }
    }

    public async Task<byte[]> ReadChunkAsync(string? offerId, string offsetText,
        CancellationToken cancellationToken = default)
    {
        using var pooled = await ReadChunkPooledAsync(offerId, offsetText, cancellationToken);
        return pooled.Memory.ToArray();
    }

    public async Task<PooledChunk> ReadChunkPooledAsync(string? offerId, string offsetText,
        CancellationToken cancellationToken = default)
    {
        // Chunk reads are lock-free: each reader holds a lease on the entry so the shared file handle stays
        // valid until every in-flight reader is done, even if the offer is retired midway.
        ShareEntry entry;
        lock (_stateGate)
        {
            entry = GetActiveLocked(offerId);
            if (!entry.TryAcquireReader())
            {
                throw OfferGone();
            }
        }

        byte[]? rented = null;
        var handedOff = false;
        try
        {
            if (!long.TryParse(offsetText, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
            {
                throw new ShareException(400, "invalid_offset", "The chunk offset is invalid.");
            }

            if (offset < 0 || offset >= entry.Offer.Size || offset % entry.Offer.ChunkSize != 0)
            {
                throw new ShareException(416, "invalid_offset", "The chunk offset is outside the file.");
            }

            if (!SourceMatches(entry))
            {
                Retire(entry);
                throw OfferGone();
            }

            var length = checked((int)Math.Min(entry.Offer.ChunkSize, entry.Offer.Size - offset));
            if (length == 0)
            {
                handedOff = true;
                return new PooledChunk(Array.Empty<byte>(), 0);
            }

            var buffer = ArrayPool<byte>.Shared.Rent(length);
            rented = buffer;

            var totalRead = 0;
            var handle = entry.Handle;
            while (totalRead < length)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(totalRead, length - totalRead),
                    offset + totalRead, cancellationToken);
                if (read == 0)
                {
                    Retire(entry);
                    throw OfferGone();
                }

                totalRead += read;
            }

            var digestIndex = checked((int)(offset / entry.Offer.ChunkSize));
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(buffer.AsSpan(0, length)),
                    entry.ChunkDigests[digestIndex]) ||
                !SourceMatches(entry) || !IsActive(entry))
            {
                Retire(entry);
                throw OfferGone();
            }

            handedOff = true;
            return new PooledChunk(buffer, length);
        }
        catch (ShareException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
            Retire(entry);
            throw OfferGone();
        }
        finally
        {
            if (!handedOff && rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            entry.ReleaseReader();
        }
    }

    public void Dispose()
    {
        _operations.Wait();
        try
        {
            lock (_stateGate)
            {
                _disposed = true;
                if (_active is { } active)
                {
                    RetireLocked(active);
                }
            }
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task<ShareEntry> PrepareAsync(string selectedFilePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(selectedFilePath))
        {
            throw InvalidFile();
        }

        try
        {
            var info = new FileInfo(selectedFilePath);
            info.Refresh();
            if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0)
            {
                throw InvalidFile();
            }

            var fileName = info.Name;
            if (!IsValidFileName(fileName))
            {
                throw InvalidFile();
            }

            var size = info.Length;
            if (size < 0)
            {
                throw InvalidFile();
            }

            if (size > MaxFileSize)
            {
                throw new ShareException(413, "file_too_large", "The selected file exceeds 8 GiB.");
            }

            var lastWriteTimeUtc = info.LastWriteTimeUtc;
            await using var stream = new FileStream(selectedFilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, ChunkSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != size)
            {
                throw InvalidFile();
            }

            using var wholeFileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var digests = new List<byte[]>();
            var digestHex = new List<string>();
            var buffer = new byte[ChunkSize];
            long offset = 0;
            while (offset < size)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = checked((int)Math.Min(ChunkSize, size - offset));
                var block = buffer.AsMemory(0, length);
                await stream.ReadExactlyAsync(block, cancellationToken);
                wholeFileHash.AppendData(buffer, 0, length);
                var digest = SHA256.HashData(block.Span);
                digests.Add(digest);
                digestHex.Add(Convert.ToHexStringLower(digest));
                offset += length;
            }

            if (stream.Length != size || stream.ReadByte() != -1)
            {
                throw InvalidFile();
            }

            info.Refresh();
            if (!info.Exists || info.Length != size || info.LastWriteTimeUtc != lastWriteTimeUtc)
            {
                throw InvalidFile();
            }

            var offer = new ShareOffer(NewOfferId(), fileName, size,
                Convert.ToHexStringLower(wholeFileHash.GetHashAndReset()), ChunkSize);
            var detailed = offer with { ChunkSha256 = digestHex.ToArray() };
            var fullPath = Path.GetFullPath(selectedFilePath);
            var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess);
            try
            {
                return new ShareEntry(offer, detailed, fullPath, lastWriteTimeUtc, digests.ToArray(),
                    digestHex.ToArray(), handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        catch (ShareException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
            throw InvalidFile();
        }
    }

    private ShareEntry GetActiveLocked(string? offerId)
    {
        if (_active is { } active && active.Offer.OfferId == offerId)
        {
            if (SourceMatches(active))
            {
                return active;
            }

            RetireLocked(active);
            throw OfferGone();
        }

        if (offerId is not null && _retiredOfferIds.Contains(offerId))
        {
            throw OfferGone();
        }

        throw new ShareException(404, "offer_not_found", "The offer was not found.");
    }

    private static bool SourceMatches(ShareEntry entry)
    {
        try
        {
            var info = new FileInfo(entry.SourcePath);
            info.Refresh();
            return info.Exists && (info.Attributes & FileAttributes.Directory) == 0 &&
                info.Length == entry.Offer.Size && info.LastWriteTimeUtc == entry.LastWriteTimeUtc;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
            return false;
        }
    }

    private bool IsActive(ShareEntry entry)
    {
        lock (_stateGate)
        {
            return ReferenceEquals(_active, entry) && !_disposed;
        }
    }

    private void Retire(ShareEntry entry)
    {
        lock (_stateGate)
        {
            RetireLocked(entry);
        }
    }

    private void RetireLocked(ShareEntry entry)
    {
        _retiredOfferIds.Add(entry.Offer.OfferId);
        if (ReferenceEquals(_active, entry))
        {
            _active = null;
        }

        // The handle is released only once it is retired and no reader lease remains.
        entry.RetireHandle();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ShareException(410, "offer_gone", "The share session has ended.");
        }
    }

    private static bool IsValidFileName(string fileName) => fileName.Length is > 0 and <= 1020 &&
        fileName is not "." and not ".." && !fileName.Any(character => character is '/' or '\\' || char.IsControl(character));

    private static string NewOfferId() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static ShareException InvalidFile() =>
        new(400, "invalid_file", "The selected file is missing, unreadable, or changed.");

    private static ShareException OfferGone() =>
        new(410, "offer_gone", "The offer is no longer available.");

    private sealed class ShareEntry : IDisposable
    {
        private readonly object _handleGate = new();
        private SafeFileHandle? _handle;
        private int _readers;
        private bool _retired;

        public ShareEntry(ShareOffer offer, ShareOffer detailedOffer, string sourcePath,
            DateTime lastWriteTimeUtc, byte[][] chunkDigests, string[] chunkDigestHex, SafeFileHandle handle)
        {
            Offer = offer;
            DetailedOffer = detailedOffer;
            SourcePath = sourcePath;
            LastWriteTimeUtc = lastWriteTimeUtc;
            ChunkDigests = chunkDigests;
            ChunkDigestHex = chunkDigestHex;
            _handle = handle;
        }

        public ShareOffer Offer { get; }
        public ShareOffer DetailedOffer { get; }
        public string SourcePath { get; }
        public DateTime LastWriteTimeUtc { get; }
        public byte[][] ChunkDigests { get; }
        public string[] ChunkDigestHex { get; }

        public SafeFileHandle Handle
        {
            get
            {
                lock (_handleGate)
                {
                    return _handle ?? throw OfferGone();
                }
            }
        }

        public bool TryAcquireReader()
        {
            lock (_handleGate)
            {
                if (_retired)
                {
                    return false;
                }

                _readers++;
                return true;
            }
        }

        public void ReleaseReader()
        {
            SafeFileHandle? dispose = null;
            lock (_handleGate)
            {
                _readers--;
                if (_retired && _readers == 0)
                {
                    dispose = _handle;
                    _handle = null;
                }
            }

            dispose?.Dispose();
        }

        public void RetireHandle()
        {
            SafeFileHandle? dispose = null;
            lock (_handleGate)
            {
                if (_retired)
                {
                    return;
                }

                _retired = true;
                if (_readers == 0)
                {
                    dispose = _handle;
                    _handle = null;
                }
            }

            dispose?.Dispose();
        }

        public void Dispose() => RetireHandle();
    }
}
