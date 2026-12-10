using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;

namespace PaymentSummary.Core;

/// <summary>A provider profile compiled into the objects needed to process its files.</summary>
public sealed class ProviderRuntime
{
    public ProviderProfile Profile { get; }
    public RowMapper Mapper { get; }
    private readonly Encoding _encoding;
    private readonly char _delimiter;

    public ProviderRuntime(ProviderProfile profile)
    {
        Profile = profile;
        Mapper = new RowMapper(profile);
        _delimiter = ProviderProfile.ResolveDelimiter(profile.Delimiter)!.Value;
        try { _encoding = Encoding.GetEncoding(profile.Encoding); }
        catch (ArgumentException) { throw new InvalidDataException($"provider '{profile.Name}': unknown encoding '{profile.Encoding}'."); }
    }

    public bool Matches(string path) =>
        FileSystemName.MatchesSimpleExpression(Profile.FilePattern, Path.GetFileName(path), ignoreCase: true);

    public (IRecordReader Reader, RecordLayout Layout) Open(string path, int maxFieldLength) =>
        (RecordReaders.For(Profile.Format ?? RecordReaders.InferFormat(path)),
         new RecordLayout(Profile.Columns.ToSelectors(), _delimiter, _encoding, maxFieldLength));
}

public sealed class ImportStats
{
    public long FilesProcessed, FilesFailed, RowsRead, Accepted, Duplicates, Rejected, OutOfRange;

    internal void Add(ImportStats o)
    {
        FilesProcessed += o.FilesProcessed; FilesFailed += o.FilesFailed; RowsRead += o.RowsRead;
        Accepted += o.Accepted; Duplicates += o.Duplicates; Rejected += o.Rejected; OutOfRange += o.OutOfRange;
    }
}

public sealed record ConsolidationResult(IReadOnlyList<MonthlySummaryRow> Rows, IReadOnlyList<RowError> Errors, ImportStats Stats);

public sealed record ConsolidationOptions(bool ByProvider = false, YearMonth? From = null, YearMonth? To = null);

/// <summary>
/// Orchestrates a run: files are processed in parallel; each file streams row by row through
/// reader → mapper → de-duplication → aggregator. Per-file aggregators are merged at the end.
/// </summary>
public sealed class Consolidator
{
    /// <summary>De-duplication payload: if two rows share an id and these match, it is a harmless re-delivery.</summary>
    private readonly record struct Fingerprint(long Ticks, decimal Amount, string Currency, TransactionType Type);

    private sealed class FileOutcome(SummaryAggregator agg)
    {
        public SummaryAggregator Aggregator { get; } = agg;
        public ImportStats Stats { get; } = new();
        public List<RowError> Errors { get; } = [];
    }

    private readonly ImportConfig _config;
    private readonly IReadOnlyList<ProviderRuntime> _providers;
    private readonly TimeZoneInfo _reportingZone;

    public Consolidator(ImportConfig config)
    {
        _config = config;
        _providers = config.Providers.Select(p => new ProviderRuntime(p)).ToList();
        _reportingZone = TimeZoneInfo.FindSystemTimeZoneById(config.ReportingTimeZone);
    }

    public TimeZoneInfo ReportingZone => _reportingZone;

    /// <summary>First provider whose pattern matches, or null.</summary>
    public ProviderRuntime? Resolve(string path) => _providers.FirstOrDefault(p => p.Matches(path));

    public async Task<ConsolidationResult> RunAsync(IEnumerable<(string Path, ProviderRuntime Provider)> files,
        ConsolidationOptions? options = null, CancellationToken ct = default)
    {
        options ??= new();
        var seen = new ConcurrentDictionary<string, Fingerprint>(StringComparer.Ordinal);
        var outcomes = new ConcurrentBag<(string Path, FileOutcome Outcome)>();
        var dop = _config.MaxDegreeOfParallelism > 0 ? _config.MaxDegreeOfParallelism : Environment.ProcessorCount;

        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = ct },
            async (f, token) => outcomes.Add((f.Path, await ProcessFileAsync(f.Path, f.Provider, seen, options, token))));

        // Deterministic output regardless of scheduling.
        var total = new SummaryAggregator(_reportingZone, options.ByProvider, options.From, options.To);
        var stats = new ImportStats();
        var errors = new List<RowError>();
        foreach (var (_, o) in outcomes.OrderBy(x => x.Path, StringComparer.Ordinal))
        {
            total.Merge(o.Aggregator);
            stats.Add(o.Stats);
            errors.AddRange(o.Errors);
        }
        return new ConsolidationResult(total.Rows(), errors, stats);
    }

    private async Task<FileOutcome> ProcessFileAsync(string path, ProviderRuntime provider,
        ConcurrentDictionary<string, Fingerprint> seen, ConsolidationOptions opt, CancellationToken ct)
    {
        var o = new FileOutcome(new SummaryAggregator(_reportingZone, opt.ByProvider, opt.From, opt.To));

        void Reject(long line, string message)
        {
            if (_config.FailFast) throw new ImportException($"{path}:{line}: {message}");
            o.Stats.Rejected++;
            if (o.Errors.Count < _config.MaxStoredErrors) o.Errors.Add(new RowError(path, line, message));
        }

        try
        {
            var (reader, layout) = provider.Open(path, _config.MaxFieldLength);
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            await foreach (var rec in reader.ReadAsync(fs, layout, ct))
            {
                o.Stats.RowsRead++;
                if (rec.Error is not null) { Reject(rec.Line, rec.Error); continue; }
                if (!provider.Mapper.TryMap(rec, out var tx, out var err)) { Reject(rec.Line, err); continue; }

                var fp = new Fingerprint(tx!.TimestampUtc.UtcTicks, tx.Amount, tx.Currency, tx.Type);
                if (!seen.TryAdd(tx.Provider + "\u001f" + tx.Id, fp))
                {
                    // First occurrence wins. Identical repeat = re-delivery; different content = real conflict.
                    if (seen[tx.Provider + "\u001f" + tx.Id].Equals(fp)) o.Stats.Duplicates++;
                    else Reject(rec.Line, $"Id '{Text.Clip(tx.Id)}' was already seen with different content; row ignored.");
                    continue;
                }

                if (o.Aggregator.Add(tx)) o.Stats.Accepted++; else o.Stats.OutOfRange++;
            }
            o.Stats.FilesProcessed++;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            if (_config.FailFast) throw new ImportException($"{path}: {ex.Message}");
            o.Stats.FilesFailed++;
            o.Errors.Add(new RowError(path, 0, "File skipped: " + Text.Clip(ex.Message, 300)));
        }
        return o;
    }
}
