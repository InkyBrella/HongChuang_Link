using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using HongChuangLink.Core;
using HongChuangLink.Host;
using HongChuangLink.Media;
using HongChuangLink.Probe;
using Microsoft.Extensions.Hosting;

// HongChuangLink.Probe 多模式诊断探针与实验驱动入口：
// 1. 默认模式（--host / --port）：启动 M0 最小 TLS 1.3 + WSS 握手探针服务端，输出临时根 CA 与 SPKI 公钥 PIN；
// 2. --virtual-phone：在无鸿蒙真机的实验环境中驱动 .NET 虚拟手机参考客户端，执行消息发送、分块上传、反向拉取与 H.264 弱网流控回放；
// 3. --crash-enumerate：运行受 ALICE 启发的文件系统持久化屏障崩溃状态枚举器，对比正常实现与顺序/原子性故障变异的恢复一致性；
// 4. --trust-matrix-host（仅 #if DEBUG）/ --key-tier：提供调试态双身份证书钉扎信任矩阵验证靶机与 TPM/CNG 硬件密钥层级探测；
// 5. --inspect-h264 / --offline-play-h264 / --tcp-bench-*：提供 H.264 码流离线解码性能剖析与原生 TCP 吞吐基线测量。
if (args is ["--help"])
{
    PrintUsage();
    return 0;
}

if (args.Length > 0 && args[0] == "--tcp-bench-server")
{
    return await RunTcpBenchServerAsync(args);
}

if (args.Length > 0 && args[0] == "--tcp-bench-client")
{
    return await RunTcpBenchClientAsync(args);
}

if (args.Length > 0 && args[0] == "--offline-play-h264")
{
    return await RunOfflinePlayH264Async(args);
}

if (args.Length > 0 && args[0] == "--virtual-phone")
{
    return await RunVirtualPhoneAsync(args);
}

if (args.Length > 0 && args[0] == "--inspect-h264")
{
    return await RunInspectAsync(args);
}

#if DEBUG
if (args.Length > 0 && args[0] == "--trust-matrix-host")
{
    return await RunTrustMatrixHostAsync(args);
}
#endif

if (args.Length > 0 && args[0] == "--crash-enumerate")
{
    return await RunCrashEnumerateAsync(args);
}

if (args.Length > 0 && args[0] == "--key-tier")
{
    return await RunKeyTierAsync(args);
}

if (args.Length > 0 && args[0] == "--run-benchmarks")
{
    return await RunBenchmarkSuiteCliAsync(args);
}

if (args.Length > 0 && args[0] == "--e11-crash-worker")
{
    return await RunE11CrashWorkerCliAsync(args);
}

// 默认 M0 探针宿主模式：校验单播 IPv4 监听地址与可选的证书 SAN IP（用于验证客户端 IP SAN 不匹配拒绝行为），
// 现场生成临时自签名 CA 与服务端证书并启动 HTTPS/WSS 端点。
if (args.Length is not (4 or 6) ||
    args[0] != "--host" ||
    args[2] != "--port" ||
    (args.Length == 6 && args[4] != "--certificate-ip") ||
    !IPAddress.TryParse(args[1], out var address) ||
    !IsUnicastIpv4(address) ||
    !int.TryParse(args[3], out var port) || port is < 1 or > 65535)
{
    PrintUsage();
    return 2;
}

var certificateAddress = address;
if (args.Length == 6)
{
    if (!IPAddress.TryParse(args[5], out var parsedCertificate) || !IsUnicastIpv4(parsedCertificate))
    {
        PrintUsage();
        return 2;
    }

    certificateAddress = parsedCertificate;
}

