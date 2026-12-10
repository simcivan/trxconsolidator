using System.Globalization;
using PaymentSummary.Core;

// Exit codes: 0 = all rows accepted, 1 = finished but some rows/files were rejected, 2 = fatal (bad args/config, fail-fast hit).
return await Cli.RunAsync(args);

internal static class Cli
{
    private const string Usage = """
        paysum - consolidate payment-provider exports into a monthly summary

        Usage: paysum <file-or-directory>... [options]

          --config <file>      provider profiles (default: providers.json)
          --format <fmt>       table | csv | json            (default: table)
          --out <file>         write the report here instead of stdout
          --errors <file>      write rejected rows as CSV
          --by-provider        one line per provider instead of consolidated
          --from <yyyy-MM>     first month to include
          --to <yyyy-MM>       last month to include
          --tz <zone>          reporting time zone that defines a "month" (overrides config)
          --culture <name>     number format for the table, e.g. da-DK (default: invariant)
          --parallel <n>       max files processed concurrently
          --fail-fast          stop at the first invalid row
          --recursive          descend into sub-directories
          -h, --help
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var o = Parse(args);
            if (o.Help) { Console.WriteLine(Usage); return 0; }
            if (o.Inputs.Count == 0) { Console.Error.WriteLine(Usage); return 2; }

            var config = ImportConfig.Load(o.Config);
            if (o.Tz is not null) config.ReportingTimeZone = o.Tz;
            if (o.Parallel is { } p) config.MaxDegreeOfParallelism = p;
            if (o.FailFast) config.FailFast = true;
            config.Validate();

            var consolidator = new Consolidator(config);
            var files = new List<(string, ProviderRuntime)>();
            foreach (var path in Expand(o.Inputs, o.Recursive))
            {
                var provider = consolidator.Resolve(path);
                if (provider is null) Console.Error.WriteLine($"warning: no provider profile matches '{path}'; skipped.");
                else files.Add((path, provider));
            }
            if (files.Count == 0) { Console.Error.WriteLine("error: no input files matched a provider profile."); return 2; }

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var result = await consolidator.RunAsync(files,
                new ConsolidationOptions(o.ByProvider, o.From, o.To), cts.Token);

            await WriteReportAsync(o, result);
            if (o.ErrorsFile is not null)
            {
                await using var ew = new StreamWriter(o.ErrorsFile);
                ReportWriters.WriteErrors(ew, result.Errors);
            }

            var s = result.Stats;
            Console.Error.WriteLine(
                $"files {s.FilesProcessed} ok / {s.FilesFailed} failed; rows read {s.RowsRead}, accepted {s.Accepted}, " +
                $"duplicates ignored {s.Duplicates}, rejected {s.Rejected}, outside range {s.OutOfRange}.");
            foreach (var e in result.Errors.Take(10)) Console.Error.WriteLine($"  {e.File}:{e.Line}: {e.Message}");
            if (s.Rejected + s.FilesFailed > 10 && o.ErrorsFile is null)
                Console.Error.WriteLine("  ... use --errors <file> for the full list.");
            return s.Rejected + s.FilesFailed > 0 ? 1 : 0;
        }
        catch (Exception ex) when (ex is ImportException or InvalidDataException or ArgumentException or FormatException
                                       or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 2;
        }
    }

    private static async Task WriteReportAsync(Options o, ConsolidationResult r)
    {
        var culture = string.IsNullOrEmpty(o.Culture) ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(o.Culture);
        if (o.Format == "json")
        {
            await using var s = o.Out is null ? Console.OpenStandardOutput() : File.Create(o.Out);
            ReportWriters.WriteJson(s, r.Rows);
            return;
        }
        await using var w = o.Out is null ? Console.Out : new StreamWriter(o.Out);
        if (o.Format == "csv") ReportWriters.WriteCsv(w, r.Rows);
        else ReportWriters.WriteTable(w, r.Rows, culture, o.ByProvider);
    }

    private static IEnumerable<string> Expand(IEnumerable<string> inputs, bool recursive)
    {
        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        foreach (var i in inputs)
        {
            if (Directory.Exists(i)) foreach (var f in Directory.EnumerateFiles(i, "*", option).Order(StringComparer.Ordinal)) yield return f;
            else if (File.Exists(i)) yield return i;
            else throw new FileNotFoundException($"Input '{i}' does not exist.");
        }
    }

    private sealed class Options
    {
        public List<string> Inputs { get; } = [];
        public string Config = "providers.json", Format = "table";
        public string? Out, ErrorsFile, Tz, Culture;
        public bool ByProvider, FailFast, Recursive, Help;
        public YearMonth? From, To;
        public int? Parallel;
    }

    private static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "-h" or "--help": o.Help = true; break;
                case "--config": o.Config = Next(); break;
                case "--format": o.Format = Next().ToLowerInvariant();
                    if (o.Format is not ("table" or "csv" or "json")) throw new ArgumentException("--format must be table, csv or json."); break;
                case "--out": o.Out = Next(); break;
                case "--errors": o.ErrorsFile = Next(); break;
                case "--by-provider": o.ByProvider = true; break;
                case "--from": o.From = YearMonth.Parse(Next()); break;
                case "--to": o.To = YearMonth.Parse(Next()); break;
                case "--tz": o.Tz = Next(); break;
                case "--culture": o.Culture = Next(); break;
                case "--parallel": o.Parallel = int.TryParse(Next(), out var n) && n > 0 ? n : throw new ArgumentException("--parallel needs a positive integer."); break;
                case "--fail-fast": o.FailFast = true; break;
                case "--recursive": o.Recursive = true; break;
                case var a when a.StartsWith("--"): throw new ArgumentException($"Unknown option {a}.");
                default: o.Inputs.Add(args[i]); break;
            }
        }
        return o;
    }
}
