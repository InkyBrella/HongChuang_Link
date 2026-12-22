using System.Security.Cryptography;
using System.Text;

namespace HongChuangLink.Host;

public readonly record struct PairWindowStatus(
    bool IsOpen,
    int RemainingSeconds,
    int FailureCount,
    bool LockedOutByAnomaly,
    int NegotiatingCount,
    string? LatestNegotiatingClient,
    int IssuedCount = 0);

public sealed record PairRequestResponse(string RequestId, string Status, string? DeviceId, string? Credential,
    string ServerId, string ServerName);

public enum PairCreateOutcome
{
    Created,
    WindowClosed,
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

public enum PairAcknowledgeOutcome
{
    Redeemed,
    NotFound,
    Forbidden,
    InvalidState,
    StorageFailed
}

/// <summary>
/// In-memory registry of verification-code pairing requests using a Commit-Reveal short authentication string
/// (SAS). The phone first commits to a nonce, the host answers with its own nonce, the phone reveals its nonce,
/// and both ends derive and compare the same 6-digit code. Requests are accepted only while the operator's
/// pairing window is open, and repeated negotiation failures trip an anomaly lockout that closes the window.
/// </summary>
public sealed class PairRequestStore
{
    public const int MaxPending = 8;

    /// <summary>
    /// Pending requests allowed per source address, so one sender cannot use up every slot and fill the
    /// operator's screen with prompts.
    /// </summary>
    public const int MaxPendingPerSource = 2;

    public const int MaxStoredEntries = 64;

    public const int MaxWindowFailures = 3;

    /// <summary>
    /// Hard upper bound on the total number of server nonces (Ns) that may be issued during a single
    /// operator-opened pairing window across all source IPs and client instances. Caps active LAN MitM
    /// 6-digit SAS collision probability per window to at most 3 / 10^6 regardless of reveal/cancel/IP rotation.
    /// </summary>
    public const int MaxWindowIssuances = 3;

    public static TimeSpan PairingWindowDuration { get; } = TimeSpan.FromMinutes(2);

