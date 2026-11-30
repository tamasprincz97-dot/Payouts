using Microsoft.EntityFrameworkCore;
using Payouts.Contracts;
using Wolverine;
using Wolverine.Attributes;

namespace Payouts.Payments;

public sealed class PaymentLog;

// Durable local messages. A provider call runs after the payment intent commits.
public sealed record CallProvider(Guid TransferId) : ICorrelatedByTransfer;

public sealed record ProviderAnswered(Guid TransferId, ProviderOutcome Outcome, string? Reference = null) : ICorrelatedByTransfer;

public static partial class PaymentHandler
{
    public static async Task<OutgoingMessages> Handle(SubmitPayment command, Envelope envelope, PaymentsDbContext db,
        TimeProvider clock, ILogger<PaymentLog> logger, CancellationToken ct) =>
        Reply(logger, envelope, command, await SubmitAsync(db, command, clock.GetUtcNow(), ct));

    public static async Task<OutgoingMessages> Handle(CancelPayment command, Envelope envelope, PaymentsDbContext db,
        TimeProvider clock, ILogger<PaymentLog> logger, CancellationToken ct) =>
        Reply(logger, envelope, command, await CancelAsync(db, command, clock.GetUtcNow(), ct));

    // No transaction: the claim commits by itself, so none is open while the provider is called.
    [NonTransactional]
    public static async Task<OutgoingMessages> Handle(CallProvider message, Envelope envelope, PaymentsDbContext db,
        IPaymentProvider provider, ProviderSettings settings, TimeProvider clock, ILogger<PaymentLog> logger, CancellationToken ct) =>
        Reply(logger, envelope, message, await CallAsync(db, provider, settings, message.TransferId, clock, logger, ct));

    // The outbox commits the reply or next check with the payment update.
    public static async Task<OutgoingMessages> Handle(ProviderAnswered message, Envelope envelope, PaymentsDbContext db,
        ProviderSettings settings, ILogger<PaymentLog> logger, CancellationToken ct)
    {
        var (reply, checkIn) = await StoreAsync(db, settings, message, ct);
        var messages = Reply(logger, envelope, message, reply);
        if (checkIn is { } delay)
            messages.Delay(new CallProvider(message.TransferId), delay);
        return messages;
    }

    /// <returns>A <see cref="CallProvider"/> for a new payment, the stored reply for a final one, null for an open one.</returns>
    public static async Task<ICorrelatedByTransfer?> SubmitAsync(PaymentsDbContext db, SubmitPayment command, DateTimeOffset now,
        CancellationToken ct)
    {
        // ON CONFLICT DO NOTHING: a competing insert waits for the other transaction, then loses quietly.
        var requested = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO payments (transfer_id, status, beneficiary, amount, created_at, check_attempts)
            VALUES ({command.TransferId}, 'Requested', {command.Beneficiary}, {command.Amount}, {now}, 0)
            ON CONFLICT (transfer_id) DO NOTHING
            """, ct) == 1;
        return requested ? new CallProvider(command.TransferId) : (await FindAsync(db, command.TransferId, ct))!.ToReply();
    }

    /// <returns>The reply if the cancel is decided here or the payment is final, otherwise a <see cref="CallProvider"/>.</returns>
    public static async Task<ICorrelatedByTransfer?> CancelAsync(PaymentsDbContext db, CancelPayment command, DateTimeOffset now,
        CancellationToken ct)
    {
        var id = command.TransferId;
        // No payment yet, or one the provider was never called for: the cancel wins here and the provider never hears of it.
        var cancelled = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO payments (transfer_id, status, created_at, check_attempts)
            VALUES ({id}, 'Cancelled', {now}, 0)
            ON CONFLICT (transfer_id) DO UPDATE SET status = 'Cancelled'
            WHERE payments.status = 'Requested' AND payments.call_started_at IS NULL
            """, ct) == 1;
        if (cancelled)
            return new PaymentCancelled(id);

