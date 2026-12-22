using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HongChuangLink.Core;
using HongChuangLink.Host;
using HongChuangLink.Media;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// P5 跨平台共享协议测试向量（SAS 承诺揭示、P-256 双向挑战/WS Hello 转录与 DER 签名、32 字节大端媒体帧头）
/// 以及非对称会话认证生命周期与源 IP 速率限制单元测试套件。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class P5CrossPlatformVectorAndAuthExpiryTests
{
    /// <summary>
    /// 校验跨端共享固定测试向量（<c>auth-and-sas-v1.json</c>）与 Windows 宿主及媒体层实现严格字节级一致。
    /// </summary>
    [Fact]
    public void CrossPlatformSharedTestVectorsMatchHostAndMediaImplementation()
    {
        var vectorPath = Path.Combine(AppContext.BaseDirectory, "test-vectors", "auth-and-sas-v1.json");
        Assert.True(File.Exists(vectorPath), $"未找到跨端共享测试向量文件: {vectorPath}");

        using var document = JsonDocument.Parse(File.ReadAllText(vectorPath, Encoding.UTF8));
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());

        // 1. SAS 承诺与 6 位短认证码（SAS）向量核验
        var sas = root.GetProperty("sasCommitReveal");
        var caDerBase64 = sas.GetProperty("caDerBase64").GetString()!;
        var sasServerPinBase64 = sas.GetProperty("serverSpkiSha256Base64").GetString()!;
        var clientInstanceId = sas.GetProperty("clientInstanceId").GetString()!;
        var clientPublicKeyBase64 = sas.GetProperty("clientPublicKeyBase64").GetString()!;
        var nsHex = sas.GetProperty("nsHex").GetString()!;
        var npHex = sas.GetProperty("npHex").GetString()!;
        var expectedCommitHex = sas.GetProperty("expectedCommitHex").GetString()!;
        var expectedSasCode = sas.GetProperty("expectedSasCode").GetString()!;

        var nsBytes = Convert.FromHexString(nsHex);
        var npBytes = Convert.FromHexString(npHex);
        var actualCommitHex = Convert.ToHexStringLower(SHA256.HashData(npBytes));

        Assert.Equal("244703", expectedSasCode);
        Assert.Equal(expectedCommitHex, actualCommitHex);

        var actualSasCode = PairRequestStore.ComputeSasCode(
            caDerBase64,
            sasServerPinBase64,
            clientInstanceId,
            clientPublicKeyBase64,
            nsBytes,
            npBytes);
        Assert.Equal(expectedSasCode, actualSasCode);

        // 2. 双向挑战与 WebSocket Hello 转录及 ECDSA P-256 RFC3279 DER 签名互通核验
        var auth = root.GetProperty("asymmetricAuth");
        var deviceId = auth.GetProperty("deviceId").GetString()!;
        var clientNonceBytes = Convert.FromHexString(auth.GetProperty("clientNonceHex").GetString()!);
        var serverNonceBytes = Convert.FromHexString(auth.GetProperty("serverNonceHex").GetString()!);
        var serverPublicKeySpkiBytes = Convert.FromBase64String(auth.GetProperty("serverPublicKeySpkiBase64").GetString()!);
        var expectedServerPinBase64 = auth.GetProperty("serverSpkiSha256Base64").GetString()!;
        var serverPinBytes = Convert.FromBase64String(expectedServerPinBase64);
        var clientPublicKeySpkiBytes = Convert.FromBase64String(auth.GetProperty("clientPublicKeySpkiBase64").GetString()!);

        var expectedServerTranscriptHex = auth.GetProperty("serverChallengeTranscriptHex").GetString()!;
        var serverSignatureDerBytes = Convert.FromBase64String(auth.GetProperty("serverChallengeSignatureDerBase64").GetString()!);
        var expectedClientTranscriptHex = auth.GetProperty("clientChallengeTranscriptHex").GetString()!;
        var clientSignatureDerBytes = Convert.FromBase64String(auth.GetProperty("clientChallengeSignatureDerBase64").GetString()!);
        var expectedWsHelloTranscriptHex = auth.GetProperty("wsHelloTranscriptHex").GetString()!;
        var wsHelloSignatureDerBytes = Convert.FromBase64String(auth.GetProperty("wsHelloSignatureDerBase64").GetString()!);

        Assert.Equal(expectedServerPinBase64, Convert.ToBase64String(SHA256.HashData(serverPublicKeySpkiBytes)));

        var serverTranscript = DeviceSessionAuth.BuildServerChallengeTranscript(deviceId, clientNonceBytes, serverNonceBytes);
        var clientTranscript = DeviceSessionAuth.BuildClientChallengeTranscript(deviceId, clientNonceBytes, serverNonceBytes, serverPinBytes);
        var wsHelloTranscript = DeviceSessionAuth.BuildWsHelloTranscript(deviceId, clientNonceBytes, serverNonceBytes);

        Assert.Equal(expectedServerTranscriptHex, Convert.ToHexStringLower(serverTranscript));
        Assert.Equal(expectedClientTranscriptHex, Convert.ToHexStringLower(clientTranscript));
        Assert.Equal(expectedWsHelloTranscriptHex, Convert.ToHexStringLower(wsHelloTranscript));

        using var serverVerifyKey = ECDsa.Create();
        serverVerifyKey.ImportSubjectPublicKeyInfo(serverPublicKeySpkiBytes, out var serverSpkiRead);
        Assert.Equal(serverPublicKeySpkiBytes.Length, serverSpkiRead);

        using var clientVerifyKey = ECDsa.Create();
        clientVerifyKey.ImportSubjectPublicKeyInfo(clientPublicKeySpkiBytes, out var clientSpkiRead);
        Assert.Equal(clientPublicKeySpkiBytes.Length, clientSpkiRead);

        AssertDerSignatureAndRejectTampering(serverVerifyKey, serverTranscript, serverSignatureDerBytes);
        AssertDerSignatureAndRejectTampering(clientVerifyKey, clientTranscript, clientSignatureDerBytes);
        AssertDerSignatureAndRejectTampering(serverVerifyKey, wsHelloTranscript, wsHelloSignatureDerBytes);

        // 3. 32 字节大端 MediaFrameHeader 线级二进制编码与反序列化核验
        var media = root.GetProperty("mediaFrameHeader");
        var expectedVersion = media.GetProperty("version").GetByte();
        var expectedFlags = (MediaFrameFlags)media.GetProperty("flags").GetByte();
        var expectedSeq = media.GetProperty("seq").GetUInt32();
        var expectedCaptureTsUs = media.GetProperty("captureTsUs").GetInt64();
        var expectedEncodeDoneTsUs = media.GetProperty("encodeDoneTsUs").GetInt64();
        var expectedWidth = media.GetProperty("width").GetUInt16();
        var expectedHeight = media.GetProperty("height").GetUInt16();
        var expectedRotation = media.GetProperty("rotation").GetUInt16();
        var expectedTemporalLayer = media.GetProperty("temporalLayer").GetByte();
        var expectedDegradationLevel = media.GetProperty("degradationLevel").GetByte();
        var expectedWireHex = media.GetProperty("expectedWireHex").GetString()!;

        Assert.Equal("484c01030000002a000629438f11da40000629438f11ef8402d00500005a0001", expectedWireHex);

        var header = new MediaFrameHeader
        {
            Version = expectedVersion,
            Flags = expectedFlags,
            Seq = expectedSeq,
            CaptureTsUs = expectedCaptureTsUs,
            EncodeDoneTsUs = expectedEncodeDoneTsUs,
            Width = expectedWidth,
            Height = expectedHeight,
            Rotation = expectedRotation,
            TemporalLayer = expectedTemporalLayer,
            DegradationLevel = expectedDegradationLevel
        };

        var wireBytes = new byte[MediaFrameHeader.Size];
        header.WriteTo(wireBytes);
        Assert.Equal(MediaFrameHeader.Size, wireBytes.Length);
        Assert.Equal(expectedWireHex, Convert.ToHexStringLower(wireBytes));

        var packetBytes = header.ToPacket([]);
        Assert.Equal(MediaFrameHeader.Size, packetBytes.Length);
        Assert.Equal(expectedWireHex, Convert.ToHexStringLower(packetBytes));

        Assert.True(MediaFrameHeader.TryParse(wireBytes, out var parsedHeader, out var remainingPayload));
        Assert.True(remainingPayload.IsEmpty);
        Assert.Equal(expectedVersion, parsedHeader.Version);
        Assert.Equal(expectedFlags, parsedHeader.Flags);
        Assert.Equal(expectedSeq, parsedHeader.Seq);
        Assert.Equal(expectedCaptureTsUs, parsedHeader.CaptureTsUs);
        Assert.Equal(expectedEncodeDoneTsUs, parsedHeader.EncodeDoneTsUs);
        Assert.Equal(expectedWidth, parsedHeader.Width);
        Assert.Equal(expectedHeight, parsedHeader.Height);
        Assert.Equal(expectedRotation, parsedHeader.Rotation);
        Assert.Equal(expectedTemporalLayer, parsedHeader.TemporalLayer);
        Assert.Equal(expectedDegradationLevel, parsedHeader.DegradationLevel);
        Assert.Equal(header, parsedHeader);
    }

    /// <summary>
    /// 使用虚拟时钟验证挑战 60 秒过期（59 秒有效、61 秒返回 <see cref="SessionExchangeStatus.ChallengeExpired"/>）、
    /// WebSocket 票据 30 秒过期与单次即焚、会话 30 分钟过期以及单源 IP 16 个未消费挑战的速率限制。
    /// </summary>
    [Fact]
    public void ChallengeExpirySessionExpiryWsTicketSingleUseAndIpRateLimitEnforced()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero));
        var auth = new DeviceSessionAuth(clock);
        using var identity = ProbeIdentity.CreateForPairing(IPAddress.Loopback);
        using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var serverPinBytes = Convert.FromBase64String(identity.ServerPublicKeyPin);
        const string deviceId = "p5-auth-lifecycle-device";

        bool VerifyClientSignature(string candidateDeviceId, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
            string.Equals(candidateDeviceId, deviceId, StringComparison.Ordinal) &&
            clientKey.VerifyData(message, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        string SignClientChallenge(ChallengeResult challenge, ReadOnlySpan<byte> clientNonce)
        {
            var serverNonce = Convert.FromHexString(challenge.ServerNonceHex);
            var transcript = DeviceSessionAuth.BuildClientChallengeTranscript(deviceId, clientNonce, serverNonce, serverPinBytes);
            var signatureDer = clientKey.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return Convert.ToBase64String(signatureDer);
        }

        // 1a. 挑战在 59 秒内（未达 ChallengeLifetime = 60s）依然有效
        var nonce1 = RandomNumberGenerator.GetBytes(32);
        var nonce1Hex = Convert.ToHexStringLower(nonce1);
        var challengeWithinWindow = auth.IssueChallenge(deviceId, nonce1Hex, "192.168.10.20", identity);
        Assert.NotNull(challengeWithinWindow);
        Assert.False(challengeWithinWindow.RateLimited);

        clock.Advance(TimeSpan.FromSeconds(59));
        var validAttempt = auth.ExchangeSessionDetailed(
            challengeWithinWindow.ChallengeId,
            deviceId,
            SignClientChallenge(challengeWithinWindow, nonce1),
            identity,
            VerifyClientSignature);
        Assert.Equal(SessionExchangeStatus.Issued, validAttempt.Status);
        Assert.NotNull(validAttempt.Session);

        // 1b. 挑战在推进 61 秒后（超过 ChallengeLifetime = 60s）返回 ChallengeExpired（对应 HTTP 409 challenge_expired）
        var nonce2 = RandomNumberGenerator.GetBytes(32);
        var nonce2Hex = Convert.ToHexStringLower(nonce2);
        var challengeToExpire = auth.IssueChallenge(deviceId, nonce2Hex, "192.168.10.20", identity);
        Assert.NotNull(challengeToExpire);
        Assert.False(challengeToExpire.RateLimited);
        var expiredChallengeSignature = SignClientChallenge(challengeToExpire, nonce2);

        clock.Advance(TimeSpan.FromSeconds(61));
        var expiredAttempt = auth.ExchangeSessionDetailed(
            challengeToExpire.ChallengeId,
            deviceId,
            expiredChallengeSignature,
            identity,
            VerifyClientSignature);
        Assert.Equal(SessionExchangeStatus.ChallengeExpired, expiredAttempt.Status);
        Assert.Null(expiredAttempt.Session);

        // 2. 重新签发挑战并换取 sessionToken + wsTicket；验证初始 wsTicket 在 31 秒后（超过 WsTicketLifetime = 30s）失效
        var nonce3 = RandomNumberGenerator.GetBytes(32);
        var nonce3Hex = Convert.ToHexStringLower(nonce3);
        var freshChallenge = auth.IssueChallenge(deviceId, nonce3Hex, "192.168.10.20", identity);
        Assert.NotNull(freshChallenge);
        Assert.False(freshChallenge.RateLimited);

        var activeAttempt = auth.ExchangeSessionDetailed(
            freshChallenge.ChallengeId,
            deviceId,
            SignClientChallenge(freshChallenge, nonce3),
            identity,
            VerifyClientSignature);
        Assert.Equal(SessionExchangeStatus.Issued, activeAttempt.Status);
        Assert.NotNull(activeAttempt.Session);

        var sessionToken = activeAttempt.Session.SessionToken;
        var initialWsTicket = activeAttempt.Session.WsTicket;
        Assert.Equal(deviceId, auth.ResolveSessionDeviceId(sessionToken));

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(auth.TryConsumeWsTicket(initialWsTicket, identity, out var expiredTicketDevice, out _, out var expiredProof));
        Assert.Null(expiredTicketDevice);
        Assert.Null(expiredProof);
        Assert.Equal(deviceId, auth.ResolveSessionDeviceId(sessionToken));

        // 3. 通过活跃 sessionToken 调用 IssueWsTicketFromSession 续签新票据：首次消费成功且 serverProof 有效，重放返回 false
        var renewNonce = RandomNumberGenerator.GetBytes(32);
        var renewNonceHex = Convert.ToHexStringLower(renewNonce);
        var renewedTicket = auth.IssueWsTicketFromSession(sessionToken, renewNonceHex);
        Assert.NotNull(renewedTicket);

        Assert.True(auth.TryConsumeWsTicket(
            renewedTicket.WsTicket,
            identity,
            out var consumedDeviceId,
            out var serverPublicKeyBase64,
            out var serverProofBase64));
        Assert.Equal(deviceId, consumedDeviceId);
        Assert.NotNull(serverPublicKeyBase64);
        Assert.NotNull(serverProofBase64);

        var serverSpkiBytes = Convert.FromBase64String(serverPublicKeyBase64);
        Assert.Equal(identity.ServerPublicKeyPin, Convert.ToBase64String(SHA256.HashData(serverSpkiBytes)));

        using (var serverVerifyKey = ECDsa.Create())
        {
            serverVerifyKey.ImportSubjectPublicKeyInfo(serverSpkiBytes, out _);
            var wsTranscript = DeviceSessionAuth.BuildWsHelloTranscript(
                deviceId,
                renewNonce,
                Convert.FromHexString(renewedTicket.ServerNonceHex));
            Assert.True(serverVerifyKey.VerifyData(
                wsTranscript,
                Convert.FromBase64String(serverProofBase64),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));
        }

        // 第二次重放同一 wsTicket 必须立即失败（单次即焚）
        Assert.False(auth.TryConsumeWsTicket(renewedTicket.WsTicket, identity, out _, out _, out _));

        // 4. 推进虚拟时钟 31 分钟（超过 SessionLifetime = 30m），会话解析与续签票据均返回 null
        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Null(auth.ResolveSessionDeviceId(sessionToken));
        Assert.Null(auth.IssueWsTicketFromSession(sessionToken, renewNonceHex));

        // 5. 单源 IP 连续申请 MaxPendingChallengesPerIp (16) 个未消费挑战均成功，第 17 次触发速率限制，另一 IP 不受影响
        Assert.Equal(16, DeviceSessionAuth.MaxPendingChallengesPerIp);
        const string saturatedIp = "192.168.88.10";
        const string independentIp = "192.168.88.11";

        for (var i = 0; i < DeviceSessionAuth.MaxPendingChallengesPerIp; i++)
        {
            var issued = auth.IssueChallenge(deviceId, renewNonceHex, saturatedIp, identity);
            Assert.NotNull(issued);
            Assert.False(issued.RateLimited);
            Assert.False(string.IsNullOrEmpty(issued.ChallengeId));
        }

        var seventeenth = auth.IssueChallenge(deviceId, renewNonceHex, saturatedIp, identity);
        Assert.NotNull(seventeenth);
        Assert.True(seventeenth.RateLimited);
        Assert.Equal(string.Empty, seventeenth.ChallengeId);

        var otherIpChallenge = auth.IssueChallenge(deviceId, renewNonceHex, independentIp, identity);
        Assert.NotNull(otherIpChallenge);
        Assert.False(otherIpChallenge.RateLimited);
        Assert.False(string.IsNullOrEmpty(otherIpChallenge.ChallengeId));
    }

    /// <summary>
    /// 验证 ECDSA P-256 RFC3279 DER 签名对原始转录验签通过，且对单字节篡改后的转录必定拒绝。
    /// </summary>
    private static void AssertDerSignatureAndRejectTampering(ECDsa publicKey, byte[] transcript, byte[] signatureDer)
    {
        Assert.True(publicKey.VerifyData(
            transcript,
            signatureDer,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));

        var tampered = (byte[])transcript.Clone();
        tampered[tampered.Length / 2] ^= 0x01;
        Assert.False(publicKey.VerifyData(
            tampered,
            signatureDer,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));
    }

    /// <summary>
    /// 用于确定性时间推进的可控虚拟时钟实现。
    /// </summary>
    private sealed class FakeClock : TimeProvider
    {
        private long _utcTicks;

        public FakeClock(DateTimeOffset initialUtc)
        {
            _utcTicks = initialUtc.UtcTicks;
        }

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }
}
