using System.ComponentModel.DataAnnotations;
using Payouts.Contracts;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Payouts.Transfers;

public enum TransferState
{
    ReservingFunds,
    SubmittingPayment,
    CancellingPayment,
    SettlingFunds,
    ReleasingFunds,
    Completed,
    Failed,
}

public enum TransferFailureReason
{
    InsufficientFunds,
    AccountNotFound,
    ReleasedBeforeReserved,
    ReservationTimedOut,
    BeneficiaryRejected,
    PaymentCancelled,
    PayoutRecovered, // an operator closed a refused settlement after getting the payout back
}

public enum TransferAttention
{
    StepExhausted, // out of resends, or past MaxResendAge
    ParticipantRefused,
}

/// <summary>Local, durable timeout. Only the one matching the transfer's current sequence applies.</summary>
public sealed record TransferTimedOut(Guid TransferId, int Sequence, TimeSpan Delay) : TimeoutMessage(Delay), ICorrelatedByTransfer;

public sealed record SagaTimeouts
{
    public const string Section = "SagaTimeouts";

    [Range(typeof(TimeSpan), "00:00:01", "1.00:00:00")]
    public TimeSpan AccountsReply { get; init; }

    [Range(typeof(TimeSpan), "00:00:01", "1.00:00:00")]
    public TimeSpan PaymentsReply { get; init; }

    [Range(1, 100)]
    public int MaxStepAttempts { get; init; } = 8;

    [Range(typeof(TimeSpan), "00:00:01", "1.00:00:00")]
    public TimeSpan MaxResendDelay { get; init; } = TimeSpan.FromMinutes(5);

    [Range(typeof(TimeSpan), "00:00:01", "30.00:00:00")]
    public TimeSpan MaxResendAge { get; init; } = TimeSpan.FromHours(1);

    [Range(typeof(TimeSpan), "00:00:01", "1.00:00:00")]
    public TimeSpan WatchdogInterval { get; init; } = TimeSpan.FromSeconds(30);

