using PaymentSummary.Core;
using static PaymentSummary.Tests.TestHelpers;

namespace PaymentSummary.Tests;

public class ConsolidatorTests
{
    private const string Header = "id,date,amount,cur,desc,type\n";

    private static ImportConfig Config(Action<ImportConfig>? tweak = null, params ProviderProfile[] providers)
    {
        var c = new ImportConfig { Providers = providers.Length > 0 ? [.. providers] : [Csv()] };
        tweak?.Invoke(c);
        c.Validate();
        return c;
    }

    private static async Task<ConsolidationResult> Run(ImportConfig cfg, ConsolidationOptions? opt, params string[] files)
    {
        var c = new Consolidator(cfg);
        return await c.RunAsync(files.Select(f => (f, c.Resolve(f)!)), opt);
    }

    [Fact]
    public async Task Sums_per_month_and_currency_without_mixing_currencies()
    {
        using var d = new TempDir();
        var f = d.Write("a.csv", Header +
            "1,2024-01-05T10:00:00Z,100.00,EUR,x,sale\n" +
            "2,2024-01-06T10:00:00Z,50.00,USD,x,sale\n" +
            "3,2024-01-07T10:00:00Z,-10.00,EUR,x,refund\n" +
            "4,2024-01-08T10:00:00Z,-2.00,EUR,x,fee\n" +
            "5,2024-01-09T10:00:00Z,-90.00,EUR,x,payout\n" +
            "6,2024-02-01T00:00:00Z,7.00,EUR,x,sale\n");
        var r = await Run(Config(), null, f);

        Assert.Equal(3, r.Rows.Count);
        var jan = r.Rows.Single(x => x.Month == "2024-01" && x.Currency == "EUR");
        Assert.Equal((100m, -10m, -2m, -90m, 88m, 4L), (jan.Payments, jan.Refunds, jan.Fees, jan.Payouts, jan.Net, jan.Count));
        Assert.Equal(50m, r.Rows.Single(x => x.Currency == "USD").Net);
        Assert.Empty(r.Errors);
    }

    [Fact]
    public async Task Month_boundary_follows_reporting_time_zone()
    {
        using var d = new TempDir();
        var f = d.Write("a.csv", Header + "1,2024-01-31T23:30:00Z,10,EUR,x,sale\n");

        var utc = await Run(Config(), null, f);
        Assert.Equal("2024-01", utc.Rows.Single().Month);

        var copenhagen = await Run(Config(c => c.ReportingTimeZone = "Europe/Copenhagen"), null, f); // 00:30 on Feb 1 locally
        Assert.Equal("2024-02", copenhagen.Rows.Single().Month);
    }

    [Fact]
    public async Task Identical_redelivery_is_ignored_across_files_but_same_id_in_other_provider_is_kept()
    {
        using var d = new TempDir();
        var a1 = d.Write("a1.csv", Header + "1,2024-01-05T10:00:00Z,10,EUR,x,sale\n");
        var a2 = d.Write("a2.csv", Header + "1,2024-01-05T10:00:00Z,10,EUR,x,sale\n");
        var other = Csv(p => { p.Name = "Q"; p.FilePattern = "q*.csv"; });
        var q = d.Write("q.csv", Header + "1,2024-01-05T10:00:00Z,10,EUR,x,sale\n");

        var cfg = Config(null, Csv(p => p.FilePattern = "a*.csv"), other);
        var r = await Run(cfg, null, a1, a2, q);

        Assert.Equal(1, r.Stats.Duplicates);
        Assert.Equal(20m, r.Rows.Single().Payments); // P once + Q once
        Assert.Empty(r.Errors);
    }

    [Fact]
    public async Task Same_id_with_different_content_is_reported_and_first_wins()
    {
        using var d = new TempDir();
        var f = d.Write("a.csv", Header + "1,2024-01-05T10:00:00Z,10,EUR,x,sale\n1,2024-01-05T10:00:00Z,99,EUR,x,sale\n");
        var r = await Run(Config(), null, f);
        Assert.Equal(10m, r.Rows.Single().Payments);
        Assert.Contains("different content", Assert.Single(r.Errors).Message);
    }

