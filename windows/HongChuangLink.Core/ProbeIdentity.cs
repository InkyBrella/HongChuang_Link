using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HongChuangLink.Core;

public sealed class ProbeIdentity : IDisposable
{
    public const string TierTpm2 = "tpm2";
    public const string TierDpapi = "dpapi";
    public const string TierEphemeral = "ephemeral";

    private const string PlatformCryptoProvider = "Microsoft Platform Crypto Provider";
    private const string ActiveLeafLedgerFileName = "active-leaf-cng.txt";

    private static readonly object LeafLedgerIoGate = new();

    private readonly object _certificateGate = new();
    private readonly ECDsa? _serverKey;
    private readonly IPAddress? _address;
    private readonly TimeProvider _clock;
    private readonly IDisposable? _authorityKey;
    private readonly string? _leafLedgerPath;
    private readonly HashSet<string> _ownedLeafContainers = new(StringComparer.Ordinal);
    private X509Certificate2 _serverCertificate;
    private X509Certificate2? _previousServerCertificate;
    private bool _disposed;

    private ProbeIdentity(X509Certificate2 authority, X509Certificate2 serverCertificate, string serverId,
        IReadOnlyList<string>? replacedIdentityFiles = null, ECDsa? serverKey = null, IPAddress? address = null,
        TimeProvider? clock = null, string keyStorageTier = TierEphemeral, IDisposable? authorityKey = null,
        string? leafLedgerPath = null, string? initialLeafContainer = null)
    {
        Authority = authority;
        _serverCertificate = serverCertificate;
        ServerId = serverId;
        ReplacedIdentityFiles = replacedIdentityFiles ?? [];
        _serverKey = serverKey;
        _address = address;
        _clock = clock ?? TimeProvider.System;
        KeyStorageTier = keyStorageTier;
        _authorityKey = authorityKey;
        _leafLedgerPath = leafLedgerPath;
        if (!string.IsNullOrWhiteSpace(initialLeafContainer))
        {
            _ownedLeafContainers.Add(initialLeafContainer);
        }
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
    /// Where the root CA private key lives: <see cref="TierTpm2"/>, <see cref="TierDpapi"/>, or
    /// <see cref="TierEphemeral"/> for the in-memory one-shot identities.
    /// </summary>
    public string KeyStorageTier { get; }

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
                var renewedContainer = TryGetLeafContainerName(renewed);
                if (_leafLedgerPath is not null && renewedContainer is not null)
                {
                    _ownedLeafContainers.Add(renewedContainer);
                    RegisterLeafContainerInLedger(_leafLedgerPath, renewedContainer);
                }

                var outgoingContainer = TryGetLeafContainerName(_previousServerCertificate);

                // A handshake in flight may still hold the outgoing certificate, so it is released one renewal later.
                DisposeServerCertificate(_previousServerCertificate);
                if (_leafLedgerPath is not null && outgoingContainer is not null)
                {
                    var currentContainer = TryGetLeafContainerName(_serverCertificate);
                    if (!string.Equals(outgoingContainer, renewedContainer, StringComparison.Ordinal) &&
                        !string.Equals(outgoingContainer, currentContainer, StringComparison.Ordinal))
                    {
                        _ownedLeafContainers.Remove(outgoingContainer);
                        UnregisterLeafContainersFromLedger(_leafLedgerPath, [outgoingContainer]);
                    }
                }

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
        TimeProvider? clock = null, bool preferHardwareRoot = false)
    {
        if (string.IsNullOrWhiteSpace(stateDirectory))
        {
            throw new ArgumentException("A state directory is required.", nameof(stateDirectory));
        }

        SweepOrphanLeafContainers(stateDirectory);

        var root = Path.GetFullPath(stateDirectory);
        var identityRoot = Path.Combine(root, "identity");
        var leafLedgerPath = Path.Combine(identityRoot, ActiveLeafLedgerFileName);
        Directory.CreateDirectory(identityRoot);

        var replaced = new List<string>();
        var (authority, tier, authorityKey, createdFreshTpmRoot) =
            LoadOrCreateAuthority(identityRoot, root, replaced, preferHardwareRoot);
        try
        {
            var serverId = LoadOrCreateServerId(Path.Combine(identityRoot, "server-id.txt"));
            var serverKey = LoadOrCreateServerKey(Path.Combine(identityRoot, "server-key.enc"), replaced);
            try
            {
                // The identity keeps the server key so it can sign the next certificate without a restart.
                var time = clock ?? TimeProvider.System;
                var now = time.GetUtcNow();
                X509Certificate2 server;
                try
                {
                    server = IssueServerCertificate(authority, serverKey, address, now);
                }
                catch (CryptographicException) when (tier == TierTpm2)
                {
                    // Retry once after a brief backoff in case the TPM provider experienced a transient busy error.
                    Thread.Sleep(50);
                    now = time.GetUtcNow();
                    try
                    {
                        server = IssueServerCertificate(authority, serverKey, address, now);
                    }
                    catch (CryptographicException)
                    {
                        // NEVER delete an already-established TPM root CA or downgrade to DPAPI on a transient
                        // startup error, as doing so would irreversibly invalidate every paired phone's trust anchor.
                        // Only fall back to DPAPI when this TPM root was freshly minted during this exact call and
                        // has never been paired with any device.
                        if (!createdFreshTpmRoot)
                        {
                            throw;
                        }

                        authority.Dispose();
                        authorityKey?.Dispose();
                        authorityKey = null;

                        TryDeletePersistentHardwareKey(root);
                        var setAsideTpmCa = StateFile.SetAside(Path.Combine(identityRoot, "ca-tpm.cer"));
                        if (setAsideTpmCa is not null)
                        {
                            replaced.Add(setAsideTpmCa);
                        }

                        authority = CreateDpapiAuthority(Path.Combine(identityRoot, "ca.pfx.enc"));
                        tier = TierDpapi;
                        now = time.GetUtcNow();
                        server = IssueServerCertificate(authority, serverKey, address, now);
                    }
                }

                var initialLeafContainer = TryGetLeafContainerName(server);
                RegisterLeafContainerInLedger(leafLedgerPath, initialLeafContainer);

                return new ProbeIdentity(authority, server, serverId, replaced, serverKey, address, time, tier,
                    authorityKey, leafLedgerPath, initialLeafContainer);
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
            authorityKey?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 清扫上次进程异常终止遗留在当前用户软件密钥存储提供程序中的孤儿叶证书 CNG 容器，并清理账本文件。
    /// </summary>
    /// <param name="stateDirectory">持久化状态根目录。</param>
    /// <returns>本次成功删除的孤儿 CNG 容器数量。</returns>
    public static int SweepOrphanLeafContainers(string stateDirectory)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(stateDirectory))
        {
            return 0;
        }

        string ledgerPath;
        try
        {
            ledgerPath = Path.Combine(Path.GetFullPath(stateDirectory), "identity", ActiveLeafLedgerFileName);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return 0;
        }

        lock (LeafLedgerIoGate)
        {
            if (!File.Exists(ledgerPath))
            {
                return 0;
            }

            string[] lines;
            try
            {
                lines = File.ReadAllLines(ledgerPath, Encoding.UTF8);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return 0;
            }

            var deletedCount = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawLine in lines)
            {
                var containerName = rawLine.Trim();
                if (containerName.Length == 0 || !seen.Add(containerName))
                {
                    continue;
                }

                try
                {
                    using var key = CngKey.Open(containerName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
                    key.Delete();
                    deletedCount++;
                }
                catch (Exception error) when (error is CryptographicException or UnauthorizedAccessException or
                    PlatformNotSupportedException)
                {
                    // 容器已不存在或无访问权限时安全忽略。
                }
            }

            TryDeleteOrClearLeafLedgerLocked(ledgerPath);
            return deletedCount;
        }
    }

    /// <summary>
    /// Deterministic CNG key container name for the TPM-backed root CA, scoped to the state directory so two
    /// installations on one machine never share a key.
    /// </summary>
    public static string GetHardwareAuthorityKeyName(string stateDirectory)
    {
        var normalized = Path.GetFullPath(stateDirectory).ToUpperInvariant();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "HongChuangLink-RootCA-" + Convert.ToHexStringLower(digest)[..24];
    }

    /// <summary>
    /// Removes the TPM-backed root CA key for <paramref name="stateDirectory"/> if one exists. Returns true when
    /// a key was deleted. Intended for explicit teardown (uninstall or tests), never for normal shutdown.
    /// </summary>
    public static bool TryDeletePersistentHardwareKey(string stateDirectory)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(stateDirectory))
        {
            return false;
        }

