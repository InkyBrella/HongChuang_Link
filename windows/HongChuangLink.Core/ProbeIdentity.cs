using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HongChuangLink.Core;

public sealed class ProbeIdentity : IDisposable
{
    private readonly object _certificateGate = new();
    private readonly ECDsa? _serverKey;
    private readonly IPAddress? _address;
    private readonly TimeProvider _clock;
    private X509Certificate2 _serverCertificate;
    private X509Certificate2? _previousServerCertificate;
    private bool _disposed;

    private ProbeIdentity(X509Certificate2 authority, X509Certificate2 serverCertificate, string serverId,
        IReadOnlyList<string>? replacedIdentityFiles = null, ECDsa? serverKey = null, IPAddress? address = null,
        TimeProvider? clock = null)
    {
        Authority = authority;
        _serverCertificate = serverCertificate;
        ServerId = serverId;
        ReplacedIdentityFiles = replacedIdentityFiles ?? [];
        _serverKey = serverKey;
        _address = address;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// How long an issued server certificate is valid.
    /// </summary>
    public static TimeSpan ServerCertificateLifetime { get; } = TimeSpan.FromHours(12);

    /// <summary>
    /// A persistent identity issues a new server certificate once the current one has less than this left.
    /// </summary>
    public static TimeSpan ServerCertificateRenewalMargin { get; } = TimeSpan.FromHours(1);

    public X509Certificate2 Authority { get; }

    /// <summary>
    /// The server certificate issued most recently. Hosts that stay up should present
    /// <see cref="GetCurrentServerCertificate"/> to each new connection instead of holding on to this value.
    /// </summary>
    public X509Certificate2 ServerCertificate
    {
        get
        {
            lock (_certificateGate)
            {
                return _serverCertificate;
            }
        }
    }

    public string ServerId { get; }

    /// <summary>
    /// Identity files that existed but could not be read, and were therefore replaced by new keys. Each entry
    /// is where the unreadable file was kept. When this is not empty, devices paired with the previous
    /// identity can no longer verify this host and have to pair again.
    /// </summary>
    public IReadOnlyList<string> ReplacedIdentityFiles { get; }

    public string CaDerBase64 => Convert.ToBase64String(Authority.RawData);

    public string ServerPublicKeyPin =>
        Convert.ToBase64String(SHA256.HashData(ServerCertificate.PublicKey.ExportSubjectPublicKeyInfo()));

    /// <summary>
    /// Signs <paramref name="message"/> with the key behind the current server certificate and returns the
    /// algorithm name, the subject public key info (base64) that verifies it, and the signature (base64).
    /// Persistent identities sign with the long-lived server key; one-shot identities sign with the
    /// private key held by the certificate.
    /// </summary>
    public (string Algorithm, string PublicKeySpkiBase64, string SignatureBase64) SignServerAuth(
        ReadOnlySpan<byte> message)
    {
        lock (_certificateGate)
        {
            var cert = _serverCertificate;
            var spkiBase64 = Convert.ToBase64String(cert.PublicKey.ExportSubjectPublicKeyInfo());

            if (_serverKey is not null)
            {
                var signature = _serverKey.SignData(message, HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence);
                return ("ECDSA_P256_SHA256", spkiBase64, Convert.ToBase64String(signature));
            }

            if (cert.GetECDsaPrivateKey() is { } ecdsa)
            {
                using (ecdsa)
                {
                    var signature = ecdsa.SignData(message, HashAlgorithmName.SHA256,
                        DSASignatureFormat.Rfc3279DerSequence);
                    return ("ECDSA_P256_SHA256", spkiBase64, Convert.ToBase64String(signature));
                }
            }

            if (cert.GetRSAPrivateKey() is { } rsa)
            {
                using (rsa)
                {
                    var signature = rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    return ("RSA_PKCS1_SHA256", spkiBase64, Convert.ToBase64String(signature));
                }
            }

            throw new InvalidOperationException("Server identity does not hold a signing key.");
        }
    }

    public static ProbeIdentity Create(IPAddress certificateAddress) =>
        Create(certificateAddress, compact: false);

    public static ProbeIdentity CreateForPairing(IPAddress certificateAddress) =>
        Create(certificateAddress, compact: true);

    /// <summary>
    /// Returns the server certificate to present to a new connection. A persistent identity signs its server
    /// key again once the current certificate is within <see cref="ServerCertificateRenewalMargin"/> of
    /// expiry, so a host that stays up longer than one certificate lifetime keeps accepting connections.
    /// The key is unchanged, so the public-key pin held by paired devices stays valid. One-shot identities
    /// return their only certificate.
    /// </summary>
    public X509Certificate2 GetCurrentServerCertificate()
    {
        lock (_certificateGate)
        {
            if (_disposed || _serverKey is null || _address is null)
            {
                return _serverCertificate;
            }

            var now = _clock.GetUtcNow();
            if (now.UtcDateTime >= _serverCertificate.NotAfter.ToUniversalTime() - ServerCertificateRenewalMargin)
            {
                var renewed = IssueServerCertificate(Authority, _serverKey, _address, now);

                // A handshake in flight may still hold the outgoing certificate, so it is released one renewal later.
                DisposeServerCertificate(_previousServerCertificate);
                _previousServerCertificate = _serverCertificate;
                _serverCertificate = renewed;
            }

            return _serverCertificate;
        }
    }

    /// <summary>
    /// Loads (or first-time creates) a long-lived ECDSA P-256 root CA and stable server identifier from
    /// <paramref name="stateDirectory"/>, then issues a short-lived server certificate carrying the current
    /// <paramref name="address"/> as an IP SAN. Paired clients keep trusting the same CA across host restarts,
    /// port changes, and IP changes (once they refresh the address). The certificate is reissued while the
    /// host runs; see <see cref="GetCurrentServerCertificate"/>. <paramref name="clock"/> is for tests.
    /// </summary>
    public static ProbeIdentity CreateOrLoadPersistent(IPAddress address, string stateDirectory,
        TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(stateDirectory))
        {
            throw new ArgumentException("A state directory is required.", nameof(stateDirectory));
        }

        var root = Path.GetFullPath(stateDirectory);
        var identityRoot = Path.Combine(root, "identity");
        Directory.CreateDirectory(identityRoot);

        var replaced = new List<string>();
        var authority = LoadOrCreateAuthority(Path.Combine(identityRoot, "ca.pfx.enc"), replaced);
        try
        {
            var serverId = LoadOrCreateServerId(Path.Combine(identityRoot, "server-id.txt"));
            var serverKey = LoadOrCreateServerKey(Path.Combine(identityRoot, "server-key.enc"), replaced);
            try
            {
                // The identity keeps the server key so it can sign the next certificate without a restart.
                var time = clock ?? TimeProvider.System;
                var server = IssueServerCertificate(authority, serverKey, address, time.GetUtcNow());
                return new ProbeIdentity(authority, server, serverId, replaced, serverKey, address, time);
            }
            catch
            {
                serverKey.Dispose();
                throw;
            }
        }
        catch
        {
            authority.Dispose();
            throw;
        }
    }