    [Range(typeof(TimeSpan), "00:00:01", "1.00:00:00")]
    public TimeSpan WatchdogGrace { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Where the resend jitter comes from, in [0, 1). Not a setting: only tests replace it.</summary>
    public Func<double> Jitter { get; init; } = Random.Shared.NextDouble;

    public TimeSpan For(TransferState state) =>
        state is TransferState.SubmittingPayment or TransferState.CancellingPayment ? PaymentsReply : AccountsReply;

    /// <summary>Reply timeout with a spread for the first retry, then capped exponential backoff.</summary>
    public TimeSpan DelayFor(TransferState state, int attempt, double jitter)
    {
        var reply = For(state);
        if (attempt == 0)
        {
            if (state is TransferState.ReservingFunds or TransferState.SubmittingPayment)
                return reply;
            var spread = reply.Ticks + (long)(reply.Ticks * jitter / 2);
            return TimeSpan.FromTicks(Math.Max(reply.Ticks, Math.Min(MaxResendDelay.Ticks, spread)));
        }
        var capped = Math.Min(MaxResendDelay.Ticks, reply.Ticks * Math.Pow(2, Math.Min(attempt, 20)));
        // Equal jitter, never below the reply timeout.
        return TimeSpan.FromTicks(Math.Max(reply.Ticks, (long)(capped / 2 * (1 + jitter))));
    }

    /// <summary>How long the watchdog leaves a timeout alone after firing it for the <paramref name="fires"/>th time.</summary>
    public TimeSpan WatchdogRefireDelay(int fires) => TimeSpan.FromTicks(Math.Max(WatchdogInterval.Ticks,
        Math.Min(MaxResendDelay.Ticks, WatchdogInterval.Ticks << Math.Min(fires, 20))));
}

/// <summary>
/// The transfer row is also its Wolverine saga. Transitions live in TransferStateMachine.cs.
/// MarkCompleted is never called: finished rows are the business record.
/// </summary>
public sealed partial class Transfer : Saga
{
    public Guid Id { get; set; }
    public Guid SourceAccountId { get; set; }
    public string Beneficiary { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public TransferState State { get; set; }
    public DateTimeOffset? TimeoutAt { get; set; }
    public int StepAttempts { get; set; }
    public TransferFailureReason? FailureReason { get; set; }
    public string? BankReference { get; set; }
    public int TimeoutSequence { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public TransferAttention? Attention { get; set; }
    public bool Inconsistent { get; set; }

    public bool IsTerminal => State is TransferState.Completed or TransferState.Failed;

    // Not called Start: Wolverine would treat that as a start handler.
    public static (Transfer Transfer, ReserveFunds Command) Create(CreateTransferRequest request, DateTimeOffset now, SagaTimeouts timeouts)
    {
        var transfer = new Transfer
        {
            // Validation already ran, so the required fields are set.
            Id = request.Id!.Value,
            SourceAccountId = request.SourceAccountId!.Value,
            Beneficiary = request.Beneficiary!,
            Amount = request.Amount,
            Currency = request.Currency!,
            State = TransferState.ReservingFunds,
            CreatedAt = now,
        };
        transfer.Enter(now, timeouts);
        return (transfer, new ReserveFunds(transfer.Id, transfer.SourceAccountId, transfer.Amount));
    }

    public bool Matches(CreateTransferRequest request) =>
        SourceAccountId == request.SourceAccountId && Beneficiary == request.Beneficiary
        && Amount == request.Amount && Currency == request.Currency;

    // Only valid right after scheduling, while UpdatedAt is still the moment the timer was armed.
    public TransferTimedOut CurrentTimeout() => new(Id, TimeoutSequence, TimeoutAt!.Value - UpdatedAt);

    /// <summary>Applies a reply or timeout and returns the next command, if any.</summary>
    public ICorrelatedByTransfer? Apply(ICorrelatedByTransfer input, DateTimeOffset now, SagaTimeouts timeouts)
    {
        if (input.TransferId != Id
            || input is TransferTimedOut { Sequence: var sequence } && (sequence != TimeoutSequence || TimeoutAt is null))
            return null;

        // Only the refusal of the command this step sent stops it; any other refusal is at most recorded below.
        if (input is FundsCommandRefused refused
            && (State, refused.Reason) is (TransferState.SettlingFunds, FundsRefusalReason.SettleWithoutReservation)
                or (TransferState.ReleasingFunds, FundsRefusalReason.ReleaseOfSettledReservation))
        {
            // Older contracts did not include a sequence. Tagged refusals only stop the attempt they belong to.
            if (refused.CommandSequence is { } sequenceOfCommand && sequenceOfCommand != TimeoutSequence)
                return null;
            Inconsistent = true;
            Flag(TransferAttention.ParticipantRefused, now);
            return null;
        }

        var before = State;
        ICorrelatedByTransfer? command = null;
        new TransferStateMachine(this, now, timeouts, next => command = next).Fire(input);
        if (State == before && ContradictsCommittedOutcome(input, before))
        {
            // Keep the committed path, just record it.
            Inconsistent = true;
            UpdatedAt = now;
        }
        return command;
    }

    // Operator actions, called from the API and never by the saga's own handlers.

    /// <summary>Sends a stopped step's command again as a fresh step. Null unless the transfer needs attention in a retrying state.</summary>
    public ICorrelatedByTransfer? Resend(DateTimeOffset now, SagaTimeouts timeouts)
    {
        // A step that is still retrying resends by itself. The resend clears the flag, so a repeat finds nothing to do.
        ICorrelatedByTransfer? command = (Attention, State) switch
        {
            (null, _) => null,
            (_, TransferState.CancellingPayment) => new CancelPayment(Id),
            (_, TransferState.SettlingFunds) => new SettleFunds(Id, TimeoutSequence + 1),
            (_, TransferState.ReleasingFunds) => new ReleaseFunds(Id, TimeoutSequence + 1),
            _ => null,
        };
        if (command is not null)
            Enter(now, timeouts);
        return command;
    }

    /// <summary>
    /// Records the outcome an operator established for a stopped transfer. <paramref name="evidence"/> is the bank's
    /// reference for Completed and the recovery's reference for Failed. False when the close is not allowed.
    /// </summary>
    public bool Close(TransferState outcome, string evidence, DateTimeOffset now)
    {
        // Only a refusal is a known disagreement. An exhausted step's outcome is unknown and must not be guessed.
        if (Attention != TransferAttention.ParticipantRefused || outcome is not (TransferState.Completed or TransferState.Failed))
            return false;
        if (outcome == TransferState.Completed)
        {
            // Completed says the bank paid. A reference other than the one the saga saw is some other payment.
            if (BankReference is not null && BankReference != evidence)
                return false;
            BankReference = evidence;
        }
        State = outcome;
        // A refused settle has no reason yet; a refused release keeps the one its compensation started with.
        FailureReason = outcome == TransferState.Completed ? null : FailureReason ?? TransferFailureReason.PayoutRecovered;
        // Inconsistent stays: the disagreement happened, even though it is now resolved.
        Attention = null;
        UpdatedAt = now;
        return true;
    }

    // Wolverine handlers. The saga, its outgoing messages and the inbox marker commit in one transaction.

    public OutgoingMessages Handle(FundsReserved reply, Envelope envelope, TimeProvider clock, SagaTimeouts timeouts, ILogger<Transfer> logger) =>
        ApplyReply(reply, envelope, clock, timeouts, logger);

    public OutgoingMessages Handle(FundsReservationFailed reply, Envelope envelope, TimeProvider clock, SagaTimeouts timeouts, ILogger<Transfer> logger) =>
        ApplyReply(reply, envelope, clock, timeouts, logger);

    public OutgoingMessages Handle(FundsReleased reply, Envelope envelope, TimeProvider clock, SagaTimeouts timeouts, ILogger<Transfer> logger) =>
        ApplyReply(reply, envelope, clock, timeouts, logger);

    public OutgoingMessages Handle(FundsSettled reply, Envelope envelope, TimeProvider clock, SagaTimeouts timeouts, ILogger<Transfer> logger) =>
        ApplyReply(reply, envelope, clock, timeouts, logger);

    public OutgoingMessages Handle(PaymentAccepted reply, Envelope envelope, TimeProvider clock, SagaTimeouts timeouts, ILogger<Transfer> logger) =>
        ApplyReply(reply, envelope, clock, timeouts, logger);

    public OutgoingMessages Handle(PaymentRejected reply, Envelope envelope, TimeProvider clock, SagaTimeouts timeouts, ILogger<Transfer> logger) =>
        ApplyReply(reply, envelope, clock, timeouts, logger);

    public OutgoingMessages Handle(FundsCommandRefused reply, Envelope envelope, TimeProvider clock, SagaTimeouts timeouts, ILogger<Transfer> logger) =>
        ApplyReply(reply, envelope, clock, timeouts, logger);

    public OutgoingMessages Handle(PaymentCancelled reply, Envelope envelope, TimeProvider clock, SagaTimeouts timeouts, ILogger<Transfer> logger) =>
        ApplyReply(reply, envelope, clock, timeouts, logger);

    public OutgoingMessages Handle(TransferTimedOut timeout, TimeProvider clock, SagaTimeouts timeouts, ILogger<Transfer> logger)
    {
        var before = State;
        var flags = (TimeoutSequence, Attention, Inconsistent);
        var command = Apply(timeout, clock.GetUtcNow(), timeouts);
        if (flags.Attention is null && Attention is { } reason)
            LogNeedsAttention(logger, Id, State, reason, "no reply", StepAttempts);
        else if (TimeoutSequence == flags.TimeoutSequence)
            LogTimeoutIgnored(logger, Id, timeout.Sequence, State);
        else
            LogTimeoutFired(logger, Id, before, State, StepAttempts);
        return MessagesAfter(command, flags, "no reply", timeouts);
    }

    // The watchdog fires an overdue timeout again anyway, so one that keeps failing can go to the dead letters.
    public static void Configure(HandlerChain chain)
    {
        if (chain.MessageType != typeof(TransferTimedOut))
            return;
        chain.OnAnyException()
            .RetryWithCooldown(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(250))
            .Then.ScheduleRetry(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30),
                TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)).WithFullJitter()
            .Then.MoveToErrorQueue();
    }

