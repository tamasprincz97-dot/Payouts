using Microsoft.EntityFrameworkCore;
using Wolverine;

namespace Payouts.Transfers;

/// <summary>
/// When the watchdog may fire a transfer's current timeout again. A new sequence is new work and is due at once.
/// Kept in memory: after a restart every overdue timeout is simply fired once more.
/// </summary>
public sealed class WatchdogFires(SagaTimeouts timeouts)
{
    private readonly Dictionary<Guid, (int Sequence, int Fires, DateTimeOffset NextAt)> fired = [];

    public bool IsDue(Guid transferId, int sequence, DateTimeOffset now) =>
        !fired.TryGetValue(transferId, out var last) || last.Sequence != sequence || last.NextAt <= now;

    /// <returns>How often this timeout has been fired now.</returns>
    public int Record(Guid transferId, int sequence, DateTimeOffset now)
    {
        var fires = fired.TryGetValue(transferId, out var last) && last.Sequence == sequence ? last.Fires + 1 : 1;
        fired[transferId] = (sequence, fires, now + timeouts.WatchdogRefireDelay(fires));
        return fires;
    }

    public int Count => fired.Count;

    /// <summary>Drops fire history a full cap after its next due time if it was never refreshed.</summary>
    public void Forget(DateTimeOffset now)
    {
        var moved = now - timeouts.WatchdogRefireDelay(int.MaxValue);
        foreach (var transferId in fired.Where(f => f.Value.NextAt < moved).Select(f => f.Key).ToList())
            fired.Remove(transferId);
    }
}

/// <summary>Refires overdue timeouts whose scheduled message was lost. Read-only; the saga drops duplicates.</summary>
public sealed partial class TimeoutWatchdog(IServiceScopeFactory scopes, TimeProvider clock, SagaTimeouts timeouts,
    ILogger<TimeoutWatchdog> logger) : BackgroundService
{
    private const int BatchSize = 100;
    private const int StuckAfterFires = 3;
    private readonly WatchdogFires fires = new(timeouts);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(timeouts.WatchdogInterval, clock);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { await SweepAsync(ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { LogSweepFailed(logger, e); }
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TransfersDbContext>();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var now = clock.GetUtcNow();
        var cutoff = now - timeouts.WatchdogGrace;
        // Before reading, so the memory is trimmed even when every sweep fills its batch.
        fires.Forget(now);
        var count = 0;
        (DateTimeOffset? at, Guid id) = (DateTimeOffset.MinValue, Guid.Empty);
        // Pages past timeouts that are backing off, so a batch of stuck ones can't keep newer ones waiting.
        // Each page starts after the last row read, not at an offset: rows handled meanwhile can't make it skip one.
        while (count < BatchSize)
        {
            // Null TimeoutAt means no armed timer, so this matches the filtered index.
            var overdue = await db.Transfers.AsNoTracking().TagWith("Watchdog overdue page")
                .Where(t => t.TimeoutAt < cutoff
                    && EF.Functions.GreaterThan(ValueTuple.Create(t.TimeoutAt, t.Id), ValueTuple.Create(at, id)))
                .OrderBy(t => t.TimeoutAt).ThenBy(t => t.Id).Take(BatchSize)
                .Select(t => new { t.Id, t.TimeoutSequence, t.TimeoutAt })
                .ToListAsync(ct);
            foreach (var transfer in overdue)
            {
                ct.ThrowIfCancellationRequested();
                if (count == BatchSize || !fires.IsDue(transfer.Id, transfer.TimeoutSequence, now))
                    continue;
                count++;
                LogOverdue(logger, transfer.Id, transfer.TimeoutAt);
                // Explicit options bypass TimeoutMessage self-scheduling, so this doesn't depend on the scheduler it backs up.
                await bus.PublishAsync(new TransferTimedOut(transfer.Id, transfer.TimeoutSequence, TimeSpan.Zero),
                    new DeliveryOptions { CorrelationId = transfer.Id.ToString() });
                // A slow sweep must not consume the backoff of a timeout near the end of its batch.
                if (fires.Record(transfer.Id, transfer.TimeoutSequence, clock.GetUtcNow()) == StuckAfterFires)
                    LogStuck(logger, transfer.Id, transfer.TimeoutSequence, StuckAfterFires);
            }
            if (overdue.Count < BatchSize)
                break;
            (at, id) = (overdue[^1].TimeoutAt, overdue[^1].Id);
        }
        if (count > 0)
            LogSwept(logger, count, count == BatchSize);
    }

    [LoggerMessage(EventId = 1201, Level = LogLevel.Warning,
        Message = "Transfer {TransferId}: timeout due {TimeoutAt} is overdue, firing it")]
    private static partial void LogOverdue(ILogger logger, Guid transferId, DateTimeOffset? timeoutAt);

    [LoggerMessage(EventId = 1203, Level = LogLevel.Warning,
        Message = "Timeout watchdog fired {Count} overdue timeouts (batch full: {BatchFull})")]
    private static partial void LogSwept(ILogger logger, int count, bool batchFull);

    [LoggerMessage(EventId = 1202, Level = LogLevel.Error, Message = "Timeout watchdog sweep failed")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1204, Level = LogLevel.Error,
        Message = "Transfer {TransferId}: timeout {Sequence} is still overdue after {Fires} watchdog fires, its handler keeps failing")]
    private static partial void LogStuck(ILogger logger, Guid transferId, int sequence, int fires);
}
