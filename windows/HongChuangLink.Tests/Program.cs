using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HongChuangLink.Core;
using HongChuangLink.Host;
using HongChuangLink.Media;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 核心通信协议、TLS 信任校验、可恢复分块上传、设备配对、持久身份续期与非对称挑战认证集成测试套件。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class CoreProtocolAndPairingTests
{
    /// <summary>
    /// 验证 HTTPS 健康检查、错误 CA/错误 IP SAN 握手拦截、WSS 分片回显、控制探针计数、宿主优雅停机及可恢复分块上传协议。
    /// </summary>
    [Fact]
    public async Task M0HealthTlsWssProbeAndResumableUploadAsync()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = cancellation.Token;
        using var identity = ProbeIdentity.Create(IPAddress.Loopback);
        using var mismatched = ProbeIdentity.Create(IPAddress.Parse("127.0.0.2"));
        var controlProbeCount = 0;
        await using var host = ProbeHost.Build(IPAddress.Loopback, 0, identity.ServerCertificate,
            () => Interlocked.Increment(ref controlProbeCount));
        await using var wrongAddressHost = ProbeHost.Build(IPAddress.Loopback, 0, mismatched.ServerCertificate);
        await host.StartAsync(token);
        await wrongAddressHost.StartAsync(token);

        var origin = new Uri(host.Urls.Single());
        var wrongAddress = new Uri(wrongAddressHost.Urls.Single());
        using var trusted = new HttpClient(CreateHandler(identity.Authority));
        using var untrusted = new HttpClient(CreateHandler(mismatched.Authority));
        using var trustedWrongAddress = new HttpClient(CreateHandler(mismatched.Authority));

        using var uploadsDisabled = await trusted.GetAsync(new Uri(origin, "/v1/uploads/AAAAAAAAAAAAAAAAAAAAAA"), token);
        Require(uploadsDisabled.StatusCode == HttpStatusCode.NotFound, "uploads disabled without configuration");
        using var pairingDisabled = await trusted.PostAsJsonAsync(new Uri(origin, "/v1/pair"), new { token = "unused" }, token);
        Require(pairingDisabled.StatusCode == HttpStatusCode.NotFound, "pairing disabled in diagnostics mode");

        using var health = JsonDocument.Parse(await trusted.GetStringAsync(new Uri(origin, "/v1/health"), token));
        Require(health.RootElement.GetProperty("status").GetString() == "ok" &&
            health.RootElement.GetProperty("protocolVersion").GetInt32() == 1, "health response");
        using var plain = await trusted.GetAsync(new Uri(origin, "/m0/control-probe"), token);
        Require(plain.StatusCode == HttpStatusCode.BadRequest, "missing WebSocket upgrade");
        await RejectTlsAsync(() => untrusted.GetStringAsync(new Uri(origin, "/v1/health"), token), "HTTPS wrong CA");
        await RejectTlsAsync(() => trustedWrongAddress.GetStringAsync(new Uri(wrongAddress, "/v1/health"), token),
            "HTTPS wrong IP SAN");

        using var wsTransport = new HttpMessageInvoker(CreateHandler(identity.Authority));
        using var wrongTransport = new HttpMessageInvoker(CreateHandler(mismatched.Authority));
        using var wrongCaSocket = new ClientWebSocket();
        await RejectTlsAsync(() => wrongCaSocket.ConnectAsync(WebSocketUri(origin), wrongTransport, token), "WSS wrong CA");
        using var wrongIpSocket = new ClientWebSocket();
        await RejectTlsAsync(() => wrongIpSocket.ConnectAsync(WebSocketUri(wrongAddress), wrongTransport, token), "WSS wrong IP SAN");

        var probe = Encoding.UTF8.GetBytes("HongChuang-Link M0 WSS probe");
        using (var socket = new ClientWebSocket())
        {
            await socket.ConnectAsync(WebSocketUri(origin), wsTransport, token);
            await socket.SendAsync(Encoding.UTF8.GetBytes("HongChuang"), WebSocketMessageType.Text, false, token);
            await socket.SendAsync(Encoding.UTF8.GetBytes("-Link"), WebSocketMessageType.Text, true, token);
            await RequireEchoAsync(socket, Encoding.UTF8.GetBytes("HongChuang-Link"), token);
            Require(Volatile.Read(ref controlProbeCount) == 0, "generic text does not register a receipt");

            // The exact fixture is a fragment of a different message, so it must not count.
            var suffix = Encoding.UTF8.GetBytes(" extra");
            await socket.SendAsync(probe, WebSocketMessageType.Text, false, token);
            await socket.SendAsync(suffix, WebSocketMessageType.Text, true, token);
            await RequireEchoAsync(socket, [.. probe, .. suffix], token);
            Require(Volatile.Read(ref controlProbeCount) == 0, "fixture prefix does not register a receipt");

            var split = probe.Length / 2;
            await socket.SendAsync(probe.AsMemory(0, split), WebSocketMessageType.Text, false, token);
            await socket.SendAsync(probe.AsMemory(split), WebSocketMessageType.Text, true, token);
            await RequireEchoAsync(socket, probe, token);
            Require(Volatile.Read(ref controlProbeCount) == 1, "fragmented control probe registers one receipt");

            var maxMessage = Encoding.UTF8.GetBytes(new string('a', 4096));
            await socket.SendAsync(maxMessage, WebSocketMessageType.Text, true, token);
            await RequireEchoAsync(socket, maxMessage, token);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
        }
        await RequireCloseAsync(origin, wsTransport, new byte[4097], WebSocketMessageType.Text,
            WebSocketCloseStatus.MessageTooBig, token);
        await RequireCloseAsync(origin, wsTransport, probe, WebSocketMessageType.Binary,
            WebSocketCloseStatus.InvalidMessageType, token);
        Require(Volatile.Read(ref controlProbeCount) == 1, "rejected inputs do not register a receipt");

        await using var throwingHost = ProbeHost.Build(IPAddress.Loopback, 0, identity.ServerCertificate,
            () => throw new InvalidOperationException("observer"));
        await throwingHost.StartAsync(token);
        var throwingOrigin = new Uri(throwingHost.Urls.Single());
        using (var socket = new ClientWebSocket())
        {
            await socket.ConnectAsync(WebSocketUri(throwingOrigin), wsTransport, token);
            await socket.SendAsync(probe, WebSocketMessageType.Text, true, token);
            await RequireEchoAsync(socket, probe, token);
            var after = Encoding.UTF8.GetBytes("after");
            await socket.SendAsync(after, WebSocketMessageType.Text, true, token);
            await RequireEchoAsync(socket, after, token);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
        }
        await throwingHost.StopAsync(token);

        using var idle = new ClientWebSocket();
        await idle.ConnectAsync(WebSocketUri(origin), wsTransport, token);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(token);
        shutdown.CancelAfter(TimeSpan.FromSeconds(3));
        await host.StopAsync(shutdown.Token);
        Require(!shutdown.IsCancellationRequested, "shutdown with idle WebSocket");
        await wrongAddressHost.StopAsync(token);

        await RunUploadTestsAsync(trusted, identity.ServerCertificate, token);
    }

    [Fact]
    public async Task SessionPairingAndReverseFileOffersAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunPairingTestsAsync(cts.Token);
    }

    [Fact]
    public void StateProtectionRoundTripLeavesCallerBuffersIntact() => RunStateProtectionTests();

    [Fact]
    public void CorruptedStateFilesArePreservedWithoutSilentOverwrite() => RunStateFileRecoveryTests();

    [Fact]
    public void PairingRequestsEnforcePerSourceLimitsAndRetention() => RunPairRequestLimitTests();

    [Fact]
    public async Task PersistentMultiDevicePairingAndControlChannelAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunPersistentTestsAsync(cts.Token);
    }

    [Fact]
    public async Task PersistentHostWriteFrequencyAndSelfRevocationRegressionAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunPersistentHostRegressionTestsAsync(cts.Token);
    }

    [Fact]
    public async Task RunningPersistentHostReissuesLeafCertificateKeepingPinAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunCertificateRenewalTestsAsync(cts.Token);
    }

    [Fact]
    public async Task AsymmetricP256ChallengeReplayAndWsServerProofPinningAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunAsymmetricAuthAndTicketTestsAsync(cts.Token);
    }

    [Fact]
    public async Task SecurityBoundariesTls13KeyCleanupMotwAndQrApprovalAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunBatch5SecurityBoundaryTestsAsync(cts.Token);
    }

    [Fact]
    public async Task LockFreeUploadReadsPowerLossFaultsAndConcurrentSharesAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunBatch6TransferIoAndRecoveryTestsAsync(cts.Token);
    }

    [Fact]
    public async Task P1TrustMatrixProbeAndAnnexBStreamInspectionAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunP1SpikeSupportTestsAsync(cts.Token);
    }

    [Fact]
    public async Task P2HardwareRootTierConnectionReuseAndChunkSha256Async()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunP2TrustAndConnectionTestsAsync(cts.Token);
    }

static SocketsHttpHandler CreateHandler(X509Certificate2 authority)
{
    var policy = new X509ChainPolicy
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        RevocationMode = X509RevocationMode.NoCheck
    };
    policy.CustomTrustStore.Add(authority);
    return new SocketsHttpHandler { UseProxy = false, SslOptions = { CertificateChainPolicy = policy } };
}

static Uri WebSocketUri(Uri origin) => new UriBuilder(origin) { Scheme = "wss", Path = "/m0/control-probe" }.Uri;

static async Task RejectTlsAsync(Func<Task> connect, string name)
{
    try
    {
        await connect();
    }
    catch (Exception error) when (HasAuthenticationError(error))
    {
        return;
    }

    throw new InvalidOperationException($"Expected TLS rejection: {name}");
}

static bool HasAuthenticationError(Exception error) =>
    error is AuthenticationException || (error.InnerException is { } inner && HasAuthenticationError(inner));

static async Task RequireEchoAsync(ClientWebSocket socket, byte[] expected, CancellationToken token)
{
    var received = new byte[expected.Length + 1];
    var length = 0;
    ValueWebSocketReceiveResult result;
    do
    {
        result = await socket.ReceiveAsync(received.AsMemory(length), token);
        Require(result.MessageType == WebSocketMessageType.Text, "echo text frame");
        length += result.Count;
        Require(length <= expected.Length, "echo length");
    } while (!result.EndOfMessage);
    Require(received.AsSpan(0, length).SequenceEqual(expected), "echo payload");
}

static async Task RequireCloseAsync(Uri origin, HttpMessageInvoker transport, byte[] payload,
    WebSocketMessageType type, WebSocketCloseStatus expected, CancellationToken token)
{
    using var socket = new ClientWebSocket();
    await socket.ConnectAsync(WebSocketUri(origin), transport, token);
    await socket.SendAsync(payload, type, true, token);
    var response = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[1]), token);
    Require(response.MessageType == WebSocketMessageType.Close && response.CloseStatus == expected, $"close {expected}");
}

static void Require(bool condition, string test)
{
    if (!condition)
    {
        throw new InvalidOperationException($"Failed: {test}");
    }
}

static async Task RunPairingTestsAsync(CancellationToken token)
{
    var root = Directory.CreateTempSubdirectory("hcl-pair-").FullName;
    try
    {
        var clock = new PairingTestClock();
        var pairing = new PairingSession(clock);
        var shareStore = new ShareStore();
        using var identity = ProbeIdentity.CreateForPairing(IPAddress.Loopback);
        await using var app = ProbeHost.BuildForPairing(IPAddress.Loopback, 0, identity.ServerCertificate, pairing,
            root, shareStore);
        await app.StartAsync(token);
        var origin = new Uri(app.Urls.Single());
        var pairUri = new Uri(origin, "/v1/pair");
        using var client = new HttpClient(CreateHandler(identity.Authority));

        var anonymousOffers = await SendAsync(client,
            new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/v1/offers")), token);
        Require(anonymousOffers.Status == HttpStatusCode.Unauthorized && Code(anonymousOffers.Body) == "unauthorized",
            "offers require the paired device credential");

        string Issue()
        {
            var json = pairing.Issue(origin.GetLeftPart(UriPartial.Authority),
                identity.CaDerBase64, identity.ServerPublicKeyPin)!;
            using var document = JsonDocument.Parse(json);
            var payload = document.RootElement;
            Require(payload.EnumerateObject().Count() == 5 && payload.GetProperty("version").GetInt32() == 1 &&
                payload.GetProperty("baseUrl").GetString() == origin.GetLeftPart(UriPartial.Authority) &&
                payload.GetProperty("caDer").GetString() == identity.CaDerBase64 &&
                payload.GetProperty("spkiSha256").GetString() == identity.ServerPublicKeyPin, "QR payload schema");
            return payload.GetProperty("token").GetString()!;
        }

        Task<(HttpStatusCode Status, string Body)> Redeem(string invitation) =>
            SendAsync(client, new HttpRequestMessage(HttpMethod.Post, pairUri)
            {
                Content = JsonContent.Create(new { token = invitation })
            }, token);

        var expired = Issue();
        clock.Advance(PairingSession.InvitationLifetime);
        Require((await Redeem(expired)).Status == HttpStatusCode.Forbidden, "expired invitation");
        var closed = Issue();
        pairing.CloseInvitation();
        Require((await Redeem(closed)).Status == HttpStatusCode.Forbidden, "dismissed invitation");
        var replaced = Issue();
        var current = Issue();
        Require((await Redeem(replaced)).Status == HttpStatusCode.Forbidden, "refreshed invitation");
        using var tooLarge = await client.PostAsJsonAsync(pairUri, new { token = new string('a', 1100) }, token);
        Require(tooLarge.StatusCode == HttpStatusCode.RequestEntityTooLarge, "pair request body limit");

        var outcomes = await Task.WhenAll(Redeem(current), Redeem(current));
        Require(outcomes.Count(result => result.Status == HttpStatusCode.Created) == 1 &&
            outcomes.Count(result => result.Status == HttpStatusCode.Forbidden) == 1 && pairing.IsPaired,
            "invitation consumed once even with concurrent requests");
        var success = outcomes.Single(result => result.Status == HttpStatusCode.Created).Body;
        var deviceId = Field(success, "deviceId")!;
        var credential = Field(success, "credential")!;
        Require(deviceId.Length == 22 && "AQgw".Contains(deviceId[^1]) &&
            credential.Length == 43 && "AEIMQUYcgkosw048".Contains(credential[^1]),
            "canonical Base64URL identifiers for HarmonyOS parser");
        var savedAsset = JsonSerializer.SerializeToUtf8Bytes(new
        {
            address = "223.255.255.255", port = "65535", caDer = identity.CaDerBase64,
            pin = identity.ServerPublicKeyPin, deviceId, credential
        });
        Require(savedAsset.Length <= 1024, "QR trust and credential fit HarmonyOS Asset");

        var emptyOffers = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"), credential), token);
        using (var emptyDocument = JsonDocument.Parse(emptyOffers.Body))
        {
            Require(emptyOffers.Status == HttpStatusCode.OK &&
                emptyDocument.RootElement.GetProperty("offers").GetArrayLength() == 0,
                "paired offer list is empty before a share is published");
        }
        var missingOffer = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, "/v1/offers/AAAAAAAAAAAAAAAAAAAAAA"), credential), token);
        Require(missingOffer.Status == HttpStatusCode.NotFound && Code(missingOffer.Body) == "offer_not_found",
            "unknown offer returns not found");

        var sourcePath = Path.Combine(root, "reverse-transfer.bin");
        var sourceBytes = new byte[ShareStore.ChunkSize + 37];
        new Random(2026).NextBytes(sourceBytes);
        await File.WriteAllBytesAsync(sourcePath, sourceBytes, token);
        var published = await shareStore.PublishAsync(sourcePath, token);
        Require(published.State == "active" && published.FileName == Path.GetFileName(sourcePath) &&
            published.Size == sourceBytes.Length && published.Sha256 == Sha256(sourceBytes) &&
            published.ChunkSize == ShareStore.ChunkSize, "selected file is published with its verified metadata");
        var firstOfferId = published.OfferId!;

        using (var offersCache = await client.SendAsync(Authorized(HttpMethod.Get,
            new Uri(origin, "/v1/offers"), credential), token))
        {
            Require(offersCache.StatusCode == HttpStatusCode.OK && offersCache.Headers.CacheControl?.NoStore == true,
                "offer list disables caching");
        }
        using (var detailsCache = await client.SendAsync(Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}"), credential), token))
        {
            Require(detailsCache.StatusCode == HttpStatusCode.OK && detailsCache.Headers.CacheControl?.NoStore == true,
                "offer details disable caching");
        }
        using (var chunkCache = await client.SendAsync(Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}/chunks/0"), credential), token))
        {
            Require(chunkCache.StatusCode == HttpStatusCode.OK && chunkCache.Headers.CacheControl?.NoStore == true,
                "offer chunk disables caching");
        }

        try
        {
            await shareStore.PublishAsync(Path.Combine(root, "missing-source.bin"), token);
            throw new InvalidOperationException("Failed: missing publish path is rejected");
        }
        catch (ShareException error) when (error.StatusCode == 400 && error.Code == "invalid_file")
        {
        }
        Require(shareStore.GetStatus() is { State: "active" } status && status.OfferId == firstOfferId,
            "rejected publish keeps the original offer active");

        var listedOffers = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"), credential), token);
        using (var document = JsonDocument.Parse(listedOffers.Body))
        {
            var offers = document.RootElement.GetProperty("offers");
            Require(listedOffers.Status == HttpStatusCode.OK && offers.GetArrayLength() == 1 &&
                offers[0].GetProperty("offerId").GetString() == firstOfferId &&
                offers[0].GetProperty("sha256").GetString() == Sha256(sourceBytes) &&
                !listedOffers.Body.Contains(sourcePath, StringComparison.OrdinalIgnoreCase),
                "offer list contains only public metadata and no local path");
        }

        var unauthorizedOffer = await SendAsync(client,
            new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/v1/offers/{firstOfferId}")), token);
        Require(unauthorizedOffer.Status == HttpStatusCode.Unauthorized && Code(unauthorizedOffer.Body) == "unauthorized",
            "offer metadata rejects an unpaired request");
        var wrongCredentialOffer = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}"), credential + "x"), token);
        Require(wrongCredentialOffer.Status == HttpStatusCode.Unauthorized &&
            Code(wrongCredentialOffer.Body) == "unauthorized", "offer route rejects an incorrect bearer credential");
        var offerDetails = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}"), credential), token);
        using (var detailsDocument = JsonDocument.Parse(offerDetails.Body))
        {
            var details = detailsDocument.RootElement;
            Require(offerDetails.Status == HttpStatusCode.OK &&
                details.GetProperty("offerId").GetString() == firstOfferId &&
                details.GetProperty("fileName").GetString() == Path.GetFileName(sourcePath) &&
                details.GetProperty("size").GetInt64() == sourceBytes.Length &&
                details.GetProperty("sha256").GetString() == Sha256(sourceBytes) &&
                details.GetProperty("chunkSize").GetInt32() == ShareStore.ChunkSize &&
                !offerDetails.Body.Contains(sourcePath, StringComparison.OrdinalIgnoreCase),
                "paired device reads complete offer metadata without the local path");
        }

        using (var blockResponse = await client.SendAsync(Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}/chunks/0"), credential), token))
        {
            var blockBytes = await blockResponse.Content.ReadAsByteArrayAsync(token);
            Require(blockResponse.StatusCode == HttpStatusCode.OK &&
                blockBytes.AsSpan().SequenceEqual(sourceBytes.AsSpan(0, ShareStore.ChunkSize)),
                "first share block matches the selected file");
        }
        using (var lastBlockResponse = await client.SendAsync(Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}/chunks/{ShareStore.ChunkSize}"), credential), token))
        {
            var lastBlockBytes = await lastBlockResponse.Content.ReadAsByteArrayAsync(token);
            Require(lastBlockResponse.StatusCode == HttpStatusCode.OK &&
                lastBlockBytes.AsSpan().SequenceEqual(sourceBytes.AsSpan(ShareStore.ChunkSize)),
                "final share block matches the selected file");
        }

        var unaligned = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}/chunks/1"), credential), token);
        var negativeOffset = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}/chunks/-1"), credential), token);
        var pastEnd = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}/chunks/{sourceBytes.Length}"), credential), token);
        var malformedOffset = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}/chunks/nope"), credential), token);
        Require(unaligned.Status == HttpStatusCode.RequestedRangeNotSatisfiable && Code(unaligned.Body) == "invalid_offset" &&
            negativeOffset.Status == HttpStatusCode.BadRequest && Code(negativeOffset.Body) == "invalid_offset" &&
            pastEnd.Status == HttpStatusCode.RequestedRangeNotSatisfiable && Code(pastEnd.Body) == "invalid_offset" &&
            malformedOffset.Status == HttpStatusCode.BadRequest && Code(malformedOffset.Body) == "invalid_offset",
            "share chunks reject unaligned, out-of-range, and malformed offsets");

        var replacementPath = Path.Combine(root, "replacement.txt");
        var replacementBytes = "replacement share"u8.ToArray();
        await File.WriteAllBytesAsync(replacementPath, replacementBytes, token);
        var replacement = await shareStore.PublishAsync(replacementPath, token);
        var retiredByReplacement = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}"), credential), token);
        Require(replacement.OfferId != firstOfferId && retiredByReplacement.Status == HttpStatusCode.Gone &&
            Code(retiredByReplacement.Body) == "offer_gone", "replacement retires the previous offer");
        var retiredChunkByReplacement = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{firstOfferId}/chunks/0"), credential), token);
        Require(retiredChunkByReplacement.Status == HttpStatusCode.Gone &&
            Code(retiredChunkByReplacement.Body) == "offer_gone", "replacement retires previous offer chunks");

        var cancelStatus = await shareStore.CancelAsync(token);
        var retiredByCancel = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{replacement.OfferId}"), credential), token);
        var retiredChunkByCancel = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{replacement.OfferId}/chunks/0"), credential), token);
        Require(cancelStatus.State == "none" && retiredByCancel.Status == HttpStatusCode.Gone &&
            Code(retiredByCancel.Body) == "offer_gone" && retiredChunkByCancel.Status == HttpStatusCode.Gone &&
            Code(retiredChunkByCancel.Body) == "offer_gone" && shareStore.GetStatus().State == "none",
            "cancel clears status and retires the active offer chunks");
        var offersAfterCancel = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"), credential), token);
        using (var afterCancelDocument = JsonDocument.Parse(offersAfterCancel.Body))
        {
            Require(offersAfterCancel.Status == HttpStatusCode.OK &&
                afterCancelDocument.RootElement.GetProperty("offers").GetArrayLength() == 0,
                "cancel returns an empty offer list");
        }
        await shareStore.CancelAsync(token);

        var invalidatedPath = Path.Combine(root, "invalidated.txt");
        await File.WriteAllBytesAsync(invalidatedPath, "source invalidation"u8.ToArray(), token);
        var invalidated = await shareStore.PublishAsync(invalidatedPath, token);
        File.Delete(invalidatedPath);
        var invalidatedResponse = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{invalidated.OfferId}"), credential), token);
        Require(invalidatedResponse.Status == HttpStatusCode.Gone && Code(invalidatedResponse.Body) == "offer_gone" &&
            !invalidatedResponse.Body.Contains(invalidatedPath, StringComparison.OrdinalIgnoreCase) &&
            shareStore.GetStatus().State == "none", "source invalidation retires the offer without exposing the local path");

        var mutatedPath = Path.Combine(root, "mutated.txt");
        var mutatedBytes = "source content mutation"u8.ToArray();
        await File.WriteAllBytesAsync(mutatedPath, mutatedBytes, token);
        var mutated = await shareStore.PublishAsync(mutatedPath, token);
        var recordedLastWriteUtc = File.GetLastWriteTimeUtc(mutatedPath);
        var recordedLength = new FileInfo(mutatedPath).Length;
        var mutatedReplacementBytes = new byte[mutatedBytes.Length];
        Array.Fill(mutatedReplacementBytes, (byte)'X');
        await File.WriteAllBytesAsync(mutatedPath, mutatedReplacementBytes, token);
        File.SetLastWriteTimeUtc(mutatedPath, recordedLastWriteUtc);
        Require(new FileInfo(mutatedPath).Length == recordedLength, "mutated source keeps its recorded length");
        var mutatedChunk = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, $"/v1/offers/{mutated.OfferId}/chunks/0"), credential), token);
        Require(mutatedChunk.Status == HttpStatusCode.Gone && Code(mutatedChunk.Body) == "offer_gone",
            "source content mutation retires the offer on chunk request");
        var offersAfterMutation = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"), credential), token);
        using (var afterMutationDocument = JsonDocument.Parse(offersAfterMutation.Body))
        {
            Require(offersAfterMutation.Status == HttpStatusCode.OK &&
                afterMutationDocument.RootElement.GetProperty("offers").GetArrayLength() == 0,
                "source content mutation leaves an empty offer list");
        }

        var bytes = "HongChuang-Link integration fixture"u8.ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        const string fileName = "pairing-integration.txt";
        const string requestId = "AAAAAAAAAAAAAAAAAAAAAA";
        var rejected = await CreateAsync(client, origin, current, requestId, fileName, bytes.Length, hash, token);
        Require(rejected.Status == HttpStatusCode.Unauthorized, "invitation is not an upload credential");
        var created = await CreateAsync(client, origin, credential, requestId, fileName, bytes.Length, hash, token);
        Require(created.Status == HttpStatusCode.Created, "paired create");
        var uploadId = Field(created.Body, "uploadId")!;
        var chunk = await PutChunkAsync(client, origin, credential, uploadId, 0, bytes, 0, bytes.Length, token);
        Require(chunk.Status == HttpStatusCode.OK, "paired chunk");
        var complete = await SendAsync(client, Authorized(HttpMethod.Post,
            new Uri(origin, $"/v1/uploads/{uploadId}/complete"), credential), token);
        Require(Field(complete.Body, "state") == "completed", "paired completion");
        var inbox = Directory.GetFiles(Path.Combine(root, "inbox"));
        Require(inbox.Length == 1 && File.ReadAllBytes(inbox[0]).SequenceEqual(bytes), "verified file in shared inbox");

        var shutdownPath = Path.Combine(root, "shutdown-share.txt");
        await File.WriteAllBytesAsync(shutdownPath, "host shutdown share"u8.ToArray(), token);
        var shutdownShare = await shareStore.PublishAsync(shutdownPath, token);
        Require(shutdownShare.State == "active", "active share is published before host shutdown");

        await app.StopAsync(token);
        Require(shareStore.GetStatus().State == "none", "host stop invalidates its active share");
        try
        {
            shareStore.GetOffer(shutdownShare.OfferId);
            throw new InvalidOperationException("Failed: host shutdown retires the active offer");
        }
        catch (ShareException error) when (error.StatusCode == 410 && error.Code == "offer_gone")
        {
        }
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}

