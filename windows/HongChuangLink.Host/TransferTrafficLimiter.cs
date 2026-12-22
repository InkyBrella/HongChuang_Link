using System.Diagnostics;

namespace HongChuangLink.Host;

/// <summary>
/// Token-bucket rate limiter that constrains cross-plane file-transfer traffic (uploads and downloads)
/// while one or more silent screen-mirroring sessions are active on the same Wi-Fi link. Left unthrottled,
/// bulk transfers would monopolize the wireless transmit queue and cause bufferbloat, which inflates
/// latency for the latency-sensitive screen media plane. Callers consume tokens before transferring each
/// block of bytes; when the bucket is exhausted the consumer awaits outside the lock so no thread is ever
/// blocked while holding shared state.
/// </summary>
public sealed class TransferTrafficLimiter
{
    /// <summary>Sustainable transfer rate used when no explicit rate has been configured (8 MiB per second).</summary>
    public const long DefaultRateBytesPerSecond = 8L * 1024 * 1024;

    /// <summary>Lowest transfer rate accepted by <see cref="Configure"/> (256 KiB per second).</summary>
    public const long MinRateBytesPerSecond = 256L * 1024;

    /// <summary>Highest transfer rate accepted by <see cref="Configure"/> (256 MiB per second).</summary>
    public const long MaxRateBytesPerSecond = 256L * 1024 * 1024;

    private readonly object _gate = new();
    private bool _enabled = true;
    private long _rateBytesPerSecond = DefaultRateBytesPerSecond;
    private long _bucketCapacityBytes = Math.Clamp(DefaultRateBytesPerSecond / 4, 64 * 1024, 2 * 1024 * 1024);
    private double _tokens;
    private long _lastRefillTimestamp;
    private int _activeScreenSessions;

    /// <summary>Gets a value indicating whether throttling is switched on. Updated through <see cref="Configure"/>. Defaults to <see langword="true"/>.</summary>
    public bool Enabled => Volatile.Read(ref _enabled);

    /// <summary>Gets the currently configured sustainable transfer rate in bytes per second.</summary>
    public long RateBytesPerSecond => Volatile.Read(ref _rateBytesPerSecond);

    /// <summary>Gets the number of screen-mirroring sessions currently registered via <see cref="BeginScreenSession"/>.</summary>
    public int ActiveScreenSessions => Volatile.Read(ref _activeScreenSessions);

    /// <summary>
    /// Gets a value indicating whether transfer traffic is currently being throttled: the limiter must be
    /// enabled and at least one screen session must be active.
    /// </summary>
    public bool IsThrottlingActive => Enabled && ActiveScreenSessions > 0;

    /// <summary>
    /// Registers the start of a screen-mirroring session. The first transition from zero to one active
    /// session resets the token bucket to full capacity and re-anchors the refill timestamp so the session
    /// begins with a clean burst budget.
    /// </summary>
    public void BeginScreenSession()
    {
        lock (_gate)
        {
            if (Interlocked.Increment(ref _activeScreenSessions) == 1)
            {
                _tokens = _bucketCapacityBytes;
                _lastRefillTimestamp = Stopwatch.GetTimestamp();
            }
        }
    }

    /// <summary>
    /// Unregisters a screen-mirroring session started by <see cref="BeginScreenSession"/>. The counter is
    /// decremented atomically and never allowed to drop below zero, so unbalanced or duplicated calls are safe.
    /// </summary>
    public void EndScreenSession()
    {
        while (true)
        {
            int current = Volatile.Read(ref _activeScreenSessions);
            if (current <= 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _activeScreenSessions, current - 1, current) == current)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Updates the enabled flag and the sustainable transfer rate. The bucket capacity is set to
    /// <c>Math.Clamp(rateBytesPerSecond / 4, 64 * 1024, 2 * 1024 * 1024)</c> so a faster rate grants a larger
    /// burst allowance while staying bounded between 64 KiB and 2 MiB.
    /// </summary>
    /// <param name="enabled"><see langword="true"/> to throttle transfers while screen sessions are active; otherwise <see langword="false"/>.</param>
    /// <param name="rateBytesPerSecond">Sustainable transfer rate in bytes per second; clamped to [<see cref="MinRateBytesPerSecond"/>, <see cref="MaxRateBytesPerSecond"/>].</param>
    public void Configure(bool enabled, long rateBytesPerSecond)
    {
        rateBytesPerSecond = Math.Clamp(rateBytesPerSecond, MinRateBytesPerSecond, MaxRateBytesPerSecond);

        lock (_gate)
        {
            _enabled = enabled;
            _rateBytesPerSecond = rateBytesPerSecond;
            _bucketCapacityBytes = Math.Clamp(rateBytesPerSecond / 4, 64 * 1024, 2 * 1024 * 1024);
            _tokens = Math.Min(_tokens, _bucketCapacityBytes);
        }
    }

    /// <summary>
    /// Asynchronously consumes <paramref name="bytes"/> tokens from the bucket before transferring a data block.
    /// When throttling is inactive or the request is empty, the method completes synchronously without allocating.
    /// Otherwise the bucket is refilled for the elapsed time, the requested bytes are deducted (the balance is
    /// allowed to go negative so a single unsplit 64 KiB read block can be admitted), and the precise wait time
    /// derived from the negative balance is awaited <em>outside</em> the lock via <see cref="M:System.Threading.Tasks.Task.Delay(System.TimeSpan,System.Threading.CancellationToken)"/>.
    /// Callers therefore queue fairly without any thread ever blocking or suspending inside the lock.
    /// </summary>
    /// <param name="bytes">Number of payload bytes about to be transferred.</param>
    /// <param name="cancellationToken">Cancels the wait if the enclosing transfer is abandoned.</param>
    /// <returns>A <see cref="ValueTask"/> that completes when the transfer may proceed.</returns>
    public ValueTask ConsumeAsync(int bytes, CancellationToken cancellationToken = default)
    {
        if (bytes <= 0 || !IsThrottlingActive)
        {
            return ValueTask.CompletedTask;
        }

        TimeSpan delay;
        lock (_gate)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsedSeconds = (now - _lastRefillTimestamp) / (double)Stopwatch.Frequency;
            if (elapsedSeconds > 0)
            {
                _tokens = Math.Min(_bucketCapacityBytes, _tokens + elapsedSeconds * _rateBytesPerSecond);
                _lastRefillTimestamp = now;
            }

            _tokens -= bytes;
            double deficit = -_tokens;
            if (deficit <= 0)
            {
                return ValueTask.CompletedTask;
            }

            delay = TimeSpan.FromMilliseconds(Math.Min(deficit / _rateBytesPerSecond * 1000.0, int.MaxValue));
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return new ValueTask(Task.Delay(delay, cancellationToken));
        }

        return new ValueTask(WaitAndRefundOnCancelAsync(delay, bytes, cancellationToken));
    }

    private async Task WaitAndRefundOnCancelAsync(TimeSpan delay, int bytes, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                _tokens = Math.Min(_bucketCapacityBytes, _tokens + bytes);
            }

            throw;
        }
    }
}
