using Microsoft.Extensions.Logging.Abstractions;
using Payouts.Contracts;
using Payouts.Transfers;
using Wolverine;
using Xunit;

namespace Payouts.Tests;

// The saga's state machine without hosts or Docker.
public sealed class TransferTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 18, 0, 0, TimeSpan.Zero);
    private static readonly SagaTimeouts Timeouts = new() { AccountsReply = TimeSpan.FromSeconds(10), PaymentsReply = TimeSpan.FromSeconds(15) };
    private static readonly Guid AccountId = Guid.NewGuid();

    [Fact]
    public void Approved_payment_settles_and_completes()
    {
        var (transfer, reserve) = NewTransfer();
        Assert.Equal(new ReserveFunds(transfer.Id, AccountId, 25m), reserve);

        Assert.Equal(new SubmitPayment(transfer.Id, "DEMOAPPROVE", 25m), transfer.Apply(new FundsReserved(transfer.Id), Now, Timeouts));
        Assert.Equal(new SettleFunds(transfer.Id, transfer.TimeoutSequence + 1), transfer.Apply(new PaymentAccepted(transfer.Id, "SIM-1"), Now, Timeouts));
        Assert.Null(transfer.Apply(new FundsSettled(transfer.Id), Now, Timeouts));

        Assert.Equal(TransferState.Completed, transfer.State);
        Assert.Equal("SIM-1", transfer.BankReference);
        Assert.Null(transfer.TimeoutAt);
    }

    [Fact]
    public void Failed_reservation_fails_without_compensation()
    {
        var (transfer, _) = NewTransfer();

        var next = transfer.Apply(new FundsReservationFailed(transfer.Id, ReservationFailureReason.InsufficientFunds), Now, Timeouts);

        Assert.Null(next);
        Assert.Equal((TransferState.Failed, TransferFailureReason.InsufficientFunds), (transfer.State, transfer.FailureReason));
    }

    [Fact]
    public void Rejected_payment_releases_funds()
    {
        var (transfer, _) = NewTransfer();
        transfer.Apply(new FundsReserved(transfer.Id), Now, Timeouts);

        Assert.Equal(new ReleaseFunds(transfer.Id, transfer.TimeoutSequence + 1),
            transfer.Apply(new PaymentRejected(transfer.Id, PaymentRejectionReason.BeneficiaryRejected), Now, Timeouts));
        transfer.Apply(new FundsReleased(transfer.Id), Now, Timeouts);

        Assert.Equal((TransferState.Failed, TransferFailureReason.BeneficiaryRejected), (transfer.State, transfer.FailureReason));
    }

    [Fact]
    public void Reservation_timeout_releases_funds()
    {
        var (transfer, _) = NewTransfer();

        // The reserve may have gone through even though its reply was lost.
        Assert.Equal(new ReleaseFunds(transfer.Id, transfer.TimeoutSequence + 1), transfer.Apply(transfer.CurrentTimeout(), Now, Timeouts));
        transfer.Apply(new FundsReleased(transfer.Id), Now, Timeouts);

        Assert.Equal((TransferState.Failed, TransferFailureReason.ReservationTimedOut), (transfer.State, transfer.FailureReason));
    }

    [Fact]
    public void Payment_timeout_cancels_before_releasing_funds()
    {
        var (transfer, _) = NewTransfer();
        transfer.Apply(new FundsReserved(transfer.Id), Now, Timeouts);

        Assert.Equal(new CancelPayment(transfer.Id), transfer.Apply(transfer.CurrentTimeout(), Now, Timeouts));
        Assert.Equal(TransferState.CancellingPayment, transfer.State);
        Assert.Equal(new ReleaseFunds(transfer.Id, transfer.TimeoutSequence + 1), transfer.Apply(new PaymentCancelled(transfer.Id), Now, Timeouts));
        transfer.Apply(new FundsReleased(transfer.Id), Now, Timeouts);

        Assert.Equal((TransferState.Failed, TransferFailureReason.PaymentCancelled), (transfer.State, transfer.FailureReason));
    }

    [Fact]
    public void Payment_accepted_while_cancelling_still_settles()
    {
        var (transfer, _) = NewTransfer();
        transfer.Apply(new FundsReserved(transfer.Id), Now, Timeouts);
        transfer.Apply(transfer.CurrentTimeout(), Now, Timeouts);

        Assert.Equal(new SettleFunds(transfer.Id, transfer.TimeoutSequence + 1), transfer.Apply(new PaymentAccepted(transfer.Id, "SIM-1"), Now, Timeouts));
        Assert.Equal(TransferState.SettlingFunds, transfer.State);
    }

    [Fact]
    public void Stale_and_late_inputs_are_ignored()
    {
        var (transfer, _) = NewTransfer();
        var staleTimeout = transfer.CurrentTimeout();
        transfer.Apply(new FundsReserved(transfer.Id), Now, Timeouts);

        Assert.Null(transfer.Apply(staleTimeout, Now, Timeouts));
        Assert.Null(transfer.Apply(new FundsReserved(transfer.Id), Now, Timeouts));
        Assert.Equal(TransferState.SubmittingPayment, transfer.State);

        transfer.Apply(new PaymentAccepted(transfer.Id, "SIM-1"), Now, Timeouts);
        transfer.Apply(new FundsSettled(transfer.Id), Now, Timeouts);
        Assert.Null(transfer.Apply(new PaymentRejected(transfer.Id, PaymentRejectionReason.BeneficiaryRejected), Now, Timeouts));
        Assert.Equal(TransferState.Completed, transfer.State);
    }

    [Fact]
    public void Resend_delay_backs_off_to_a_cap()
    {
        var reply = Timeouts.For(TransferState.SettlingFunds);

        Assert.Equal(reply, Timeouts.DelayFor(TransferState.SettlingFunds, 0, 0));
        Assert.Equal(TimeSpan.FromSeconds(12.5), Timeouts.DelayFor(TransferState.SettlingFunds, 0, 0.5));
        Assert.Equal(reply, Timeouts.DelayFor(TransferState.ReservingFunds, 0, 0.5));
        var previous = TimeSpan.Zero;
        foreach (var attempt in new[] { 1, 2, 3, 5, 8, 20, 1000 })
        {
            foreach (var jitter in new[] { 0, 0.999 })
                Assert.InRange(Timeouts.DelayFor(TransferState.SettlingFunds, attempt, jitter), reply, Timeouts.MaxResendDelay);
            var floor = Timeouts.DelayFor(TransferState.SettlingFunds, attempt, 0);
            Assert.True(floor >= previous, $"attempt {attempt} backed off less than the one before");
            previous = floor;
        }
        // Below the cap each resend waits twice as long as the one before.
        Assert.Equal(2 * Timeouts.DelayFor(TransferState.SettlingFunds, 1, 0), Timeouts.DelayFor(TransferState.SettlingFunds, 2, 0));
        Assert.Equal(2 * Timeouts.DelayFor(TransferState.SettlingFunds, 2, 0), Timeouts.DelayFor(TransferState.SettlingFunds, 3, 0));
        // Jitter still spreads resends at the cap.
        Assert.NotEqual(Timeouts.DelayFor(TransferState.SettlingFunds, 1000, 0), Timeouts.DelayFor(TransferState.SettlingFunds, 1000, 0.999));
        // A cap below the reply timeout never shortens the wait for a reply.
        Assert.Equal(reply, (Timeouts with { MaxResendDelay = TimeSpan.FromSeconds(1) }).DelayFor(TransferState.SettlingFunds, 3, 0.5));
    }

    [Fact]
    public void Watchdog_backs_off_a_timeout_that_stays_overdue()
    {
        var timeouts = Timeouts with { WatchdogInterval = TimeSpan.FromSeconds(30), MaxResendDelay = TimeSpan.FromMinutes(5) };
        var fires = new WatchdogFires(timeouts);
        var (stuck, count) = (Guid.NewGuid(), 0);

        // An hour of sweeps over a timeout whose handler keeps failing.
        for (var now = Now; now < Now.AddHours(1); now += timeouts.WatchdogInterval)
            if (fires.IsDue(stuck, 1, now))
                count = fires.Record(stuck, 1, now);

        // At 0:00, 1:00 and 3:00, then every 5 minutes from 7:00: 14 fires instead of 120.
        Assert.Equal(14, count);
        Assert.False(fires.IsDue(stuck, 1, Now.AddHours(1)));
        Assert.True(fires.IsDue(stuck, 2, Now.AddHours(1))); // the next timeout is new work
        Assert.True(fires.IsDue(Guid.NewGuid(), 1, Now));

        // Last fired at 0:57 and due again at 1:02. It is forgotten once it has gone a full cap past that without
        // being fired, which doesn't depend on what any sweep read.
        fires.Forget(Now.AddMinutes(67));
        Assert.Equal(1, fires.Count);
        fires.Forget(Now.AddMinutes(68));
        Assert.Equal(0, fires.Count);
    }

    [Fact]
    public void Exhausted_step_needs_attention_and_stops_resending()
    {
        var timeouts = Timeouts with { MaxStepAttempts = 2 };
        var transfer = Settling(timeouts);

        Assert.Equal(new SettleFunds(transfer.Id, transfer.TimeoutSequence + 1), transfer.Apply(transfer.CurrentTimeout(), Now, timeouts));
        Assert.Equal(new SettleFunds(transfer.Id, transfer.TimeoutSequence + 1), transfer.Apply(transfer.CurrentTimeout(), Now, timeouts));
        Assert.Null(transfer.Apply(transfer.CurrentTimeout(), Now, timeouts));

        Assert.Equal((TransferState.SettlingFunds, TransferAttention.StepExhausted), (transfer.State, transfer.Attention));
        Assert.Null(transfer.TimeoutAt);

        transfer.Apply(new FundsSettled(transfer.Id), Now, timeouts);
        Assert.Equal(TransferState.Completed, transfer.State);
        Assert.Null(transfer.Attention);
    }

    [Fact]
    public void Operator_resend_restarts_only_a_stopped_step()
    {
        var timeouts = Timeouts with { MaxStepAttempts = 1 };
        var exhausted = Settling(timeouts);
        Assert.Null(exhausted.Resend(Now, timeouts)); // still resending by itself
        exhausted.Apply(exhausted.CurrentTimeout(), Now, timeouts);
        exhausted.Apply(exhausted.CurrentTimeout(), Now, timeouts);
        Assert.Equal(TransferAttention.StepExhausted, exhausted.Attention);
        var sequence = exhausted.TimeoutSequence;

        Assert.Equal(new SettleFunds(exhausted.Id, sequence + 1), exhausted.Resend(Now, timeouts));
        Assert.Equal(((TransferAttention?)null, 0), (exhausted.Attention, exhausted.StepAttempts));
        Assert.NotNull(exhausted.TimeoutAt);
        // A repeat before the reply sends nothing and arms no second timer.
        Assert.Null(exhausted.Resend(Now, timeouts));
        Assert.Equal(sequence + 1, exhausted.TimeoutSequence);

        // A refused step can be resent too, once the data it was refused over is corrected.
        var refused = Settling(timeouts);
        refused.Apply(new FundsCommandRefused(refused.Id, FundsRefusalReason.SettleWithoutReservation), Now, timeouts);
        Assert.Equal(new SettleFunds(refused.Id, refused.TimeoutSequence + 1), refused.Resend(Now, timeouts));

        // A step that times out into compensation has nothing to resend, and neither has a finished transfer.
        var (reserving, _) = NewTransfer();
        Assert.Null(reserving.Resend(Now, timeouts));
        exhausted.Apply(new FundsSettled(exhausted.Id), Now, timeouts);
        Assert.Null(exhausted.Resend(Now, timeouts));
        Assert.Null(exhausted.TimeoutAt);
    }

    [Fact]
    public void Operator_close_ends_only_a_refused_transfer()
    {
        var refusedSettle = Settling(Timeouts);
        refusedSettle.Apply(new FundsCommandRefused(refusedSettle.Id, FundsRefusalReason.SettleWithoutReservation), Now, Timeouts);
        Assert.False(refusedSettle.Close(TransferState.ReleasingFunds, "SIM-1", Now)); // not an outcome
        Assert.False(refusedSettle.Close(TransferState.Completed, "SIM-2", Now)); // not the payment the saga saw accepted
        Assert.Equal(TransferAttention.ParticipantRefused, refusedSettle.Attention);

        Assert.True(refusedSettle.Close(TransferState.Failed, "RECALL-7", Now));
        Assert.Equal((TransferState.Failed, TransferFailureReason.PayoutRecovered, (TransferAttention?)null, true),
            (refusedSettle.State, refusedSettle.FailureReason, refusedSettle.Attention, refusedSettle.Inconsistent));
        Assert.Null(refusedSettle.TimeoutAt);
        Assert.Equal("SIM-1", refusedSettle.BankReference); // the recovered payment's, not the recovery's
        Assert.False(refusedSettle.Close(TransferState.Completed, "SIM-1", Now)); // already closed

        // The saga never saw this payment accepted, so a Completed close records the bank reference it rests on.
        foreach (var (outcome, reason, bankReference) in new[]
        {
            (TransferState.Completed, (TransferFailureReason?)null, "SIM-9"),
            (TransferState.Failed, TransferFailureReason.ReservationTimedOut, null),
        })
        {
            var (refusedRelease, _) = NewTransfer();
            refusedRelease.Apply(refusedRelease.CurrentTimeout(), Now, Timeouts);
            refusedRelease.Apply(new FundsCommandRefused(refusedRelease.Id, FundsRefusalReason.ReleaseOfSettledReservation), Now, Timeouts);
            Assert.True(refusedRelease.Close(outcome, "SIM-9", Now));
            Assert.Equal((outcome, reason, bankReference, true),
                (refusedRelease.State, refusedRelease.FailureReason, refusedRelease.BankReference, refusedRelease.Inconsistent));
        }

        // An exhausted step's outcome is unknown, so nobody gets to declare one.
        var timeouts = Timeouts with { MaxStepAttempts = 1 };
        var exhausted = Settling(timeouts);
        exhausted.Apply(exhausted.CurrentTimeout(), Now, timeouts);
        exhausted.Apply(exhausted.CurrentTimeout(), Now, timeouts);
        Assert.False(exhausted.Close(TransferState.Completed, "SIM-1", Now));
        Assert.Equal((TransferState.SettlingFunds, TransferAttention.StepExhausted), (exhausted.State, exhausted.Attention));
    }

    [Fact]
    public void Transfer_past_its_resend_age_needs_attention()
    {
        var transfer = Settling(Timeouts);

        Assert.Null(transfer.Apply(transfer.CurrentTimeout(), Now + Timeouts.MaxResendAge, Timeouts));

        Assert.Equal(TransferAttention.StepExhausted, transfer.Attention);
        Assert.Equal(0, transfer.StepAttempts);
    }

    [Fact]
    public void Resend_timer_wakes_at_the_deadline_and_a_late_reply_can_still_complete()
    {
        var timeouts = Timeouts with { MaxResendAge = TimeSpan.FromSeconds(18), Jitter = () => 0.5 };
        var transfer = Settling(timeouts);
        Assert.Equal(Now.AddSeconds(12.5), transfer.TimeoutAt);

        Assert.Equal(new SettleFunds(transfer.Id, transfer.TimeoutSequence + 1),
            transfer.Apply(transfer.CurrentTimeout(), Now.AddSeconds(12.5), timeouts));
        Assert.Equal(Now.AddSeconds(18), transfer.TimeoutAt);
        Assert.Null(transfer.Apply(transfer.CurrentTimeout(), Now.AddSeconds(18), timeouts));
        Assert.Equal((TransferState.SettlingFunds, TransferAttention.StepExhausted), (transfer.State, transfer.Attention));

        transfer.Apply(new FundsSettled(transfer.Id), Now.AddSeconds(20), timeouts);
        Assert.Equal(TransferState.Completed, transfer.State);
        Assert.Null(transfer.Attention);

        // A step entered just before the deadline still gets its whole first reply window.
        var (late, _) = NewTransfer();
        late.Apply(new FundsReserved(late.Id), Now, timeouts);
        late.Apply(new PaymentAccepted(late.Id, "SIM-1"), Now.AddSeconds(17), timeouts);
        Assert.Equal(Now.AddSeconds(29.5), late.TimeoutAt);
    }

    [Fact]
    public void Old_refusal_cannot_stop_a_new_command_attempt()
    {
        var transfer = Settling(Timeouts);
        var old = new FundsCommandRefused(transfer.Id, FundsRefusalReason.SettleWithoutReservation, transfer.TimeoutSequence);
        Assert.Single(Handle(transfer, old));

        var current = Assert.IsType<SettleFunds>(transfer.Resend(Now, Timeouts));
        var due = transfer.TimeoutAt;
        Assert.NotNull(due);
        Assert.Empty(Handle(transfer, old));
        Assert.Equal(due, transfer.TimeoutAt);
        Assert.Null(transfer.Attention);

        Assert.Single(Handle(transfer, old with { CommandSequence = current.CommandSequence }));
        Assert.Null(transfer.TimeoutAt);
        Assert.Equal(TransferAttention.ParticipantRefused, transfer.Attention);
    }

    [Fact]
    public void Contradicting_reply_is_recorded()
    {
        var completed = Settling(Timeouts);
        completed.Apply(new FundsSettled(completed.Id), Now, Timeouts);

        completed.Apply(new PaymentRejected(completed.Id, PaymentRejectionReason.BeneficiaryRejected), Now, Timeouts);
        completed.Apply(new FundsSettled(completed.Id), Now, Timeouts);

        Assert.Equal((TransferState.Completed, true), (completed.State, completed.Inconsistent));
        Assert.Null(completed.Attention);

        // Still running: the flag is set, but the committed compensation goes on.
        var (releasing, _) = NewTransfer();
        releasing.Apply(new FundsReserved(releasing.Id), Now, Timeouts);
        releasing.Apply(new PaymentRejected(releasing.Id, PaymentRejectionReason.BeneficiaryRejected), Now, Timeouts);

        releasing.Apply(new PaymentAccepted(releasing.Id, "SIM-1"), Now, Timeouts);
        Assert.True(releasing.Inconsistent);
        Assert.NotNull(releasing.TimeoutAt);

        releasing.Apply(new FundsReleased(releasing.Id), Now, Timeouts);
        Assert.Equal((TransferState.Failed, true), (releasing.State, releasing.Inconsistent));
    }

    [Fact]
    public void Refused_command_needs_attention()
    {
        var (transfer, _) = NewTransfer();
        transfer.Apply(transfer.CurrentTimeout(), Now, Timeouts); // now ReleasingFunds
        var pendingTimeout = transfer.CurrentTimeout();

        Assert.Null(transfer.Apply(new FundsCommandRefused(transfer.Id, FundsRefusalReason.ReleaseOfSettledReservation), Now, Timeouts));

        Assert.Equal((TransferAttention.ParticipantRefused, true), (transfer.Attention, transfer.Inconsistent));
        Assert.Null(transfer.TimeoutAt);
        Assert.Null(transfer.Apply(pendingTimeout, Now, Timeouts));

        var settling = Settling(Timeouts);
        settling.Apply(new FundsCommandRefused(settling.Id, FundsRefusalReason.SettleWithoutReservation), Now, Timeouts);
        Assert.Equal((TransferAttention.ParticipantRefused, true), (settling.Attention, settling.Inconsistent));

        // Anywhere else it is a late duplicate; a refusal of the command a retrying step never sent is only recorded.
        var (submitting, _) = NewTransfer();
        submitting.Apply(new FundsReserved(submitting.Id), Now, Timeouts);
        var completed = Settling(Timeouts);
        completed.Apply(new FundsSettled(completed.Id), Now, Timeouts);
        var (releasing, _) = NewTransfer();
        releasing.Apply(releasing.CurrentTimeout(), Now, Timeouts);
        foreach (var (other, reason, recorded) in new[]
        {
            (submitting, FundsRefusalReason.SettleWithoutReservation, false),
            (completed, FundsRefusalReason.SettleWithoutReservation, false),
            (releasing, FundsRefusalReason.SettleWithoutReservation, true),
            (Settling(Timeouts), FundsRefusalReason.ReleaseOfSettledReservation, true),
        })
        {
            var (state, timeoutAt) = (other.State, other.TimeoutAt);
            Assert.Null(other.Apply(new FundsCommandRefused(other.Id, reason), Now, Timeouts));
            Assert.Equal((state, timeoutAt), (other.State, other.TimeoutAt));
            Assert.Null(other.Attention);
            Assert.Equal(recorded, other.Inconsistent);
        }
    }

    [Fact]
    public void Jitter_reaches_the_stored_timeout()
    {
        // Resend 1 of a 10 s reply timeout is capped at 20 s, so equal jitter waits 10 s for 0 and 15 s for 0.5.
        foreach (var (jitter, wait) in new[] { (0.0, 10), (0.5, 15) })
        {
            var timeouts = Timeouts with { Jitter = () => jitter };
            var transfer = Settling(timeouts);

            transfer.Apply(transfer.CurrentTimeout(), Now, timeouts);

            Assert.Equal(Now.AddSeconds(wait), transfer.TimeoutAt);
        }
    }

    [Fact]
    public void Only_the_submit_expires()
    {
        var (transfer, _) = NewTransfer();
        // DeliverWithin is write-only and sets DeliverBy from DateTimeOffset.UtcNow.
        var sent = DateTimeOffset.UtcNow;
        var submit = Assert.IsType<DeliveryMessage<SubmitPayment>>(Handle(transfer, new FundsReserved(transfer.Id))[0]);
        Assert.InRange(submit.Options.DeliverBy!.Value, sent + Timeouts.PaymentsReply, DateTimeOffset.UtcNow + Timeouts.PaymentsReply);

        // IsType checks the exact type, so a wrapped command fails here.
        Assert.IsType<CancelPayment>(Handle(transfer, transfer.CurrentTimeout())[0]);
        Assert.IsType<CancelPayment>(Handle(transfer, transfer.CurrentTimeout())[0]); // resend
        Assert.IsType<ReleaseFunds>(Handle(transfer, new PaymentCancelled(transfer.Id))[0]);
        Assert.IsType<ReleaseFunds>(Handle(transfer, transfer.CurrentTimeout())[0]);

        var settling = Settling(Timeouts);
        Assert.IsType<SettleFunds>(Handle(settling, settling.CurrentTimeout())[0]);
        var (accepted, _) = NewTransfer();
        Handle(accepted, new FundsReserved(accepted.Id));
        Assert.IsType<SettleFunds>(Handle(accepted, new PaymentAccepted(accepted.Id, "SIM-1"))[0]);
    }

    [Fact]
    public void Flagging_publishes_one_event()
    {
        var refused = Settling(Timeouts);
        Assert.Equal(new TransferFlagged(refused.Id, "ParticipantRefused", "SettlingFunds", "SettleWithoutReservation"),
            Assert.Single(Handle(refused, new FundsCommandRefused(refused.Id, FundsRefusalReason.SettleWithoutReservation))));
        Assert.Empty(Handle(refused, new FundsCommandRefused(refused.Id, FundsRefusalReason.SettleWithoutReservation)));

        var completed = Settling(Timeouts);
        Handle(completed, new FundsSettled(completed.Id));
        Assert.Equal(new TransferFlagged(completed.Id, "Inconsistent", "Completed", "PaymentRejected"),
            Assert.Single(Handle(completed, new PaymentRejected(completed.Id, PaymentRejectionReason.BeneficiaryRejected))));
        Assert.Empty(Handle(completed, new PaymentCancelled(completed.Id)));

        var timeouts = Timeouts with { MaxStepAttempts = 1 };
        var exhausted = Settling(timeouts);
        Handle(exhausted, exhausted.CurrentTimeout(), timeouts);
        Assert.Equal(new TransferFlagged(exhausted.Id, "StepExhausted", "SettlingFunds", "no reply"),
            Assert.Single(Handle(exhausted, exhausted.CurrentTimeout(), timeouts)));
    }

    // Calls the Wolverine handlers, which add delivery options and events to what Apply returns.
    private static OutgoingMessages Handle(Transfer transfer, object input, SagaTimeouts? timeouts = null)
    {
        var (clock, logger) = (new FixedClock(), NullLogger<Transfer>.Instance);
        return input switch
        {
            TransferTimedOut timeout => transfer.Handle(timeout, clock, timeouts ?? Timeouts, logger),
            FundsReserved reply => transfer.Handle(reply, new Envelope(), clock, timeouts ?? Timeouts, logger),
            FundsSettled reply => transfer.Handle(reply, new Envelope(), clock, timeouts ?? Timeouts, logger),
            FundsCommandRefused reply => transfer.Handle(reply, new Envelope(), clock, timeouts ?? Timeouts, logger),
            PaymentAccepted reply => transfer.Handle(reply, new Envelope(), clock, timeouts ?? Timeouts, logger),
            PaymentRejected reply => transfer.Handle(reply, new Envelope(), clock, timeouts ?? Timeouts, logger),
            PaymentCancelled reply => transfer.Handle(reply, new Envelope(), clock, timeouts ?? Timeouts, logger),
            _ => throw new ArgumentOutOfRangeException(nameof(input)),
        };
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Transfer Settling(SagaTimeouts timeouts)
    {
        var (transfer, _) = NewTransfer();
        transfer.Apply(new FundsReserved(transfer.Id), Now, timeouts);
        transfer.Apply(new PaymentAccepted(transfer.Id, "SIM-1"), Now, timeouts);
        return transfer;
    }

    private static (Transfer, ReserveFunds) NewTransfer() =>
        Transfer.Create(new CreateTransferRequest(Guid.NewGuid(), AccountId, "DEMOAPPROVE", 25m, "EUR"), Now, Timeouts);
}