static void RunStateProtectionTests()
{
    // Callers wipe the protected and unprotected buffers independently, so neither call may alias its input.
    var secret = RandomNumberGenerator.GetBytes(48);
    var expected = (byte[])secret.Clone();
    var protectedBytes = Dpapi.Protect(secret);
    var stored = (byte[])protectedBytes.Clone();
    CryptographicOperations.ZeroMemory(protectedBytes);
    Require(secret.AsSpan().SequenceEqual(expected), "wiping protected output leaves the input intact");

    var opened = Dpapi.Unprotect(stored);
    Require(opened.AsSpan().SequenceEqual(expected), "protected state round trips");
    var storedBefore = (byte[])stored.Clone();
    CryptographicOperations.ZeroMemory(opened);
    Require(stored.AsSpan().SequenceEqual(storedBefore), "wiping unprotected output leaves the stored bytes intact");
}

static void RunStateFileRecoveryTests()
{
    var root = Directory.CreateTempSubdirectory("hcl-state-").FullName;
    try
    {
        var damaged = new byte[] { 0x7B, 0x22, 0x64 };

        // ---- Device table ----
        var stateDir = Path.Combine(root, "table");
        var tablePath = Path.Combine(stateDir, "devices.json");
        using (var store = new DeviceStore(stateDir))
        {
            Require(!store.StateWasUnreadable, "a missing device table is a clean first start");
            Require(store.AddDevice("手机", "harmonyos", "192.168.1.20", "inst-state") is not null,
                "device added before the table is damaged");
        }

        Require(!File.Exists(tablePath + ".tmp"), "no temporary file is left after a save");
        File.WriteAllBytes(tablePath, damaged);
        using (var peek = new DeviceStore(stateDir))
        {
            Require(peek.StateWasUnreadable && peek.GetDevices().Count == 0 && peek.UnreadableStatePath is null,
                "an unreadable device table is reported and the store starts empty");
        }

        Require(File.ReadAllBytes(tablePath).AsSpan().SequenceEqual(damaged),
            "opening the store does not touch an unreadable table");

        using (var store = new DeviceStore(stateDir))
        {
            store.UpdatePreferences(false, "never");
            var kept = store.UnreadableStatePath;
            Require(kept is not null && kept != tablePath && File.ReadAllBytes(kept).AsSpan().SequenceEqual(damaged),
                "the first save keeps the unreadable table under a new name");
        }

        using (var store = new DeviceStore(stateDir))
        {
            Require(!store.StateWasUnreadable && !store.AutoScanEnabled && store.AutoConnectMode == "never",
                "the store is clean again once the replacement table is written");
        }

        // ---- Identity files ----
        var identityDir = Path.Combine(root, "identity");
        var caPath = Path.Combine(identityDir, "identity", "ca.pfx.enc");
        var keyPath = Path.Combine(identityDir, "identity", "server-key.enc");
        string firstCa;
        string firstPin;
        using (var first = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, identityDir))
        {
            Require(first.ReplacedIdentityFiles.Count == 0, "a first start replaces no identity file");
            firstCa = first.CaDerBase64;
            firstPin = first.ServerPublicKeyPin;
        }

        File.WriteAllBytes(caPath, damaged);
        string secondCa;
        using (var second = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, identityDir))
        {
            Require(second.ReplacedIdentityFiles.Count == 1 && second.ReplacedIdentityFiles[0] != caPath &&
                File.ReadAllBytes(second.ReplacedIdentityFiles[0]).AsSpan().SequenceEqual(damaged),
                "an unreadable authority file is reported and kept under a new name");
            Require(second.CaDerBase64 != firstCa && second.ServerPublicKeyPin == firstPin,
                "only the authority is replaced when only its file is unreadable");
            secondCa = second.CaDerBase64;
        }

        using (var third = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, identityDir))
        {
            Require(third.ReplacedIdentityFiles.Count == 0 && third.CaDerBase64 == secondCa,
                "the replacement authority is loaded cleanly on the next start");
        }

        File.WriteAllBytes(keyPath, damaged);
        using (var fourth = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, identityDir))
        {
            Require(fourth.ReplacedIdentityFiles.Count == 1 && fourth.ReplacedIdentityFiles[0] != keyPath &&
                File.ReadAllBytes(fourth.ReplacedIdentityFiles[0]).AsSpan().SequenceEqual(damaged),
                "an unreadable server key file is reported and kept under a new name");
            Require(fourth.CaDerBase64 == secondCa && fourth.ServerPublicKeyPin != firstPin,
                "only the server key is replaced when only its file is unreadable");
        }
    }
    finally
    {
        try
        {
            Directory.Delete(root, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}

static void RunPairRequestLimitTests()
{
    static (string DeviceId, string? Credential) NeverIssued() =>
        throw new InvalidOperationException("Failed: a credential must not be issued in this test");

    using var identity = ProbeIdentity.CreateForPairing(IPAddress.Loopback);
    using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var phoneSpki = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());
    var npSample = RandomNumberGenerator.GetBytes(32);
    var commitSample = Sha256(npSample);
    var npHexSample = Convert.ToHexString(npSample).ToLowerInvariant();

    PairCreateTicket CreateAndReveal(PairRequestStore target, string name, string ip, string inst)
    {
        var (createOut, ticket) = target.Create(name, "harmonyos", ip, inst, commitSample, phoneSpki);
        Require(createOut == PairCreateOutcome.Created && ticket is not null, $"create {name}");
        Require(target.Reveal(ticket!.RequestId, ticket.PollToken, npHexSample, identity.CaDerBase64,
            identity.ServerPublicKeyPin) == PairRevealOutcome.Revealed, $"reveal {name}");
        return ticket;
    }

    var clock = new PairingTestClock();
    var store = new PairRequestStore(clock);
    store.OpenPairingWindow(TimeSpan.FromMinutes(10));
    Require(store.Create("缺承诺", "harmonyos", "192.168.1.30", "inst-bad", "not-hex", phoneSpki).Outcome ==
        PairCreateOutcome.InvalidCommit, "invalid commit rejected");
    Require(store.Create("缺标识", "harmonyos", "192.168.1.30", "", commitSample, phoneSpki).Outcome ==
        PairCreateOutcome.InvalidInstanceId, "missing clientInstanceId rejected");
    Require(store.Create("缺公钥", "harmonyos", "192.168.1.30", "inst-nokey", commitSample, null).Outcome ==
        PairCreateOutcome.InvalidPublicKey, "missing clientPublicKey rejected");

    // Adversarial SAS grinding regression (strict explicit window mode):
    // 1) Repeating Create->Reveal from the same (ip, instanceId) MUST count a window failure and lock out after 3 Ns.
    var first = CreateAndReveal(store, "手机甲", "192.168.1.30", "inst-limit-a");
    var retry = CreateAndReveal(store, "手机甲", "192.168.1.30", "inst-limit-a");
    Require(store.GetPending().Count == 1 && store.GetPending()[0].RequestId == retry.RequestId,
        "a repeated request from the same phone replaces its earlier one");
    Require(store.GetWindowStatus().FailureCount == 1 && store.GetWindowStatus().IssuedCount == 2,
        "replacing an already-revealed request must record a window failure and consume an Ns slot");
    Require(store.Poll(first.RequestId, first.PollToken, NeverIssued, "server", "电脑").Outcome ==
        PairPollOutcome.NotFound, "the superseded request is removed immediately");
    Require(store.Poll(retry.RequestId, "wrong-token", NeverIssued, "server", "电脑").Outcome ==
        PairPollOutcome.Forbidden, "polling without matching X-Pair-Token is forbidden");

    var third = CreateAndReveal(store, "手机甲", "192.168.1.30", "inst-limit-a");
    Require(store.GetWindowStatus().FailureCount == 2 && store.GetWindowStatus().IssuedCount == 3,
        "third revealed draw records failure #2 and reaches the 3-Ns budget");
    var fourth = store.Create("手机甲", "harmonyos", "192.168.1.30", "inst-limit-a", commitSample, phoneSpki);
    Require(fourth.Outcome == PairCreateOutcome.WindowClosed && fourth.Ticket is null &&
        store.GetWindowStatus().LockedOutByAnomaly && !store.GetWindowStatus().IsOpen &&
        store.GetPending().Count == 0,
        "fourth Create->Reveal->Create attempt trips anomaly lockout, leaks no Ns, and clears pending prompts");

    // 2) High-speed mixed grinding attack (500 attempts across reveal-replace, cancel-retry, and distinct IPs/instances):
    //    No single pairing window may EVER issue more than MaxWindowIssuances (3) server nonces.
    store.OpenPairingWindow(TimeSpan.FromMinutes(2));
    var mixedIssued = 0;
    for (var attempt = 0; attempt < 500; attempt++)
    {
        var ip = attempt % 3 == 0 ? "192.168.9.10" : $"192.168.{10 + (attempt / 200)}.{(attempt % 200) + 1}";
        var inst = attempt % 3 == 0 ? "inst-grind-same" : $"inst-grind-{attempt}";
        var (outc, tkt) = store.Create("撞码攻击端", "harmonyos", ip, inst, commitSample, phoneSpki);
        if (outc == PairCreateOutcome.Created && tkt is not null)
        {
            mixedIssued++;
            Require(store.Reveal(tkt.RequestId, tkt.PollToken, npHexSample, identity.CaDerBase64,
                identity.ServerPublicKeyPin) == PairRevealOutcome.Revealed, "reveal inside grinding sim");
            if (attempt % 2 == 1)
            {
                Require(store.CancelByClient(tkt.RequestId, tkt.PollToken).Outcome == PairPollOutcome.Ok,
                    "cancel inside grinding sim");
            }
        }
        else
        {
            Require(outc == PairCreateOutcome.WindowClosed && tkt is null,
                "post-lockout grinding attempts must be refused with WindowClosed");
        }
    }
    Require(mixedIssued == PairRequestStore.MaxWindowIssuances && store.GetWindowStatus().LockedOutByAnomaly &&
        !store.GetWindowStatus().IsOpen && store.GetPending().Count == 0,
        $"mixed 500-iteration SAS grinding attack must issue strictly {PairRequestStore.MaxWindowIssuances} Ns and lock out (issued={mixedIssued})");

    // 3A-S1 MITM forwarding regression: attacker with its own identity relays commit/ns/np verbatim.
    store.OpenPairingWindow(TimeSpan.FromMinutes(10));
    using (var attackerIdentity = ProbeIdentity.CreateForPairing(IPAddress.Loopback))
    {
        var phoneNp = RandomNumberGenerator.GetBytes(32);
        var phoneCommit = Sha256(phoneNp);
        var (_, victimTicket) = store.Create("受害手机", "harmonyos", "192.168.1.99", "inst-mitm", phoneCommit, phoneSpki);
        Require(victimTicket is not null, "MITM forwarded commit accepted");
        var nsBytes = Convert.FromHexString(victimTicket!.NsHex);
        Require(store.Reveal(victimTicket.RequestId, victimTicket.PollToken,
            Convert.ToHexString(phoneNp).ToLowerInvariant(), identity.CaDerBase64, identity.ServerPublicKeyPin) ==
            PairRevealOutcome.Revealed, "MITM forwarded reveal accepted");
        var serverSas = store.GetPending().Single(p => p.RequestId == victimTicket.RequestId).VerificationCode;
        var phoneSasOnAttackerCert = PairRequestStore.ComputeSasCode(attackerIdentity.CaDerBase64,
            attackerIdentity.ServerPublicKeyPin, "inst-mitm", phoneSpki, nsBytes, phoneNp);
        var phoneSasOnGenuineCert = PairRequestStore.ComputeSasCode(identity.CaDerBase64,
            identity.ServerPublicKeyPin, "inst-mitm", phoneSpki, nsBytes, phoneNp);
        Require(serverSas == phoneSasOnGenuineCert && serverSas != phoneSasOnAttackerCert,
            "MITM relay with attacker certificate produces a mismatched 6-digit SAS code");
        Require(store.Reject(victimTicket.RequestId), "clean up MITM test request");
    }

    // Tampered reveal nonce is rejected and removes the request immediately.
    {
        var (_, tamperTicket) = store.Create("篡改手机", "harmonyos", "192.168.1.98", "inst-tamper", commitSample, phoneSpki);
        var wrongNp = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        Require(store.Reveal(tamperTicket!.RequestId, tamperTicket.PollToken, wrongNp, identity.CaDerBase64,
            identity.ServerPublicKeyPin) == PairRevealOutcome.CommitMismatch, "mismatched reveal nonce rejected");
        Require(store.Poll(tamperTicket.RequestId, tamperTicket.PollToken, NeverIssued, "server", "电脑").Outcome ==
            PairPollOutcome.NotFound, "commit mismatch removes the request");
    }

    // Structural queue capacity & retention limits (isolated store with RequireExplicitWindow = false).
    var capClock = new PairingTestClock();
    var capStore = new PairRequestStore(capClock) { RequireExplicitWindow = false };
    var capFirst = CreateAndReveal(capStore, "手机甲", "192.168.1.30", "inst-limit-a");
    Require(CreateAndReveal(capStore, "手机乙", "192.168.1.30", "inst-limit-b") is not null,
        "a second phone behind the same address is accepted");
    Require(capStore.Create("手机丙", "harmonyos", "192.168.1.30", "inst-limit-c", commitSample, phoneSpki).Outcome ==
        PairCreateOutcome.TooManyRequests, "a third pending request from one address is refused");
    Require(CreateAndReveal(capStore, "手机丁", "192.168.1.31", "inst-limit-d") is not null,
        "another address is not affected by the per-source limit");

    for (var index = capStore.GetPending().Count; index < PairRequestStore.MaxPending; index++)
    {
        Require(CreateAndReveal(capStore, $"手机{index}", $"192.168.2.{index}", $"inst-limit-fill-{index}") is not null,
            "requests from distinct addresses fill the remaining slots");
    }

    Require(capStore.Create("手机戊", "harmonyos", "192.168.3.1", "inst-limit-e", commitSample, phoneSpki).Outcome ==
        PairCreateOutcome.TooManyRequests, "the total number of pending requests stays capped");

    Require(capStore.Reject(capFirst.RequestId), "pending request rejected");
    capClock.Advance(PairRequestStore.Lifetime + PairRequestStore.Retention - TimeSpan.FromSeconds(1));
    Require(capStore.Poll(capFirst.RequestId, capFirst.PollToken, NeverIssued, "server", "电脑").Response?.Status ==
        PairRequestStore.StatusRejected, "a finished request stays answerable during the retention period");
    capClock.Advance(TimeSpan.FromSeconds(2));
    Require(capStore.Poll(capFirst.RequestId, capFirst.PollToken, NeverIssued, "server", "电脑").Outcome == PairPollOutcome.NotFound &&
        capStore.GetPending().Count == 0,
        "requests are forgotten after the retention period");
    _ = third;
}

static async Task RunPersistentTestsAsync(CancellationToken token)
{
    var root = Directory.CreateTempSubdirectory("hcl-persist-").FullName;
    var stateDir = Path.Combine(root, "state");
    try
    {
        // ---- Persistent identity survives host restart with the same CA/ServerId ----
        var firstIdentity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir);
        var firstCa = firstIdentity.CaDerBase64;
        var firstServerId = firstIdentity.ServerId;
        var firstPin = firstIdentity.ServerPublicKeyPin;
        firstIdentity.Dispose();
        using var secondIdentity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir);
        Require(secondIdentity.CaDerBase64 == firstCa && secondIdentity.ServerId == firstServerId &&
            secondIdentity.ServerPublicKeyPin == firstPin, "persistent CA/serverId reloaded across identities");

        // ---- Discovery info and pairing request / approve / redeem flow ----
        var clock = new PairingTestClock();
        var pairing = new PairingSession(clock);
        var devices = new DeviceStore(stateDir);
        var pairRequests = new PairRequestStore(clock);
        pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
        var control = new ControlChannelHub();
        var shares = new ShareStore();
        using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir);
        using var authClient = new HttpClient(CreateHandler(identity.Authority));
        using var firstPhoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var firstPhoneSpki = Convert.ToBase64String(firstPhoneKey.ExportSubjectPublicKeyInfo());
        using var qrPhoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var qrPhoneSpki = Convert.ToBase64String(qrPhoneKey.ExportSubjectPublicKeyInfo());
        using var victimPhoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var victimPhoneSpki = Convert.ToBase64String(victimPhoneKey.ExportSubjectPublicKeyInfo());

        Uri origin;
        WebApplication app;
        async Task<WebApplication> StartHostAsync()
        {
            var host = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
            {
                Identity = identity,
                DeviceName = "测试电脑",
                Devices = devices,
                PairRequests = pairRequests,
                Control = control,
                Shares = shares,
                StorageRoot = root,
                Pairing = pairing
            });
            await host.StartAsync(token);
            return host;
        }

        app = await StartHostAsync();
        origin = new Uri(app.Urls.Single());

        using (var info = JsonDocument.Parse(await authClient.GetStringAsync(new Uri(origin, "/v1/discover/info"), token)))
        {
            var payload = info.RootElement;
            Require(payload.GetProperty("version").GetInt32() == 1 &&
                payload.GetProperty("serverId").GetString() == identity.ServerId &&
                payload.GetProperty("deviceName").GetString() == "测试电脑" &&
                payload.GetProperty("platform").GetString() == "windows" &&
                payload.GetProperty("caDer").GetString() == identity.CaDerBase64 &&
                payload.GetProperty("spkiSha256").GetString() == identity.ServerPublicKeyPin,
                "discover info schema");
        }

        async Task<(string RequestId, string PollToken, string ClientSas)> SubmitAndRevealSasAsync(
            HttpClient targetClient, Uri targetOrigin, ProbeIdentity targetIdentity, string name, string instId,
            string clientSpki)
        {
            var np = RandomNumberGenerator.GetBytes(32);
            var commit = Sha256(np);
            var npHex = Convert.ToHexString(np).ToLowerInvariant();
            var createResp = await SendAsync(targetClient, new HttpRequestMessage(HttpMethod.Post,
                new Uri(targetOrigin, "/v1/pair/requests"))
            {
                Content = JsonBody(new
                {
                    clientName = name,
                    platform = "harmonyos",
                    clientInstanceId = instId,
                    commit,
                    clientPublicKey = clientSpki
                })
            }, token);
            Require(createResp.Status == HttpStatusCode.Created && Field(createResp.Body, "verificationCode") is null &&
                Field(createResp.Body, "status") == PairRequestStore.StatusAwaitingReveal,
                "pair request commit created without plaintext verificationCode");
            var reqId = Field(createResp.Body, "requestId")!;
            var nsHex = Field(createResp.Body, "ns")!;
            var pToken = Field(createResp.Body, "pollToken")!;
            var revealReq = new HttpRequestMessage(HttpMethod.Post, new Uri(targetOrigin, $"/v1/pair/requests/{reqId}/reveal"))
            {
                Content = JsonBody(new { np = npHex })
            };
            revealReq.Headers.Add("X-Pair-Token", pToken);
            var revealResp = await SendAsync(targetClient, revealReq, token);
            Require(revealResp.Status == HttpStatusCode.OK && Field(revealResp.Body, "status") == "pending" &&
                Field(revealResp.Body, "verificationCode") is null, "pair request reveal transitions to pending");
            var sas = PairRequestStore.ComputeSasCode(targetIdentity.CaDerBase64, targetIdentity.ServerPublicKeyPin,
                instId, clientSpki, Convert.FromHexString(nsHex), np);
            return (reqId, pToken, sas);
        }

        static HttpRequestMessage PollRequest(Uri targetOrigin, string reqId, string pToken)
        {
            var msg = new HttpRequestMessage(HttpMethod.Get, new Uri(targetOrigin, $"/v1/pair/requests/{reqId}"));
            msg.Headers.Add("X-Pair-Token", pToken);
            return msg;
        }

        static HttpRequestMessage AckRequest(Uri targetOrigin, string reqId, string pToken)
        {
            var msg = new HttpRequestMessage(HttpMethod.Post, new Uri(targetOrigin, $"/v1/pair/requests/{reqId}/ack"));
            msg.Headers.Add("X-Pair-Token", pToken);
            return msg;
        }

        // Pairing request: commit-reveal SAS, inspect pending, approve, idempotent poll before ack, scrub after ack.
        var (requestId, pollToken, clientSas) = await SubmitAndRevealSasAsync(authClient, origin, identity, "测试手机",
            "inst-1", firstPhoneSpki);
        var pendingEntry = pairRequests.GetPending().Single(p => p.RequestId == requestId);
        Require(pendingEntry.VerificationCode == clientSas && clientSas.Length == 6 && clientSas.All(char.IsAsciiDigit),
            "host and client independently derive identical 6-digit SAS code");

        // Oversized pair-request body is rejected.
        using (var tooLarge = await authClient.PostAsJsonAsync(new Uri(origin, "/v1/pair/requests"),
                   new { clientName = new string('a', 1100) }, token))
        {
            Require(tooLarge.StatusCode == HttpStatusCode.RequestEntityTooLarge, "pair request body limit");
        }

        var unauthPoll = await SendAsync(authClient, new HttpRequestMessage(HttpMethod.Get,
            new Uri(origin, $"/v1/pair/requests/{requestId}")), token);
        Require(unauthPoll.Status == HttpStatusCode.Forbidden, "poll without X-Pair-Token is forbidden");

        var pending = await SendAsync(authClient, PollRequest(origin, requestId, pollToken), token);
        Require(pending.Status == HttpStatusCode.OK && Field(pending.Body, "status") == "pending" &&
            Field(pending.Body, "credential") is null && Field(pending.Body, "verificationCode") is null,
            "pending poll has no credential or verificationCode");

        Require(devices.GetDevices().Count == 0, "no device persisted before approval");
        Require(pairingSessionApprove(pairRequests, requestId), "approve succeeds");
        Require(!pairingSessionApprove(pairRequests, requestId), "second approve is rejected");

        var approved = await SendAsync(authClient, PollRequest(origin, requestId, pollToken), token);
        var approvedDeviceId = Field(approved.Body, "deviceId");
        Require(Field(approved.Body, "status") == "approved" && approvedDeviceId is { Length: 22 } &&
            Field(approved.Body, "credential") is null,
            "approved asymmetric poll returns deviceId without symmetric credential");
        Require(Field(approved.Body, "serverId") == identity.ServerId && Field(approved.Body, "serverName") == "测试电脑",
            "approved poll carries server identity");
        Require(devices.GetDevices().Count == 0,
            "mutual confirmation: desktop approval + phone poll must not persist device before phone ack");
        Require(pairRequests.GetPending().Any(p => p.RequestId == requestId && p.IsApprovedAwaitingPhone),
            "approved request remains visible in awaiting-phone state until ack or cancel");

        // 3A-C9: retrying poll with the valid pollToken within ClaimWindow recovers lost response idempotently.
        var retryApproved = await SendAsync(authClient, PollRequest(origin, requestId, pollToken), token);
        Require(Field(retryApproved.Body, "status") == "approved" &&
            Field(retryApproved.Body, "deviceId") == approvedDeviceId &&
            Field(retryApproved.Body, "credential") is null &&
            devices.GetDevices().Count == 0,
            "3A-C9 retry poll within claim window returns same candidate deviceId without persisting");

        var ackResp = await SendAsync(authClient, AckRequest(origin, requestId, pollToken), token);
        Require(ackResp.Status == HttpStatusCode.OK && Field(ackResp.Body, "status") == "redeemed" &&
            Field(ackResp.Body, "deviceId") == approvedDeviceId,
            "ack marks pairing request redeemed and commits device record");
        var retryAckResp = await SendAsync(authClient, AckRequest(origin, requestId, pollToken), token);
        Require(retryAckResp.Status == HttpStatusCode.OK && Field(retryAckResp.Body, "deviceId") == approvedDeviceId &&
            devices.GetDevices().Count == 1,
            "retrying ack is idempotent and does not duplicate device entries");

        var redeemed = await SendAsync(authClient, PollRequest(origin, requestId, pollToken), token);
        Require(Field(redeemed.Body, "status") == "redeemed" && Field(redeemed.Body, "credential") is null &&
            Field(redeemed.Body, "deviceId") == approvedDeviceId, "poll after ack reports redeemed");

        Require(devices.GetDevices().Count == 1, "approved device persisted");
        var approvedSessionToken = await IssueSessionTokenAsync(authClient, origin, identity, approvedDeviceId!,
            firstPhoneKey, token);

        // Authorized device can list offers; unauthorized token rejected.
        var offers = await SendAsync(authClient, Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"),
            approvedSessionToken), token);
        Require(offers.Status == HttpStatusCode.OK, "approved device lists offers");
        var badCredential = await SendAsync(authClient, Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"),
            approvedSessionToken + "x"), token);
        Require(badCredential.Status == HttpStatusCode.Unauthorized, "wrong session token rejected");

        // Mutual confirmation regression:
        // 1) Desktop approves, then phone cancels -> neither side persists a paired device.
        pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
        var (cancelAfterApproveId, cancelAfterApproveToken, _) = await SubmitAndRevealSasAsync(authClient, origin,
            identity, "取消配对手机", "inst-cancel-after-approve", firstPhoneSpki);
        Require(pairRequests.Approve(cancelAfterApproveId), "approve before phone cancel succeeds");
        var polledBeforeCancel = await SendAsync(authClient,
            PollRequest(origin, cancelAfterApproveId, cancelAfterApproveToken), token);
        Require(Field(polledBeforeCancel.Body, "status") == "approved" && devices.GetDevices().Count == 1,
            "polling approved request before phone decision does not add device to DeviceStore");
        var forgedCancelMsg = new HttpRequestMessage(HttpMethod.Post,
            new Uri(origin, $"/v1/pair/requests/{cancelAfterApproveId}/cancel"));
        forgedCancelMsg.Headers.Add("X-Pair-Token", "wrong-token");
        Require((await SendAsync(authClient, forgedCancelMsg, token)).Status == HttpStatusCode.Forbidden,
            "cancel with wrong X-Pair-Token is forbidden");
        var cancelMsg = new HttpRequestMessage(HttpMethod.Post,
            new Uri(origin, $"/v1/pair/requests/{cancelAfterApproveId}/cancel"));
        cancelMsg.Headers.Add("X-Pair-Token", cancelAfterApproveToken);
        var cancelResp = await SendAsync(authClient, cancelMsg, token);
        Require(cancelResp.Status == HttpStatusCode.OK && Field(cancelResp.Body, "status") == "cancelled",
            "phone cancel transitions approved request to cancelled");
        Require(!pairRequests.GetPending().Any(p => p.RequestId == cancelAfterApproveId),
            "cancelled request immediately leaves pending banner list");
        var ackAfterCancel = await SendAsync(authClient,
            AckRequest(origin, cancelAfterApproveId, cancelAfterApproveToken), token);
        Require(ackAfterCancel.Status == HttpStatusCode.Conflict && devices.GetDevices().Count == 1,
            "ack after phone cancel is rejected and DeviceStore stays unchanged");

        // 2) Desktop approves, then desktop withdraws before phone confirms -> DeviceStore stays unchanged.
        pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
        var (withdrawId, withdrawToken, _) = await SubmitAndRevealSasAsync(authClient, origin, identity,
            "被撤回手机", "inst-desktop-withdraw", firstPhoneSpki);
        Require(pairRequests.Approve(withdrawId), "approve before desktop withdraw succeeds");
        Require(pairRequests.Reject(withdrawId), "desktop withdraw while awaiting phone confirmation succeeds");
        var ackAfterWithdraw = await SendAsync(authClient, AckRequest(origin, withdrawId, withdrawToken), token);
        Require(ackAfterWithdraw.Status == HttpStatusCode.Conflict && devices.GetDevices().Count == 1,
            "ack after desktop withdraw is rejected and DeviceStore stays unchanged");

        // 3) Desktop approves, phone never confirms until ClaimWindow expires -> transitions to expired without persisting.
        pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
        var (unclaimedId, unclaimedToken, _) = await SubmitAndRevealSasAsync(authClient, origin, identity,
            "未确认超时手机", "inst-unclaimed-expire", firstPhoneSpki);
        Require(pairRequests.Approve(unclaimedId), "approve before claim timeout succeeds");
        clock.Advance(PairRequestStore.ClaimWindow + TimeSpan.FromSeconds(1));
        var unclaimedPoll = await SendAsync(authClient, PollRequest(origin, unclaimedId, unclaimedToken), token);
        Require(Field(unclaimedPoll.Body, "status") == "expired" && devices.GetDevices().Count == 1,
            "unacknowledged approved request expires cleanly without persisting to DeviceStore");

        // Reject flow.
        pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
        var (rejectId, rejectPollToken, _) = await SubmitAndRevealSasAsync(authClient, origin, identity, "被拒手机",
            "inst-2", firstPhoneSpki);
        Require(pairRequests.Reject(rejectId), "reject succeeds");
        var rejected = await SendAsync(authClient, PollRequest(origin, rejectId, rejectPollToken), token);
        Require(Field(rejected.Body, "status") == "rejected" && Field(rejected.Body, "credential") is null,
            "rejected request reports rejected without credential");

        // Expired flow.
        var (expireId, expirePollToken, _) = await SubmitAndRevealSasAsync(authClient, origin, identity, "超时手机",
            "inst-3", firstPhoneSpki);
        clock.Advance(PairRequestStore.Lifetime + TimeSpan.FromSeconds(1));
        var expired = await SendAsync(authClient, PollRequest(origin, expireId, expirePollToken), token);
        Require(Field(expired.Body, "status") == "expired", "expired request reports expired");

        var missing = await SendAsync(authClient, PollRequest(origin, "AAAAAAAAAAAAAAAAAAAAAA", "any"), token);
        Require(missing.Status == HttpStatusCode.NotFound, "unknown pair request is not found");

        // ---- Second device via QR invitation path, multi-device + default switching ----
        var invitationToken = IssueInvitation(pairing, origin, identity);
        var redeemedPair = await SendAsync(authClient, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair"))
        { Content = JsonBody(new { token = invitationToken, clientName = "扫码手机", clientPublicKey = qrPhoneSpki }) }, token);
        Require(redeemedPair.Status == HttpStatusCode.Created && Field(redeemedPair.Body, "credential") is null,
            "QR invitation recorded into device store without symmetric credential");
        var qrDeviceId = Field(redeemedPair.Body, "deviceId")!;
        var qrCredential = await IssueSessionTokenAsync(authClient, origin, identity, qrDeviceId, qrPhoneKey, token);
        Require(devices.GetDevices().Count == 2, "two devices after QR invitation");

        var pairedList = devices.GetDevices();
        Require(pairedList.Count(device => device.IsDefault) == 1, "exactly one default device");
        var originalDefault = pairedList.Single(device => device.IsDefault);
        Require(originalDefault.DeviceId == approvedDeviceId, "first device retained default");

        Require(SetDefaultViaStore(devices, qrDeviceId), "switch default device");
        var afterSwitch = devices.GetDevices();
        Require(afterSwitch.Single(device => device.IsDefault).DeviceId == qrDeviceId &&
            afterSwitch.Count(device => device.IsDefault) == 1, "default is unique after switch");

        // ---- Auto-connect modes persist and validate ----
        Require(devices.AutoScanEnabled && devices.AutoConnectMode == "defaultOnly", "preference defaults");
        Require(devices.UpdatePreferences(false, "never"), "preferences updated");
        Require(!devices.AutoScanEnabled && devices.AutoConnectMode == "never", "never mode persisted");
        Require(devices.UpdatePreferences(true, "allPaired"), "allPaired mode persisted");
        Require(devices.AutoConnectMode == "allPaired", "allPaired stored");
        devices.UpdatePreferences(true, "bogus");
        Require(devices.AutoConnectMode == "defaultOnly", "invalid mode falls back to defaultOnly");
        var reloaded = new DeviceStore(stateDir);
        Require(reloaded.GetDevices().Count == 2 && reloaded.GetDevices().Single(device => device.IsDefault).DeviceId == qrDeviceId &&
            reloaded.AutoScanEnabled && reloaded.AutoConnectMode == "defaultOnly", "device store reloaded from disk");
        reloaded.Dispose();

        // ---- Control channel: unauthorized/hello/ping-pong/offer_changed ----
        using var invoker = new HttpMessageInvoker(CreateHandler(identity.Authority));
        using var unauthorized = new ClientWebSocket();
        try
        {
            await unauthorized.ConnectAsync(new UriBuilder(origin) { Scheme = "wss", Path = "/v1/control" }.Uri, invoker, token);
            throw new InvalidOperationException("Failed: control channel must reject missing bearer");
        }
        catch (WebSocketException)
        {
        }

        using (var controlSocket = new ClientWebSocket())
        {
            controlSocket.Options.SetRequestHeader("Authorization", $"Bearer {qrCredential}");
            await controlSocket.ConnectAsync(new UriBuilder(origin) { Scheme = "wss", Path = "/v1/control" }.Uri,
                invoker, token);
            var hello = await ReceiveJsonAsync(controlSocket, token);
            Require(hello.GetProperty("type").GetString() == "hello" &&
                hello.GetProperty("version").GetInt32() == 1 &&
                hello.GetProperty("deviceId").GetString() == qrDeviceId &&
                hello.GetProperty("serverId").GetString() == identity.ServerId &&
                hello.GetProperty("autoConnectMode").GetString() == "defaultOnly" &&
                hello.GetProperty("hasActiveOffer").GetBoolean() == false, "control hello frame");

            await controlSocket.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"ts\":42}"),
                WebSocketMessageType.Text, true, token);
            var pong = await ReceiveJsonAsync(controlSocket, token);
            Require(pong.GetProperty("type").GetString() == "pong" && pong.GetProperty("ts").GetInt64() == 42,
                "control ping/pong");

            await controlSocket.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"hello\",\"deviceName\":\"改名手机\"}"),
                WebSocketMessageType.Text, true, token);
            await Task.Delay(150, token);
            Require(devices.GetDevices().Single(device => device.DeviceId == qrDeviceId).DeviceName == "改名手机",
                "control hello renames device");

            // ShareStore publish should trigger offer_changed active frame.
            var sharePath = Path.Combine(root, "control-share.txt");
            await File.WriteAllBytesAsync(sharePath, "control channel share"u8.ToArray(), token);
            await shares.PublishAsync(sharePath, token);
            var changed = await ReceiveJsonAsync(controlSocket, token);
            Require(changed.GetProperty("type").GetString() == "offer_changed" &&
                changed.GetProperty("active").GetBoolean() && changed.GetProperty("fileName").GetString() ==
                "control-share.txt", "offer_changed after publish");

            await shares.CancelAsync(token);
            var cancelled = await ReceiveJsonAsync(controlSocket, token);
            Require(cancelled.GetProperty("type").GetString() == "offer_changed" &&
                cancelled.GetProperty("active").GetBoolean() == false, "offer_changed after cancel");

            Require(await control.DisconnectAsync(qrDeviceId!, token), "manual disconnect active control session");
            var disconnectFrame = await ReceiveJsonAsync(controlSocket, token);
            Require(disconnectFrame.GetProperty("type").GetString() == "disconnect" &&
                disconnectFrame.GetProperty("deviceId").GetString() == qrDeviceId,
                "disconnect frame pushed on manual disconnect");
            Require(!control.IsOnline(qrDeviceId), "device marked offline immediately after manual disconnect");
            var stillAuthorized = await SendAsync(authClient, Authorized(HttpMethod.Get,
                new Uri(origin, "/v1/devices/self"), qrCredential), token);
            Require(stillAuthorized.Status == HttpStatusCode.OK,
                "manual disconnect preserves active session and stored pairing");
        }

        // ---- Revoke via HTTP DELETE closes active control socket and rejects HTTP ----
        var survivorCredential = approvedSessionToken;
        using (var revokeSocket = new ClientWebSocket())
        {
            revokeSocket.Options.SetRequestHeader("Authorization", $"Bearer {qrCredential}");
            await revokeSocket.ConnectAsync(new UriBuilder(origin) { Scheme = "wss", Path = "/v1/control" }.Uri,
                invoker, token);
            await ReceiveJsonAsync(revokeSocket, token);

            var foreignDelete = await SendAsync(authClient, Authorized(HttpMethod.Delete,
                new Uri(origin, $"/v1/devices/{qrDeviceId}"), survivorCredential), token);
            Require(foreignDelete.Status == HttpStatusCode.Forbidden,
                "DELETE with another device's credential is forbidden");

            var deleteResult = await SendAsync(authClient, Authorized(HttpMethod.Delete,
                new Uri(origin, $"/v1/devices/{qrDeviceId}"), qrCredential), token);
            Require(deleteResult.Status == HttpStatusCode.OK, "authenticated DELETE revokes the caller's own device");

            using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            recvCts.CancelAfter(TimeSpan.FromSeconds(8));
            var revokedFrame = await ReceiveJsonAsync(revokeSocket, recvCts.Token);
            Require(revokedFrame.GetProperty("type").GetString() == "revoked" &&
                revokedFrame.GetProperty("deviceId").GetString() == qrDeviceId, "revoked frame pushed to socket");

            var afterRevoke = await SendAsync(authClient, Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"),
                qrCredential), token);
            Require(afterRevoke.Status == HttpStatusCode.Unauthorized, "revoked session token rejected");
        }

        Require(devices.GetDevices().Count == 1, "revoked device removed from store");

        // ---- Second device added, then it revokes itself via HTTP ----
        pairRequests.OpenPairingWindow();
        var (victimId, victimPollToken, _) = await SubmitAndRevealSasAsync(authClient, origin, identity, "待撤销手机",
            "inst-4", victimPhoneSpki);
        pairRequests.Approve(victimId);
        var victimApproved = await SendAsync(authClient, PollRequest(origin, victimId, victimPollToken), token);
        await SendAsync(authClient, AckRequest(origin, victimId, victimPollToken), token);
        var victimDeviceId = Field(victimApproved.Body, "deviceId")!;
        var victimSessionToken = await IssueSessionTokenAsync(authClient, origin, identity, victimDeviceId,
            victimPhoneKey, token);
        Require(devices.GetDevices().Count == 2, "victim device added before HTTP revoke");

        var victimSelfBefore = await SendAsync(authClient, Authorized(HttpMethod.Get,
            new Uri(origin, "/v1/devices/self"), victimSessionToken), token);
        Require(victimSelfBefore.Status == HttpStatusCode.OK &&
            victimSelfBefore.Body.Contains(victimDeviceId), "GET /v1/devices/self returns current device");

        var victimDelete = await SendAsync(authClient, Authorized(HttpMethod.Delete,
            new Uri(origin, $"/v1/devices/{victimDeviceId}"), victimSessionToken), token);
        Require(victimDelete.Status == HttpStatusCode.OK, "authenticated DELETE revokes victim device");
        Require(devices.GetDevices().Count == 1, "victim device removed after HTTP revoke");
        var victimCredentialRejected = await SendAsync(authClient,
            Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"), victimSessionToken), token);
        Require(victimCredentialRejected.Status == HttpStatusCode.Unauthorized, "HTTP-revoked session rejected");

        var victimSelfAfter = await SendAsync(authClient, Authorized(HttpMethod.Get,
            new Uri(origin, "/v1/devices/self"), victimSessionToken), token);
        Require(victimSelfAfter.Status == HttpStatusCode.Unauthorized, "GET /v1/devices/self rejects revoked session");

        var anonymousDelete = await SendAsync(authClient, new HttpRequestMessage(HttpMethod.Delete,
            new Uri(origin, $"/v1/devices/{victimDeviceId}")), token);
        Require(anonymousDelete.Status == HttpStatusCode.Unauthorized, "DELETE without bearer rejected");

        await app.StopAsync(token);
        await app.DisposeAsync();

        // ---- Restart: persisted survivor device authorizes via asymmetric challenge without re-pairing ----
        var restartedControl = new ControlChannelHub();
        var restartedShares = new ShareStore();
        var restartedDevices = new DeviceStore(stateDir);
        var restartedPairs = new PairRequestStore();
        restartedPairs.OpenPairingWindow(TimeSpan.FromMinutes(10));
        await using (var restartedApp = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
        {
            Identity = identity,
            DeviceName = "测试电脑",
            Devices = restartedDevices,
            PairRequests = restartedPairs,
            Control = restartedControl,
            Shares = restartedShares,
            StorageRoot = root,
            Pairing = null
        }))
        {
            await restartedApp.StartAsync(token);
            var restartedOrigin = new Uri(restartedApp.Urls.Single());
            var restartedSurvivorToken = await IssueSessionTokenAsync(authClient, restartedOrigin, identity,
                approvedDeviceId!, firstPhoneKey, token);
            var uploadBytes = "persistent upload fixture"u8.ToArray();
            var uploadHash = Sha256(uploadBytes);
            var createdUpload = await CreateAsync(authClient, restartedOrigin, restartedSurvivorToken,
                RequestId(), "persistent.txt", uploadBytes.Length, uploadHash, token);
            Require(createdUpload.Status == HttpStatusCode.Created, "persisted device can create upload after restart");
            var uploadId = Field(createdUpload.Body, "uploadId")!;
            var chunk = await PutChunkAsync(authClient, restartedOrigin, restartedSurvivorToken, uploadId, 0,
                uploadBytes, 0, uploadBytes.Length, token);
            Require(chunk.Status == HttpStatusCode.OK, "persisted device can upload after restart");
            var complete = await SendAsync(authClient, Authorized(HttpMethod.Post,
                new Uri(restartedOrigin, $"/v1/uploads/{uploadId}/complete"), restartedSurvivorToken), token);
            Require(Field(complete.Body, "state") == "completed", "persisted device upload completes");
            Require(File.ReadAllBytes(Path.Combine(root, "inbox", "persistent.txt")).AsSpan().SequenceEqual(uploadBytes),
                "persisted upload content matches");

            using var dedupKey1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var dedupSpki1 = Convert.ToBase64String(dedupKey1.ExportSubjectPublicKeyInfo());
            var (dedupId1, dedupToken1, _) = await SubmitAndRevealSasAsync(authClient, restartedOrigin, identity,
                "nova 14 Ultra #A8F2", "hm-dedup-instance-0001", dedupSpki1);
            Require(restartedPairs.Approve(dedupId1), "first dedup pair request approved");
            var dedupPoll1 = await SendAsync(authClient, PollRequest(restartedOrigin, dedupId1, dedupToken1), token);
            var dedupDevice1 = Field(dedupPoll1.Body, "deviceId")!;
            Require((await SendAsync(authClient, AckRequest(restartedOrigin, dedupId1, dedupToken1), token)).Status ==
                HttpStatusCode.OK, "first dedup pair request acknowledged");
            var dedupCred1 = await IssueSessionTokenAsync(authClient, restartedOrigin, identity, dedupDevice1,
                dedupKey1, token);
            Require(restartedDevices.GetDevices().Count == 2, "distinct clientInstanceId adds second device");
            Require(restartedDevices.GetPairedIdentifiers().Contains("hm-dedup-instance-0001"),
                "paired identifiers include clientInstanceId");

            restartedPairs.OpenPairingWindow(TimeSpan.FromMinutes(10));
            using var dedupKey2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var dedupSpki2 = Convert.ToBase64String(dedupKey2.ExportSubjectPublicKeyInfo());
            var (dedupId2, dedupToken2, _) = await SubmitAndRevealSasAsync(authClient, restartedOrigin, identity,
                "nova 14 Ultra #A8F2", "hm-dedup-instance-0001", dedupSpki2);
            Require(restartedPairs.Approve(dedupId2), "second dedup pair request approved");
            var dedupPoll2 = await SendAsync(authClient, PollRequest(restartedOrigin, dedupId2, dedupToken2), token);
            var dedupDevice2 = Field(dedupPoll2.Body, "deviceId")!;
            var stillValidBeforeAck = await SendAsync(authClient, Authorized(HttpMethod.Get,
                new Uri(restartedOrigin, "/v1/devices/self"), dedupCred1), token);
            Require(stillValidBeforeAck.Status == HttpStatusCode.OK,
                "existing pairing is not overwritten until phone sends mutual ack");
            Require((await SendAsync(authClient, AckRequest(restartedOrigin, dedupId2, dedupToken2), token)).Status ==
                HttpStatusCode.OK, "second dedup pair request acknowledged");
            var dedupCred2 = await IssueSessionTokenAsync(authClient, restartedOrigin, identity, dedupDevice2,
                dedupKey2, token);
            Require(restartedDevices.GetDevices().Count == 2,
                "re-pairing same clientInstanceId replaces previous record in place");
            var staleSelf = await SendAsync(authClient, Authorized(HttpMethod.Get,
                new Uri(restartedOrigin, "/v1/devices/self"), dedupCred1), token);
            Require(staleSelf.Status == HttpStatusCode.Unauthorized,
                "replaced device session immediately invalidated");
            var freshSelf = await SendAsync(authClient, Authorized(HttpMethod.Get,
                new Uri(restartedOrigin, "/v1/devices/self"), dedupCred2), token);
            Require(freshSelf.Status == HttpStatusCode.OK, "new session for same clientInstanceId succeeds");

            // 3A-C7: an offline legacy device without clientInstanceId at a given IP is NOT deleted when a
            // different phone happens to reuse that same DHCP IP address.
            var legacyAdded = restartedDevices.AddDevice("旧扫码手机", "harmonyos", "10.0.0.88", clientInstanceId: null)
                ?? throw new InvalidOperationException("Failed: add legacy device without clientInstanceId");
            var countWithLegacy = restartedDevices.GetDevices().Count;
            var newAtSameIp = restartedDevices.AddDevice("新手机同IP", "harmonyos", "10.0.0.88", "hm-new-phone-0099")
                ?? throw new InvalidOperationException("Failed: add new device at same IP");
            Require(restartedDevices.GetDevices().Count == countWithLegacy + 1 &&
                restartedDevices.FindDeviceIdByCredential(legacyAdded.Credential) == legacyAdded.DeviceId &&
                restartedDevices.FindDeviceIdByCredential(newAtSameIp.Credential) == newAtSameIp.DeviceId,
                "3A-C7 same IP address never deletes an unrelated offline device");

            await restartedApp.StopAsync(token);
        }

        restartedShares.Dispose();
        restartedDevices.Dispose();
    }
    finally
    {
        try
        {
            Directory.Delete(root, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    static bool pairingSessionApprove(PairRequestStore store, string requestId) => store.Approve(requestId);

    static bool SetDefaultViaStore(DeviceStore store, string deviceId) => store.SetDefault(deviceId);
}

static async Task RunPersistentHostRegressionTestsAsync(CancellationToken token)
{
    var root = Directory.CreateTempSubdirectory("hcl-regress-").FullName;
    var stateDir = Path.Combine(root, "state");
    var allocatedKeys = new List<ECDsa>();
    try
    {
        var devices = new DeviceStore(stateDir);
        var pairRequests = new PairRequestStore();
        pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
        var control = new ControlChannelHub();
        var shares = new ShareStore();
        using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir);
        using var client = new HttpClient(CreateHandler(identity.Authority));
        using var invoker = new HttpMessageInvoker(CreateHandler(identity.Authority));
        await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
        {
            Identity = identity,
            DeviceName = "回归电脑",
            Devices = devices,
            PairRequests = pairRequests,
            Control = control,
            Shares = shares,
            StorageRoot = root,
            Pairing = null
        });
        await app.StartAsync(token);
        var origin = new Uri(app.Urls.Single());
        var controlUri = new UriBuilder(origin) { Scheme = "wss", Path = "/v1/control" }.Uri;

        async Task<(string DeviceId, string Credential, ECDsa Key)> PairAsync(string name, string instanceId)
        {
            pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            allocatedKeys.Add(key);
            var spki = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            var np = RandomNumberGenerator.GetBytes(32);
            var commit = Sha256(np);
            var npHex = Convert.ToHexString(np).ToLowerInvariant();
            var created = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post,
                new Uri(origin, "/v1/pair/requests"))
            {
                Content = JsonBody(new
                {
                    clientName = name,
                    platform = "harmonyos",
                    clientInstanceId = instanceId,
                    commit,
                    clientPublicKey = spki
                })
            }, token);
            Require(created.Status == HttpStatusCode.Created, $"pair request for {name}");
            var requestId = Field(created.Body, "requestId")!;
            var pToken = Field(created.Body, "pollToken")!;
            var revealMsg = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{requestId}/reveal"))
            { Content = JsonBody(new { np = npHex }) };
            revealMsg.Headers.Add("X-Pair-Token", pToken);
            var revealed = await SendAsync(client, revealMsg, token);
            Require(revealed.Status == HttpStatusCode.OK, $"reveal {name}");
            Require(pairRequests.Approve(requestId), $"approve {name}");
            var pollMsg = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/v1/pair/requests/{requestId}"));
            pollMsg.Headers.Add("X-Pair-Token", pToken);
            var polled = await SendAsync(client, pollMsg, token);
            var ackMsg = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{requestId}/ack"));
            ackMsg.Headers.Add("X-Pair-Token", pToken);
            await SendAsync(client, ackMsg, token);
            var pairedId = Field(polled.Body, "deviceId")!;
            var sessionToken = await IssueSessionTokenAsync(client, origin, identity, pairedId, key, token);
            return (pairedId, sessionToken, key);
        }

        async Task<ClientWebSocket> OpenControlAsync(string credential)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", $"Bearer {credential}");
            await socket.ConnectAsync(controlUri, invoker, token);
            var hello = await ReceiveJsonAsync(socket, token);
            Require(hello.GetProperty("type").GetString() == "hello", "control hello before regression steps");
            return socket;
        }

        // ---- Authorized requests keep activity in memory instead of rewriting the device table ----
        var phone = await PairAsync("手机甲", "inst-regress-a");
        var tablePath = Path.Combine(stateDir, "devices.json");
        var tableBefore = File.ReadAllBytes(tablePath);
        var writtenBefore = File.GetLastWriteTimeUtc(tablePath);
        var activityFloor = DateTimeOffset.UtcNow;
        await Task.Delay(30, token);
        for (var index = 0; index < 10; index++)
        {
            var offers = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"),
                phone.Credential), token);
            Require(offers.Status == HttpStatusCode.OK, "authorized request during write-frequency check");
        }

        Require(File.GetLastWriteTimeUtc(tablePath) == writtenBefore &&
            File.ReadAllBytes(tablePath).AsSpan().SequenceEqual(tableBefore),
            "authorized requests leave the device table file untouched");
        Require(devices.GetDevice(phone.DeviceId)!.LastSeenUtc >= activityFloor,
            "activity time is tracked in memory");

        using (var session = await OpenControlAsync(phone.Credential))
        {
            await WaitUntilAsync(() => devices.GetDevice(phone.DeviceId)!.IsOnline, token, "device online after control open");
            await session.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
        }

        await WaitUntilAsync(() => !devices.GetDevice(phone.DeviceId)!.IsOnline, token, "device offline after control close");
        using (var reloaded = new DeviceStore(stateDir))
        {
            var saved = reloaded.GetDevice(phone.DeviceId)!;
            Require(saved.LastSeenUtc >= activityFloor && !saved.IsOnline,
                "activity time is saved once when the control session ends");
        }

        // ---- A credential can revoke only its own device ----
        var other = await PairAsync("手机乙", "inst-regress-b");
        var foreignRevoke = await SendAsync(client, Authorized(HttpMethod.Delete,
            new Uri(origin, $"/v1/devices/{phone.DeviceId}"), other.Credential), token);
        Require(foreignRevoke.Status == HttpStatusCode.Forbidden && Code(foreignRevoke.Body) == "forbidden",
            "a device cannot revoke another device");
        var phoneStillPaired = await SendAsync(client, Authorized(HttpMethod.Get,
            new Uri(origin, "/v1/devices/self"), phone.Credential), token);
        Require(phoneStillPaired.Status == HttpStatusCode.OK && devices.GetDevices().Count == 2,
            "the device named in a forbidden DELETE stays paired");

        // ---- hello cannot take a client instance id that another device holds ----
        Require(devices.SetDefault(phone.DeviceId), "first phone is the default device");
        var ping = Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"ts\":7}");
        using (var claimant = await OpenControlAsync(other.Credential))
        {
            await claimant.SendAsync(Encoding.UTF8.GetBytes(
                    "{\"type\":\"hello\",\"deviceName\":\"手机乙\",\"clientInstanceId\":\"inst-regress-a\"}"),
                WebSocketMessageType.Text, true, token);
            // Frames are handled in order, so the pong proves the hello above has been processed.
            await claimant.SendAsync(ping, WebSocketMessageType.Text, true, token);
            Require((await ReceiveJsonAsync(claimant, token)).GetProperty("type").GetString() == "pong",
                "pong after hello with a foreign client instance id");
            var afterClaim = await SendAsync(client, Authorized(HttpMethod.Get,
                new Uri(origin, "/v1/devices/self"), phone.Credential), token);
            Require(afterClaim.Status == HttpStatusCode.OK && devices.GetDevices().Count == 2 &&
                devices.GetDevices().Single(device => device.IsDefault).DeviceId == phone.DeviceId,
                "hello with another device's client instance id removes nothing and keeps the default device");
            await claimant.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
        }

        // ---- hello records a missing client instance id once ----
        using var legacyKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var legacySpki = Convert.ToBase64String(legacyKey.ExportSubjectPublicKeyInfo());
        var legacy = devices.AddDevice("旧版手机", "harmonyos", null, clientInstanceId: null, publicKeySpki: legacySpki)
            ?? throw new InvalidOperationException("Failed: legacy device added without a client instance id");
        var legacySessionToken = await IssueSessionTokenAsync(client, origin, identity, legacy.DeviceId, legacyKey, token);
        using (var legacySocket = await OpenControlAsync(legacySessionToken))
        {
            await legacySocket.SendAsync(Encoding.UTF8.GetBytes(
                    "{\"type\":\"hello\",\"deviceName\":\"旧版手机\",\"clientInstanceId\":\"inst-regress-legacy\"}"),
                WebSocketMessageType.Text, true, token);
            await legacySocket.SendAsync(ping, WebSocketMessageType.Text, true, token);
            await ReceiveJsonAsync(legacySocket, token);
            Require(devices.GetPairedIdentifiers().Contains("inst-regress-legacy"),
                "hello records the client instance id of a device that had none");

            await legacySocket.SendAsync(Encoding.UTF8.GetBytes(
                    "{\"type\":\"hello\",\"deviceName\":\"旧版手机\",\"clientInstanceId\":\"inst-regress-changed\"}"),
                WebSocketMessageType.Text, true, token);
            await legacySocket.SendAsync(ping, WebSocketMessageType.Text, true, token);
            await ReceiveJsonAsync(legacySocket, token);
            Require(devices.GetPairedIdentifiers().Contains("inst-regress-legacy") &&
                !devices.GetPairedIdentifiers().Contains("inst-regress-changed"),
                "hello does not replace a recorded client instance id");
            await legacySocket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
        }

        // ---- A reconnect that overlaps the previous connection leaves the device online ----
        using (var firstSession = await OpenControlAsync(phone.Credential))
        using (var secondSession = await OpenControlAsync(phone.Credential))
        {
            await RequireSocketEndsAsync(firstSession, token, "the host ends a superseded control connection");
            firstSession.Abort();
            await Task.Delay(300, token);
            await secondSession.SendAsync(ping, WebSocketMessageType.Text, true, token);
            Require((await ReceiveJsonAsync(secondSession, token)).GetProperty("type").GetString() == "pong",
                "the newer control connection keeps working");
            Require(control.IsOnline(phone.DeviceId) && devices.GetDevice(phone.DeviceId)!.IsOnline,
                "the device stays online after its superseded connection ends");

            await secondSession.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
            await WaitUntilAsync(() => !control.IsOnline(phone.DeviceId) && !devices.GetDevice(phone.DeviceId)!.IsOnline,
                token, "the device goes offline when its last control connection closes");
        }

        await app.StopAsync(token);

        // ---- 3A-C5 & 3A-C8: control channel idle heartbeat timeout and bounded revoke teardown ----
        var idleControl = new ControlChannelHub { SendTimeout = TimeSpan.FromMilliseconds(500) };
        await using (var idleApp = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
        {
            Identity = identity,
            DeviceName = "超时回归电脑",
            Devices = devices,
            PairRequests = pairRequests,
            Control = idleControl,
            Shares = shares,
            StorageRoot = root,
            Pairing = null,
            ControlIdleTimeout = TimeSpan.FromMilliseconds(350)
        }))
        {
            await idleApp.StartAsync(token);
            var idleOrigin = new Uri(idleApp.Urls.Single());
            var idleControlUri = new UriBuilder(idleOrigin) { Scheme = "wss", Path = "/v1/control" }.Uri;
            var idlePhoneToken = await IssueSessionTokenAsync(client, idleOrigin, identity, phone.DeviceId, phone.Key, token);
            var idleOtherToken = await IssueSessionTokenAsync(client, idleOrigin, identity, other.DeviceId, other.Key, token);

            using (var silentClient = new ClientWebSocket())
            {
                silentClient.Options.SetRequestHeader("Authorization", $"Bearer {idlePhoneToken}");
                await silentClient.ConnectAsync(idleControlUri, invoker, token);
                Require((await ReceiveJsonAsync(silentClient, token)).GetProperty("type").GetString() == "hello",
                    "3A-C5 silent client receives hello");
                Require(idleControl.IsOnline(phone.DeviceId) && devices.GetDevice(phone.DeviceId)!.IsOnline,
                    "3A-C5 silent client initially online");

                // Send no ping frames; host must time out the idle socket and mark the device offline.
                await WaitUntilAsync(() => !idleControl.IsOnline(phone.DeviceId) && !devices.GetDevice(phone.DeviceId)!.IsOnline,
                    token, "3A-C5 host closes silent control connection and marks device offline");
            }

            // 3A-C8: revoking a peer that never replies with a WebSocket close handshake still tears down promptly.
            using (var uncooperative = new ClientWebSocket())
            {
                uncooperative.Options.SetRequestHeader("Authorization", $"Bearer {idleOtherToken}");
                await uncooperative.ConnectAsync(idleControlUri, invoker, token);
                await ReceiveJsonAsync(uncooperative, token);
                Require(idleControl.IsOnline(other.DeviceId), "3A-C8 uncooperative peer online before revoke");
                Require(devices.Revoke(other.DeviceId), "3A-C8 revoke uncooperative peer in store");
                await idleControl.RevokeAsync(other.DeviceId, token);
                await WaitUntilAsync(() => !idleControl.IsOnline(other.DeviceId),
                    token, "3A-C8 uncooperative peer session forcibly closed after revoke");
            }

            await idleApp.StopAsync(token);
        }

        shares.Dispose();
        devices.Dispose();
    }
    finally
    {
        foreach (var key in allocatedKeys)
        {
            key.Dispose();
        }

        try
        {
            Directory.Delete(root, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}

static async Task RunCertificateRenewalTestsAsync(CancellationToken token)
{
    var root = Directory.CreateTempSubdirectory("hcl-renew-").FullName;
    var stateDir = Path.Combine(root, "state");
    try
    {
        var clock = new ShiftedClock();
        using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir, clock);
        var pin = identity.ServerPublicKeyPin;
        var issued = identity.GetCurrentServerCertificate();
        var issuedSerial = issued.SerialNumber;
        var issuedExpiry = issued.NotAfter;

        var devices = new DeviceStore(stateDir);
        var shares = new ShareStore();
        await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
        {
            Identity = identity,
            DeviceName = "续签电脑",
            Devices = devices,
            PairRequests = new PairRequestStore(),
            Control = new ControlChannelHub(),
            Shares = shares,
            StorageRoot = root,
            Pairing = null
        });
        await app.StartAsync(token);
        var origin = new Uri(app.Urls.Single());

        // With the real time, a client that validates the chain, the IP SAN and validity accepts the host.
        using (var strict = new HttpClient(CreateHandler(identity.Authority)))
        {
            using var health = await strict.GetAsync(new Uri(origin, "/v1/health"), token);
            Require(health.StatusCode == HttpStatusCode.OK, "persistent host serves TLS through the per-connection certificate");
        }

        clock.Advance(ProbeIdentity.ServerCertificateLifetime - ProbeIdentity.ServerCertificateRenewalMargin -
            TimeSpan.FromMinutes(1));
        Require(await PresentedSerialAsync(origin, token) == issuedSerial &&
            ReferenceEquals(identity.GetCurrentServerCertificate(), issued),
            "the certificate is kept while more than the renewal margin remains");

        clock.Advance(TimeSpan.FromMinutes(2));
        var renewedSerial = await PresentedSerialAsync(origin, token);
        var renewed = identity.ServerCertificate;
        Require(renewedSerial != issuedSerial && renewedSerial == renewed.SerialNumber,
            "a new connection inside the renewal margin gets a reissued certificate");
        Require(renewed.NotAfter > issuedExpiry && identity.ServerPublicKeyPin == pin,
            "reissuing extends validity and keeps the public-key pin");

        using (var chain = new X509Chain())
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(identity.Authority);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationTime = renewed.NotBefore.AddMinutes(10);
            Require(chain.Build(renewed), "the reissued certificate chains to the persistent authority");
        }

        clock.Advance(ProbeIdentity.ServerCertificateLifetime + ProbeIdentity.ServerCertificateLifetime);
        var laterSerial = await PresentedSerialAsync(origin, token);
        Require(laterSerial != renewedSerial && laterSerial != issuedSerial && identity.ServerPublicKeyPin == pin,
            "reissuing repeats for a host that stays up");

        await app.StopAsync(token);
        shares.Dispose();
        devices.Dispose();
    }
    finally
    {
        try
        {
            Directory.Delete(root, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}

static async Task<string> PresentedSerialAsync(Uri origin, CancellationToken token)
{
    string? serial = null;
    using var handler = new SocketsHttpHandler { UseProxy = false };

    // The shifted clock puts later certificates outside the system clock's idea of "now", so this client
    // does not judge validity. It only records which certificate a fresh connection is given.
    handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
    {
        serial = certificate?.GetSerialNumberString();
        return true;
    };
    using var client = new HttpClient(handler);
    using var response = await client.GetAsync(new Uri(origin, "/v1/health"), token);
    Require(response.StatusCode == HttpStatusCode.OK && serial is not null, "health over a fresh TLS connection");
    return serial!;
}

static async Task RequireSocketEndsAsync(ClientWebSocket socket, CancellationToken token, string test)
{
    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
    limit.CancelAfter(TimeSpan.FromSeconds(5));
    try
    {
        var result = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[256]), limit.Token);
        Require(result.MessageType == WebSocketMessageType.Close, test);
    }
    catch (WebSocketException)
    {
        // The host dropped the connection without a close handshake, which also counts as ended.
    }
    catch (OperationCanceledException) when (!token.IsCancellationRequested)
    {
        throw new InvalidOperationException($"Failed: {test}");
    }
}

