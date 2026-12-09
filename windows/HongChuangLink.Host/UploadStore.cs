using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace HongChuangLink.Host;

public sealed record UploadStatus(string UploadId, string State, long CommittedOffset, int ChunkSize, string? FileName);

public sealed class UploadException : Exception
{
    public UploadException(int statusCode, string code, string? message = null) : base(message ?? code)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}

public sealed class UploadStore : IDisposable
{
    public const int ChunkUnit = 1024 * 1024;
    public const long MaximumSize = 8L * 1024 * 1024 * 1024;

    private const string Receiving = "receiving";
    private const string Completed = "completed";
    private const string Cancelled = "cancelled";
    private const string Failed = "failed";
    private const string MetaFile = "meta.json";
    private const string DataFile = "data.part";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly string _root;
    private readonly string _uploads;
    private readonly string _inbox;
    private readonly int _commitIntervalChunks;
    private readonly Action<string>? _faultHook;
    private readonly Func<long, IOException?>? _writeFaultInjector;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, UploadRecord> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _byRequestId = new(StringComparer.Ordinal);
    private bool _disposed;

    public UploadStore(string root, string? inbox = null, int commitIntervalChunks = 1,
        Action<string>? faultHook = null, Func<long, IOException?>? writeFaultInjector = null)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("A storage root is required.", nameof(root));
        }

        _root = Path.GetFullPath(root);
        _uploads = Path.Combine(_root, "uploads");
        _inbox = inbox is null ? Path.Combine(_root, "inbox") : Path.GetFullPath(inbox);
        _commitIntervalChunks = Math.Clamp(commitIntervalChunks, 1, 64);
        _faultHook = faultHook;
        _writeFaultInjector = writeFaultInjector;
        Directory.CreateDirectory(_uploads);
        Directory.CreateDirectory(_inbox);
        Recover();
    }

    public async Task<(UploadStatus Status, bool Created)> CreateAsync(string? requestId, string? fileName,
        long? size, string? sha256, CancellationToken cancellationToken)
    {
        if (!IsIdentifier(requestId))
        {
            throw new UploadException(400, "invalid_request_id");
        }

        if (!IsSafeFileName(fileName))
        {
            throw new UploadException(400, "invalid_filename");
        }

        if (size is null || size < 0 || size > MaximumSize)
        {
            throw new UploadException(400, "invalid_size");
        }

        if (!IsSha256(sha256))
        {
            throw new UploadException(400, "invalid_sha256");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_byRequestId.TryGetValue(requestId!, out var existingId) &&
                _byId.TryGetValue(existingId, out var existing))
            {
                if (existing.FileName != fileName || existing.Size != size.Value || existing.Sha256 != sha256)
                {
                    throw new UploadException(409, "upload_request_conflict");
                }

                return (ToStatus(existing), false);
            }

            if (_byId.Values.Any(record => record.State == Receiving))
            {
                throw new UploadException(409, "upload_in_progress");
            }

            EnsureStorage(size.Value);
            var uploadId = NewIdentifier();
            var record = new UploadRecord
            {
                UploadId = uploadId,
                RequestId = requestId!,
                FileName = fileName!,
                Size = size.Value,
                Sha256 = sha256!,
                ChunkSize = ChooseChunkSize(size.Value),
                State = Receiving,
                CommittedOffset = 0
            };
            var directory = UploadDirectory(uploadId);
            Directory.CreateDirectory(directory);
            await using (var data = new FileStream(Path.Combine(directory, DataFile), FileMode.Create,
                FileAccess.Write, FileShare.None))
            {
                data.Flush(true);
            }

            record.RunningHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            Persist(record);
            _byId[uploadId] = record;
            _byRequestId[record.RequestId] = uploadId;
            return (ToStatus(record), true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UploadStatus> GetAsync(string? uploadId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return ToStatus(Find(uploadId));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UploadStatus> PutChunkAsync(string? uploadId, long offset, long? contentLength,
        Stream body, CancellationToken cancellationToken)
    {
        long expected;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var record = Find(uploadId);
            if (record.State != Receiving)
            {
                throw new UploadException(409, "upload_state_conflict");
            }

            expected = Math.Min((long)record.ChunkSize, record.Size - record.CommittedOffset);
            if (offset < 0 || offset > record.Size || offset != record.CommittedOffset)
            {
                throw new UploadException(409, "offset_conflict");
            }

            if (contentLength != expected)
            {
                throw new UploadException(409, "offset_conflict");
            }

            if (expected > int.MaxValue)
            {
                throw new UploadException(409, "offset_conflict");
            }
        }
        finally
        {
            _gate.Release();
        }

        var expectedLen = (int)expected;
        var rented = ArrayPool<byte>.Shared.Rent(expectedLen);
        try
        {
            var total = 0;
            while (total < expectedLen)
            {
                var read = await body.ReadAsync(rented.AsMemory(total, expectedLen - total), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            var extraRead = 1;
            if (total == expectedLen)
            {
                var extra = new byte[1];
                extraRead = await body.ReadAsync(extra.AsMemory(0, 1), cancellationToken);
            }

            if (total != expectedLen || extraRead != 0)
            {
                throw new UploadException(409, "offset_conflict");
            }

            await _gate.WaitAsync(cancellationToken);
            try
            {
                var record = Find(uploadId);
                if (record.State != Receiving)
                {
                    throw new UploadException(409, "upload_state_conflict");
                }

                if (record.CommittedOffset != offset)
                {
                    throw new UploadException(409, "offset_conflict");
                }

                var dataPath = Path.Combine(UploadDirectory(record.UploadId), DataFile);
                try
                {
                    if (record.RunningHash is null)
                    {
                        record.ActiveStream?.Dispose();
                        record.ActiveStream = null;
                        await PrimeHashAsync(record, dataPath, offset, cancellationToken);
                    }

                    record.ActiveStream ??= new FileStream(dataPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                        FileShare.None, 64 * 1024, FileOptions.Asynchronous);

                    if (_writeFaultInjector?.Invoke(offset) is { } injectedIo)
                    {
                        throw injectedIo;
                    }

                    record.ActiveStream!.Seek(offset, SeekOrigin.Begin);
                    await record.ActiveStream!.WriteAsync(rented.AsMemory(0, expectedLen), cancellationToken);
                }
                catch (Exception persistError)
                {
                    CloseRuntimeResources(record);
                    if (persistError is IOException ioError)
                    {
                        throw MapIoException(ioError);
                    }

                    if (persistError is UnauthorizedAccessException)
                    {
                        throw new UploadException(500, "storage_write_failed");
                    }

                    throw;
                }

                record.RunningHash!.AppendData(rented, 0, expectedLen);

                var nextOffset = offset + expectedLen;
                var previousUnflushed = record.UnflushedChunks;
                record.CommittedOffset = nextOffset;
                record.UnflushedChunks++;

                var shouldFlush = nextOffset == record.Size || record.UnflushedChunks >= _commitIntervalChunks;
                if (shouldFlush)
                {
                    try
                    {
                        await record.ActiveStream!.FlushAsync(cancellationToken);
                        record.ActiveStream!.Flush(true);
                        _faultHook?.Invoke("after_data_flush_before_meta");
                        Persist(record);
                        record.DurableOffset = nextOffset;
                        record.UnflushedChunks = 0;
                    }
                    catch (Exception persistError)
                    {
                        record.CommittedOffset = offset;
                        record.UnflushedChunks = previousUnflushed;
                        CloseRuntimeResources(record);
                        if (persistError is IOException ioError)
                        {
                            throw MapIoException(ioError);
                        }

                        if (persistError is UnauthorizedAccessException)
                        {
                            throw new UploadException(500, "storage_write_failed");
                        }

                        throw;
                    }
                }

                return ToStatus(record);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public async Task<UploadStatus> CompleteAsync(string? uploadId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var record = Find(uploadId);
            if (record.State == Completed)
            {
                return ToStatus(record);
            }

            if (record.State == Cancelled)
            {
                throw new UploadException(409, "upload_state_conflict");
            }

            if (record.State == Failed)
            {
                return ToStatus(record);
            }

            if (record.CommittedOffset != record.Size)
            {
                throw new UploadException(409, "upload_incomplete");
            }

            if (record.ActiveStream is not null && record.UnflushedChunks > 0)
            {
                try
                {
                    record.ActiveStream.Flush(true);
                    Persist(record);
                    record.DurableOffset = record.CommittedOffset;
                    record.UnflushedChunks = 0;
                }
                catch (Exception persistError)
                {
                    CloseRuntimeResources(record);
                    if (persistError is IOException ioError)
                    {
                        throw MapIoException(ioError);
                    }

                    if (persistError is UnauthorizedAccessException)
                    {
                        throw new UploadException(500, "storage_write_failed");
                    }

                    throw;
                }
            }

            record.ActiveStream?.Dispose();
            record.ActiveStream = null;

            var dataPath = Path.Combine(UploadDirectory(record.UploadId), DataFile);
            if (!File.Exists(dataPath))
            {
                if (record.FinalName is not null && DestinationMatchesHash(record))
                {
                    record.State = Completed;
                    Persist(record);
                    CloseRuntimeResources(record);
                    return ToStatus(record);
                }

                record.State = Failed;
                Persist(record);
                CloseRuntimeResources(record);
                throw new UploadException(422, "integrity_check_failed");
            }

            string actual;
            if (record.RunningHash is not null)
            {
                actual = Convert.ToHexString(record.RunningHash.GetHashAndReset()).ToLowerInvariant();
                record.RunningHash.Dispose();
                record.RunningHash = null;
            }
            else
            {
                await using (var stream = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
                }
            }

            if (!string.Equals(actual, record.Sha256, StringComparison.Ordinal))
            {
                TryDelete(dataPath);
                record.State = Failed;
                Persist(record);
                CloseRuntimeResources(record);
                throw new UploadException(422, "integrity_check_failed");
            }

            var moved = false;
            for (var attempt = 0; attempt < 8 && !moved; attempt++)
            {
                record.FinalName ??= UniqueName(record.FileName);
                Persist(record);
                _faultHook?.Invoke("after_final_name_persist_before_move");
                var destination = Path.Combine(_inbox, record.FinalName);
                if (File.Exists(destination))
                {
                    record.FinalName = null;
                    continue;
                }

                try
                {
                    File.Move(dataPath, destination);
                    moved = true;
                    TryWriteMarkOfTheWeb(destination);
                    _faultHook?.Invoke("after_inbox_move_before_complete_persist");
                }
                catch (IOException) when (File.Exists(destination))
                {
                    record.FinalName = null;
                }
            }

            if (!moved)
            {
                throw new UploadException(500, "storage_write_failed");
            }

            record.State = Completed;
            Persist(record);
            CloseRuntimeResources(record);
            return ToStatus(record);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UploadStatus> CancelAsync(string? uploadId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var record = Find(uploadId);
            if (record.State == Completed)
            {
                throw new UploadException(409, "upload_completed");
            }

            if (record.State == Cancelled)
            {
                return ToStatus(record);
            }

            var previousState = record.State;
            record.State = Cancelled;
            try
            {
                Persist(record);
            }
            catch
            {
                record.State = previousState;
                throw;
            }

            CloseRuntimeResources(record);
            TryDelete(Path.Combine(UploadDirectory(record.UploadId), DataFile));
            return ToStatus(record);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var record in _byId.Values)
        {
            CloseRuntimeResources(record);
        }

        _gate.Dispose();
    }

    private void Recover()
    {
        foreach (var directory in Directory.EnumerateDirectories(_uploads))
        {
            var id = Path.GetFileName(directory);
            TryDelete(Path.Combine(directory, MetaFile + ".tmp"));
            if (!IsIdentifier(id))
            {
                TryDeleteDirectory(directory);
                continue;
            }

            var metaPath = Path.Combine(directory, MetaFile);
            if (!File.Exists(metaPath))
            {
                TryDeleteDirectory(directory);
                continue;
            }

            UploadRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<UploadRecord>(File.ReadAllBytes(metaPath), JsonOptions);
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                TryDeleteDirectory(directory);
                continue;
            }

            if (record is null || record.UploadId != id || !IsIdentifier(record.UploadId) ||
                !IsIdentifier(record.RequestId) || !IsSafeFileName(record.FileName) ||
                (record.FinalName is not null && !IsSafeFileName(record.FinalName)) ||
                !IsSha256(record.Sha256) || record.Size < 0 || record.Size > MaximumSize ||
                record.ChunkSize is not (ChunkUnit or 2 * ChunkUnit or 4 * ChunkUnit) ||
                record.State is not (Receiving or Completed or Cancelled or Failed))
            {
                TryDeleteDirectory(directory);
                continue;
            }

            var dataPath = Path.Combine(directory, DataFile);
            if (record.CommittedOffset < 0 || record.CommittedOffset > record.Size ||
                (record.CommittedOffset != record.Size && record.CommittedOffset % record.ChunkSize != 0))
            {
                record.State = Failed;
                record.CommittedOffset = 0;
                Persist(record);
            }
            else if (record.State == Receiving)
            {
                if (!File.Exists(dataPath))
                {
                    if (record.CommittedOffset == record.Size && record.FinalName is not null &&
                        DestinationMatchesHash(record))
                    {
                        record.State = Completed;
                    }
                    else
                    {
                        record.State = Failed;
                        record.CommittedOffset = 0;
                    }

                    Persist(record);
                }
                else
                {
                    var length = new FileInfo(dataPath).Length;
                    if (record.CommittedOffset < 0 || record.CommittedOffset > record.Size || length < record.CommittedOffset)
                    {
                        record.State = Failed;
                        record.CommittedOffset = 0;
                        Persist(record);
                    }
                    else if (length > record.CommittedOffset)
                    {
                        using var stream = new FileStream(dataPath, FileMode.Open, FileAccess.Write, FileShare.None);
                        stream.SetLength(record.CommittedOffset);
                        stream.Flush(true);
                    }
                }
            }
            else
            {
                TryDelete(dataPath);
                if (record.State != Failed && record.State != Cancelled)
                {
                    record.State = record.FinalName is not null && DestinationMatchesHash(record) ? Completed : Failed;
                    Persist(record);
                }
            }

            record.DurableOffset = record.CommittedOffset;
            record.UnflushedChunks = 0;
            _byId[record.UploadId] = record;
            _byRequestId[record.RequestId] = record.UploadId;
        }

        var extraActive = _byId.Values.Where(record => record.State == Receiving).Skip(1).ToList();
        foreach (var record in extraActive)
        {
            record.State = Failed;
            record.CommittedOffset = 0;
            Persist(record);
        }
    }

    private UploadRecord Find(string? uploadId)
    {
        if (!IsIdentifier(uploadId) || !_byId.TryGetValue(uploadId!, out var record))
        {
            throw new UploadException(404, "upload_not_found");
        }

        return record;
    }

    private UploadStatus ToStatus(UploadRecord record) =>
        new(record.UploadId, record.State, record.CommittedOffset, record.ChunkSize,
            record.State == Completed ? record.FinalName : null);

    private string UploadDirectory(string uploadId) => Path.Combine(_uploads, uploadId);

    private bool DestinationMatchesHash(UploadRecord record)
    {
        if (record.FinalName is null || !IsSafeFileName(record.FinalName))
        {
            return false;
        }

        var path = Path.Combine(_inbox, record.FinalName);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length != record.Size)
            {
                return false;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            return string.Equals(actual, record.Sha256, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void CloseRuntimeResources(UploadRecord record)
    {
        try
        {
            record.ActiveStream?.Dispose();
        }
        catch (IOException)
        {
        }

        record.ActiveStream = null;
        record.RunningHash?.Dispose();
        record.RunningHash = null;
    }

    private static async Task PrimeHashAsync(UploadRecord record, string dataPath, long offset,
        CancellationToken cancellationToken)
    {
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            if (offset > 0)
            {
                await using var stream = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var remaining = offset;
                while (remaining > 0)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                        cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    hash.AppendData(buffer, 0, read);
                    remaining -= read;
                }
            }

            record.RunningHash = hash;
        }
        catch
        {
            hash.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static UploadException MapIoException(IOException error)
    {
        var diskFull = error.HResult == 28 || (error.HResult & 0xFFFF) is 0x70 or 0x27;
        return diskFull
            ? new UploadException(507, "insufficient_storage")
            : new UploadException(500, "storage_write_failed");
    }

    private string UniqueName(string fileName)
    {
        var candidate = fileName;
        for (var index = 1; index < 10000; index++)
        {
            if (!File.Exists(Path.Combine(_inbox, candidate)))
            {
                return candidate;
            }

            var suffix = $" ({index})";
            var extension = Path.GetExtension(fileName);
            if (extension.Length + suffix.Length >= 255)
            {
                extension = string.Empty;
            }

            var stem = Path.GetFileNameWithoutExtension(fileName);
            var maximumStemLength = 255 - suffix.Length - extension.Length;
            candidate = $"{stem[..Math.Min(stem.Length, maximumStemLength)]}{suffix}{extension}";
        }

        return $"upload-{Guid.NewGuid():N}.bin";
    }

    private void Persist(UploadRecord record)
    {
        var directory = UploadDirectory(record.UploadId);
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, MetaFile + ".tmp");
        var final = Path.Combine(directory, MetaFile);
        var json = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
                   FileOptions.WriteThrough))
        {
            stream.Write(json);
            stream.Flush(true);
        }

        _faultHook?.Invoke("after_meta_tmp_before_move");
        File.Move(temporary, final, true);
    }

    private void EnsureStorage(long size)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_root) ?? _root);
            if (drive.IsReady && drive.AvailableFreeSpace < size)
            {
                throw new UploadException(507, "insufficient_storage");
            }
        }
        catch (UploadException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryWriteMarkOfTheWeb(string destinationPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var content = "[ZoneTransfer]\r\nZoneId=3\r\n"u8.ToArray();
            File.WriteAllBytes(destinationPath + ":Zone.Identifier", content);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static int ChooseChunkSize(long size) =>
        size <= 256L * ChunkUnit ? ChunkUnit : size <= 2048L * ChunkUnit ? 2 * ChunkUnit : 4 * ChunkUnit;

    private static string NewIdentifier() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool IsIdentifier(string? value)
    {
        if (value is null || value.Length != 22 || value[^1] is not ('A' or 'Q' or 'g' or 'w'))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character != '-' && character != '_')
            {
                return false;
            }
        }

        try
        {
            return Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "==").Length == 16;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsSafeFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName.Length > 255 || fileName is "." or "..")
        {
            return false;
        }

        foreach (var character in fileName)
        {
            if (character < 0x20 || character is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                return false;
            }
        }

        if (fileName[^1] is ' ' or '.')
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName).TrimEnd(' ', '.');
        return !ReservedNames.Contains(stem);
    }

    private sealed class UploadRecord
    {
        public string UploadId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string? FinalName { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public int ChunkSize { get; set; }
        public string State { get; set; } = string.Empty;
        public long CommittedOffset { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public FileStream? ActiveStream { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public IncrementalHash? RunningHash { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public long DurableOffset { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public int UnflushedChunks { get; set; }
    }
}
