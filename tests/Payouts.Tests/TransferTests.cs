using Payouts.Contracts;
using Payouts.Transfers;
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
        Assert.Equal(new SettleFunds(transfer.Id), transfer.Apply(new PaymentAccepted(transfer.Id, "SIM-1"), Now, Timeouts));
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

        Assert.Equal(new ReleaseFunds(transfer.Id),
            transfer.Apply(new PaymentRejected(transfer.Id, PaymentRejectionReason.BeneficiaryRejected), Now, Timeouts));
        transfer.Apply(new FundsReleased(transfer.Id), Now, Timeouts);

        Assert.Equal((TransferState.Failed, TransferFailureReason.BeneficiaryRejected), (transfer.State, transfer.FailureReason));
    }

    [Fact]
    public void Reservation_timeout_releases_funds()
    {
        var (transfer, _) = NewTransfer();

        // The reserve may have gone through even though its reply was lost.
        Assert.Equal(new ReleaseFunds(transfer.Id), transfer.Apply(transfer.CurrentTimeout(), Now, Timeouts));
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
        Assert.Equal(new ReleaseFunds(transfer.Id), transfer.Apply(new PaymentCancelled(transfer.Id), Now, Timeouts));
        transfer.Apply(new FundsReleased(transfer.Id), Now, Timeouts);

        Assert.Equal((TransferState.Failed, TransferFailureReason.PaymentCancelled), (transfer.State, transfer.FailureReason));
    }

    [Fact]
    public void Payment_accepted_while_cancelling_still_settles()
    {
        var (transfer, _) = NewTransfer();
        transfer.Apply(new FundsReserved(transfer.Id), Now, Timeouts);
        transfer.Apply(transfer.CurrentTimeout(), Now, Timeouts);

        Assert.Equal(new SettleFunds(transfer.Id), transfer.Apply(new PaymentAccepted(transfer.Id, "SIM-1"), Now, Timeouts));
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

        Assert.Equal(reply, Timeouts.DelayFor(TransferState.SettlingFunds, 0, 0.999));
        var previous = TimeSpan.Zero;
        foreach (var attempt in new[] { 1, 2, 3, 5, 8, 20, 1000 })
        {
            foreach (var jitter in new[] { 0, 0.999 })
                Assert.InRange(Timeouts.DelayFor(TransferState.SettlingFunds, attempt, jitter), reply, Timeouts.MaxResendDelay);
            var floor = Timeouts.DelayFor(TransferState.SettlingFunds, attempt, 0);
            Assert.True(floor >= previous, $"attempt {attempt} backed off less than the one before");
            previous = floor;
        }
        // Jitter still spreads resends at the cap.
        Assert.NotEqual(Timeouts.DelayFor(TransferState.SettlingFunds, 1000, 0), Timeouts.DelayFor(TransferState.SettlingFunds, 1000, 0.999));
        // A cap below the reply timeout never shortens the wait for a reply.
        Assert.Equal(reply, (Timeouts with { MaxResendDelay = TimeSpan.FromSeconds(1) }).DelayFor(TransferState.SettlingFunds, 3, 0.5));
    }

    [Fact]
    public void Exhausted_step_needs_attention_and_stops_resending()
    {
        var timeouts = Timeouts with { MaxStepAttempts = 2 };
        var transfer = Settling(timeouts);

        Assert.Equal(new SettleFunds(transfer.Id), transfer.Apply(transfer.CurrentTimeout(), Now, timeouts));
        Assert.Equal(new SettleFunds(transfer.Id), transfer.Apply(transfer.CurrentTimeout(), Now, timeouts));
        Assert.Null(transfer.Apply(transfer.CurrentTimeout(), Now, timeouts));

        Assert.Equal((TransferState.SettlingFunds, TransferAttention.StepExhausted), (transfer.State, transfer.Attention));
        Assert.Null(transfer.TimeoutAt);

        transfer.Apply(new FundsSettled(transfer.Id), Now, timeouts);
        Assert.Equal(TransferState.Completed, transfer.State);
        Assert.Null(transfer.Attention);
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

        // Anywhere else the refusal is a late duplicate.
        var (submitting, _) = NewTransfer();
        submitting.Apply(new FundsReserved(submitting.Id), Now, Timeouts);
        var completed = Settling(Timeouts);
        completed.Apply(new FundsSettled(completed.Id), Now, Timeouts);
        foreach (var other in new[] { submitting, completed })
        {
            var (state, timeoutAt) = (other.State, other.TimeoutAt);
            Assert.Null(other.Apply(new FundsCommandRefused(other.Id, FundsRefusalReason.SettleWithoutReservation), Now, Timeouts));
            Assert.Equal((state, timeoutAt), (other.State, other.TimeoutAt));
            Assert.Null(other.Attention);
            Assert.False(other.Inconsistent);
        }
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
