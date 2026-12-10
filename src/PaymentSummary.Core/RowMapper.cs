using System.Globalization;

namespace PaymentSummary.Core;

/// <summary>
/// Turns one untyped record into a validated canonical <see cref="Transaction"/> using a provider's profile.
/// All type decisions live here: money is decimal, time is normalised to UTC, ids stay strings.
/// </summary>
public sealed class RowMapper
{
    private const int MaxIdLength = 128;
    private const int MaxDescriptionLength = 500;

    private readonly ProviderProfile _p;
    private readonly CultureInfo _culture;
    private readonly TimeZoneInfo _zone;
    private readonly string[] _formats;
    private readonly bool _unix, _unixMs;
    private readonly Dictionary<string, TransactionType> _typeMap;

    public RowMapper(ProviderProfile profile)
    {
        _p = profile;
        _culture = ImportConfig.ResolveCulture(profile.Culture);
        try { _zone = TimeZoneInfo.FindSystemTimeZoneById(profile.TimeZone); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw new InvalidDataException($"provider '{profile.Name}': unknown timeZone '{profile.TimeZone}'."); }

        _unix = profile.DateFormats.Contains("unix", StringComparer.OrdinalIgnoreCase);
        _unixMs = profile.DateFormats.Contains("unixms", StringComparer.OrdinalIgnoreCase);
        _formats = profile.DateFormats.Where(f => !f.StartsWith("unix", StringComparison.OrdinalIgnoreCase)).ToArray();
        _typeMap = profile.TypeMap.ToDictionary(kv => kv.Key.Trim(), kv => Enum.Parse<TransactionType>(kv.Value, true),
            StringComparer.OrdinalIgnoreCase);
    }

    public bool TryMap(in RawRecord rec, out Transaction? tx, out string error)
    {
        tx = null;
        var v = rec.Values!;

        var id = v[(int)Field.Id]?.Trim();
        if (string.IsNullOrEmpty(id)) { error = "Missing id."; return false; }
        if (id.Length > MaxIdLength) { error = $"Id is longer than {MaxIdLength} characters."; return false; }

        var currency = (v[(int)Field.Currency]?.Trim()).OrDefault(_p.DefaultCurrency)?.ToUpperInvariant();
        if (!Currencies.IsValidCode(currency)) { error = $"Invalid currency '{Text.Clip(currency)}'."; return false; }

        var dateText = v[(int)Field.Date];
        if (string.IsNullOrWhiteSpace(dateText)) { error = "Missing date."; return false; }
        if (!TryParseDate(dateText.Trim(), out var utc)) { error = $"Unrecognised date '{Text.Clip(dateText)}'."; return false; }

        var amountText = v[(int)Field.Amount];
        if (string.IsNullOrWhiteSpace(amountText)) { error = "Missing amount."; return false; }
        var styles = NumberStyles.Number | NumberStyles.AllowParentheses | (rec.AmountIsNumber ? NumberStyles.AllowExponent : 0);
        var provider = rec.AmountIsNumber ? CultureInfo.InvariantCulture : _culture; // JSON numbers are always invariant
        if (!decimal.TryParse(amountText.Trim(), styles, provider, out var amount)) { error = $"Invalid amount '{Text.Clip(amountText)}'."; return false; }
        if (_p.AmountInMinorUnits) amount /= Pow10(Currencies.MinorUnits(currency!));

        var typeText = v[(int)Field.Type]?.Trim();
        TransactionType type;
        if (!string.IsNullOrEmpty(typeText)) type = _typeMap.GetValueOrDefault(typeText, TransactionType.Other);
        else type = amount >= 0 ? TransactionType.Payment : TransactionType.Other; // no type info: infer from sign

        if (_p.AbsoluteAmounts)
            amount = type is TransactionType.Refund or TransactionType.Fee or TransactionType.Payout ? -Math.Abs(amount) : Math.Abs(amount);

        var desc = v[(int)Field.Description]?.Trim() ?? "";
        if (desc.Length > MaxDescriptionLength) desc = desc[..MaxDescriptionLength];

        tx = new Transaction(_p.Name, id, utc, amount, currency!, desc, type);
        error = "";
        return true;
    }

    private bool TryParseDate(string s, out DateTimeOffset utc)
    {
        utc = default;
        if ((_unix || _unixMs) && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch))
        {
            try { utc = _unixMs ? DateTimeOffset.FromUnixTimeMilliseconds(epoch) : DateTimeOffset.FromUnixTimeSeconds(epoch); return true; }
            catch (ArgumentOutOfRangeException) { return false; }
        }

        if (_formats.Length == 0)
        {
            if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var iso)) return false;
            utc = HasOffset(s) ? iso.ToUniversalTime() : ApplyZone(iso.DateTime);
            return true;
        }

        foreach (var fmt in _formats)
        {
            if (!DateTimeOffset.TryParseExact(s, fmt, _culture, DateTimeStyles.AssumeUniversal, out var dto)) continue;
            var explicitOffset = fmt.Contains('z') || (fmt.Contains('K') && HasOffset(s));
            utc = explicitOffset ? dto.ToUniversalTime() : ApplyZone(dto.DateTime);
            return true;
        }
        return false;
    }

    /// <summary>Interprets a wall-clock time in the provider's zone. Ambiguous/invalid DST times resolve to standard time.</summary>
    private DateTimeOffset ApplyZone(DateTime wallClock)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, _zone.GetUtcOffset(unspecified)).ToUniversalTime();
    }

    /// <summary>True when the text ends in Z or a ±hh[:mm] offset after the date part.</summary>
    internal static bool HasOffset(string s)
    {
        if (s.EndsWith('Z') || s.EndsWith('z')) return true;
        var i = s.LastIndexOfAny(['+', '-']);
        if (i < 10) return false;
        var tail = s.AsSpan(i + 1);
        if (tail.Length is not (2 or 4 or 5)) return false;
        foreach (var c in tail) if (!char.IsAsciiDigit(c) && c != ':') return false;
        return true;
    }

    private static decimal Pow10(int n) { var r = 1m; for (var i = 0; i < n; i++) r *= 10; return r; }
}

internal static class StringExt
{
    public static string? OrDefault(this string? s, string? fallback) => string.IsNullOrEmpty(s) ? fallback : s;
}
