using Microsoft.EntityFrameworkCore;
using Payouts.Contracts;
using Wolverine;

namespace Payouts.Transfers;

public sealed record TransferAlert(Guid EventId, Guid TransferId, string Flag, string State, string Cause, DateTimeOffset CreatedAt);

public static class TransferAlertHandler
{
    public static async Task Handle(TransferFlagged message, Envelope envelope, TransfersDbContext db, TimeProvider clock,
        CancellationToken ct)
    {
        // Redelivery keeps the envelope ID, while a later flag emits another event with its own ID.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO transfer_alerts (event_id, transfer_id, flag, state, cause, created_at)
            VALUES ({envelope.Id}, {message.TransferId}, {message.Flag}, {message.State}, {message.Cause}, {clock.GetUtcNow()})
            ON CONFLICT (event_id) DO NOTHING
            """, ct);
    }
}
