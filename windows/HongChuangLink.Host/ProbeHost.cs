using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HongChuangLink.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HongChuangLink.Host;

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
    public TimeSpan ControlIdleTimeout { get; init; } = TimeSpan.FromSeconds(45);
    public PairingSession? Pairing { get; init; }
}

public static class ProbeHost
{
    private const int MaxMessageBytes = 4096;
    private static ReadOnlySpan<byte> ControlProbe => "HongChuang-Link M0 WSS probe"u8;
    private static readonly JsonSerializerOptions UploadJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions OfferJson = new(JsonSerializerDefaults.Web);

    public static WebApplication Build(IPAddress address, int port, X509Certificate2 serverCertificate) =>
        Build(address, port, serverCertificate, null, null, null);

    public static WebApplication Build(IPAddress address, int port, X509Certificate2 serverCertificate,
        Action? onControlProbeReceived) =>
        Build(address, port, serverCertificate, onControlProbeReceived, null, null);

    public static WebApplication Build(IPAddress address, int port, X509Certificate2 serverCertificate,
        Action? onControlProbeReceived, string? bearerToken, string? storageRoot)
    {
        var app = BuildDiagnostics(address, port, serverCertificate, onControlProbeReceived);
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
        var app = BuildDiagnostics(address, port, serverCertificate, null);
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
            context.Identity.GetCurrentServerCertificate);
        var devices = context.Devices;
        var pairs = context.PairRequests;
        var control = context.Control;
        var shares = context.Shares;
        var sessions = context.Sessions;

        devices.DeviceReplaced += replacedId =>
        {
            sessions.RevokeDevice(replacedId);
            _ = control.RevokeAsync(replacedId);
        };
        devices.DeviceRevoked += revokedId => { sessions.RevokeDevice(revokedId); };

        string? ResolveBearerDeviceId(string? token)
        {
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }

            var sessionDeviceId = sessions.ResolveSessionDeviceId(token);
            if (sessionDeviceId is not null)
            {
                if (devices.GetDevice(sessionDeviceId) is not null)
                {
                    return sessionDeviceId;
                }

                sessions.RevokeDevice(sessionDeviceId);
                return null;
            }

            // Legacy symmetric devices authenticate by their long-lived credential.
            return devices.FindDeviceIdByCredential(token);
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

        EnableUploads(app, new UploadStore(context.StorageRoot), Authorize);
        EnableOffers(app, shares, Authorize);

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

            if (!string.IsNullOrEmpty(request?.ClientPublicKey) &&
                !DeviceSessionAuth.TryNormalizeP256Spki(request.ClientPublicKey, out _))
            {
                return Results.Json(new { code = "invalid_public_key" }, UploadJson, statusCode: 400);
            }

            var begun = context.Pairing?.BeginRedeem(request?.Token, request?.ClientName, request?.ClientInstanceId,
                request?.ClientPublicKey, http.Connection.RemoteIpAddress?.ToString());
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

            if (!devices.RecordDevice(begun.DeviceId, begun.Credential, request?.ClientName, "harmonyos",
                    http.Connection.RemoteIpAddress?.ToString(), request?.ClientInstanceId, request?.ClientPublicKey))
            {
                return Results.Json(new { code = "invalid_public_key" }, UploadJson, statusCode: 400);
            }

            context.Pairing?.ResetPairedForMultiDevice();
            control.NotifyDevicesChanged();
            return Results.Json(new { deviceId = begun.DeviceId, credential = begun.Credential }, UploadJson,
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
            spkiSha256 = context.Identity.ServerPublicKeyPin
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
                deviceName = context.DeviceName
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
                body?.ClientInstanceId, body?.Commit, body?.ClientPublicKey);
            switch (outcome)
            {
                case PairCreateOutcome.InvalidCommit:
                    return Results.Json(new { code = "invalid_commit" }, statusCode: 400);
                case PairCreateOutcome.InvalidInstanceId:
                    return Results.Json(new { code = "invalid_instance_id" }, statusCode: 400);
                case PairCreateOutcome.InvalidPublicKey:
                    return Results.Json(new { code = "invalid_public_key" }, statusCode: 400);
                case PairCreateOutcome.TooManyRequests:
                    return Results.Json(new { code = "too_many_requests" }, statusCode: 429);
            }