    public static TimeSpan Lifetime { get; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Window during which an operator-approved request awaits the phone's mutual confirmation (<c>/ack</c>)
    /// before expiring without persisting any device record.
    /// </summary>
    public static TimeSpan ClaimWindow { get; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a request stays answerable after its expiry time, so a slow poller still learns the outcome.
    /// After that it is forgotten and polling it reports "not found".
    /// </summary>
    public static TimeSpan Retention { get; } = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, Entry> _byId = new(StringComparer.Ordinal);
    private bool _requireExplicitWindow = true;
    private DateTimeOffset? _windowExpiresAtUtc;
    private int _windowFailures;
    private int _windowIssuances;
    private bool _lockedOutByAnomaly;
    private long _nextSequence;

    public event Action? WindowStateChanged;

    public PairRequestStore(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public bool RequireExplicitWindow
    {
        get
        {
            lock (_gate)
            {
                return _requireExplicitWindow;
            }
        }
        set
        {
            lock (_gate)
            {
                _requireExplicitWindow = value;
            }
        }
    }

    public int StoredCount
    {
        get
        {
            lock (_gate)
            {
                return _byId.Count;
            }
        }
    }

    public void OpenPairingWindow(TimeSpan? duration = null)
    {
        var windowSpan = duration is { Ticks: > 0 } custom ? custom : PairingWindowDuration;
        lock (_gate)
        {
            // Purge any stale unrevealed entries and prune expired records from previous windows
            // BEFORE resetting counters and opening the new window, so expired entries from an
            // earlier window can never penalize or immediately lock out a freshly opened window.
            RemoveAwaitingRevealLocked();
            PruneLocked();
            _windowFailures = 0;
            _windowIssuances = 0;
            _lockedOutByAnomaly = false;
            _windowExpiresAtUtc = _clock.GetUtcNow() + windowSpan;
        }

        RaiseWindowStateChanged();
    }

    public void ClosePairingWindow()
    {
        lock (_gate)
        {
            _windowExpiresAtUtc = null;
            RemoveAwaitingRevealLocked();
            RejectUnapprovedPendingLocked(except: null);
            PruneLocked();
        }

        RaiseWindowStateChanged();
    }

    public PairWindowStatus GetWindowStatus()
    {
        bool windowChanged;
        PairWindowStatus snapshot;
        lock (_gate)
        {
            windowChanged = PruneLocked();
            var now = _clock.GetUtcNow();
            var isOpen = IsWindowOpenLocked(now);
            var remainingSeconds = isOpen && _windowExpiresAtUtc is { } expiresAt
                ? Math.Max(1, (int)Math.Ceiling((expiresAt - now).TotalSeconds))
                : 0;

            var negotiatingCount = 0;
            Entry? latestNegotiating = null;
            foreach (var entry in _byId.Values)
            {
                if (entry.Status != StatusAwaitingReveal)
                {
                    continue;
                }

                negotiatingCount++;
                if (latestNegotiating is null || entry.Sequence > latestNegotiating.Sequence)
                {
                    latestNegotiating = entry;
                }
            }

            string? latestClient = null;
            if (latestNegotiating is not null)
            {
                latestClient = !string.IsNullOrWhiteSpace(latestNegotiating.RemoteIp) &&
                               !string.Equals(latestNegotiating.RemoteIp, "unknown", StringComparison.OrdinalIgnoreCase)
                    ? $"{latestNegotiating.ClientName} ({latestNegotiating.RemoteIp})"
                    : latestNegotiating.ClientName;
            }

            snapshot = new PairWindowStatus(
                isOpen,
                remainingSeconds,
                _windowFailures,
                _lockedOutByAnomaly,
                negotiatingCount,
                latestClient,
                _windowIssuances);
        }

        if (windowChanged)
        {
            RaiseWindowStateChanged();
        }

        return snapshot;
    }

    public (PairCreateOutcome Outcome, PairCreateTicket? Ticket) Create(string? clientName, string? platform,
        string remoteIp, string? clientInstanceId, string? commitHex, string? clientPublicKeyBase64 = null,
        string? clientKeyTier = null)
    {
        var notifyWindowChanged = false;
        try
        {
            lock (_gate)
            {
                notifyWindowChanged = PruneLocked();
                var now = _clock.GetUtcNow();

                if (_requireExplicitWindow && !IsWindowOpenLocked(now))
                {
                    return (PairCreateOutcome.WindowClosed, null);
                }

                var instanceId = clientInstanceId?.Trim();
                if (string.IsNullOrEmpty(instanceId) || instanceId.Length > 128 || instanceId.Contains('\0'))
                {
                    return (PairCreateOutcome.InvalidInstanceId, null);
                }

                if (!TryParseHex32(commitHex, out var commitBytes))
                {
                    return (PairCreateOutcome.InvalidCommit, null);
                }

                if (string.IsNullOrWhiteSpace(clientPublicKeyBase64) ||
                    clientPublicKeyBase64.Length > 512 ||
                    clientPublicKeyBase64.Contains('\0') ||
                    !DeviceSessionAuth.TryNormalizeP256Spki(clientPublicKeyBase64, out var publicKey))
                {
                    return (PairCreateOutcome.InvalidPublicKey, null);
                }

                // A phone that asks again (same source and instance) replaces its earlier active request
                // immediately so abandoned entries never pile up. Replacing ANY earlier active request
                // (whether still awaiting reveal, already revealed, or approved-unclaimed) ALWAYS counts
                // as a window failure strike so an attacker cannot grind fresh Ns via Create->Reveal->Create.
                List<string>? superseded = null;
                foreach (var entry in _byId.Values)
                {
                    if (!entry.Committing &&
                        (entry.Status == StatusPending ||
                         entry.Status == StatusAwaitingReveal ||
                         (entry.Status == StatusApproved && !entry.Issued)) &&
                        string.Equals(entry.RemoteIp, remoteIp, StringComparison.Ordinal) &&
                        string.Equals(entry.ClientInstanceId, instanceId, StringComparison.Ordinal))
                    {
                        (superseded ??= []).Add(entry.RequestId);
                    }
                }

                if (superseded is not null)
                {
                    notifyWindowChanged = true;
                    foreach (var oldId in superseded)
                    {
                        _byId.Remove(oldId);
                        RecordWindowFailureLocked(now);
                    }

                    if ((_requireExplicitWindow || _lockedOutByAnomaly) && !IsWindowOpenLocked(now))
                    {
                        return (PairCreateOutcome.WindowClosed, null);
                    }
                }

                // Hard per-window Ns issuance cap across all source IPs and clientInstanceIds:
                // once MaxWindowIssuances nonces have been drawn in this window, refuse any further
                // issuance and trip anomaly lockout immediately without leaking another Ns.
                if (_requireExplicitWindow && _windowIssuances >= MaxWindowIssuances)
                {
                    TripAnomalyLockoutLocked();
                    notifyWindowChanged = true;
                    return (PairCreateOutcome.WindowClosed, null);
                }

                var pendingTotal = 0;
                var pendingFromSource = 0;
                foreach (var entry in _byId.Values)
                {
                    if (entry.Status != StatusPending &&
                        entry.Status != StatusAwaitingReveal &&
                        !(entry.Status == StatusApproved && !entry.Issued))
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

                while (_byId.Count >= MaxStoredEntries)
                {
                    if (!EvictOldestTerminalLocked())
                    {
                        return (PairCreateOutcome.TooManyRequests, null);
                    }
                }

                var requestId = NewSecret(16);
                var pollToken = NewSecret(24);
                var nsBytes = RandomNumberGenerator.GetBytes(32);
                var nsHex = Convert.ToHexString(nsBytes).ToLowerInvariant();
                _byId[requestId] = new Entry
                {
                    Sequence = ++_nextSequence,
                    RequestId = requestId,
                    ClientName = CleanName(clientName, platform),
                    Platform = NormalizePlatform(platform),
                    ClientInstanceId = instanceId,
                    ClientPublicKeyBase64 = publicKey,
                    ClientKeyTier = clientKeyTier,
                    RemoteIp = remoteIp,
                    VerificationCode = string.Empty,
                    CommitBytes = commitBytes,
                    NsBytes = nsBytes,
                    PollToken = pollToken,
                    ExpiresAtUtc = now + Lifetime,
                    Status = StatusAwaitingReveal
                };
                if (_requireExplicitWindow)
                {
                    _windowIssuances++;
                }

                notifyWindowChanged = true;
                return (PairCreateOutcome.Created, new PairCreateTicket(requestId, nsHex, pollToken));
            }
        }
        finally
        {
            if (notifyWindowChanged)
            {
                RaiseWindowStateChanged();
            }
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
        var notifyWindowChanged = false;
        try
        {
            lock (_gate)
            {
                notifyWindowChanged = PruneLocked();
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
                    _byId.Remove(requestId);
                    RecordWindowFailureLocked(_clock.GetUtcNow());
                    notifyWindowChanged = true;
                    return PairRevealOutcome.CommitMismatch;
                }

                entry.VerificationCode = ComputeSasCode(caDerBase64, spkiSha256Base64, entry.ClientInstanceId!,
                    entry.ClientPublicKeyBase64 ?? string.Empty, entry.NsBytes, npBytes);
                entry.Status = StatusPending;
                notifyWindowChanged = true;
                return PairRevealOutcome.Revealed;
            }
        }
        finally
        {
            if (notifyWindowChanged)
            {
                RaiseWindowStateChanged();
            }
        }
    }

    public IReadOnlyList<PendingPairRequestInfo> GetPending()
    {
        bool windowChanged;
        PendingPairRequestInfo[] result;
        lock (_gate)
        {
            windowChanged = PruneLocked();
            result = _byId.Values
                .Where(entry => entry.Status == StatusPending || (entry.Status == StatusApproved && !entry.Issued))
                .OrderByDescending(entry => entry.Status == StatusApproved)
                .ThenBy(entry => entry.Status == StatusApproved ? entry.ClaimExpiresAtUtc : entry.ExpiresAtUtc)
                .Select(entry => new PendingPairRequestInfo(
                    entry.RequestId,
                    entry.ClientName,
                    entry.Platform,
                    entry.RemoteIp,
                    entry.VerificationCode,
                    entry.Status == StatusApproved ? entry.ClaimExpiresAtUtc : entry.ExpiresAtUtc,
                    IsApprovedAwaitingPhone: entry.Status == StatusApproved))
                .ToArray();
        }

        if (windowChanged)
        {
            RaiseWindowStateChanged();
        }

        return result;
    }

    public bool Approve(string? requestId)
    {
        var notifyWindowChanged = false;
        bool approved;
        try
        {
            lock (_gate)
            {
                notifyWindowChanged = PruneLocked();
                if (requestId is null || !_byId.TryGetValue(requestId, out var entry) || entry.Status != StatusPending)
                {
                    approved = false;
                }
                else
                {
                    entry.Status = StatusApproved;
                    entry.DeviceId ??= NewSecret(16);
                    entry.Claimable = true;
                    entry.ClaimExpiresAtUtc = _clock.GetUtcNow() + ClaimWindow;
                    // Close the open pairing window and abort all other unapproved prompts as soon as the
                    // operator approves a device so no competing peer can sneak in or swap onto the UI banner.
                    _windowExpiresAtUtc = null;
                    RemoveAwaitingRevealLocked();
                    RejectUnapprovedPendingLocked(except: entry);
                    approved = true;
                    notifyWindowChanged = true;
                }
            }
        }
        finally
        {
            if (notifyWindowChanged)
            {
                RaiseWindowStateChanged();
            }
        }

        return approved;
    }

    public bool Reject(string? requestId)
    {
        var notifyWindowChanged = false;
        try
        {
            lock (_gate)
            {
                notifyWindowChanged = PruneLocked();
                if (requestId is null || !_byId.TryGetValue(requestId, out var entry))
                {
                    return false;
                }

                if (entry.Status == StatusPending)
                {
                    entry.Status = StatusRejected;
                    RecordWindowFailureLocked(_clock.GetUtcNow());
                    notifyWindowChanged = true;
                    return true;
                }

                if (entry.Status == StatusApproved && !entry.Issued && !entry.Committing)
                {
                    entry.Status = StatusRejected;
                    entry.Claimable = false;
                    entry.DeviceId = null;
                    RecordWindowFailureLocked(_clock.GetUtcNow());
                    notifyWindowChanged = true;
                    return true;
                }

                return false;
            }
        }
        finally
        {
            if (notifyWindowChanged)
            {
                RaiseWindowStateChanged();
            }
        }
    }

    public (PairPollOutcome Outcome, string? Status) CancelByClient(string? requestId, string? pollToken)
    {
        var notifyWindowChanged = false;
        try
        {
            lock (_gate)
            {
                notifyWindowChanged = PruneLocked();
                if (requestId is null || !_byId.TryGetValue(requestId, out var entry))
                {
                    return (PairPollOutcome.NotFound, null);
                }

                if (!FixedTimeEqualsUtf8(pollToken, entry.PollToken))
                {
                    return (PairPollOutcome.Forbidden, null);
                }

                if (!entry.Issued && !entry.Committing &&
                    entry.Status is StatusAwaitingReveal or StatusPending or StatusApproved)
                {
                    entry.Status = StatusCancelled;
                    entry.Claimable = false;
                    entry.DeviceId = null;
                    // Client-initiated cancellation of an active negotiation counts toward the window
                    // anomaly circuit breaker so Create->Reveal->Cancel cannot reset or bypass lockout.
                    RecordWindowFailureLocked(_clock.GetUtcNow());
                    notifyWindowChanged = true;
                }

                return (PairPollOutcome.Ok, entry.Status);
            }
        }
        finally
        {
            if (notifyWindowChanged)
            {
                RaiseWindowStateChanged();
            }
        }
    }

    /// <summary>
    /// Side-effect-free status query for the poll-token holder. Operator approval allocates a candidate
    /// <c>DeviceId</c> in memory, while durable registration in <see cref="DeviceStore"/> is deferred until
    /// mutual confirmation via <see cref="Acknowledge(string?,string?,Func{string,bool}?)"/>.
    /// </summary>
    public (PairPollOutcome Outcome, PairRequestResponse? Response) Poll(string? requestId, string? pollToken,
        string serverId, string serverName) =>
        Poll(requestId, pollToken, static () => (string.Empty, null), serverId, serverName);

    public (PairPollOutcome Outcome, PairRequestResponse? Response) Poll(string? requestId, string? pollToken,
        Func<(string DeviceId, string? Credential)> issue, string serverId, string serverName)
    {
        _ = issue;
        var windowChanged = false;
        try
        {
            lock (_gate)
            {
                windowChanged = PruneLocked();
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
                    entry.DeviceId ??= NewSecret(16);
                    return (PairPollOutcome.Ok, new PairRequestResponse(entry.RequestId, StatusApproved,
                        entry.DeviceId, null, serverId, serverName));
                }

                return (PairPollOutcome.Ok, new PairRequestResponse(entry.RequestId, entry.Status, entry.DeviceId,
                    null, serverId, serverName));
            }
        }
        finally
        {
            if (windowChanged)
            {
                RaiseWindowStateChanged();
            }
        }
    }

    public bool Acknowledge(string? requestId, string? pollToken)
    {
        var (outcome, _) = Acknowledge(requestId, pollToken, commitDevice: null);
        return outcome == PairAcknowledgeOutcome.Redeemed;
    }

    /// <summary>
    /// Finalizes mutual confirmation after both the desktop operator clicked Allow (<see cref="StatusApproved"/>)
    /// and the phone user confirmed the 6-digit SAS code. Invokes <paramref name="commitDevice"/> outside
    /// <see cref="_gate"/> exactly once to persist the device record, and answers retries idempotently.
    /// </summary>
    public (PairAcknowledgeOutcome Outcome, string? DeviceId) Acknowledge(string? requestId, string? pollToken,
        Func<string, bool>? commitDevice)
    {
        var notifyWindowChanged = false;
        string? candidateDeviceId = null;
        var needsCommit = false;
        try
        {
            lock (_gate)
            {
                notifyWindowChanged = PruneLocked();
                if (requestId is null || !_byId.TryGetValue(requestId, out var entry))
                {
                    return (PairAcknowledgeOutcome.NotFound, null);
                }

                if (!FixedTimeEqualsUtf8(pollToken, entry.PollToken))
                {
                    return (PairAcknowledgeOutcome.Forbidden, null);
                }

                if (entry.Issued && entry.Status == StatusRedeemed)
                {
                    return (PairAcknowledgeOutcome.Redeemed, entry.DeviceId);
                }

                if (entry.Status != StatusApproved || entry.Committing)
                {
                    return (PairAcknowledgeOutcome.InvalidState, null);
                }

                candidateDeviceId = entry.DeviceId ??= NewSecret(16);
                if (commitDevice is null)
                {
                    entry.Issued = true;
                    entry.Claimable = false;
                    entry.Status = StatusRedeemed;
                    notifyWindowChanged = true;
                    return (PairAcknowledgeOutcome.Redeemed, candidateDeviceId);
                }

                entry.Committing = true;
                needsCommit = true;
            }

            if (needsCommit)
            {
                var committed = false;
                try
                {
                    committed = commitDevice!(candidateDeviceId!);
                }
                finally
                {
                    lock (_gate)
                    {
                        if (_byId.TryGetValue(requestId!, out var entry))
                        {
                            entry.Committing = false;
                            if (committed)
                            {
                                entry.DeviceId = candidateDeviceId;
                                entry.Issued = true;
                                entry.Claimable = false;
                                entry.Status = StatusRedeemed;
                                notifyWindowChanged = true;
                            }
                        }
                    }
                }

                return committed
                    ? (PairAcknowledgeOutcome.Redeemed, candidateDeviceId)
                    : (PairAcknowledgeOutcome.StorageFailed, null);
            }

            return (PairAcknowledgeOutcome.InvalidState, null);
        }
        finally
        {
            if (notifyWindowChanged)
            {
                RaiseWindowStateChanged();
            }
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

    public string? GetClientKeyTier(string? requestId)
    {
        lock (_gate)
        {
            return requestId is not null && _byId.TryGetValue(requestId, out var entry) ? entry.ClientKeyTier : null;
        }
    }

    private bool IsWindowOpenLocked(DateTimeOffset now)
    {
        if (_windowExpiresAtUtc is not { } expiresAt)
        {
            return false;
        }

        if (now >= expiresAt)
        {
            _windowExpiresAtUtc = null;
            return false;
        }

        return true;
    }

    private void RecordWindowFailureLocked(DateTimeOffset now)
    {
        if (!IsWindowOpenLocked(now))
        {
            return;
        }

        _windowFailures++;
        if (_windowFailures >= MaxWindowFailures)
        {
            TripAnomalyLockoutLocked();
        }
    }

    private void TripAnomalyLockoutLocked()
    {
        _windowFailures = Math.Max(_windowFailures, MaxWindowFailures);
        _windowExpiresAtUtc = null;
        _lockedOutByAnomaly = true;
        RemoveAwaitingRevealLocked();
        RejectUnapprovedPendingLocked(except: null);
    }

    private void RejectUnapprovedPendingLocked(Entry? except)
    {
        foreach (var entry in _byId.Values)
        {
            if (entry.Status == StatusPending && !ReferenceEquals(entry, except))
            {
                entry.Status = StatusRejected;
            }
        }
    }

    private void RemoveAwaitingRevealLocked()
    {
        List<string>? ids = null;
        foreach (var entry in _byId.Values)
        {
            if (entry.Status == StatusAwaitingReveal)
            {
                (ids ??= []).Add(entry.RequestId);
            }
        }

        if (ids is not null)
        {
            foreach (var id in ids)
            {
                _byId.Remove(id);
            }
        }
    }

    private bool EvictOldestTerminalLocked()
    {
        Entry? oldestTerminal = null;
        foreach (var entry in _byId.Values)
        {
            if (entry.Status is not (StatusExpired or StatusRejected or StatusCancelled or StatusRedeemed))
            {
                continue;
            }

            if (oldestTerminal is null || entry.Sequence < oldestTerminal.Sequence)
            {
                oldestTerminal = entry;
            }
        }

        if (oldestTerminal is null)
        {
            return false;
        }

        _byId.Remove(oldestTerminal.RequestId);
        return true;
    }

    private bool PruneLocked()
    {
        var now = _clock.GetUtcNow();
        var windowChanged = false;
        List<string>? expiredAwaitingReveal = null;
        List<string>? forgotten = null;

        foreach (var entry in _byId.Values)
        {
            if (entry.Status == StatusAwaitingReveal && now >= entry.ExpiresAtUtc)
            {
                (expiredAwaitingReveal ??= []).Add(entry.RequestId);
                continue;
            }

            if (entry.Status == StatusPending && now >= entry.ExpiresAtUtc)
            {
                entry.Status = StatusExpired;
                windowChanged = true;
            }

            if (entry.Status == StatusApproved && !entry.Issued && !entry.Committing && entry.Claimable &&
                now >= entry.ClaimExpiresAtUtc)
            {
                entry.Claimable = false;
                entry.DeviceId = null;
                entry.Status = StatusExpired;
                windowChanged = true;
            }

            if (!entry.Committing && now >= entry.ExpiresAtUtc + Retention)
            {
                (forgotten ??= []).Add(entry.RequestId);
            }
        }

        // Handle natural pairing-window expiry FIRST (before RecordWindowFailureLocked can null
        // _windowExpiresAtUtc via IsWindowOpenLocked), so every lingering StatusAwaitingReveal entry
        // from an expired window is purged deterministically.
        if (_windowExpiresAtUtc is { } windowExpiry && now >= windowExpiry)
        {
            _windowExpiresAtUtc = null;
            RemoveAwaitingRevealLocked();
            windowChanged = true;
        }

        if (expiredAwaitingReveal is not null)
        {
            windowChanged = true;
            foreach (var requestId in expiredAwaitingReveal)
            {
                if (_byId.Remove(requestId))
                {
                    RecordWindowFailureLocked(now);
                }
            }
        }

        if (forgotten is not null)
        {
            foreach (var requestId in forgotten)
            {
                _byId.Remove(requestId);
            }
        }

        while (_byId.Count > MaxStoredEntries)
        {
            if (!EvictOldestTerminalLocked())
            {
                break;
            }
        }

        return windowChanged;
    }

    private void RaiseWindowStateChanged()
    {
        try
        {
            WindowStateChanged?.Invoke();
        }
        catch (Exception)
        {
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
    public const string StatusCancelled = "cancelled";
    public const string StatusExpired = "expired";
    public const string StatusRedeemed = "redeemed";

    private sealed class Entry
    {
        public long Sequence { get; init; }
        public string RequestId { get; init; } = string.Empty;
        public string ClientName { get; init; } = string.Empty;
        public string Platform { get; init; } = "harmonyos";
        public string? ClientInstanceId { get; init; }
        public string? ClientPublicKeyBase64 { get; init; }
        public string? ClientKeyTier { get; init; }
        public string RemoteIp { get; init; } = string.Empty;
        public string VerificationCode { get; set; } = string.Empty;
        public string PollToken { get; init; } = string.Empty;
        public byte[] CommitBytes { get; init; } = Array.Empty<byte>();
        public byte[] NsBytes { get; init; } = Array.Empty<byte>();
        public DateTimeOffset ExpiresAtUtc { get; init; }
        public string Status { get; set; } = StatusAwaitingReveal;
        public bool Committing { get; set; }
        public bool Issued { get; set; }
        public bool Claimable { get; set; }
        public string? DeviceId { get; set; }
        public DateTimeOffset ClaimExpiresAtUtc { get; set; }
    }
}
