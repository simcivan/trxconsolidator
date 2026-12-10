using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace PaymentSummary.Core;

/// <summary>How a reader should pull canonical fields out of a file.</summary>
public sealed record RecordLayout(string?[] Selectors, char Delimiter, Encoding Encoding, int MaxFieldLength);

/// <summary>Streams a provider file as untyped records. Implement this to support a new file format.</summary>
public interface IRecordReader
{
    IAsyncEnumerable<RawRecord> ReadAsync(Stream stream, RecordLayout layout, CancellationToken ct = default);
}

public static class RecordReaders
{
    public static IRecordReader For(string format) => format.ToLowerInvariant() switch
    {
        "csv" => new CsvRecordReader(),
        "json" => new JsonRecordReader(ndjson: false),
        "ndjson" or "jsonl" => new JsonRecordReader(ndjson: true),
        _ => throw new InvalidDataException($"Unsupported format '{format}' (use csv, json or ndjson).")
    };

    public static string InferFormat(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".csv" or ".txt" or ".tsv" => "csv",
        ".json" => "json",
        ".ndjson" or ".jsonl" => "ndjson",
        var e => throw new InvalidDataException($"Cannot infer format from extension '{e}'; set 'format' on the provider.")
    };
}

/// <summary>
/// Streaming RFC-4180 CSV reader: quoted fields, embedded delimiters/newlines, doubled quotes, BOM.
/// Memory is bounded by one row; a field longer than MaxFieldLength rejects that row (guards against
/// runaway quotes / hostile files) instead of exhausting memory.
/// </summary>
public sealed class CsvRecordReader : IRecordReader
{
    public async IAsyncEnumerable<RawRecord> ReadAsync(Stream stream, RecordLayout layout,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var reader = new StreamReader(stream, layout.Encoding, detectEncodingFromByteOrderMarks: true, 64 * 1024, leaveOpen: true);
        var tok = new CsvTokenizer(reader, layout.Delimiter, layout.MaxFieldLength);

        var header = await tok.ReadRowAsync(ct) ?? throw new InvalidDataException("File is empty (no header row).");
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < header.Fields.Count; i++) index.TryAdd(header.Fields[i].Trim(), i);

        var cols = new int[layout.Selectors.Length];
        for (var f = 0; f < cols.Length; f++)
        {
            var sel = layout.Selectors[f];
            if (sel is null) { cols[f] = -1; continue; }
            if (!index.TryGetValue(sel.Trim(), out cols[f]))
                throw new InvalidDataException($"Column '{sel}' not found. Header has: {string.Join(", ", header.Fields.Select(Text.Clip))}.");
        }

        while (await tok.ReadRowAsync(ct) is { } row)
        {
            if (row.Error is not null) { yield return RawRecord.Bad(row.Line, row.Error); continue; }
            if (row.Fields.Count == 1 && row.Fields[0].Length == 0) continue; // blank line
            if (row.Fields.Count != header.Fields.Count)
            {
                yield return RawRecord.Bad(row.Line, $"Expected {header.Fields.Count} columns but found {row.Fields.Count}.");
                continue;
            }
            var values = new string?[cols.Length];
            for (var f = 0; f < cols.Length; f++) values[f] = cols[f] >= 0 ? row.Fields[cols[f]] : null;
            yield return new RawRecord(row.Line, values, AmountIsNumber: false, null);
        }
    }
}

internal sealed record CsvRow(long Line, List<string> Fields, string? Error);

internal sealed class CsvTokenizer(TextReader reader, char delimiter, int maxField)
{
    private readonly char[] _buf = new char[16 * 1024];
    private int _pos, _len;
    private long _line = 1;

    private async ValueTask<bool> FillAsync(CancellationToken ct)
    {
        _len = await reader.ReadAsync(_buf.AsMemory(), ct);
        _pos = 0;
        return _len > 0;
    }

    public async ValueTask<CsvRow?> ReadRowAsync(CancellationToken ct)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        var fieldStarted = false;
        var startLine = _line;
        string? error = null;

        void Append(char c)
        {
            if (sb.Length >= maxField) error ??= $"A field exceeds the maximum length of {maxField} characters.";
            else sb.Append(c);
        }