            // The operator is not prompted until the phone reveals its nonce and the request reaches "pending".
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
            }

            control.NotifyDevicesChanged();
            return Results.Json(new { requestId, status = PairRequestStore.StatusPending }, UploadJson);
        });

        app.MapGet("/v1/pair/requests/{requestId}", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var requestId = http.Request.RouteValues["requestId"] as string;
            var pollToken = http.Request.Headers["X-Pair-Token"].ToString();
            var name = pairs.GetDeviceName(requestId);
            var clientInstanceId = pairs.GetClientInstanceId(requestId);
            var clientPublicKey = pairs.GetClientPublicKey(requestId);
            var (outcome, response) = pairs.Poll(requestId, pollToken, () =>
            {
                var added = devices.AddDevice(name ?? "HarmonyOS 手机", "harmonyos",
                    http.Connection.RemoteIpAddress?.ToString(), clientInstanceId, clientPublicKey)
                    ?? throw new InvalidOperationException("Device store is unavailable.");
                return (added.DeviceId, string.IsNullOrEmpty(added.Credential) ? null : added.Credential);
            }, context.Identity.ServerId, context.DeviceName);

            switch (outcome)
            {
                case PairPollOutcome.NotFound:
                    return Results.Json(new { code = "request_not_found" }, statusCode: 404);
                case PairPollOutcome.Forbidden:
                    return Results.Json(new { code = "forbidden" }, statusCode: 403);
            }

            if (response!.Status == PairRequestStore.StatusApproved)
            {
                control.NotifyDevicesChanged();
            }

            return Results.Json(new
            {
                requestId = response.RequestId,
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
            if (!pairs.Acknowledge(requestId, pollToken))
            {
                return Results.Json(new { code = "request_not_found" }, statusCode: 404);
            }

            return Results.Json(new { requestId, status = PairRequestStore.StatusRedeemed }, UploadJson);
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

            var remoteIp = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var result = sessions.IssueChallenge(body?.DeviceId, body?.ClientNonce, remoteIp, context.Identity);
            if (result is null)
            {
                return Results.Json(new { code = "invalid_challenge_request" }, statusCode: 400);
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

            var session = sessions.ExchangeSession(body?.ChallengeId, body?.DeviceId, body?.Signature,
                context.Identity, devices.VerifyDeviceSignature);
            if (session is null)
            {
                return Results.Json(new { code = "unauthorized" }, statusCode: 401);
            }

            devices.MarkSeen(body!.DeviceId!, http.Connection.RemoteIpAddress?.ToString());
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

            var ticket = sessions.IssueWsTicketFromSession(bearerToken, body?.ClientNonce);
            if (ticket is null && devices.FindDeviceIdByCredential(bearerToken) is { } legacyDeviceId)
            {
                ticket = sessions.IssueWsTicketForDevice(legacyDeviceId, body?.ClientNonce);
            }

            if (ticket is null)
            {
                return Results.Json(new { code = "unauthorized" }, statusCode: 401);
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

            await control.RevokeAsync(deviceId!, http.RequestAborted);
            control.NotifyDevicesChanged();
            return Results.Json(new { removed = deviceId }, UploadJson);
        });

        app.MapGet("/v1/control", async (HttpContext http) =>
            await HandleControlAsync(http, context, ResolveBearerDeviceId));

        shares.Changed += status =>
        {
            _ = control.BroadcastAsync(new
            {
                type = "offer_changed",
                active = string.Equals(status.State, "active", StringComparison.Ordinal),
                offerId = status.OfferId,
                fileName = status.FileName,
                size = status.Size
            });
        };

        return app;
    }

    private static async Task HandleControlAsync(HttpContext http, HostContext context,
        Func<string?, string?> resolveDeviceId)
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
                deviceName = context.DeviceName,
                deviceId,
                autoConnectMode = context.Devices.AutoConnectMode,
                hasActiveOffer = string.Equals(context.Shares.GetStatus().State, "active", StringComparison.Ordinal),
                serverPublicKey = helloServerPubKey,
                serverProof = helloServerProof
            };
            await context.Control.SendOnAsync(deviceId, socket, hello, cts.Token);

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

                await HandleControlFrameAsync(context, deviceId, buffer.AsMemory(0, length), cts.Token);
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

    private static async Task HandleControlFrameAsync(HostContext context, string deviceId,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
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
                await context.Control.SendToAsync(deviceId, new { type = "pong", ts = frame.Ts }, cancellationToken);
                break;
            case "hello":
                // The device may rename itself and report its client instance id when none is recorded yet.
                // It cannot take an id that another device holds; see DeviceStore.BindClientInstance.
                if (context.Devices.BindClientInstance(deviceId, frame.ClientInstanceId, frame.DeviceName))
                {
                    context.Control.NotifyDevicesChanged();
                }
                break;
        }
    }

    private static WebApplication BuildDiagnostics(IPAddress address, int port, X509Certificate2 serverCertificate,
        Action? onControlProbeReceived, Func<X509Certificate2>? currentCertificate = null)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork ||
            address.GetAddressBytes()[0] is 0 or >= 224)
        {
            throw new ArgumentException("Choose a unicast IPv4 address.", nameof(address));
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
            server.Listen(address, port, listener =>
            {
                listener.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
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
            }));
        builder.Services.AddSingleton<HostDisposables>();
        var app = builder.Build();
        _ = app.Services.GetRequiredService<HostDisposables>();
        app.UseWebSockets();
        app.MapGet("/v1/health", () => Results.Json(new { status = "ok", protocolVersion = 1 }));
        app.MapGet("/m0/control-probe", context =>
            EchoAsync(context, app.Lifetime.ApplicationStopping, onControlProbeReceived, app.Logger));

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

    private static void EnableUploads(WebApplication app, UploadStore store, Func<string, bool> authorize)
    {
        app.Services.GetRequiredService<HostDisposables>().Register(store);
        app.Lifetime.ApplicationStopped.Register(store.Dispose);
        app.MapPost("/v1/uploads", context =>
            HandleAsync(context, authorize, async () =>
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
                    request.Sha256, context.RequestAborted);
                return (result.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK, result.Status);
            }));

        app.MapGet("/v1/uploads/{uploadId}", context =>
            HandleAsync(context, authorize, async () =>
            {
                var status = await store.GetAsync(context.Request.RouteValues["uploadId"] as string,
                    context.RequestAborted);
                return (StatusCodes.Status200OK, status);
            }));

        app.MapPut("/v1/uploads/{uploadId}/chunks/{offset}", context =>
            HandleAsync(context, authorize, async () =>
            {
                var uploadId = context.Request.RouteValues["uploadId"] as string;
                if (!long.TryParse(context.Request.RouteValues["offset"] as string,
                        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out var offset))
                {
                    throw new UploadException(400, "invalid_offset");
                }

                var status = await store.PutChunkAsync(uploadId, offset, context.Request.ContentLength,
                    context.Request.Body, context.RequestAborted);
                return (StatusCodes.Status200OK, status);
            }));

        app.MapPost("/v1/uploads/{uploadId}/complete", context =>
            HandleAsync(context, authorize, async () =>
            {
                var status = await store.CompleteAsync(context.Request.RouteValues["uploadId"] as string,
                    context.RequestAborted);
                return (StatusCodes.Status200OK, status);
            }));

        app.MapDelete("/v1/uploads/{uploadId}", context =>
            HandleAsync(context, authorize, async () =>
            {
                var status = await store.CancelAsync(context.Request.RouteValues["uploadId"] as string,
                    context.RequestAborted);
                return (StatusCodes.Status200OK, status);
            }));
    }

    private static void EnableOffers(WebApplication app, ShareStore store, Func<string, bool> authorize)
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
                var offer = store.GetOffer(context.Request.RouteValues["offerId"] as string);
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsJsonAsync(offer, OfferJson, context.RequestAborted);
            }));

        app.MapGet("/v1/offers/{offerId}/chunks/{offset}", async context =>
            await HandleOfferAsync(context, authorize, async () =>
            {
                using var chunk = await store.ReadChunkPooledAsync(
                    context.Request.RouteValues["offerId"] as string,
                    context.Request.RouteValues["offset"] as string ?? string.Empty,
                    context.RequestAborted);
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = chunk.Length;
                await context.Response.Body.WriteAsync(chunk.Memory, context.RequestAborted);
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

    private static async Task HandleAsync(HttpContext context, Func<string, bool> authorize,
        Func<Task<(int StatusCode, UploadStatus Status)>> handler)
    {
        if (!IsAuthorized(context.Request.Headers.Authorization, authorize))
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "unauthorized");
            return;
        }

        try
        {
            var (statusCode, status) = await handler();
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsJsonAsync(status, UploadJson, context.RequestAborted);
        }
        catch (UploadException error)
        {
            await WriteErrorAsync(context, error.StatusCode, error.Code);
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

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string code)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new UploadError(code), UploadJson, context.RequestAborted);
    }

    private sealed record UploadCreateRequest(string? RequestId, string? FileName, long? Size, string? Sha256);

    private sealed record UploadError(string Code);
    private sealed record PairRequest(string? Token, string? ClientName, string? ClientInstanceId,
        string? ClientPublicKey);
    private sealed record PairRequestBody(string? ClientName, string? Platform, string? ClientInstanceId,
        string? Commit, string? ClientPublicKey);

    private sealed record PairRevealBody(string? Np);
    private sealed record AuthChallengeBody(string? DeviceId, string? ClientNonce);
    private sealed record AuthSessionBody(string? ChallengeId, string? DeviceId, string? Signature);
    private sealed record AuthWsTicketBody(string? ClientNonce);
    private sealed record ControlFrame(string? Type, long Ts, string? DeviceName, string? ClientInstanceId);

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
