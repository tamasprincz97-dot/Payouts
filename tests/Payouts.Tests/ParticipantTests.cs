using Microsoft.EntityFrameworkCore;
using Npgsql;
using Payouts.Accounts;
using Payouts.Contracts;
using Payouts.Payments;
using Payouts.Transfers;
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
        await using var db = new PaymentsDbContext(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseNpgsql(await postgres.NewDatabaseAsync()).Options);
        await db.Database.EnsureCreatedAsync(Ct);
        var transferId = Guid.NewGuid();

        var cancel = await PaymentHandler.CancelAsync(db, new CancelPayment(transferId), Now, Ct);
        var lateSubmit = await PaymentHandler.SubmitAsync(db, new SubmitPayment(transferId, "DEMOAPPROVE", 25m), Now, Ct);

        Assert.Equal(new PaymentCancelled(transferId), cancel);
        Assert.Equal(cancel, lateSubmit);
    }

    [Fact]
    public async Task Settle_without_reservation_is_refused()
    {
        await using var db = await AccountsAsync();
        var transferId = Guid.NewGuid();

        var reply = await FundsHandler.SettleAsync(db, new SettleFunds(transferId, 4), Now, Ct);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(new FundsCommandRefused(transferId, FundsRefusalReason.SettleWithoutReservation, 4), reply);
        Assert.False(await db.Reservations.AnyAsync(r => r.TransferId == transferId, Ct));
    }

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
        var stored = await db.Transfers.SingleAsync(t => t.Id == transfer.Id, Ct);
        Assert.False(stored.Inconsistent);
        Assert.Null(stored.Attention);
        Assert.Equal(25m, stored.Amount);

        // The first operator schema stored actions without evidence or the previous attention.
        db.OperatorActions.Add(new OperatorAction
        {
            TransferId = transfer.Id, Action = "Resend", Operator = "anna", Reference = "INC-6",
            StateBefore = "SettlingFunds", StateAfter = "SettlingFunds", CreatedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE operator_actions DROP COLUMN attention_before, DROP COLUMN evidence", Ct);
        await db.Database.ExecuteSqlRawAsync(upgrade, Ct);
        await db.Database.ExecuteSqlRawAsync(upgrade, Ct);
        var audit = await db.OperatorActions.SingleAsync(Ct);
        Assert.Equal(("INC-6", "Unknown", (string?)null), (audit.Reference, audit.AttentionBefore, audit.Evidence));
        Assert.Empty(await db.TransferAlerts.ToListAsync(Ct));
    }

    private static Task<decimal> AvailableAsync(AccountsDbContext db, Guid accountId) =>
        db.Accounts.AsNoTracking().Where(a => a.Id == accountId).Select(a => a.Available).SingleAsync(Ct);
}
