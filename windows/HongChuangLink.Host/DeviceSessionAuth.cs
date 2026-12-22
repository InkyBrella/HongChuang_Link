using System.Security.Cryptography;
using System.Text;
using HongChuangLink.Core;

namespace HongChuangLink.Host;

/// <summary>
/// Verifies a device's signature over a challenge transcript. Spans cannot appear as generic type
/// arguments, so this replaces a <see cref="Func{T1,T2,T3,TResult}"/> shape.
/// </summary>
public delegate bool DeviceSignatureVerifier(string deviceId, ReadOnlySpan<byte> message,
    ReadOnlySpan<byte> signature);

public enum SessionExchangeStatus
{
    Issued,
    ChallengeExpired,
    Unauthorized
}

public readonly record struct SessionExchangeAttempt(SessionExchangeStatus Status, SessionResult? Session);

/// <summary>
/// In-memory challenge/session authority for asymmetric device authentication. Device private keys never
/// leave the device: the host proves its own identity with a signature over a transcript, and the device
/// answers with a signature over a transcript that binds both nonces and the host's public-key pin. A
/// successful exchange mints a short-lived bearer session token and a single-use WebSocket ticket.
/// </summary>
public sealed class DeviceSessionAuth
{
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan WsTicketLifetime = TimeSpan.FromSeconds(30);

    public const int MaxPendingChallenges = 256;
    public const int MaxPendingChallengesPerIp = 16;

    private const string ServerChallengePrefix = "hcl-srv-auth-v1";
    private const string ClientChallengePrefix = "hcl-cli-auth-v1";
    private const string WsHelloPrefix = "hcl-ws-hello-v1";
    private const string NistP256Oid = "1.2.840.10045.3.1.7";

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, Challenge> _challenges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WsTicket> _wsTickets = new(StringComparer.Ordinal);

    public DeviceSessionAuth(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Accepts only a P-256 subject public key info blob and returns its canonical base64 form, so the
    /// stored pin and the transcript always agree regardless of encoding quirks in the submitted blob.
    /// </summary>
    public static bool TryNormalizeP256Spki(string? spkiBase64, out string normalizedBase64)
    {
        normalizedBase64 = string.Empty;
        if (string.IsNullOrWhiteSpace(spkiBase64) || spkiBase64.Length > 512)
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(spkiBase64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length)
            {
                return false;
            }

            var parameters = ecdsa.ExportParameters(false);
            var curveOid = parameters.Curve.Oid?.Value;
            var isP256 = string.Equals(curveOid, NistP256Oid, StringComparison.Ordinal) ||
                         string.Equals(parameters.Curve.Oid?.FriendlyName, "nistP256", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(parameters.Curve.Oid?.FriendlyName, "ECDSA_P256", StringComparison.OrdinalIgnoreCase) ||
                         (parameters.Q.X is { Length: 32 } && parameters.Q.Y is { Length: 32 });
            if (!isP256)
            {
                return false;
            }

            normalizedBase64 = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
            return true;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return false;
        }
    }

    public static byte[] BuildServerChallengeTranscript(string deviceId, ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce) =>
        BuildTranscript(ServerChallengePrefix, deviceId, clientNonce, serverNonce, ReadOnlySpan<byte>.Empty);

    public static byte[] BuildClientChallengeTranscript(string deviceId, ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> serverSpkiPinBytes) =>
        BuildTranscript(ClientChallengePrefix, deviceId, clientNonce, serverNonce, serverSpkiPinBytes);

    public static byte[] BuildWsHelloTranscript(string deviceId, ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce) =>
        BuildTranscript(WsHelloPrefix, deviceId, clientNonce, serverNonce, ReadOnlySpan<byte>.Empty);

    private static byte[] BuildTranscript(string prefix, string deviceId, ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> trailer)
    {
        var prefixBytes = Encoding.UTF8.GetBytes(prefix);
        var deviceBytes = Encoding.UTF8.GetBytes(deviceId ?? string.Empty);
        var buffer = new byte[prefixBytes.Length + 1 + deviceBytes.Length + 1 + clientNonce.Length +
                              serverNonce.Length + trailer.Length];
        var offset = 0;
        prefixBytes.CopyTo(buffer, offset);
        offset += prefixBytes.Length;
        buffer[offset++] = 0x00;
        deviceBytes.CopyTo(buffer, offset);
        offset += deviceBytes.Length;
        buffer[offset++] = 0x00;
        clientNonce.CopyTo(buffer.AsSpan(offset));
        offset += clientNonce.Length;
        serverNonce.CopyTo(buffer.AsSpan(offset));
        offset += serverNonce.Length;
        trailer.CopyTo(buffer.AsSpan(offset));
        return buffer;
    }

    public static bool IsValidChallengeRequestFormat(string? deviceId, string? clientNonceHex) =>
        !string.IsNullOrWhiteSpace(deviceId) &&
        deviceId.Length <= 64 &&
        !deviceId.Contains('\0') &&
        TryParseHex32(clientNonceHex, out _);

    public ChallengeResult? IssueChallenge(string? deviceId, string? clientNonceHex, string remoteIp,
        ProbeIdentity identity)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 64 || deviceId.Contains('\0'))
        {
            return null;
        }