try
{
    using var identity = ProbeIdentity.Create(certificateAddress);
    await using var app = ProbeHost.Build(address, port, identity.ServerCertificate,
        () => Console.WriteLine("Received HongChuang-Link M0 WSS probe"));
    await app.StartAsync();
    Console.WriteLine($"M0 probe listening on https://{address}:{port}");
    if (!certificateAddress.Equals(address))
    {
        Console.WriteLine($"Certificate IP (SAN): {certificateAddress}");
    }
    Console.WriteLine($"CA DER (Base64): {identity.CaDerBase64}");
    Console.WriteLine($"Server public-key PIN: {identity.ServerPublicKeyPin}");
    await app.WaitForShutdownAsync();
    return 0;
}
catch (IOException error)
{
    Console.Error.WriteLine($"Cannot listen at {address}:{port}. {error.Message}");
    return 1;
}

// 离线检查 Annex B H.264 裸流文件：统计 NALU 结构并调用 Windows Media Foundation 解码前 N 帧，验证画面非全黑且可选导出首帧 BMP。
static async Task<int> RunInspectAsync(string[] args)
{
    string? file = null;
    string? bmp = null;
    string? jsonOut = null;
    var maxFrames = 60;
    for (var index = 1; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--max-frames" when index + 1 < args.Length && int.TryParse(args[index + 1], out var framesArg):
                maxFrames = framesArg;
                index++;
                break;
            case "--bmp" when index + 1 < args.Length:
                bmp = args[index + 1];
                index++;
                break;
            case "--json" when index + 1 < args.Length:
                jsonOut = args[index + 1];
                index++;
                break;
            case var value when !value.StartsWith("--", StringComparison.Ordinal) && file is null:
                file = value;
                break;
            default:
                Console.Error.WriteLine($"Unrecognized option: {args[index]}");
                PrintUsage();
                return 2;
        }
    }

    if (file is null)
    {
        PrintUsage();
        return 2;
    }

    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Media Foundation requires Windows.");
        return 2;
    }

    var annexB = await File.ReadAllBytesAsync(file);
    var inspection = MediaFoundationH264.InspectAnnexBStream(annexB, maxFrames, bmp);
    var json = JsonSerializer.Serialize(inspection, CreateJsonOptions());
    Console.WriteLine(json);
    if (!string.IsNullOrEmpty(jsonOut))
    {
        await File.WriteAllTextAsync(jsonOut, json);
    }

    return inspection.DecodedFrameCount > 0 ? 0 : 1;
}

#if DEBUG
// 启动证书信任矩阵验证靶机：同时生成两套独立自签名身份（Identity A 用于服务端监听，Identity B 作为非匹配对照），
// 输出 JSON 参数供测试套件验证真假 CA 与真假 SPKI PIN 组合下的 TLS 拦截矩阵。
static async Task<int> RunTrustMatrixHostAsync(string[] args)
{
    string? host = null;
    string? matrixOut = null;
    var port = 0;
    for (var index = 1; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--host" when index + 1 < args.Length:
                host = args[index + 1];
                index++;
                break;
            case "--port" when index + 1 < args.Length && int.TryParse(args[index + 1], out var portArg):
                port = portArg;
                index++;
                break;
            case "--matrix-input-out" when index + 1 < args.Length:
                matrixOut = args[index + 1];
                index++;
                break;
            default:
                Console.Error.WriteLine($"Unrecognized option: {args[index]}");
                PrintUsage();
                return 2;
        }
    }

    if (host is null || !IPAddress.TryParse(host, out var address) || !IsUnicastIpv4(address) ||
        port is < 0 or > 65535)
    {
        PrintUsage();
        return 2;
    }

    try
    {
        using var identityA = ProbeIdentity.Create(address);
        using var identityB = ProbeIdentity.Create(address);
        var tracker = new ProbeConnectionTracker();
        await using var app = ProbeHost.BuildTrustMatrixProbe(address, port, identityA.ServerCertificate,
            identityA.ServerPublicKeyPin, tracker,
            () => Console.WriteLine("Received HongChuang-Link M0 WSS probe"));
        await app.StartAsync();
        var actualPort = new Uri(app.Urls.Single()).Port;
        var payload = new
        {
            baseUrl = $"https://{address}:{actualPort}",
            address = address.ToString(),
            port = actualPort,
            caDerA = identityA.CaDerBase64,
            pinA = identityA.ServerPublicKeyPin,
            caDerB = identityB.CaDerBase64,
            pinB = identityB.ServerPublicKeyPin
        };
        var json = JsonSerializer.Serialize(payload, CreateJsonOptions());
        if (!string.IsNullOrEmpty(matrixOut))
        {
            await File.WriteAllTextAsync(matrixOut, json);
        }

        Console.WriteLine($"MATRIX_INPUT_JSON: {json}");
        await app.WaitForShutdownAsync();
        return 0;
    }
    catch (IOException error)
    {
        Console.Error.WriteLine($"Cannot listen at {address}:{port}. {error.Message}");
        return 1;
    }
}
#endif

