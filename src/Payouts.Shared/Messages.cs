using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Payouts.Contracts;

public interface ICorrelatedByTransfer
{
    Guid TransferId { get; }
}

// Transfers -> Accounts
public sealed record ReserveFunds(Guid TransferId, Guid AccountId, decimal Amount) : ICorrelatedByTransfer;
public sealed record ReleaseFunds(Guid TransferId, int? CommandSequence = null) : ICorrelatedByTransfer;
public sealed record SettleFunds(Guid TransferId, int? CommandSequence = null) : ICorrelatedByTransfer;

// Accounts -> Transfers
public sealed record FundsReserved(Guid TransferId) : ICorrelatedByTransfer;
public sealed record FundsReservationFailed(Guid TransferId, ReservationFailureReason Reason) : ICorrelatedByTransfer;
public sealed record FundsReleased(Guid TransferId) : ICorrelatedByTransfer;
public sealed record FundsSettled(Guid TransferId) : ICorrelatedByTransfer;

// Accounts already stored the opposite outcome. The command sequence identifies the attempt it refused.
public sealed record FundsCommandRefused(Guid TransferId, FundsRefusalReason Reason, int? CommandSequence = null) : ICorrelatedByTransfer;

// Transfers -> Payments
public sealed record SubmitPayment(Guid TransferId, string Beneficiary, decimal Amount) : ICorrelatedByTransfer;
public sealed record CancelPayment(Guid TransferId) : ICorrelatedByTransfer;

// Payments -> Transfers
public sealed record PaymentAccepted(Guid TransferId, string BankReference) : ICorrelatedByTransfer;
public sealed record PaymentRejected(Guid TransferId, PaymentRejectionReason Reason) : ICorrelatedByTransfer;
public sealed record PaymentCancelled(Guid TransferId) : ICorrelatedByTransfer;

// Transfers -> operations: a transfer needs attention or first turns inconsistent.
// One event per change: a refusal sets both flags and is reported once, with Flag = ParticipantRefused.
public sealed record TransferFlagged(Guid TransferId, string Flag, string State, string Cause) : ICorrelatedByTransfer;

[JsonConverter(typeof(JsonStringEnumConverter<ReservationFailureReason>))]
public enum ReservationFailureReason
{
    InsufficientFunds,
    AccountNotFound,
    ReleasedBeforeReserved, // the release arrived first
}

[JsonConverter(typeof(JsonStringEnumConverter<FundsRefusalReason>))]
public enum FundsRefusalReason
{
    ReleaseOfSettledReservation,
    SettleWithoutReservation,
}

[JsonConverter(typeof(JsonStringEnumConverter<PaymentRejectionReason>))]
public enum PaymentRejectionReason
{
    BeneficiaryRejected,
}

/// <summary>One queue per message type: ReserveFunds goes to reserve-funds.</summary>
public static partial class MessageQueues
{
    public static IReadOnlyList<Type> Contracts { get; } =
        [.. typeof(ICorrelatedByTransfer).Assembly.GetTypes().Where(IsContract).OrderBy(t => t.Name, StringComparer.Ordinal)];

    public static bool IsContract(Type type) =>
        type.Assembly == typeof(ICorrelatedByTransfer).Assembly && type is { IsClass: true, IsAbstract: false }
        && typeof(ICorrelatedByTransfer).IsAssignableFrom(type);

    public static string NameFor(Type messageType) => KebabCase().Replace(messageType.Name, "-$1").ToLowerInvariant();

    public static string ErrorQueueFor(string queue) => queue + "-error";

    [GeneratedRegex("(?<!^)([A-Z])")]
    private static partial Regex KebabCase();
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ReserveFunds))]
[JsonSerializable(typeof(ReleaseFunds))]
[JsonSerializable(typeof(SettleFunds))]
[JsonSerializable(typeof(SubmitPayment))]
[JsonSerializable(typeof(CancelPayment))]
[JsonSerializable(typeof(FundsReserved))]
[JsonSerializable(typeof(FundsReservationFailed))]
[JsonSerializable(typeof(FundsReleased))]
[JsonSerializable(typeof(FundsSettled))]
[JsonSerializable(typeof(FundsCommandRefused))]
[JsonSerializable(typeof(PaymentAccepted))]
[JsonSerializable(typeof(PaymentRejected))]
[JsonSerializable(typeof(PaymentCancelled))]
[JsonSerializable(typeof(TransferFlagged))]
public sealed partial class ContractsJsonContext : JsonSerializerContext;