        try
        {
            var keyName = GetHardwareAuthorityKeyName(stateDirectory);
            var provider = new CngProvider(PlatformCryptoProvider);
            if (!CngKey.Exists(keyName, provider))
            {
                return false;
            }

            using var key = CngKey.Open(keyName, provider);
            key.Delete();
            return true;
        }
        catch (Exception error) when (error is CryptographicException or PlatformNotSupportedException or
            UnauthorizedAccessException)
        {
            return false;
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

    private static (X509Certificate2 Authority, string Tier, IDisposable? AuthorityKey, bool CreatedFreshTpmRoot)
        LoadOrCreateAuthority(string identityRoot, string stateDirectory, List<string> replaced, bool preferHardwareRoot)
    {
        var caPfxPath = Path.Combine(identityRoot, "ca.pfx.enc");
        var tpmCerPath = Path.Combine(identityRoot, "ca-tpm.cer");

        // A DPAPI-protected PFX that is already on disk always wins, so devices paired before the hardware
        // tier existed keep trusting this host.
        if (File.Exists(caPfxPath))
        {
            var loaded = LoadDpapiAuthority(caPfxPath, replaced);
            return (loaded, TierDpapi, null, false);
        }

        var hadExistingTpmCert = File.Exists(tpmCerPath);
        if (hadExistingTpmCert || (preferHardwareRoot && OperatingSystem.IsWindows()))
        {
            try
            {
                var tpm = LoadOrCreateTpmAuthority(tpmCerPath, stateDirectory, replaced);
                if (tpm is { } authority)
                {
                    return (authority.Certificate, TierTpm2, authority.Key, authority.CreatedFresh);
                }
            }
            catch (Exception error) when (!hadExistingTpmCert &&
                error is CryptographicException or PlatformNotSupportedException or
                    UnauthorizedAccessException or NotSupportedException)
            {
                // Fresh install with no usable TPM provider: fall through cleanly to DPAPI.
                // If ca-tpm.cer already existed on disk, do NOT silently wipe/downgrade to DPAPI on transient errors.
            }
        }

        var created = CreateDpapiAuthority(caPfxPath);
        return (created, TierDpapi, null, false);
    }

    private static (X509Certificate2 Certificate, IDisposable Key, bool CreatedFresh)? LoadOrCreateTpmAuthority(
        string tpmCerPath, string stateDirectory, List<string> replaced)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var keyName = GetHardwareAuthorityKeyName(stateDirectory);
        var provider = new CngProvider(PlatformCryptoProvider);

        CngKey? existing = null;
        var keyExists = false;
        try
        {
            keyExists = CngKey.Exists(keyName, provider);
        }
        catch (CryptographicException) when (!File.Exists(tpmCerPath))
        {
            // Fresh installation without usable PCP: let LoadOrCreateAuthority fall back to DPAPI.
            throw;
        }

        if (keyExists)
        {
            // If the TPM key exists on the system, propagate transient CryptographicException instead of
            // misclassifying it as "key deleted" and wiping ca-tpm.cer / all paired devices.
            existing = CngKey.Open(keyName, provider);
        }

        if (File.Exists(tpmCerPath))
        {
            if (existing is not null)
            {
                using (existing)
                {
                    // Transient IO / ACL locks while reading ca-tpm.cer must NOT delete the TPM key.
                    var certBytes = File.ReadAllBytes(tpmCerPath);

                    X509Certificate2? published = null;
                    try
                    {
                        published = X509CertificateLoader.LoadCertificate(certBytes);
                    }
                    catch (Exception error) when (error is CryptographicException or FormatException)
                    {
                        published = null;
                    }

                    if (published is not null)
                    {
                        using (published)
                        {
                            // ECDsaCng(CngKey) duplicates the native handle; using(existing) and using(published)
                            // guarantee zero native CNG/X509 handle leaks on both success and failure paths.
                            var ecdsa = new ECDsaCng(existing);
                            try
                            {
                                return (published.CopyWithPrivateKey(ecdsa), ecdsa, false);
                            }
                            catch
                            {
                                ecdsa.Dispose();
                                throw;
                            }
                        }
                    }

                    // The published certificate bytes are genuinely malformed; make room for a fresh one
                    // while keeping the corrupt file set aside for inspection.
                    existing.Delete();
                    replaced.Add(StateFile.SetAside(tpmCerPath) ?? tpmCerPath);
                }

                existing = null;
            }
            else
            {
                // CngKey.Exists explicitly confirmed the TPM key is gone, so the orphaned certificate can never sign.
                replaced.Add(StateFile.SetAside(tpmCerPath) ?? tpmCerPath);
            }
        }

        if (existing is not null)
        {
            // A key from an earlier wiped state directory would not match a freshly written certificate.
            using (existing)
            {
                existing.Delete();
            }
        }

        using var createdKey = CngKey.Create(CngAlgorithm.ECDsaP256, keyName, new CngKeyCreationParameters
        {
            Provider = provider,
            KeyUsage = CngKeyUsages.Signing,
            ExportPolicy = CngExportPolicies.None
        });

        ECDsaCng? authorityEc = null;
        X509Certificate2? selfSigned = null;
        try
        {
            authorityEc = new ECDsaCng(createdKey);
            var now = DateTimeOffset.UtcNow;
            var request = new CertificateRequest("CN=HongChuang-Link Root CA", authorityEc, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, critical: true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

            selfSigned = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(20));
            StateFile.WriteAtomically(tpmCerPath, selfSigned.RawData);
            return (selfSigned, authorityEc, true);
        }
        catch
        {
            selfSigned?.Dispose();
            authorityEc?.Dispose();
            try
            {
                createdKey.Delete();
            }
            catch (CryptographicException)
            {
            }

            throw;
        }
    }

