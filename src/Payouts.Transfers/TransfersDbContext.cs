using Microsoft.EntityFrameworkCore;

namespace Payouts.Transfers;

/// <summary>What an operator did to a transfer. Written in the same transaction as the change itself.</summary>
public sealed class OperatorAction
{
    public long Id { get; set; }
    public Guid TransferId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Operator { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string StateBefore { get; set; } = string.Empty;
    // With the state this names the refusal: SettlingFunds was refused a settle, ReleasingFunds a release.
    public string AttentionBefore { get; set; } = string.Empty;
    public string StateAfter { get; set; } = string.Empty;
    // What a close rests on: the bank's reference for Completed, the recovery's reference for Failed.
    public string? Evidence { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class TransfersDbContext(DbContextOptions<TransfersDbContext> options) : DbContext(options)
{
    public DbSet<Transfer> Transfers => Set<Transfer>();
    public DbSet<OperatorAction> OperatorActions => Set<OperatorAction>();
    public DbSet<TransferAlert> TransferAlerts => Set<TransferAlert>();

    protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSnakeCaseNamingConvention();

    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Transfer>(e =>
    {
        e.ToTable("transfers", table =>
        {
            table.HasCheckConstraint("ck_transfers_amount", "amount > 0");
            table.HasCheckConstraint("ck_transfers_currency", "currency = 'EUR'");
        });
        e.HasKey(t => t.Id).HasName("pk_transfers");
        e.Property(t => t.Id).ValueGeneratedNever();
        e.Property(t => t.Amount).HasPrecision(18, 2);
        e.Property(t => t.Currency).HasColumnType("character(3)");
        e.Property(t => t.State).HasConversion<string>();
        e.Property(t => t.FailureReason).HasConversion<string>();
        e.Property(t => t.Attention).HasConversion<string>();
        // The watchdog scans for overdue timers.
        e.HasIndex(t => new { t.TimeoutAt, t.Id }).HasFilter("timeout_at IS NOT NULL");
        // Wolverine bumps Version on every save, so a lost race becomes a retry.
        e.Property(t => t.Version).IsConcurrencyToken();
        e.Ignore(t => t.IsTerminal);
    }).Entity<OperatorAction>(e =>
    {
        e.ToTable("operator_actions");
        e.HasIndex(a => a.TransferId);
    }).Entity<TransferAlert>(e =>
    {
        e.ToTable("transfer_alerts");
        e.HasKey(a => a.EventId);
        e.HasIndex(a => a.TransferId);
    });
}
