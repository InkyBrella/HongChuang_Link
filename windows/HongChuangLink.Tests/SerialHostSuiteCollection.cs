using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 串行宿主集成测试集合定义，禁用并行化以防止多个 Kestrel 宿主、CNG/TPM 容器及临时目录文件锁测试并发争抢资源。
/// </summary>
[CollectionDefinition("SerialHostSuite", DisableParallelization = true)]
public sealed class SerialHostSuiteCollection;