    private static X509Certificate2 LoadDpapiAuthority(string path, List<string> replaced)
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

        return CreateDpapiAuthority(path);
    }

    private static X509Certificate2 CreateDpapiAuthority(string path)
    {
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
        var notBefore = now.AddMinutes(-5);
        var issuerNotBefore = new DateTimeOffset(authority.NotBefore.ToUniversalTime());
        if (notBefore < issuerNotBefore)
        {
            notBefore = issuerNotBefore;
        }

        var notAfter = now + ServerCertificateLifetime;
        if (notAfter <= notBefore)
        {
            notAfter = notBefore + ServerCertificateLifetime;
        }

        using var server = serverRequest.Create(authority, notBefore, notAfter, serial);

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

    private static string? TryGetLeafContainerName(X509Certificate2? certificate)
    {
        if (!OperatingSystem.IsWindows() || certificate is null)
        {
            return null;
        }

        try
        {
            using var privateKey = certificate.GetECDsaPrivateKey();
            if (privateKey is ECDsaCng ecCng && !ecCng.Key.IsEphemeral)
            {
                var keyName = ecCng.Key.KeyName;
                return string.IsNullOrWhiteSpace(keyName) ? null : keyName.Trim();
            }
        }
        catch (CryptographicException)
        {
        }

        return null;
    }

    private static void RegisterLeafContainerInLedger(string? ledgerPath, string? containerName)
    {
        if (!OperatingSystem.IsWindows() ||
            string.IsNullOrWhiteSpace(ledgerPath) ||
            string.IsNullOrWhiteSpace(containerName))
        {
            return;
        }

        lock (LeafLedgerIoGate)
        {
            try
            {
                var directory = Path.GetDirectoryName(ledgerPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var entries = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                if (File.Exists(ledgerPath))
                {
                    foreach (var line in File.ReadAllLines(ledgerPath, Encoding.UTF8))
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Length > 0 && seen.Add(trimmed))
                        {
                            entries.Add(trimmed);
                        }
                    }
                }

                if (seen.Add(containerName))
                {
                    entries.Add(containerName);
                }

                var content = string.Join('\n', entries) + "\n";
                StateFile.WriteAtomically(ledgerPath, Encoding.UTF8.GetBytes(content));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 账本写入失败不阻断证书签发，正常关闭路径仍会显式释放 CNG 容器。
            }
        }
    }

    private static void UnregisterLeafContainersFromLedger(string? ledgerPath,
        IReadOnlyCollection<string> containersToRemove)
    {
        if (!OperatingSystem.IsWindows() ||
            string.IsNullOrWhiteSpace(ledgerPath) ||
            containersToRemove.Count == 0)
        {
            return;
        }

        lock (LeafLedgerIoGate)
        {
            if (!File.Exists(ledgerPath))
            {
                return;
            }

            try
            {
                var removeSet = new HashSet<string>(containersToRemove, StringComparer.Ordinal);
                var remaining = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var line in File.ReadAllLines(ledgerPath, Encoding.UTF8))
                {
                    var trimmed = line.Trim();
                    if (trimmed.Length > 0 && !removeSet.Contains(trimmed) && seen.Add(trimmed))
                    {
                        remaining.Add(trimmed);
                    }
                }

                if (remaining.Count == 0)
                {
                    TryDeleteOrClearLeafLedgerLocked(ledgerPath);
                }
                else
                {
                    var content = string.Join('\n', remaining) + "\n";
                    StateFile.WriteAtomically(ledgerPath, Encoding.UTF8.GetBytes(content));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                TryDeleteOrClearLeafLedgerLocked(ledgerPath);
            }
        }
    }

    private static void TryDeleteOrClearLeafLedgerLocked(string ledgerPath)
    {
        try
        {
            if (File.Exists(ledgerPath))
            {
                File.Delete(ledgerPath);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.WriteAllText(ledgerPath, string.Empty, Encoding.UTF8);
            }
            catch (Exception innerError) when (innerError is IOException or UnauthorizedAccessException)
            {
            }
        }

        try
        {
            var tempPath = ledgerPath + ".tmp";
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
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
            _previousServerCertificate = null;
            if (_leafLedgerPath is not null && _ownedLeafContainers.Count > 0)
            {
                UnregisterLeafContainersFromLedger(_leafLedgerPath, _ownedLeafContainers);
                _ownedLeafContainers.Clear();
            }

            _serverKey?.Dispose();
            _authorityKey?.Dispose();
        }

        // The persistent TPM root CA key is left in place: it is the stable trust anchor across restarts.
        Authority.Dispose();
    }
}

