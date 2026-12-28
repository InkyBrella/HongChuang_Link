using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using HongChuangLink.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HongChuangLink.Host;

/// <summary>
/// Counts underlying TCP connections and HTTP requests so a spike can observe connection reuse.
/// </summary>
public sealed class ProbeConnectionTracker
{
    private long _tcpConnections;
    private long _httpRequests;

    public long TcpConnections => Interlocked.Read(ref _tcpConnections);
    public long HttpRequests => Interlocked.Read(ref _httpRequests);

    public void IncrementTcp() => Interlocked.Increment(ref _tcpConnections);
    public void IncrementHttp() => Interlocked.Increment(ref _httpRequests);
    public void ResetHttp() => Interlocked.Exchange(ref _httpRequests, 0);
}

/// <summary>
/// Aggregates the collaborators required by a persistent, multi-device pairing host.
/// </summary>
public sealed class HostContext
{
    public required ProbeIdentity Identity { get; init; }
    public required string DeviceName { get; init; }
    public required DeviceStore Devices { get; init; }
    public required PairRequestStore PairRequests { get; init; }
    public required ControlChannelHub Control { get; init; }
    public required ShareStore Shares { get; init; }
    public required string StorageRoot { get; init; }
    public DeviceSessionAuth Sessions { get; init; } = new();
    public ProbeConnectionTracker ConnectionTracker { get; init; } = new();
    public TimeSpan ControlIdleTimeout { get; init; } = TimeSpan.FromSeconds(45);
    public PairingSession? Pairing { get; init; }

    /// <summary>
    /// The server-side hub that hosts the /v1/media/screen mirroring plane. Defaults to a fresh instance so
    /// existing construction sites keep working unchanged.
    /// </summary>
    public ScreenMediaHub ScreenMedia { get; init; } = new();

    /// <summary>
    /// The token-bucket limiter shared by the media plane (session counting) and the bulk transfer endpoints
    /// (consumption) so file traffic yields to screen mirroring.
    /// </summary>
    public TransferTrafficLimiter TrafficLimiter { get; init; } = new();

    /// <summary>Maximum silence tolerated on a screen-mirroring WebSocket before the session is closed.</summary>
    public TimeSpan MediaIdleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The bounded, per-device event log that backs cursor-based synchronization with paired phones.
    /// </summary>
    public EventLogStore Events { get; init; } = new();

    /// <summary>
    /// The message store shared by the HTTP message endpoints and the control channel. When null, the
    /// persistent host creates one under the storage root.
    /// </summary>
    public MessageStore? Messages { get; init; }

    /// <summary>
    /// 持久化宿主断点续传刷盘检查点间隔（按分块数计，默认 8 块即 8 MiB 一次元数据持久化屏障）。
    /// </summary>
    /// <summary>
    /// 持久化宿主每累计写入多少个分块执行一次强刷盘检查点（默认 8 块 ≈ 8 MiB）。
    /// </summary>
    public int UploadCommitIntervalChunks { get; init; } = 8;

    /// <summary>
    /// 生产持久化宿主中默认禁用远端已配对设备改写全局跨平面限速器（`/v1/diagnostics/media-throttle`），
    /// 仅在自动化测试或显式诊断上下文中允许开启。
    /// </summary>
    public bool AllowDiagnosticsThrottleMutation { get; init; }

    /// <summary>
    /// 手机端上传文件校验通过并落入收件箱后的回调通知（在存储锁外触发）。
    /// </summary>
    public Action<UploadCompletedNotification>? OnUploadCompleted { get; init; }

    /// <summary>
    /// 手机端上传文件分块进度推进、完成或取消时的回调通知（在存储锁外触发）。
    /// </summary>
    public Action<UploadProgressNotification>? OnUploadProgressChanged { get; init; }

    /// <summary>
    /// 手机端显式取消正在进行或未完成的文件上传任务时的回调通知（在存储锁外触发）。
    /// </summary>
    public Action<UploadCancelledNotification>? OnUploadCancelled { get; init; }

    /// <summary>
    /// 可选的远端输入执行器（默认 null 即未启用且拒绝所有 remote_input 指令）。
    /// </summary>
    public IRemoteInputHandler? RemoteInputHandler { get; init; }
}

public static class ProbeHost
{
    private const int MaxMessageBytes = 4096;
    private static ReadOnlySpan<byte> ControlProbe => "HongChuang-Link M0 WSS probe"u8;
    private static readonly JsonSerializerOptions UploadJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions OfferJson = new(JsonSerializerDefaults.Web);
    private static readonly byte[] ThroughputSourceChunk = BuildThroughputSourceChunk();

    private static byte[] BuildThroughputSourceChunk()
    {
        // A pre-filled non-zero 64 KiB block keeps the throughput-source endpoint free of disk reads.
        var chunk = new byte[64 * 1024];
        for (var i = 0; i < chunk.Length; i++)
        {
            chunk[i] = (byte)(i % 255 + 1);
        }

        return chunk;
    }

    public static WebApplication Build(IPAddress address, int port, X509Certificate2 serverCertificate) =>
        Build(address, port, serverCertificate, null, null, null);

    public static WebApplication Build(IPAddress address, int port, X509Certificate2 serverCertificate,
        Action? onControlProbeReceived) =>
        Build(address, port, serverCertificate, onControlProbeReceived, null, null);