static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token, string test)
{
    for (var attempt = 0; attempt < 100; attempt++)
    {
        if (condition())
        {
            return;
        }

        await Task.Delay(50, token);
    }

    throw new InvalidOperationException($"Failed: {test}");
}

static string IssueInvitation(PairingSession pairing, Uri origin, ProbeIdentity identity)
{
    var json = pairing.Issue(origin.GetLeftPart(UriPartial.Authority), identity.CaDerBase64,
        identity.ServerPublicKeyPin);
    using var document = JsonDocument.Parse(json!);
    return document.RootElement.GetProperty("token").GetString()!;
}

static async Task<JsonElement> ReceiveJsonAsync(ClientWebSocket socket, CancellationToken token)
{
    var buffer = new byte[4096];
    var length = 0;
    ValueWebSocketReceiveResult result;
    do
    {
        result = await socket.ReceiveAsync(buffer.AsMemory(length), token);
        if (result.MessageType == WebSocketMessageType.Close)
        {
            throw new InvalidOperationException("Socket closed before a JSON frame arrived");
        }

        length += result.Count;
    } while (!result.EndOfMessage);

    using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
    return document.RootElement.Clone();
}

static async Task RunUploadTestsAsync(HttpClient client, X509Certificate2 certificate, CancellationToken token)
{
    var root = Path.Combine(Path.GetTempPath(), "hcl-upload-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var bearer = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    var multi = new byte[3 * 1024 * 1024 + 7];
    new Random(1234).NextBytes(multi);
    var multiSha = Sha256(multi);
    const string multiName = "multi.bin";
    string multiId;
    string multiRequestId;

    try
    {
        Uri origin;
        await using (var host = ProbeHost.Build(IPAddress.Loopback, 0, certificate, null, bearer, root))
        {
            await host.StartAsync(token);
            origin = new Uri(host.Urls.Single());

            var anonymous = await SendAsync(client, new HttpRequestMessage(HttpMethod.Get,
                new Uri(origin, "/v1/uploads/AAAAAAAAAAAAAAAAAAAAAA")), token);
            Require(anonymous.Status == HttpStatusCode.Unauthorized && Code(anonymous.Body) == "unauthorized",
                "upload unauthorized");
            var wrongToken = await SendAsync(client, Authorized(HttpMethod.Get,
                new Uri(origin, "/v1/uploads/AAAAAAAAAAAAAAAAAAAAAA"), bearer + "x"), token);
            Require(wrongToken.Status == HttpStatusCode.Unauthorized && Code(wrongToken.Body) == "unauthorized",
                "upload wrong bearer token");

            await RequireRejectedAsync(client, origin, bearer, "bad/name.bin", 10, Sha256([1, 2, 3]), token);
            await RequireRejectedAsync(client, origin, bearer, "CON .txt", 10, Sha256([1, 2, 3]), token);
            await RequireRejectedAsync(client, origin, bearer, new string('a', 256), 10, Sha256([1, 2, 3]), token);
            await RequireRejectedAsync(client, origin, bearer, "name.bin", -1, Sha256([1, 2, 3]), token);
            await RequireRejectedAsync(client, origin, bearer, "name.bin", 10, "ABC", token);
            await RequireRejectedAsync(client, origin, bearer, "name.bin", 9 * 1024L * 1024 * 1024, Sha256([1]), token);
            var badRequest = await SendAsync(client, Authorized(HttpMethod.Post, new Uri(origin, "/v1/uploads"), bearer,
                JsonBody(new { requestId = "short", fileName = "name.bin", size = 10, sha256 = Sha256([1]) })), token);
            Require(badRequest.Status == HttpStatusCode.BadRequest && Code(badRequest.Body) == "invalid_request_id",
                "upload invalid request id");

            multiRequestId = RequestId();
            var created = await CreateAsync(client, origin, bearer, multiRequestId, multiName, multi.Length, multiSha, token);
            Require(created.Status == HttpStatusCode.Created, "upload created");
            multiId = Field(created.Body, "uploadId")!;
            Require(Field(created.Body, "state") == "receiving" && Field(created.Body, "chunkSize") == "1048576" &&
                Field(created.Body, "committedOffset") == "0", "upload initial status");

            var repeat = await CreateAsync(client, origin, bearer, multiRequestId, multiName, multi.Length,
                multiSha, token);
            Require(repeat.Status == HttpStatusCode.OK && Field(repeat.Body, "uploadId") == multiId,
                "upload idempotent create");

            var conflict = await CreateAsync(client, origin, bearer, multiRequestId, "other.bin",
                multi.Length, multiSha, token);
            Require(conflict.Status == HttpStatusCode.Conflict && Code(conflict.Body) == "upload_request_conflict",
                "upload request conflict");

            var busy = await CreateAsync(client, origin, bearer, RequestId(), "second.bin", 4, Sha256([4]), token);
            Require(busy.Status == HttpStatusCode.Conflict && Code(busy.Body) == "upload_in_progress",
                "upload single active transfer");

            var concurrent = await Task.WhenAll(
                PutChunkAsync(client, origin, bearer, multiId, 0, multi, 0, 1024 * 1024, token),
                PutChunkAsync(client, origin, bearer, multiId, 0, multi, 0, 1024 * 1024, token));
            Require(concurrent.Count(result => result.Status == HttpStatusCode.OK) == 1 &&
                concurrent.Count(result => result.Status == HttpStatusCode.Conflict && Code(result.Body) == "offset_conflict") == 1,
                "concurrent duplicate chunks commit once");

            var replay = await PutChunkAsync(client, origin, bearer, multiId, 0, multi, 0, 1024 * 1024, token);
            Require(replay.Status == HttpStatusCode.Conflict && Code(replay.Body) == "offset_conflict",
                "upload stale offset rejected");

            var shortChunk = await PutChunkAsync(client, origin, bearer, multiId, 1024 * 1024, multi, 0, 100, token);
            Require(shortChunk.Status == HttpStatusCode.Conflict, "upload body length rejected");

            var reconciling = await SendAsync(client, Authorized(HttpMethod.Get,
                new Uri(origin, $"/v1/uploads/{multiId}"), bearer), token);
            Require(reconciling.Status == HttpStatusCode.OK && Field(reconciling.Body, "committedOffset") == "1048576",
                "upload status reconciliation");

            if (OperatingSystem.IsWindows())
            {
                var metadataPath = Path.Combine(root, "uploads", multiId, "meta.json");
                using (new FileStream(metadataPath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var persistenceFailure = await PutChunkAsync(client, origin, bearer, multiId, 1024 * 1024,
                        multi, 1024 * 1024, 1024 * 1024, token);
                    Require(persistenceFailure.Status == HttpStatusCode.InternalServerError &&
                        Code(persistenceFailure.Body) == "storage_write_failed",
                        $"metadata persistence failure response ({(int)persistenceFailure.Status} {persistenceFailure.Body})");
                }

                var unchanged = await SendAsync(client, Authorized(HttpMethod.Get,
                    new Uri(origin, $"/v1/uploads/{multiId}"), bearer), token);
                Require(Field(unchanged.Body, "committedOffset") == "1048576",
                    "metadata persistence failure keeps committed offset");
            }

            var retriedChunk = await PutChunkAsync(client, origin, bearer, multiId, 1024 * 1024, multi,
                1024 * 1024, 1024 * 1024, token);
            Require(retriedChunk.Status == HttpStatusCode.OK && Field(retriedChunk.Body, "committedOffset") == "2097152",
                "retry after metadata failure");
        }

        var dataPart = Path.Combine(root, "uploads", multiId, "data.part");
        await using (var tail = new FileStream(dataPart, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            await tail.WriteAsync(new byte[300], token);
        }

        Require(new FileInfo(dataPart).Length == 2 * 1024 * 1024 + 300, "uncommitted tail present");

        await using (var host = ProbeHost.Build(IPAddress.Loopback, 0, certificate, null, bearer, root))
        {
            await host.StartAsync(token);
            var restarted = new Uri(host.Urls.Single());

            var recovered = await SendAsync(client, Authorized(HttpMethod.Get,
                new Uri(restarted, $"/v1/uploads/{multiId}"), bearer), token);
            Require(recovered.Status == HttpStatusCode.OK && Field(recovered.Body, "state") == "receiving" &&
                Field(recovered.Body, "committedOffset") == "2097152", "restart status recovery");
            Require(new FileInfo(dataPart).Length == 2 * 1024 * 1024, "restart truncates uncommitted tail");
            var idempotentAfterRestart = await CreateAsync(client, restarted, bearer, multiRequestId, multiName,
                multi.Length, multiSha, token);
            Require(idempotentAfterRestart.Status == HttpStatusCode.OK &&
                Field(idempotentAfterRestart.Body, "uploadId") == multiId &&
                Field(idempotentAfterRestart.Body, "committedOffset") == "2097152",
                "idempotent create after restart");

            var offset = 2 * 1024 * 1024;
            while (offset < multi.Length)
            {
                var length = Math.Min(1024 * 1024, multi.Length - offset);
                var chunk = await PutChunkAsync(client, restarted, bearer, multiId, offset, multi, offset, length, token);
                Require(chunk.Status == HttpStatusCode.OK &&
                    Field(chunk.Body, "committedOffset") == (offset + length).ToString(),
                    $"upload chunk at {offset}");
                offset += length;
            }

            var completed = await SendAsync(client, Authorized(HttpMethod.Post,
                new Uri(restarted, $"/v1/uploads/{multiId}/complete"), bearer), token);
            Require(completed.Status == HttpStatusCode.OK && Field(completed.Body, "state") == "completed" &&
                Field(completed.Body, "fileName") == multiName, "upload completion");
            Require(File.ReadAllBytes(Path.Combine(root, "inbox", multiName)).AsSpan().SequenceEqual(multi),
                "upload final content");

            var single = new byte[1000];
            new Random(7).NextBytes(single);
            var singleCreated = await CreateAsync(client, restarted, bearer, RequestId(), "single.bin", single.Length,
                Sha256(single), token);
            var singleId = Field(singleCreated.Body, "uploadId")!;
            var singleChunk = await PutChunkAsync(client, restarted, bearer, singleId, 0, single, 0, single.Length, token);
            Require(singleChunk.Status == HttpStatusCode.OK, "upload single chunk");
            var singleDone = await SendAsync(client, Authorized(HttpMethod.Post,
                new Uri(restarted, $"/v1/uploads/{singleId}/complete"), bearer), token);
            Require(singleDone.Status == HttpStatusCode.OK && Field(singleDone.Body, "state") == "completed",
                "upload single chunk completion");

            var emptyCreated = await CreateAsync(client, restarted, bearer, RequestId(), "empty.bin", 0,
                Sha256([]), token);
            var emptyId = Field(emptyCreated.Body, "uploadId")!;
            var emptyDone = await SendAsync(client, Authorized(HttpMethod.Post,
                new Uri(restarted, $"/v1/uploads/{emptyId}/complete"), bearer), token);
            Require(emptyDone.Status == HttpStatusCode.OK && Field(emptyDone.Body, "committedOffset") == "0" &&
                new FileInfo(Path.Combine(root, "inbox", "empty.bin")).Length == 0,
                "zero-byte upload completion");

            var duplicateNameData = new byte[] { 2, 4, 6 };
            var duplicateNameCreated = await CreateAsync(client, restarted, bearer, RequestId(), multiName,
                duplicateNameData.Length, Sha256(duplicateNameData), token);
            var duplicateNameId = Field(duplicateNameCreated.Body, "uploadId")!;
            await PutChunkAsync(client, restarted, bearer, duplicateNameId, 0, duplicateNameData, 0,
                duplicateNameData.Length, token);
            var duplicateNameDone = await SendAsync(client, Authorized(HttpMethod.Post,
                new Uri(restarted, $"/v1/uploads/{duplicateNameId}/complete"), bearer), token);
            Require(duplicateNameDone.Status == HttpStatusCode.OK && Field(duplicateNameDone.Body, "fileName") == "multi (1).bin" &&
                File.ReadAllBytes(Path.Combine(root, "inbox", "multi (1).bin")).AsSpan().SequenceEqual(duplicateNameData),
                "duplicate filename is preserved with a unique destination");

            var cancelCreated = await CreateAsync(client, restarted, bearer, RequestId(), "cancel.bin", 10,
                Sha256(new byte[10]), token);
            var cancelId = Field(cancelCreated.Body, "uploadId")!;
            var cancelled = await SendAsync(client, Authorized(HttpMethod.Delete,
                new Uri(restarted, $"/v1/uploads/{cancelId}"), bearer), token);
            Require(cancelled.Status == HttpStatusCode.OK && Field(cancelled.Body, "state") == "cancelled",
                "upload cancel");
            Require(!File.Exists(Path.Combine(root, "uploads", cancelId, "data.part")),
                "upload cancel removes partial data");
            var cancelAgain = await SendAsync(client, Authorized(HttpMethod.Delete,
                new Uri(restarted, $"/v1/uploads/{cancelId}"), bearer), token);
            Require(cancelAgain.Status == HttpStatusCode.OK && Field(cancelAgain.Body, "state") == "cancelled",
                "upload cancel idempotent");
            var cancelCompleted = await SendAsync(client, Authorized(HttpMethod.Delete,
                new Uri(restarted, $"/v1/uploads/{multiId}"), bearer), token);
            Require(cancelCompleted.Status == HttpStatusCode.Conflict && Code(cancelCompleted.Body) == "upload_completed",
                "upload cancel completed rejected");

            var good = new byte[500];
            var bad = new byte[500];
            new Random(9).NextBytes(good);
            new Random(10).NextBytes(bad);
            var integrityCreated = await CreateAsync(client, restarted, bearer, RequestId(), "integrity.bin", good.Length,
                Sha256(good), token);
            var integrityId = Field(integrityCreated.Body, "uploadId")!;
            await PutChunkAsync(client, restarted, bearer, integrityId, 0, bad, 0, bad.Length, token);
            var integrity = await SendAsync(client, Authorized(HttpMethod.Post,
                new Uri(restarted, $"/v1/uploads/{integrityId}/complete"), bearer), token);
            Require(integrity.Status == HttpStatusCode.UnprocessableEntity &&
                Code(integrity.Body) == "integrity_check_failed", "upload integrity mismatch");
            var failed = await SendAsync(client, Authorized(HttpMethod.Get,
                new Uri(restarted, $"/v1/uploads/{integrityId}"), bearer), token);
            Require(Field(failed.Body, "state") == "failed", "upload integrity marks failed");
            Require(!File.Exists(Path.Combine(root, "uploads", integrityId, "data.part")),
                "integrity failure removes untrusted data");
        }

        await using (var recoveredHost = ProbeHost.Build(IPAddress.Loopback, 0, certificate, null, bearer, root))
        {
            await recoveredHost.StartAsync(token);
            var recoveredOrigin = new Uri(recoveredHost.Urls.Single());
            var completedAgain = await SendAsync(client, Authorized(HttpMethod.Get,
                new Uri(recoveredOrigin, $"/v1/uploads/{multiId}"), bearer), token);
            Require(completedAgain.Status == HttpStatusCode.OK &&
                Field(completedAgain.Body, "state") == "completed" &&
                Field(completedAgain.Body, "fileName") == multiName,
                "completed upload survives restart");
        }
    }
    finally
    {
        try
        {
            Directory.Delete(root, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}

static async Task RequireRejectedAsync(HttpClient client, Uri origin, string bearer, string fileName, long size,
    string sha256, CancellationToken token)
{
    var invalid = await SendAsync(client, Authorized(HttpMethod.Post, new Uri(origin, "/v1/uploads"), bearer,
        JsonBody(new { requestId = RequestId(), fileName, size, sha256 })), token);
    Require(invalid.Status == HttpStatusCode.BadRequest &&
        Code(invalid.Body) is "invalid_filename" or "invalid_size" or "invalid_sha256", "upload invalid metadata");
}

static Task<(HttpStatusCode Status, string Body)> CreateAsync(HttpClient client, Uri origin, string bearer,
    string requestId, string fileName, long size, string sha256, CancellationToken token) =>
    SendAsync(client, Authorized(HttpMethod.Post, new Uri(origin, "/v1/uploads"), bearer,
        JsonBody(new { requestId, fileName, size, sha256 })), token);

static async Task RunAsymmetricAuthAndTicketTestsAsync(CancellationToken token)
{
    var root = Directory.CreateTempSubdirectory("hcl-asym-").FullName;
    try
    {
        var stateDir = Path.Combine(root, "state");
        var clock = new ShiftedClock();
        using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir, clock);
        var devices = new DeviceStore(stateDir, clock);
        var pairRequests = new PairRequestStore(clock);
        pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
        var control = new ControlChannelHub();
        using var shares = new ShareStore();
        var pairing = new PairingSession(clock);
        pairing.ResetPairedForMultiDevice();
        var sessions = new DeviceSessionAuth(clock);

        await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
        {
            Identity = identity,
            DeviceName = "非对称鉴权电脑",
            Devices = devices,
            PairRequests = pairRequests,
            Control = control,
            Shares = shares,
            StorageRoot = root,
            Pairing = pairing,
            Sessions = sessions
        });
        await app.StartAsync(token);
        var origin = new Uri(app.Urls.Single());
        using var client = new HttpClient(CreateHandler(identity.Authority));
        using var invoker = new HttpMessageInvoker(CreateHandler(identity.Authority));

        // 1. Invalid public key (e.g. RSA or garbage) is rejected on pair request.
        var badNp = RandomNumberGenerator.GetBytes(32);
        var badCreate = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair/requests"))
        {
            Content = JsonBody(new
            {
                clientName = "坏公钥手机",
                platform = "harmonyos",
                clientInstanceId = "asym-bad",
                commit = Sha256(badNp),
                clientPublicKey = "not-a-valid-spki"
            })
        }, token);
        Require(badCreate.Status == HttpStatusCode.BadRequest && Code(badCreate.Body) == "invalid_public_key",
            "B-S1: malformed clientPublicKey rejected");

        // 2. SAS Commit-Reveal pairing with P-256 public key never returns a plaintext credential over the network.
        using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var phoneSpkiBase64 = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());
        var np = RandomNumberGenerator.GetBytes(32);
        var npHex = Convert.ToHexString(np).ToLowerInvariant();
        var created = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair/requests"))
        {
            Content = JsonBody(new
            {
                clientName = "公钥手机",
                platform = "harmonyos",
                clientInstanceId = "asym-inst-1",
                commit = Sha256(np),
                clientPublicKey = phoneSpkiBase64
            })
        }, token);
        Require(created.Status == HttpStatusCode.Created, "B-S1: asymmetric pair request created");
        var reqId = Field(created.Body, "requestId")!;
        var nsHex = Field(created.Body, "ns")!;
        var pollToken = Field(created.Body, "pollToken")!;

        var revealMsg = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{reqId}/reveal"))
        {
            Content = JsonBody(new { np = npHex })
        };
        revealMsg.Headers.Add("X-Pair-Token", pollToken);
        var revealed = await SendAsync(client, revealMsg, token);
        Require(revealed.Status == HttpStatusCode.OK, "B-S1: asymmetric reveal accepted");

        var expectedSas = PairRequestStore.ComputeSasCode(identity.CaDerBase64, identity.ServerPublicKeyPin,
            "asym-inst-1", phoneSpkiBase64, Convert.FromHexString(nsHex), np);
        Require(pairRequests.GetPending().Single(p => p.RequestId == reqId).VerificationCode == expectedSas,
            "B-S1: SAS code binds clientPublicKey");
        Require(pairRequests.Approve(reqId), "B-S1: approve asymmetric pair request");

        var pollMsg = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/v1/pair/requests/{reqId}"));
        pollMsg.Headers.Add("X-Pair-Token", pollToken);
        var polled = await SendAsync(client, pollMsg, token);
        var deviceId = Field(polled.Body, "deviceId")!;
        Require(polled.Status == HttpStatusCode.OK && Field(polled.Body, "status") == "approved" &&
            !string.IsNullOrEmpty(deviceId) && Field(polled.Body, "credential") is null,
            "B-S1: approved asymmetric poll response emits null credential");

        var ackMsg = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{reqId}/ack"));
        ackMsg.Headers.Add("X-Pair-Token", pollToken);
        Require((await SendAsync(client, ackMsg, token)).Status == HttpStatusCode.OK, "B-S1: ack asymmetric pair");

        // 3. Challenge-response exchange: verify server pinned signature (B-S3) and client P-256 signature (B-S1).
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var clientNonceHex = Convert.ToHexString(clientNonce).ToLowerInvariant();
        var chalResp = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
        {
            Content = JsonBody(new { deviceId, clientNonce = clientNonceHex })
        }, token);
        Require(chalResp.Status == HttpStatusCode.OK, "B-S1: challenge issued");
        var challengeId = Field(chalResp.Body, "challengeId")!;
        var serverNonceBytes = Convert.FromHexString(Field(chalResp.Body, "serverNonce")!);
        var serverPubSpki = Convert.FromBase64String(Field(chalResp.Body, "serverPublicKey")!);
        var serverSig = Convert.FromBase64String(Field(chalResp.Body, "serverSignature")!);
        Require(Convert.ToBase64String(SHA256.HashData(serverPubSpki)) == identity.ServerPublicKeyPin,
            "B-S3: challenge serverPublicKey matches pinned SPKI SHA-256");
        using (var serverVerifyKey = ECDsa.Create())
        {
            serverVerifyKey.ImportSubjectPublicKeyInfo(serverPubSpki, out _);
            var srvTranscript = DeviceSessionAuth.BuildServerChallengeTranscript(deviceId, clientNonce, serverNonceBytes);
            Require(serverVerifyKey.VerifyData(srvTranscript, serverSig, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence), "B-S3: challenge serverSignature verified");
        }

        // Wrong private key signature consumes the single-use challenge and returns 401.
        using (var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var cliTranscript = DeviceSessionAuth.BuildClientChallengeTranscript(deviceId, clientNonce,
                serverNonceBytes, Convert.FromBase64String(identity.ServerPublicKeyPin));
            var badSig = Convert.ToBase64String(wrongKey.SignData(cliTranscript, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));
            var badSess = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
            {
                Content = JsonBody(new { challengeId, deviceId, signature = badSig })
            }, token);
            Require(badSess.Status == HttpStatusCode.Unauthorized, "B-S1: wrong private key signature rejected");

            // Replaying the consumed challenge with the real key must also fail (single-use challenge -> 409 challenge_expired).
            var realSigOnConsumed = Convert.ToBase64String(phoneKey.SignData(cliTranscript, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));
            var replaySess = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
            {
                Content = JsonBody(new { challengeId, deviceId, signature = realSigOnConsumed })
            }, token);
            Require(replaySess.Status == HttpStatusCode.Conflict && Code(replaySess.Body) == "challenge_expired",
                "B-S1: consumed challenge cannot be replayed");
        }

        // Fresh challenge signed with the real device key mints sessionToken + single-use wsTicket.
        var chal2 = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
        {
            Content = JsonBody(new { deviceId, clientNonce = clientNonceHex })
        }, token);
        var challengeId2 = Field(chal2.Body, "challengeId")!;
        var serverNonce2 = Convert.FromHexString(Field(chal2.Body, "serverNonce")!);
        var realTranscript = DeviceSessionAuth.BuildClientChallengeTranscript(deviceId, clientNonce,
            serverNonce2, Convert.FromBase64String(identity.ServerPublicKeyPin));
        var realSig = Convert.ToBase64String(phoneKey.SignData(realTranscript, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));
        var sessResp = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
        {
            Content = JsonBody(new { challengeId = challengeId2, deviceId, signature = realSig })
        }, token);
        Require(sessResp.Status == HttpStatusCode.OK, "B-S1: valid device signature mints session");
        var sessionToken = Field(sessResp.Body, "sessionToken")!;
        var wsTicket = Field(sessResp.Body, "wsTicket")!;

        // Replaying the same valid signature + challengeId a second time is rejected as 409 challenge_expired.
        var replayValid = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
        {
            Content = JsonBody(new { challengeId = challengeId2, deviceId, signature = realSig })
        }, token);
        Require(replayValid.Status == HttpStatusCode.Conflict && Code(replayValid.Body) == "challenge_expired",
            "B-S1: challenge replay after success rejected");

        // Short-lived sessionToken authenticates /v1/devices/self.
        var selfResp = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/devices/self"), sessionToken), token);
        Require(selfResp.Status == HttpStatusCode.OK && Field(selfResp.Body, "deviceId") == deviceId,
            "B-S1: short-lived sessionToken authenticates /v1/devices/self");

        // 4. Control WebSocket: ?token= query string MUST be rejected (3A-S6), ?ticket= succeeds once with serverProof (B-S3) and fails on replay.
        using (var legacyTokenQueryWs = new ClientWebSocket())
        {
            var forbiddenPassed = false;
            try
            {
                await legacyTokenQueryWs.ConnectAsync(new UriBuilder(origin)
                {
                    Scheme = "wss",
                    Path = "/v1/control",
                    Query = "token=" + Uri.EscapeDataString(sessionToken)
                }.Uri, invoker, token);
                forbiddenPassed = true;
            }
            catch (WebSocketException)
            {
            }
            Require(!forbiddenPassed, "3A-S6: /v1/control?token= query parameter is rejected");
        }

        var ticketUri = new UriBuilder(origin)
        {
            Scheme = "wss",
            Path = "/v1/control",
            Query = "ticket=" + Uri.EscapeDataString(wsTicket)
        }.Uri;
        using (var ticketWs = new ClientWebSocket())
        {
            await ticketWs.ConnectAsync(ticketUri, invoker, token);
            using var bufferOwner = System.Buffers.MemoryPool<byte>.Shared.Rent(4096);
            var recv = await ticketWs.ReceiveAsync(bufferOwner.Memory, token);
            using var helloDoc = JsonDocument.Parse(bufferOwner.Memory[..recv.Count]);
            var helloRoot = helloDoc.RootElement;
            var helloPubKey = Convert.FromBase64String(helloRoot.GetProperty("serverPublicKey").GetString()!);
            var helloProof = Convert.FromBase64String(helloRoot.GetProperty("serverProof").GetString()!);
            Require(Convert.ToBase64String(SHA256.HashData(helloPubKey)) == identity.ServerPublicKeyPin,
                "B-S3: WS hello serverPublicKey matches pinned SPKI");
            using var wsVerifyKey = ECDsa.Create();
            wsVerifyKey.ImportSubjectPublicKeyInfo(helloPubKey, out _);
            var wsTranscript = DeviceSessionAuth.BuildWsHelloTranscript(deviceId, clientNonce, serverNonce2);
            Require(wsVerifyKey.VerifyData(wsTranscript, helloProof, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence), "B-S3: WS hello serverProof verified");
            await ticketWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
        }

        // Reusing the single-use wsTicket a second time MUST fail with 401.
        using (var replayWs = new ClientWebSocket())
        {
            var replayed = false;
            try
            {
                await replayWs.ConnectAsync(ticketUri, invoker, token);
                replayed = true;
            }
            catch (WebSocketException)
            {
            }
            Require(!replayed, "3A-S6: single-use wsTicket cannot be replayed");
        }

        // 5. Persistence across DeviceStore reload & immediate revocation of active sessions.
        using (var reloaded = new DeviceStore(stateDir, clock))
        {
            Require(reloaded.VerifyDeviceSignature(deviceId, realTranscript, Convert.FromBase64String(realSig)),
                "B-S1: device public key persisted and reloaded from DPAPI store");
        }

        Require(devices.Revoke(deviceId), "B-S1: revoke asymmetric device");
        var revokedSelf = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/devices/self"), sessionToken), token);
        Require(revokedSelf.Status == HttpStatusCode.Unauthorized, "B-S1: revoking device immediately invalidates active sessionToken");

        await app.StopAsync(token);
        devices.Dispose();
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}

