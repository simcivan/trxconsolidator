using PaymentSummary.Core;
using static PaymentSummary.Tests.TestHelpers;

namespace PaymentSummary.Tests;

public class ReaderTests
{
    [Fact]
    public async Task Csv_handles_quotes_embedded_delimiters_newlines_and_crlf()
    {
        var p = Csv();
        var csv = "id,date,amount,cur,desc,type\r\n1,2024-01-01,5,EUR,\"a, \"\"b\"\"\nc\",sale\r\n2,2024-01-02,6,EUR,x,sale\r\n";
        var rows = await ReadAll(new CsvRecordReader(), csv, Layout(p));
        Assert.Equal(2, rows.Count);
        Assert.Equal("a, \"b\"\nc", rows[0].Values![(int)Field.Description]);
        Assert.Equal(2, rows[0].Line);
        Assert.Equal(4, rows[1].Line); // line numbers account for the embedded newline
    }

    [Fact]
    public async Task Csv_column_order_and_header_case_do_not_matter()
    {
        var p = Csv();
        var rows = await ReadAll(new CsvRecordReader(), "TYPE,Amount,ID,Cur,DESC,Date\nsale,5,7,EUR,d,2024-01-01", Layout(p));
        Assert.Equal("7", rows.Single().Values![(int)Field.Id]);
        Assert.Equal("5", rows.Single().Values![(int)Field.Amount]);
    }

    [Fact]
    public async Task Csv_flags_wrong_column_count_and_skips_blank_lines()
    {
        var rows = await ReadAll(new CsvRecordReader(), "id,date,amount,cur,desc,type\n\n1,2,3\n", Layout(Csv()));
        var bad = Assert.Single(rows);
        Assert.Contains("Expected 6 columns", bad.Error);
    }

    [Fact]
    public async Task Csv_missing_mapped_column_fails_the_file_with_a_clear_message()
    {
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ReadAll(new CsvRecordReader(), "id,date\n1,2", Layout(Csv())));
        Assert.Contains("Column 'amount' not found", ex.Message);
    }

    [Fact]
    public async Task Csv_oversized_field_rejects_only_that_row()
    {
        var rows = await ReadAll(new CsvRecordReader(),
            "id,date,amount,cur,desc,type\n1,2024-01-01,5,EUR," + new string('x', 5000) + ",sale\n2,2024-01-01,5,EUR,ok,sale\n",
            Layout(Csv(), maxField: 100));
        Assert.Equal(2, rows.Count);
        Assert.Contains("maximum length", rows[0].Error);
        Assert.Null(rows[1].Error);
    }

    [Fact]
    public async Task Csv_unterminated_quote_is_an_error_not_a_hang()
    {
        var rows = await ReadAll(new CsvRecordReader(), "id,date,amount,cur,desc,type\n1,2024-01-01,5,EUR,\"oops,sale\n", Layout(Csv()));
        Assert.Contains("Unterminated", Assert.Single(rows).Error);
    }

    [Fact]
    public async Task Json_array_reads_nested_paths_and_keeps_number_flag()
    {
        var p = Csv(x => { x.Columns.Amount = "p.amt"; x.Columns.Currency = "p.cur"; });
        var rows = await ReadAll(new JsonRecordReader(false),
            """[{"id":"a","date":"2024-01-01","type":"sale","desc":null,"p":{"amt":12.5,"cur":"EUR"}}, 42]""", Layout(p));
        Assert.Equal("12.5", rows[0].Values![(int)Field.Amount]);
        Assert.True(rows[0].AmountIsNumber);
        Assert.Null(rows[0].Values![(int)Field.Description]);
        Assert.Contains("not a JSON object", rows[1].Error);
    }

    [Fact]
    public async Task Ndjson_bad_line_does_not_stop_the_stream()
    {
        var p = Csv();
        var rows = await ReadAll(new JsonRecordReader(true),
            "{\"id\":\"1\",\"date\":\"d\",\"amount\":\"5\",\"cur\":\"EUR\",\"desc\":\"x\",\"type\":\"sale\"}\n{broken\n\n{\"id\":\"2\",\"date\":\"d\",\"amount\":\"5\",\"cur\":\"EUR\",\"desc\":\"x\",\"type\":\"sale\"}",
            Layout(p));
        Assert.Equal(3, rows.Count);
        Assert.Null(rows[0].Error);
        Assert.StartsWith("Invalid JSON", rows[1].Error);
        Assert.Equal(4, rows[2].Line);
    }
}
