using System.Security.Cryptography;
using System.Text;

namespace HongChuangLink.Host;

public sealed record PairRequestResponse(string RequestId, string Status, string? DeviceId, string? Credential,
    string ServerId, string ServerName);

public enum PairCreateOutcome
{
    Created,
    InvalidCommit,
    InvalidInstanceId,
    InvalidPublicKey,
    TooManyRequests
}

public sealed record PairCreateTicket(string RequestId, string NsHex, string PollToken);

public enum PairRevealOutcome
{
    Revealed,
    NotFound,
    Forbidden,
    InvalidState,
    CommitMismatch
}

public enum PairPollOutcome
{
    Ok,
    NotFound,
    Forbidden
}

/// <summary>
/// In-memory registry of verification-code pairing requests using a Commit-Reveal short authentication string
/// (SAS). The phone first commits to a nonce, the host answers with its own nonce, the phone reveals its nonce,
/// and both ends derive and compare the same 6-digit code. Each approved credential is claimable for a short
/// window by the holder of the poll token until acknowledged, then scrubbed. Requests arrive unauthenticated,
/// so the store bounds what one sender can hold and forgets finished requests.
/// </summary>
public sealed class PairRequestStore
{
    public const int MaxPending = 8;

    /// <summary>
    /// Pending requests allowed per source address, so one sender cannot use up every slot and fill the
    /// operator's screen with prompts.
    /// </summary>
    public const int MaxPendingPerSource = 2;