/// <summary>
/// 网卡单播 IPv4 候选项分类与排序结果。
/// </summary>
public sealed record ClassifiedNetworkAddress(
    string IpAddress,
    string DisplayLabel,
    bool IsVirtualOrTunnel,
    int SortPriority)
{
    public override string ToString() => DisplayLabel;
}

/// <summary>
/// 跨平台网卡单播 IPv4 分类、虚拟/代理网卡降权排序及宿主绑定异常分类器。
/// </summary>
public static class NetworkInterfaceClassifier
{
    private const int MaxShortAdapterNameLength = 28;

    private static readonly string[] VirtualOrTunnelKeywords =
    [
        "WSL",
        "vEthernet",
        "Hyper-V",
        "VMware",
        "VirtualBox",
        "Virtual",
        "TAP",
        "TUN",
        "Wintun",
        "Tailscale",
        "ZeroTier",
        "Clash",
        "Mihomo",
        "Sing-box",
        "WireGuard",
        "VPN",
        "Radmin",
        "Hamachi",
        "Docker",
        "Npcap"
    ];

    /// <summary>
    /// 对给定网卡及其单播 IPv4 地址计算友好显示名称、虚拟/隧道属性与排序优先级。
    /// </summary>
    public static ClassifiedNetworkAddress ClassifyAddress(
        string adapterName,
        string adapterDescription,
        NetworkInterfaceType interfaceType,
        IPAddress address,
        bool hasIpv4Gateway)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (IPAddress.IsLoopback(address))
        {
            return new ClassifiedNetworkAddress(
                "127.0.0.1",
                "本机回环 (127.0.0.1) [仅本机测试]",
                IsVirtualOrTunnel: true,
                SortPriority: 3);
        }