// 运行上传存储引擎崩溃一致性状态枚举实验：遍历正常路径（None）与三种典型持久化违规变异（漏刷盘、先写元数据、原地非原子覆写）
// 在不同刷盘间隔下的全部崩溃快照，验证正常实现零违规且所有故障变异均能被枚举器捕获。
static async Task<int> RunCrashEnumerateAsync(string[] args)
{
    string? jsonOut = null;
    for (var index = 1; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--json" when index + 1 < args.Length:
                jsonOut = args[index + 1];
                index++;
                break;
            default:
                Console.Error.WriteLine($"Unrecognized option: {args[index]}");
                PrintUsage();
                return 2;
        }
    }

    var payload = new byte[2 * UploadStore.ChunkUnit + 12345];
    for (var i = 0; i < payload.Length; i++)
    {
        payload[i] = (byte)((i * 31 + 17) | 1);
    }

    var mutations = new[]
    {
        UploadStorageMutation.None,
        UploadStorageMutation.OmitDataFlushBeforeMeta,
        UploadStorageMutation.PersistMetaBeforeDataWrite,
        UploadStorageMutation.InPlaceNonAtomicMetaWrite
    };
    var intervals = new[] { 1, 2 };
    var results = new List<object>();
    var allValid = true;
    foreach (var mutation in mutations)
    {
        foreach (var interval in intervals)
        {
            var stopwatch = Stopwatch.StartNew();
            var report = await CrashStateEnumerator.VerifyWorkloadAsync(payload, mutation, interval);
            stopwatch.Stop();
            var rowsOk = mutation == UploadStorageMutation.None
                ? report.ViolationCount == 0
                : report.ViolationCount > 0;
            allValid &= rowsOk;
            results.Add(new
            {
                mutation = mutation.ToString(),
                commitIntervalChunks = interval,
                statesChecked = report.TotalStatesChecked,
                violations = report.ViolationCount,
                elapsedMs = stopwatch.ElapsedMilliseconds,
                sampleViolations = report.Violations.Take(3).ToArray()
            });
        }
    }

    var json = JsonSerializer.Serialize(new { payloadBytes = payload.Length, results }, CreateJsonOptions());
    Console.WriteLine(json);
    if (!string.IsNullOrEmpty(jsonOut))
    {
        await File.WriteAllTextAsync(jsonOut, json);
    }

    return allValid ? 0 : 1;
}

