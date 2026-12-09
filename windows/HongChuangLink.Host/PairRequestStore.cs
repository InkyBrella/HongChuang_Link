using System.Security.Cryptography;
using System.Text;

namespace HongChuangLink.Host;

public sealed record PairRequestResponse(string RequestId, string Status, string? VerificationCode, string? DeviceId,
    string? Credential, string ServerId, string ServerName);

/// <summary>
/// In-memory registry of verification-code pairing requests. Each request is one-shot: the plaintext credential
/// is handed out exactly once on the first poll after approval, then scrubbed and reported as redeemed.
/// Requests arrive unauthenticated, so the store bounds what one sender can hold and forgets finished requests.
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

    public (string RequestId, string VerificationCode)? Create(string? clientName, string? platform, string remoteIp,
        string? clientInstanceId = null)
    {
        lock (_gate)
        {
            PruneLocked();
            var instanceId = string.IsNullOrWhiteSpace(clientInstanceId) ? null : clientInstanceId.Trim();
            if (instanceId is not null)
            {
                // A phone that asks again replaces its own earlier request instead of stacking up prompts.
                foreach (var entry in _byId.Values)
                {
                    if (entry.Status == StatusPending &&
                        string.Equals(entry.RemoteIp, remoteIp, StringComparison.Ordinal) &&
                        string.Equals(entry.ClientInstanceId, instanceId, StringComparison.Ordinal))
                    {
                        entry.Status = StatusExpired;
                    }
                }
            }

            var pendingTotal = 0;
            var pendingFromSource = 0;
            foreach (var entry in _byId.Values)
            {
                if (entry.Status != StatusPending)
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
                return null;
            }

            var requestId = NewSecret(16);
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            _byId[requestId] = new Entry
            {
                RequestId = requestId,
                ClientName = CleanName(clientName, platform),
                Platform = NormalizePlatform(platform),
                ClientInstanceId = instanceId,
                RemoteIp = remoteIp,
                VerificationCode = code,
                ExpiresAtUtc = _clock.GetUtcNow() + Lifetime,
                Status = StatusPending
            };
            return (requestId, code);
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
    /// Resolves the current status. When approved and unclaimed, invokes <paramref name="issue"/> to mint the
    /// device credential, returns it once, and scrubs the plaintext. Subsequent polls return "redeemed".
    /// </summary>
    public PairRequestResponse? Poll(string? requestId, Func<(string DeviceId, string Credential)> issue,
        string serverId, string serverName)
    {
        lock (_gate)
        {
            PruneLocked();
            if (requestId is null || !_byId.TryGetValue(requestId, out var entry))
            {
                return null;
            }

            var status = entry.Status switch
            {
                StatusApproved when entry.Redeemed => StatusRedeemed,
                StatusApproved => StatusApproved,
                StatusRedeemed => StatusRedeemed,
                StatusRejected => StatusRejected,
                StatusExpired => StatusExpired,
                _ => StatusPending
            };

            if (status != StatusApproved)
            {
                return new PairRequestResponse(entry.RequestId, status, entry.VerificationCode, entry.DeviceId,
                    null, serverId, serverName);
            }

            var issued = issue();
            entry.Redeemed = true;
            entry.DeviceId = issued.DeviceId;
            entry.Status = StatusRedeemed;
            return new PairRequestResponse(entry.RequestId, StatusApproved, entry.VerificationCode, issued.DeviceId,
                issued.Credential, serverId, serverName);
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

    private void PruneLocked()
    {
        var now = _clock.GetUtcNow();
        List<string>? forgotten = null;
        foreach (var entry in _byId.Values)
        {
            if (entry.Status == StatusPending && now >= entry.ExpiresAtUtc)
            {
                entry.Status = StatusExpired;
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
        public string RemoteIp { get; init; } = string.Empty;
        public string VerificationCode { get; init; } = string.Empty;
        public DateTimeOffset ExpiresAtUtc { get; init; }
        public string Status { get; set; } = StatusPending;
        public bool Redeemed { get; set; }
        public string? DeviceId { get; set; }
    }
}
