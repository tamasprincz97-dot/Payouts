using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Payouts.Accounts;
using Payouts.Contracts;
using Payouts.Messaging;
using Payouts.Payments;
using Payouts.Transfers;
using RabbitMQ.Client;
using Wolverine;
using Xunit;

namespace Payouts.Tests;

// The three real hosts over RabbitMQ, each with its own database.
public sealed class JourneyTests(PostgresFixture postgres, RabbitFixture rabbit)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Approved_transfer_completes()
    {
        var (transfers, accountsDb, _, apps) = await StartAsync();
        await using var _ = apps;

        var transfer = await RunTransferAsync(transfers, AccountsDbContext.RichAccount, "DEMOAPPROVE");

        Assert.Equal("Completed", transfer.Outcome);
        Assert.StartsWith("SIM-", transfer.BankReference);
        Assert.Equal(975m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));
    }

    [Fact]
    public async Task Rejected_transfer_releases_the_funds()
    {
        var (transfers, accountsDb, _, apps) = await StartAsync();
        await using var _ = apps;

        var transfer = await RunTransferAsync(transfers, AccountsDbContext.PoorAccount, "DEMOREJECT");

        Assert.Equal(("Failed", "BeneficiaryRejected"), (transfer.Outcome, transfer.FailureReason));
        Assert.Equal(50m, await AvailableAsync(accountsDb, AccountsDbContext.PoorAccount));
    }

    [Fact]
    public async Task Unanswered_payment_is_cancelled_and_releases_the_funds()
    {
        var (transfers, accountsDb, _, apps) = await StartAsync();
        await using var _ = apps;

        var transfer = await RunTransferAsync(transfers, AccountsDbContext.PoorAccount, "DEMOTIMEOUT");

        Assert.Equal(("Failed", "PaymentCancelled"), (transfer.Outcome, transfer.FailureReason));
        Assert.Equal(50m, await AvailableAsync(accountsDb, AccountsDbContext.PoorAccount));
    }

    [Fact]
    public async Task Invalid_requests_are_rejected_without_side_effects()
    {
        var (transfers, accountsDb, _, apps) = await StartAsync();
        await using var _ = apps;

        object[] requests =
        [
            new { id = Guid.Empty, sourceAccountId = AccountsDbContext.PoorAccount, beneficiary = "DEMOAPPROVE", amount = 1m, currency = "EUR" },
            new { id = Guid.NewGuid(), sourceAccountId = AccountsDbContext.PoorAccount, beneficiary = "DEMOREJECT", amount = 10.005m, currency = "EUR" },
        ];
        foreach (var request in requests)
            Assert.Equal(HttpStatusCode.BadRequest, (await transfers.PostAsJsonAsync("/transfers", request, Ct)).StatusCode);

        await Task.Delay(500, Ct);
        Assert.Equal(50m, await AvailableAsync(accountsDb, AccountsDbContext.PoorAccount));
    }

    [Fact]
    public async Task Concurrent_posts_with_one_id_create_one_transfer()
    {
        var (transfers, accountsDb, _, apps) = await StartAsync();
        await using var _ = apps;

        var id = Guid.NewGuid();
        var statuses = await Task.WhenAll(Enumerable.Range(0, 24).Select(async i =>
            (await transfers.PostAsJsonAsync("/transfers", new
            {
                id, sourceAccountId = AccountsDbContext.RichAccount, beneficiary = "DEMOAPPROVE",
                amount = i % 2 == 0 ? 25m : 30m, currency = "EUR",
            }, Ct)).StatusCode));

        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.Accepted));
        Assert.All(statuses, s => Assert.Contains(s, new[] { HttpStatusCode.Accepted, HttpStatusCode.OK, HttpStatusCode.Conflict }));
        await Wait.UntilAsync(async () =>
            (await transfers.GetFromJsonAsync<TransferView>($"/transfers/{id}", Ct))!.Outcome != "Pending", $"transfer {id}");
        Assert.Equal("Completed", (await transfers.GetFromJsonAsync<TransferView>($"/transfers/{id}", Ct))!.Outcome);
        Assert.Contains(await AvailableAsync(accountsDb, AccountsDbContext.RichAccount), new[] { 975m, 970m });
    }

    [Fact]
    public async Task Lost_timeout_is_fired_by_the_watchdog()
    {
        // Scheduled messages are never polled here, so the watchdog must not go through the scheduler it backs up.
        var (transfers, _, transfersDb, apps) = await StartAsync(b => b.Services.ConfigureWolverine(options =>
            options.Durability.ScheduledJobFirstExecution = options.Durability.ScheduledJobPollingTime = TimeSpan.FromHours(1)));
        await using var _ = apps;

        // Inserted without the outbox: no ReserveFunds and no scheduled timeout, as if both were lost.
        var (transfer, _) = Transfer.Create(NewRequest(), DateTimeOffset.UtcNow.AddMinutes(-2), TestTimeouts);
        await InsertAsync(transfersDb, transfer);

        var view = await WaitForOutcomeAsync(transfers, transfer.Id);

        Assert.Equal(("Failed", "ReservationTimedOut"), (view.Outcome, view.FailureReason));
    }

    [Fact]
    public async Task Stuck_timeouts_do_not_starve_a_healthy_one()
    {
        var fault = new FailingSaves();
        var paging = new ChangingWatchdogPage();
        var (transfers, _, transfersDb, apps) = await StartAsync(b =>
        {
            b.Services.AddSingleton<IInterceptor>(fault);
            b.Services.AddSingleton<IInterceptor>(paging);
        });
        await using var _ = apps;

        // A full batch of older timeouts whose handler keeps failing, and a healthy one behind them.
        var overdueSince = DateTimeOffset.UtcNow.AddMinutes(-3);
        var stuck = Enumerable.Range(0, 100)
            .Select(_ => Transfer.Create(NewRequest(), overdueSince, TestTimeouts).Transfer).ToArray();
        var stuckIds = stuck.Select(t => t.Id).ToHashSet();
        fault.Fails = t => stuckIds.Contains(t.Id);
        var (healthy, _) = Transfer.Create(NewRequest(), DateTimeOffset.UtcNow.AddMinutes(-2), TestTimeouts);
        paging.CompleteBetweenPages(stuck[1]);
        await InsertAsync(transfersDb, [.. stuck, healthy]);

        try
        {
            await paging.Changed.WaitAsync(TimeSpan.FromMinutes(2), Ct);
            var view = await WaitForOutcomeAsync(transfers, healthy.Id);
            Assert.Equal(("Failed", "ReservationTimedOut"), (view.Outcome, view.FailureReason));
        }
        finally
        {
            paging.AllowNextSweep();
        }
        Assert.Equal("Pending", (await transfers.GetFromJsonAsync<TransferView>($"/transfers/{stuck[0].Id}", Ct))!.Outcome);

        // With the fault gone the stuck ones recover without a restart.
        fault.Fails = _ => false;
        foreach (var transfer in stuck)
            Assert.Equal("Failed", (await WaitForOutcomeAsync(transfers, transfer.Id)).Outcome);
    }

    [Fact]
    public async Task Refused_settlement_needs_attention_until_an_operator_closes_it()
    {
        var (transfers, _, transfersDb, apps) = await StartAsync();
        await using var _ = apps;

        // A settling transfer whose reservation Accounts never stored.
        var past = DateTimeOffset.UtcNow.AddMinutes(-2);
        var (transfer, _) = Transfer.Create(NewRequest(), past, TestTimeouts);
        transfer.Apply(new FundsReserved(transfer.Id), past, TestTimeouts);
        transfer.Apply(new PaymentAccepted(transfer.Id, "SIM-1"), past, TestTimeouts);
        await InsertAsync(transfersDb, transfer);

        var view = await WaitForOutcomeAsync(transfers, transfer.Id);

        Assert.Equal(("NeedsAttention", "ParticipantRefused", true), (view.Outcome, view.Attention, view.Inconsistent));
        var alert = await WaitForAlertAsync(transfersDb, transfer.Id);
        Assert.Equal(("ParticipantRefused", "SettlingFunds", "SettleWithoutReservation"), (alert.Flag, alert.State, alert.Cause));

        // A close has to name its outcome and what that rests on, and a Completed one has to quote the payment the saga
        // saw accepted. The first valid one ends the transfer; a repeat changes nothing and adds no audit row.
        var url = $"/transfers/{transfer.Id}/operator-actions";
        var close = new { action = "Close", @operator = "anna", reference = "INC-2", outcome = "Completed", evidence = "SIM-1", expectedVersion = view.Version };
        Assert.Equal(HttpStatusCode.BadRequest,
            (await transfers.PostAsJsonAsync(url, new { close.action, close.@operator, close.reference, close.outcome, close.expectedVersion }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await transfers.PostAsJsonAsync(url, close with { evidence = "SIM-2" }, Ct)).StatusCode);
        var closed = await (await transfers.PostAsJsonAsync(url, close, Ct)).Content.ReadFromJsonAsync<TransferView>(Ct);
        Assert.Equal(("Completed", (string?)null, true), (closed!.Outcome, closed.Attention, closed.Inconsistent));
        Assert.Equal(HttpStatusCode.Conflict, (await transfers.PostAsJsonAsync(url, close, Ct)).StatusCode);
        await using var db = new TransfersDbContext(new DbContextOptionsBuilder<TransfersDbContext>().UseNpgsql(transfersDb).Options);
        var audit = Assert.Single(await db.OperatorActions.Where(a => a.TransferId == transfer.Id).ToListAsync(Ct));
        Assert.Equal(("Close", "anna", "INC-2", "SettlingFunds", "ParticipantRefused", "Completed", "SIM-1"),
            (audit.Action, audit.Operator, audit.Reference, audit.StateBefore, audit.AttentionBefore, audit.StateAfter, audit.Evidence));
    }

    [Fact]
    public async Task Contradicting_reply_marks_a_completed_transfer_inconsistent()
    {
        var (transfers, _, transfersDb, apps) = await StartAsync();
        await using var _ = apps;

        var transfer = Completed();
        await InsertAsync(transfersDb, transfer);
        await PublishAsync(apps, new PaymentRejected(transfer.Id, PaymentRejectionReason.BeneficiaryRejected));

        TransferView? view = null;
        await Wait.UntilAsync(async () =>
        {
            view = await transfers.GetFromJsonAsync<TransferView>($"/transfers/{transfer.Id}", Ct);
            return view!.Inconsistent;
        }, $"transfer {transfer.Id} inconsistent");
        Assert.Equal(("Completed", "SIM-1", (string?)null), (view!.Outcome, view.BankReference, view.Attention));
        var alert = await WaitForAlertAsync(transfersDb, transfer.Id);
        Assert.Equal(("Inconsistent", "Completed", "PaymentRejected"), (alert.Flag, alert.State, alert.Cause));
    }

    [Fact]
    public async Task Rolled_back_flag_publishes_no_event()
    {
        var fault = new FailingSaves();
        var (transfers, _, transfersDb, apps) = await StartAsync(b => b.Services.AddSingleton<IInterceptor>(fault));
        await using var _ = apps;

        var transfer = Completed();
        await InsertAsync(transfersDb, transfer);
        fault.Fails = t => t.Id == transfer.Id;
        await PublishAsync(apps, new PaymentRejected(transfer.Id, PaymentRejectionReason.BeneficiaryRejected));

        // Dead-lettered, so the handler ran and every attempt rolled back.
        await apps.TakeAsync<PaymentRejected>("payment-rejected-error");
        Assert.False((await transfers.GetFromJsonAsync<TransferView>($"/transfers/{transfer.Id}", Ct))!.Inconsistent);
        Assert.Equal(0u, await apps.CountAsync("transfer-flagged"));
        await using var db = new TransfersDbContext(new DbContextOptionsBuilder<TransfersDbContext>().UseNpgsql(transfersDb).Options);
        Assert.False(await db.TransferAlerts.AnyAsync(a => a.TransferId == transfer.Id, Ct));
    }

    [Fact]
    public async Task Operator_resend_moves_a_dead_lettered_step_on_once()
    {
        var fault = new FailingSaves();
        // Past MaxResendAge a step's first timeout stops it instead of resending, so the step is stopped 5 s after it began.
        var (transfers, accountsDb, transfersDb, apps) = await StartAsync(b =>
        {
            b.Services.AddSingleton<IInterceptor>(fault);
            b.Configuration["SagaTimeouts:AccountsReply"] = "00:00:05";
            b.Configuration["SagaTimeouts:MaxResendAge"] = "00:00:01";
        });
        await using var _ = apps;
        // A first transfer takes the cold start, which can outlast a 5 s reply timeout. How it ends doesn't matter.
        await RunTransferAsync(transfers, AccountsDbContext.PoorAccount, "DEMOREJECT");

        // Accounts releases the funds, but Transfers keeps failing on the reply until it is dead-lettered.
        fault.Fails = t => t.State == TransferState.Failed;
        var id = await PostAsync(transfers, AccountsDbContext.RichAccount, "DEMOREJECT");
        var (_, dead) = await apps.TakeAsync<FundsReleased>("funds-released-error");
        fault.Fails = _ => false;
        Assert.Equal(1000m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));

        // Moved back unchanged it keeps its message ID, which the inbox still remembers: it is dropped and the saga waits.
        await apps.RedeliverAsync("funds-released", dead);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(0u, await apps.CountAsync("funds-released")); // Transfers did take it off the queue
        Assert.Equal("ReleasingFunds", (await transfers.GetFromJsonAsync<TransferView>($"/transfers/{id}", Ct))!.State);

        // Nobody resends the step any more: only now is it the operator's.
        var stopped = await WaitForOutcomeAsync(transfers, id);
        Assert.Equal(("NeedsAttention", "StepExhausted", "ReleasingFunds"), (stopped.Outcome, stopped.Attention, stopped.State));

        // The resend is a new message. Accounts answers from the stored reservation and does not credit again.
        var resend = new { action = "Resend", @operator = "anna", reference = "INC-1", expectedVersion = stopped.Version };
        Assert.Equal(HttpStatusCode.OK, (await transfers.PostAsJsonAsync($"/transfers/{id}/operator-actions", resend, Ct)).StatusCode);
        var view = await WaitForOutcomeAsync(transfers, id);
        Assert.Equal(("Failed", "BeneficiaryRejected"), (view.Outcome, view.FailureReason));

        // A repeat finds nothing to resend and changes neither the balance nor the audit trail.
        Assert.Equal(HttpStatusCode.Conflict, (await transfers.PostAsJsonAsync($"/transfers/{id}/operator-actions", resend, Ct)).StatusCode);
        Assert.Equal(1000m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));
        await using var db = new TransfersDbContext(new DbContextOptionsBuilder<TransfersDbContext>().UseNpgsql(transfersDb).Options);
        var audit = Assert.Single(await db.OperatorActions.Where(a => a.TransferId == id).ToListAsync(Ct));
        Assert.Equal(("Resend", "anna", "INC-1", "ReleasingFunds", "StepExhausted", (string?)null),
            (audit.Action, audit.Operator, audit.Reference, audit.StateBefore, audit.AttentionBefore, audit.Evidence));
    }

    [Fact]
    public async Task Racing_resends_and_replies_leave_one_command_per_resend_that_went_through()
    {
        var saves = new ParkedSaves();
        // Accounts stays down: a SettleFunds that is really sent waits in its queue, and no reply comes unless the test sends one.
        var (transfers, _, transfersDb, apps) = await StartAsync(b => b.Services.AddSingleton<IInterceptor>(saves), startAccounts: false);
        await using var _ = apps;
        var (twice, replyFirst, operatorFirst) = (Exhausted(), Exhausted(), Exhausted());
        await InsertAsync(transfersDb, twice, replyFirst, operatorFirst);
        Task<HttpResponseMessage> ResendAsync(Transfer transfer) => transfers.PostAsJsonAsync($"/transfers/{transfer.Id}/operator-actions",
            new { action = "Resend", @operator = "anna", reference = "INC-3", expectedVersion = transfer.Version }, Ct);
        static bool IsOperatorSave(DbContext db, Transfer transfer) =>
            db.ChangeTracker.Entries<OperatorAction>().Any(e => e.Entity.TransferId == transfer.Id);

        // Two operators at once: the first is parked just before it writes, the second commits, the first finds the row changed.
        var parked = saves.ParkFirst(db => IsOperatorSave(db, twice));
        var first = ResendAsync(twice);
        await parked.Reached;
        Assert.Equal(HttpStatusCode.OK, (await ResendAsync(twice)).StatusCode);
        parked.Release();
        Assert.Equal(HttpStatusCode.Conflict, (await first).StatusCode);
        // And one after the other, still before any reply: the flag is gone, so there is nothing to resend.
        Assert.Equal(HttpStatusCode.Conflict, (await ResendAsync(twice)).StatusCode);

        // A late reply commits while the operator's save is parked: the transfer completes and the resend is refused whole.
        parked = saves.ParkFirst(db => IsOperatorSave(db, replyFirst));
        var late = ResendAsync(replyFirst);
        await parked.Reached;
        await PublishAsync(apps, new FundsSettled(replyFirst.Id));
        await WaitForOutcomeAsync(transfers, replyFirst.Id, "Completed");
        parked.Release();
        Assert.Equal(HttpStatusCode.Conflict, (await late).StatusCode);

        // The other order: the reply's handler is parked, the operator commits, the handler loses, retries and completes.
        parked = saves.ParkFirst(db => !db.ChangeTracker.Entries<OperatorAction>().Any()
            && db.ChangeTracker.Entries<Transfer>().Any(e => e.Entity.Id == operatorFirst.Id && e.State == EntityState.Modified));
        await PublishAsync(apps, new FundsSettled(operatorFirst.Id));
        await parked.Reached;
        Assert.Equal(HttpStatusCode.OK, (await ResendAsync(operatorFirst)).StatusCode);
        parked.Release();
        await WaitForOutcomeAsync(transfers, operatorFirst.Id, "Completed");

        // One command, one audit row and one armed timer for each of the two resends that went through; nothing from the losers.
        Guid[] resent = [twice.Id, operatorFirst.Id];
        Guid[] commands = [(await apps.TakeAsync<SettleFunds>("settle-funds")).Message.TransferId,
            (await apps.TakeAsync<SettleFunds>("settle-funds")).Message.TransferId];
        Assert.Equal(resent.Order(), commands.Order());
        Assert.Equal(0u, await apps.CountAsync("settle-funds"));
        await using var db = new TransfersDbContext(new DbContextOptionsBuilder<TransfersDbContext>().UseNpgsql(transfersDb).Options);
        Assert.Equal(resent.Order(), (await db.OperatorActions.Select(a => a.TransferId).ToListAsync(Ct)).Order());
        Assert.Equal(2, await db.Database
            .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM wolverine.wolverine_incoming_envelopes WHERE status = 'Scheduled'")
            .SingleAsync(Ct));
        var stored = await db.Transfers.AsNoTracking().SingleAsync(t => t.Id == twice.Id, Ct);
        Assert.Equal((twice.TimeoutSequence + 1, 0, (TransferAttention?)null), (stored.TimeoutSequence, stored.StepAttempts, stored.Attention));
        // The parked handler lost and ran again on the operator's row. Had it overwritten that row instead, the resend's
        // timer would still be armed on a completed transfer, and only one of the two saves would show in the version.
        stored = await db.Transfers.AsNoTracking().SingleAsync(t => t.Id == operatorFirst.Id, Ct);
        Assert.Equal(((DateTimeOffset?)null, operatorFirst.Version + 2), (stored.TimeoutAt, stored.Version));
    }

    [Fact]
    public async Task Unrouted_flag_survives_and_resending_requires_the_current_attention_version()
    {
        var (transfers, _, transfersDb, apps) = await StartAsync(startAccounts: false);
        await using var _ = apps;
        var transfer = Exhausted();
        await InsertAsync(transfersDb, transfer);
        var url = $"/transfers/{transfer.Id}/operator-actions";
        var refusal = new FundsCommandRefused(transfer.Id, FundsRefusalReason.SettleWithoutReservation, transfer.TimeoutSequence + 1);
        var old = new { action = "Resend", @operator = "anna", reference = "INC-4", expectedVersion = transfer.Version };
        Assert.Equal(HttpStatusCode.BadRequest, (await transfers.PostAsJsonAsync(url,
            new { old.action, old.@operator, old.reference, old.expectedVersion, evidence = " " }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await transfers.PostAsJsonAsync(url, old, Ct)).StatusCode);

        // The alert consumer is running, but its binding is gone. The broker must retain the event for recovery.
        await apps.SetRouteBindingAsync("transfer-flagged", false);
        await PublishAsync(apps, refusal);
        var (message, raw) = await apps.TakeAsync<TransferFlagged>(MessagingSetup.UnroutedQueue);
        Assert.Equal(new TransferFlagged(transfer.Id, "ParticipantRefused", "SettlingFunds", "SettleWithoutReservation"), message);
        Assert.Equal("transfer-flagged", raw.RoutingKey);
        await using var db = new TransfersDbContext(new DbContextOptionsBuilder<TransfersDbContext>().UseNpgsql(transfersDb).Options);
        Assert.False(await db.TransferAlerts.AnyAsync(a => a.TransferId == transfer.Id, Ct));

        await apps.SetRouteBindingAsync("transfer-flagged", true);
        await apps.RedeliverAsync("transfer-flagged", raw);
        var firstAlert = await WaitForAlertAsync(transfersDb, transfer.Id);
        await apps.RedeliverAsync("transfer-flagged", raw);

        // Though another refusal stopped the same step, the original request refers to the previous version.
        var refused = await WaitForOutcomeAsync(transfers, transfer.Id, "NeedsAttention");
        Assert.Equal(HttpStatusCode.Conflict, (await transfers.PostAsJsonAsync(url, old, Ct)).StatusCode);
        Assert.Equal(1, await db.OperatorActions.CountAsync(a => a.TransferId == transfer.Id, Ct));
        Assert.Equal(HttpStatusCode.OK, (await transfers.PostAsJsonAsync(url, old with { expectedVersion = refused.Version }, Ct)).StatusCode);
        await PublishAsync(apps, refusal with { CommandSequence = transfer.TimeoutSequence + 2 });
        await Wait.UntilAsync(async () => await db.TransferAlerts.CountAsync(a => a.TransferId == transfer.Id, Ct) == 2,
            "two distinct alert events");
        Assert.Single(await db.TransferAlerts.Where(a => a.EventId == firstAlert.EventId).ToListAsync(Ct));
        Assert.Equal(2, await db.OperatorActions.CountAsync(a => a.TransferId == transfer.Id, Ct));
        Assert.Equal(2u, await apps.CountAsync("settle-funds"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unconsumed_reserve_expires_into_the_error_queue(bool unrouted)
    {
        // 15 s leaves room for a cold outbox: Wolverine drops a command that expires before it is sent, and then
        // nothing reaches the broker.
        var (transfers, accountsDb, _, apps) = await StartAsync(b => b.Configuration["SagaTimeouts:AccountsReply"] = "00:00:15",
            startAccounts: false);
        await using var _ = apps;

        if (unrouted)
            await apps.SetRouteBindingAsync("reserve-funds", false);
        var id = await PostAsync(transfers, AccountsDbContext.RichAccount, "DEMOAPPROVE");

        // Seen in its own queue first, so a send that was too slow can't be mistaken for a broken dead-letter route.
        await apps.ArrivedAsync(unrouted ? MessagingSetup.UnroutedQueue : "reserve-funds");
        var (expired, raw) = await apps.TakeAsync<ReserveFunds>(unrouted ? MessagingSetup.UnroutedExpiredQueue : "reserve-funds-error");
        Assert.Equal(new ReserveFunds(id, AccountsDbContext.RichAccount, 25m), expired);
        AssertExpired(raw);

        // Accounts only ever sees the release, so nothing is held at any point.
        if (unrouted)
            await apps.SetRouteBindingAsync("reserve-funds", true);
        await apps.Apps[0].StartAsync(Ct);
        var view = await WaitForOutcomeAsync(transfers, id);
        Assert.Equal(("Failed", "ReservationTimedOut"), (view.Outcome, view.FailureReason));
        Assert.Equal(1000m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));
        await using var db = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(accountsDb).Options);
        var marker = await db.Reservations.SingleAsync(r => r.TransferId == id, Ct);
        Assert.Equal((ReservationStatus.Released, (Guid?)null), (marker.Status, marker.AccountId));
    }

    [Fact]
    public async Task Unconsumed_submit_expires_into_the_error_queue()
    {
        // 10 s rather than the usual 3, so the command can be seen waiting before it expires.
        var (transfers, accountsDb, _, apps) = await StartAsync(b => b.Configuration["SagaTimeouts:PaymentsReply"] = "00:00:10",
            startPayments: false);
        await using var _ = apps;

        var id = await PostAsync(transfers, AccountsDbContext.RichAccount, "DEMOAPPROVE");

        await apps.ArrivedAsync("submit-payment");
        var (expired, raw) = await apps.TakeAsync<SubmitPayment>("submit-payment-error");
        Assert.Equal(new SubmitPayment(id, "DEMOAPPROVE", 25m), expired);
        AssertExpired(raw);

        // Payments only ever sees the cancel, so a payment it would have approved is never accepted.
        await apps.Apps[1].StartAsync(Ct);
        var view = await WaitForOutcomeAsync(transfers, id);
        Assert.Equal(("Failed", "PaymentCancelled"), (view.Outcome, view.FailureReason));
        Assert.Equal(1000m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));
        await using var scope = apps.Apps[1].Services.CreateAsyncScope();
        Assert.Equal(PaymentStatus.Cancelled, await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>()
            .Payments.Where(p => p.TransferId == id).Select(p => p.Status).SingleAsync(Ct));
    }

    private static readonly SagaTimeouts TestTimeouts = new() { AccountsReply = TimeSpan.FromMinutes(1), PaymentsReply = TimeSpan.FromSeconds(3) };

    private static CreateTransferRequest NewRequest() =>
        new(Guid.NewGuid(), AccountsDbContext.RichAccount, "DEMOAPPROVE", 25m, "EUR");

    private static Transfer Completed()
    {
        var (transfer, _) = Transfer.Create(NewRequest(), DateTimeOffset.UtcNow, TestTimeouts);
        transfer.Apply(new FundsReserved(transfer.Id), DateTimeOffset.UtcNow, TestTimeouts);
        transfer.Apply(new PaymentAccepted(transfer.Id, "SIM-1"), DateTimeOffset.UtcNow, TestTimeouts);
        transfer.Apply(new FundsSettled(transfer.Id), DateTimeOffset.UtcNow, TestTimeouts);
        return transfer;
    }

    // Settling, out of resends and flagged, with no timer armed.
    private static Transfer Exhausted()
    {
        var (timeouts, now) = (TestTimeouts with { MaxStepAttempts = 1 }, DateTimeOffset.UtcNow);
        var (transfer, _) = Transfer.Create(NewRequest(), now, timeouts);
        transfer.Apply(new FundsReserved(transfer.Id), now, timeouts);
        transfer.Apply(new PaymentAccepted(transfer.Id, "SIM-1"), now, timeouts);
        transfer.Apply(transfer.CurrentTimeout(), now, timeouts);
        transfer.Apply(transfer.CurrentTimeout(), now, timeouts);
        return transfer;
    }

    private static async Task InsertAsync(string connectionString, params Transfer[] transfers)
    {
        await using var db = new TransfersDbContext(new DbContextOptionsBuilder<TransfersDbContext>().UseNpgsql(connectionString).Options);
        db.Transfers.AddRange(transfers);
        await db.SaveChangesAsync(Ct);
    }

    // Over RabbitMQ, as if a participant had sent it.
    private static async Task PublishAsync(Hosts apps, object message)
    {
        await using var scope = apps.Apps[^1].Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMessageBus>().PublishAsync(message);
    }

    // RabbitMQ records why it dead-lettered a message in the first x-death entry.
    private static void AssertExpired(BasicGetResult raw)
    {
        var death = (IDictionary<string, object?>)((IList<object?>)raw.BasicProperties.Headers!["x-death"]!)[0]!;
        Assert.Equal("expired", Encoding.UTF8.GetString((byte[])death["reason"]!));
        Assert.True(death.ContainsKey("original-expiration"), "the TTL was not on the message itself");
    }

    private static async Task<TransferView> WaitForOutcomeAsync(HttpClient client, Guid id, string? outcome = null)
    {
        TransferView? view = null;
        await Wait.UntilAsync(async () =>
        {
            view = await client.GetFromJsonAsync<TransferView>($"/transfers/{id}", Ct);
            return outcome is null ? view!.Outcome != "Pending" : view!.Outcome == outcome;
        }, $"transfer {id}");
        return view!;
    }

    private static async Task<TransferAlert> WaitForAlertAsync(string connectionString, Guid transferId)
    {
        await using var db = new TransfersDbContext(new DbContextOptionsBuilder<TransfersDbContext>().UseNpgsql(connectionString).Options);
        TransferAlert? alert = null;
        await Wait.UntilAsync(async () => (alert = await db.TransferAlerts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.TransferId == transferId, Ct)) is not null, $"alert for {transferId}");
        return alert!;
    }

    private static async Task<TransferView> RunTransferAsync(HttpClient client, Guid accountId, string beneficiary) =>
        await WaitForOutcomeAsync(client, await PostAsync(client, accountId, beneficiary));

    private static async Task<Guid> PostAsync(HttpClient client, Guid accountId, string beneficiary)
    {
        var id = Guid.NewGuid();
        var created = await client.PostAsJsonAsync("/transfers",
            new { id, sourceAccountId = accountId, beneficiary, amount = 25.00m, currency = "EUR" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        return id;
    }

    private async Task<(HttpClient Transfers, string AccountsDb, string TransfersDb, Hosts Apps)> StartAsync(
        Action<WebApplicationBuilder>? configureTransfers = null, bool startAccounts = true, bool startPayments = true)
    {
        var vhost = await rabbit.NewVirtualHostAsync();
        var accountsDb = await postgres.NewDatabaseAsync();
        var paymentsDb = await postgres.NewDatabaseAsync();
        var transfersDb = await postgres.NewDatabaseAsync();

        var accounts = AccountsApp.Build([], b => Configure(b, accountsDb, vhost));
        await accounts.PrepareDatabaseAsync(Ct);
        var payments = PaymentsApp.Build([], b => Configure(b, paymentsDb, vhost));
        await payments.EnsureServiceSchemaAsync<PaymentsDbContext>(Ct);
        var transfers = TransfersApp.Build([], b =>
        {
            Configure(b, transfersDb, vhost);
            // A cold start (codegen on three hosts, fresh vhost) can take longer than 10 s to reserve.
            b.Configuration["SagaTimeouts:AccountsReply"] = "00:01:00";
            b.Configuration["SagaTimeouts:PaymentsReply"] = "00:00:03";
            b.Configuration["SagaTimeouts:WatchdogInterval"] = "00:00:01";
            b.Configuration["SagaTimeouts:WatchdogGrace"] = "00:00:01";
            configureTransfers?.Invoke(b);
        });
        await transfers.EnsureServiceSchemaAsync<TransfersDbContext>(Ct);

        var hosts = new Hosts([accounts, payments, transfers]);
        // A participant left stopped is started by the test later; Transfers has already declared its queues.
        if (startAccounts)
            await accounts.StartAsync(Ct);
        if (startPayments)
            await payments.StartAsync(Ct);
        await transfers.StartAsync(Ct);

        var address = transfers.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (new HttpClient { BaseAddress = new Uri(address) }, accountsDb, transfersDb, hosts);
    }

    private void Configure(WebApplicationBuilder builder, string connectionString, string vhost)
    {
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["urls"] = "http://127.0.0.1:0",
            ["ConnectionStrings:ServiceDb"] = connectionString,
            ["RabbitMq:Host"] = rabbit.Host,
            ["RabbitMq:Port"] = rabbit.Port.ToString(),
            ["RabbitMq:User"] = RabbitFixture.User,
            ["RabbitMq:Password"] = RabbitFixture.Password,
            ["RabbitMq:VirtualHost"] = vhost,
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
    }

    private static async Task<decimal> AvailableAsync(string connectionString, Guid accountId)
    {
        await using var db = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(connectionString).Options);
        return await db.Accounts.Where(a => a.Id == accountId).Select(a => a.Available).SingleAsync(Ct);
    }

    // Fails a save after its rows were written, so the handler's open transaction has something to roll back.
    private sealed class FailingSaves : SaveChangesInterceptor
    {
        public volatile Func<Transfer, bool> Fails = _ => false;

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default) =>
            data.Context!.ChangeTracker.Entries<Transfer>().Any(e => Fails(e.Entity))
                ? throw new InvalidOperationException("Injected save failure.")
                : ValueTask.FromResult(result);
    }

    private sealed class ChangingWatchdogPage : DbCommandInterceptor
    {
        private readonly TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource nextSweep = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile Transfer? toComplete;
        private Guid? previousSweep;

        public Task Changed => changed.Task;
        public void CompleteBetweenPages(Transfer transfer) => toComplete = transfer;
        public void AllowNextSweep() => nextSweep.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (toComplete is not { } transfer || !command.CommandText.StartsWith("-- Watchdog overdue page", StringComparison.Ordinal))
                return result;

            var sweep = eventData.Context!.ContextId.InstanceId;
            if (changed.Task.IsCompleted)
            {
                if (previousSweep != sweep)
                    await nextSweep.Task.WaitAsync(ct);
            }
            else if (previousSweep == sweep)
            {
                await using var update = command.Connection!.CreateCommand();
                update.CommandText = "UPDATE transfers SET timeout_at = NULL, state = 'Failed' WHERE id = @id";
                var parameter = update.CreateParameter();
                parameter.ParameterName = "id";
                parameter.Value = transfer.Id;
                update.Parameters.Add(parameter);
                await update.ExecuteNonQueryAsync(ct);
                changed.SetResult();
            }
            else
                previousSweep = sweep;

            return result;
        }
    }

    // Parks the first save a test picks, just before it writes, so the test decides which of two writers commits first.
    private sealed class ParkedSaves : SaveChangesInterceptor
    {
        private volatile Func<DbContext, Task> before = _ => Task.CompletedTask;

        public (Task Reached, Action Release) ParkFirst(Func<DbContext, bool> matches)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var taken = 0;
            before = async db =>
            {
                if (!matches(db) || Interlocked.Exchange(ref taken, 1) == 1)
                    return;
                reached.SetResult();
                await release.Task;
            };
            return (reached.Task.WaitAsync(TimeSpan.FromMinutes(1), Ct), release.SetResult);
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            await before(data.Context!);
            return result;
        }
    }

    private sealed record Hosts(WebApplication[] Apps) : IAsyncDisposable
    {
        // Watches a queue without consuming from it.
        public Task ArrivedAsync(string queue) => Wait.UntilAsync(async () => await CountAsync(queue) > 0, $"a message in {queue}");

        // Takes the next message off a queue nobody consumes, such as an error queue.
        public Task<(T Message, BasicGetResult Raw)> TakeAsync<T>(string queue) => OnChannelAsync(async channel =>
        {
            BasicGetResult? got = null;
            await Wait.UntilAsync(async () => (got = await channel.BasicGetAsync(queue, autoAck: true, Ct)) is not null,
                $"a message in {queue}");
            return (JsonSerializer.Deserialize<T>(got!.Body.Span, ContractsJsonContext.Default.Options)!, got);
        });

        public Task<uint> CountAsync(string queue) => OnChannelAsync(channel => channel.MessageCountAsync(queue, Ct));

        public Task SetRouteBindingAsync(string queue, bool bound) => OnChannelAsync(async channel =>
        {
            if (bound)
                await channel.QueueBindAsync(queue, MessagingSetup.RoutingExchange, queue, cancellationToken: Ct);
            else
                await channel.QueueUnbindAsync(queue, MessagingSetup.RoutingExchange, queue, cancellationToken: Ct);
            return true;
        });

        // Puts a taken message back exactly as it was, message ID included.
        public Task RedeliverAsync(string queue, BasicGetResult raw) => OnChannelAsync(async channel =>
        {
            await channel.BasicPublishAsync("", queue, mandatory: true, new BasicProperties(raw.BasicProperties), raw.Body, Ct);
            return true;
        });

        private async Task<T> OnChannelAsync<T>(Func<IChannel, Task<T>> use)
        {
            var rabbit = Apps[^1].Configuration.GetSection(RabbitMqOptions.Section).Get<RabbitMqOptions>()!;
            var factory = new ConnectionFactory
            {
                HostName = rabbit.Host, Port = rabbit.Port, UserName = rabbit.User, Password = rabbit.Password,
                VirtualHost = rabbit.VirtualHost,
            };
            await using var connection = await factory.CreateConnectionAsync(Ct);
            // With confirms a publish only returns once the broker has routed it to a queue.
            await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), Ct);
            return await use(channel);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var app in Apps.Reverse())
                await app.DisposeAsync();
        }
    }
}
