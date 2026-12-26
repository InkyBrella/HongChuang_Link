using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace HongChuangLink.App.Services;

/// <summary>
/// 资源管理器右键发送请求模型。
/// </summary>
public sealed record ShellSendRequest(string Mode, IReadOnlyList<string> Paths);

/// <summary>
/// 接收来自资源管理器右键菜单扩展（<c>HongChuangLink.ShellExt</c>）的当前用户命名管道 IPC 请求，
/// 以及冷启动场景下通过受控私有暂存文件传递的请求。
/// </summary>
public sealed class ShellSendIpcService : IDisposable
{
    public const string ModeSingle = "single";
    public const string ModeZip = "zip";
    public const string ModeSeparate = "separate";
    public const string ShellSendArgument = "--shell-send";
    public const int MaxPayloadBytes = 1024 * 1024;
    public const int MaxPathsPerRequest = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _pipeName;
    private readonly Action<ShellSendRequest> _onRequest;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _disposed;

    public ShellSendIpcService(Action<ShellSendRequest> onRequest, string? pipeName = null)
    {
        ArgumentNullException.ThrowIfNull(onRequest);
        _onRequest = onRequest;
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? BuildDefaultPipeName() : pipeName;
    }

    public string PipeName => _pipeName;

    public static string PendingRequestFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "HongChuangLink", "pending-shell-send.json");
    }

    public static string BuildDefaultPipeName()
    {
        string rawId;
        try
        {
            rawId = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        }
        catch
        {
            rawId = Environment.UserName;
        }

        var sb = new StringBuilder(rawId.Length);
        foreach (var ch in rawId)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        return $"HongChuangLink.ShellSend.{sb}";
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _listenTask is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _listenTask = Task.Run(() => ListenLoopAsync(token), token);
        }
    }

    /// <summary>
    /// 严格解析与校验右键发送 JSON 载荷；白名单过滤模式与本地常规文件路径。
    /// </summary>
    public static bool TryParseAndValidate(ReadOnlySpan<byte> utf8Json, out ShellSendRequest? request)
    {
        request = null;
        if (utf8Json.Length == 0 || utf8Json.Length > MaxPayloadBytes)
        {
            return false;
        }

        ShellSendRequest? raw;
        try
        {
            raw = JsonSerializer.Deserialize<ShellSendRequest>(utf8Json, JsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (raw is null || string.IsNullOrWhiteSpace(raw.Mode) || raw.Paths is null || raw.Paths.Count == 0)
        {
            return false;
        }

        var mode = raw.Mode.Trim().ToLowerInvariant();
        if (mode is not (ModeSingle or ModeZip or ModeSeparate))
        {
            return false;
        }

        var validPaths = new List<string>(Math.Min(raw.Paths.Count, MaxPathsPerRequest));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasDirectory = false;
        foreach (var item in raw.Paths)
        {
            if (validPaths.Count >= MaxPathsPerRequest)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(item) ||
                item.Contains('\0') ||
                !Path.IsPathFullyQualified(item))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(item);
                var attrs = File.GetAttributes(full);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (seen.Add(full))
                {
                    validPaths.Add(full);
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        hasDirectory = true;
                    }
                }
            }
            catch
            {
            }
        }

        if (validPaths.Count == 0)
        {
            return false;
        }

        // 含文件夹时必须走 ZIP 打包；纯单文件则自动收敛为 single 直通发送。
        var normalizedMode = hasDirectory
            ? ModeZip
            : (validPaths.Count == 1 ? ModeSingle : mode);
        request = new ShellSendRequest(normalizedMode, validPaths);
        return true;
    }

    /// <summary>
    /// 向指定命名管道发送一次右键请求（供外壳扩展冷启动测试或单元测试复用）。
    /// </summary>
    public static async Task<bool> TrySendAsync(
        ShellSendRequest request,
        string? pipeName = null,
        int timeoutMs = 800,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
        if (jsonBytes.Length > MaxPayloadBytes)
        {
            return false;
        }

        try
        {
            await using var client = new NamedPipeClientStream(
                ".",
                string.IsNullOrWhiteSpace(pipeName) ? BuildDefaultPipeName() : pipeName,
                PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
            var header = BitConverter.GetBytes(jsonBytes.Length);
            await client.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await client.WriteAsync(jsonBytes, cancellationToken).ConfigureAwait(false);
            await client.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 写入冷启动暂存请求文件（原子覆盖写入）。
    /// </summary>
    public static void WritePendingRequest(ShellSendRequest request, string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var targetPath = string.IsNullOrWhiteSpace(filePath) ? PendingRequestFilePath() : filePath;
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
        var tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tempPath, bytes);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    /// <summary>
    /// 读取并立即删除冷启动暂存请求文件；不存在或内容非法时返回 null。
    /// </summary>
    public static ShellSendRequest? ConsumePendingRequest(string? filePath = null)
    {
        var targetPath = string.IsNullOrWhiteSpace(filePath) ? PendingRequestFilePath() : filePath;
        try
        {
            if (!File.Exists(targetPath))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(targetPath);
            try
            {
                File.Delete(targetPath);
            }
            catch
            {
            }

            return TryParseAndValidate(bytes, out var request) ? request : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task ListenLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                var header = new byte[4];
                var readHeader = await ReadExactlyAsync(server, header, cancellationToken).ConfigureAwait(false);
                if (!readHeader)
                {
                    continue;
                }

                var length = BitConverter.ToInt32(header, 0);
                if (length <= 0 || length > MaxPayloadBytes)
                {
                    continue;
                }

                var payload = new byte[length];
                var readPayload = await ReadExactlyAsync(server, payload, cancellationToken).ConfigureAwait(false);
                if (!readPayload)
                {
                    continue;
                }

                if (TryParseAndValidate(payload, out var request) && request is not null)
                {
                    try
                    {
                        _onRequest(request);
                    }
                    catch
                    {
                        // 回调异常不得中断命名管道监听循环。
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(120, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                if (server is not null)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken)
                .ConfigureAwait(false);
            if (n <= 0)
            {
                return false;
            }

            total += n;
        }

        return true;
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cts = _cts;
            _cts = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }

            cts.Dispose();
        }
    }
}
