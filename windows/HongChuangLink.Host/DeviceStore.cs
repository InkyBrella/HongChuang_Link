using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HongChuangLink.Core;

namespace HongChuangLink.Host;

/// <summary>
/// Persistent store for paired devices, the local device's stable identifier, and connection preferences.
/// Credentials are stored only as SHA-256 hashes. The backing file is DPAPI-protected when available.
/// </summary>
public sealed class DeviceStore : IDisposable
{
    public const string ModeNever = "never";
    public const string ModeDefaultOnly = "defaultOnly";
    public const string ModeAllPaired = "allPaired";

    public const string ThemeSystem = "system";
    public const string ThemeLight = "light";
    public const string ThemeDark = "dark";

    public const string KeyTierHuksTee = "huks_tee";
    public const string KeyTierSoftware = "software";
    public const string KeyTierSymmetric = "symmetric";

    public static string NormalizeKeyTier(string? keyTier, bool hasPublicKey)
    {
        if (!hasPublicKey)
        {
            return KeyTierSymmetric;
        }

        return string.Equals(keyTier?.Trim(), KeyTierHuksTee, StringComparison.OrdinalIgnoreCase)
            ? KeyTierHuksTee
            : KeyTierSoftware;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly string _file;
    private readonly string _directory;
    private DeviceState _state;
    private bool _activityPending;
    private bool _disposed;

    /// <summary>
    /// True when devices.json existed at startup but could not be read. The table then starts empty, so
    /// every previously paired device has to pair again.
    /// </summary>
    public bool StateWasUnreadable { get; private set; }

    /// <summary>
    /// Where the unreadable devices.json was kept. Set by the first save after such a start; until then the
    /// file is left where it was, so opening the store just to read it never touches the file.
    /// </summary>
    public string? UnreadableStatePath { get; private set; }

    /// <summary>
    /// Raised after any persisted mutation (pairing, rename, revocation, preferences) and after online-state
    /// changes, which are kept in memory only.
    /// </summary>
    public event Action? StateChanged;

    /// <summary>
    /// Raised after an old device entry is superseded (for example the same phone re-pairs) and removed.
    /// </summary>
    public event Action<string>? DeviceReplaced;

    /// <summary>
    /// Raised after a device is removed through <see cref="Revoke"/>, so live sessions and tickets for it
    /// can be dropped at once.
    /// </summary>
    public event Action<string>? DeviceRevoked;

    public DeviceStore(string stateDirectory, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(stateDirectory))
        {
            throw new ArgumentException("A state directory is required.", nameof(stateDirectory));
        }

        _directory = Path.GetFullPath(stateDirectory);
        Directory.CreateDirectory(_directory);
        _file = Path.Combine(_directory, "devices.json");
        _clock = clock ?? TimeProvider.System;
        _state = Load();
    }

    public bool AutoScanEnabled
    {
        get { lock (_gate) return _state.AutoScanEnabled; }
    }

    public string AutoConnectMode
    {
        get { lock (_gate) return _state.AutoConnectMode; }
    }

    public bool AutoCopyInboundText
    {
        get { lock (_gate) return _state.AutoCopyInboundText; }
    }

    public string AppThemeMode
    {
        get { lock (_gate) return _state.AppThemeMode; }
    }

    public static bool IsValidMode(string? mode) =>
        mode is ModeNever or ModeDefaultOnly or ModeAllPaired;

    public static string NormalizeMode(string? mode) =>
        IsValidMode(mode) ? mode! : ModeDefaultOnly;

    public static string NormalizeThemeMode(string? themeMode) =>
        themeMode?.Trim().ToLowerInvariant() switch
        {
            ThemeLight => ThemeLight,
            ThemeDark => ThemeDark,
            _ => ThemeSystem,
        };

    public IReadOnlyList<PairedDeviceInfo> GetDevices()
    {
        lock (_gate)
        {
            return _state.Devices
                .OrderByDescending(device => device.IsDefault)
                .ThenBy(device => device.DeviceName, StringComparer.OrdinalIgnoreCase)
                .Select(ToInfoLocked)
                .ToArray();
        }
    }

