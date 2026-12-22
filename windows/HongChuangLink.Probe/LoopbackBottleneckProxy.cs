using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace HongChuangLink.Probe;

/// <summary>
/// 独立于发送端协程的本地回环 TCP 带宽瓶颈代理（全双工虚拟链路序列化时钟模型）：
/// 上行方向（客户端→服务端）按指定带宽（kbps）对原始 TCP 字节流执行严格的虚拟线路序列化节拍与单向传播延迟，
/// 并在代理内部维持无界链路排队队列以真实复现 Wi-Fi AP / 套接字缓冲膨胀（Bufferbloat）；
/// 下行方向（服务端→客户端）仅施加对等单向传播延迟以承载小体积 screen.ack 确认帧，避免发送端自身睡眠导致的虚假零在途帧假象。
/// </summary>
internal sealed class LoopbackBottleneckProxy : IAsyncDisposable, IDisposable
{
    private const int ChunkBytes = 4096;

    private readonly TcpListener _listener;
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly int _uplinkBandwidthKbps;
    private readonly int _oneWayPropagationMs;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private readonly object _sessionsLock = new();
    private readonly List<Task> _sessionTasks = new();
    private int _disposed;

    public int Port { get; }

    private LoopbackBottleneckProxy(TcpListener listener, string targetHost, int targetPort,
        int uplinkBandwidthKbps, int oneWayPropagationMs)
    {
        _listener = listener;
        _targetHost = targetHost;
        _targetPort = targetPort;
        _uplinkBandwidthKbps = uplinkBandwidthKbps;
        _oneWayPropagationMs = oneWayPropagationMs;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
    }

    public static LoopbackBottleneckProxy Start(string targetHost, int targetPort,
        int uplinkBandwidthKbps, int oneWayPropagationMs = 15)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHost);
        if (targetPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(targetPort));
        }

        if (uplinkBandwidthKbps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(uplinkBandwidthKbps));
        }

        if (oneWayPropagationMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(oneWayPropagationMs));
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(backlog: 8);
        return new LoopbackBottleneckProxy(listener, targetHost, targetPort, uplinkBandwidthKbps, oneWayPropagationMs);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            var sessionTask = Task.Run(() => RelayConnectionAsync(client, ct), CancellationToken.None);
            lock (_sessionsLock)
            {
                _sessionTasks.Add(sessionTask);
            }
        }
    }

    private async Task RelayConnectionAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            using var server = new TcpClient { NoDelay = true };
            try
            {
                await server.ConnectAsync(_targetHost, _targetPort, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            using var clientStream = client.GetStream();
            using var serverStream = server.GetStream();
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var uplink = RelayUplinkBottleneckAsync(clientStream, serverStream, server, connCts);
            var downlink = RelayDownlinkAsync(serverStream, clientStream, client, connCts);

            try
            {
                await Task.WhenAll(uplink, downlink).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    private async Task RelayUplinkBottleneckAsync(NetworkStream clientStream, NetworkStream serverStream,
        TcpClient server, CancellationTokenSource connCts)
    {
        var ct = connCts.Token;
        using var readerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var readerToken = readerCts.Token;
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length, long EnqueueTick)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

        var readerTask = Task.Run(async () =>
        {
            try
            {
                while (!readerToken.IsCancellationRequested)
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
                    int read;
                    try
                    {
                        read = await clientStream.ReadAsync(buffer.AsMemory(0, ChunkBytes), readerToken).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        break;
                    }

                    if (read <= 0)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        break;
                    }

                    long enqueueTick = Stopwatch.GetTimestamp();
                    if (!channel.Writer.TryWrite((buffer, read, enqueueTick)))
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        break;
                    }
                }
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        double rateBytesPerSec = _uplinkBandwidthKbps * 1000.0 / 8.0;
        long propTicks = (long)Math.Round(_oneWayPropagationMs * (Stopwatch.Frequency / 1000.0));
        long nextWireFreeTick = 0;

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    long txStart = Math.Max(item.EnqueueTick, nextWireFreeTick);
                    long serializeTicks = (long)Math.Ceiling(item.Length * Stopwatch.Frequency / rateBytesPerSec);
                    long txEnd = txStart + serializeTicks;
                    nextWireFreeTick = txEnd;
                    long deliverTick = txEnd + propTicks;

                    await WaitUntilTickAsync(deliverTick, ct).ConfigureAwait(false);
                    await serverStream.WriteAsync(item.Buffer.AsMemory(0, item.Length), ct).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(item.Buffer);
                }
            }

            TryShutdownSend(server);
        }
        catch (Exception)
        {
            connCts.Cancel();
        }
        finally
        {
            readerCts.Cancel();
            DrainPooledChannel(channel.Reader);
            await readerTask.ConfigureAwait(false);
            DrainPooledChannel(channel.Reader);
        }
    }

    private async Task RelayDownlinkAsync(NetworkStream serverStream, NetworkStream clientStream,
        TcpClient client, CancellationTokenSource connCts)
    {
        var ct = connCts.Token;
        using var readerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var readerToken = readerCts.Token;
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length, long DeliverTick)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        long propTicks = (long)Math.Round(_oneWayPropagationMs * (Stopwatch.Frequency / 1000.0));

        var readerTask = Task.Run(async () =>
        {
            try
            {
                while (!readerToken.IsCancellationRequested)
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
                    int read;
                    try
                    {
                        read = await serverStream.ReadAsync(buffer.AsMemory(0, ChunkBytes), readerToken).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        break;
                    }

                    if (read <= 0)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        break;
                    }

                    long deliverTick = Stopwatch.GetTimestamp() + propTicks;
                    if (!channel.Writer.TryWrite((buffer, read, deliverTick)))
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        break;
                    }
                }
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (propTicks > 0)
                    {
                        await WaitUntilTickAsync(item.DeliverTick, ct).ConfigureAwait(false);
                    }

                    await clientStream.WriteAsync(item.Buffer.AsMemory(0, item.Length), ct).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(item.Buffer);
                }
            }

            TryShutdownSend(client);
        }
        catch (Exception)
        {
            connCts.Cancel();
        }
        finally
        {
            readerCts.Cancel();
            DrainPooledChannel(channel.Reader);
            await readerTask.ConfigureAwait(false);
            DrainPooledChannel(channel.Reader);
        }
    }

    private static async Task WaitUntilTickAsync(long targetTick, CancellationToken ct)
    {
        while (true)
        {
            long remainingTicks = targetTick - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
            {
                return;
            }

            double remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
            if (remainingMs >= 2.0)
            {
                int delayMs = Math.Max(1, (int)Math.Floor(remainingMs));
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            else
            {
                await Task.Yield();
            }
        }
    }

    private static void DrainPooledChannel<T>(ChannelReader<(byte[] Buffer, int Length, T Meta)> reader)
    {
        while (reader.TryRead(out var leftover))
        {
            ArrayPool<byte>.Shared.Return(leftover.Buffer);
        }
    }

    private static void TryShutdownSend(TcpClient tcpClient)
    {
        try
        {
            tcpClient.Client.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch (SocketException)
        {
        }

        try
        {
            await _acceptTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        Task[] sessions;
        lock (_sessionsLock)
        {
            sessions = _sessionTasks.ToArray();
        }

        if (sessions.Length > 0)
        {
            try
            {
                await Task.WhenAll(sessions).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _cts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
