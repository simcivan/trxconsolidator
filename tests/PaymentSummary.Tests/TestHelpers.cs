using System.Text;
using PaymentSummary.Core;

namespace PaymentSummary.Tests;

internal static class TestHelpers
{
    public static ProviderProfile Csv(Action<ProviderProfile>? tweak = null)
    {
        var p = new ProviderProfile
        {
            Name = "P", FilePattern = "*.csv",
            Columns = new ColumnMap { Id = "id", Date = "date", Amount = "amount", Currency = "cur", Description = "desc", Type = "type" },
            TypeMap = new() { ["sale"] = "Payment", ["refund"] = "Refund", ["fee"] = "Fee", ["payout"] = "Payout" },
        };
        tweak?.Invoke(p);
        return p;
    }

    public static RecordLayout Layout(ProviderProfile p, int maxField = 1000) =>
        new(p.Columns.ToSelectors(), ',', Encoding.UTF8, maxField);

    public static async Task<List<RawRecord>> ReadAll(IRecordReader r, string content, RecordLayout layout)
    {
        using var s = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var list = new List<RawRecord>();
        await foreach (var rec in r.ReadAsync(s, layout)) list.Add(rec);
        return list;
    }

    public static RawRecord Row(string id = "1", string date = "2024-03-05T10:00:00Z", string amount = "10.00",
        string cur = "EUR", string desc = "d", string? type = "sale", bool number = false) =>
        new(1, [id, date, amount, cur, desc, type], number, null);

    /// <summary>Temp directory with files; deleted on dispose.</summary>
    public sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "paysum-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public string Write(string name, string content) { var f = System.IO.Path.Combine(Path, name); File.WriteAllText(f, content); return f; }
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }
}