// 探测当前 Windows 主机的持久化身份密钥存储层级（硬件 TPM/PCP 或 DPAPI 保护的软件密钥回退），并在非保留模式下清理测试密钥句柄。
static Task<int> RunKeyTierAsync(string[] args)
{
    string? stateArg = null;
    var keep = false;
    for (var index = 1; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--state" when index + 1 < args.Length:
                stateArg = args[index + 1];
                index++;
                break;
            case "--keep":
                keep = true;
                break;
            default:
                Console.Error.WriteLine($"Unrecognized option: {args[index]}");
                PrintUsage();
                return Task.FromResult(2);
        }
    }

    var isTemporary = string.IsNullOrEmpty(stateArg);
    var stateDirectory = isTemporary
        ? Directory.CreateTempSubdirectory("hcl-key-tier-").FullName
        : Path.GetFullPath(stateArg!);
    try
    {
        using (var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDirectory,
                   preferHardwareRoot: true))
        {
            var caSha256 = Convert.ToHexString(SHA256.HashData(identity.Authority.RawData)).ToLowerInvariant();
            var json = JsonSerializer.Serialize(new
            {
                stateDirectory,
                keyStorageTier = identity.KeyStorageTier,
                osEncryptedStorage = OperatingSystem.IsWindows(),
                storageProtectionNote = OperatingSystem.IsWindows()
                    ? (identity.KeyStorageTier == ProbeIdentity.TierTpm2
                        ? "TPM 2.0 PCP hardware key"
                        : "Windows DPAPI user-scoped encryption")
                    : "Non-Windows portable plaintext fallback (for Linux CI/teaching parity; real TPM 2.0/DPAPI sealing runs on Windows)",
                serverId = identity.ServerId,
                caSha256
            }, CreateJsonOptions());
            Console.WriteLine(json);
        }

        if (keep)
        {
            return Task.FromResult(0);
        }

        ProbeIdentity.TryDeletePersistentHardwareKey(stateDirectory);
        if (isTemporary)
        {
            try
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }

        return Task.FromResult(0);
    }
    catch (IOException error)
    {
        Console.Error.WriteLine($"Key tier probe failed: {error.Message}");
        return Task.FromResult(1);
    }
}

// 原生 TCP 吞吐基准服务端：接收连接并排空字节流，计算端到端传输耗时与有效吞吐率（Mbps），作为应用层协议开销的物理对照基线。
static async Task<int> RunTcpBenchServerAsync(string[] args)
{
    string? host = null;
    var port = 0;
    var loop = false;
    for (var index = 1; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--host" when index + 1 < args.Length:
                host = args[index + 1];
                index++;
                break;
            case "--port" when index + 1 < args.Length && int.TryParse(args[index + 1], out var portArg):
                port = portArg;
                index++;
                break;
            case "--once":
                break;
            case "--loop":
                loop = true;
                break;
            default:
                Console.Error.WriteLine($"Unrecognized option: {args[index]}");
                PrintUsage();
                return 2;
        }
    }

    if (host is null || !IPAddress.TryParse(host, out var address) || !IsUnicastIpv4(address) ||
        port is < 1 or > 65535)
    {
        PrintUsage();
        return 2;
    }

    var listener = new TcpListener(address, port);
    try
    {
        listener.Start();
        Console.Error.WriteLine($"TCP bench server listening on {address}:{port}");
        do
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            var buffer = new byte[65536];
            long totalBytes = 0;
            int bytesRead;
            var stopwatch = Stopwatch.StartNew();
            while ((bytesRead = await stream.ReadAsync(buffer)) > 0)
            {
                totalBytes += bytesRead;
            }

            stopwatch.Stop();
            var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
            var mbps = elapsedMs > 0 ? totalBytes * 8.0 / elapsedMs / 1000.0 : 0.0;
            var json = JsonSerializer.Serialize(new
            {
                bytes = totalBytes,
                elapsedMs = Math.Round(elapsedMs, 3),
                mbps = Math.Round(mbps, 3)
            }, CreateJsonOptions());
            Console.WriteLine(json);
        }
        while (loop);
    }
    catch (SocketException error)
    {
        Console.Error.WriteLine($"Cannot listen at {address}:{port}. {error.Message}");
        return 1;
    }
    finally
    {
        listener.Stop();
    }

    return 0;
}

