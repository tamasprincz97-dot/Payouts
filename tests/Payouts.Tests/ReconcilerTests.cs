using Microsoft.EntityFrameworkCore;
using Payouts.Payments;
using Xunit;

namespace Payouts.Tests;

// Which payments the reconciler asks about, against a real PostgreSQL.
public sealed class ReconcilerTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    // With the default settings the automatic checks take at most 10 minutes, plus one 1 minute interval.
    private static readonly TimeSpan Overdue = TimeSpan.FromMinutes(11);

    [Fact]
    public async Task Open_payment_is_selected_only_after_its_own_checks_had_their_time()
    {
        await using var db = await PaymentsAsync();
        var fresh = await InsertAsync(db, "Requested", Now - Overdue + TimeSpan.FromSeconds(1), 0);
        var old = await InsertAsync(db, "Unknown", Now - Overdue - TimeSpan.FromSeconds(1), 3);
        await InsertAsync(db, "Accepted", Now - TimeSpan.FromDays(30), 0);

        Assert.Equal([old], await PaymentReconciler.OverdueAsync(db, new(), Now, Ct));
        Assert.Equal([fresh, old], await PaymentReconciler.OverdueAsync(db, new(), Now + TimeSpan.FromSeconds(2), Ct));
    }

    private async Task<PaymentsDbContext> PaymentsAsync()
    {
        var db = new PaymentsDbContext(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseNpgsql(await postgres.NewDatabaseAsync()).Options);
        await db.Database.EnsureCreatedAsync(Ct);
        return db;
    }

    private static async Task<Guid> InsertAsync(PaymentsDbContext db, string status, DateTimeOffset createdAt, int checkAttempts)
    {
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO payments (transfer_id, status, beneficiary, amount, created_at, call_started_at, check_attempts)
            VALUES ({id}, {status}, 'DEMOAPPROVE', 25, {createdAt}, {createdAt}, {checkAttempts})
            """, Ct);
        return id;
    }
}
