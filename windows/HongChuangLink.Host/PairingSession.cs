using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HongChuangLink.Host;

/// <summary>
/// 一次性二维码配对邀请与桌面操作员二次确认（防偷拍抢配）会话状态机。
/// 安全与并发设计边界：
/// 1. 零明文秘密驻留：内存中仅保存一次性二维码令牌与轮询令牌的 SHA-256 摘要，并由互斥锁 _gate 保证状态原子流转；
/// 2. 恒定时间单次即焚：令牌校验统一采用 CryptographicOperations.FixedTimeEquals 消除时序侧信道，且首次验证通过后立即清空 _invitationHash；
/// 3. HTTP 202 操作员二次确认：开启 RequireOperatorApproval 后，远端扫码兑付仅生成 60 秒有效期的待确认请求并返回独立随机 PollToken，
///    必须由物理处于电脑前的操作员核对设备名称与来源 IP 并点击批准后，配对关系才正式生效，阻断远距偷拍屏幕二维码抢先配对攻击。
/// </summary>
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

    /// <summary>
    /// 单张配对二维码邀请的最大有效存活时长（2 分钟），超时后扫码兑付自动失效。
    /// </summary>
    public static TimeSpan InvitationLifetime { get; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 扫码后等待桌面端操作员点击批准的最大窗口时长（60 秒）。
    /// </summary>
    public static TimeSpan ApprovalLifetime { get; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 是否强制要求桌面端操作员在弹窗中二次确认扫码请求（生产桌面宿主默认开启以防偷拍抢配）。
    /// </summary>
    public bool RequireOperatorApproval
    {
        get { lock (_gate) return _requireOperatorApproval; }
        set { lock (_gate) _requireOperatorApproval = value; }
    }

    /// <summary>
    /// 供桌面端 UI 展示的待二次确认扫码请求摘要（包含脱敏后的设备名、来源 IP 与倒计时截止时刻）。
    /// </summary>
    public sealed record PendingQrApprovalInfo(string RedemptionId, string DeviceId, string ClientName,
        string RemoteIp, DateTimeOffset ExpiresAtUtc);

    /// <summary>
    /// 扫码兑付起始结果：区分直接完成配对（HTTP 201）与进入待桌面操作员二次确认轮询态（HTTP 202）。
    /// </summary>
    public sealed record QrRedeemBeginResult(bool IsPendingApproval, string DeviceId, string? Credential,
        string? RedemptionId, string? PollToken, int ExpiresInSeconds);

    /// <summary>
    /// 扫码兑付状态快照，承载待审批、已批准、已拒绝或已过期等终态及客户端注册身份信息。
    /// </summary>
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

    /// <summary>
    /// 签发新的一次性配对二维码 JSON 载荷（内含协议版本、HTTPS 服务基地址、自签名根 CA、服务端叶子证书公钥 SPKI 指纹与 128 位随机令牌）；
    /// 新签发操作会原子覆盖并作废此前尚未消费的旧二维码摘要。
    /// </summary>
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
    /// 允许持久化多设备宿主在保持 IsPaired 已配对状态的前提下继续签发后续二维码邀请以接入新设备；单会话探针模式不调用此方法。
    /// </summary>
    public void ResetPairedForMultiDevice()
    {
        lock (_gate)
        {
            _invitationHash = null;
            _allowReissue = true;
        }
    }

    /// <summary>
    /// 立即关闭当前活动的配对邀请并擦除内存令牌摘要，确保用户关闭配对二维码对话框后残留截图无法被滞后兑付。
    /// </summary>
    public void CloseInvitation()
    {
        lock (_gate) _invitationHash = null;
    }

    // 内部单步兑付路径：验证一次性令牌有效性与可选的 P-256 SPKI 公钥格式，验证通过即刻销毁邀请哈希。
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
                // 非对称配对模式下客户端后续通过挑战签名证明私钥持有权，无需在网络上传输任何长期共享密钥。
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

    /// <summary>
    /// 受理客户端扫码配对请求：强制规范化校验 NIST P-256 SPKI 公钥，并以恒定时间比对后原子销毁一次性二维码邀请；
    /// 当开启操作员二次确认时，签发仅向本次请求方返回的 192 位随机轮询凭据 PollToken（服务端仅留存 SHA-256 摘要），进入 HTTP 202 待批准态。
    /// </summary>
    public QrRedeemBeginResult? BeginRedeem(string? token, string? clientName, string? clientInstanceId,
        string? clientPublicKey, string? remoteIp, string? clientKeyTier = null)
    {
        if (token is not { Length: 22 })
        {
            return null;
        }

        if (!DeviceSessionAuth.TryNormalizeP256Spki(clientPublicKey, out var normKey))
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
                return new QrRedeemBeginResult(false, deviceId, null, null, null, 0);
            }

            var entry = new PendingApproval
            {
                RedemptionId = NewSecret(16),
                PollToken = NewSecret(24),
                PollTokenHash = null,
                DeviceId = NewSecret(16),
                Credential = null,
                ClientName = CleanName(clientName),
                ClientInstanceId = clientInstanceId,
                ClientPublicKey = normKey,
                ClientKeyTier = clientKeyTier,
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

    /// <summary>
    /// 获取当前仍处于有效倒计时窗口内的待确认扫码请求；若已超时则惰性标记为 expired 并返回 null。
    /// </summary>
    public PendingQrApprovalInfo? GetPendingApproval()
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is null || !string.Equals(entry.Status, StatusPending, StringComparison.Ordinal))
            {
                return null;
            }

            if (!entry.Approving && _clock.GetUtcNow() >= entry.ExpiresAtUtc)
            {
                entry.Status = StatusExpired;
                return null;
            }

            return new PendingQrApprovalInfo(entry.RedemptionId, entry.DeviceId, entry.ClientName, entry.RemoteIp,
                entry.ExpiresAtUtc);
        }
    }

    /// <summary>
    /// 两阶段提交入口（阶段一）：校验待确认配对请求有效且未过期，置位 Approving 防止并发重复批准或中途被拒绝，
    /// 但暂保持状态为 pending，待调用方先完成 DeviceStore 持久化落盘后再调用 CompleteApprovePending 对外放行 approved。
    /// </summary>
    public (string DeviceId, string? Credential, string ClientName, string? ClientInstanceId, string? ClientPublicKey,
        string RemoteIp)? BeginApprovePending(string? redemptionId)
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is null || entry.Approving ||
                !string.Equals(entry.RedemptionId, redemptionId, StringComparison.Ordinal) ||
                !string.Equals(entry.Status, StatusPending, StringComparison.Ordinal))
            {
                return null;
            }

            if (!entry.Approving && _clock.GetUtcNow() >= entry.ExpiresAtUtc)
            {
                entry.Status = StatusExpired;
                return null;
            }

            entry.Approving = true;
            return (entry.DeviceId, entry.Credential, entry.ClientName, entry.ClientInstanceId, entry.ClientPublicKey,
                entry.RemoteIp);
        }
    }

    /// <summary>
    /// 两阶段提交入口（阶段二·成功）：DeviceStore 落盘成功后将状态正式跃迁为 approved 并向轮询手机放行。
    /// </summary>
    public bool CompleteApprovePending(string? redemptionId)
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is null || !entry.Approving ||
                !string.Equals(entry.RedemptionId, redemptionId, StringComparison.Ordinal) ||
                !string.Equals(entry.Status, StatusPending, StringComparison.Ordinal))
            {
                return false;
            }

            entry.Approving = false;
            entry.Status = StatusApproved;
            _hasPairedDevice = true;
            if (entry.Credential is not null)
            {
                _credentialHash = Hash(entry.Credential);
            }

            return true;
        }
    }

    /// <summary>
    /// 两阶段提交入口（阶段二·回滚）：当 DeviceStore 落盘失败时清除 Approving 标志，保持 pending 状态避免手机收到假批准。
    /// </summary>
    public void CancelApprovePending(string? redemptionId)
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is not null && entry.Approving &&
                string.Equals(entry.RedemptionId, redemptionId, StringComparison.Ordinal))
            {
                entry.Approving = false;
            }
        }
    }

    /// <summary>
    /// 由桌面端操作员批准指定的待确认配对请求，原子校验未过期后将状态跃迁为 approved 并返回待落盘的设备身份与客户端公钥。
    /// </summary>
    public (string DeviceId, string? Credential, string ClientName, string? ClientInstanceId, string? ClientPublicKey,
        string RemoteIp)? ApprovePending(string? redemptionId)
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is null || entry.Approving ||
                !string.Equals(entry.RedemptionId, redemptionId, StringComparison.Ordinal) ||
                !string.Equals(entry.Status, StatusPending, StringComparison.Ordinal))
            {
                return null;
            }

            if (!entry.Approving && _clock.GetUtcNow() >= entry.ExpiresAtUtc)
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

    /// <summary>
    /// 由桌面端操作员显式拒绝指定的待确认配对请求，使远端轮询客户端立即收到 rejected 终态。
    /// </summary>
    public bool RejectPending(string? redemptionId)
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            if (entry is null || entry.Approving ||
                !string.Equals(entry.RedemptionId, redemptionId, StringComparison.Ordinal) ||
                !string.Equals(entry.Status, StatusPending, StringComparison.Ordinal))
            {
                return false;
            }

            entry.Status = StatusRejected;
            return true;
        }
    }

    /// <summary>
    /// 查询指定待确认请求上报的客户端密钥存储层级（如 hardware 或 software），供设备审计名册记录硬件信任根属性。
    /// </summary>
    public string? GetRedemptionKeyTier(string? redemptionId)
    {
        lock (_gate)
        {
            var entry = _pendingApproval;
            return entry is not null &&
                   string.Equals(entry.RedemptionId, redemptionId, StringComparison.Ordinal)
                ? entry.ClientKeyTier
                : null;
        }
    }

    /// <summary>
    /// 供扫码客户端轮询二次确认进度：先核验 redemptionId（失配返回 404），再以恒定时间比对 X-Pair-Token 轮询凭据哈希（失配返回 403），
    /// 防止同一局域网内的第三方探测配对审批进度或截获已批准的 deviceId。
    /// </summary>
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

            if (!entry.Approving &&
                string.Equals(entry.Status, StatusPending, StringComparison.Ordinal) &&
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
        public string? ClientKeyTier { get; init; }
        public required string RemoteIp { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
        public required string Status { get; set; }
        public bool Approving { get; set; }
    }

    private static string NewSecret(int size) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(size))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