// 原生 TCP 吞吐基准客户端：向指定基准服务端连续推送固定字节数的伪随机负载并半关闭写通道，输出发送端吞吐统计 JSON。
static async Task<int> RunTcpBenchClientAsync(string[] args)
{
    string? host = null;
    string? jsonOut = null;
    var port = 0;
    var totalBytes = 67108864L;
    for (var index = 1; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--host" when index + 1 < args.Length:
                host = args[index + 1];
                index++;
                break;
            case "--port" when index + 1 < args.Length && int.TryParse(args[index + 1], out var portArg):
                port = portArg;
                index++;
                break;
            case "--bytes" when index + 1 < args.Length && long.TryParse(args[index + 1], out var bytesArg) && bytesArg > 0:
                totalBytes = bytesArg;
                index++;
                break;
            case "--json" when index + 1 < args.Length:
                jsonOut = args[index + 1];
                index++;
                break;
            default:
                Console.Error.WriteLine($"Unrecognized option: {args[index]}");
                PrintUsage();
                return 2;
        }
    }

    if (host is null || !IPAddress.TryParse(host, out var address) || !IsUnicastIpv4(address) ||
        port is < 1 or > 65535)
    {
        PrintUsage();
        return 2;
    }

    try
    {
        using var client = new TcpClient();
        await client.ConnectAsync(address, port);
        using var stream = client.GetStream();
        var buffer = new byte[65536];
        for (var i = 0; i < buffer.Length; i++)
        {
            buffer[i] = (byte)((i * 31 + 17) | 1);
        }

        var stopwatch = Stopwatch.StartNew();
        long remaining = totalBytes;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(buffer.Length, remaining);
            await stream.WriteAsync(buffer.AsMemory(0, chunk));
            remaining -= chunk;
        }

        client.Client.Shutdown(SocketShutdown.Send);
        stopwatch.Stop();
        var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
        var mbps = elapsedMs > 0 ? totalBytes * 8.0 / elapsedMs / 1000.0 : 0.0;
        var json = JsonSerializer.Serialize(new
        {
            bytes = totalBytes,
            elapsedMs = Math.Round(elapsedMs, 3),
            mbps = Math.Round(mbps, 3)
        }, CreateJsonOptions());
        Console.WriteLine(json);
        if (!string.IsNullOrEmpty(jsonOut))
        {
            await File.WriteAllTextAsync(jsonOut, json);
        }

        return 0;
    }
    catch (SocketException error)
    {
        Console.Error.WriteLine($"Cannot connect to {address}:{port}. {error.Message}");
        return 1;
    }
}