    public static WebApplication Build(IPAddress address, int port, X509Certificate2 serverCertificate,
        Action? onControlProbeReceived, string? bearerToken, string? storageRoot)
    {
        var app = BuildDiagnostics(address, port, serverCertificate, onControlProbeReceived, enableControlProbe: true);
        if (!string.IsNullOrEmpty(bearerToken) && !string.IsNullOrEmpty(storageRoot))
        {
            var expected = SHA256.HashData(Encoding.UTF8.GetBytes(bearerToken));
            EnableUploads(app, new UploadStore(storageRoot), supplied =>
                CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(supplied)), expected));
        }

        return app;
    }

    public static WebApplication BuildForPairing(IPAddress address, int port, X509Certificate2 serverCertificate,
        PairingSession pairing, string storageRoot, ShareStore? shareStore = null)
    {
        var app = BuildDiagnostics(address, port, serverCertificate, null, enableControlProbe: true);
        app.MapPost("/v1/pair", async (HttpContext context) =>
        {
            var bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = 1024;
            }

            context.Response.Headers.CacheControl = "no-store";
            PairRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<PairRequest>(
                    context.Request.Body, UploadJson, context.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { code = "invalid_json" }, statusCode: 400);
            }
            catch (BadHttpRequestException error) when (error.StatusCode == 413)
            {
                return Results.StatusCode(413);
            }

            var result = pairing.Redeem(request?.Token);
            return result is { } paired
                ? Results.Json(new { paired.DeviceId, paired.Credential }, UploadJson, statusCode: 201)
                : Results.Json(new { code = "invalid_invitation" }, statusCode: 403);
        });
        // Pairing is session-only. An old partial upload must not block a new device.
        var sessionRoot = Path.Combine(storageRoot, "sessions", Guid.NewGuid().ToString("N"));
        EnableUploads(app, new UploadStore(sessionRoot, Path.Combine(storageRoot, "inbox")), pairing.IsAuthorized);
        EnableOffers(app, shareStore ?? new ShareStore(), pairing.IsAuthorized);
        return app;
    }

    /// <summary>
    /// Builds a persistent multi-device host: QR invitations feed the durable device store, verification-code
    /// pairing requests are exposed, discovery info is published, and an authenticated /v1/control WebSocket is
    /// available. All uploads/offers/control authorize against the durable device store.
    /// </summary>
    public static WebApplication BuildForPersistent(IPAddress address, int port, HostContext context)
    {
        // The persistent host can outlive one certificate, so each connection asks the identity for the
        // current one instead of binding the listener to the certificate issued at startup.
        var app = BuildDiagnostics(address, port, context.Identity.ServerCertificate, null,
            context.Identity.GetCurrentServerCertificate, context.ConnectionTracker, enableControlProbe: false);
        var devices = context.Devices;
        var pairs = context.PairRequests;
        var control = context.Control;
        var shares = context.Shares;
        var sessions = context.Sessions;
        var uploadStore = new UploadStore(context.StorageRoot,
            commitIntervalChunks: context.UploadCommitIntervalChunks);
        if (context.OnUploadCompleted is not null)
        {
            uploadStore.UploadCompleted += context.OnUploadCompleted;
        }
        if (context.OnUploadProgressChanged is not null)
        {
            uploadStore.UploadProgressChanged += context.OnUploadProgressChanged;
        }
        if (context.OnUploadCancelled is not null)
        {
            uploadStore.UploadCancelled += context.OnUploadCancelled;
        }
        var events = context.Events;
        var messages = context.Messages ?? new MessageStore(Path.Combine(context.StorageRoot, "messages"));
        if (context.RemoteInputHandler is not null)
        {
            control.SetRemoteInputHandler(context.RemoteInputHandler);
        }
        RehydrateUndeliveredMessages(context, devices, events, messages);

        devices.DeviceReplaced += replacedId =>
        {
            sessions.RevokeDevice(replacedId);
            uploadStore.PurgeDeviceUploads(replacedId);
            events.PurgeDevice(replacedId);
            messages.PurgeDeviceIdempotency(replacedId);
            _ = control.RevokeAsync(replacedId);
        };
        devices.DeviceRevoked += revokedId =>
        {
            sessions.RevokeDevice(revokedId);
            uploadStore.PurgeDeviceUploads(revokedId);
            events.PurgeDevice(revokedId);
            messages.PurgeDeviceIdempotency(revokedId);
            // Revoking a device tears down its live mirroring session so the screen clears at once.
            _ = context.ScreenMedia.StopActiveSessionAsync("device_revoked", revokedId);
        };

        string? ResolveBearerDeviceId(string? token)
        {
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }

            var sessionDeviceId = sessions.ResolveSessionDeviceId(token);
            if (sessionDeviceId is null)
            {
                return null;
            }

            if (devices.GetDevice(sessionDeviceId) is not null)
            {
                return sessionDeviceId;
            }

            sessions.RevokeDevice(sessionDeviceId);
            return null;
        }

        bool Authorize(string credential)
        {
            var deviceId = ResolveBearerDeviceId(credential);
            if (deviceId is not null)
            {
                devices.MarkSeen(deviceId, null);
                return true;
            }

            // The durable device store is the sole authority for request authentication; a redeemed QR
            // credential is recorded there, so removing the device revokes it immediately.
            return false;
        }

        string? AuthenticatedDeviceId(string? authorization)
        {
            if (authorization is null || authorization.Length <= 7 ||
                !authorization.AsSpan(0, 7).Equals("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var credential = authorization[7..];
            var deviceId = ResolveBearerDeviceId(credential);
            if (deviceId is not null)
            {
                devices.MarkSeen(deviceId, null);
            }

            return deviceId;
        }

        string? ResolveAndMarkSeenDeviceId(string credential)
        {
            var deviceId = ResolveBearerDeviceId(credential);
            if (deviceId is not null)
            {
                devices.MarkSeen(deviceId, null);
            }

            return deviceId;
        }

        EnableUploads(app, uploadStore, Authorize, ResolveAndMarkSeenDeviceId, context.TrafficLimiter);
        EnableOffers(app, shares, Authorize, context.TrafficLimiter);

        app.MapPost("/v1/pair", async (HttpContext http) =>
        {
            var bodyLimit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = 1024;
            }

            http.Response.Headers.CacheControl = "no-store";
            PairRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<PairRequest>(
                    http.Request.Body, UploadJson, http.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { code = "invalid_json" }, statusCode: 400);
            }
            catch (BadHttpRequestException error) when (error.StatusCode == 413)
            {
                return Results.StatusCode(413);
            }

            if (string.IsNullOrWhiteSpace(request?.ClientPublicKey) ||
                !DeviceSessionAuth.TryNormalizeP256Spki(request.ClientPublicKey, out var normalizedClientKey))
            {
                return Results.Json(new { code = "invalid_public_key" }, UploadJson, statusCode: 400);
            }

            var begun = context.Pairing?.BeginRedeem(request.Token, request.ClientName, request.ClientInstanceId,
                normalizedClientKey, http.Connection.RemoteIpAddress?.ToString(), request.ClientKeyTier);
            if (begun is null)
            {
                return Results.Json(new { code = "invalid_invitation" }, statusCode: 403);
            }

            if (begun.IsPendingApproval)
            {
                control.NotifyDevicesChanged();
                return Results.Json(new
                {
                    status = "pending",
                    redemptionId = begun.RedemptionId,
                    pollToken = begun.PollToken,
                    deviceId = begun.DeviceId,
                    expiresInSeconds = begun.ExpiresInSeconds
                }, UploadJson, statusCode: 202);
            }

            if (!devices.RecordDevice(begun.DeviceId, null, request.ClientName, "harmonyos",
                    http.Connection.RemoteIpAddress?.ToString(), request.ClientInstanceId, normalizedClientKey,
                    request.ClientKeyTier))
            {
                return Results.Json(new { code = "invalid_public_key" }, UploadJson, statusCode: 400);
            }

            context.Pairing?.ResetPairedForMultiDevice();
            control.NotifyDevicesChanged();
            return Results.Json(new { deviceId = begun.DeviceId, credential = (string?)null }, UploadJson,
                statusCode: 201);
        });

        app.MapGet("/v1/pair/redemptions/{redemptionId}", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var redemptionId = http.Request.RouteValues["redemptionId"] as string;
            var pollToken = http.Request.Headers["X-Pair-Token"].ToString();
            var (httpStatus, state, deviceId, credential) = context.Pairing!.PollRedemption(redemptionId, pollToken);
            if (httpStatus == 404)
            {
                return Results.Json(new { code = "redemption_not_found" }, statusCode: 404);
            }

            if (httpStatus == 403)
            {
                return Results.Json(new { code = "forbidden" }, statusCode: 403);
            }

            return Results.Json(new { redemptionId, status = state, deviceId, credential }, UploadJson);
        });

        app.MapGet("/v1/discover/info", () => Results.Json(new
        {
            version = 1,
            serverId = context.Identity.ServerId,
            deviceName = context.DeviceName,
            platform = "windows",
            httpsPort = port,
            caDer = context.Identity.CaDerBase64,
            spkiSha256 = context.Identity.ServerPublicKeyPin,
            serverKeyTier = context.Identity.KeyStorageTier
        }, UploadJson));

        app.MapGet("/v1/devices/self", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var deviceId = AuthenticatedDeviceId(http.Request.Headers.Authorization);
            if (deviceId is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            devices.MarkSeen(deviceId, http.Connection.RemoteIpAddress?.ToString());
            return Results.Json(new
            {
                deviceId,
                serverId = context.Identity.ServerId,
                deviceName = context.DeviceName,
                serverKeyTier = context.Identity.KeyStorageTier,
                clientKeyTier = devices.GetDevice(deviceId)?.KeyTier ?? DeviceStore.KeyTierSoftware
            }, UploadJson);
        });

        app.MapPost("/v1/pair/requests", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var bodyLimit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = 1024;
            }

            PairRequestBody? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<PairRequestBody>(
                    http.Request.Body, UploadJson, http.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { code = "invalid_json" }, statusCode: 400);
            }
            catch (BadHttpRequestException error) when (error.StatusCode == 413)
            {
                return Results.StatusCode(413);
            }

            var remoteIp = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var (outcome, ticket) = pairs.Create(body?.ClientName, body?.Platform, remoteIp,
                body?.ClientInstanceId, body?.Commit, body?.ClientPublicKey, body?.ClientKeyTier);
            switch (outcome)
            {
                case PairCreateOutcome.WindowClosed:
                    return Results.Json(new { code = "pairing_window_closed" }, UploadJson, statusCode: 403);
                case PairCreateOutcome.InvalidCommit:
                    return Results.Json(new { code = "invalid_commit" }, statusCode: 400);
                case PairCreateOutcome.InvalidInstanceId:
                    return Results.Json(new { code = "invalid_instance_id" }, statusCode: 400);
                case PairCreateOutcome.InvalidPublicKey:
                    return Results.Json(new { code = "invalid_public_key" }, statusCode: 400);
                case PairCreateOutcome.TooManyRequests:
                    return Results.Json(new { code = "too_many_requests" }, statusCode: 429);
                case PairCreateOutcome.Created:
                    break;
                default:
                    return Results.Json(new { code = "pairing_unavailable" }, UploadJson, statusCode: 503);
            }

            control.NotifyDevicesChanged();
            return Results.Json(new
            {
                requestId = ticket!.RequestId,
                status = PairRequestStore.StatusAwaitingReveal,
                ns = ticket.NsHex,
                pollToken = ticket.PollToken,
                expiresInSeconds = (int)PairRequestStore.Lifetime.TotalSeconds
            }, UploadJson, statusCode: 201);
        });

        app.MapPost("/v1/pair/requests/{requestId}/reveal", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var bodyLimit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = 1024;
            }

            PairRevealBody? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<PairRevealBody>(
                    http.Request.Body, UploadJson, http.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { code = "invalid_json" }, statusCode: 400);
            }
            catch (BadHttpRequestException error) when (error.StatusCode == 413)
            {
                return Results.StatusCode(413);
            }

            var requestId = http.Request.RouteValues["requestId"] as string;
            var pollToken = http.Request.Headers["X-Pair-Token"].ToString();
            var outcome = pairs.Reveal(requestId, pollToken, body?.Np, context.Identity.CaDerBase64,
                context.Identity.ServerPublicKeyPin);
            switch (outcome)
            {
                case PairRevealOutcome.NotFound:
                    return Results.Json(new { code = "request_not_found" }, statusCode: 404);
                case PairRevealOutcome.Forbidden:
                    return Results.Json(new { code = "forbidden" }, statusCode: 403);
                case PairRevealOutcome.InvalidState:
                    return Results.Json(new { code = "invalid_state" }, statusCode: 409);
                case PairRevealOutcome.CommitMismatch:
                    return Results.Json(new { code = "commit_mismatch" }, statusCode: 400);
                case PairRevealOutcome.Revealed:
                    break;
                default:
                    return Results.Json(new { code = "invalid_state" }, statusCode: 409);
            }

            control.NotifyDevicesChanged();
            return Results.Json(new { requestId, status = PairRequestStore.StatusPending }, UploadJson);
        });

        app.MapGet("/v1/pair/requests/{requestId}", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var requestId = http.Request.RouteValues["requestId"] as string;
            var pollToken = http.Request.Headers["X-Pair-Token"].ToString();
            var (outcome, response) = pairs.Poll(requestId, pollToken, context.Identity.ServerId, context.DeviceName);

            switch (outcome)
            {
                case PairPollOutcome.NotFound:
                    return Results.Json(new { code = "request_not_found" }, statusCode: 404);
                case PairPollOutcome.Forbidden:
                    return Results.Json(new { code = "forbidden" }, statusCode: 403);
                case PairPollOutcome.Ok:
                    break;
                default:
                    return Results.Json(new { code = "request_not_found" }, statusCode: 404);
            }

            return Results.Json(new
            {
                requestId = response!.RequestId,
                status = response.Status,
                deviceId = response.DeviceId,
                credential = response.Credential,
                serverId = response.ServerId,
                serverName = response.ServerName
            }, UploadJson);
        });

        app.MapPost("/v1/pair/requests/{requestId}/ack", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var requestId = http.Request.RouteValues["requestId"] as string;
            var pollToken = http.Request.Headers["X-Pair-Token"].ToString();
            var name = pairs.GetDeviceName(requestId);
            var clientInstanceId = pairs.GetClientInstanceId(requestId);
            var clientPublicKey = pairs.GetClientPublicKey(requestId);
            var clientKeyTier = pairs.GetClientKeyTier(requestId);
            var remoteIp = http.Connection.RemoteIpAddress?.ToString();
            var (ackOutcome, confirmedDeviceId) = pairs.Acknowledge(requestId, pollToken, candidateDeviceId =>
            {
                try
                {
                    return devices.RecordDevice(candidateDeviceId, null, name ?? "HarmonyOS 手机", "harmonyos",
                        remoteIp, clientInstanceId, clientPublicKey, clientKeyTier);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    return false;
                }
            });

            switch (ackOutcome)
            {
                case PairAcknowledgeOutcome.NotFound:
                    return Results.Json(new { code = "request_not_found" }, statusCode: 404);
                case PairAcknowledgeOutcome.Forbidden:
                    return Results.Json(new { code = "forbidden" }, statusCode: 403);
                case PairAcknowledgeOutcome.InvalidState:
                    return Results.Json(new { code = "not_approved" }, statusCode: 409);
                case PairAcknowledgeOutcome.StorageFailed:
                    return Results.Json(new { code = "device_store_unavailable" }, statusCode: 503);
                case PairAcknowledgeOutcome.Redeemed:
                    break;
                default:
                    return Results.Json(new { code = "not_approved" }, statusCode: 409);
            }

            control.NotifyDevicesChanged();
            return Results.Json(new
            {
                requestId,
                status = PairRequestStore.StatusRedeemed,
                deviceId = confirmedDeviceId,
                serverId = context.Identity.ServerId,
                serverName = context.DeviceName
            }, UploadJson);
        });

        app.MapPost("/v1/pair/requests/{requestId}/cancel", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var requestId = http.Request.RouteValues["requestId"] as string;
            var pollToken = http.Request.Headers["X-Pair-Token"].ToString();
            var (cancelOutcome, cancelStatus) = pairs.CancelByClient(requestId, pollToken);
            switch (cancelOutcome)
            {
                case PairPollOutcome.NotFound:
                    return Results.Json(new { code = "request_not_found" }, statusCode: 404);
                case PairPollOutcome.Forbidden:
                    return Results.Json(new { code = "forbidden" }, statusCode: 403);
                case PairPollOutcome.Ok:
                    break;
                default:
                    return Results.Json(new { code = "request_not_found" }, statusCode: 404);
            }

            control.NotifyDevicesChanged();
            return Results.Json(new
            {
                requestId,
                status = cancelStatus ?? PairRequestStore.StatusCancelled
            }, UploadJson);
        });

        app.MapPost("/v1/auth/challenge", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var bodyLimit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = 1024;
            }

            AuthChallengeBody? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<AuthChallengeBody>(
                    http.Request.Body, UploadJson, http.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { code = "invalid_json" }, statusCode: 400);
            }
            catch (BadHttpRequestException error) when (error.StatusCode == 413)
            {
                return Results.StatusCode(413);
            }

            if (!DeviceSessionAuth.IsValidChallengeRequestFormat(body?.DeviceId, body?.ClientNonce))
            {
                return Results.Json(new { code = "invalid_challenge_request" }, UploadJson, statusCode: 400);
            }

            if (devices.GetDevice(body!.DeviceId) is null)
            {
                return Results.Json(new { code = "device_unknown" }, UploadJson, statusCode: 401);
            }

            var remoteIp = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var result = sessions.IssueChallenge(body.DeviceId, body.ClientNonce, remoteIp, context.Identity);
            if (result is null)
            {
                return Results.Json(new { code = "invalid_challenge_request" }, UploadJson, statusCode: 400);
            }

            if (result.RateLimited)
            {
                return Results.Json(new { code = "too_many_requests" }, statusCode: 429);
            }

            return Results.Json(new
            {
                challengeId = result.ChallengeId,
                serverNonce = result.ServerNonceHex,
                algorithm = result.ServerAlgorithm,
                serverPublicKey = result.ServerPublicKey,
                serverSignature = result.ServerSignature,
                serverKeyTier = context.Identity.KeyStorageTier,
                expiresInSeconds = result.ExpiresInSeconds
            }, UploadJson);
        });

        app.MapPost("/v1/auth/session", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var bodyLimit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = 1024;
            }

            AuthSessionBody? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<AuthSessionBody>(
                    http.Request.Body, UploadJson, http.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { code = "invalid_json" }, statusCode: 400);
            }
            catch (BadHttpRequestException error) when (error.StatusCode == 413)
            {
                return Results.StatusCode(413);
            }

            var attempt = sessions.ExchangeSessionDetailed(body?.ChallengeId, body?.DeviceId, body?.Signature,
                context.Identity, devices.VerifyDeviceSignature);
            if (attempt.Status == SessionExchangeStatus.ChallengeExpired)
            {
                return Results.Json(new { code = "challenge_expired" }, UploadJson, statusCode: 409);
            }

            if (attempt.Status != SessionExchangeStatus.Issued || attempt.Session is not { } session)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            if (devices.GetDevice(body!.DeviceId!) is null)
            {
                sessions.RevokeDevice(body.DeviceId);
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            devices.MarkSeen(body.DeviceId!, http.Connection.RemoteIpAddress?.ToString());
            return Results.Json(new
            {
                sessionToken = session.SessionToken,
                expiresInSeconds = session.ExpiresInSeconds,
                wsTicket = session.WsTicket,
                wsTicketExpiresInSeconds = session.WsTicketExpiresInSeconds
            }, UploadJson);
        });

        app.MapPost("/v1/auth/ws-ticket", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var bodyLimit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = 1024;
            }

            string? bearerToken = null;
            var authorization = http.Request.Headers.Authorization;
            if (authorization is { Count: > 0 } && authorization.ToString() is { Length: > 7 } header &&
                header.AsSpan(0, 7).Equals("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                bearerToken = header[7..];
            }

            if (string.IsNullOrEmpty(bearerToken))
            {
                return Results.Json(new { code = "unauthorized" }, statusCode: 401);
            }

            AuthWsTicketBody? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<AuthWsTicketBody>(
                    http.Request.Body, UploadJson, http.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { code = "invalid_json" }, statusCode: 400);
            }
            catch (BadHttpRequestException error) when (error.StatusCode == 413)
            {
                return Results.StatusCode(413);
            }

            if (ResolveBearerDeviceId(bearerToken) is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            var ticket = sessions.IssueWsTicketFromSession(bearerToken, body?.ClientNonce);
            if (ticket is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            return Results.Json(new
            {
                wsTicket = ticket.WsTicket,
                serverNonce = ticket.ServerNonceHex,
                expiresInSeconds = ticket.ExpiresInSeconds
            }, UploadJson);
        });

        app.MapDelete("/v1/devices/{deviceId}", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var callerId = AuthenticatedDeviceId(http.Request.Headers.Authorization);
            if (callerId is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            // A credential speaks for its own device only. Other devices are removed by the operator on the PC.
            var deviceId = http.Request.RouteValues["deviceId"] as string;
            if (!string.Equals(callerId, deviceId, StringComparison.Ordinal))
            {
                return Results.Json(new { code = "forbidden" }, UploadJson, statusCode: 403);
            }

            if (!devices.Revoke(deviceId))
            {
                return Results.Json(new { code = "device_not_found" }, UploadJson, statusCode: 404);
            }

            // A revoked device stops mirroring before the response returns so the phone clears its screen.
            await context.ScreenMedia.StopActiveSessionAsync("device_revoked", deviceId);
            await control.RevokeAsync(deviceId!, http.RequestAborted);
            control.NotifyDevicesChanged();
            return Results.Json(new { removed = deviceId }, UploadJson);
        });

        app.MapGet("/v1/control", async (HttpContext http) =>
            await HandleControlAsync(http, context, ResolveBearerDeviceId, messages));

        app.MapGet("/v1/media/screen", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";

            // Long-lived credentials must never travel in the URL where they leak into logs and history;
            // only single-use WebSocket tickets are accepted as query parameters.
            if (http.Request.Query.ContainsKey("token"))
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await http.Response.WriteAsJsonAsync(new { code = "unauthorized" }, UploadJson,
                    http.RequestAborted);
                return;
            }

            string? deviceId = null;
            var queryTicket = http.Request.Query["ticket"].ToString();
            if (!string.IsNullOrEmpty(queryTicket))
            {
                if (sessions.TryConsumeWsTicket(queryTicket, context.Identity, out var ticketDeviceId,
                        out _, out _) &&
                    !string.IsNullOrEmpty(ticketDeviceId) && devices.GetDevice(ticketDeviceId) is not null)
                {
                    deviceId = ticketDeviceId;
                }
            }
            else
            {
                var credential = BearerToken(http.Request.Headers.Authorization);
                if (!string.IsNullOrEmpty(credential))
                {
                    deviceId = ResolveBearerDeviceId(credential);
                }
            }

            if (string.IsNullOrEmpty(deviceId) || devices.GetDevice(deviceId) is not { } device)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await http.Response.WriteAsJsonAsync(new { code = "unauthorized" }, UploadJson,
                    http.RequestAborted);
                return;
            }

            if (!http.WebSockets.IsWebSocketRequest)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            devices.MarkSeen(deviceId, http.Connection.RemoteIpAddress?.ToString());
            await context.ScreenMedia.HandleWebSocketAsync(socket, deviceId, device.DeviceName,
                context.TrafficLimiter, context.MediaIdleTimeout, app.Lifetime.ApplicationStopping);
        });

        app.MapGet("/v1/diagnostics/conn-stats", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (AuthenticatedDeviceId(http.Request.Headers.Authorization) is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            return Results.Json(new
            {
                status = "ok",
                protocolVersion = 1,
                tcpConnections = context.ConnectionTracker.TcpConnections,
                httpRequests = context.ConnectionTracker.HttpRequests,
                serverKeyTier = context.Identity.KeyStorageTier
            }, UploadJson);
        });

        app.MapPost("/v1/diagnostics/media-throttle", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (AuthenticatedDeviceId(http.Request.Headers.Authorization) is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            // 生产持久化宿主默认禁止任意已配对手机远程关闭或改写全局跨平面限速器；仅显式开启诊断控制时允许调整。
            if (!context.AllowDiagnosticsThrottleMutation)
            {
                return Results.Json(new { code = "diagnostics_control_disabled" }, UploadJson, statusCode: 403);
            }

            MediaThrottleBody? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<MediaThrottleBody>(
                    http.Request.Body, UploadJson, http.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { code = "invalid_json" }, UploadJson, statusCode: 400);
            }

            context.TrafficLimiter.Configure(body?.Enabled ?? context.TrafficLimiter.Enabled,
                body?.RateBytesPerSecond ?? context.TrafficLimiter.RateBytesPerSecond);
            return Results.Json(new
            {
                enabled = context.TrafficLimiter.Enabled,
                rateBytesPerSecond = context.TrafficLimiter.RateBytesPerSecond,
                activeScreenSessions = context.TrafficLimiter.ActiveScreenSessions,
                isThrottlingActive = context.TrafficLimiter.IsThrottlingActive
            }, UploadJson);
        });

        app.MapPost("/v1/diagnostics/throughput-sink", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (AuthenticatedDeviceId(http.Request.Headers.Authorization) is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            var bodyLimit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = 268_435_456;
            }

            // Drain the request body into a pooled scratch buffer: nothing is written to disk, so the
            // stopwatch measures the effective inbound network throughput alone.
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                long totalBytes = 0;
                var stopwatch = Stopwatch.StartNew();
                while (true)
                {
                    var read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted);
                    if (read == 0)
                    {
                        break;
                    }

                    totalBytes += read;
                }

                stopwatch.Stop();
                return Results.Json(new
                {
                    bytes = totalBytes,
                    elapsedMs = stopwatch.Elapsed.TotalMilliseconds,
                    mbps = totalBytes / (1024.0 * 1024.0) /
                        Math.Max(0.001, stopwatch.Elapsed.TotalSeconds)
                }, UploadJson);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        });

        app.MapGet("/v1/diagnostics/throughput-source", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (AuthenticatedDeviceId(http.Request.Headers.Authorization) is null)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await http.Response.WriteAsJsonAsync(new { code = "unauthorized" }, UploadJson,
                    http.RequestAborted);
                return;
            }

            var bytesRaw = http.Request.Query["bytes"].ToString();
            long bytes = 4_194_304;
            if (!string.IsNullOrEmpty(bytesRaw) &&
                (!long.TryParse(bytesRaw, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out bytes) ||
                 bytes < 1 || bytes > 268_435_456))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await http.Response.WriteAsJsonAsync(new { code = "invalid_bytes" }, UploadJson,
                    http.RequestAborted);
                return;
            }

            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "application/octet-stream";
            http.Response.ContentLength = bytes;

            // The payload streams from a pre-filled in-memory block, so the measurement reflects pure
            // outbound network throughput without any disk read.
            var remaining = bytes;
            while (remaining > 0)
            {
                var slice = ThroughputSourceChunk.AsMemory(0,
                    (int)Math.Min(remaining, ThroughputSourceChunk.Length));
                await http.Response.Body.WriteAsync(slice, http.RequestAborted);
                remaining -= slice.Length;
            }
        });

        app.MapGet("/v1/events", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var deviceId = AuthenticatedDeviceId(http.Request.Headers.Authorization);
            if (deviceId is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            var afterRaw = http.Request.Query["after"].ToString();
            long afterSeq = 0;
            if (!string.IsNullOrEmpty(afterRaw) &&
                (!long.TryParse(afterRaw, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out afterSeq) || afterSeq < 0))
            {
                return Results.Json(new { code = "invalid_cursor" }, UploadJson, statusCode: 400);
            }

            var limitRaw = http.Request.Query["limit"].ToString();
            const int defaultLimit = 100;
            var limit = defaultLimit;
            if (!string.IsNullOrEmpty(limitRaw) &&
                (!int.TryParse(limitRaw, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out limit) || limit < 1))
            {
                return Results.Json(new { code = "invalid_limit" }, UploadJson, statusCode: 400);
            }

            var maxBytesRaw = http.Request.Query["maxBytes"].ToString();
            var maxBytes = EventLogStore.DefaultMaxQueryPayloadBytes;
            if (!string.IsNullOrEmpty(maxBytesRaw) &&
                (!int.TryParse(maxBytesRaw, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out maxBytes) || maxBytes < 1024))
            {
                return Results.Json(new { code = "invalid_max_bytes" }, UploadJson, statusCode: 400);
            }

            var result = events.QueryAfter(deviceId, afterSeq, limit, maxBytes);
            return Results.Json(new
            {
                deviceId = result.DeviceId,
                serverEpoch = result.ServerEpoch,
                afterSeq = result.AfterSeq,
                latestSeq = result.LatestSeq,
                truncated = result.Truncated,
                hasMore = result.HasMore,
                events = result.Events
            }, UploadJson);
        });

        app.MapPost("/v1/messages", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var deviceId = AuthenticatedDeviceId(http.Request.Headers.Authorization);
            if (deviceId is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            var bodyLimit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = 256 * 1024;
            }

            MessageCreateBody? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<MessageCreateBody>(
                    http.Request.Body, UploadJson, http.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { code = "invalid_json" }, UploadJson, statusCode: 400);
            }
            catch (BadHttpRequestException error) when (error.StatusCode == 413)
            {
                return Results.Json(new { code = "message_too_large" }, UploadJson, statusCode: 413);
            }

            try
            {
                var device = devices.GetDevice(deviceId);
                var (record, duplicate) = messages.ReceiveFromDevice(deviceId, device?.DeviceName, body?.RequestId,
                    body?.Kind, body?.Title, body?.Content);
                return Results.Json(new
                {
                    messageId = record.MessageId,
                    requestId = record.RequestId,
                    kind = record.Kind,
                    duplicate,
                    receivedAtUtc = record.CreatedAtUtc
                }, UploadJson, statusCode: duplicate ? 200 : 201);
            }
            catch (MessageStoreException error)
            {
                return Results.Json(new { code = error.Code }, UploadJson, statusCode: error.StatusCode);
            }
        });

        app.MapGet("/v1/messages", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var deviceId = AuthenticatedDeviceId(http.Request.Headers.Authorization);
            if (deviceId is null)
            {
                return Results.Json(new { code = "unauthorized" }, UploadJson, statusCode: 401);
            }

            var direction = http.Request.Query["direction"].ToString();
            var limitRaw = http.Request.Query["limit"].ToString();
            var limit = 50;
            if (!string.IsNullOrEmpty(limitRaw) &&
                !int.TryParse(limitRaw, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out limit))
            {
                return Results.Json(new { code = "invalid_limit" }, UploadJson, statusCode: 400);
            }

            limit = Math.Clamp(limit, 1, 200);

            var filtered = messages.GetMessages(direction, limit, deviceId).ToArray();
            return Results.Json(new { messages = filtered }, UploadJson);
        });

        shares.Changed += status =>
        {
            var active = string.Equals(status.State, "active", StringComparison.Ordinal);
            var offerPayload = new
            {
                active,
                offerId = status.OfferId,
                fileName = status.FileName,
                size = status.Size,
                queueIndex = status.QueueIndex,
                queueTotal = status.QueueTotal
            };

            var pairedIds = devices.GetDevices().Select(device => device.DeviceId).ToArray();
            var envelopes = events.AppendToDevices(pairedIds, "offer_changed", offerPayload);
            foreach (var (devId, env) in envelopes)
            {
                _ = control.SendToAsync(devId, new
                {
                    v = env.V,
                    seq = env.Seq,
                    id = env.Id,
                    ts = env.Ts,
                    type = "offer_changed",
                    active,
                    offerId = status.OfferId,
                    fileName = status.FileName,
                    size = status.Size,
                    queueIndex = status.QueueIndex,
                    queueTotal = status.QueueTotal,
                    payload = offerPayload
                });
            }
        };

        return app;
    }

    /// <summary>
    /// Sends a text or link message from the PC to a paired phone: the message is recorded, appended to the
    /// device's event log, and pushed to the device's live control channel when it is connected.
    /// </summary>
    /// <param name="context">The host context that owns the device store, event log, and control hub.</param>
    /// <param name="messages">The message store that records the outbound message.</param>
    /// <param name="targetDeviceId">Identifier of the paired destination device.</param>
    /// <param name="content">The message body.</param>
    /// <param name="title">An optional title; a default is chosen when omitted.</param>
    /// <param name="cancellationToken">Cancels the realtime push.</param>
    /// <returns>The stored record, the appended event envelope, and whether the realtime push succeeded.</returns>
    /// <exception cref="MessageStoreException">
    /// Thrown with status 404 and code <c>device_not_found</c> when the device is not paired.
    /// </exception>
    public static async Task<(StoredMessageRecord Record, DeviceEventEnvelope Event, bool SentRealtime)>
        SendMessageToDeviceAsync(HostContext context, MessageStore messages, string targetDeviceId,
            string? content, string? title = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(messages);

        var device = context.Devices.GetDevice(targetDeviceId)
            ?? throw new MessageStoreException(404, "device_not_found");

        var record = messages.CreateOutboundToDevice(targetDeviceId, device.DeviceName, content, title,
            deliveredImmediately: false);

        var payload = new
        {
            messageId = record.MessageId,
            kind = record.Kind,
            title = record.Title,
            content = record.Content,
            createdAtMs = record.CreatedAtUtc.ToUnixTimeMilliseconds(),
            senderName = context.DeviceName
        };

        var envelope = context.Events.Append(targetDeviceId, "message.new", payload);

        var sent = await context.Control.SendToAsync(targetDeviceId, new
        {
            v = envelope.V,
            seq = envelope.Seq,
            id = envelope.Id,
            ts = envelope.Ts,
            type = envelope.Type,
            payload = envelope.Payload
        }, cancellationToken);

        return (record, envelope, sent);
    }

    private static void RehydrateUndeliveredMessages(HostContext context, DeviceStore devices,
        EventLogStore events, MessageStore messages)
    {
        var undelivered = messages.ListUndeliveredOutbound();
        if (undelivered.Count == 0)
        {
            return;
        }

        var mountedByDevice = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var record in undelivered)
        {
            if (devices.GetDevice(record.DeviceId) is null)
            {
                continue;
            }

            if (!mountedByDevice.TryGetValue(record.DeviceId, out var mountedIds))
            {
                mountedIds = CollectMountedMessageIds(events, record.DeviceId);
                mountedByDevice[record.DeviceId] = mountedIds;
            }

            if (!mountedIds.Add(record.MessageId))
            {
                continue;
            }

            events.Append(record.DeviceId, "message.new", new
            {
                messageId = record.MessageId,
                kind = record.Kind,
                title = record.Title,
                content = record.Content,
                createdAtMs = record.CreatedAtUtc.ToUnixTimeMilliseconds(),
                senderName = context.DeviceName
            });
        }
    }

    private static HashSet<string> CollectMountedMessageIds(EventLogStore events, string deviceId)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long cursor = 0;
        while (true)
        {
            var page = events.QueryAfter(deviceId, cursor, EventLogStore.MaxQueryLimit, int.MaxValue);
            foreach (var envelope in page.Events)
            {
                if (string.Equals(envelope.Type, "message.new", StringComparison.Ordinal) &&
                    TryExtractMessageId(envelope.Payload, out var messageId))
                {
                    ids.Add(messageId);
                }
            }

            if (!page.HasMore || page.Events.Count == 0)
            {
                break;
            }

            cursor = page.Events[^1].Seq;
        }

        return ids;
    }

    private static bool TryExtractMessageId(object? payload, out string messageId)
    {
        messageId = string.Empty;
        if (payload is null)
        {
            return false;
        }

        try
        {
            var element = payload is JsonElement jsonElement
                ? jsonElement
                : JsonSerializer.SerializeToElement(payload, UploadJson);
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty("messageId", out var property) &&
                property.ValueKind == JsonValueKind.String &&
                property.GetString() is { Length: > 0 } id)
            {
                messageId = id;
                return true;
            }
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
        }

        return false;
    }

    /// <summary>
    /// Builds a minimal TLS 1.3 probe used by the trust-matrix spike. A connection middleware placed before
    /// the HTTPS handshake counts every TCP connection, so a client reusing one socket is distinguishable
    /// from one that opens a new socket, and counters are exposed over the plain /v1/probe routes.
    /// </summary>
    public static WebApplication BuildTrustMatrixProbe(IPAddress address, int port,
        X509Certificate2 serverCertificate, string serverPin, ProbeConnectionTracker tracker,
        Action? onControlProbeReceived = null)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork ||
            address.GetAddressBytes()[0] is 0 or >= 224)
        {
            throw new ArgumentException("Choose a unicast IPv4 address.", nameof(address));
        }

        ArgumentNullException.ThrowIfNull(tracker);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddDebug();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxConcurrentConnections = 128;
            server.Limits.MaxConcurrentUpgradedConnections = 32;
            server.Listen(address, port, listener =>
            {
                listener.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                listener.Use(next => async connectionContext =>
                {
                    tracker.IncrementTcp();
                    await next(connectionContext);
                });
                listener.UseHttps(options =>
                {
                    options.ServerCertificate = serverCertificate;
                    options.SslProtocols = SslProtocols.Tls13;
                });
            });
        });
        builder.Services.AddSingleton<HostDisposables>();
        var app = builder.Build();
        _ = app.Services.GetRequiredService<HostDisposables>();
        app.UseWebSockets();
        app.MapGet("/v1/health", () => Results.Json(new { status = "ok", protocolVersion = 1 }));
        app.MapGet("/v1/probe/conn-stats", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            tracker.IncrementHttp();
            return Results.Json(new
            {
                status = "ok",
                protocolVersion = 1,
                tcpConnections = tracker.TcpConnections,
                httpRequests = tracker.HttpRequests,
                serverPin
            }, UploadJson);
        });
        app.MapPost("/v1/probe/reset-stats", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            tracker.ResetHttp();
            return Results.Json(new
            {
                status = "ok",
                tcpConnections = tracker.TcpConnections,
                httpRequests = tracker.HttpRequests
            }, UploadJson);
        });
        app.MapGet("/m0/control-probe", context =>
            EchoAsync(context, app.Lifetime.ApplicationStopping, onControlProbeReceived, app.Logger));

        return app;
    }

    private static async Task HandleControlAsync(HttpContext http, HostContext context,
        Func<string?, string?> resolveDeviceId, MessageStore messages)
    {
        http.Response.Headers.CacheControl = "no-store";

        string? deviceId = null;
        string? helloServerPubKey = null;
        string? helloServerProof = null;

        var queryTicket = http.Request.Query["ticket"].ToString();
        if (!string.IsNullOrEmpty(queryTicket))
        {
            if (context.Sessions.TryConsumeWsTicket(queryTicket, context.Identity, out var ticketDeviceId,
                    out helloServerPubKey, out helloServerProof) &&
                context.Devices.GetDevice(ticketDeviceId!) is not null)
            {
                deviceId = ticketDeviceId;
            }
        }
        else
        {
            var authorization = http.Request.Headers.Authorization;
            if (authorization is { Count: > 0 } && authorization.ToString() is { Length: > 7 } header &&
                header.AsSpan(0, 7).Equals("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                deviceId = resolveDeviceId(header[7..]);
            }
        }

        if (deviceId is null || !http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = deviceId is null ? StatusCodes.Status401Unauthorized : StatusCodes.Status400BadRequest;
            if (deviceId is null)
            {
                await http.Response.WriteAsJsonAsync(new { code = "unauthorized" }, UploadJson, http.RequestAborted);
            }

            return;
        }

        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        var ip = http.Connection.RemoteIpAddress?.ToString();
        context.Devices.MarkSeen(deviceId, ip);
        var closeToken = context.Control.Register(deviceId, socket, http.RequestAborted,
            () => context.Devices.SetOnline(deviceId, true));
        context.Control.NotifyDevicesChanged();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, closeToken);
        try
        {
            var hello = new
            {
                type = "hello",
                version = 1,
                serverId = context.Identity.ServerId,
                serverEpoch = context.Events.ServerEpoch,
                deviceName = context.DeviceName,
                deviceId,
                autoConnectMode = context.Devices.AutoConnectMode,
                hasActiveOffer = string.Equals(context.Shares.GetStatus().State, "active", StringComparison.Ordinal),
                latestSeq = context.Events.GetLatestSeq(deviceId),
                serverPublicKey = helloServerPubKey,
                serverProof = helloServerProof,
                serverKeyTier = context.Identity.KeyStorageTier
            };
            await context.Control.SendOnAsync(deviceId, socket, hello, cts.Token);
            // 仅在宿主注入了远控处理器时于 hello 后同步推送初始授权状态（默认 false），兼容既有控制通道帧序测试。
            if (context.Control.RemoteInputHandler is not null)
            {
                var remoteEnabled = context.Control.IsRemoteInputEnabled;
                await context.Control.SendRemoteControlStateOnAsync(deviceId, socket, remoteEnabled,
                    remoteEnabled ? RemoteInputProtocol.ReasonEnabled : RemoteInputProtocol.ReasonDisabled,
                    cts.Token);
            }

            var buffer = new byte[MaxMessageBytes + 1];
            var length = 0;
            while (!cts.IsCancellationRequested)
            {
                WebSocketReceiveResult result;
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                idleCts.CancelAfter(context.ControlIdleTimeout);
                try
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length),
                        idleCts.Token);
                }
                catch (OperationCanceledException) when (!cts.IsCancellationRequested)
                {
                    // Idle timeout: the peer sent nothing within the heartbeat window. Best-effort close so the
                    // session unregisters and the device is marked offline.
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "heartbeat timeout",
                            closeTimeout.Token);
                    }
                    catch (Exception error) when (error is WebSocketException or OperationCanceledException or
                        ObjectDisposedException or InvalidOperationException)
                    {
                    }

                    break;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    break;
                }

                length += result.Count;
                if (result.MessageType != WebSocketMessageType.Text || length > MaxMessageBytes)
                {
                    var status = result.MessageType != WebSocketMessageType.Text
                        ? WebSocketCloseStatus.InvalidMessageType
                        : WebSocketCloseStatus.MessageTooBig;
                    await socket.CloseOutputAsync(status, null, CancellationToken.None);
                    break;
                }

                if (!result.EndOfMessage)
                {
                    continue;
                }

                await HandleControlFrameAsync(context, messages, deviceId, buffer.AsMemory(0, length), cts.Token);
                length = 0;
            }

            if (closeToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "revoked",
                        closeTimeout.Token);
                }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException or
                    ObjectDisposedException or InvalidOperationException)
                {
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is WebSocketException or ObjectDisposedException)
        {
            // Includes a socket disposed by the hub because a newer connection replaced this one.
        }
        finally
        {
            context.Control.Unregister(deviceId, socket, () => context.Devices.SetOnline(deviceId, false));
            context.Control.NotifyDevicesChanged();
        }
    }

    private static async Task HandleControlFrameAsync(HostContext context, MessageStore messages, string deviceId,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var recvUs = CurrentUnixMicroseconds();
        ControlFrame? frame;
        try
        {
            frame = JsonSerializer.Deserialize<ControlFrame>(payload.Span, UploadJson);
        }
        catch (JsonException)
        {
            return;
        }

        if (frame is null)
        {
            return;
        }

        switch (frame.Type)
        {
            case "ping":
                context.Control.TryUpdateBatteryStatus(deviceId, frame.BatteryPercent, frame.IsCharging);
                await context.Control.SendToAsync(deviceId, new { type = "pong", ts = frame.Ts }, cancellationToken);
                break;
            case "hello":
                // The device may rename itself and report its client instance id when none is recorded yet.
                // It cannot take an id that another device holds; see DeviceStore.BindClientInstance.
                if (context.Devices.BindClientInstance(deviceId, frame.ClientInstanceId, frame.DeviceName))
                {
                    context.Control.NotifyDevicesChanged();
                }

                context.Control.TryUpdateBatteryStatus(deviceId, frame.BatteryPercent, frame.IsCharging);
                break;
            case "clock.sync":
                if (frame.T1 is { } clientT1)
                {
                    var sendUs = CurrentUnixMicroseconds();
                    await context.Control.SendToAsync(deviceId, new
                    {
                        type = "clock.sync.ack",
                        t1 = clientT1,
                        t2 = recvUs,
                        t3 = sendUs
                    }, cancellationToken);
                }

                break;
            case "message.ack":
                if (!string.IsNullOrWhiteSpace(frame.MessageId))
                {
                    messages.MarkDelivered(deviceId, frame.MessageId);
                }

                context.Devices.MarkSeen(deviceId, null);
                break;
            case RemoteInputProtocol.MessageTypeRemoteControlPresence:
                context.Control.SetRemoteControlPresence(deviceId, frame.Active == true);
                break;
            case RemoteInputProtocol.MessageTypeRemoteInput:
                await HandleRemoteInputAsync(context.Control, deviceId, payload, cancellationToken);
                break;
        }
    }

    private static async Task HandleRemoteInputAsync(ControlChannelHub control, string deviceId,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var handler = control.RemoteInputHandler;
        if (handler is null || !handler.IsEnabled)
        {
            await control.SendRemoteControlStateAsync(deviceId, false, RemoteInputProtocol.ReasonDisabled,
                cancellationToken);
            return;
        }

        if (!RemoteInputProtocol.ParseAndValidate(payload.Span, out var command, out var ignored, out _) ||
            ignored || command is null)
        {
            return;
        }

        var isSafeRelease = command is { Kind: RemoteInputKind.Click, Button: RemoteMouseButton.LeftUp };
        if (!isSafeRelease && !control.TryConsumeRemoteInput(deviceId, command.Kind))
        {
            return;
        }

        if (!handler.TryExecute(deviceId, command, out var errorReason))
        {
            if (string.Equals(errorReason, RemoteInputProtocol.ReasonDisabled, StringComparison.Ordinal))
            {
                await control.SendRemoteControlStateAsync(deviceId, false, RemoteInputProtocol.ReasonDisabled,
                    cancellationToken);
            }
            else if (string.Equals(errorReason, RemoteInputProtocol.ReasonUipiBlocked, StringComparison.Ordinal))
            {
                await control.SendRemoteControlStateAsync(deviceId, handler.IsEnabled,
                    RemoteInputProtocol.ReasonUipiBlocked, cancellationToken);
            }
        }
    }

    private static long CurrentUnixMicroseconds() =>
        (DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / 10;

    private static WebApplication BuildDiagnostics(IPAddress address, int port, X509Certificate2 serverCertificate,
        Action? onControlProbeReceived, Func<X509Certificate2>? currentCertificate = null,
        ProbeConnectionTracker? tracker = null, bool enableControlProbe = true)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork ||
            address.GetAddressBytes()[0] is 0 or >= 224)
        {
            throw new ArgumentException("Choose a unicast IPv4 address.", nameof(address));
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddDebug();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxConcurrentConnections = 128;
            server.Limits.MaxConcurrentUpgradedConnections = 32;
            server.Listen(address, port, listener =>
            {
                listener.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                if (tracker is not null)
                {
                    listener.Use(next => async connectionContext =>
                    {
                        tracker.IncrementTcp();
                        await next(connectionContext);
                    });
                }

                if (currentCertificate is null)
                {
                    listener.UseHttps(options =>
                    {
                        options.ServerCertificate = serverCertificate;
                        options.SslProtocols = SslProtocols.Tls13;
                    });
                    return;
                }

                var certificates = new ServerCertificateSource(currentCertificate);
                listener.UseHttps(new TlsHandshakeCallbackOptions
                {
                    OnConnection = _ => ValueTask.FromResult(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = certificates.Current(),
                        EnabledSslProtocols = SslProtocols.Tls13
                    })
                });
            });
        });
        builder.Services.AddSingleton<HostDisposables>();
        var app = builder.Build();
        _ = app.Services.GetRequiredService<HostDisposables>();
        app.UseWebSockets();
        if (tracker is not null)
        {
            app.Use(async (_, next) =>
            {
                tracker.IncrementHttp();
                await next();
            });
        }

        app.MapGet("/v1/health", () => Results.Json(new { status = "ok", protocolVersion = 1 }));
        if (enableControlProbe)
        {
            app.MapGet("/m0/control-probe", context =>
                EchoAsync(context, app.Lifetime.ApplicationStopping, onControlProbeReceived, app.Logger));
        }

        return app;
    }

    /// <summary>
    /// Supplies the TLS certificate context for new connections. The context is built once per certificate,
    /// as Kestrel does for a fixed certificate, and rebuilt only when the identity hands out a new one.
    /// </summary>
    private sealed class ServerCertificateSource(Func<X509Certificate2> currentCertificate)
    {
        private readonly object _gate = new();
        private X509Certificate2? _certificate;
        private SslStreamCertificateContext? _context;

        public SslStreamCertificateContext Current()
        {
            var certificate = currentCertificate();
            lock (_gate)
            {
                if (_context is null || !ReferenceEquals(certificate, _certificate))
                {
                    _context = SslStreamCertificateContext.Create(certificate, additionalCertificates: null);
                    _certificate = certificate;
                }

                return _context;
            }
        }
    }

    private sealed class HostDisposables : IDisposable
    {
        private readonly object _gate = new();
        private readonly List<IDisposable> _items = [];

        public void Register(IDisposable item)
        {
            lock (_gate)
            {
                _items.Add(item);
            }
        }

        public void Dispose()
        {
            List<IDisposable> snapshot;
            lock (_gate)
            {
                snapshot = [.. _items];
                _items.Clear();
            }

            foreach (var item in snapshot)
            {
                item.Dispose();
            }
        }
    }

    private static void EnableUploads(WebApplication app, UploadStore store, Func<string, bool> authorize,
        Func<string, string?>? resolveDeviceId = null, TransferTrafficLimiter? limiter = null)
    {
        app.Services.GetRequiredService<HostDisposables>().Register(store);
        app.Lifetime.ApplicationStopped.Register(store.Dispose);

        app.MapPost("/v1/uploads", context =>
            HandleAsync(context, authorize, resolveDeviceId, async ownerDeviceId =>
            {
                UploadCreateRequest? request;
                try
                {
                    request = await JsonSerializer.DeserializeAsync<UploadCreateRequest>(
                        context.Request.Body, UploadJson, context.RequestAborted);
                }
                catch (JsonException)
                {
                    throw new UploadException(400, "invalid_json");
                }

                if (request is null)
                {
                    throw new UploadException(400, "invalid_json");
                }

                var result = await store.CreateAsync(request.RequestId, request.FileName, request.Size,
                    request.Sha256, context.RequestAborted, ownerDeviceId);
                return (result.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK, result.Status);
            }));

        app.MapGet("/v1/uploads/{uploadId}", context =>
            HandleAsync(context, authorize, resolveDeviceId, async ownerDeviceId =>
            {
                var status = await store.GetAsync(context.Request.RouteValues["uploadId"] as string,
                    context.RequestAborted, ownerDeviceId);
                return (StatusCodes.Status200OK, status);
            }));

        app.MapPut("/v1/uploads/{uploadId}/chunks/{offset}", context =>
            HandleAsync(context, authorize, resolveDeviceId, async ownerDeviceId =>
            {
                var uploadId = context.Request.RouteValues["uploadId"] as string;
                if (!long.TryParse(context.Request.RouteValues["offset"] as string,
                        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out var offset))
                {
                    throw new UploadException(400, "invalid_offset");
                }

                Stream chunkStream = context.Request.Body;
                if (limiter is not null)
                {
                    // Every block read from the wire is charged to the shared token bucket before it
                    // reaches the store, so upload traffic yields to active screen mirroring.
                    chunkStream = new ThrottledReadStream(context.Request.Body, limiter);
                }

                var status = await store.PutChunkAsync(uploadId, offset, context.Request.ContentLength,
                    chunkStream, context.RequestAborted,
                    expectedChunkSha256: context.Request.Headers["X-Chunk-Sha256"].FirstOrDefault(),
                    ownerDeviceId: ownerDeviceId);
                return (StatusCodes.Status200OK, status);
            }));

        app.MapPost("/v1/uploads/{uploadId}/complete", context =>
            HandleAsync(context, authorize, resolveDeviceId, async ownerDeviceId =>
            {
                var status = await store.CompleteAsync(context.Request.RouteValues["uploadId"] as string,
                    context.RequestAborted, ownerDeviceId);
                return (StatusCodes.Status200OK, status);
            }));

        app.MapDelete("/v1/uploads/{uploadId}", context =>
            HandleAsync(context, authorize, resolveDeviceId, async ownerDeviceId =>
            {
                var status = await store.CancelAsync(context.Request.RouteValues["uploadId"] as string,
                    context.RequestAborted, ownerDeviceId);
                return (StatusCodes.Status200OK, status);
            }));
    }

    private static string? BearerToken(string? authorization)
    {
        if (authorization is null || authorization.Length <= 7 ||
            !authorization.AsSpan(0, 7).Equals("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return authorization[7..];
    }

    private static void EnableOffers(WebApplication app, ShareStore store, Func<string, bool> authorize,
        TransferTrafficLimiter? limiter = null)
    {
        app.Lifetime.ApplicationStopped.Register(store.Dispose);
        app.MapGet("/v1/offers", async context =>
            await HandleOfferAsync(context, authorize, async () =>
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsJsonAsync(new { offers = store.GetOffers() }, OfferJson,
                    context.RequestAborted);
            }));

        app.MapGet("/v1/offers/{offerId}", async context =>
            await HandleOfferAsync(context, authorize, async () =>
            {
                var offerId = context.Request.RouteValues["offerId"] as string;
                var offer = store.GetOffer(offerId);
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsJsonAsync(offer, OfferJson, context.RequestAborted);
                if (offer.Size == 0)
                {
                    store.RecordZeroByteOfferDelivered(offerId);
                }
            }));

        app.MapGet("/v1/offers/{offerId}/chunks/{offset}", async context =>
            await HandleOfferAsync(context, authorize, async () =>
            {
                var offerId = context.Request.RouteValues["offerId"] as string;
                var offsetText = context.Request.RouteValues["offset"] as string ?? string.Empty;
                using var chunk = await store.ReadChunkPooledAsync(
                    offerId,
                    offsetText,
                    context.RequestAborted);
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = chunk.Length;
                if (limiter is { IsThrottlingActive: true })
                {
                    // Slice the pooled block into 64 KiB writes so the token bucket paces the download
                    // while a screen-mirroring session shares the same link.
                    var pending = chunk.Memory;
                    while (!pending.IsEmpty)
                    {
                        var slice = pending[..Math.Min(pending.Length, 65536)];
                        await limiter.ConsumeAsync(slice.Length, context.RequestAborted);
                        await context.Response.Body.WriteAsync(slice, context.RequestAborted);
                        pending = pending[slice.Length..];
                    }

                    if (long.TryParse(offsetText, System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out var throttledOffset))
                    {
                        store.RecordChunkDelivered(offerId, throttledOffset, chunk.Length);
                    }

                    return;
                }

                await context.Response.Body.WriteAsync(chunk.Memory, context.RequestAborted);
                if (long.TryParse(offsetText, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsedOffset))
                {
                    store.RecordChunkDelivered(offerId, parsedOffset, chunk.Length);
                }
            }));
    }

    private static async Task HandleOfferAsync(HttpContext context, Func<string, bool> authorize,
        Func<Task> handler)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorized(context.Request.Headers.Authorization, authorize))
        {
            await WriteOfferErrorAsync(context, StatusCodes.Status401Unauthorized, "unauthorized");
            return;
        }

        try
        {
            await handler();
        }
        catch (ShareException error)
        {
            await WriteOfferErrorAsync(context, error.StatusCode, error.Code);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            await WriteOfferErrorAsync(context, StatusCodes.Status500InternalServerError, "share_read_failed");
        }
    }

    private static Task WriteOfferErrorAsync(HttpContext context, int statusCode, string code)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new { code }, OfferJson, context.RequestAborted);
    }

    /// <summary>
    /// Read-oriented pass-through stream that charges every block read from the wrapped request body to the
    /// shared transfer limiter, so chunked uploads obey the token bucket while screen mirroring is active.
    /// The limiter is consulted per read and only when throttling is on, so the unthrottled path stays
    /// allocation- and delay-free.
    /// </summary>
    private sealed class ThrottledReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly TransferTrafficLimiter? _limiter;

        public ThrottledReadStream(Stream inner, TransferTrafficLimiter? limiter)
        {
            _inner = inner;
            _limiter = limiter;
        }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => _inner.CanSeek;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken);
            if (read > 0 && _limiter is { IsThrottlingActive: true })
            {
                await _limiter.ConsumeAsync(read, cancellationToken);
            }

            return read;
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    }

    private static async Task HandleAsync(HttpContext context, Func<string, bool> authorize,
        Func<string, string?>? resolveDeviceId,
        Func<string?, Task<(int StatusCode, UploadStatus Status)>> handler)
    {
        var token = BearerToken(context.Request.Headers.Authorization);
        string? ownerDeviceId = null;
        if (resolveDeviceId is not null)
        {
            // Resolve and authorize device ownership in a single atomic lookup so mid-request revocation
            // can never degrade ownerDeviceId to null and create an ownerless upload.
            if (token is null)
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "unauthorized");
                return;
            }

            ownerDeviceId = resolveDeviceId(token);
            if (string.IsNullOrEmpty(ownerDeviceId))
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "unauthorized");
                return;
            }
        }
        else if (token is null || !authorize(token))
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "unauthorized");
            return;
        }

        try
        {
            var (statusCode, status) = await handler(ownerDeviceId);
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsJsonAsync(status, UploadJson, context.RequestAborted);
        }
        catch (UploadException error)
        {
            await WriteErrorAsync(context, error.StatusCode, error.Code, error.ActiveUploadId);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "storage_write_failed");
        }
    }

    private static bool IsAuthorized(string? authorization, Func<string, bool> authorize)
    {
        if (authorization is null || authorization.Length <= 7 ||
            !authorization.AsSpan(0, 7).Equals("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return authorize(authorization[7..]);
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string code,
        string? activeUploadId = null)
    {
        context.Response.StatusCode = statusCode;
        return string.IsNullOrEmpty(activeUploadId)
            ? context.Response.WriteAsJsonAsync(new UploadError(code), UploadJson, context.RequestAborted)
            : context.Response.WriteAsJsonAsync(new UploadConflictError(code, activeUploadId), UploadJson,
                context.RequestAborted);
    }

    private sealed record UploadCreateRequest(string? RequestId, string? FileName, long? Size, string? Sha256);

    private sealed record UploadError(string Code);
    private sealed record UploadConflictError(string Code, string ActiveUploadId);
    private sealed record PairRequest(string? Token, string? ClientName, string? ClientInstanceId,
        string? ClientPublicKey, string? ClientKeyTier);
    private sealed record PairRequestBody(string? ClientName, string? Platform, string? ClientInstanceId,
        string? Commit, string? ClientPublicKey, string? ClientKeyTier);

    private sealed record PairRevealBody(string? Np);
    private sealed record AuthChallengeBody(string? DeviceId, string? ClientNonce);
    private sealed record AuthSessionBody(string? ChallengeId, string? DeviceId, string? Signature);
    private sealed record AuthWsTicketBody(string? ClientNonce);
    private sealed record MediaThrottleBody(bool? Enabled, long? RateBytesPerSecond);
    private sealed record ControlFrame(string? Type, long Ts, string? DeviceName, string? ClientInstanceId,
        long? T1, string? MessageId, long? Seq, JsonElement? BatteryPercent = null, JsonElement? IsCharging = null,
        bool? Active = null);
    private sealed record MessageCreateBody(string? RequestId, string? Kind, string? Title, string? Content,
        long? CreatedAtMs);

    private static async Task EchoAsync(HttpContext context, CancellationToken stoppingToken,
        Action? onControlProbeReceived, ILogger logger)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var cancellation = timeout.Token;
        var message = new byte[MaxMessageBytes + 1];
        var length = 0;

        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(message.AsMemory(length), cancellation);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellation);
                    return;
                }

                length += result.Count;
                if (result.MessageType != WebSocketMessageType.Text || length > MaxMessageBytes)
                {
                    var status = result.MessageType != WebSocketMessageType.Text
                        ? WebSocketCloseStatus.InvalidMessageType
                        : WebSocketCloseStatus.MessageTooBig;
                    await socket.CloseOutputAsync(status, null, cancellation);
                    return;
                }

                if (result.EndOfMessage)
                {
                    if (message.AsSpan(0, length).SequenceEqual(ControlProbe))
                    {
                        NotifyControlProbe(onControlProbeReceived, logger);
                    }

                    await socket.SendAsync(message.AsMemory(0, length), WebSocketMessageType.Text, true, cancellation);
                    length = 0;
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            socket.Abort();
        }
        catch (WebSocketException)
        {
            socket.Abort();
        }
    }

    private static void NotifyControlProbe(Action? onControlProbeReceived, ILogger logger)
    {
        if (onControlProbeReceived is null)
        {
            return;
        }

        try
        {
            onControlProbeReceived();
        }
        catch (Exception error)
        {
            logger.LogError(error, "Control probe observer failed.");
        }
    }
}