    public bool HasAnyDevice
    {
        get { lock (_gate) return _state.Devices.Count > 0; }
    }

    public bool HasOnlineDevice
    {
        get { lock (_gate) return _state.Devices.Any(device => device.IsOnline); }
    }

    public PairedDeviceInfo? GetDevice(string? deviceId)
    {
        lock (_gate)
        {
            var device = FindLocked(deviceId);
            return device is null ? null : ToInfoLocked(device);
        }
    }

    public string? FindDeviceIdByCredential(string? credential)
    {
        if (string.IsNullOrEmpty(credential))
        {
            return null;
        }

        var hash = HashCredential(credential);
        lock (_gate)
        {
            foreach (var device in _state.Devices)
            {
                if (string.IsNullOrEmpty(device.CredentialHash) || device.CredentialHash.Length != 64)
                {
                    continue;
                }

                if (CryptographicOperations.FixedTimeEquals(Convert.FromHexString(device.CredentialHash), hash))
                {
                    return device.DeviceId;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Verifies a DER ECDSA P-256/SHA-256 signature against the stored public key of a device. Returns
    /// false for unknown devices, devices without an asymmetric key, or malformed input.
    /// </summary>
    public bool VerifyDeviceSignature(string? deviceId, ReadOnlySpan<byte> message, ReadOnlySpan<byte> derSignature)
    {
        string? spki;
        lock (_gate)
        {
            spki = FindLocked(deviceId)?.PublicKeySpki;
        }

        if (string.IsNullOrEmpty(spki))
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spki), out _);
            return ecdsa.VerifyData(message, derSignature, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return false;
        }
    }

    public (string DeviceId, string Credential)? AddDevice(string deviceName, string platform, string? lastKnownIp,
        string? clientInstanceId = null, string? publicKeySpki = null, string? keyTier = null)
    {
        string? normalizedKey = null;
        if (!string.IsNullOrEmpty(publicKeySpki))
        {
            if (!DeviceSessionAuth.TryNormalizeP256Spki(publicKeySpki, out var normKey))
            {
                return null;
            }

            normalizedKey = normKey;
        }

        List<DeviceEntry> removed;
        string deviceId;
        string credential;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            var previousDevices = _state.Devices.ToList();
            var previousDefaults = previousDevices.Select(d => d.IsDefault).ToArray();
            var cleanClient = string.IsNullOrWhiteSpace(clientInstanceId) ? null : clientInstanceId.Trim();
            var normIp = NormalizeIp(lastKnownIp);
            removed = [];
            var inheritDefault = false;
            if (cleanClient is not null)
            {
                (removed, inheritDefault) = DetachSupersededLocked(cleanClient, normIp);
            }

            credential = normalizedKey is null ? NewSecret(32) : string.Empty;
            deviceId = NewSecret(16);
            var device = CreateEntry(deviceId, credential, deviceName, platform, lastKnownIp);
            if (normalizedKey is not null)
            {
                device.PublicKeySpki = normalizedKey;
                device.CredentialHash = string.Empty;
            }

            device.KeyTier = NormalizeKeyTier(keyTier, normalizedKey is not null);

            if (cleanClient is not null)
            {
                device.ClientInstanceId = cleanClient;
            }

            if (inheritDefault || _state.Devices.Count == 0)
            {
                foreach (var other in _state.Devices)
                {
                    other.IsDefault = false;
                }

                device.IsDefault = true;
            }

            _state.Devices.Add(device);
            try
            {
                PersistLocked();
            }
            catch
            {
                _state.Devices.Clear();
                for (var i = 0; i < previousDevices.Count; i++)
                {
                    previousDevices[i].IsDefault = previousDefaults[i];
                    _state.Devices.Add(previousDevices[i]);
                }

                throw;
            }
        }

        NotifyReplaced(removed);
        NotifyChanged();
        return (deviceId, credential);
    }

    /// <summary>
    /// Persists a device credential that was minted elsewhere (for example the QR invitation flow).
    /// The credential is stored only as a hash.
    /// </summary>
    public bool RecordDevice(string deviceId, string? credential, string? deviceName, string? platform,
        string? lastKnownIp, string? clientInstanceId = null, string? publicKeySpki = null, string? keyTier = null)
    {
        string? normalizedKey = null;
        if (!string.IsNullOrEmpty(publicKeySpki))
        {
            if (!DeviceSessionAuth.TryNormalizeP256Spki(publicKeySpki, out var normKey))
            {
                return false;
            }

            normalizedKey = normKey;
        }
        else if (string.IsNullOrEmpty(credential))
        {
            return false;
        }

        if (string.IsNullOrEmpty(deviceId))
        {
            return false;
        }

        List<DeviceEntry> removed;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (FindLocked(deviceId) is not null)
            {
                return false;
            }

            var previousDevices = _state.Devices.ToList();
            var previousDefaults = previousDevices.Select(d => d.IsDefault).ToArray();
            var cleanClient = string.IsNullOrWhiteSpace(clientInstanceId) ? null : clientInstanceId.Trim();
            var normIp = NormalizeIp(lastKnownIp);
            removed = [];
            var inheritDefault = false;
            if (cleanClient is not null)
            {
                (removed, inheritDefault) = DetachSupersededLocked(cleanClient, normIp);
            }

            var device = CreateEntry(deviceId, credential ?? string.Empty, deviceName, platform, lastKnownIp);
            if (normalizedKey is not null)
            {
                device.PublicKeySpki = normalizedKey;
                device.CredentialHash = string.Empty;
            }

            device.KeyTier = NormalizeKeyTier(keyTier, normalizedKey is not null);

            if (cleanClient is not null)
            {
                device.ClientInstanceId = cleanClient;
            }

            if (inheritDefault || _state.Devices.Count == 0)
            {
                foreach (var other in _state.Devices)
                {
                    other.IsDefault = false;
                }

                device.IsDefault = true;
            }

            _state.Devices.Add(device);
            try
            {
                PersistLocked();
            }
            catch
            {
                _state.Devices.Clear();
                for (var i = 0; i < previousDevices.Count; i++)
                {
                    previousDevices[i].IsDefault = previousDefaults[i];
                    _state.Devices.Add(previousDevices[i]);
                }

                throw;
            }
        }

        NotifyReplaced(removed);
        NotifyChanged();
        return true;
    }