// 离线流式 H.264 解码与色彩空间转换基准：逐个访问单元驱动 StreamingH264Decoder 解码输出 NV12 并执行 NV12 转 BGRA，
// 统计单帧硬件/软件 MFT 解码耗时与色彩转换耗时的 P50/P95/P99 微秒分位数。
static async Task<int> RunOfflinePlayH264Async(string[] args)
{
    string? file = null;
    string? jsonOut = null;
    var maxFrames = 300;
    for (var index = 1; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--max-frames" when index + 1 < args.Length && int.TryParse(args[index + 1], out var framesArg):
                maxFrames = framesArg;
                index++;
                break;
            case "--json" when index + 1 < args.Length:
                jsonOut = args[index + 1];
                index++;
                break;
            case var value when !value.StartsWith("--", StringComparison.Ordinal) && file is null:
                file = value;
                break;
            default:
                Console.Error.WriteLine($"Unrecognized option: {args[index]}");
                PrintUsage();
                return 2;
        }
    }

    if (file is null)
    {
        PrintUsage();
        return 2;
    }

    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Media Foundation requires Windows.");
        return 2;
    }

    var annexB = await File.ReadAllBytesAsync(file);
    var accessUnits = MediaFoundationH264.SplitAccessUnits(annexB);
    var decodeUsSamples = new List<double>();
    var convertUsSamples = new List<double>();
    var accessUnitTotal = 0;
    var decodedFrames = 0;
    var width = 0;
    var height = 0;
    using var decoder = new StreamingH264Decoder();
    byte[]? nv12Buf = null;
    byte[] bgraBuf = Array.Empty<byte>();
    foreach (var au in accessUnits)
    {
        if (accessUnitTotal < maxFrames)
        {
            if (decoder.TryDecode(au, accessUnitTotal * 33333L, ref nv12Buf, out var frame, out var decodeUs))
            {
                decodedFrames++;
                decodeUsSamples.Add(decodeUs);
                width = frame.Width;
                height = frame.Height;
                var bgraLength = frame.Width * frame.Height * 4;
                if (bgraBuf.Length != bgraLength)
                {
                    bgraBuf = new byte[bgraLength];
                }

                Nv12ToBgraConverter.Convert(frame.Buffer.AsSpan(0, frame.ByteLength), frame.Width, frame.Height,
                    bgraBuf, out var convertUs);
                convertUsSamples.Add(convertUs);
            }
        }

        accessUnitTotal++;
    }

    decodeUsSamples.Sort();
    convertUsSamples.Sort();
    var json = JsonSerializer.Serialize(new
    {
        accessUnits = accessUnitTotal,
        decodedFrames,
        width,
        height,
        decodeUsP50 = Math.Round(PercentileOfSorted(decodeUsSamples, 0.50), 3),
        decodeUsP95 = Math.Round(PercentileOfSorted(decodeUsSamples, 0.95), 3),
        decodeUsP99 = Math.Round(PercentileOfSorted(decodeUsSamples, 0.99), 3),
        convertUsP50 = Math.Round(PercentileOfSorted(convertUsSamples, 0.50), 3),
        convertUsP95 = Math.Round(PercentileOfSorted(convertUsSamples, 0.95), 3),
        convertUsP99 = Math.Round(PercentileOfSorted(convertUsSamples, 0.99), 3)
    }, CreateJsonOptions());
    Console.WriteLine(json);
    if (!string.IsNullOrEmpty(jsonOut))
    {
        await File.WriteAllTextAsync(jsonOut, json);
    }

    return decodedFrames > 0 ? 0 : 1;
}

