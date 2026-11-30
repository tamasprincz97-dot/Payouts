using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Payouts.Accounts;
using Payouts.Contracts;
using Payouts.Payments;
using Payouts.Transfers;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Xunit;

namespace Payouts.Tests;

// Accounts and Payments logic against a real PostgreSQL, without the broker.
public sealed class ParticipantTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task Insufficient_funds_are_rejected_and_replayed_the_same()
    {
        await using var db = await AccountsAsync();
        var reserve = new ReserveFunds(Guid.NewGuid(), AccountsDbContext.PoorAccount, 100m);

        var first = await FundsHandler.ReserveAsync(db, reserve, Now, Ct);
        await db.SaveChangesAsync(Ct);
        var replay = await FundsHandler.ReserveAsync(db, reserve, Now, Ct);

        Assert.Equal(new FundsReservationFailed(reserve.TransferId, ReservationFailureReason.InsufficientFunds), first);
        Assert.Equal(first, replay);
    }

    [Fact]
    public async Task Duplicate_release_returns_funds_once()
    {
        await using var db = await AccountsAsync();
        var transferId = Guid.NewGuid();

        await FundsHandler.ReserveAsync(db, new ReserveFunds(transferId, AccountsDbContext.RichAccount, 100m), Now, Ct);
        await db.SaveChangesAsync(Ct);
        for (var i = 0; i < 2; i++)
        {
            await FundsHandler.ReleaseAsync(db, new ReleaseFunds(transferId), Now, Ct);
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(1000m, await AvailableAsync(db, AccountsDbContext.RichAccount));
    }

    [Fact]
    public async Task Release_before_reserve_blocks_the_late_reserve()
    {
        await using var db = await AccountsAsync();
        var transferId = Guid.NewGuid();

        await FundsHandler.ReleaseAsync(db, new ReleaseFunds(transferId), Now, Ct);
        await db.SaveChangesAsync(Ct);
        var reply = await FundsHandler.ReserveAsync(db, new ReserveFunds(transferId, AccountsDbContext.RichAccount, 100m), Now, Ct);

        Assert.Equal(new FundsReservationFailed(transferId, ReservationFailureReason.ReleasedBeforeReserved), reply);
        Assert.Equal(1000m, await AvailableAsync(db, AccountsDbContext.RichAccount));
    }

    [Fact]
    public async Task First_payment_decision_wins()
    {
        await using var db = await PaymentsAsync();
        var transferId = Guid.NewGuid();

        var cancel = await PaymentHandler.CancelAsync(db, new CancelPayment(transferId), Now, Ct);
        var lateSubmit = await PaymentHandler.SubmitAsync(db, new SubmitPayment(transferId, "DEMOAPPROVE", 25m), Now, Ct);

        Assert.Equal(new PaymentCancelled(transferId), cancel);
        Assert.Equal(cancel, lateSubmit);
    }

    [Fact]
    public async Task Unknown_outcome_is_checked_before_any_reply()
    {
        await using var db = await PaymentsAsync();
        var id = Guid.NewGuid();
        var submit = new SubmitPayment(id, "ANY", 25m);
        var provider = new ScriptedProvider(null, new(ProviderOutcome.Unknown), new(ProviderOutcome.Accepted, "REF-1"));

        Assert.Equal(new CallProvider(id), await PaymentHandler.SubmitAsync(db, submit, Now, Ct));
        Assert.Null(await PaymentHandler.SubmitAsync(db, submit, Now, Ct));

        Assert.Equal((null, TimeSpan.FromSeconds(2)), await CallAsync(db, provider, id));
        Assert.Equal((null, TimeSpan.FromSeconds(4)), await CallAsync(db, provider, id));

        var accepted = new PaymentAccepted(id, "REF-1");
        Assert.Equal((accepted, null), await CallAsync(db, provider, id));
        Assert.Equal(["Submit", "Get", "Get"], provider.Calls);

        Assert.Equal((accepted, null), await CallAsync(db, provider, id));
        Assert.Equal(accepted, await PaymentHandler.CancelAsync(db, new CancelPayment(id), Now, Ct));
        Assert.Equal(3, provider.Calls.Count);
    }

    [Fact]
    public async Task Payment_is_resubmitted_only_inside_the_key_window()
    {
        await using var db = await PaymentsAsync();
        var forgotten = Guid.NewGuid();
        await PaymentHandler.SubmitAsync(db, new SubmitPayment(forgotten, "ANY", 25m), Now, Ct);

        // The provider never saw a call that failed: inside the key window it is submitted again.
        var provider = new ScriptedProvider(null, new(ProviderOutcome.NotFound), new(ProviderOutcome.Rejected));
        await CallAsync(db, provider, forgotten);
        Assert.Equal((new PaymentRejected(forgotten, PaymentRejectionReason.BeneficiaryRejected), null), await CallAsync(db, provider, forgotten));
        Assert.Equal(["Submit", "Get", "Submit"], provider.Calls);

        // The first result was never stored and the provider has now forgotten the key.
        var id = Guid.NewGuid();
        await PaymentHandler.SubmitAsync(db, new SubmitPayment(id, "ANY", 25m), Now, Ct);
        provider = new ScriptedProvider(new ProviderAnswer(ProviderOutcome.Accepted, "REF-3"))
            { Then = new(ProviderOutcome.NotFound) };
        Assert.IsType<ProviderAnswered>(await AskAsync(db, provider, id));
        Assert.Equal((null, TimeSpan.FromSeconds(2)), await CallAsync(db, provider, id, Now.AddDays(1).AddSeconds(-5)));
        Assert.Equal(["Submit", "Get"], provider.Calls);
    }

    [Fact]
    public async Task Cancel_wins_here_before_the_call_and_is_the_providers_decision_after_it()
    {
        await using var db = await PaymentsAsync();
        var (early, paid) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { early, paid })
            await PaymentHandler.SubmitAsync(db, new SubmitPayment(id, "ANY", 25m), Now, Ct);

        // Before the call: cancelled locally, and the call that was already queued never reaches the provider.
        var provider = new ScriptedProvider();
        Assert.Equal(new PaymentCancelled(early), await PaymentHandler.CancelAsync(db, new CancelPayment(early), Now, Ct));
        Assert.Equal((new PaymentCancelled(early), null), await CallAsync(db, provider, early));
        Assert.Empty(provider.Calls);

        // After the call the provider is asked, and it may answer that the payment went through.
        provider = new ScriptedProvider(null, new(ProviderOutcome.Accepted, "REF-3"));
        await CallAsync(db, provider, paid);
        Assert.Equal(new CallProvider(paid), await PaymentHandler.CancelAsync(db, new CancelPayment(paid), Now, Ct));
        Assert.Equal((new PaymentAccepted(paid, "REF-3"), null), await CallAsync(db, provider, paid));
        Assert.Equal(["Submit", "Cancel"], provider.Calls);
    }

    [Fact]
    public async Task Payments_upgrade_keeps_stored_decisions_and_can_run_twice()
    {
        await using var db = await PaymentsAsync();
        var id = Guid.NewGuid();
        await PaymentHandler.CancelAsync(db, new CancelPayment(id), Now, Ct);
        var before = await IndexesAsync(db);
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE payments DROP COLUMN call_started_at, DROP COLUMN cancel_requested_at, DROP COLUMN check_attempts", Ct);

        var upgrade = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ops", "payments-schema-upgrade.sql"), Ct);
        await db.Database.ExecuteSqlRawAsync(upgrade, Ct);
        await db.Database.ExecuteSqlRawAsync(upgrade, Ct);
        Assert.Contains("ix_payments_check_attempts_created_at_transfer_id", before);
        Assert.Equal(before, await IndexesAsync(db));

        Assert.Equal(new PaymentCancelled(id),
            await PaymentHandler.SubmitAsync(db, new SubmitPayment(id, "DEMOAPPROVE", 25m), Now, Ct));
    }

    private async Task<PaymentsDbContext> PaymentsAsync()
    {
        var db = new PaymentsDbContext(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseNpgsql(await postgres.NewDatabaseAsync()).Options);
        await db.Database.EnsureCreatedAsync(Ct);
        return db;
    }

    private static async Task<(ICorrelatedByTransfer? Reply, TimeSpan? CheckIn)> CallAsync(PaymentsDbContext db, IPaymentProvider provider,
        Guid transferId, DateTimeOffset? now = null)
    {
        var result = await AskAsync(db, provider, transferId, now);
        return result is ProviderAnswered answer ? await PaymentHandler.StoreAsync(db, new(), answer, Ct) : (result, null);
    }

    private static Task<ICorrelatedByTransfer?> AskAsync(PaymentsDbContext db, IPaymentProvider provider,
        Guid transferId, DateTimeOffset? now = null) =>
        PaymentHandler.CallAsync(db, provider, new(), transferId, new FixedClock(now ?? Now), NullLogger.Instance, Ct);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static Task<List<string>> IndexesAsync(PaymentsDbContext db) =>
        db.Database.SqlQuery<string>($"""
            SELECT indexname AS "Value" FROM pg_indexes WHERE tablename = 'payments' ORDER BY indexname
            """).ToListAsync(Ct);

    [Fact]
    public async Task Over_http_only_a_clear_answer_decides_a_payment()
    {
        await using var stub = await HttpProvider.StartAsync();
        await using var app = PaymentsWith(stub, minimumCalls: 1000, callTimeout: "00:00:03");
        var provider = app.Services.GetRequiredService<IPaymentProvider>();
        var key = Guid.NewGuid();

        Assert.Equal(new ProviderAnswer(ProviderOutcome.NotFound), await provider.GetAsync(key, Ct));
        var cancelled = Guid.NewGuid();
        Assert.Equal(new ProviderAnswer(ProviderOutcome.Cancelled), await provider.CancelAsync(cancelled, Ct));

        // None of these is an answer: a server error, a 404 to a submit, no answer in time, and a status nobody mapped.
        stub.Instead.Enqueue(context => Task.FromResult(context.Response.StatusCode = 503));
        await Assert.ThrowsAsync<HttpRequestException>(() => provider.SubmitAsync(key, "ANY", 25m, Ct));
        stub.Instead.Enqueue(context => Task.FromResult(context.Response.StatusCode = 404));
        await Assert.ThrowsAsync<HttpRequestException>(() => provider.SubmitAsync(key, "ANY", 25m, Ct));
        stub.Instead.Enqueue(context => Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted));
        await Assert.ThrowsAsync<TimeoutRejectedException>(() => provider.SubmitAsync(key, "ANY", 25m, Ct));
        stub.Instead.Enqueue(context => context.Response.WriteAsJsonAsync(new { status = "on_hold" }, Ct));
        Assert.Equal(new ProviderAnswer(ProviderOutcome.Unknown), await provider.SubmitAsync(key, "ANY", 25m, Ct));
        stub.Instead.Enqueue(context => context.Response.WriteAsJsonAsync(new { status = "Accepted", reference = " " }, Ct));
        Assert.Equal(new ProviderAnswer(ProviderOutcome.Unknown), await provider.GetAsync(key, Ct));

        Assert.Equal(new ProviderAnswer(ProviderOutcome.Accepted, "HTTP-1"), await provider.GetAsync(key, Ct));
    }

    [Fact]
    public async Task Failing_answers_open_the_circuit_without_retries_until_the_break_is_over()
    {
        await using var stub = await HttpProvider.StartAsync();
        await using var app = PaymentsWith(stub);
        var provider = app.Services.GetRequiredService<IPaymentProvider>();
        var key = Guid.NewGuid();

        // One failing answer is one request: nothing is sent again.
        stub.Instead.Enqueue(context => Task.FromResult(context.Response.StatusCode = 503));
        await Assert.ThrowsAsync<HttpRequestException>(() => provider.SubmitAsync(key, "ANY", 25m, Ct));
        Assert.Single(stub.Requests);
        stub.Instead.Enqueue(context => Task.FromResult(context.Response.StatusCode = 429));
        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetAsync(key, Ct));

        // Open: the call fails here and the provider never sees it.
        await Assert.ThrowsAnyAsync<BrokenCircuitException>(() => provider.GetAsync(key, Ct));
        await Assert.ThrowsAnyAsync<BrokenCircuitException>(() => provider.CancelAsync(key, Ct));
        Assert.Equal(2, stub.Requests.Count);

        // After the break a call reaches the provider again, which carried out the first submit.
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        Assert.Equal(new ProviderAnswer(ProviderOutcome.Accepted, "HTTP-1"), await provider.GetAsync(key, Ct));
        Assert.Equal(3, stub.Requests.Count);
    }

    [Fact]
    public async Task Provider_that_does_not_answer_in_time_opens_the_circuit()
    {
        await using var stub = await HttpProvider.StartAsync();
        await using var app = PaymentsWith(stub, callTimeout: "00:00:02");
        var provider = app.Services.GetRequiredService<IPaymentProvider>();

        for (var i = 0; i < 2; i++)
        {
            stub.Instead.Enqueue(context => Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted));
            await Assert.ThrowsAsync<TimeoutRejectedException>(() => provider.GetAsync(Guid.NewGuid(), Ct));
        }

        await Assert.ThrowsAnyAsync<BrokenCircuitException>(() => provider.GetAsync(Guid.NewGuid(), Ct));
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task Unknown_keys_on_a_status_check_do_not_open_the_circuit()
    {
        await using var stub = await HttpProvider.StartAsync();
        await using var app = PaymentsWith(stub);
        var provider = app.Services.GetRequiredService<IPaymentProvider>();

        for (var i = 0; i < 5; i++)
            Assert.Equal(new ProviderAnswer(ProviderOutcome.NotFound), await provider.GetAsync(Guid.NewGuid(), Ct));
        Assert.Equal(5, stub.Requests.Count);
    }

    private static WebApplication PaymentsWith(HttpProvider stub, int minimumCalls = 2, string callTimeout = "00:00:10") =>
        PaymentsApp.Build([], builder =>
        {
            builder.Configuration["ConnectionStrings:ServiceDb"] = "Host=localhost;Database=unused;Username=unused";
            builder.Configuration["Provider:BaseUrl"] = stub.Url;
            builder.Configuration["Provider:CallTimeout"] = callTimeout;
            builder.Configuration["Provider:CircuitMinimumCalls"] = minimumCalls.ToString(CultureInfo.InvariantCulture);
            builder.Configuration["Provider:CircuitBreakDuration"] = "00:00:02";
        });

    [Fact]
    public async Task Release_after_settle_is_refused()
    {
        await using var db = await AccountsAsync();
        var transferId = Guid.NewGuid();
        await FundsHandler.ReserveAsync(db, new ReserveFunds(transferId, AccountsDbContext.RichAccount, 100m), Now, Ct);
        await db.SaveChangesAsync(Ct);
        await FundsHandler.SettleAsync(db, new SettleFunds(transferId), Now, Ct);
        await db.SaveChangesAsync(Ct);

        for (var i = 0; i < 2; i++)
        {
            var reply = await FundsHandler.ReleaseAsync(db, new ReleaseFunds(transferId, 3), Now, Ct);
            await db.SaveChangesAsync(Ct);
            Assert.Equal(new FundsCommandRefused(transferId, FundsRefusalReason.ReleaseOfSettledReservation, 3), reply);
        }

        Assert.Equal(900m, await AvailableAsync(db, AccountsDbContext.RichAccount));
        Assert.Equal(ReservationStatus.Settled,
            await db.Reservations.AsNoTracking().Where(r => r.TransferId == transferId).Select(r => r.Status).SingleAsync(Ct));
    }

    [Fact]
    public async Task Runbook_corrections_move_money_once()
    {
        await using var db = await AccountsAsync();
        await db.Database.ExecuteSqlRawAsync(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "ops", "accounts-correction.sql"), Ct), Ct);
        var transferId = Guid.NewGuid();
        var (credit, debit) = (Guid.NewGuid(), Guid.NewGuid());
        await FundsHandler.ReserveAsync(db, new ReserveFunds(transferId, AccountsDbContext.RichAccount, 100m), Now, Ct);
        await db.SaveChangesAsync(Ct);
        await FundsHandler.SettleAsync(db, new SettleFunds(transferId), Now, Ct);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        Assert.False(await CorrectAsync(db, credit, "CreditSettled", null));
        Assert.False(await CorrectAsync(db, credit, "CreditSettled", "Unknown"));
        Assert.Equal(900m, await AvailableAsync(db, AccountsDbContext.RichAccount));

        await using var concurrent = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).Options);
        var results = await Task.WhenAll(CorrectAsync(db, credit, "CreditSettled", "Cancelled"),
            CorrectAsync(concurrent, credit, "CreditSettled", "Cancelled"));
        Assert.Single(results, applied => applied);
        Assert.Equal(1000m, await AvailableAsync(db, AccountsDbContext.RichAccount));
        Assert.Equal(new FundsReleased(transferId), await FundsHandler.ReleaseAsync(db, new ReleaseFunds(transferId), Now, Ct));
        db.ChangeTracker.Clear();

        // A failed debit must leave its receipt and the reservation untouched.
        await db.Accounts.Where(a => a.Id == AccountsDbContext.RichAccount)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.Available, 50m), Ct);
        var failure = await Assert.ThrowsAsync<PostgresException>(() => CorrectAsync(db, debit, "DebitReleased", "Accepted"));
        Assert.Equal("ck_accounts_available", failure.ConstraintName);
        Assert.Equal(50m, await AvailableAsync(db, AccountsDbContext.RichAccount));
        Assert.Equal(ReservationStatus.Released, await db.Reservations.AsNoTracking()
            .Where(r => r.TransferId == transferId).Select(r => r.Status).SingleAsync(Ct));
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM account_corrections").SingleAsync(Ct));

        await db.Accounts.Where(a => a.Id == AccountsDbContext.RichAccount)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.Available, 1000m), Ct);
        Assert.True(await CorrectAsync(db, debit, "DebitReleased", "Accepted"));
        // The intervening debit restored Settled, but the original credit's receipt still prevents a replay.
        Assert.False(await CorrectAsync(db, credit, "CreditSettled", "Cancelled"));
        Assert.Equal(900m, await AvailableAsync(db, AccountsDbContext.RichAccount));
        Assert.Equal(new FundsSettled(transferId), await FundsHandler.SettleAsync(db, new SettleFunds(transferId), Now, Ct));

        Task<bool> CorrectAsync(AccountsDbContext context, Guid correction, string operation, string? paymentStatus) =>
            context.Database.SqlQuery<bool>($"""
                SELECT correct_reservation({correction}, {transferId}, {operation}, {paymentStatus}, {"INC-5"}) AS "Value"
                """).SingleAsync(Ct);
    }

    private async Task<AccountsDbContext> AccountsAsync()
    {
        var db = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql(await postgres.NewDatabaseAsync()).Options);
        await db.Database.EnsureCreatedAsync(Ct);
        await db.SeedAsync(Ct);
        return db;
    }

    [Fact]
    public async Task Transfers_upgrade_preserves_demo_data_and_can_run_twice()
    {
        await using var db = new TransfersDbContext(new DbContextOptionsBuilder<TransfersDbContext>()
            .UseNpgsql(await postgres.NewDatabaseAsync()).Options);
        await db.Database.EnsureCreatedAsync(Ct);
        var (transfer, _) = Transfer.Create(new(Guid.NewGuid(), AccountsDbContext.RichAccount, "DEMOAPPROVE", 25m, "EUR"),
            Now, new SagaTimeouts { AccountsReply = TimeSpan.FromSeconds(10), PaymentsReply = TimeSpan.FromSeconds(10) });
        db.Transfers.Add(transfer);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        // The public demo schema predates attention, alerts and the operator audit table.
        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE transfer_alerts, operator_actions;
            ALTER TABLE transfers DROP COLUMN attention, DROP COLUMN inconsistent;
            DROP INDEX ix_transfers_timeout_at_id;
            """, Ct);
        var upgrade = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ops", "transfers-schema-upgrade.sql"), Ct);
        await db.Database.ExecuteSqlRawAsync(upgrade, Ct);
        await db.Database.ExecuteSqlRawAsync(upgrade, Ct);
        var stored = await db.Transfers.SingleAsync(t => t.Id == transfer.Id, Ct);
        Assert.False(stored.Inconsistent);
        Assert.Null(stored.Attention);
        Assert.Equal(25m, stored.Amount);
        Assert.Empty(await db.TransferAlerts.ToListAsync(Ct));
    }

    private static Task<decimal> AvailableAsync(AccountsDbContext db, Guid accountId) =>
        db.Accounts.AsNoTracking().Where(a => a.Id == accountId).Select(a => a.Available).SingleAsync(Ct);
}