    private DeviceEntry CreateEntry(string deviceId, string credential, string? deviceName, string? platform,
        string? lastKnownIp)
    {
        var now = _clock.GetUtcNow();
        return new DeviceEntry
        {
            DeviceId = deviceId,
            DeviceName = CleanName(deviceName, platform),
            Platform = NormalizePlatform(platform),
            CredentialHash = Convert.ToHexStringLower(HashCredential(credential)),
            LastKnownIp = NormalizeIp(lastKnownIp),
            IsDefault = _state.Devices.Count == 0,
            PairedAtUtc = now,
            LastSeenUtc = now,
            IsOnline = false
        };
    }

    public bool SetDefault(string? deviceId)
    {
        lock (_gate)
        {
            var target = FindLocked(deviceId);
            if (target is null)
            {
                return false;
            }

            var previousDefaults = _state.Devices.Select(d => d.IsDefault).ToArray();
            foreach (var device in _state.Devices)
            {
                device.IsDefault = ReferenceEquals(device, target);
            }

            try
            {
                PersistLocked();
            }
            catch
            {
                for (var i = 0; i < _state.Devices.Count; i++)
                {
                    _state.Devices[i].IsDefault = previousDefaults[i];
                }

                throw;
            }
        }

        NotifyChanged();
        return true;
    }