// 虚拟手机命令行驱动入口：从指定状态文件恢复已配对的 VirtualPhoneClient 身份，执行消息投递、分块文件上传、
// 反向分享下载或带带宽限速与 ACK 窗口开关的 H.264 投屏码流回放实验。
static async Task<int> RunVirtualPhoneAsync(string[] args)
{
    if (args.Length < 2)
    {
        PrintUsage();
        return 2;
    }

    var action = args[1];
    string? state = null;
    string? text = null;
    string? filePath = null;
    string? outPath = null;
    string? h264File = null;
    string? jsonOut = null;
    var fps = 30;
    var bandwidthKbps = 0;
    var ackWindow = true;
    var maxFrames = 180;
    for (var index = 2; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--state" when index + 1 < args.Length:
                state = args[index + 1];
                index++;
                break;
            case "--text" when index + 1 < args.Length:
                text = args[index + 1];
                index++;
                break;
            case "--file" when index + 1 < args.Length:
                filePath = args[index + 1];
                index++;
                break;
            case "--out" when index + 1 < args.Length:
                outPath = args[index + 1];
                index++;
                break;
            case "--h264" when index + 1 < args.Length:
                h264File = args[index + 1];
                index++;
                break;
            case "--fps" when index + 1 < args.Length && int.TryParse(args[index + 1], out var fpsArg) && fpsArg > 0:
                fps = fpsArg;
                index++;
                break;
            case "--bandwidth-kbps" when index + 1 < args.Length && int.TryParse(args[index + 1], out var kbpsArg) && kbpsArg >= 0:
                bandwidthKbps = kbpsArg;
                index++;
                break;
            case "--ack-window" when index + 1 < args.Length && bool.TryParse(args[index + 1], out var ackArg):
                ackWindow = ackArg;
                index++;
                break;
            case "--max-frames" when index + 1 < args.Length && int.TryParse(args[index + 1], out var framesArg) && framesArg > 0:
                maxFrames = framesArg;
                index++;
                break;
            case "--json" when index + 1 < args.Length:
                jsonOut = args[index + 1];
                index++;
                break;
            default:
                Console.Error.WriteLine($"Unrecognized option: {args[index]}");
                PrintUsage();
                return 2;
        }
    }

    var validAction = action switch
    {
        "send-message" => state is not null && text is not null,
        "upload" => state is not null && filePath is not null,
        "download-offer" => state is not null && outPath is not null,
        "stream-replay" => state is not null && h264File is not null,
        _ => false
    };
    if (!validAction)
    {
        PrintUsage();
        return 2;
    }

    try
    {
        var client = await VirtualPhoneClient.LoadStateFileAsync(state!);
        switch (action)
        {
            case "send-message":
            {
                await client.SendMessageAsync(text!, null);
                Console.WriteLine("Message sent.");
                return 0;
            }
            case "upload":
            {
                await client.UploadFileAsync(filePath!);
                Console.WriteLine("File uploaded.");
                return 0;
            }
            case "download-offer":
            {
                await client.DownloadActiveOfferAsync(outPath!);
                Console.WriteLine($"Offer downloaded to {outPath}");
                return 0;
            }
            case "stream-replay":
            {
                var annexB = await File.ReadAllBytesAsync(h264File!);
                var report = await client.StreamH264Async(annexB, fps, bandwidthKbps, ackWindow, maxFrames);
                var json = JsonSerializer.Serialize(report, CreateJsonOptions());
                Console.WriteLine(json);
                if (!string.IsNullOrEmpty(jsonOut))
                {
                    await File.WriteAllTextAsync(jsonOut, json);
                }

                return 0;
            }
            default:
                PrintUsage();
                return 2;
        }
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"Virtual phone operation failed: {error.Message}");
        return 1;
    }
}

// 对已升序排列的样本序列采用线性插值计算指定分位数（percentile 取值 0.0 至 1.0）。
static double PercentileOfSorted(List<double> sortedSamples, double percentile)
{
    if (sortedSamples.Count == 0)
    {
        return 0;
    }

    var rank = percentile * (sortedSamples.Count - 1);
    var lower = (int)Math.Floor(rank);
    var upper = (int)Math.Ceiling(rank);
    if (lower == upper)
    {
        return sortedSamples[lower];
    }

    var weight = rank - lower;
    return sortedSamples[lower] + (sortedSamples[upper] - sortedSamples[lower]) * weight;
}

// 校验候选地址是否为合法单播 IPv4 地址（首字节位于 1..223，排除 0.0.0.0 未指定地址与 224.0.0.0/4 组播及保留段）。
static bool IsUnicastIpv4(IPAddress candidate) =>
    candidate.AddressFamily == AddressFamily.InterNetwork &&
    candidate.GetAddressBytes()[0] is > 0 and < 224;