        while (true)
        {
            if (_pos >= _len && !await FillAsync(ct))
            {
                if (!fieldStarted && fields.Count == 0 && sb.Length == 0 && !inQuotes) return null;
                if (inQuotes) error ??= "Unterminated quoted field.";
                fields.Add(sb.ToString());
                return new CsvRow(startLine, fields, error);
            }

            var c = _buf[_pos++];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (_pos >= _len && !await FillAsync(ct)) { inQuotes = false; continue; }
                    if (_buf[_pos] == '"') { Append('"'); _pos++; } else inQuotes = false;
                }
                else { if (c == '\n') _line++; Append(c); }
                continue;
            }

            if (c == '"' && sb.Length == 0) { inQuotes = true; fieldStarted = true; }
            else if (c == delimiter) { fields.Add(sb.ToString()); sb.Clear(); fieldStarted = true; }
            else if (c == '\r') { /* part of CRLF; ignored */ }
            else if (c == '\n')
            {
                _line++;
                fields.Add(sb.ToString());
                return new CsvRow(startLine, fields, error);
            }
            else { Append(c); fieldStarted = true; }
        }
    }
}

/// <summary>
/// JSON reader. "json" = a top-level array of objects (streamed element by element, never fully loaded);
/// "ndjson" = one object per line. Selectors may be dotted paths into nested objects.
/// </summary>
public sealed class JsonRecordReader(bool ndjson) : IRecordReader
{
    public async IAsyncEnumerable<RawRecord> ReadAsync(Stream stream, RecordLayout layout,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var paths = layout.Selectors.Select(s => s?.Split('.')).ToArray();
        long n = 0;

        if (ndjson)
        {
            using var reader = new StreamReader(stream, layout.Encoding, true, 64 * 1024, leaveOpen: true);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                n++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (line.Length > layout.MaxFieldLength * 8) { yield return RawRecord.Bad(n, "Line is too long."); continue; }
                JsonDocument? doc = null;
                RawRecord rec;
                try { doc = JsonDocument.Parse(line); rec = Extract(doc.RootElement, n, paths); }
                catch (JsonException ex) { rec = RawRecord.Bad(n, "Invalid JSON: " + Text.Clip(ex.Message)); }
                finally { doc?.Dispose(); }
                yield return rec;
            }
            yield break;
        }

        await foreach (var el in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, cancellationToken: ct))
        {
            n++;
            yield return Extract(el, n, paths);
        }
    }

    private static RawRecord Extract(JsonElement el, long line, string[]?[] paths)
    {
        if (el.ValueKind != JsonValueKind.Object) return RawRecord.Bad(line, "Record is not a JSON object.");
        var values = new string?[paths.Length];
        var amountIsNumber = false;
        for (var f = 0; f < paths.Length; f++)
        {
            var path = paths[f];
            if (path is null) continue;
            var cur = el;
            var found = true;
            foreach (var part in path)
            {
                if (cur.ValueKind == JsonValueKind.Object && cur.TryGetProperty(part, out var next)) cur = next;
                else { found = false; break; }
            }
            if (!found) continue; // missing → null; mapper decides if that is fatal for the row
            switch (cur.ValueKind)
            {
                case JsonValueKind.String: values[f] = cur.GetString(); break;
                case JsonValueKind.Number:
                    values[f] = cur.GetRawText();
                    if (f == (int)Field.Amount) amountIsNumber = true;
                    break;
                case JsonValueKind.Null: break;
                default: return RawRecord.Bad(line, $"Field '{string.Join('.', path)}' has unsupported JSON type {cur.ValueKind}.");
            }
        }
        return new RawRecord(line, values, amountIsNumber, null);
    }
}

internal static class Text
{
    /// <summary>Makes untrusted text safe to echo in messages/logs: no control chars, bounded length.</summary>
    public static string Clip(string? s, int max = 40)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = s.Length > max ? s[..max] + "…" : s;
        return string.Create(t.Length, t, static (span, src) =>
        {
            for (var i = 0; i < src.Length; i++) span[i] = char.IsControl(src[i]) ? ' ' : src[i];
        });
    }
}