    public static TimeSpan Lifetime { get; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Window during which an approved credential remains re-readable by the holder of the poll token before it is
    /// auto-scrubbed to <see cref="StatusRedeemed"/> if no acknowledgement was received.
    /// </summary>
    public static TimeSpan ClaimWindow { get; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a request stays answerable after its expiry time, so a slow poller still learns the outcome.
    /// After that it is forgotten and polling it reports "not found".
    /// </summary>
    public static TimeSpan Retention { get; } = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, Entry> _byId = new(StringComparer.Ordinal);

    public PairRequestStore(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public (PairCreateOutcome Outcome, PairCreateTicket? Ticket) Create(string? clientName, string? platform,
        string remoteIp, string? clientInstanceId, string? commitHex, string? clientPublicKeyBase64 = null)
    {
        lock (_gate)
        {
            PruneLocked();

            var instanceId = clientInstanceId?.Trim();
            if (string.IsNullOrEmpty(instanceId) || instanceId.Length > 128 || instanceId.Contains('\0'))
            {
                return (PairCreateOutcome.InvalidInstanceId, null);
            }

            if (!TryParseHex32(commitHex, out var commitBytes))
            {
                return (PairCreateOutcome.InvalidCommit, null);
            }

            var publicKey = clientPublicKeyBase64 ?? string.Empty;
            if (publicKey.Length > 512 || publicKey.Contains('\0'))
            {
                return (PairCreateOutcome.InvalidCommit, null);
            }

            if (!string.IsNullOrEmpty(publicKey))
            {
                if (!DeviceSessionAuth.TryNormalizeP256Spki(publicKey, out var normalizedKey))
                {
                    return (PairCreateOutcome.InvalidPublicKey, null);
                }

                publicKey = normalizedKey;
            }

            // A phone that asks again (same source and instance) replaces its own earlier request instead of
            // stacking up prompts.
            foreach (var entry in _byId.Values)
            {
                if ((entry.Status == StatusPending || entry.Status == StatusAwaitingReveal) &&
                    string.Equals(entry.RemoteIp, remoteIp, StringComparison.Ordinal) &&
                    string.Equals(entry.ClientInstanceId, instanceId, StringComparison.Ordinal))
                {
                    entry.Status = StatusExpired;
                }
            }

            var pendingTotal = 0;
            var pendingFromSource = 0;
            foreach (var entry in _byId.Values)
            {
                if (entry.Status != StatusPending && entry.Status != StatusAwaitingReveal)
                {
                    continue;
                }

                pendingTotal++;
                if (string.Equals(entry.RemoteIp, remoteIp, StringComparison.Ordinal))
                {
                    pendingFromSource++;
                }
            }

            if (pendingTotal >= MaxPending || pendingFromSource >= MaxPendingPerSource)
            {
                return (PairCreateOutcome.TooManyRequests, null);
            }

            var requestId = NewSecret(16);
            var pollToken = NewSecret(24);
            var nsBytes = RandomNumberGenerator.GetBytes(32);
            var nsHex = Convert.ToHexString(nsBytes).ToLowerInvariant();
            _byId[requestId] = new Entry
            {
                RequestId = requestId,
                ClientName = CleanName(clientName, platform),
                Platform = NormalizePlatform(platform),
                ClientInstanceId = instanceId,
                ClientPublicKeyBase64 = publicKey,
                RemoteIp = remoteIp,
                VerificationCode = string.Empty,
                CommitBytes = commitBytes,
                NsBytes = nsBytes,
                PollToken = pollToken,
                ExpiresAtUtc = _clock.GetUtcNow() + Lifetime,
                Status = StatusAwaitingReveal
            };
            return (PairCreateOutcome.Created, new PairCreateTicket(requestId, nsHex, pollToken));
        }
    }

    /// <summary>
    /// Derives the 6-digit Short Authentication String both ends display. It binds the CA, the server's
    /// public-key pin, the client instance and public key, and the two nonces so that a man-in-the-middle
    /// cannot make the two sides agree on the same code.
    /// </summary>
    public static string ComputeSasCode(string caDerBase64, string spkiSha256Base64, string clientInstanceId,
        string clientPublicKeyBase64, ReadOnlySpan<byte> nsBytes, ReadOnlySpan<byte> npBytes)
    {
        var caHash = SHA256.HashData(Convert.FromBase64String(caDerBase64));
        var spkiBytes = Convert.FromBase64String(spkiSha256Base64);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes("hcl-sas-v1"));
        hash.AppendData(caHash);
        hash.AppendData(spkiBytes);
        hash.AppendData(Encoding.UTF8.GetBytes(clientInstanceId));
        hash.AppendData(new byte[] { 0 });
        hash.AppendData(Encoding.UTF8.GetBytes(clientPublicKeyBase64));
        hash.AppendData(new byte[] { 0 });
        hash.AppendData(nsBytes);
        hash.AppendData(npBytes);
        var digest = hash.GetHashAndReset();

        var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(digest);
        return (value % 1_000_000u).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    public PairRevealOutcome Reveal(string? requestId, string? pollToken, string? npHex, string caDerBase64,
        string spkiSha256Base64)
    {
        lock (_gate)
        {
            PruneLocked();
            if (requestId is null || !_byId.TryGetValue(requestId, out var entry))
            {
                return PairRevealOutcome.NotFound;
            }

            if (!FixedTimeEqualsUtf8(pollToken, entry.PollToken))
            {
                return PairRevealOutcome.Forbidden;
            }

            if (entry.Status != StatusAwaitingReveal)
            {
                return PairRevealOutcome.InvalidState;
            }

            if (!TryParseHex32(npHex, out var npBytes) ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(npBytes), entry.CommitBytes))
            {
                entry.Status = StatusRejected;
                return PairRevealOutcome.CommitMismatch;
            }

            entry.VerificationCode = ComputeSasCode(caDerBase64, spkiSha256Base64, entry.ClientInstanceId!,
                entry.ClientPublicKeyBase64 ?? string.Empty, entry.NsBytes, npBytes);
            entry.Status = StatusPending;
            return PairRevealOutcome.Revealed;
        }
    }

    public IReadOnlyList<PendingPairRequestInfo> GetPending()
    {
        lock (_gate)
        {
            PruneLocked();
            return _byId.Values
                .Where(entry => entry.Status == StatusPending)
                .OrderBy(entry => entry.ExpiresAtUtc)
                .Select(entry => new PendingPairRequestInfo(entry.RequestId, entry.ClientName, entry.Platform,
                    entry.RemoteIp, entry.VerificationCode, entry.ExpiresAtUtc))
                .ToArray();
        }
    }

    public bool Approve(string? requestId)
    {
        lock (_gate)
        {
            PruneLocked();
            if (requestId is null || !_byId.TryGetValue(requestId, out var entry) || entry.Status != StatusPending)
            {
                return false;
            }

            entry.Status = StatusApproved;
            return true;
        }
    }

    public bool Reject(string? requestId)
    {
        lock (_gate)
        {
            PruneLocked();
            if (requestId is null || !_byId.TryGetValue(requestId, out var entry) || entry.Status != StatusPending)
            {
                return false;
            }

            entry.Status = StatusRejected;
            return true;
        }
    }

    /// <summary>
    /// Resolves the current status for the poll-token holder. When approved and unclaimed, invokes
    /// <paramref name="issue"/> to mint the device credential once, keeps it re-readable for
    /// <see cref="ClaimWindow"/>, and returns it until the phone acknowledges.
    /// </summary>
    public (PairPollOutcome Outcome, PairRequestResponse? Response) Poll(string? requestId, string? pollToken,
        Func<(string DeviceId, string? Credential)> issue, string serverId, string serverName)
    {
        lock (_gate)
        {
            PruneLocked();
            if (requestId is null || !_byId.TryGetValue(requestId, out var entry))
            {
                return (PairPollOutcome.NotFound, null);
            }

            if (!FixedTimeEqualsUtf8(pollToken, entry.PollToken))
            {
                return (PairPollOutcome.Forbidden, null);
            }

            if (entry.Status == StatusApproved)
            {
                if (!entry.Issued)
                {
                    var issued = issue();
                    entry.Issued = true;
                    entry.Claimable = true;
                    entry.DeviceId = issued.DeviceId;
                    entry.ClaimableCredential = string.IsNullOrEmpty(issued.Credential) ? null : issued.Credential;
                    entry.ClaimExpiresAtUtc = _clock.GetUtcNow() + ClaimWindow;
                }

                if (entry.Claimable)
                {
                    return (PairPollOutcome.Ok, new PairRequestResponse(entry.RequestId, StatusApproved,
                        entry.DeviceId, entry.ClaimableCredential, serverId, serverName));
                }

                return (PairPollOutcome.Ok, new PairRequestResponse(entry.RequestId, StatusRedeemed,
                    entry.DeviceId, null, serverId, serverName));
            }

            return (PairPollOutcome.Ok, new PairRequestResponse(entry.RequestId, entry.Status, entry.DeviceId,
                null, serverId, serverName));
        }
    }

    public bool Acknowledge(string? requestId, string? pollToken)
    {
        lock (_gate)
        {
            PruneLocked();
            if (requestId is null || !_byId.TryGetValue(requestId, out var entry))
            {
                return false;
            }

            if (!FixedTimeEqualsUtf8(pollToken, entry.PollToken))
            {
                return false;
            }

            if (entry.Issued)
            {
                entry.Claimable = false;
                entry.ClaimableCredential = null;
                entry.Status = StatusRedeemed;
                return true;
            }

            return false;
        }
    }

    public string? GetDeviceName(string? requestId)
    {
        lock (_gate)
        {
            return requestId is not null && _byId.TryGetValue(requestId, out var entry) ? entry.ClientName : null;
        }
    }

    public string? GetClientInstanceId(string? requestId)
    {
        lock (_gate)
        {
            return requestId is not null && _byId.TryGetValue(requestId, out var entry) ? entry.ClientInstanceId : null;
        }
    }

    public string? GetClientPublicKey(string? requestId)
    {
        lock (_gate)
        {
            if (requestId is null || !_byId.TryGetValue(requestId, out var entry) ||
                string.IsNullOrEmpty(entry.ClientPublicKeyBase64))
            {
                return null;
            }

            return entry.ClientPublicKeyBase64;
        }
    }

    private void PruneLocked()
    {
        var now = _clock.GetUtcNow();
        List<string>? forgotten = null;
        foreach (var entry in _byId.Values)
        {
            if ((entry.Status == StatusPending || entry.Status == StatusAwaitingReveal) && now >= entry.ExpiresAtUtc)
            {
                entry.Status = StatusExpired;
            }

            if (entry.Claimable && now >= entry.ClaimExpiresAtUtc)
            {
                entry.Claimable = false;
                entry.ClaimableCredential = null;
                entry.Status = StatusRedeemed;
            }

            if (now >= entry.ExpiresAtUtc + Retention)
            {
                (forgotten ??= []).Add(entry.RequestId);
            }
        }

        if (forgotten is not null)
        {
            foreach (var requestId in forgotten)
            {
                _byId.Remove(requestId);
            }
        }
    }

    private static bool TryParseHex32(string? hex, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (hex is null || hex.Length != 64)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(hex);
            return bytes.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool FixedTimeEqualsUtf8(string? supplied, string? expected)
    {
        if (supplied is null || expected is null)
        {
            return false;
        }

        var a = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string NormalizePlatform(string? platform) =>
        string.Equals(platform, "windows", StringComparison.OrdinalIgnoreCase) ? "windows" : "harmonyos";

    private static string CleanName(string? name, string? platform)
    {
        var trimmed = name?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && trimmed.Length <= 80)
        {
            return trimmed;
        }

        return NormalizePlatform(platform) == "windows" ? "Windows 电脑" : "HarmonyOS 手机";
    }

    private static string NewSecret(int size) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(size))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public const string StatusAwaitingReveal = "awaiting_reveal";
    public const string StatusPending = "pending";
    public const string StatusApproved = "approved";
    public const string StatusRejected = "rejected";
    public const string StatusExpired = "expired";
    public const string StatusRedeemed = "redeemed";

    private sealed class Entry
    {
        public string RequestId { get; init; } = string.Empty;
        public string ClientName { get; init; } = string.Empty;
        public string Platform { get; init; } = "harmonyos";
        public string? ClientInstanceId { get; init; }
        public string? ClientPublicKeyBase64 { get; init; }
        public string RemoteIp { get; init; } = string.Empty;
        public string VerificationCode { get; set; } = string.Empty;
        public string PollToken { get; init; } = string.Empty;
        public byte[] CommitBytes { get; init; } = Array.Empty<byte>();
        public byte[] NsBytes { get; init; } = Array.Empty<byte>();
        public DateTimeOffset ExpiresAtUtc { get; init; }
        public string Status { get; set; } = StatusAwaitingReveal;
        public bool Issued { get; set; }
        public bool Claimable { get; set; }
        public string? DeviceId { get; set; }
        public string? ClaimableCredential { get; set; }
        public DateTimeOffset ClaimExpiresAtUtc { get; set; }
    }
}