static void PrintUsage() => Console.WriteLine(
    "Usage:\n" +
    "  HongChuangLink.Probe --host <unicast IPv4> --port <1-65535> [--certificate-ip <unicast IPv4>]\n" +
    "  HongChuangLink.Probe --inspect-h264 <file.h264> [--max-frames <n>] [--bmp <out.bmp>] [--json <out.json>]\n" +
#if DEBUG
    "  HongChuangLink.Probe --trust-matrix-host --host <unicast IPv4> --port <0-65535> [--matrix-input-out <path.json>]\n" +
#endif
    "  HongChuangLink.Probe --crash-enumerate [--json <out.json>]\n" +
    "  HongChuangLink.Probe --key-tier [--state <dir>] [--keep]\n" +
    "  HongChuangLink.Probe --tcp-bench-server --host <unicast IPv4> --port <1-65535> [--once] [--loop]\n" +
    "  HongChuangLink.Probe --tcp-bench-client --host <unicast IPv4> --port <1-65535> [--bytes <n>] [--json <out.json>]\n" +
    "  HongChuangLink.Probe --offline-play-h264 <file.h264> [--max-frames <n>] [--json <out.json>]\n" +
    "  HongChuangLink.Probe --virtual-phone send-message --state <state.json> --text <text>\n" +
    "  HongChuangLink.Probe --virtual-phone upload --state <state.json> --file <path>\n" +
    "  HongChuangLink.Probe --virtual-phone download-offer --state <state.json> --out <path>\n" +
    "  HongChuangLink.Probe --virtual-phone stream-replay --state <state.json> --h264 <file.h264> [--fps <n>] [--bandwidth-kbps <n>] [--ack-window true|false] [--max-frames <n>] [--json <out.json>]\n" +
    "  HongChuangLink.Probe --run-benchmarks --out <dir> [--rounds <n>] [--only <e1,e2,...>] [--max-in-flight <n>]");

// 运行全套可单机复现的多轮性能、崩溃一致性与弱网拥塞流控基准采集套件。
static async Task<int> RunBenchmarkSuiteCliAsync(string[] args)
{
    string? outDir = null;
    var rounds = 5;
    var maxInFlight = 4;
    HashSet<string>? only = null;
    for (var i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--out" when i + 1 < args.Length:
                outDir = args[++i];
                break;
            case "--rounds" when i + 1 < args.Length && int.TryParse(args[i + 1], out var r) && r > 0:
                rounds = r;
                i++;
                break;
            case "--max-in-flight" when i + 1 < args.Length && int.TryParse(args[i + 1], out var w) && w > 0:
                maxInFlight = w;
                i++;
                break;
            case "--only" when i + 1 < args.Length:
                only = args[++i]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => s.ToLowerInvariant())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                break;
            default:
                Console.Error.WriteLine($"Unrecognized option: {args[i]}");
                PrintUsage();
                return 2;
        }
    }

    if (string.IsNullOrWhiteSpace(outDir))
    {
        PrintUsage();
        return 2;
    }

    return await BenchmarkSuiteRunner.RunAllAsync(outDir, rounds, only: only, maxInFlightWindow: maxInFlight);
}

// E11 崩溃注入子进程内部入口：写入指定分块后保持句柄打开并阻塞等待父进程强制终止。
static async Task<int> RunE11CrashWorkerCliAsync(string[] args)
{
    string? root = null;
    var totalChunks = 12;
    var commitInterval = 4;
    var chunksBeforeCrash = 7;
    for (var i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--root" when i + 1 < args.Length:
                root = args[++i];
                break;
            case "--total-chunks" when i + 1 < args.Length && int.TryParse(args[i + 1], out var tc) && tc > 0:
                totalChunks = tc;
                i++;
                break;
            case "--commit-interval" when i + 1 < args.Length && int.TryParse(args[i + 1], out var ci) && ci > 0:
                commitInterval = ci;
                i++;
                break;
            case "--chunks-before-crash" when i + 1 < args.Length && int.TryParse(args[i + 1], out var cb) && cb > 0:
                chunksBeforeCrash = cb;
                i++;
                break;
            default:
                Console.Error.WriteLine($"Unrecognized --e11-crash-worker option: {args[i]}");
                return 2;
        }
    }

    if (string.IsNullOrWhiteSpace(root) || chunksBeforeCrash > totalChunks)
    {
        Console.Error.WriteLine("Invalid --e11-crash-worker arguments.");
        return 2;
    }

    return await BenchmarkSuiteRunner.RunE11CrashWorkerAsync(root, totalChunks, commitInterval, chunksBeforeCrash, CancellationToken.None);
}

static JsonSerializerOptions CreateJsonOptions() => new(JsonSerializerDefaults.Web);