    public bool Revoke(string? deviceId)
    {
        string revokedDeviceId;
        lock (_gate)
        {
            var target = FindLocked(deviceId);
            if (target is null)
            {
                return false;
            }

            revokedDeviceId = target.DeviceId;
            var targetIndex = _state.Devices.IndexOf(target);
            var wasDefault = target.IsDefault;
            _state.Devices.RemoveAt(targetIndex);
            var promoted = wasDefault && _state.Devices.Count > 0 ? _state.Devices[0] : null;
            if (promoted is not null)
            {
                promoted.IsDefault = true;
            }

            try
            {
                PersistLocked();
            }
            catch
            {
                // Roll back in-memory removal if disk persistence fails so trust state never diverges across restarts.
                if (promoted is not null)
                {
                    promoted.IsDefault = false;
                }

                _state.Devices.Insert(targetIndex, target);
                throw;
            }
        }

        NotifyRevoked(revokedDeviceId);
        NotifyChanged();
        return true;
    }

    public bool UpdatePreferences(bool autoScanEnabled, string? autoConnectMode)
    {
        lock (_gate)
        {
            var normalized = NormalizeMode(autoConnectMode);
            if (_state.AutoScanEnabled == autoScanEnabled && _state.AutoConnectMode == normalized)
            {
                return false;
            }

            var previousScan = _state.AutoScanEnabled;
            var previousMode = _state.AutoConnectMode;
            _state.AutoScanEnabled = autoScanEnabled;
            _state.AutoConnectMode = normalized;
            try
            {
                PersistLocked();
            }
            catch
            {
                _state.AutoScanEnabled = previousScan;
                _state.AutoConnectMode = previousMode;
                throw;
            }
        }

        NotifyChanged();
        return true;
    }

    public bool UpdateAutoCopyInboundText(bool enabled)
    {
        lock (_gate)
        {
            if (_state.AutoCopyInboundText == enabled)
            {
                return false;
            }

            var previous = _state.AutoCopyInboundText;
            _state.AutoCopyInboundText = enabled;
            try
            {
                PersistLocked();
            }
            catch
            {
                _state.AutoCopyInboundText = previous;
                throw;
            }
        }

        NotifyChanged();
        return true;
    }

    public bool UpdateAppThemeMode(string? themeMode)
    {
        var normalized = NormalizeThemeMode(themeMode);
        lock (_gate)
        {
            if (string.Equals(_state.AppThemeMode, normalized, StringComparison.Ordinal))
            {
                return false;
            }

            var previous = _state.AppThemeMode;
            _state.AppThemeMode = normalized;
            try
            {
                PersistLocked();
            }
            catch
            {
                _state.AppThemeMode = previous;
                throw;
            }
        }

        NotifyChanged();
        return true;
    }

    /// <summary>
    /// Records activity for a device. Every authorized request lands here, so the timestamp stays in memory
    /// and reaches disk with the next save; only a changed address is written at once, because discovery
    /// probes that address after a restart.
    /// </summary>
    public void MarkSeen(string? deviceId, string? ipAddress)
    {
        lock (_gate)
        {
            var device = FindLocked(deviceId);
            if (device is null)
            {
                return;
            }

            device.LastSeenUtc = _clock.GetUtcNow();
            var normalized = NormalizeIp(ipAddress);
            if (normalized is null || string.Equals(device.LastKnownIp, normalized, StringComparison.Ordinal))
            {
                _activityPending = true;
                return;
            }

            device.LastKnownIp = normalized;
            _activityPending = true;
            PersistActivityLocked();
        }

        NotifyChanged();
    }

    /// <summary>
    /// Updates the in-memory online flag. Going offline also saves the activity recorded during the session,
    /// so the last-seen time survives a restart without a write per request.
    /// </summary>
    public bool SetOnline(string? deviceId, bool online)
    {
        lock (_gate)
        {
            var device = FindLocked(deviceId);
            if (device is null)
            {
                return false;
            }

            device.IsOnline = online;
            if (online)
            {
                device.LastSeenUtc = _clock.GetUtcNow();
                _activityPending = true;
            }
            else if (_activityPending)
            {
                PersistActivityLocked();
            }
        }

        NotifyChanged();
        return true;
    }