        var safeName = (adapterName ?? string.Empty).Trim();
        var safeDescription = (adapterDescription ?? string.Empty).Trim();

        var isVirtual = interfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp or NetworkInterfaceType.Loopback ||
            ContainsVirtualKeyword(safeName) ||
            ContainsVirtualKeyword(safeDescription) ||
            IsVirtualOrProxyIpv4Range(address);

        var sortPriority = isVirtual
            ? 2
            : (hasIpv4Gateway ? 0 : 1);

        var rawShortName = safeName.Length > 0
            ? safeName
            : (safeDescription.Length > 0 ? safeDescription : "网络适配器");
        var shortName = rawShortName.Length > MaxShortAdapterNameLength
            ? string.Concat(rawShortName.AsSpan(0, MaxShortAdapterNameLength), "…")
            : rawShortName;

        var ipText = address.ToString();
        var displayLabel = isVirtual
            ? $"{shortName} ({ipText}) [虚拟/代理]"
            : $"{shortName} ({ipText})";

        return new ClassifiedNetworkAddress(ipText, displayLabel, isVirtual, sortPriority);
    }

    /// <summary>
    /// 按 <c>(SortPriority, DisplayLabel)</c> 升序排列并按 IPv4 地址去重，末尾确保附带 <c>127.0.0.1</c> 回环项。
    /// </summary>
    public static IReadOnlyList<ClassifiedNetworkAddress> SortAndDeduplicate(
        IEnumerable<ClassifiedNetworkAddress> candidates,
        bool ensureLoopbackAtEnd = true)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var sortedNonLoopback = candidates
            .Where(item => !string.Equals(item.IpAddress, "127.0.0.1", StringComparison.Ordinal))
            .OrderBy(item => item.SortPriority)
            .ThenBy(item => item.DisplayLabel, StringComparer.OrdinalIgnoreCase);

        var result = new List<ClassifiedNetworkAddress>();
        var seenIps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in sortedNonLoopback)
        {
            if (seenIps.Add(candidate.IpAddress))
            {
                result.Add(candidate);
            }
        }

        if (ensureLoopbackAtEnd && seenIps.Add("127.0.0.1"))
        {
            result.Add(ClassifyAddress(
                "Loopback",
                "Software Loopback Interface",
                NetworkInterfaceType.Loopback,
                IPAddress.Loopback,
                hasIpv4Gateway: false));
        }

        return result;
    }

    /// <summary>
    /// 枚举当前系统所有处于活动状态的单播 IPv4 网卡候选项（已过滤多播与链路本地地址并完成优先级排序）。
    /// </summary>
    public static IReadOnlyList<ClassifiedNetworkAddress> GetSystemCandidateInterfaces()
    {
        var rawCandidates = new List<ClassifiedNetworkAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPInterfaceProperties ipProperties;
                try
                {
                    ipProperties = nic.GetIPProperties();
                }
                catch (NetworkInformationException)
                {
                    continue;
                }

                var hasIpv4Gateway = ipProperties.GatewayAddresses.Any(gateway =>
                    gateway?.Address is { AddressFamily: AddressFamily.InterNetwork } gatewayIp &&
                    !IPAddress.Any.Equals(gatewayIp) &&
                    !IPAddress.None.Equals(gatewayIp));

                foreach (var unicast in ipProperties.UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
                    {
                        continue;
                    }

                    var bytes = address.GetAddressBytes();
                    if (bytes[0] is 0 or >= 224 || (bytes[0] == 169 && bytes[1] == 254))
                    {
                        continue;
                    }

                    rawCandidates.Add(ClassifyAddress(
                        nic.Name,
                        nic.Description,
                        nic.NetworkInterfaceType,
                        address,
                        hasIpv4Gateway));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // 网络栈瞬态查询异常时退回仅含回环地址的最小可用列表。
        }

        return SortAndDeduplicate(rawCandidates, ensureLoopbackAtEnd: true);
    }

    /// <summary>
    /// 将宿主启动绑定异常分类为用户可理解的中文原因标题与操作指引详情。
    /// </summary>
    public static (string Title, string Detail) ClassifyHostStartFailure(
        IPAddress address,
        int port,
        Exception exception)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(exception);

        var nodes = EnumerateExceptionTree(exception);

        if (nodes.Any(IsAddressAlreadyInUse))
        {
            return (
                "端口已被占用",
                $"端口 {port} 当前被其他程序占用，无法启动连接服务。可点击「换用备用端口」自动切换，或在设置中修改端口。");
        }

        if (nodes.Any(node => node is SocketException { SocketErrorCode: SocketError.AddressNotAvailable }))
        {
            return (
                "所选网卡地址不可用",
                $"本机当前无法绑定 IPv4 地址 {address}（可能 Wi-Fi 已断开或 IP 已变更），请重新选择监听网卡。");
        }

        if (nodes.Any(node => node is SocketException { SocketErrorCode: SocketError.AccessDenied }))
        {
            return (
                "端口访问权限受限",
                $"系统拒绝绑定 {address}:{port}（可能受系统保留端口范围或安全软件限制），请换用其他端口（如 8444–8460）。");
        }

        return (
            "连接服务启动失败",
            $"无法在 {address}:{port} 启动服务：{exception.Message}");
    }

    private static bool IsAddressAlreadyInUse(Exception node)
    {
        if (node is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
        {
            return true;
        }

        var message = node.Message;
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        return message.Contains("address already in use", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("通常每个套接字地址", StringComparison.Ordinal);
    }

    private static List<Exception> EnumerateExceptionTree(Exception root)
    {
        var list = new List<Exception>();
        var queue = new Queue<Exception>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            list.Add(current);

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (inner is not null)
                    {
                        queue.Enqueue(inner);
                    }
                }
            }
            else if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return list;
    }

    private static bool ContainsVirtualKeyword(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var keyword in VirtualOrTunnelKeywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVirtualOrProxyIpv4Range(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        // 198.18.0.0/15（常见代理 Fake-IP / TUN 网段）或 100.64.0.0/10（虚拟组网 CGNAT 网段）
        return (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19)) ||
               (bytes[0] == 100 && (bytes[1] & 0xC0) == 64);
    }
}
