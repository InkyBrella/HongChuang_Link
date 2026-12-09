using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HongChuangLink.Host;

public sealed class PairingSession(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private byte[]? _invitationHash;
    private long _issuedAt;
    private byte[]? _credentialHash;
    private bool _hasPairedDevice;
    private bool _allowReissue;
    private bool _requireOperatorApproval;
    private PendingApproval? _pendingApproval;

    private const string StatusPending = "pending";
    private const string StatusApproved = "approved";
    private const string StatusRejected = "rejected";
    private const string StatusExpired = "expired";

    public static TimeSpan InvitationLifetime { get; } = TimeSpan.FromMinutes(2);

    public static TimeSpan ApprovalLifetime { get; } = TimeSpan.FromSeconds(60);

    public bool RequireOperatorApproval
    {
        get { lock (_gate) return _requireOperatorApproval; }
        set { lock (_gate) _requireOperatorApproval = value; }
    }

    public sealed record PendingQrApprovalInfo(string RedemptionId, string DeviceId, string ClientName,
        string RemoteIp, DateTimeOffset ExpiresAtUtc);

    public sealed record QrRedeemBeginResult(bool IsPendingApproval, string DeviceId, string? Credential,
        string? RedemptionId, string? PollToken, int ExpiresInSeconds);

    public sealed record QrRedemptionStatus(string Status, string? DeviceId, string? Credential, string? ClientName,
        string? ClientInstanceId, string? ClientPublicKey, string? RemoteIp, bool NewlyRecorded);

    public bool IsPaired
    {
        get { lock (_gate) return _hasPairedDevice || _credentialHash is not null; }
    }

    public bool AllowsMultipleDevices
    {
        get { lock (_gate) return _allowReissue; }
    }

    public string? Issue(string endpoint, string caDer, string spkiSha256)
    {
        lock (_gate)
        {
            if (_credentialHash is not null && !_allowReissue)
            {
                return null;
            }

            var token = NewSecret(16);
            _invitationHash = Hash(token);
            _issuedAt = _clock.GetTimestamp();
            return JsonSerializer.Serialize(new { version = 1, baseUrl = endpoint, caDer, spkiSha256, token });
        }
    }

    /// <summary>
    /// Allows the persistent multi-device host to issue further QR invitations while keeping the existing
    /// redemption, so <see cref="IsPaired"/> stays true. The single-session flow never calls this.
    /// </summary>
    public void ResetPairedForMultiDevice()
    {
        lock (_gate)
        {
            _invitationHash = null;
            _allowReissue = true;
        }
    }

    public void CloseInvitation()
    {
        lock (_gate) _invitationHash = null;
    }

    internal (string DeviceId, string? Credential)? Redeem(string? token, string? clientPublicKey = null)
    {
        if (token is not { Length: 22 })
        {
            return null;
        }

        var asymmetric = !string.IsNullOrEmpty(clientPublicKey);
        if (asymmetric && !DeviceSessionAuth.TryNormalizeP256Spki(clientPublicKey, out _))
        {
            return null;
        }

        lock (_gate)
        {
            if (_invitationHash is null || _clock.GetElapsedTime(_issuedAt) >= InvitationLifetime ||
                !CryptographicOperations.FixedTimeEquals(Hash(token), _invitationHash))
            {
                return null;
            }

            _invitationHash = null;
            _hasPairedDevice = true;
            if (asymmetric)
            {
                // The device already proved possession of its private key with the public key it registered;
                // no long-lived shared secret needs to cross the wire.
                return (NewSecret(16), null);
            }

            var credential = NewSecret(32);
            _credentialHash = Hash(credential);
            return (NewSecret(16), credential);
        }
    }

    internal bool IsAuthorized(string credential)
    {
        lock (_gate)
        {
            return credential.Length == 43 && _credentialHash is not null &&
                CryptographicOperations.FixedTimeEquals(Hash(credential), _credentialHash);
        }
    }

    public QrRedeemBeginResult? BeginRedeem(string? token, string? clientName, string? clientInstanceId,
        string? clientPublicKey, string? remoteIp)
    {
        if (token is not { Length: 22 })
        {
            return null;
        }

        string? normKey = null;
        if (!string.IsNullOrEmpty(clientPublicKey) &&
            !DeviceSessionAuth.TryNormalizeP256Spki(clientPublicKey, out normKey))
        {
            return null;
        }

        lock (_gate)
        {
            if (_invitationHash is null || _clock.GetElapsedTime(_issuedAt) >= InvitationLifetime ||
                !CryptographicOperations.FixedTimeEquals(Hash(token), _invitationHash))
            {
                return null;
            }

            _invitationHash = null;

            if (!_requireOperatorApproval)
            {
                var deviceId = NewSecret(16);
                _hasPairedDevice = true;
                if (string.IsNullOrEmpty(clientPublicKey))
                {
                    var credential = NewSecret(32);
                    _credentialHash = Hash(credential);
                    return new QrRedeemBeginResult(false, deviceId, credential, null, null, 0);
                }

                return new QrRedeemBeginResult(false, deviceId, null, null, null, 0);
            }

            var entry = new PendingApproval
            {
                RedemptionId = NewSecret(16),
                PollToken = NewSecret(24),
                PollTokenHash = null,
                DeviceId = NewSecret(16),
                Credential = string.IsNullOrEmpty(clientPublicKey) ? NewSecret(32) : null,
                ClientName = CleanName(clientName),
                ClientInstanceId = clientInstanceId,
                ClientPublicKey = normKey,
                RemoteIp = remoteIp ?? "unknown",
                ExpiresAtUtc = _clock.GetUtcNow() + ApprovalLifetime,
                Status = StatusPending
            };
            entry.PollTokenHash = Hash(entry.PollToken);
            _pendingApproval = entry;
            return new QrRedeemBeginResult(true, entry.DeviceId, null, entry.RedemptionId, entry.PollToken,
                (int)ApprovalLifetime.TotalSeconds);
        }
    }

    public PendingQrApprovalInfo? GetPendingApproval()
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is null || !string.Equals(entry.Status, StatusPending, StringComparison.Ordinal))
            {
                return null;
            }

            if (_clock.GetUtcNow() >= entry.ExpiresAtUtc)
            {
                entry.Status = StatusExpired;
                return null;
            }

            return new PendingQrApprovalInfo(entry.RedemptionId, entry.DeviceId, entry.ClientName, entry.RemoteIp,
                entry.ExpiresAtUtc);
        }
    }

    public (string DeviceId, string? Credential, string ClientName, string? ClientInstanceId, string? ClientPublicKey,
        string RemoteIp)? ApprovePending(string? redemptionId)
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is null || !string.Equals(entry.RedemptionId, redemptionId, StringComparison.Ordinal) ||
                !string.Equals(entry.Status, StatusPending, StringComparison.Ordinal))
            {
                return null;
            }

            if (_clock.GetUtcNow() >= entry.ExpiresAtUtc)
            {
                entry.Status = StatusExpired;
                return null;
            }

            entry.Status = StatusApproved;
            _hasPairedDevice = true;
            if (entry.Credential is not null)
            {
                _credentialHash = Hash(entry.Credential);
            }

            return (entry.DeviceId, entry.Credential, entry.ClientName, entry.ClientInstanceId, entry.ClientPublicKey,
                entry.RemoteIp);
        }
    }

    public bool RejectPending(string? redemptionId)
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is null || !string.Equals(entry.RedemptionId, redemptionId, StringComparison.Ordinal) ||
                !string.Equals(entry.Status, StatusPending, StringComparison.Ordinal))
            {
                return false;
            }

            entry.Status = StatusRejected;
            return true;
        }
    }

    public (int HttpStatus, string Status, string? DeviceId, string? Credential) PollRedemption(string? redemptionId,
        string? pollToken)
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is null || !string.Equals(entry.RedemptionId, redemptionId, StringComparison.Ordinal))
            {
                return (404, "not_found", null, null);
            }

            if (entry.PollTokenHash is null || pollToken is null ||
                !CryptographicOperations.FixedTimeEquals(Hash(pollToken), entry.PollTokenHash))
            {
                return (403, "forbidden", null, null);
            }

            if (string.Equals(entry.Status, StatusPending, StringComparison.Ordinal) &&
                _clock.GetUtcNow() >= entry.ExpiresAtUtc)
            {
                entry.Status = StatusExpired;
            }

            if (string.Equals(entry.Status, StatusApproved, StringComparison.Ordinal))
            {
                return (200, StatusApproved, entry.DeviceId, entry.Credential);
            }

            return (200, entry.Status, entry.DeviceId, null);
        }
    }

    private static string CleanName(string? clientName) =>
        string.IsNullOrWhiteSpace(clientName) ? "HarmonyOS 手机" : clientName.Trim();

    private sealed class PendingApproval
    {
        public required string RedemptionId { get; init; }
        public required string PollToken { get; init; }
        public byte[]? PollTokenHash { get; set; }
        public required string DeviceId { get; init; }
        public required string? Credential { get; init; }
        public required string ClientName { get; init; }
        public required string? ClientInstanceId { get; init; }
        public required string? ClientPublicKey { get; init; }
        public required string RemoteIp { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
        public required string Status { get; set; }
    }

    private static string NewSecret(int size) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(size))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