    private OutgoingMessages ApplyReply(ICorrelatedByTransfer reply, Envelope envelope, TimeProvider clock, SagaTimeouts timeouts, ILogger logger)
    {
        var replyType = reply.GetType().Name;
        var cause = (reply as FundsCommandRefused)?.Reason.ToString() ?? replyType;
        var before = State;
        var flags = (TimeoutSequence, Attention, Inconsistent);
        var command = Apply(reply, clock.GetUtcNow(), timeouts);
        if (before == State && ContradictsCommittedOutcome(reply, before))
            LogContradiction(logger, Id, envelope.Id, replyType, before);
        else if (Attention is { } reason && reason != flags.Attention)
            LogNeedsAttention(logger, Id, State, reason, cause, StepAttempts);
        else if (before != State)
            LogApplied(logger, Id, envelope.Id, replyType, before, State, "transition");
        else
            LogApplied(logger, Id, envelope.Id, replyType, before, State, "ignored");
        return MessagesAfter(command, flags, cause, timeouts);
    }

    private OutgoingMessages MessagesAfter(ICorrelatedByTransfer? command,
        (int TimeoutSequence, TransferAttention? Attention, bool Inconsistent) before, string cause, SagaTimeouts timeouts)
    {
        var messages = new OutgoingMessages();
        // Only pre-pivot commands expire; release, settle and cancel must arrive.
        if (command is SubmitPayment submit)
            messages.Add(submit.WithDeliveryOptions(new DeliveryOptions { DeliverWithin = timeouts.PaymentsReply }));
        else if (command is not null)
            messages.Add(command);
        if (TimeoutSequence != before.TimeoutSequence)
            messages.Add(CurrentTimeout());
        // Goes out with the row, so the event and the stored flag can't disagree.
        if (Attention is { } attention && attention != before.Attention)
            messages.Add(new TransferFlagged(Id, attention.ToString(), State.ToString(), cause));
        else if (Inconsistent && !before.Inconsistent)
            messages.Add(new TransferFlagged(Id, nameof(Inconsistent), State.ToString(), cause));
        return messages;
    }

