using PaymentSummary.Core;
using static PaymentSummary.Tests.TestHelpers;

namespace PaymentSummary.Tests;

public class RowMapperTests
{
    private static Transaction Map(ProviderProfile p, RawRecord r)
    {
        Assert.True(new RowMapper(p).TryMap(r, out var tx, out var err), err);
        return tx!;
    }

    private static string Fail(ProviderProfile p, RawRecord r)
    {
        Assert.False(new RowMapper(p).TryMap(r, out _, out var err));
        return err;
    }

    [Fact]
    public void Maps_valid_row_with_decimal_money()
    {
        var tx = Map(Csv(), Row(amount: "0.10"));
        Assert.Equal(0.10m, tx.Amount);
        Assert.Equal(TransactionType.Payment, tx.Type);
        Assert.Equal("EUR", tx.Currency);
    }

    [Fact]
    public void Decimal_sums_do_not_drift_like_floats()
    {
        var sum = 0m;
        for (var i = 0; i < 10; i++) sum += Map(Csv(), Row(amount: "0.1")).Amount;
        Assert.Equal(1.0m, sum);
    }

    [Theory]
    [InlineData("1.234,56", 1234.56)]
    [InlineData("(12,50)", -12.50)]
    [InlineData("-3,10", -3.10)]
    public void Parses_amounts_with_provider_culture(string text, double expected) =>
        Assert.Equal((decimal)expected, Map(Csv(p => p.Culture = "de-DE"), Row(amount: text)).Amount);

    [Fact]
    public void Json_numbers_are_invariant_even_for_comma_cultures() =>
        Assert.Equal(12.5m, Map(Csv(p => p.Culture = "de-DE"), Row(amount: "12.5", number: true)).Amount);

    [Theory]
    [InlineData("EUR", 2, 1234, 12.34)]
    [InlineData("JPY", 0, 1234, 1234)]
    [InlineData("KWD", 3, 1234, 1.234)]
    public void Minor_units_respect_currency_exponent(string cur, int _, int minor, double expected) =>
        Assert.Equal((decimal)expected, Map(Csv(p => p.AmountInMinorUnits = true), Row(amount: minor.ToString(), cur: cur)).Amount);

    [Fact]
    public void Unqualified_timestamp_uses_provider_zone()
    {
        var p = Csv(x => { x.TimeZone = "Europe/Berlin"; x.DateFormats = ["dd.MM.yyyy HH:mm"]; });
        var tx = Map(p, Row(date: "15.01.2024 14:30"));
        Assert.Equal(new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero), tx.TimestampUtc); // CET = UTC+1
        var summer = Map(p, Row(date: "15.07.2024 14:30"));
        Assert.Equal(new DateTimeOffset(2024, 7, 15, 12, 30, 0, TimeSpan.Zero), summer.TimestampUtc); // CEST = UTC+2
    }

    [Fact]
    public void Explicit_offset_wins_over_provider_zone()
    {
        var tx = Map(Csv(p => p.TimeZone = "Asia/Tokyo"), Row(date: "2024-01-31T23:30:00-05:00"));
        Assert.Equal(new DateTimeOffset(2024, 2, 1, 4, 30, 0, TimeSpan.Zero), tx.TimestampUtc);
    }

    [Fact]
    public void Iso_date_without_offset_uses_provider_zone() =>
        Assert.Equal(new DateTimeOffset(2024, 1, 1, 8, 0, 0, TimeSpan.Zero),
            Map(Csv(p => p.TimeZone = "Asia/Tokyo"), Row(date: "2024-01-01 17:00:00")).TimestampUtc);

    [Theory]
    [InlineData("unix", "1706875200")]
    [InlineData("unixms", "1706875200000")]
    public void Parses_epoch_timestamps(string token, string value) =>
        Assert.Equal(new DateTimeOffset(2024, 2, 2, 12, 0, 0, TimeSpan.Zero),
            Map(Csv(p => p.DateFormats = [token]), Row(date: value)).TimestampUtc);

    [Fact]
    public void Absolute_amounts_get_sign_from_type()
    {
        var p = Csv(x => x.AbsoluteAmounts = true);
        Assert.Equal(-5m, Map(p, Row(amount: "5", type: "refund")).Amount);
        Assert.Equal(-5m, Map(p, Row(amount: "5", type: "fee")).Amount);
        Assert.Equal(5m, Map(p, Row(amount: "5", type: "sale")).Amount);
    }

    [Fact]
    public void Unknown_type_label_lands_in_Other_and_missing_type_is_inferred_from_sign()
    {
        Assert.Equal(TransactionType.Other, Map(Csv(), Row(type: "mystery")).Type);
        Assert.Equal(TransactionType.Payment, Map(Csv(), Row(type: null, amount: "5")).Type);
        Assert.Equal(TransactionType.Other, Map(Csv(), Row(type: null, amount: "-5")).Type);
    }

    [Fact]
    public void Default_currency_fills_gaps_and_currency_is_normalised()
    {
        Assert.Equal("USD", Map(Csv(p => p.DefaultCurrency = "USD"), Row(cur: "")).Currency);
        Assert.Equal("EUR", Map(Csv(), Row(cur: " eur ")).Currency);
    }

    [Theory]
    [InlineData("", "2024-01-01", "1", "EUR", "Missing id")]
    [InlineData("x", "", "1", "EUR", "Missing date")]
    [InlineData("x", "31/31/2024", "1", "EUR", "Unrecognised date")]
    [InlineData("x", "2024-01-01", "", "EUR", "Missing amount")]
    [InlineData("x", "2024-01-01", "ten", "EUR", "Invalid amount")]
    [InlineData("x", "2024-01-01", "1e5", "EUR", "Invalid amount")]
    [InlineData("x", "2024-01-01", "1", "EURO", "Invalid currency")]
    [InlineData("x", "2024-01-01", "1", "", "Invalid currency")]
    public void Rejects_malformed_rows_with_a_reason(string id, string date, string amount, string cur, string expected) =>
        Assert.Contains(expected, Fail(Csv(), Row(id, date, amount, cur)));

    [Fact]
    public void Error_messages_never_echo_control_characters() =>
        Assert.DoesNotContain('\n', Fail(Csv(), Row(amount: "bad\nvalue\u0007")));

    [Fact]
    public void Ids_stay_strings_so_leading_zeros_survive() =>
        Assert.Equal("000123", Map(Csv(), Row(id: " 000123 ")).Id);

    [Theory]
    [InlineData("2024-01-01T10:00:00Z", true)]
    [InlineData("2024-01-01T10:00:00+01:00", true)]
    [InlineData("2024-01-01 10:00:00 -0500", true)]
    [InlineData("2024-01-01", false)]
    [InlineData("2024-01-01 10:00:00", false)]
    public void Detects_explicit_offsets(string s, bool expected) => Assert.Equal(expected, RowMapper.HasOffset(s));
}
