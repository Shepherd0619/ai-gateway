using System.Threading.Channels;
using AiGateway.Authentication;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiGateway.Usage;

internal interface IUsageSink
{
    bool TryRecord(UsageEvent usage);
}

internal sealed class UsageRecorder : BackgroundService, IUsageSink
{
    internal const int QueueCapacity = 2048;
    private const int BatchSize = 128;
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    private readonly UsageStore _store;
    private readonly UsageOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<UsageRecorder> _logger;
    private readonly Channel<UsageEvent> _queue = Channel.CreateBounded<UsageEvent>(new BoundedChannelOptions(QueueCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false
    });
    private long _lastWarningUtcTicks;

    public UsageRecorder(
        UsageStore store,
        IOptions<UsageOptions> options,
        TimeProvider timeProvider,
        ILogger<UsageRecorder> logger)
    {
        _store = store;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public bool TryRecord(UsageEvent usage)
    {
        if (_queue.Writer.TryWrite(usage))
            return true;

        WarnRateLimited("Usage analytics queue is full; dropping a record.");
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cleanupTask = CleanupLoopAsync(stoppingToken);
        try
        {
            await foreach (var first in _queue.Reader.ReadAllAsync())
            {
                var batch = new List<UsageEvent>(BatchSize) { first };
                while (batch.Count < BatchSize && _queue.Reader.TryRead(out var next))
                    batch.Add(next);

                try
                {
                    await _store.AppendAsync(batch, CancellationToken.None);
                }
                catch (Exception exception) when (IsRecoverable(exception))
                {
                    WarnRateLimited("Usage analytics write failed; dropping a batch.");
                }
            }
        }
        finally
        {
            try
            {
                await cleanupTask;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Cleanup is canceled by the host while queued records drain.
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        await base.StopAsync(cancellationToken);
    }

    private async Task CleanupLoopAsync(CancellationToken stoppingToken)
    {
        await PruneSafelyAsync(stoppingToken);
        using var timer = new PeriodicTimer(CleanupInterval, _timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await PruneSafelyAsync(stoppingToken);
    }

    private async Task PruneSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var cutoff = _timeProvider.GetUtcNow().AddDays(-_options.RetentionDays).ToUnixTimeMilliseconds();
            await _store.DeleteBeforeAsync(cutoff, cancellationToken);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            WarnRateLimited("Usage analytics retention cleanup failed.");
        }
    }

    private void WarnRateLimited(string message)
    {
        var now = _timeProvider.GetUtcNow().UtcTicks;
        var last = Interlocked.Read(ref _lastWarningUtcTicks);
        if (now - last < WarningInterval.Ticks || Interlocked.CompareExchange(ref _lastWarningUtcTicks, now, last) != last)
            return;
        _logger.LogWarning("{Message}", message);
    }

    private static bool IsRecoverable(Exception exception) => exception is not
        (OutOfMemoryException or StackOverflowException or AccessViolationException);
}