    // Money moved the other way from the outcome this transfer already committed to.
    private static bool ContradictsCommittedOutcome(ICorrelatedByTransfer reply, TransferState state) => (reply, state) switch
    {
        (PaymentAccepted or FundsSettled, TransferState.ReleasingFunds or TransferState.Failed) => true,
        (FundsReleased or PaymentRejected or PaymentCancelled, TransferState.SettlingFunds or TransferState.Completed) => true,
        // A refusal of the command a retrying step never sent.
        (FundsCommandRefused { Reason: FundsRefusalReason.ReleaseOfSettledReservation }, TransferState.SettlingFunds) => true,
        (FundsCommandRefused { Reason: FundsRefusalReason.SettleWithoutReservation }, TransferState.ReleasingFunds) => true,
        _ => false,
    };

    private static TransferFailureReason ToFailureReason(ReservationFailureReason reason) => reason switch
    {
        ReservationFailureReason.InsufficientFunds => TransferFailureReason.InsufficientFunds,
        ReservationFailureReason.AccountNotFound => TransferFailureReason.AccountNotFound,
        _ => TransferFailureReason.ReleasedBeforeReserved,
    };

    private static TransferFailureReason ToFailureReason(PaymentRejectionReason _) => TransferFailureReason.BeneficiaryRejected;

    // Entering a state starts a fresh step with its own timeout.
    private void Enter(DateTimeOffset now, SagaTimeouts timeouts)
    {
        Attention = null;
        StepAttempts = 0;
        if (IsTerminal)
        {
            TimeoutAt = null;
            UpdatedAt = now;
            return;
        }
        ScheduleNextTimeout(now, timeouts);
    }

    private void Retry(DateTimeOffset now, SagaTimeouts timeouts)
    {
        StepAttempts++;
        ScheduleNextTimeout(now, timeouts);
    }

    // Nothing is resent until the expected reply arrives.
    private void Flag(TransferAttention reason, DateTimeOffset now)
    {
        Attention = reason;
        TimeoutAt = null;
        UpdatedAt = now;
    }

    private void ScheduleNextTimeout(DateTimeOffset now, SagaTimeouts timeouts)
    {
        var due = now + timeouts.DelayFor(State, StepAttempts, timeouts.Jitter());
        var deadline = CreatedAt + timeouts.MaxResendAge;
        // A resend armed before the deadline wakes up by it. A step's first command always gets its whole reply
        // window: cut short, a step entered just before the deadline would be flagged while its reply is on the way.
        if (StepAttempts > 0 && now < deadline && deadline < due)
            due = deadline;
        TimeoutAt = due;
        UpdatedAt = now;
        TimeoutSequence++;
    }

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information,
        Message = "Transfer {TransferId}: {MessageType} {MessageId} {PreviousState} -> {State} ({Disposition})")]
    private static partial void LogApplied(ILogger logger, Guid transferId, Guid messageId, string messageType,
        TransferState previousState, TransferState state, string disposition);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Error,
        Message = "Transfer {TransferId}: {MessageType} {MessageId} contradicts state {State}, flagged inconsistent")]
    private static partial void LogContradiction(ILogger logger, Guid transferId, Guid messageId, string messageType, TransferState state);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Information,
        Message = "Transfer {TransferId}: timed out, {PreviousState} -> {State} (attempt {StepAttempts})")]
    private static partial void LogTimeoutFired(ILogger logger, Guid transferId, TransferState previousState, TransferState state, int stepAttempts);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Error,
        Message = "Transfer {TransferId}: needs attention in {State}: {Attention} ({Cause}) after {StepAttempts} resends")]
    private static partial void LogNeedsAttention(ILogger logger, Guid transferId, TransferState state, TransferAttention attention,
        string cause, int stepAttempts);

    [LoggerMessage(EventId = 1006, Level = LogLevel.Debug, Message = "Transfer {TransferId}: timeout {Sequence} ignored in {State}")]
    private static partial void LogTimeoutIgnored(ILogger logger, Guid transferId, int sequence, TransferState state);
}
