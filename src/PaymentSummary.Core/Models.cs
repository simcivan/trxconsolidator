namespace PaymentSummary.Core;

/// <summary>Business meaning of a transaction. Drives which summary column it lands in.</summary>
public enum TransactionType { Payment, Refund, Fee, Payout, Other }

/// <summary>
/// Canonical, provider-independent transaction. Amount is SIGNED from the merchant's point of view:
/// positive = money in, negative = money out. Timestamp is always UTC.
/// </summary>
public sealed record Transaction(
    string Provider,
    string Id,
    DateTimeOffset TimestampUtc,
    decimal Amount,
    string Currency,
    string Description,
    TransactionType Type);

/// <summary>A rejected row (or a file-level problem when Line is 0).</summary>
public sealed record RowError(string File, long Line, string Message);

/// <summary>Raised in fail-fast mode on the first problem.</summary>
public sealed class ImportException(string message) : Exception(message);

/// <summary>Canonical fields every provider must be able to supply (type is optional).</summary>
public enum Field { Id = 0, Date = 1, Amount = 2, Currency = 3, Description = 4, Type = 5 }

/// <summary>One untyped record produced by a reader: values indexed by <see cref="Field"/>.</summary>
public readonly record struct RawRecord(long Line, string?[]? Values, bool AmountIsNumber, string? Error)
{
    public static RawRecord Bad(long line, string error) => new(line, null, false, error);
}
