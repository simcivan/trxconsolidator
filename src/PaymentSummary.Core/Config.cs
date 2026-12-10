using System.Globalization;
using System.Text.Json;

namespace PaymentSummary.Core;

/// <summary>Which source column feeds each canonical field. Id/Date/Amount are mandatory.
/// For JSON sources a dotted path ("payload.amount") reaches nested values.</summary>
public sealed class ColumnMap
{
    public string? Id { get; set; }
    public string? Date { get; set; }
    public string? Amount { get; set; }
    public string? Currency { get; set; }
    public string? Description { get; set; }
    public string? Type { get; set; }

    public string?[] ToSelectors()
    {
        var s = new string?[6];
        s[(int)Field.Id] = Id; s[(int)Field.Date] = Date; s[(int)Field.Amount] = Amount;
        s[(int)Field.Currency] = Currency; s[(int)Field.Description] = Description; s[(int)Field.Type] = Type;
        return s;
    }
}

/// <summary>Declarative description of one payment provider's export. Adding a provider = adding one of these.</summary>
public sealed class ProviderProfile
{
    public string Name { get; set; } = "";
    /// <summary>Wildcard (* and ?) matched against the file name, case-insensitive.</summary>
    public string FilePattern { get; set; } = "*";
    /// <summary>csv | json (array of objects) | ndjson. Defaults from the file extension.</summary>
    public string? Format { get; set; }
    public string Delimiter { get; set; } = ",";
    public string Encoding { get; set; } = "utf-8";
    /// <summary>Culture used to parse numbers/dates written as text (e.g. "de-DE"). Empty = invariant.</summary>
    public string Culture { get; set; } = "";
    /// <summary>Zone of timestamps that carry no offset of their own. IANA or Windows id.</summary>
    public string TimeZone { get; set; } = "UTC";
    /// <summary>Exact formats tried in order; "unix"/"unixms" accept epoch numbers. Empty = ISO 8601.</summary>
    public List<string> DateFormats { get; set; } = [];
    /// <summary>Amounts are integers in the currency's minor unit (cents).</summary>
    public bool AmountInMinorUnits { get; set; }
    /// <summary>Amounts are magnitudes; the sign is derived from the transaction type.</summary>
    public bool AbsoluteAmounts { get; set; }
    public string? DefaultCurrency { get; set; }
    public ColumnMap Columns { get; set; } = new();
    /// <summary>Provider's own type labels → Payment|Refund|Fee|Payout|Other (case-insensitive).</summary>
    public Dictionary<string, string> TypeMap { get; set; } = [];

    public void Validate()
    {
        var who = string.IsNullOrWhiteSpace(Name) ? "(unnamed provider)" : $"provider '{Name}'";
        if (string.IsNullOrWhiteSpace(Name)) throw new InvalidDataException("A provider has no name.");
        if (string.IsNullOrWhiteSpace(Columns.Id) || string.IsNullOrWhiteSpace(Columns.Date) || string.IsNullOrWhiteSpace(Columns.Amount))
            throw new InvalidDataException($"{who}: columns.id, columns.date and columns.amount are required.");
        if (string.IsNullOrWhiteSpace(Columns.Currency) && string.IsNullOrWhiteSpace(DefaultCurrency))
            throw new InvalidDataException($"{who}: set columns.currency or defaultCurrency.");
        if (DefaultCurrency is not null && !Currencies.IsValidCode(DefaultCurrency))
            throw new InvalidDataException($"{who}: defaultCurrency must be a 3-letter upper-case code.");
        if (ResolveDelimiter(Delimiter) is null)
            throw new InvalidDataException($"{who}: delimiter must be a single character, 'tab' or '\\t'.");
        foreach (var v in TypeMap.Values)
            if (!Enum.TryParse<TransactionType>(v, true, out _))
                throw new InvalidDataException($"{who}: typeMap value '{v}' is not one of {string.Join('|', Enum.GetNames<TransactionType>())}.");
    }

    internal static char? ResolveDelimiter(string d) =>
        d.Length == 1 ? d[0] : d is "\\t" or "tab" ? '\t' : null;
}

/// <summary>Whole-run configuration, loaded from JSON.</summary>
public sealed class ImportConfig
{
    /// <summary>Zone that defines where a month starts/ends in the report.</summary>
    public string ReportingTimeZone { get; set; } = "UTC";
    /// <summary>0 = number of CPU cores.</summary>
    public int MaxDegreeOfParallelism { get; set; }
    public bool FailFast { get; set; }
    /// <summary>Cap on stored error details (all errors are still counted).</summary>
    public int MaxStoredErrors { get; set; } = 1000;
    public int MaxFieldLength { get; set; } = 64 * 1024;
    public List<ProviderProfile> Providers { get; set; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ImportConfig Load(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            var cfg = JsonSerializer.Deserialize<ImportConfig>(s, JsonOptions)
                      ?? throw new InvalidDataException("Config file is empty.");
            cfg.Validate();
            return cfg;
        }
        catch (JsonException ex) { throw new InvalidDataException($"Config '{path}' is not valid: {ex.Message}", ex); }
    }

    public void Validate()
    {
        if (Providers.Count == 0) throw new InvalidDataException("Config defines no providers.");
        if (MaxDegreeOfParallelism < 0 || MaxStoredErrors < 0 || MaxFieldLength < 16)
            throw new InvalidDataException("MaxDegreeOfParallelism/MaxStoredErrors must be >= 0 and MaxFieldLength >= 16.");
        try { TimeZoneInfo.FindSystemTimeZoneById(ReportingTimeZone); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw new InvalidDataException($"Unknown reportingTimeZone '{ReportingTimeZone}'."); }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Providers)
        {
            p.Validate();
            if (!names.Add(p.Name)) throw new InvalidDataException($"Duplicate provider name '{p.Name}'.");
        }
    }

    internal static CultureInfo ResolveCulture(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return CultureInfo.InvariantCulture;
        try { return CultureInfo.GetCultureInfo(name); }
        catch (CultureNotFoundException) { throw new InvalidDataException($"Unknown culture '{name}'."); }
    }
}
