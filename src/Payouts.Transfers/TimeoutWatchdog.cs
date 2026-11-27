using Microsoft.EntityFrameworkCore;
using Wolverine;

namespace Payouts.Transfers;

/// <summary>Refires overdue timeouts whose scheduled message was lost. Read-only; the saga drops duplicates.</summary>
public sealed partial class TimeoutWatchdog(IServiceScopeFactory scopes, TimeProvider clock, SagaTimeouts timeouts,
    ILogger<TimeoutWatchdog> logger) : BackgroundService
{
    // No paging: the oldest 100 are fired again every sweep until they move, so they can hold up newer ones.
    private const int BatchSize = 100;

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
        var cutoff = clock.GetUtcNow() - timeouts.WatchdogGrace;
        // Null TimeoutAt means no armed timer, so this matches the filtered index.
        var overdue = await db.Transfers.AsNoTracking()
            .Where(t => t.TimeoutAt < cutoff)
            .OrderBy(t => t.TimeoutAt).Take(BatchSize)
            .Select(t => new { t.Id, t.TimeoutSequence, t.TimeoutAt })
            .ToListAsync(ct);
        foreach (var transfer in overdue)
        {
            ct.ThrowIfCancellationRequested();
            LogOverdue(logger, transfer.Id, transfer.TimeoutAt);
            await bus.PublishAsync(new TransferTimedOut(transfer.Id, transfer.TimeoutSequence, TimeSpan.Zero));
        }
    }

    [LoggerMessage(EventId = 1201, Level = LogLevel.Warning,
        Message = "Transfer {TransferId}: timeout due {TimeoutAt} is overdue, firing it")]
    private static partial void LogOverdue(ILogger logger, Guid transferId, DateTimeOffset? timeoutAt);

    [LoggerMessage(EventId = 1202, Level = LogLevel.Error, Message = "Timeout watchdog sweep failed")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
