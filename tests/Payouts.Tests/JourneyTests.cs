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
    public async Task Provider_that_cannot_say_keeps_the_funds_held_until_it_answers()
    {
        // The provider takes the payment and then answers nothing definite, not even to the cancel.
        var provider = new ScriptedProvider();
        var (transfers, accountsDb, _, apps) = await StartAsync(b => b.Configuration["SagaTimeouts:MaxStepAttempts"] = "1",
            configurePayments: b => b.Services.AddSingleton<IPaymentProvider>(provider));
        await using var _ = apps;

        var id = await PostAsync(transfers, AccountsDbContext.RichAccount, "DEMOAPPROVE");
        var stopped = await WaitForOutcomeAsync(transfers, id, "NeedsAttention");

        // Nothing was guessed: the cancel is still open, so the reservation is too.
        Assert.Equal(("CancellingPayment", "StepExhausted"), (stopped.State, stopped.Attention));
        Assert.Equal(975m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));
        Assert.Contains("Cancel", provider.Calls);

        // The provider is back and says the payment went through. The operator's resend asks it again.
        provider.Then = new(ProviderOutcome.Accepted, "REF-9");
        var resend = new { action = "Resend", @operator = "anna", reference = "INC-7", expectedVersion = stopped.Version };
        Assert.Equal(HttpStatusCode.OK, (await transfers.PostAsJsonAsync($"/transfers/{id}/operator-actions", resend, Ct)).StatusCode);
        var view = await WaitForOutcomeAsync(transfers, id);

        Assert.Equal(("Completed", "REF-9"), (view.Outcome, view.BankReference));
        Assert.Equal(975m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));
    }

    [Fact]
    public async Task Provider_answer_is_stored_with_its_reply_or_not_at_all()
    {
        // The provider accepts, and storing its answer fails after the row was written.
        var fault = new FailingAnswers();
        var (transfers, accountsDb, _, apps) = await StartAsync(configurePayments: b =>
        {
            b.Services.AddSingleton<IPaymentProvider>(new ScriptedProvider { Then = new(ProviderOutcome.Accepted, "REF-4") });
            b.Services.AddSingleton<IInterceptor>(fault);
        });
        await using var _ = apps;

        var id = await PostAsync(transfers, AccountsDbContext.RichAccount, "DEMOAPPROVE");
        await fault.Failed;

        // The write went back with the reply it belongs to: no decision is stored that the saga was never told.
        Assert.Equal(PaymentStatus.Requested, await PaymentStatusAsync(apps, id));
        Assert.Equal("Pending", (await transfers.GetFromJsonAsync<TransferView>($"/transfers/{id}", Ct))!.Outcome);

        // Once storing works, a retry or the saga's cancel asks the provider again, and both commit together.
        fault.Fails = false;
        var view = await WaitForOutcomeAsync(transfers, id);
        Assert.Equal(("Completed", "REF-4"), (view.Outcome, view.BankReference));
        Assert.Equal(PaymentStatus.Accepted, await PaymentStatusAsync(apps, id));
        Assert.Equal(975m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));
    }

    [Fact]
    public async Task Lost_provider_response_is_checked_after_a_restart_and_paid_once()
    {
        // The provider carries the payment out, and the connection drops before its answer arrives.
        await using var provider = await HttpProvider.StartAsync();
        provider.Instead.Enqueue(context =>
        {
            context.Abort();
            return Task.CompletedTask;
        });
        // Keep the scheduled check in the database until the old host stops.
        var (transfers, accountsDb, _, apps) = await StartAsync(b => b.Configuration["SagaTimeouts:PaymentsReply"] = "00:01:00",
            configurePayments: b =>
            {
                b.Configuration["Provider:BaseUrl"] = provider.Url;
                b.Configuration["Provider:CheckDelay"] = "01:00:00";
            });
        await using var _ = apps;

        var id = await PostAsync(transfers, AccountsDbContext.RichAccount, "DEMOAPPROVE");
        await Wait.UntilAsync(async () => await PaymentStatusAsync(apps, id) == PaymentStatus.Unknown, "the lost response to be stored");
        await apps.Apps[1].StopAsync(Ct);

        // Paid at the provider and not known here: the saga is told nothing, so the funds stay held.
        Assert.Equal(1, provider.Paid);
        Assert.Equal(["PUT"], provider.Requests);
        var open = await transfers.GetFromJsonAsync<TransferView>($"/transfers/{id}", Ct);
        Assert.Equal(("Pending", "SubmittingPayment"), (open!.Outcome, open.State));
        Assert.Equal(975m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));

        // Make the existing check due while Payments is stopped.
        await using (var scope = apps.Apps[1].Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync("""
                UPDATE wolverine.wolverine_incoming_envelopes SET execution_time = now()
                WHERE status = 'Scheduled'
                """, Ct));
        }

        await apps.RestartPaymentsAsync();
        var view = await WaitForOutcomeAsync(transfers, id);
        Assert.Equal(("Completed", "HTTP-1"), (view.Outcome, view.BankReference));
        Assert.Equal(1, provider.Paid);
        Assert.Equal(["PUT", "GET"], provider.Requests);
        Assert.Equal(975m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));
    }

    [Fact]
    public async Task Payment_left_open_without_checks_is_reconciled_and_paid_once()
    {
        // The provider carries the payment out, and the connection drops before its answer arrives.
        await using var provider = await HttpProvider.StartAsync();
        provider.Instead.Enqueue(context =>
        {
            context.Abort();
            return Task.CompletedTask;
        });
        // No automatic check and no saga resend: only the reconciler asks again, once the first call had its time.
        var (transfers, accountsDb, _, apps) = await StartAsync(b => b.Configuration["SagaTimeouts:PaymentsReply"] = "00:05:00",
            configurePayments: b =>
            {
                b.Configuration["Provider:BaseUrl"] = provider.Url;
                b.Configuration["Provider:MaxChecks"] = "0";
                b.Configuration["Provider:CallTimeout"] = "00:00:05";
                b.Configuration["Provider:ReconcileInterval"] = "00:00:01";
            });
        await using var _ = apps;

        var id = await PostAsync(transfers, AccountsDbContext.RichAccount, "DEMOAPPROVE");
        var view = await WaitForOutcomeAsync(transfers, id);

        Assert.Equal(("Completed", "HTTP-1"), (view.Outcome, view.BankReference));
        Assert.Equal(1, provider.Paid);
        Assert.Equal(1, provider.Requests.Count(r => r == "PUT"));
        Assert.Contains("GET", provider.Requests);
        Assert.Equal(975m, await AvailableAsync(accountsDb, AccountsDbContext.RichAccount));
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
        var (transfers, _, transfersDb, apps) = await StartAsync(b => b.Services.AddSingleton<IInterceptor>(fault));
        await using var _ = apps;

        // A full batch of older timeouts whose handler keeps failing, and a healthy one behind them.
        var overdueSince = DateTimeOffset.UtcNow.AddMinutes(-3);
        var stuck = Enumerable.Range(0, 100)
            .Select(_ => Transfer.Create(NewRequest(), overdueSince, TestTimeouts).Transfer).ToArray();
        var stuckIds = stuck.Select(t => t.Id).ToHashSet();
        fault.Fails = t => stuckIds.Contains(t.Id);
        var (healthy, _) = Transfer.Create(NewRequest(), DateTimeOffset.UtcNow.AddMinutes(-2), TestTimeouts);
        await InsertAsync(transfersDb, [.. stuck, healthy]);

        var view = await WaitForOutcomeAsync(transfers, healthy.Id, timeout: TimeSpan.FromMinutes(4));
        Assert.Equal(("Failed", "ReservationTimedOut"), (view.Outcome, view.FailureReason));
        Assert.Equal("Pending", (await transfers.GetFromJsonAsync<TransferView>($"/transfers/{stuck[0].Id}", Ct))!.Outcome);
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

    private static async Task<TransferView> WaitForOutcomeAsync(HttpClient client, Guid id, string? outcome = null,
        TimeSpan? timeout = null)
    {
        TransferView? view = null;
        await Wait.UntilAsync(async () =>
        {
            view = await client.GetFromJsonAsync<TransferView>($"/transfers/{id}", Ct);
            return outcome is null ? view!.Outcome != "Pending" : view!.Outcome == outcome;
        }, $"transfer {id}", timeout);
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
        Action<WebApplicationBuilder>? configureTransfers = null, bool startAccounts = true, bool startPayments = true,
        Action<WebApplicationBuilder>? configurePayments = null)
    {
        var vhost = await rabbit.NewVirtualHostAsync();
        var accountsDb = await postgres.NewDatabaseAsync();
        var paymentsDb = await postgres.NewDatabaseAsync();
        var transfersDb = await postgres.NewDatabaseAsync();

        var accounts = AccountsApp.Build([], b => Configure(b, accountsDb, vhost));
        await accounts.PrepareDatabaseAsync(Ct);
        WebApplication BuildPayments() => PaymentsApp.Build([], b =>
        {
            Configure(b, paymentsDb, vhost);
            configurePayments?.Invoke(b);
        });
        var payments = BuildPayments();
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

        var hosts = new Hosts([accounts, payments, transfers], BuildPayments);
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

    private static async Task<PaymentStatus?> PaymentStatusAsync(Hosts apps, Guid transferId)
    {
        await using var scope = apps.Apps[1].Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Payments
            .Where(p => p.TransferId == transferId).Select(p => (PaymentStatus?)p.Status).SingleOrDefaultAsync(Ct);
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

    // Fails the statement that stores a provider's answer, after it ran, so the transaction around it has something to roll back.
    private sealed class FailingAnswers : DbCommandInterceptor
    {
        private readonly TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Fails = true;

        public Task Failed => failed.Task.WaitAsync(TimeSpan.FromMinutes(2), Ct);

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData data, int result,
            CancellationToken ct = default)
        {
            if (!Fails || !command.CommandText.Contains("UPDATE payments SET status", StringComparison.Ordinal))
                return ValueTask.FromResult(result);
            failed.TrySetResult();
            throw new InvalidOperationException("Injected failure after the answer was written.");
        }
    }

    private sealed record Hosts(WebApplication[] Apps, Func<WebApplication> BuildPayments) : IAsyncDisposable
    {
        // A new host on the same database and broker. Everything the old one kept in memory is gone.
        public async Task RestartPaymentsAsync()
        {
            await Apps[1].DisposeAsync();
            Apps[1] = BuildPayments();
            await Apps[1].StartAsync(Ct);
        }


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