static async Task RunBatch5SecurityBoundaryTestsAsync(CancellationToken token)
{
    Require(LanDiscoveryService.DiscoveredWindow == TimeSpan.FromSeconds(30),
        "3A-N3: discovery window unified to 30 seconds");
    Require(LanDiscoveryService.MaxDiscoveredEntries == 32 && LanDiscoveryService.MaxEntriesPerSourceIp == 4,
        "3A-S5: discovery cache bounds configured");

    // B-S6: verify creating & disposing server identities does not leak key container files in Crypto\Keys.
    if (OperatingSystem.IsWindows())
    {
        var keysDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Crypto", "Keys");
        var beforeKeys = Directory.Exists(keysDir)
            ? Directory.GetFiles(keysDir).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tempState = Directory.CreateTempSubdirectory("hcl-keyleak-").FullName;
        try
        {
            var leakClock = new ShiftedClock();
            for (var i = 0; i < 3; i++)
            {
                using var tempIdentity = ProbeIdentity.CreateForPairing(IPAddress.Loopback);
                _ = tempIdentity.ServerCertificate;
            }

            using (var persistentIdentity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, tempState, leakClock))
            {
                _ = persistentIdentity.GetCurrentServerCertificate();
                leakClock.Advance(TimeSpan.FromHours(12));
                _ = persistentIdentity.GetCurrentServerCertificate();
                leakClock.Advance(TimeSpan.FromHours(12));
                _ = persistentIdentity.GetCurrentServerCertificate();
            }
        }
        finally
        {
            Directory.Delete(tempState, recursive: true);
        }

        var afterKeys = Directory.Exists(keysDir)
            ? Directory.GetFiles(keysDir).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        afterKeys.ExceptWith(beforeKeys);
        Require(afterKeys.Count == 0, $"B-S6: zero leaked key containers in Crypto\\Keys (leaked {afterKeys.Count})");
    }

    var root = Directory.CreateTempSubdirectory("hcl-batch5-").FullName;
    try
    {
        var stateDir = Path.Combine(root, "state");
        var clock = new ShiftedClock();
        using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir, clock);
        var devices = new DeviceStore(stateDir, clock);
        var pairRequests = new PairRequestStore(clock);
        pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
        var control = new ControlChannelHub();
        using var shares = new ShareStore();
        var pairing = new PairingSession(clock) { RequireOperatorApproval = true };
        pairing.ResetPairedForMultiDevice();
        var sessions = new DeviceSessionAuth(clock);

        await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
        {
            Identity = identity,
            DeviceName = "批次5安全测试电脑",
            Devices = devices,
            PairRequests = pairRequests,
            Control = control,
            Shares = shares,
            StorageRoot = root,
            Pairing = pairing,
            Sessions = sessions
        });
        await app.StartAsync(token);
        var origin = new Uri(app.Urls.Single());

        // B-S5: TLS 1.2 handshake MUST be rejected; TLS 1.3 succeeds.
        using (var tls12Handler = CreateHandler(identity.Authority))
        {
            tls12Handler.SslOptions.EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12;
            using var tls12Client = new HttpClient(tls12Handler);
            await RejectTlsAsync(() => tls12Client.GetStringAsync(new Uri(origin, "/v1/health"), token),
                "B-S5: TLS 1.2 must be rejected when server enforces TLS 1.3");
        }

        using var client = new HttpClient(CreateHandler(identity.Authority));
        var health = await client.GetStringAsync(new Uri(origin, "/v1/health"), token);
        Require(Field(health, "status") == "ok", "B-S5: TLS 1.3 health check succeeds");

        // B-S2: QR redemption with RequireOperatorApproval=true returns 202 pending and does NOT record device until approved.
        var qrJson = pairing.Issue(origin.ToString().TrimEnd('/'), identity.CaDerBase64, identity.ServerPublicKeyPin)!;
        var qrToken = Field(qrJson, "token")!;
        using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var phoneSpki = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());
        var redeemResp = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair"))
        {
            Content = JsonBody(new
            {
                token = qrToken,
                clientName = "扫码待确认手机",
                clientInstanceId = "qr-approval-1",
                clientPublicKey = phoneSpki
            })
        }, token);
        Require(redeemResp.Status == HttpStatusCode.Accepted && Field(redeemResp.Body, "status") == "pending",
            "B-S2: QR redemption returns 202 pending when RequireOperatorApproval is enabled");
        Require(devices.GetDevices().Count == 0,
            "B-S2: unapproved QR scan must not enter durable DeviceStore");

        var redemptionId = Field(redeemResp.Body, "redemptionId")!;
        var rPollToken = Field(redeemResp.Body, "pollToken")!;
        var pendingApproval = pairing.GetPendingApproval();
        Require(pendingApproval is not null && pendingApproval.RedemptionId == redemptionId &&
            pendingApproval.ClientName == "扫码待确认手机", "B-S2: host exposes pending QR approval info");

        // Wrong poll token gets 403.
        var wrongPollMsg = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/v1/pair/redemptions/{redemptionId}"));
        wrongPollMsg.Headers.Add("X-Pair-Token", "wrong-token");
        Require((await SendAsync(client, wrongPollMsg, token)).Status == HttpStatusCode.Forbidden,
            "B-S2: QR redemption poll rejects wrong X-Pair-Token");

        // Operator approves -> recorded in DeviceStore -> phone poll observes "approved".
        var approved = pairing.ApprovePending(redemptionId);
        Require(approved is not null, "B-S2: operator approves pending QR scan");
        Require(devices.RecordDevice(approved!.Value.DeviceId, approved.Value.Credential, approved.Value.ClientName,
            "harmonyos", approved.Value.RemoteIp, approved.Value.ClientInstanceId, approved.Value.ClientPublicKey),
            "B-S2: approved QR device recorded in DeviceStore");
        pairing.ResetPairedForMultiDevice();

        var okPollMsg = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/v1/pair/redemptions/{redemptionId}"));
        okPollMsg.Headers.Add("X-Pair-Token", rPollToken);
        var okPoll = await SendAsync(client, okPollMsg, token);
        Require(okPoll.Status == HttpStatusCode.OK && Field(okPoll.Body, "status") == "approved" &&
            Field(okPoll.Body, "credential") is null, "B-S2: approved asymmetric QR poll returns approved without plaintext credential");

        // Operator rejection path.
        using var strangerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var strangerSpki = Convert.ToBase64String(strangerKey.ExportSubjectPublicKeyInfo());
        var qrJson2 = pairing.Issue(origin.ToString().TrimEnd('/'), identity.CaDerBase64, identity.ServerPublicKeyPin)!;
        var redeem2 = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair"))
        {
            Content = JsonBody(new { token = Field(qrJson2, "token")!, clientName = "陌生偷拍手机", clientPublicKey = strangerSpki })
        }, token);
        var redId2 = Field(redeem2.Body, "redemptionId")!;
        var pollTok2 = Field(redeem2.Body, "pollToken")!;
        Require(pairing.RejectPending(redId2), "B-S2: operator rejects unknown QR scan");
        var rejPollMsg = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/v1/pair/redemptions/{redId2}"));
        rejPollMsg.Headers.Add("X-Pair-Token", pollTok2);
        var rejPoll = await SendAsync(client, rejPollMsg, token);
        Require(rejPoll.Status == HttpStatusCode.OK && Field(rejPoll.Body, "status") == "rejected" &&
            devices.GetDevices().Count == 1, "B-S2: rejected QR scan stays out of DeviceStore");

        // B-S8: upload file via asymmetric session and verify Windows NTFS :Zone.Identifier ADS is written on inbox file.
        var cNonce = RandomNumberGenerator.GetBytes(32);
        var chal = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
        {
            Content = JsonBody(new { deviceId = approved.Value.DeviceId, clientNonce = Convert.ToHexString(cNonce).ToLowerInvariant() })
        }, token);
        var sNonce = Convert.FromHexString(Field(chal.Body, "serverNonce")!);
        var cliTrans = DeviceSessionAuth.BuildClientChallengeTranscript(approved.Value.DeviceId, cNonce, sNonce,
            Convert.FromBase64String(identity.ServerPublicKeyPin));
        var sig = Convert.ToBase64String(phoneKey.SignData(cliTrans, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        var sess = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
        {
            Content = JsonBody(new { challengeId = Field(chal.Body, "challengeId")!, deviceId = approved.Value.DeviceId, signature = sig })
        }, token);
        var bearer = Field(sess.Body, "sessionToken")!;

        var payloadBytes = "motw-test-payload"u8.ToArray();
        var createUp = await SendAsync(client, Authorized(HttpMethod.Post, new Uri(origin, "/v1/uploads"), bearer,
            JsonBody(new { requestId = RequestId(), fileName = "motw.txt", size = payloadBytes.Length, sha256 = Sha256(payloadBytes) })), token);
        Require(createUp.Status == HttpStatusCode.Created, "B-S8: upload created");
        var upId = Field(createUp.Body, "uploadId")!;
        var putUp = await PutChunkAsync(client, origin, bearer, upId, 0, payloadBytes, 0, payloadBytes.Length, token);
        Require(putUp.Status == HttpStatusCode.OK, "B-S8: chunk uploaded");
        var doneUp = await SendAsync(client, Authorized(HttpMethod.Post, new Uri(origin, $"/v1/uploads/{upId}/complete"), bearer), token);
        Require(doneUp.Status == HttpStatusCode.OK, "B-S8: upload completed");

        if (OperatingSystem.IsWindows())
        {
            var adsPath = Path.Combine(root, "inbox", "motw.txt") + ":Zone.Identifier";
            Require(File.Exists(Path.Combine(root, "inbox", "motw.txt")), "B-S8: inbox file exists");
            var adsText = await File.ReadAllTextAsync(adsPath, token);
            Require(adsText.Contains("ZoneId=3", StringComparison.Ordinal), "B-S8: Mark-of-the-Web ZoneId=3 present on inbox file");
        }

        await app.StopAsync(token);
        devices.Dispose();
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}

