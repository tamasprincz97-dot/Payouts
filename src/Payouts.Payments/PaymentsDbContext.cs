using Microsoft.EntityFrameworkCore;
using Payouts.Contracts;

namespace Payouts.Payments;

/// <summary>Requested and Unknown are open; the other three are final and never change.</summary>
public enum PaymentStatus
{
    Requested, // intent stored, the provider has not answered
    Unknown,   // the provider was called and the outcome is not known
    Accepted,
    Rejected,
    Cancelled,
}

/// <summary>One payment per transfer. Its final status is written once, and every reply is read back from it.</summary>
public sealed class Payment
{
    public Guid TransferId { get; set; }
    public PaymentStatus Status { get; set; }
    public string? Beneficiary { get; set; }
    public decimal? Amount { get; set; }
    public string? BankReference { get; set; }
    public PaymentRejectionReason? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Set before the first provider call. Until then a cancel wins locally and the provider is never called.</summary>
    public DateTimeOffset? CallStartedAt { get; set; }
    public DateTimeOffset? CancelRequestedAt { get; set; }
    public int CheckAttempts { get; set; }

    public bool IsFinal => Status is PaymentStatus.Accepted or PaymentStatus.Rejected or PaymentStatus.Cancelled;

    /// <returns>Null while the payment is open.</returns>
    public ICorrelatedByTransfer? ToReply() => Status switch
    {
        PaymentStatus.Accepted => new PaymentAccepted(TransferId, BankReference!),
        PaymentStatus.Rejected => new PaymentRejected(TransferId, Reason!.Value),
        PaymentStatus.Cancelled => new PaymentCancelled(TransferId),
        _ => null,
    };
}

public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();

    protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSnakeCaseNamingConvention();

    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Payment>(e =>
    {
        e.ToTable("payments");
        e.HasKey(p => p.TransferId).HasName("pk_payments");
        e.Property(p => p.TransferId).ValueGeneratedNever();
        e.Property(p => p.Amount).HasPrecision(18, 2);
        e.Property(p => p.Status).HasConversion<string>();
        e.Property(p => p.Reason).HasConversion<string>();
        // The reconciler scans open payments, least asked first.
        e.HasIndex(p => new { p.CheckAttempts, p.CreatedAt, p.TransferId }).HasFilter("status IN ('Requested', 'Unknown')");
        e.Ignore(p => p.IsFinal);
    });
}
