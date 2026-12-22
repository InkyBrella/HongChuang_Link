using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HongChuangLink.Core;
using HongChuangLink.Host;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 验证 P4.5-C 桌面端网卡智能分类与虚拟/代理降权排序、宿主启动失败中文原因分类，
/// 以及崩溃遗留孤儿叶证书 CNG 容器账本自动清扫与正常退出零残留机制。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class P45CDesktopResilienceTests
{
    /// <summary>
    /// 运行 P4.5-C 桌面端网卡分类降权、宿主启动失败中文诊断与孤儿叶证书 CNG 容器自动清扫全量测试。
    /// </summary>
    [Fact]
    public void NetworkInterfaceClassificationStartFailureDiagnosticsAndOrphanCngSweep()
    {
        Run();
    }

    /// <summary>
    /// 同步执行全部 P4.5-C 桌面端健壮性内部单元测试。
    /// </summary>
    internal static void Run()
    {
        VerifyNetworkInterfaceClassificationAndSorting();
        VerifyStartFailureClassification();
        VerifyOrphanLeafContainerSweep();
        VerifyEphemeralDiscoveryPairedDeduplication();

        var cngNote = OperatingSystem.IsWindows()
            ? "orphan CNG leaf container sweep verified"
            : "non-Windows CNG no-op guard verified (Windows CNG sweep skipped)";
        Console.WriteLine(
            $"PASS: P4.5-C network interface classification/demotion, start-failure diagnostics, and {cngNote}.");
    }

    /// <summary>
    /// 异步包装入口，便于与异步测试管线统一衔接。
    /// </summary>
    internal static Task RunAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Run();
        return Task.CompletedTask;
    }

    private static void VerifyNetworkInterfaceClassificationAndSorting()
    {
        var loopback = NetworkInterfaceClassifier.ClassifyAddress(
            "Loopback Pseudo-Interface 1",
            "Software Loopback Interface 1",
            NetworkInterfaceType.Loopback,
            IPAddress.Loopback,
            hasIpv4Gateway: false);
        Assert(loopback.IpAddress == "127.0.0.1" &&
               loopback.IsVirtualOrTunnel &&
               loopback.SortPriority == 3 &&
               loopback.DisplayLabel == "本机回环 (127.0.0.1) [仅本机测试]" &&
               loopback.ToString() == loopback.DisplayLabel,
            $"回环网卡分类不符合预期：{loopback}");

        var clashTun = NetworkInterfaceClassifier.ClassifyAddress(
            "Clash TUN",
            "Meta Tunnel Adapter",
            NetworkInterfaceType.Tunnel,
            IPAddress.Parse("198.18.0.1"),
            hasIpv4Gateway: true);
        Assert(clashTun.IsVirtualOrTunnel &&
               clashTun.SortPriority == 2 &&
               clashTun.DisplayLabel == "Clash TUN (198.18.0.1) [虚拟/代理]",
            $"Clash TUN 虚拟代理网卡即使带网关也应降权至优先级 2：{clashTun}");

        var fakeIpPlainName = NetworkInterfaceClassifier.ClassifyAddress(
            "以太网 5",
            "Generic Adapter",
            NetworkInterfaceType.Ethernet,
            IPAddress.Parse("198.19.10.2"),
            hasIpv4Gateway: true);
        Assert(fakeIpPlainName.IsVirtualOrTunnel && fakeIpPlainName.SortPriority == 2,
            "198.18.0.0/15 Fake-IP 网段应自动识别为虚拟/代理网卡。");

        var tailscaleCgnat = NetworkInterfaceClassifier.ClassifyAddress(
            "Tailscale",
            "Tailscale Tunnel",
            NetworkInterfaceType.Ethernet,
            IPAddress.Parse("100.96.12.8"),
            hasIpv4Gateway: false);
        Assert(tailscaleCgnat.IsVirtualOrTunnel &&
               tailscaleCgnat.SortPriority == 2 &&
               tailscaleCgnat.DisplayLabel.Contains("[虚拟/代理]", StringComparison.Ordinal),
            $"Tailscale 100.64.0.0/10 虚拟组网网卡应标为虚拟并保留可选：{tailscaleCgnat}");

        var nonCgnatPublic = NetworkInterfaceClassifier.ClassifyAddress(
            "以太网 3",
            "Intel(R) Ethernet Controller",
            NetworkInterfaceType.Ethernet,
            IPAddress.Parse("100.63.255.10"),
            hasIpv4Gateway: false);
        Assert(!nonCgnatPublic.IsVirtualOrTunnel && nonCgnatPublic.SortPriority == 1,
            "100.64.0.0/10 范围外的普通物理网卡不应误判为虚拟组网段。");

        var wslAdapter = NetworkInterfaceClassifier.ClassifyAddress(
            "vEthernet (WSL)",
            "Hyper-V Virtual Ethernet Adapter",
            NetworkInterfaceType.Ethernet,
            IPAddress.Parse("172.24.80.1"),
            hasIpv4Gateway: false);
        Assert(wslAdapter.IsVirtualOrTunnel &&
               wslAdapter.SortPriority == 2 &&
               wslAdapter.DisplayLabel == "vEthernet (WSL) (172.24.80.1) [虚拟/代理]",
            $"WSL 虚拟交换机分类不符合预期：{wslAdapter}");

        var vmnet8 = NetworkInterfaceClassifier.ClassifyAddress(
            "VMware Network Adapter VMnet8",
            "VMware Virtual Ethernet Adapter for VMnet8",
            NetworkInterfaceType.Ethernet,
            IPAddress.Parse("192.168.137.1"),
            hasIpv4Gateway: false);
        Assert(vmnet8.IsVirtualOrTunnel &&
               vmnet8.SortPriority == 2 &&
               vmnet8.DisplayLabel.StartsWith("VMware Network Adapter VMnet…", StringComparison.Ordinal) &&
               vmnet8.DisplayLabel.EndsWith("(192.168.137.1) [虚拟/代理]", StringComparison.Ordinal),
            $"超 28 字符的 VMware 网卡名应截断并标记虚拟：{vmnet8}");

        var secondaryLan = NetworkInterfaceClassifier.ClassifyAddress(
            "以太网",
            "Realtek PCIe GbE Family Controller",
            NetworkInterfaceType.Ethernet,
            IPAddress.Parse("192.168.50.10"),
            hasIpv4Gateway: false);
        Assert(!secondaryLan.IsVirtualOrTunnel &&
               secondaryLan.SortPriority == 1 &&
               secondaryLan.DisplayLabel == "以太网 (192.168.50.10)",
            $"无网关物理网卡应归为次选优先级 1：{secondaryLan}");

        var primaryWlan = NetworkInterfaceClassifier.ClassifyAddress(
            "WLAN",
            "Intel(R) Wi-Fi 6E AX211 160MHz",
            NetworkInterfaceType.Wireless80211,
            IPAddress.Parse("192.168.1.25"),
            hasIpv4Gateway: true);
        Assert(!primaryWlan.IsVirtualOrTunnel &&
               primaryWlan.SortPriority == 0 &&
               primaryWlan.DisplayLabel == "WLAN (192.168.1.25)",
            $"带默认网关的物理 WLAN 网卡应归为首选优先级 0：{primaryWlan}");

        // 故意按逆序与重复项输入，检验排序与去重规则
        var sorted = NetworkInterfaceClassifier.SortAndDeduplicate(
        [
            loopback,
            vmnet8,
            wslAdapter,
            clashTun,
            secondaryLan,
            primaryWlan,
            clashTun
        ]);

        Assert(sorted.Count == 6, $"去重后应包含 6 个候选项，实际为 {sorted.Count}。");
        Assert(sorted[0].IpAddress == "192.168.1.25",
            $"物理带网关 WLAN (192.168.1.25) 必须排在首位，实际首位为 {sorted[0].DisplayLabel}。");
        Assert(sorted[1].IpAddress == "192.168.50.10",
            $"无网关物理网卡应排在虚拟网卡之前，实际第二位为 {sorted[1].DisplayLabel}。");
        Assert(sorted[2].IsVirtualOrTunnel && sorted[3].IsVirtualOrTunnel && sorted[4].IsVirtualOrTunnel,
            "Clash TUN、vEthernet (WSL) 与 VMware VMnet8 均应排在物理局域网网卡之后、回环之前。");
        Assert(sorted[^1].IpAddress == "127.0.0.1",
            $"本机回环 127.0.0.1 必须排在候选列表末尾，实际末尾为 {sorted[^1].DisplayLabel}。");

        var systemCandidates = NetworkInterfaceClassifier.GetSystemCandidateInterfaces();
        Assert(systemCandidates.Count >= 1 && systemCandidates[^1].IpAddress == "127.0.0.1",
            "系统活动网卡枚举应至少包含末尾的 127.0.0.1 回环兜底项。");
    }

    private static void VerifyStartFailureClassification()
    {
        var bindAddress = IPAddress.Parse("192.168.1.25");

        var nestedInUse = new IOException(
            "Failed to bind to address https://192.168.1.25:8443: address already in use.",
            new SocketException((int)SocketError.AddressAlreadyInUse));
        var (inUseTitle, inUseDetail) = NetworkInterfaceClassifier.ClassifyHostStartFailure(bindAddress, 8443, nestedInUse);
        Assert(inUseTitle == "端口已被占用" &&
               inUseDetail.Contains("8443", StringComparison.Ordinal) &&
               inUseDetail.Contains("换用备用端口", StringComparison.Ordinal),
            $"端口占用异常分类不符合预期：{inUseTitle} / {inUseDetail}");

        var cnMessageInUse = new InvalidOperationException("通常每个套接字地址(协议/网络地址/端口)只允许使用一次。");
        var (cnTitle, _) = NetworkInterfaceClassifier.ClassifyHostStartFailure(bindAddress, 8443, cnMessageInUse);
        Assert(cnTitle == "端口已被占用", "中文套接字占用错误消息应识别为端口已被占用。");

        var notAvailable = new SocketException((int)SocketError.AddressNotAvailable);
        var (addrTitle, addrDetail) = NetworkInterfaceClassifier.ClassifyHostStartFailure(bindAddress, 8443, notAvailable);
        Assert(addrTitle == "所选网卡地址不可用" &&
               addrDetail.Contains("192.168.1.25", StringComparison.Ordinal),
            $"网卡地址不可用分类不符合预期：{addrTitle} / {addrDetail}");

        var accessDenied = new SocketException((int)SocketError.AccessDenied);
        var (deniedTitle, deniedDetail) = NetworkInterfaceClassifier.ClassifyHostStartFailure(bindAddress, 8443, accessDenied);
        Assert(deniedTitle == "端口访问权限受限" &&
               deniedDetail.Contains("8444–8460", StringComparison.Ordinal),
            $"端口权限受限分类不符合预期：{deniedTitle} / {deniedDetail}");

        var genericError = new InvalidOperationException("模拟未知故障");
        var (genericTitle, genericDetail) = NetworkInterfaceClassifier.ClassifyHostStartFailure(bindAddress, 8443, genericError);
        Assert(genericTitle == "连接服务启动失败" &&
               genericDetail.Contains("模拟未知故障", StringComparison.Ordinal),
            $"通用启动异常分类不符合预期：{genericTitle} / {genericDetail}");
    }

    private static void VerifyOrphanLeafContainerSweep()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"hcl-p45c-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert(ProbeIdentity.SweepOrphanLeafContainers(tempRoot) == 0,
                    "非 Windows 平台调用 SweepOrphanLeafContainers 应安全返回 0。");
                return;
            }

            VerifyOrphanLeafContainerSweepWindowsCore(tempRoot);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyOrphanLeafContainerSweepWindowsCore(string stateDirectory)
    {
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        var orphanKeyName = $"hcl-p45c-orphan-leaf-{Guid.NewGuid():N}";
        var missingKeyName = $"hcl-p45c-missing-leaf-{Guid.NewGuid():N}";
        string? firstLeafContainer = null;
        string? secondLeafContainer = null;
        string? thirdLeafContainer = null;

        try
        {
            // 创建一个真实的软件 CNG 密钥容器且不调用 Delete()，模拟上次进程崩溃遗留的孤儿叶证书容器
            using (var createdOrphan = CngKey.Create(
                       CngAlgorithm.ECDsaP256,
                       orphanKeyName,
                       new CngKeyCreationParameters
                       {
                           Provider = provider,
                           KeyUsage = CngKeyUsages.Signing,
                           ExportPolicy = CngExportPolicies.None
                       }))
            {
                Assert(createdOrphan.KeyName == orphanKeyName, "临时孤儿测试 CNG 容器创建失败。");
            }

            Assert(CngKey.Exists(orphanKeyName, provider), "模拟崩溃遗留的孤儿 CNG 容器在清扫前应存在。");

            var identityDir = Path.Combine(stateDirectory, "identity");
            Directory.CreateDirectory(identityDir);
            var ledgerPath = Path.Combine(identityDir, "active-leaf-cng.txt");
            File.WriteAllText(ledgerPath, $"\n  {orphanKeyName}  \n{missingKeyName}\n\n", Encoding.UTF8);

            var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
            using (var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDirectory, clock))
            {
                Assert(!CngKey.Exists(orphanKeyName, provider),
                    "CreateOrLoadPersistent 启动时应自动根据账本清扫上次崩溃遗留的孤儿 CNG 容器。");

                firstLeafContainer = ReadCngContainerName(identity.ServerCertificate);
                Assert(!string.IsNullOrWhiteSpace(firstLeafContainer) &&
                       CngKey.Exists(firstLeafContainer, provider),
                    "新签发的持久化宿主叶证书应持有有效的软件 CNG 容器且未被误删。");
                Assert(File.Exists(ledgerPath), "持久化身份存活期间应维护 active-leaf-cng.txt 账本。");
                var initialLedgerText = File.ReadAllText(ledgerPath, Encoding.UTF8);
                Assert(initialLedgerText.Contains(firstLeafContainer!, StringComparison.Ordinal) &&
                       !initialLedgerText.Contains(orphanKeyName, StringComparison.Ordinal),
                    "账本应仅包含当前存活叶证书容器，不再包含已清扫的孤儿容器。");

                // 第一次轮换：firstLeafContainer 退居 _previousServerCertificate，secondLeafContainer 成为当前证书
                clock.Advance(ProbeIdentity.ServerCertificateLifetime);
                var secondCert = identity.GetCurrentServerCertificate();
                secondLeafContainer = ReadCngContainerName(secondCert);
                Assert(!string.IsNullOrWhiteSpace(secondLeafContainer) &&
                       !string.Equals(firstLeafContainer, secondLeafContainer, StringComparison.Ordinal) &&
                       CngKey.Exists(secondLeafContainer, provider),
                    "轮换重签后应生成新的叶证书 CNG 容器。");

                // 第二次轮换：firstLeafContainer 正式退役并被删除，仅保留 second 与 third
                clock.Advance(ProbeIdentity.ServerCertificateLifetime);
                var thirdCert = identity.GetCurrentServerCertificate();
                thirdLeafContainer = ReadCngContainerName(thirdCert);
                Assert(!string.IsNullOrWhiteSpace(thirdLeafContainer) &&
                       CngKey.Exists(thirdLeafContainer, provider),
                    "第二次轮换重签后应生成第三个叶证书 CNG 容器。");
                Assert(!CngKey.Exists(firstLeafContainer!, provider),
                    "退役超过一轮的旧叶证书 CNG 容器应在轮换时被释放删除。");
            }

            // 正常 Dispose() 后所有存活过的叶证书容器与账本均应零残留
            if (!string.IsNullOrWhiteSpace(firstLeafContainer))
            {
                Assert(!CngKey.Exists(firstLeafContainer, provider), "Dispose 后首个叶证书容器不应残留。");
            }

            if (!string.IsNullOrWhiteSpace(secondLeafContainer))
            {
                Assert(!CngKey.Exists(secondLeafContainer, provider), "Dispose 后轮换叶证书容器不应残留。");
            }

            if (!string.IsNullOrWhiteSpace(thirdLeafContainer))
            {
                Assert(!CngKey.Exists(thirdLeafContainer, provider), "Dispose 后当前叶证书容器不应残留。");
            }

            Assert(!File.Exists(ledgerPath), "ProbeIdentity 正常 Dispose 后应自动清理 active-leaf-cng.txt 账本文件。");
            Assert(ProbeIdentity.SweepOrphanLeafContainers(stateDirectory) == 0,
                "正常关闭退出后再次执行清扫应返回 0。");
        }
        finally
        {
            TryDeleteSoftwareKey(orphanKeyName);
            TryDeleteSoftwareKey(firstLeafContainer);
            TryDeleteSoftwareKey(secondLeafContainer);
            TryDeleteSoftwareKey(thirdLeafContainer);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadCngContainerName(X509Certificate2 certificate)
    {
        using var privateKey = certificate.GetECDsaPrivateKey();
        if (privateKey is ECDsaCng ecCng && !ecCng.Key.IsEphemeral)
        {
            return ecCng.Key.KeyName;
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static void TryDeleteSoftwareKey(string? containerName)
    {
        if (string.IsNullOrWhiteSpace(containerName))
        {
            return;
        }

        try
        {
            var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
            if (CngKey.Exists(containerName, provider))
            {
                using var key = CngKey.Open(containerName, provider);
                key.Delete();
            }
        }
        catch (Exception error) when (error is CryptographicException or UnauthorizedAccessException)
        {
        }
    }

    private static void VerifyEphemeralDiscoveryPairedDeduplication()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "hcl-p45c-dedup-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tempDir);
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spki = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            using var store = new DeviceStore(tempDir);
            var added = store.AddDevice("HUAWEI Mate 60 Pro · #C0CA", "harmonyos", "100.68.8.61",
                clientInstanceId: "persistent-inst-001", publicKeySpki: spki, keyTier: DeviceStore.KeyTierHuksTee);
            Assert(added is not null, "测试配对设备注册应成功。");
            var deviceId = added!.Value.DeviceId;

            // 1. 持久 clientInstanceId 直接命中
            Assert(store.MatchesDiscoveredDevice("persistent-inst-001", "100.68.9.99", "Any Name", "harmonyos"),
                "持久 ClientInstanceId 相同的发现记录应识别为已配对。");

            // 2. 手机离线态发出临时发现 ID（hm-xxxx），同 IP 且基础型号名匹配（忽略 · #C0CA 指纹后缀）应识别为已配对
            Assert(store.MatchesDiscoveredDevice("hm-8a7b6c5d4e3f2a1b", "100.68.8.61", "HUAWEI Mate 60 Pro", "harmonyos"),
                "同 IP 且基础设备名一致的临时发现信标应识别为已配对设备。");

            // 3. 手机离线态，若 DHCP 将旧 IP 分给了另一台不同型号的新手机，则不应误过滤
            Assert(!store.MatchesDiscoveredDevice("hm-newphone9999", "100.68.8.61", "HUAWEI Pura 70", "harmonyos"),
                "离线态下同 IP 但不同型号名称的新手机不应被误判为已配对。");

            // 4. 一旦该已配对手机处于在线控制连接（IsOnline = true），同 IP 的任何临时发现信标均必须识别为已配对
            store.SetOnline(deviceId, true);
            Assert(store.MatchesDiscoveredDevice("hm-ephemeral-online", "100.68.8.61", "HarmonyOS 手机", "harmonyos"),
                "已在线手机所在 IP 发出的临时发现信标必须识别为已配对。");

            // 5. 撤销配对后，同一临时信标应恢复为未配对可发现状态
            Assert(store.Revoke(deviceId), "撤销配对设备应成功。");
            Assert(!store.MatchesDiscoveredDevice("hm-8a7b6c5d4e3f2a1b", "100.68.8.61", "HUAWEI Mate 60 Pro", "harmonyos"),
                "撤销配对后该设备应重新作为未配对设备显示。");

            // 6. 收到手机文本自动复制到剪贴板偏好默认关闭且持久化跨重启保留
            Assert(!store.AutoCopyInboundText, "AutoCopyInboundText 默认应为关闭状态。");
            Assert(store.UpdateAutoCopyInboundText(true), "首次开启 AutoCopyInboundText 应返回 true。");
            Assert(!store.UpdateAutoCopyInboundText(true), "重复设置相同 AutoCopyInboundText 值应返回 false。");
            store.UpdatePreferences(false, DeviceStore.ModeAllPaired);
            store.Dispose();

            using var reloadedStore = new DeviceStore(tempDir);
            Assert(reloadedStore.AutoCopyInboundText, "AutoCopyInboundText 开启状态应跨宿主重启持久化保留。");
            Assert(!reloadedStore.AutoScanEnabled && reloadedStore.AutoConnectMode == DeviceStore.ModeAllPaired,
                "更新其他连接偏好时不应覆盖 AutoCopyInboundText。");
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _utcTicks;

        public ManualTimeProvider(DateTimeOffset initialUtc) => _utcTicks = initialUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }
}