        // The provider may have the payment, so only it can say whether the cancel worked.
        var open = await db.Database.ExecuteSqlAsync($"""
            UPDATE payments SET cancel_requested_at = COALESCE(cancel_requested_at, {now})
            WHERE transfer_id = {id} AND status IN ('Requested', 'Unknown')
            """, ct) == 1;
        return open ? new CallProvider(id) : (await FindAsync(db, id, ct))!.ToReply();
    }

    public static async Task<ICorrelatedByTransfer?> CallAsync(PaymentsDbContext db, IPaymentProvider provider,
        ProviderSettings settings, Guid transferId, TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        // Only the handler that sets call_started_at can submit without checking the provider first.
        var now = clock.GetUtcNow();
        var claimed = await db.Payments.FromSql($"""
            UPDATE payments SET call_started_at = {now}
            WHERE transfer_id = {transferId} AND status = 'Requested' AND call_started_at IS NULL
            RETURNING *
            """).AsNoTracking().ToListAsync(ct);
        var payment = claimed.SingleOrDefault() ?? await FindAsync(db, transferId, ct);
        if (payment is null || payment.IsFinal)
            return payment?.ToReply();

        Task<ProviderAnswer> SubmitToProviderAsync() => provider.SubmitAsync(transferId, payment.Beneficiary!, payment.Amount!.Value, ct);
        ProviderAnswer answer;
        try
        {
            if (payment.CancelRequestedAt is not null)
                answer = await provider.CancelAsync(transferId, ct);
            else if (claimed.Count == 1)
                answer = await SubmitToProviderAsync();
            else
            {
                answer = await provider.GetAsync(transferId, ct);
                // A missing key after expiry could belong to a payment the provider already made.
                if (answer.Outcome == ProviderOutcome.NotFound && payment.CallStartedAt is { } started
                    && settings.IdempotencyWindow - (clock.GetUtcNow() - started) > settings.CallTimeout)
                    answer = await SubmitToProviderAsync();
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // After a timeout or a 5xx the request may still have arrived, so the outcome is unknown.
            LogProviderFailed(logger, transferId, e);
            answer = new(ProviderOutcome.Unknown);
        }
        return new ProviderAnswered(transferId, answer.Outcome, answer.Reference);
    }

    /// <summary>Stores one answer. The caller's transaction also holds the reply and the next check.</summary>
    /// <returns>The stored reply once the payment is final. Otherwise how long to wait before the next check, if any.</returns>
    public static async Task<(ICorrelatedByTransfer? Reply, TimeSpan? CheckIn)> StoreAsync(PaymentsDbContext db,
        ProviderSettings settings, ProviderAnswered answer, CancellationToken ct)
    {
        var transferId = answer.TransferId;
        var status = answer.Outcome switch
        {
            ProviderOutcome.Accepted when !string.IsNullOrWhiteSpace(answer.Reference) => PaymentStatus.Accepted,
            ProviderOutcome.Rejected => PaymentStatus.Rejected,
            ProviderOutcome.Cancelled => PaymentStatus.Cancelled,
            _ => PaymentStatus.Unknown,
        };
        var reason = status == PaymentStatus.Rejected ? nameof(PaymentRejectionReason.BeneficiaryRejected) : null;
        // Write-once: an open payment takes the answer, a final one keeps what it has (a repeated or late answer).
        await db.Database.ExecuteSqlAsync($"""
            UPDATE payments SET status = {status.ToString()},
                bank_reference = {(status == PaymentStatus.Accepted ? answer.Reference : null)}, reason = {reason},
                check_attempts = check_attempts + 1
            WHERE transfer_id = {transferId} AND status IN ('Requested', 'Unknown')
            """, ct);

        var stored = (await FindAsync(db, transferId, ct))!;
        if (stored.IsFinal)
            return (stored.ToReply(), null);
        // Once a cancel is waiting, the saga resends it with its own backoff and each resend asks again.
        var checkAgain = stored.CancelRequestedAt is null && stored.CheckAttempts <= settings.MaxChecks;
        return (null, checkAgain ? settings.DelayForCheck(stored.CheckAttempts) : null);
    }

    private static Task<Payment?> FindAsync(PaymentsDbContext db, Guid transferId, CancellationToken ct) =>
        db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.TransferId == transferId, ct);

    private static OutgoingMessages Reply(ILogger logger, Envelope envelope, ICorrelatedByTransfer command, ICorrelatedByTransfer? reply)
    {
        LogHandled(logger, command.TransferId, envelope.Id, command.GetType().Name, reply?.GetType().Name ?? "none");
        return reply is null ? [] : [reply];
    }

    [LoggerMessage(EventId = 3001, Level = LogLevel.Information,
        Message = "Transfer {TransferId}: handled {MessageType} {MessageId}, reply {ReplyType}")]
    private static partial void LogHandled(ILogger logger, Guid transferId, Guid messageId, string messageType, string replyType);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Warning,
        Message = "Transfer {TransferId}: the provider call failed, outcome unknown")]
    private static partial void LogProviderFailed(ILogger logger, Guid transferId, Exception exception);
}
