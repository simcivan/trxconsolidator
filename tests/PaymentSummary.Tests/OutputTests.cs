using System.Globalization;
using System.Text;
using System.Text.Json;
using PaymentSummary.Core;

namespace PaymentSummary.Tests;

public class OutputTests
{
    private static readonly MonthlySummaryRow Row = new("2024-01", "ALL", "EUR", 3, 1234.565m, -20m, -3.1m, -100m, 0m);

    [Fact]
    public void Csv_uses_invariant_format_rounds_to_minor_units_and_excludes_payouts_from_net()
    {
        var w = new StringWriter();
        ReportWriters.WriteCsv(w, [Row]);
        Assert.Contains("2024-01,ALL,EUR,3,1234.56,-20.00,-3.10,0.00,1211.46,-100.00", w.ToString()); // banker's rounding
    }

    [Fact]
    public void Table_honours_requested_culture()
    {
        var w = new StringWriter();
        ReportWriters.WriteTable(w, [Row], CultureInfo.GetCultureInfo("da-DK"), false);
        Assert.Contains("1.234,56", w.ToString());
    }

    [Fact]
    public void Json_output_is_valid_with_numeric_amounts()
    {
        using var ms = new MemoryStream();
        ReportWriters.WriteJson(ms, [Row]);
        using var doc = JsonDocument.Parse(ms.ToArray());
        Assert.Equal(1211.46m, doc.RootElement[0].GetProperty("net").GetDecimal());
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("@cmd", "'@cmd")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    public void Csv_cells_are_escaped_against_formula_injection_and_delimiters(string input, string expected) =>
        Assert.Equal(expected, ReportWriters.CsvCell(input));

    [Fact]
    public void Empty_result_prints_a_message() 
    {
        var w = new StringWriter();
        ReportWriters.WriteTable(w, [], CultureInfo.InvariantCulture, false);
        Assert.Contains("No transactions", w.ToString());
    }
}