        if (!TryParseHex32(clientNonceHex, out var clientNonceBytes))
        {
            return null;
        }

        var now = _clock.GetUtcNow();
        string challengeId;
        byte[] serverNonceBytes;
        lock (_gate)
        {
            PruneExpiredLocked(now);

            var perIp = 0;
            foreach (var existing in _challenges.Values)
            {
                if (string.Equals(existing.RemoteIp, remoteIp, StringComparison.Ordinal))
                {
                    perIp++;
                }
            }

            if (perIp >= MaxPendingChallengesPerIp)
            {
                return new ChallengeResult { RateLimited = true };
            }

            if (_challenges.Count >= MaxPendingChallenges)
            {
                EvictOldestLocked();
            }

            challengeId = NewSecret(18);
            serverNonceBytes = RandomNumberGenerator.GetBytes(32);
            _challenges[challengeId] = new Challenge
            {
                ChallengeId = challengeId,
                DeviceId = deviceId,
                ClientNonceBytes = clientNonceBytes,
                ServerNonceBytes = serverNonceBytes,
                RemoteIp = remoteIp,
                ExpiresAtUtc = now + ChallengeLifetime
            };
        }

        var serverNonceHex = Convert.ToHexString(serverNonceBytes).ToLowerInvariant();
        var transcript = BuildServerChallengeTranscript(deviceId, clientNonceBytes, serverNonceBytes);
        var (algorithm, publicKey, signature) = identity.SignServerAuth(transcript);