static async Task RunBatch6TransferIoAndRecoveryTestsAsync(CancellationToken token)
{
    // 1. B-S7: Slow upload body read runs outside UploadStore._gate so status/cancel return immediately.
    var s7Root = Path.Combine(Path.GetTempPath(), $"hcl-b6-s7-{Guid.NewGuid():N}");
    Directory.CreateDirectory(s7Root);
    try
    {
        using var store = new UploadStore(s7Root);
        var chunk = RandomNumberGenerator.GetBytes(16 * 1024);
        var (created, _) = await store.CreateAsync(RequestId(), "slow.bin", chunk.Length, Sha256(chunk), token);
        using var slowStream = new BlockingChunkStream(chunk);
        var putTask = store.PutChunkAsync(created.UploadId, 0, chunk.Length, slowStream, token);
        await slowStream.EnteredRead.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var midStatus = await store.GetAsync(created.UploadId, token);
        var cancelStatus = await store.CancelAsync(created.UploadId, token);
        sw.Stop();
        Require(midStatus.State == "receiving" && cancelStatus.State == "cancelled", "B-S7: Get and Cancel succeed while slow chunk is mid-read");
        Require(sw.Elapsed < TimeSpan.FromMilliseconds(500), $"B-S7: metadata operations must not block on slow body read ({sw.ElapsedMilliseconds}ms)");

        slowStream.ReleaseRead();
        UploadException? conflict = null;
        try
        {
            await putTask;
        }
        catch (UploadException ex)
        {
            conflict = ex;
        }

        Require(conflict is { StatusCode: 409, Code: "upload_state_conflict" }, "B-S7: cancelled upload rejects in-flight PutChunkAsync after body read");
    }
    finally
    {
        Directory.Delete(s7Root, recursive: true);
    }

    // 2. B-C8: MapIoException returns 507 ONLY for actual disk-full HResults, and 500 for other IOExceptions.
    var c8Root = Path.Combine(Path.GetTempPath(), $"hcl-b6-c8-{Guid.NewGuid():N}");
    Directory.CreateDirectory(c8Root);
    try
    {
        IOException? nextFault = null;
        using var store = new UploadStore(c8Root, writeFaultInjector: _ => nextFault);
        var payload = RandomNumberGenerator.GetBytes(4096);
        var (created, _) = await store.CreateAsync(RequestId(), "io.bin", payload.Length, Sha256(payload), token);

        nextFault = new IOException("Disk full", unchecked((int)0x80070070));
        UploadException? diskFullErr = null;
        try
        {
            await store.PutChunkAsync(created.UploadId, 0, payload.Length, new MemoryStream(payload), token);
        }
        catch (UploadException ex)
        {
            diskFullErr = ex;
        }
        Require(diskFullErr is { StatusCode: 507, Code: "insufficient_storage" }, "B-C8: disk-full HResult 0x70 maps to 507");

        nextFault = new IOException("Sharing violation", unchecked((int)0x80070020));
        UploadException? genericIoErr = null;
        try
        {
            await store.PutChunkAsync(created.UploadId, 0, payload.Length, new MemoryStream(payload), token);
        }
        catch (UploadException ex)
        {
            genericIoErr = ex;
        }
        Require(genericIoErr is { StatusCode: 500, Code: "storage_write_failed" }, "B-C8: non-disk-full IOException maps to 500");
    }
    finally
    {
        Directory.Delete(c8Root, recursive: true);
    }

    // 3. B-C1: Deterministic crash/power-loss fault injection across data flush, meta.tmp rename, and inbox move.
    var c1Root = Path.Combine(Path.GetTempPath(), $"hcl-b6-c1-{Guid.NewGuid():N}");
    Directory.CreateDirectory(c1Root);
    try
    {
        var twoChunks = RandomNumberGenerator.GetBytes(2 * UploadStore.ChunkUnit);
        var sha = Sha256(twoChunks);
        var reqId = RequestId();
        string uploadId;

        // Fault point A: crash right after chunk 2 data flush, before meta.json update.
        var crashOnChunk2DataFlush = false;
        using (var store1 = new UploadStore(c1Root, faultHook: point =>
        {
            if (crashOnChunk2DataFlush && point == "after_data_flush_before_meta")
            {
                throw new InvalidOperationException("simulated_power_cut_after_data_flush");
            }
        }))
        {
            var (created, _) = await store1.CreateAsync(reqId, "powercut.bin", twoChunks.Length, sha, token);
            uploadId = created.UploadId;
            await store1.PutChunkAsync(uploadId, 0, UploadStore.ChunkUnit,
                new MemoryStream(twoChunks, 0, UploadStore.ChunkUnit, writable: false), token);

            crashOnChunk2DataFlush = true;
            var crashed = false;
            try
            {
                await store1.PutChunkAsync(uploadId, UploadStore.ChunkUnit, UploadStore.ChunkUnit,
                    new MemoryStream(twoChunks, UploadStore.ChunkUnit, UploadStore.ChunkUnit, writable: false), token);
            }
            catch (InvalidOperationException)
            {
                crashed = true;
            }
            Require(crashed, "B-C1: fault point after_data_flush_before_meta triggered");
        }

        // Fault point B: restart recovers offset = 1 MiB (truncating uncommitted tail), then crash after writing meta.json.tmp.
        var crashOnMetaTmp = false;
        using (var store2 = new UploadStore(c1Root, faultHook: point =>
        {
            if (crashOnMetaTmp && point == "after_meta_tmp_before_move")
            {
                throw new InvalidOperationException("simulated_power_cut_after_meta_tmp");
            }
        }))
        {
            var statusAfterA = await store2.GetAsync(uploadId, token);
            Require(statusAfterA.State == "receiving" && statusAfterA.CommittedOffset == UploadStore.ChunkUnit,
                "B-C1: uncommitted tail truncated back to chunk 1 offset");

            crashOnMetaTmp = true;
            var crashed = false;
            try
            {
                await store2.PutChunkAsync(uploadId, UploadStore.ChunkUnit, UploadStore.ChunkUnit,
                    new MemoryStream(twoChunks, UploadStore.ChunkUnit, UploadStore.ChunkUnit, writable: false), token);
            }
            catch (InvalidOperationException)
            {
                crashed = true;
            }
            Require(crashed, "B-C1: fault point after_meta_tmp_before_move triggered");
            Require(File.Exists(Path.Combine(c1Root, "uploads", uploadId, "meta.json.tmp")),
                "B-C1: leftover meta.json.tmp exists before recovery");
        }

        // Fault point C: restart cleans meta.json.tmp, re-uploads chunk 2, then crashes in CompleteAsync after moving to inbox/.
        using (var store3 = new UploadStore(c1Root, faultHook: point =>
        {
            if (point == "after_inbox_move_before_complete_persist")
            {
                throw new InvalidOperationException("simulated_power_cut_after_inbox_move");
            }
        }))
        {
            Require(!File.Exists(Path.Combine(c1Root, "uploads", uploadId, "meta.json.tmp")),
                "B-C1: startup recovery removes leftover meta.json.tmp");
            var statusAfterB = await store3.GetAsync(uploadId, token);
            Require(statusAfterB.CommittedOffset == UploadStore.ChunkUnit, "B-C1: previous meta.json remained intact");

            await store3.PutChunkAsync(uploadId, UploadStore.ChunkUnit, UploadStore.ChunkUnit,
                new MemoryStream(twoChunks, UploadStore.ChunkUnit, UploadStore.ChunkUnit, writable: false), token);

            var crashed = false;
            try
            {
                await store3.CompleteAsync(uploadId, token);
            }
            catch (InvalidOperationException)
            {
                crashed = true;
            }
            Require(crashed, "B-C1: fault point after_inbox_move_before_complete_persist triggered");
        }

        // Final restart verifies inbox/powercut.bin SHA-256 and marks upload completed.
        using (var store4 = new UploadStore(c1Root))
        {
            var finalStatus = await store4.GetAsync(uploadId, token);
            Require(finalStatus.State == "completed" && finalStatus.FileName == "powercut.bin",
                "B-C1: recovery after inbox move marks upload completed once SHA-256 matches");
            Require(File.ReadAllBytes(Path.Combine(c1Root, "inbox", "powercut.bin")).AsSpan().SequenceEqual(twoChunks),
                "B-C1: inbox file bytes match");
        }
    }
    finally
    {
        Directory.Delete(c1Root, recursive: true);
    }

    // 4. B-C4 + B-C5: Corrupted/orphan upload directories are purged; mismatched inbox SHA-256 is NEVER marked completed.
    var c4Root = Path.Combine(Path.GetTempPath(), $"hcl-b6-c4c5-{Guid.NewGuid():N}");
    Directory.CreateDirectory(c4Root);
    try
    {
        var uploadsDir = Path.Combine(c4Root, "uploads");
        var inboxDir = Path.Combine(c4Root, "inbox");
        Directory.CreateDirectory(uploadsDir);
        Directory.CreateDirectory(inboxDir);

        var corruptId = RequestId();
        var corruptDir = Path.Combine(uploadsDir, corruptId);
        Directory.CreateDirectory(corruptDir);
        await File.WriteAllTextAsync(Path.Combine(corruptDir, "meta.json"), "{corrupted-json", token);
        await File.WriteAllBytesAsync(Path.Combine(corruptDir, "data.part"), new byte[8192], token);

        var badNameDir = Path.Combine(uploadsDir, "not-a-valid-id");
        Directory.CreateDirectory(badNameDir);
        await File.WriteAllBytesAsync(Path.Combine(badNameDir, "orphan.bin"), new byte[4096], token);

        var mismatchId = RequestId();
        var mismatchDir = Path.Combine(uploadsDir, mismatchId);
        Directory.CreateDirectory(mismatchDir);
        var expectedBytes = "expected-original-content"u8.ToArray();
        var wrongSameLenBytes = "tampered-different-conten"u8.ToArray();
        Require(expectedBytes.Length == wrongSameLenBytes.Length, "B-C5: test fixture same length");
        await File.WriteAllBytesAsync(Path.Combine(inboxDir, "collision.bin"), wrongSameLenBytes, token);
        var fakeMeta = JsonSerializer.Serialize(new
        {
            uploadId = mismatchId,
            requestId = RequestId(),
            fileName = "collision.bin",
            finalName = "collision.bin",
            size = expectedBytes.Length,
            sha256 = Sha256(expectedBytes),
            chunkSize = UploadStore.ChunkUnit,
            state = "receiving",
            committedOffset = expectedBytes.Length
        });
        await File.WriteAllTextAsync(Path.Combine(mismatchDir, "meta.json"), fakeMeta, token);

        using var store = new UploadStore(c4Root);
        Require(!Directory.Exists(corruptDir) && !Directory.Exists(badNameDir),
            "B-C4: corrupted meta.json and invalid-ID orphan directories are purged on startup");
        var mismatchStatus = await store.GetAsync(mismatchId, token);
        Require(mismatchStatus.State == "failed",
            "B-C5: inbox file with same name and length but wrong SHA-256 must NOT recover as completed");
    }
    finally
    {
        Directory.Delete(c4Root, recursive: true);
    }

    // 5. B-P6 + B-P2: Batched commit interval (commitIntervalChunks = 4) with streaming IncrementalHash verification.
    var p6Root = Path.Combine(Path.GetTempPath(), $"hcl-b6-p6-{Guid.NewGuid():N}");
    Directory.CreateDirectory(p6Root);
    try
    {
        var fiveChunks = RandomNumberGenerator.GetBytes(5 * UploadStore.ChunkUnit);
        using var store = new UploadStore(p6Root, commitIntervalChunks: 4);
        var (created, _) = await store.CreateAsync(RequestId(), "batched.bin", fiveChunks.Length, Sha256(fiveChunks), token);
        var metaPath = Path.Combine(p6Root, "uploads", created.UploadId, "meta.json");

        for (var i = 0; i < 3; i++)
        {
            var off = i * UploadStore.ChunkUnit;
            await store.PutChunkAsync(created.UploadId, off, UploadStore.ChunkUnit,
                new MemoryStream(fiveChunks, off, UploadStore.ChunkUnit, writable: false), token);
        }
        var persistedBefore4 = Field(await File.ReadAllTextAsync(metaPath, token), "committedOffset");
        Require(persistedBefore4 == "0", "B-P6: meta.json is not flushed on chunks 1..3 when commitIntervalChunks=4");

        await store.PutChunkAsync(created.UploadId, 3 * UploadStore.ChunkUnit, UploadStore.ChunkUnit,
            new MemoryStream(fiveChunks, 3 * UploadStore.ChunkUnit, UploadStore.ChunkUnit, writable: false), token);
        var persistedAt4 = Field(await File.ReadAllTextAsync(metaPath, token), "committedOffset");
        Require(persistedAt4 == (4 * UploadStore.ChunkUnit).ToString(), "B-P6: meta.json flushes at 4th chunk");

        await store.PutChunkAsync(created.UploadId, 4 * UploadStore.ChunkUnit, UploadStore.ChunkUnit,
            new MemoryStream(fiveChunks, 4 * UploadStore.ChunkUnit, UploadStore.ChunkUnit, writable: false), token);
        var completed = await store.CompleteAsync(created.UploadId, token);
        Require(completed.State == "completed" && completed.FileName == "batched.bin",
            "B-P6/B-P2: batched upload completes via streaming hash");
    }
    finally
    {
        Directory.Delete(p6Root, recursive: true);
    }

    // 6. B-P7: GET /v1/offers/{id} includes chunkSha256 manifest, and 8 concurrent chunk reads succeed lock-free.
    var p7Root = Path.Combine(Path.GetTempPath(), $"hcl-b6-p7-{Guid.NewGuid():N}");
    Directory.CreateDirectory(p7Root);
    try
    {
        var shareSource = Path.Combine(p7Root, "shared-4m.bin");
        var fourChunks = RandomNumberGenerator.GetBytes(4 * ShareStore.ChunkSize);
        await File.WriteAllBytesAsync(shareSource, fourChunks, token);

        var p7State = Path.Combine(p7Root, "state");
        var p7Clock = new ShiftedClock();
        using var p7Identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, p7State, p7Clock);
        var p7Devices = new DeviceStore(p7State, p7Clock);
        var p7DeviceId = RequestId();
        using var p7Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p7Spki = Convert.ToBase64String(p7Key.ExportSubjectPublicKeyInfo());
        Require(p7Devices.RecordDevice(p7DeviceId, null, "P7-Phone", "harmonyos", "127.0.0.1", "inst-p7", p7Spki),
            "B-P7: record test device");
        using var shares = new ShareStore();
        await shares.PublishAsync(shareSource, token);
        var pairRequests = new PairRequestStore(p7Clock);
        var control = new ControlChannelHub();
        var pairing = new PairingSession(p7Clock);
        var sessions = new DeviceSessionAuth(p7Clock);
        await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
        {
            Identity = p7Identity,
            DeviceName = "PC",
            Devices = p7Devices,
            PairRequests = pairRequests,
            Control = control,
            Shares = shares,
            StorageRoot = p7Root,
            Pairing = pairing,
            Sessions = sessions
        });
        await app.StartAsync(token);
        var p7Origin = new Uri(app.Urls.Single());
        using var client = new HttpClient(CreateHandler(p7Identity.Authority));
        var p7Credential = await IssueSessionTokenAsync(client, p7Origin, p7Identity, p7DeviceId, p7Key, token);

        var listResp = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(p7Origin, "/v1/offers"), p7Credential), token);
        Require(listResp.Status == HttpStatusCode.OK, "B-P7: list offers succeeds");
        using var listDoc = JsonDocument.Parse(listResp.Body);
        var offerId = listDoc.RootElement.GetProperty("offers")[0].GetProperty("offerId").GetString()!;

        var detailResp = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(p7Origin, $"/v1/offers/{offerId}"), p7Credential), token);
        Require(detailResp.Status == HttpStatusCode.OK, "B-P7: get single offer succeeds");
        using var detailDoc = JsonDocument.Parse(detailResp.Body);
        var chunkManifest = detailDoc.RootElement.GetProperty("chunkSha256");
        Require(chunkManifest.ValueKind == JsonValueKind.Array && chunkManifest.GetArrayLength() == 4,
            "B-P7: single offer exposes 4-chunk chunkSha256 manifest");
        for (var i = 0; i < 4; i++)
        {
            var expectedChunkHash = Convert.ToHexStringLower(SHA256.HashData(
                fourChunks.AsSpan(i * ShareStore.ChunkSize, ShareStore.ChunkSize)));
            Require(chunkManifest[i].GetString() == expectedChunkHash, $"B-P7: chunk {i} manifest digest matches");
        }

        var downloadTasks = Enumerable.Range(0, 8).Select(async worker =>
        {
            var chunkIdx = worker % 4;
            var offset = chunkIdx * ShareStore.ChunkSize;
            using var req = Authorized(HttpMethod.Get, new Uri(p7Origin, $"/v1/offers/{offerId}/chunks/{offset}"), p7Credential);
            using var resp = await client.SendAsync(req, token);
            Require(resp.StatusCode == HttpStatusCode.OK, $"B-P7: concurrent reader {worker} returned 200");
            var bytes = await resp.Content.ReadAsByteArrayAsync(token);
            Require(bytes.AsSpan().SequenceEqual(fourChunks.AsSpan(offset, ShareStore.ChunkSize)),
                $"B-P7: concurrent reader {worker} payload matches");
        });
        await Task.WhenAll(downloadTasks);

        await app.StopAsync(token);
        p7Devices.Dispose();
    }
    finally
    {
        Directory.Delete(p7Root, recursive: true);
    }
}

