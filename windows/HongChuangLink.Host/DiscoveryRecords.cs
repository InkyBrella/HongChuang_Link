namespace HongChuangLink.Host;

/// <summary>
/// A remote device observed on the local network via UDP discovery. Contains only public connection hints.
/// </summary>
public sealed record DiscoveredLanDevice(string InstanceId, string DeviceName, string Platform, string IpAddress,
    int HttpsPort, DateTimeOffset LastSeenUtc, bool IsAlreadyPaired);

/// <summary>
/// A device that has completed pairing and is persisted across host restarts.
/// </summary>
public sealed record PairedDeviceInfo(string DeviceId, string DeviceName, string Platform, string LastKnownIp,
    bool IsDefault, bool IsOnline, DateTimeOffset PairedAtUtc, DateTimeOffset LastSeenUtc,
    string KeyTier = "software");

/// <summary>
/// A pending verification-code pairing request awaiting operator approval or peer confirmation.
/// </summary>
public sealed record PendingPairRequestInfo(string RequestId, string ClientName, string Platform, string RemoteIp,
    string VerificationCode, DateTimeOffset ExpiresAtUtc, bool IsApprovedAwaitingPhone = false);