        return new ChallengeResult
        {
            ChallengeId = challengeId,
            ServerNonceHex = serverNonceHex,
            ServerAlgorithm = algorithm,
            ServerPublicKey = publicKey,
            ServerSignature = signature,
            ExpiresInSeconds = (int)ChallengeLifetime.TotalSeconds
        };
    }

    public SessionResult? ExchangeSession(string? challengeId, string? deviceId, string? signatureBase64,
        ProbeIdentity identity, DeviceSignatureVerifier verifyDeviceSignature) =>
        ExchangeSessionDetailed(challengeId, deviceId, signatureBase64, identity, verifyDeviceSignature).Session;

    public SessionExchangeAttempt ExchangeSessionDetailed(string? challengeId, string? deviceId,
        string? signatureBase64, ProbeIdentity identity, DeviceSignatureVerifier verifyDeviceSignature)
    {
        if (string.IsNullOrEmpty(challengeId) || string.IsNullOrWhiteSpace(deviceId) ||
            string.IsNullOrWhiteSpace(signatureBase64) || signatureBase64.Length > 256)
        {
            return new SessionExchangeAttempt(SessionExchangeStatus.Unauthorized, null);
        }

        var now = _clock.GetUtcNow();
        Challenge? entry;
        lock (_gate)
        {
            PruneExpiredLocked(now);

            // Single-use regardless of outcome: the challenge is gone the moment it is looked up.
            if (!_challenges.Remove(challengeId, out entry) || now >= entry.ExpiresAtUtc)
            {
                return new SessionExchangeAttempt(SessionExchangeStatus.ChallengeExpired, null);
            }

            if (!string.Equals(entry.DeviceId, deviceId, StringComparison.Ordinal))
            {
                return new SessionExchangeAttempt(SessionExchangeStatus.Unauthorized, null);
            }
        }

        byte[] signatureBytes;
        byte[] serverPinBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(signatureBase64);
            serverPinBytes = Convert.FromBase64String(identity.ServerPublicKeyPin);
        }
        catch (FormatException)
        {
            return new SessionExchangeAttempt(SessionExchangeStatus.Unauthorized, null);
        }

        var transcript = BuildClientChallengeTranscript(deviceId!, entry.ClientNonceBytes,
            entry.ServerNonceBytes, serverPinBytes);
        if (!verifyDeviceSignature(deviceId!, transcript, signatureBytes))
        {
            return new SessionExchangeAttempt(SessionExchangeStatus.Unauthorized, null);
        }

        var issuedAt = _clock.GetUtcNow();
        var sessionToken = NewSecret(32);
        var wsTicket = NewSecret(32);
        lock (_gate)
        {
            _sessions[sessionToken] = new Session
            {
                DeviceId = deviceId!,
                ExpiresAtUtc = issuedAt + SessionLifetime
            };
            _wsTickets[wsTicket] = new WsTicket
            {
                DeviceId = deviceId!,
                ClientNonceBytes = entry.ClientNonceBytes,
                ServerNonceBytes = entry.ServerNonceBytes,
                ExpiresAtUtc = issuedAt + WsTicketLifetime
            };
        }

        return new SessionExchangeAttempt(SessionExchangeStatus.Issued, new SessionResult
        {
            SessionToken = sessionToken,
            ExpiresInSeconds = (int)SessionLifetime.TotalSeconds,
            WsTicket = wsTicket,
            WsTicketExpiresInSeconds = (int)WsTicketLifetime.TotalSeconds
        });
    }

    public WsTicketResult? IssueWsTicketFromSession(string? sessionToken, string? clientNonceHex)
    {
        if (string.IsNullOrEmpty(sessionToken))
        {
            return null;
        }

        var clientNonceBytes = TryParseHex32(clientNonceHex, out var parsed) ? parsed : new byte[32];
        var serverNonceBytes = RandomNumberGenerator.GetBytes(32);
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            PruneExpiredLocked(now);

            if (!_sessions.TryGetValue(sessionToken, out var session) || now >= session.ExpiresAtUtc)
            {
                return null;
            }

            var wsTicket = NewSecret(32);
            _wsTickets[wsTicket] = new WsTicket
            {
                DeviceId = session.DeviceId,
                ClientNonceBytes = clientNonceBytes,
                ServerNonceBytes = serverNonceBytes,
                ExpiresAtUtc = now + WsTicketLifetime
            };

            return new WsTicketResult
            {
                WsTicket = wsTicket,
                ServerNonceHex = Convert.ToHexString(serverNonceBytes).ToLowerInvariant(),
                ExpiresInSeconds = (int)WsTicketLifetime.TotalSeconds
            };
        }
    }

    /// <summary>
    /// Mints a single-use WebSocket ticket for a device that authenticated by other means (e.g. a legacy
    /// symmetric credential), so it can still present a short-lived <c>?ticket=</c> for the control socket.
    /// </summary>
    public WsTicketResult? IssueWsTicketForDevice(string deviceId, string? clientNonceHex)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        var clientNonceBytes = TryParseHex32(clientNonceHex, out var parsed) ? parsed : new byte[32];
        var serverNonceBytes = RandomNumberGenerator.GetBytes(32);
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            PruneExpiredLocked(now);

            var wsTicket = NewSecret(32);
            _wsTickets[wsTicket] = new WsTicket
            {
                DeviceId = deviceId,
                ClientNonceBytes = clientNonceBytes,
                ServerNonceBytes = serverNonceBytes,
                ExpiresAtUtc = now + WsTicketLifetime
            };

            return new WsTicketResult
            {
                WsTicket = wsTicket,
                ServerNonceHex = Convert.ToHexString(serverNonceBytes).ToLowerInvariant(),
                ExpiresInSeconds = (int)WsTicketLifetime.TotalSeconds
            };
        }
    }

    public string? ResolveSessionDeviceId(string? sessionToken)
    {
        if (string.IsNullOrEmpty(sessionToken))
        {
            return null;
        }

        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionToken, out var session))
            {
                return null;
            }

            if (now >= session.ExpiresAtUtc)
            {
                _sessions.Remove(sessionToken);
                return null;
            }

            return session.DeviceId;
        }
    }

    public bool TryConsumeWsTicket(string? ticket, ProbeIdentity identity, out string? deviceId,
        out string? serverPublicKey, out string? serverProof)
    {
        deviceId = null;
        serverPublicKey = null;
        serverProof = null;
        if (string.IsNullOrEmpty(ticket))
        {
            return false;
        }

        var now = _clock.GetUtcNow();
        WsTicket? entry;
        lock (_gate)
        {
            // Single-use: the ticket is removed whether or not it turns out to be usable.
            if (!_wsTickets.Remove(ticket, out entry) || now >= entry.ExpiresAtUtc)
            {
                return false;
            }
        }

        var transcript = BuildWsHelloTranscript(entry.DeviceId, entry.ClientNonceBytes, entry.ServerNonceBytes);
        var (_, publicKey, signature) = identity.SignServerAuth(transcript);
        deviceId = entry.DeviceId;
        serverPublicKey = publicKey;
        serverProof = signature;
        return true;
    }

    public void RevokeDevice(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        lock (_gate)
        {
            foreach (var key in _challenges
                         .Where(pair => string.Equals(pair.Value.DeviceId, deviceId, StringComparison.Ordinal))
                         .Select(pair => pair.Key)
                         .ToList())
            {
                _challenges.Remove(key);
            }

            foreach (var key in _sessions
                         .Where(pair => string.Equals(pair.Value.DeviceId, deviceId, StringComparison.Ordinal))
                         .Select(pair => pair.Key)
                         .ToList())
            {
                _sessions.Remove(key);
            }

            foreach (var key in _wsTickets
                         .Where(pair => string.Equals(pair.Value.DeviceId, deviceId, StringComparison.Ordinal))
                         .Select(pair => pair.Key)
                         .ToList())
            {
                _wsTickets.Remove(key);
            }
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        foreach (var key in _challenges
                     .Where(pair => now >= pair.Value.ExpiresAtUtc)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _challenges.Remove(key);
        }

        foreach (var key in _sessions
                     .Where(pair => now >= pair.Value.ExpiresAtUtc)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _sessions.Remove(key);
        }

        foreach (var key in _wsTickets
                     .Where(pair => now >= pair.Value.ExpiresAtUtc)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _wsTickets.Remove(key);
        }
    }

    private void EvictOldestLocked()
    {
        if (_challenges.Count == 0)
        {
            return;
        }

        KeyValuePair<string, Challenge>? oldest = null;
        foreach (var pair in _challenges)
        {
            if (oldest is null || pair.Value.ExpiresAtUtc < oldest.Value.Value.ExpiresAtUtc)
            {
                oldest = pair;
            }
        }

        if (oldest is not null)
        {
            _challenges.Remove(oldest.Value.Key);
        }
    }

    private static bool TryParseHex32(string? hex, out byte[] bytes)
    {
        bytes = [];
        if (hex is null || hex.Length != 64)
        {
            return false;
        }

        try
        {
            var parsed = Convert.FromHexString(hex);
            if (parsed.Length != 32)
            {
                return false;
            }

            bytes = parsed;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string NewSecret(int size) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(size))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class Challenge
    {
        public string ChallengeId { get; init; } = string.Empty;
        public string DeviceId { get; init; } = string.Empty;
        public byte[] ClientNonceBytes { get; init; } = [];
        public byte[] ServerNonceBytes { get; init; } = [];
        public string RemoteIp { get; init; } = string.Empty;
        public DateTimeOffset ExpiresAtUtc { get; init; }
    }

    private sealed class Session
    {
        public string DeviceId { get; init; } = string.Empty;
        public DateTimeOffset ExpiresAtUtc { get; init; }
    }

    private sealed class WsTicket
    {
        public string DeviceId { get; init; } = string.Empty;
        public byte[] ClientNonceBytes { get; init; } = [];
        public byte[] ServerNonceBytes { get; init; } = [];
        public DateTimeOffset ExpiresAtUtc { get; init; }
    }
}

public sealed class ChallengeResult
{
    public bool RateLimited { get; init; }
    public string ChallengeId { get; init; } = string.Empty;
    public string ServerNonceHex { get; init; } = string.Empty;
    public string ServerAlgorithm { get; init; } = string.Empty;
    public string ServerPublicKey { get; init; } = string.Empty;
    public string ServerSignature { get; init; } = string.Empty;
    public int ExpiresInSeconds { get; init; }
}

public sealed class SessionResult
{
    public string SessionToken { get; init; } = string.Empty;
    public int ExpiresInSeconds { get; init; }
    public string WsTicket { get; init; } = string.Empty;
    public int WsTicketExpiresInSeconds { get; init; }
}

public sealed class WsTicketResult
{
    public string WsTicket { get; init; } = string.Empty;
    public string ServerNonceHex { get; init; } = string.Empty;
    public int ExpiresInSeconds { get; init; }
}