static async Task RunP1SpikeSupportTestsAsync(CancellationToken token)
{
    using var identityA = ProbeIdentity.Create(IPAddress.Loopback);
    using var identityB = ProbeIdentity.Create(IPAddress.Loopback);
    var tracker = new ProbeConnectionTracker();
    await using var app = ProbeHost.BuildTrustMatrixProbe(IPAddress.Loopback, 0, identityA.ServerCertificate,
        identityA.ServerPublicKeyPin, tracker);
    await app.StartAsync(token);
    var origin = new Uri(app.Urls.Single());

    async Task<(long Tcp, long Http)> StatsAsync(HttpClient target)
    {
        using var document = JsonDocument.Parse(
            await target.GetStringAsync(new Uri(origin, "/v1/probe/conn-stats"), token));
        var root = document.RootElement;
        Require(root.GetProperty("status").GetString() == "ok" &&
            root.GetProperty("protocolVersion").GetInt32() == 1 &&
            root.GetProperty("serverPin").GetString() == identityA.ServerPublicKeyPin, "conn-stats schema");
        return (root.GetProperty("tcpConnections").GetInt64(), root.GetProperty("httpRequests").GetInt64());
    }

    using (var shared = new HttpClient(CreateHandler(identityA.Authority)))
    {
        var first = await StatsAsync(shared);
        var second = await StatsAsync(shared);
        var third = await StatsAsync(shared);
        Require(second.Tcp == 1 && third.Tcp == 1, "one TCP connection is reused across sequential requests");
        Require(first.Http == 1 && second.Http == 2 && third.Http == 3, "HTTP requests are counted per call");
    }

    using (var fresh = new HttpClient(CreateHandler(identityA.Authority)))
    {
        var afterFresh = await StatsAsync(fresh);
        Require(afterFresh.Tcp == 2, "a second client handler opens a new TCP connection");
    }

    using (var untrusted = new HttpClient(CreateHandler(identityB.Authority)))
    {
        await RejectTlsAsync(() => untrusted.GetStringAsync(new Uri(origin, "/v1/health"), token),
            "P1 trust matrix: client trusting a different CA is rejected");
    }

    var split = MediaFoundationH264.SplitAccessUnits(H264DecoderTests.CombinedAnnexB());
    Require(split.Count >= 2 && split.All(unit => unit.AsSpan(0, 4).SequenceEqual(new byte[] { 0, 0, 0, 1 })),
        "Annex B stream splits into self-contained access units with start codes preserved");

    if (OperatingSystem.IsWindows())
    {
        var bmpRoot = Directory.CreateTempSubdirectory("hcl-p1-bmp-").FullName;
        try
        {
            var bmpPath = Path.Combine(bmpRoot, "first-frame.bmp");
            var inspection = MediaFoundationH264.InspectAnnexBStream(H264DecoderTests.CombinedAnnexB(), 60, bmpPath);
            Require(inspection.DecodedFrameCount >= 2 && inspection.SpsCount >= 1 && inspection.PpsCount >= 1 &&
                inspection.IdrCount >= 1 && inspection.HasNonZeroLuma, "stream inspection summary");
            Require(new FileInfo(bmpPath) is { Exists: true, Length: > 54 }, "exported BMP has a header and pixels");
            await using var bmp = File.OpenRead(bmpPath);
            var header = new byte[2];
            Require(await bmp.ReadAsync(header, token) == 2 && header[0] == (byte)'B' && header[1] == (byte)'M',
                "exported BMP starts with the BM signature");
        }
        finally
        {
            Directory.Delete(bmpRoot, recursive: true);
        }
    }
    else
    {
        Console.WriteLine("SKIP: Media Foundation stream inspection requires Windows.");
    }

    await app.StopAsync(token);
}

