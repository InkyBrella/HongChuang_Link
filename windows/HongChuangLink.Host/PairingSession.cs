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

    public static TimeSpan InvitationLifetime { get; } = TimeSpan.FromMinutes(2);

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

    private static string NewSecret(int size) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(size))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