    private static ECDsa LoadOrCreateServerKey(string path, List<string> replaced)
    {
        if (File.Exists(path))
        {
            try
            {
                var protectedBytes = File.ReadAllBytes(path);
                var pkcs8 = Dpapi.Unprotect(protectedBytes);
                try
                {
                    var key = ECDsa.Create();
                    key.ImportPkcs8PrivateKey(pkcs8, out _);
                    return key;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pkcs8);
                }
            }
            catch (Exception error) when (error is IOException or CryptographicException or UnauthorizedAccessException)
            {
                // The persisted key is unusable. Keep the file for inspection and continue with a new key;
                // the public-key pin changes, which the caller reports through ReplacedIdentityFiles.
                replaced.Add(StateFile.SetAside(path) ?? path);
            }
        }

        var created = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var pkcs8 = created.ExportPkcs8PrivateKey();
            try
            {
                var encrypted = Dpapi.Protect(pkcs8);
                StateFile.WriteAtomically(path, encrypted);
                CryptographicOperations.ZeroMemory(encrypted);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs8);
            }

            return created;
        }
        catch
        {
            created.Dispose();
            throw;
        }
    }

    private static X509Certificate2 LoadOrCreateAuthority(string path, List<string> replaced)
    {
        if (File.Exists(path))
        {
            try
            {
                var protectedBytes = File.ReadAllBytes(path);
                var pfx = Dpapi.Unprotect(protectedBytes);
                try
                {
                    return X509CertificateLoader.LoadPkcs12(pfx, string.Empty,
                        X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pfx);
                }
            }
            catch (Exception error) when (error is IOException or CryptographicException or UnauthorizedAccessException)
            {
                // The persisted authority is unusable. Keep the file for inspection and continue with a new
                // authority; paired devices stop trusting this host, which the caller reports through
                // ReplacedIdentityFiles.
                replaced.Add(StateFile.SetAside(path) ?? path);
            }
        }

        var now = DateTimeOffset.UtcNow;
        using var authorityEc = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=HongChuang-Link Root CA", authorityEc, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));
        using var selfSigned = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(20));

        // The PFX carries an empty password; DPAPI protects it at rest.
        var plainPfx = selfSigned.Export(X509ContentType.Pfx, string.Empty);
        try
        {
            var encrypted = Dpapi.Protect(plainPfx);
            StateFile.WriteAtomically(path, encrypted);
            CryptographicOperations.ZeroMemory(encrypted);
            return X509CertificateLoader.LoadPkcs12(plainPfx, string.Empty,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainPfx);
        }
    }

    private static string LoadOrCreateServerId(string path)
    {
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length is > 0 and <= 128)
            {
                return existing;
            }
        }

        var serverId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        StateFile.WriteAtomically(path, Encoding.UTF8.GetBytes(serverId));
        return serverId;
    }

    private static X509Certificate2 IssueServerCertificate(X509Certificate2 authority, ECDsa serverKey,
        IPAddress address, DateTimeOffset now)
    {
        var serverRequest = new CertificateRequest($"CN={address}", serverKey, HashAlgorithmName.SHA256);
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        serverRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        serverRequest.CertificateExtensions.Add(names.Build());

        var serial = RandomNumberGenerator.GetBytes(16);
        using var server = serverRequest.Create(authority, now.AddMinutes(-5), now + ServerCertificateLifetime, serial);

        if (!OperatingSystem.IsWindows())
        {
            return server.CopyWithPrivateKey(serverKey);
        }

        using var withKey = server.CopyWithPrivateKey(serverKey);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var pfx = withKey.Export(X509ContentType.Pfx, password);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private static ProbeIdentity Create(IPAddress certificateAddress, bool compact)
    {
        var now = DateTimeOffset.UtcNow;
        using var authorityRsa = compact ? null : RSA.Create(2048);
        using var authorityEc = compact ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : null;
        var authorityRequest = authorityEc is not null
            ? new CertificateRequest("CN=HongChuang-Link Pairing CA", authorityEc, HashAlgorithmName.SHA256)
            : new CertificateRequest("CN=HongChuang-Link M0 Test CA", authorityRsa!, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
        authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, critical: true));
        authorityRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        authorityRequest.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(authorityRequest.PublicKey, critical: false));

        using var authority = authorityRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        using var serverRsa = compact ? null : RSA.Create(2048);
        using var serverEc = compact ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : null;
        var serverRequest = serverEc is not null
            ? new CertificateRequest($"CN={certificateAddress}", serverEc, HashAlgorithmName.SHA256)
            : new CertificateRequest($"CN={certificateAddress}", serverRsa!, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        serverRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                compact ? X509KeyUsageFlags.DigitalSignature :
                    X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(certificateAddress);
        serverRequest.CertificateExtensions.Add(names.Build());

        using var server = serverRequest.Create(authority, now.AddMinutes(-5), now.AddHours(12),
            RandomNumberGenerator.GetBytes(16));
        var serverId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (!OperatingSystem.IsWindows())
        {
            return new ProbeIdentity(X509CertificateLoader.LoadCertificate(authority.RawData),
                serverEc is not null ? server.CopyWithPrivateKey(serverEc) : server.CopyWithPrivateKey(serverRsa!), serverId);
        }

        // Schannel requires a CNG key container handle during the TLS handshake; the temporary container is
        // explicitly deleted when the certificate is rotated or the identity is disposed.
        using var withKey = serverEc is not null ? server.CopyWithPrivateKey(serverEc) : server.CopyWithPrivateKey(serverRsa!);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var pfx = withKey.Export(X509ContentType.Pfx, password);
        try
        {
            return new ProbeIdentity(X509CertificateLoader.LoadCertificate(authority.RawData),
                X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet), serverId);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private static void DisposeServerCertificate(X509Certificate2? certificate)
    {
        if (certificate is null)
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (certificate.GetECDsaPrivateKey() is ECDsaCng ecCng)
                {
                    using (ecCng)
                    {
                        if (!ecCng.Key.IsEphemeral)
                        {
                            ecCng.Key.Delete();
                        }
                    }
                }
                else if (certificate.GetRSAPrivateKey() is RSACng rsaCng)
                {
                    using (rsaCng)
                    {
                        if (!rsaCng.Key.IsEphemeral)
                        {
                            rsaCng.Key.Delete();
                        }
                    }
                }
            }
            catch (CryptographicException)
            {
            }
        }

        certificate.Dispose();
    }

    public void Dispose()
    {
        lock (_certificateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeServerCertificate(_previousServerCertificate);
            DisposeServerCertificate(_serverCertificate);
            _serverKey?.Dispose();
        }

        Authority.Dispose();
    }
}