static async Task RunP2TrustAndConnectionTestsAsync(CancellationToken token)
{
    // ---- Hardware root tier: TPM 2.0 when available, DPAPI otherwise; identity survives reload ----
    var identityRoot = Directory.CreateTempSubdirectory("hcl-p2-identity-").FullName;
    var stateDir = Path.Combine(identityRoot, "state");
    try
    {
        string serverId;
        string caDer;
        using (var hardwareIdentity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir,
                   preferHardwareRoot: true))
        {
            Require(hardwareIdentity.KeyStorageTier is ProbeIdentity.TierTpm2 or ProbeIdentity.TierDpapi,
                $"hardware root reports a persistent tier (got {hardwareIdentity.KeyStorageTier})");
            serverId = hardwareIdentity.ServerId;
            caDer = hardwareIdentity.CaDerBase64;
        }

        using (var reloaded = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir,
                   preferHardwareRoot: true))
        {
            Require(reloaded.ServerId == serverId && reloaded.CaDerBase64 == caDer,
                "hardware root identity survives reload with the same ServerId and CA");
        }

        using (var oneShot = ProbeIdentity.Create(IPAddress.Loopback))
        {
            Require(oneShot.KeyStorageTier == ProbeIdentity.TierEphemeral,
                "one-shot identity reports the ephemeral tier");
        }
    }
    finally
    {
        ProbeIdentity.TryDeletePersistentHardwareKey(stateDir);
        try
        {
            Directory.Delete(identityRoot, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---- Build a persistent host and pair a phone that reports HUKS TEE key storage ----
    var hostRoot = Directory.CreateTempSubdirectory("hcl-p2-host-").FullName;
    var hostState = Path.Combine(hostRoot, "state");
    ProbeIdentity? persistentIdentity = null;
    try
    {
        var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, hostState,
            preferHardwareRoot: true);
        persistentIdentity = identity;
        var devices = new DeviceStore(hostState);
        var pairRequests = new PairRequestStore();
        pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(10));
        var control = new ControlChannelHub();
        using var shares = new ShareStore();
        var sessions = new DeviceSessionAuth();

        await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
        {
            Identity = identity,
            DeviceName = "P2 信任测试电脑",
            Devices = devices,
            PairRequests = pairRequests,
            Control = control,
            Shares = shares,
            StorageRoot = hostRoot,
            Sessions = sessions
        });
        await app.StartAsync(token);
        var origin = new Uri(app.Urls.Single());
        using var client = new HttpClient(CreateHandler(identity.Authority));

        using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var phoneSpki = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());
        var np = RandomNumberGenerator.GetBytes(32);
        var npHex = Convert.ToHexString(np).ToLowerInvariant();
        var created = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post,
            new Uri(origin, "/v1/pair/requests"))
        {
            Content = JsonBody(new
            {
                clientName = "HUKS 手机",
                platform = "harmonyos",
                clientInstanceId = "p2-huks-inst-1",
                commit = Sha256(np),
                clientPublicKey = phoneSpki,
                clientKeyTier = "huks_tee"
            })
        }, token);
        Require(created.Status == HttpStatusCode.Created, "P2: asymmetric pair request with keyTier created");
        var reqId = Field(created.Body, "requestId")!;
        var nsHex = Field(created.Body, "ns")!;
        var pollToken = Field(created.Body, "pollToken")!;

        var revealMsg = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{reqId}/reveal"))
        {
            Content = JsonBody(new { np = npHex })
        };
        revealMsg.Headers.Add("X-Pair-Token", pollToken);
        Require((await SendAsync(client, revealMsg, token)).Status == HttpStatusCode.OK,
            "P2: pair request reveal accepted");
        Require(pairRequests.Approve(reqId), "P2: operator approves pair request");

        var pollMsg = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/v1/pair/requests/{reqId}"));
        pollMsg.Headers.Add("X-Pair-Token", pollToken);
        var polled = await SendAsync(client, pollMsg, token);
        var deviceId = Field(polled.Body, "deviceId")!;
        Require(polled.Status == HttpStatusCode.OK && Field(polled.Body, "status") == "approved",
            "P2: approved poll returns candidate device id");
        Require(devices.GetDevice(deviceId) is null,
            "P2: candidate device is not persisted before phone ack");
        var p2AckMsg = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{reqId}/ack"));
        p2AckMsg.Headers.Add("X-Pair-Token", pollToken);
        Require((await SendAsync(client, p2AckMsg, token)).Status == HttpStatusCode.OK,
            "P2: phone ack commits approved pair request");
        Require(devices.GetDevice(deviceId)?.KeyTier == DeviceStore.KeyTierHuksTee,
            "P2: stored device keeps the reported huks_tee key tier");

        using (var discoverDenied = JsonDocument.Parse(
                   await client.GetStringAsync(new Uri(origin, "/v1/discover/info"), token)))
        {
            Require(discoverDenied.RootElement.GetProperty("serverKeyTier").GetString() ==
                    identity.KeyStorageTier, "P2: discover info exposes the server key tier");
        }

        // Challenge / session so a bearer token exists for authenticated endpoints.
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var clientNonceHex = Convert.ToHexString(clientNonce).ToLowerInvariant();
        var chal = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
        {
            Content = JsonBody(new { deviceId, clientNonce = clientNonceHex })
        }, token);
        Require(chal.Status == HttpStatusCode.OK &&
            Field(chal.Body, "serverKeyTier") == identity.KeyStorageTier,
            "P2: challenge response exposes the server key tier");
        var challengeId = Field(chal.Body, "challengeId")!;
        var serverNonce = Convert.FromHexString(Field(chal.Body, "serverNonce")!);
        var transcript = DeviceSessionAuth.BuildClientChallengeTranscript(deviceId, clientNonce, serverNonce,
            Convert.FromBase64String(identity.ServerPublicKeyPin));
        var signature = Convert.ToBase64String(phoneKey.SignData(transcript, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));
        var session = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
        {
            Content = JsonBody(new { challengeId, deviceId, signature })
        }, token);
        Require(session.Status == HttpStatusCode.OK, "P2: device signature mints a session");
        var sessionToken = Field(session.Body, "sessionToken")!;

        var selfResp = await SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/devices/self"),
            sessionToken), token);
        Require(selfResp.Status == HttpStatusCode.OK &&
            Field(selfResp.Body, "serverKeyTier") == identity.KeyStorageTier &&
            Field(selfResp.Body, "clientKeyTier") == DeviceStore.KeyTierHuksTee,
            "P2: /v1/devices/self reports server and client key tiers");

        // ---- Connection accounting: pooled reuse vs short-lived connections ----
        async Task<(long Tcp, long Http, string? Tier)> StatsAsync(HttpClient target, string bearer)
        {
            var resp = await SendAsync(target, Authorized(HttpMethod.Get,
                new Uri(origin, "/v1/diagnostics/conn-stats"), bearer), token);
            Require(resp.Status == HttpStatusCode.OK, "P2: diagnostics conn-stats authorized");
            using var document = JsonDocument.Parse(resp.Body);
            var root = document.RootElement;
            return (root.GetProperty("tcpConnections").GetInt64(),
                root.GetProperty("httpRequests").GetInt64(),
                root.GetProperty("serverKeyTier").GetString());
        }

        using (var pooled = new HttpClient(CreateHandler(identity.Authority)))
        {
            var baseline = await StatsAsync(pooled, sessionToken);
            Require(baseline.Tier == identity.KeyStorageTier, "P2: conn-stats server key tier");
            for (var i = 0; i < 5; i++)
            {
                await StatsAsync(pooled, sessionToken);
            }

            var afterPooled = await StatsAsync(pooled, sessionToken);
            Require(afterPooled.Tcp == baseline.Tcp,
                $"P2: pooled requests reuse one TCP connection (before {baseline.Tcp}, after {afterPooled.Tcp})");
            Require(afterPooled.Http - baseline.Http == 6,
                $"P2: each pooled request counts one HTTP request (delta {afterPooled.Http - baseline.Http})");

            var beforeClose = afterPooled.Tcp;
            for (var i = 0; i < 3; i++)
            {
                using var closeRequest = Authorized(HttpMethod.Get,
                    new Uri(origin, "/v1/diagnostics/conn-stats"), sessionToken);
                closeRequest.Headers.ConnectionClose = true;
                using var closeResponse = await pooled.SendAsync(closeRequest, token);
                Require(closeResponse.StatusCode == HttpStatusCode.OK, "P2: short-lived conn-stats succeeds");
            }

            var afterClose = await StatsAsync(pooled, sessionToken);
            Require(afterClose.Tcp - beforeClose >= 2,
                $"P2: closed connections open new TCP sockets (delta {afterClose.Tcp - beforeClose})");
        }

        // ---- X-Chunk-Sha256 enforcement on the HTTP upload path ----
        var chunkData = RandomNumberGenerator.GetBytes(4096);
        var uploadCreate = await SendAsync(client, Authorized(HttpMethod.Post, new Uri(origin, "/v1/uploads"),
            sessionToken, JsonBody(new
            {
                requestId = RequestId(),
                fileName = "p2-chunk.bin",
                size = chunkData.Length,
                sha256 = Sha256(chunkData)
            })), token);
        Require(uploadCreate.Status == HttpStatusCode.Created, "P2: upload created");
        var uploadId = Field(uploadCreate.Body, "uploadId")!;

        var wrongChunk = new ByteArrayContent(chunkData, 0, chunkData.Length);
        wrongChunk.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var wrongRequest = Authorized(HttpMethod.Put, new Uri(origin, $"/v1/uploads/{uploadId}/chunks/0"),
            sessionToken, wrongChunk);
        wrongRequest.Headers.Add("X-Chunk-Sha256", Sha256([0, 1, 2, 3]));
        var wrongPut = await SendAsync(client, wrongRequest, token);
        Require(wrongPut.Status == HttpStatusCode.UnprocessableEntity &&
            Code(wrongPut.Body) == "chunk_integrity_check_failed",
            $"P2: wrong X-Chunk-Sha256 rejected ({(int)wrongPut.Status} {wrongPut.Body})");

        var rightChunk = new ByteArrayContent(chunkData, 0, chunkData.Length);
        rightChunk.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var rightRequest = Authorized(HttpMethod.Put, new Uri(origin, $"/v1/uploads/{uploadId}/chunks/0"),
            sessionToken, rightChunk);
        rightRequest.Headers.Add("X-Chunk-Sha256", Sha256(chunkData));
        var rightPut = await SendAsync(client, rightRequest, token);
        Require(rightPut.Status == HttpStatusCode.OK, "P2: matching X-Chunk-Sha256 accepted");

        // Cancel the completed chunk upload so a fresh transfer can start for the purge check.
        Require((await SendAsync(client, Authorized(HttpMethod.Delete, new Uri(origin, $"/v1/uploads/{uploadId}"),
            sessionToken), token)).Status == HttpStatusCode.OK, "P2: cancel first upload releases the slot");

        // A second device owns an incomplete upload; revoking it purges that device's partial data.
        using var victimKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var victimSpki = Convert.ToBase64String(victimKey.ExportSubjectPublicKeyInfo());
        var victim = devices.AddDevice("待撤销手机", "harmonyos", null, "p2-victim-inst", victimSpki) ??
                     throw new InvalidOperationException("P2: second device add failed");
        var victimSessionToken = await IssueSessionTokenAsync(client, origin, identity, victim.DeviceId, victimKey, token);
        var victimData = RandomNumberGenerator.GetBytes(1024);
        var victimCreate = await SendAsync(client, Authorized(HttpMethod.Post, new Uri(origin, "/v1/uploads"),
            victimSessionToken, JsonBody(new
            {
                requestId = RequestId(),
                fileName = "p2-victim.bin",
                size = victimData.Length,
                sha256 = Sha256(victimData)
            })), token);
        Require(victimCreate.Status == HttpStatusCode.Created, "P2: victim upload created");
        var victimUploadId = Field(victimCreate.Body, "uploadId")!;
        Require(Directory.Exists(Path.Combine(hostRoot, "uploads", victimUploadId)),
            "P2: victim incomplete upload directory present before revoke");

        var revokeResp = await SendAsync(client, Authorized(HttpMethod.Delete,
            new Uri(origin, $"/v1/devices/{victim.DeviceId}"), victimSessionToken), token);
        Require(revokeResp.Status == HttpStatusCode.OK, "P2: victim revokes itself");
        Require(!Directory.Exists(Path.Combine(hostRoot, "uploads", victimUploadId)),
            "P2: revoking a device purges its incomplete upload");

        await app.StopAsync(token);
        devices.Dispose();
    }
    finally
    {
        persistentIdentity?.Dispose();
        ProbeIdentity.TryDeletePersistentHardwareKey(hostState);
        try
        {
            Directory.Delete(hostRoot, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}

static async Task<string> IssueSessionTokenAsync(HttpClient client, Uri origin, ProbeIdentity identity,
    string deviceId, ECDsa deviceKey, CancellationToken token)
{
    var clientNonce = RandomNumberGenerator.GetBytes(32);
    var clientNonceHex = Convert.ToHexString(clientNonce).ToLowerInvariant();
    var chal = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
    {
        Content = JsonBody(new { deviceId, clientNonce = clientNonceHex })
    }, token);
    Require(chal.Status == HttpStatusCode.OK, $"challenge for {deviceId} ({(int)chal.Status} {chal.Body})");
    var challengeId = Field(chal.Body, "challengeId")!;
    var serverNonce = Convert.FromHexString(Field(chal.Body, "serverNonce")!);
    var transcript = DeviceSessionAuth.BuildClientChallengeTranscript(deviceId, clientNonce, serverNonce,
        Convert.FromBase64String(identity.ServerPublicKeyPin));
    var signature = Convert.ToBase64String(deviceKey.SignData(transcript, HashAlgorithmName.SHA256,
        DSASignatureFormat.Rfc3279DerSequence));
    var session = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
    {
        Content = JsonBody(new { challengeId, deviceId, signature })
    }, token);
    Require(session.Status == HttpStatusCode.OK, $"session exchange for {deviceId} ({(int)session.Status} {session.Body})");
    return Field(session.Body, "sessionToken")!;
}

