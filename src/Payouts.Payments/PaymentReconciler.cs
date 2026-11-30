using Microsoft.EntityFrameworkCore;
using Wolverine;

namespace Payouts.Payments;

/// <summary>
/// Asks the provider again about open payments that outlived their own checks. Read-only: the handlers write every answer.
/// </summary>
public sealed partial class PaymentReconciler(IServiceScopeFactory scopes, TimeProvider clock, ProviderSettings settings,
    ILogger<PaymentReconciler> logger) : BackgroundService
{
    private const int BatchSize = 100;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(settings.ReconcileInterval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await SweepAsync(ct); }
                catch (Exception e) when (!ct.IsCancellationRequested) { LogSweepFailed(logger, e); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Open payments older than their own checks can take plus one interval, least asked first.</summary>
    public static Task<List<Guid>> OverdueAsync(PaymentsDbContext db, ProviderSettings settings, DateTimeOffset now,
        CancellationToken ct)
    {
        var cutoff = now - settings.TimeForOwnChecks() - settings.ReconcileInterval;
        // Every stored answer raises check_attempts, so payments that never answer cannot starve the rest.
        return db.Payments.AsNoTracking().TagWith("Reconciler overdue payments")
            .Where(p => (p.Status == PaymentStatus.Requested || p.Status == PaymentStatus.Unknown) && p.CreatedAt < cutoff)
            .OrderBy(p => p.CheckAttempts).ThenBy(p => p.CreatedAt).ThenBy(p => p.TransferId)
            .Take(BatchSize)
            .Select(p => p.TransferId)
            .ToListAsync(ct);
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var overdue = await OverdueAsync(db, settings, clock.GetUtcNow(), ct);
        foreach (var transferId in overdue)
        {
            ct.ThrowIfCancellationRequested();
            await bus.PublishAsync(new CallProvider(transferId), new DeliveryOptions { CorrelationId = transferId.ToString() });
        }
        if (overdue.Count > 0)
            LogSwept(logger, overdue.Count, overdue.Count == BatchSize);
    }

    [LoggerMessage(EventId = 3101, Level = LogLevel.Warning,
        Message = "Payment reconciler asked the provider again about {Count} overdue payments (batch full: {BatchFull})")]
    private static partial void LogSwept(ILogger logger, int count, bool batchFull);

    [LoggerMessage(EventId = 3102, Level = LogLevel.Error, Message = "Payment reconciler sweep failed")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