    public bool RenameDevice(string? deviceId, string? name)
    {
        lock (_gate)
        {
            var device = FindLocked(deviceId);
            if (device is null)
            {
                return false;
            }

            var cleaned = CleanName(name, device.Platform);
            if (string.Equals(device.DeviceName, cleaned, StringComparison.Ordinal))
            {
                return false;
            }

            var previousName = device.DeviceName;
            device.DeviceName = cleaned;
            try
            {
                PersistLocked();
            }
            catch
            {
                device.DeviceName = previousName;
                throw;
            }
        }

        NotifyChanged();
        return true;
    }

    public IReadOnlyList<string> GetPairedIdentifiers()
    {
        lock (_gate)
        {
            var identifiers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var device in _state.Devices)
            {
                identifiers.Add(device.DeviceId);
                if (!string.IsNullOrWhiteSpace(device.ClientInstanceId))
                {
                    identifiers.Add(device.ClientInstanceId);
                }
            }

            return identifiers.ToArray();
        }
    }

    /// <summary>
    /// 判断局域网 UDP 发现到的候选设备是否已在本机配对信任表中。
    /// 除匹配持久 DeviceId / ClientInstanceId 外，针对手机端隐私模式使用会话随机临时发现 ID（hm-xxxx）的场景：
    /// 若某台已配对设备当前正处于在线连接且 IP 一致，或离线但最近连接 IP、平台与基础设备名均一致，则判定为同一已配对设备。
    /// </summary>
    public bool MatchesDiscoveredDevice(string? instanceId, string? ipAddress, string? deviceName, string? platform)
    {
        lock (_gate)
        {
            foreach (var device in _state.Devices)
            {
                if (!string.IsNullOrWhiteSpace(instanceId) &&
                    (string.Equals(device.DeviceId, instanceId, StringComparison.Ordinal) ||
                     (!string.IsNullOrWhiteSpace(device.ClientInstanceId) &&
                      string.Equals(device.ClientInstanceId, instanceId, StringComparison.Ordinal))))
                {
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(ipAddress) &&
                    !string.IsNullOrWhiteSpace(device.LastKnownIp) &&
                    string.Equals(device.LastKnownIp, ipAddress.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    if (device.IsOnline)
                    {
                        return true;
                    }

                    var platformMatches = string.IsNullOrWhiteSpace(platform) ||
                                          string.Equals(device.Platform, platform.Trim(), StringComparison.OrdinalIgnoreCase);
                    if (platformMatches && BaseDeviceNameMatches(device.DeviceName, deviceName))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    private static bool BaseDeviceNameMatches(string? storedName, string? discoveredName)
    {
        if (string.IsNullOrWhiteSpace(storedName) || string.IsNullOrWhiteSpace(discoveredName))
        {
            return false;
        }

        var storedTrimmed = storedName.Trim();
        var discoveredTrimmed = discoveredName.Trim();
        if (string.Equals(storedTrimmed, discoveredTrimmed, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var suffixIndex = storedTrimmed.IndexOf(" · #", StringComparison.Ordinal);
        if (suffixIndex > 0)
        {
            var baseStored = storedTrimmed[..suffixIndex].Trim();
            if (string.Equals(baseStored, discoveredTrimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Removes entries that represent the same physical phone, matched solely by the client instance id, and
    /// reports whether any of them was the default device. The IP address is deliberately never used as device
    /// identity, because DHCP can reassign an address to a different phone.
    /// </summary>
    private (List<DeviceEntry> Removed, bool InheritDefault) DetachSupersededLocked(string cleanClient,
        string? normIp)
    {
        var oldItems = string.IsNullOrEmpty(cleanClient)
            ? []
            : _state.Devices
                .Where(device => string.Equals(device.ClientInstanceId, cleanClient, StringComparison.Ordinal))
                .ToList();
        var inheritDefault = oldItems.Any(device => device.IsDefault);
        foreach (var old in oldItems)
        {
            _state.Devices.Remove(old);
        }

        return (oldItems, inheritDefault);
    }

    /// <summary>
    /// Applies what an authenticated device reports about itself over the control channel: a display name,
    /// and its client instance id when the entry has none yet. The id is broadcast on the LAN, so presenting
    /// it proves nothing. It therefore never replaces an id already recorded for this device and never
    /// displaces another device that holds it; entries for the same phone are merged only at pairing time,
    /// which the operator approves. Returns true when the entry changed.
    /// </summary>
    public bool BindClientInstance(string deviceId, string? clientInstanceId, string? deviceName = null)
    {
        var changed = false;
        lock (_gate)
        {
            var target = FindLocked(deviceId);
            if (target is null)
            {
                return false;
            }

            var previousName = target.DeviceName;
            var previousClientInstanceId = target.ClientInstanceId;
            if (!string.IsNullOrWhiteSpace(deviceName))
            {
                var cleaned = CleanName(deviceName, target.Platform);
                if (!string.Equals(target.DeviceName, cleaned, StringComparison.Ordinal))
                {
                    target.DeviceName = cleaned;
                    changed = true;
                }
            }

            var reported = string.IsNullOrWhiteSpace(clientInstanceId) ? null : clientInstanceId.Trim();
            if (reported is not null && target.ClientInstanceId is null &&
                !_state.Devices.Any(device => string.Equals(device.ClientInstanceId, reported, StringComparison.Ordinal)))
            {
                target.ClientInstanceId = reported;
                changed = true;
            }

            if (changed)
            {
                try
                {
                    PersistLocked();
                }
                catch
                {
                    target.DeviceName = previousName;
                    target.ClientInstanceId = previousClientInstanceId;
                    throw;
                }
            }
        }

        if (changed)
        {
            NotifyChanged();
        }

        return changed;
    }

    private DeviceEntry? FindLocked(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        return _state.Devices.FirstOrDefault(device =>
            string.Equals(device.DeviceId, deviceId, StringComparison.Ordinal));
    }

    private static PairedDeviceInfo ToInfoLocked(DeviceEntry device) =>
        new(device.DeviceId, device.DeviceName, device.Platform, device.LastKnownIp ?? string.Empty, device.IsDefault,
            device.IsOnline, device.PairedAtUtc, device.LastSeenUtc,
            NormalizeKeyTier(device.KeyTier, !string.IsNullOrEmpty(device.PublicKeySpki)));

    private static string? NormalizeIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !System.Net.IPAddress.TryParse(ip, out var parsed) ||
            parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return null;
        }

        return parsed.ToString();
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

    private DeviceState Load()
    {
        if (!File.Exists(_file))
        {
            return NewState();
        }

        try
        {
            var protectedBytes = File.ReadAllBytes(_file);
            var plain = Dpapi.Unprotect(protectedBytes);
            try
            {
                var parsed = JsonSerializer.Deserialize<DeviceState>(plain, JsonOptions);
                if (parsed is not null)
                {
                    var state = new DeviceState
                    {
                        AutoScanEnabled = parsed.AutoScanEnabled,
                        AutoConnectMode = NormalizeMode(parsed.AutoConnectMode),
                        AutoCopyInboundText = parsed.AutoCopyInboundText,
                        AppThemeMode = NormalizeThemeMode(parsed.AppThemeMode)
                    };
                    foreach (var device in parsed.Devices ?? [])
                    {
                        var hasCredential = !string.IsNullOrEmpty(device.CredentialHash) &&
                                            device.CredentialHash.Length == 64;
                        var hasPublicKey = DeviceSessionAuth.TryNormalizeP256Spki(device.PublicKeySpki, out var normSpki);
                        if (string.IsNullOrEmpty(device.DeviceId) || (!hasCredential && !hasPublicKey))
                        {
                            continue;
                        }

                        if (hasPublicKey)
                        {
                            device.PublicKeySpki = normSpki;
                        }
                        else
                        {
                            device.PublicKeySpki = null;
                        }

                        if (!hasCredential)
                        {
                            // A malformed hash would otherwise look like a real one; only asymmetric auth applies.
                            device.CredentialHash = string.Empty;
                        }

                        device.KeyTier = NormalizeKeyTier(device.KeyTier, hasPublicKey);

                        device.Platform = NormalizePlatform(device.Platform);
                        device.DeviceName = CleanName(device.DeviceName, device.Platform);
                        device.ClientInstanceId = string.IsNullOrWhiteSpace(device.ClientInstanceId)
                            ? null
                            : device.ClientInstanceId.Trim();
                        device.LastKnownIp = NormalizeIp(device.LastKnownIp);
                        device.IsOnline = false;
                        state.Devices.Add(device);
                    }

                    NormalizeDefaults(state);
                    return state;
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception error) when (error is IOException or JsonException or CryptographicException or
            UnauthorizedAccessException or FormatException or ArgumentException)
        {
        }

        // The file is there but unusable. Start empty and say so; the file itself is kept, see PersistLocked.
        StateWasUnreadable = true;
        return NewState();
    }

    private static DeviceState NewState() => new()
    {
        AutoScanEnabled = true,
        AutoConnectMode = ModeDefaultOnly,
        AutoCopyInboundText = false,
        AppThemeMode = ThemeSystem,
        Devices = []
    };

    private static void NormalizeDefaults(DeviceState state)
    {
        if (state.Devices.Count == 0)
        {
            return;
        }

        var defaults = state.Devices.Where(device => device.IsDefault).ToArray();
        if (defaults.Length == 1)
        {
            return;
        }

        foreach (var device in state.Devices)
        {
            device.IsDefault = false;
        }

        state.Devices[0].IsDefault = true;
    }

    /// <summary>
    /// Persists activity-only changes while holding <see cref="_gate"/>. A disposed store belongs to a host
    /// that has stopped; a successor may already own the file, so late callbacks from old connections must
    /// not write over it.
    /// </summary>
    private void PersistActivityLocked()
    {
        if (!_disposed)
        {
            PersistLocked();
        }
    }

    private void PersistLocked()
    {
        if (StateWasUnreadable && UnreadableStatePath is null)
        {
            // First save after starting from an unreadable table: keep that file instead of replacing it.
            UnreadableStatePath = StateFile.SetAside(_file, _clock) ?? _file;
        }

        var plain = JsonSerializer.SerializeToUtf8Bytes(_state, JsonOptions);
        try
        {
            var encrypted = Dpapi.Protect(plain);
            StateFile.WriteAtomically(_file, encrypted);
            CryptographicOperations.ZeroMemory(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        _activityPending = false;
    }

    private void NotifyReplaced(List<DeviceEntry> removed)
    {
        foreach (var old in removed)
        {
            try
            {
                DeviceReplaced?.Invoke(old.DeviceId);
            }
            catch (Exception)
            {
                // Observers must not break persistence.
            }
        }
    }

    private void NotifyRevoked(string deviceId)
    {
        try
        {
            DeviceRevoked?.Invoke(deviceId);
        }
        catch (Exception)
        {
            // Observers must not break persistence.
        }
    }

    private void NotifyChanged()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch (Exception)
        {
            // Observers must not break persistence.
        }
    }

    private static byte[] HashCredential(string credential) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(credential));

    private static string NewSecret(int size) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(size))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_activityPending)
            {
                try
                {
                    PersistLocked();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Losing the last-seen times of this run is acceptable; shutdown must not fail over it.
                }
            }

            _disposed = true;
        }
    }

    private sealed class DeviceState
    {
        public bool AutoScanEnabled { get; set; } = true;
        public string AutoConnectMode { get; set; } = ModeDefaultOnly;
        public bool AutoCopyInboundText { get; set; }
        public string AppThemeMode { get; set; } = ThemeSystem;
        public List<DeviceEntry> Devices { get; set; } = [];
    }

    private sealed class DeviceEntry
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string Platform { get; set; } = "harmonyos";
        public string? ClientInstanceId { get; set; }
        public string CredentialHash { get; set; } = string.Empty;
        public string? PublicKeySpki { get; set; }
        public string? KeyTier { get; set; }
        public string? LastKnownIp { get; set; }
        public bool IsDefault { get; set; }
        public DateTimeOffset PairedAtUtc { get; set; }
        public DateTimeOffset LastSeenUtc { get; set; }

        // Runtime state: a device is online only while this process holds its control connection.
        [JsonIgnore]
        public bool IsOnline { get; set; }
    }
}