    [Fact]
    public async Task Collect_mode_keeps_good_rows_and_reports_bad_ones_with_line_numbers()
    {
        using var d = new TempDir();
        var f = d.Write("a.csv", Header + "1,2024-01-05T10:00:00Z,10,EUR,x,sale\n2,bad,10,EUR,x,sale\n3,2024-01-05T10:00:00Z,oops,EUR,x,sale\n");
        var r = await Run(Config(), null, f);
        Assert.Equal(10m, r.Rows.Single().Payments);
        Assert.Equal([3L, 4L], r.Errors.Select(e => e.Line));
        Assert.Equal(2, r.Stats.Rejected);
    }

    [Fact]
    public async Task Fail_fast_stops_on_first_bad_row()
    {
        using var d = new TempDir();
        var f = d.Write("a.csv", Header + "1,2024-01-05T10:00:00Z,10,EUR,x,sale\n2,bad,10,EUR,x,sale\n");
        var ex = await Assert.ThrowsAsync<ImportException>(() => Run(Config(c => c.FailFast = true), null, f));
        Assert.Contains(":3:", ex.Message);
    }

    [Fact]
    public async Task Broken_file_is_skipped_in_collect_mode_and_other_files_still_count()
    {
        using var d = new TempDir();
        var good = d.Write("good.csv", Header + "1,2024-01-05T10:00:00Z,10,EUR,x,sale\n");
        var bad = d.Write("bad.csv", "id,date\n1,2\n");
        var r = await Run(Config(), null, good, bad);
        Assert.Equal(1, r.Stats.FilesFailed);
        Assert.Equal(10m, r.Rows.Single().Payments);
        Assert.Contains("File skipped", r.Errors.Single().Message);
    }

    [Fact]
    public async Task Month_range_filter_and_provider_breakdown()
    {
        using var d = new TempDir();
        var f = d.Write("a.csv", Header + "1,2024-01-05T10:00:00Z,1,EUR,x,sale\n2,2024-02-05T10:00:00Z,2,EUR,x,sale\n3,2024-03-05T10:00:00Z,4,EUR,x,sale\n");
        var r = await Run(Config(), new ConsolidationOptions(true, YearMonth.Parse("2024-02"), YearMonth.Parse("2024-02")), f);
        var row = Assert.Single(r.Rows);
        Assert.Equal(("2024-02", "P", 2m), (row.Month, row.Provider, row.Payments));
        Assert.Equal(2, r.Stats.OutOfRange);
    }

    [Fact]
    public async Task Parallel_run_over_many_files_is_deterministic_and_correct()
    {
        using var d = new TempDir();
        var files = Enumerable.Range(0, 40).Select(i =>
            d.Write($"f{i:D2}.csv", Header + string.Join("", Enumerable.Range(0, 250).Select(j => $"{i}-{j},2024-01-05T10:00:00Z,0.10,EUR,x,sale\n")))).ToArray();
        var r = await Run(Config(c => c.MaxDegreeOfParallelism = 8), null, files);
        Assert.Equal(10_000, r.Rows.Single().Count);
        Assert.Equal(1000.00m, r.Rows.Single().Payments);
    }

    [Fact]
    public void Config_validation_rejects_bad_profiles()
    {
        Assert.Throws<InvalidDataException>(() => Config(null, Csv(p => p.Columns.Amount = null)));
        Assert.Throws<InvalidDataException>(() => Config(null, Csv(p => { p.Columns.Currency = null; })));
        Assert.Throws<InvalidDataException>(() => Config(null, Csv(p => p.TypeMap["x"] = "Bogus")));
        Assert.Throws<InvalidDataException>(() => Config(null, Csv(), Csv()));
        Assert.Throws<InvalidDataException>(() => Config(c => c.ReportingTimeZone = "Mars/Olympus"));
    }
}
