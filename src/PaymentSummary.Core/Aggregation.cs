using System.Globalization;

namespace PaymentSummary.Core;

public readonly record struct YearMonth(int Year, int Month) : IComparable<YearMonth>
{
    public int CompareTo(YearMonth o) => (Year * 12 + Month).CompareTo(o.Year * 12 + o.Month);
    public override string ToString() => $"{Year:D4}-{Month:D2}";

    public static YearMonth Parse(string s) =>
        DateTime.TryParseExact(s, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? new YearMonth(d.Year, d.Month)
            : throw new FormatException($"'{s}' is not a month; use yyyy-MM.");
}

/// <summary>One line of the final report: a month × currency (× provider when broken down).</summary>
public sealed record MonthlySummaryRow(
    string Month, string Provider, string Currency, long Count,
    decimal Payments, decimal Refunds, decimal Fees, decimal Payouts, decimal Other)
{
    /// <summary>Net = everything that changes the merchant's earnings. Payouts are transfers to the bank, so excluded.</summary>
    public decimal Net => Payments + Refunds + Fees + Other;
}

/// <summary>
/// Streaming aggregator: keeps only one small bucket per (month, currency[, provider]) so memory does not
/// grow with the number of transactions. Instances are single-threaded; parallel workers each own one and merge.
/// </summary>
public sealed class SummaryAggregator(TimeZoneInfo reportingZone, bool byProvider, YearMonth? from = null, YearMonth? to = null)
{
    private readonly record struct Key(YearMonth Month, string Currency, string Provider);

    private sealed class Bucket
    {
        public long Count;
        public decimal Payments, Refunds, Fees, Payouts, Other;
    }

    private readonly Dictionary<Key, Bucket> _buckets = [];
    private readonly bool _utc = reportingZone.Equals(TimeZoneInfo.Utc);

    /// <summary>Adds a transaction; false when its month is outside the requested range.</summary>
    public bool Add(Transaction t)
    {
        var local = _utc ? t.TimestampUtc : TimeZoneInfo.ConvertTime(t.TimestampUtc, reportingZone);
        var ym = new YearMonth(local.Year, local.Month);
        if ((from is { } f && ym.CompareTo(f) < 0) || (to is { } u && ym.CompareTo(u) > 0)) return false;

        var key = new Key(ym, t.Currency, byProvider ? t.Provider : "ALL");
        if (!_buckets.TryGetValue(key, out var b)) _buckets[key] = b = new Bucket();
        b.Count++;
        switch (t.Type)
        {
            case TransactionType.Payment: b.Payments += t.Amount; break;
            case TransactionType.Refund: b.Refunds += t.Amount; break;
            case TransactionType.Fee: b.Fees += t.Amount; break;
            case TransactionType.Payout: b.Payouts += t.Amount; break;
            default: b.Other += t.Amount; break;
        }
        return true;
    }

    public void Merge(SummaryAggregator other)
    {
        foreach (var (k, o) in other._buckets)
        {
            if (!_buckets.TryGetValue(k, out var b)) _buckets[k] = b = new Bucket();
            b.Count += o.Count; b.Payments += o.Payments; b.Refunds += o.Refunds;
            b.Fees += o.Fees; b.Payouts += o.Payouts; b.Other += o.Other;
        }
    }

    public IReadOnlyList<MonthlySummaryRow> Rows() => _buckets
        .OrderBy(kv => kv.Key.Month).ThenBy(kv => kv.Key.Provider, StringComparer.Ordinal).ThenBy(kv => kv.Key.Currency, StringComparer.Ordinal)
        .Select(kv => new MonthlySummaryRow(kv.Key.Month.ToString(), kv.Key.Provider, kv.Key.Currency, kv.Value.Count,
            kv.Value.Payments, kv.Value.Refunds, kv.Value.Fees, kv.Value.Payouts, kv.Value.Other))
        .ToList();
}