static Task<(HttpStatusCode Status, string Body)> PutChunkAsync(HttpClient client, Uri origin, string bearer,
    string uploadId, long offset, byte[] data, int start, int length, CancellationToken token)
{
    var content = new ByteArrayContent(data, start, length);
    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    return SendAsync(client, Authorized(HttpMethod.Put,
        new Uri(origin, $"/v1/uploads/{uploadId}/chunks/{offset}"), bearer, content), token);
}

static HttpRequestMessage Authorized(HttpMethod method, Uri uri, string bearer, HttpContent? content = null)
{
    var request = new HttpRequestMessage(method, uri);
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
    if (content is not null)
    {
        request.Content = content;
    }

    return request;
}

static StringContent JsonBody(object value) =>
    new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, HttpRequestMessage request,
    CancellationToken token)
{
    using (request)
    using (var response = await client.SendAsync(request, token))
    {
        return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
    }
}

static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

static string RequestId() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
    .TrimEnd('=').Replace('+', '-').Replace('/', '_');

static string? Field(string json, string name)
{
    using var document = JsonDocument.Parse(json);
    return document.RootElement.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
        ? value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.GetString()
        : null;
}

static string? Code(string json) => Field(json, "code");

sealed class ShiftedClock : TimeProvider
{
    private TimeSpan _shift = TimeSpan.Zero;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _shift;
    public void Advance(TimeSpan elapsed) => _shift += elapsed;
}

sealed class PairingTestClock : TimeProvider
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
    private long _timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _timestamp;
    public override DateTimeOffset GetUtcNow() => Origin + TimeSpan.FromTicks(_timestamp);
    public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
}

sealed class BlockingChunkStream(byte[] payload) : Stream
{
    private int _position;
    private readonly TaskCompletionSource _releaseRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource EnteredRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void ReleaseRead() => _releaseRead.TrySetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnteredRead.TrySetResult();
        await _releaseRead.Task.WaitAsync(cancellationToken);
        if (_position >= payload.Length)
        {
            return 0;
        }

        var count = Math.Min(buffer.Length, payload.Length - _position);
        payload.AsMemory(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => payload.Length;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
}
