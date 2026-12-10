using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PaymentSummary.Core;

/// <summary>
/// Output formats. Machine formats (csv/json) always use invariant culture so they are stable;
/// the human table honours the requested culture.
/// </summary>
public static class ReportWriters
{
    private static decimal Round(decimal v, string currency) =>
        decimal.Round(v, Currencies.MinorUnits(currency), MidpointRounding.ToEven);

    public static void WriteTable(TextWriter w, IReadOnlyList<MonthlySummaryRow> rows, CultureInfo culture, bool byProvider)
    {
        if (rows.Count == 0) { w.WriteLine("No transactions."); return; }
        string[] headers = byProvider
            ? ["Month", "Provider", "Cur", "Count", "Payments", "Refunds", "Fees", "Other", "Net", "Payouts"]
            : ["Month", "Cur", "Count", "Payments", "Refunds", "Fees", "Other", "Net", "Payouts"];

        string N(decimal v, string c) => Round(v, c).ToString("N" + Currencies.MinorUnits(c), culture);
        var table = rows.Select(r =>
        {
            var cells = new List<string> { r.Month };
            if (byProvider) cells.Add(r.Provider);
            cells.AddRange([r.Currency, r.Count.ToString("N0", culture), N(r.Payments, r.Currency), N(r.Refunds, r.Currency),
                N(r.Fees, r.Currency), N(r.Other, r.Currency), N(r.Net, r.Currency), N(r.Payouts, r.Currency)]);
            return cells;
        }).ToList();

        var textCols = byProvider ? 3 : 2; // left-aligned leading columns
        var widths = headers.Select((h, i) => Math.Max(h.Length, table.Max(r => r[i].Length))).ToArray();
        string Line(IList<string> cells) => string.Join("  ",
            cells.Select((c, i) => i < textCols ? c.PadRight(widths[i]) : c.PadLeft(widths[i])));

        w.WriteLine(Line(headers));
        w.WriteLine(string.Join("  ", widths.Select(x => new string('-', x))));
        foreach (var r in table) w.WriteLine(Line(r));
    }

    public static void WriteCsv(TextWriter w, IReadOnlyList<MonthlySummaryRow> rows)
    {
        w.WriteLine("month,provider,currency,count,payments,refunds,fees,other,net,payouts");
        foreach (var r in rows)
        {
            string F(decimal v) => Round(v, r.Currency).ToString("F" + Currencies.MinorUnits(r.Currency), CultureInfo.InvariantCulture);
            w.WriteLine(string.Join(',', CsvCell(r.Month), CsvCell(r.Provider), CsvCell(r.Currency),
                r.Count.ToString(CultureInfo.InvariantCulture), F(r.Payments), F(r.Refunds), F(r.Fees), F(r.Other), F(r.Net), F(r.Payouts)));
        }
    }

    public static void WriteJson(Stream s, IReadOnlyList<MonthlySummaryRow> rows)
    {
        using var j = new Utf8JsonWriter(s, new JsonWriterOptions { Indented = true });
        j.WriteStartArray();
        foreach (var r in rows)
        {
            j.WriteStartObject();
            j.WriteString("month", r.Month);
            j.WriteString("provider", r.Provider);
            j.WriteString("currency", r.Currency);
            j.WriteNumber("count", r.Count);
            j.WriteNumber("payments", Round(r.Payments, r.Currency));
            j.WriteNumber("refunds", Round(r.Refunds, r.Currency));
            j.WriteNumber("fees", Round(r.Fees, r.Currency));
            j.WriteNumber("other", Round(r.Other, r.Currency));
            j.WriteNumber("net", Round(r.Net, r.Currency));
            j.WriteNumber("payouts", Round(r.Payouts, r.Currency));
            j.WriteEndObject();
        }
        j.WriteEndArray();
    }

    public static void WriteErrors(TextWriter w, IEnumerable<RowError> errors)
    {
        w.WriteLine("file,line,message");
        foreach (var e in errors)
            w.WriteLine($"{CsvCell(e.File)},{e.Line.ToString(CultureInfo.InvariantCulture)},{CsvCell(e.Message)}");
    }

    /// <summary>Quotes when needed and defuses spreadsheet formula injection (= + - @ at the start of text).</summary>
    public static string CsvCell(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
