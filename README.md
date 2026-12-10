# paysum – consolidated monthly payment summary

Reads transaction exports from several payment providers (each with its own layout) and produces **one monthly summary**.
Every export must contain *id, date, amount, currency, description*; everything else about the layout is configuration.

```
dotnet run --project src/PaymentSummary.Cli -- samples/exports --config samples/providers.json
```

```
Month    Cur  Count  Payments  Refunds   Fees  Other       Net  Payouts
-------  ---  -----  --------  -------  -----  -----  --------  -------
2024-01  EUR      6  1,655.06   -20.00  -3.10   0.00  1,631.96  -100.00
2024-01  USD      1     45.00     0.00   0.00   0.00     45.00     0.00
2024-02  EUR      4    179.00   -25.00  -1.75   0.00    152.25     0.00
2024-02  JPY      1     5,000        0      0      0     5,000        0
2024-02  USD      3    150.00   -25.00  -4.35   0.00    120.65     0.00
```

Options: `--format table|csv|json`, `--out`, `--errors errors.csv`, `--by-provider`, `--from/--to yyyy-MM`, `--tz`, `--culture`, `--parallel`, `--fail-fast`, `--recursive`.
Exit code: `0` clean, `1` finished but rows/files were rejected, `2` fatal.

```
dotnet test        # 58 unit tests
```

## Assumptions (the "what/why/who" questions)

* **Who/why:** finance/operations wants one reconciliation view per month ("what did we earn, what did refunds and fees cost, what moved to the bank") instead of opening N provider portals.
* **What is a month?** A *calendar month in the reporting time zone* (`reportingTimeZone`, default UTC). A payment at 23:30 on Jan 31 in New York belongs to February in UTC and in Copenhagen; the zone is a business decision, so it is explicit and overridable (`--tz`). All timestamps are first normalised to UTC instants.
* **Currencies are never mixed.** No FX conversion happens (rates are a business policy and time-dependent); each month has one line per currency. A converter would plug in as a post-aggregation step.
* **Columns:** `Payments`, `Refunds`, `Fees`, `Other` and `Payouts` are signed sums (money in = positive). **Net = Payments + Refunds + Fees + Other.** Payouts are transfers to the bank, not earnings, so they are shown but excluded from Net.
* **Description** is validated and carried on the canonical record, but it is not aggregated.

## Design

```
file ──► IRecordReader ──► RowMapper ──► de-dup ──► SummaryAggregator ──► merge ──► ReportWriters
        (csv/json/ndjson)  (typing +      (provider   (one bucket per       (per-file   (table/csv/json)
         streaming          validation)    + id)       month×currency)      results)
```

| Piece | Responsibility |
|---|---|
| `ProviderProfile` (JSON) | Declarative description of a provider: file pattern, format, delimiter, encoding, culture, time zone, date formats, column map, type map, sign convention. **A new provider that looks like an existing format needs zero code.** |
| `IRecordReader` | Streams a file as untyped records. `CsvRecordReader` (own RFC-4180 tokenizer), `JsonRecordReader` (array or NDJSON, dotted paths for nested fields). A new *format* = one class + one line in `RecordReaders.For`. |
| `RowMapper` | The only place that knows about types: `decimal` money, UTC time, string ids, ISO-4217-shaped currency, type mapping. Returns a reason string instead of throwing per row. |
| `Consolidator` | Orchestration: parallel over files, streaming within a file, de-dup, error policy. |
| `SummaryAggregator` | Constant-memory bucket per month×currency(×provider); mergeable. |
| `ReportWriters` | Output only. |

## Checklist – decisions and trade-offs

* **Known and custom formats:** CSV (any delimiter/encoding, quoted fields, BOM, CRLF), JSON array, NDJSON, via profiles. Samples cover a comma CSV with ISO offsets, a German semicolon CSV (`1.234,56`, `dd.MM.yyyy`, local time), and a JSON file with nested fields, epoch timestamps and minor-unit amounts.
* **Invalid rows/columns:** default is **collect**: bad rows are skipped, counted and listed with file + line + reason (`--errors` writes them all; stored details are capped by `maxStoredErrors`), and the exit code is 1. `--fail-fast` aborts on the first problem. A missing/misspelled mapped *column* fails that whole file (every row would be wrong) with the header listed. Totals from a partial run are therefore explicit about what they exclude.
* **Money:** `decimal` throughout (a test shows 10×0.1 = 1.0). Minor-unit feeds are scaled by the currency exponent (JPY 0, EUR 2, KWD 3). Output rounds half-to-even at the currency's exponent only at the very end.
* **Currency:** upper-cased, shape-checked (3 letters). Not checked against the full ISO list, which changes over time and would reject valid new codes.
* **Time zones:** offset in the data wins; otherwise the provider's zone is applied (DST-aware); epoch seconds/ms supported. Ambiguous/non-existent local times at DST changes resolve to standard time (documented limit).
* **Ids:** strings (leading zeros, UUIDs, prefixes survive), trimmed, ≤128 chars.
* **Transaction type:** provider labels → `Payment/Refund/Fee/Payout/Other` via `typeMap`. Unmapped labels fall to `Other` rather than being dropped, so totals stay complete and the surprise is visible. No type column → inferred from sign. `absoluteAmounts` handles providers that export magnitudes.
* **De-duplication:** key = provider + id. Identical re-delivery is ignored and counted; same id with *different* content is a reported conflict (first wins), because silently choosing would hide a data problem. Ids are namespaced by provider since different providers may reuse ids. Trade-off: the seen-set is O(unique ids) memory; for billions of rows it would move to a sorted/external or Bloom-filter + verify approach.
* **Performance:** files stream in 64 KB buffers; aggregates are constant-size; no per-row dictionary allocation (readers resolve column indexes once). Measured: 2 M rows / 120 MB in ~8 s on a dev laptop (including the dedup set).
* **Parallelism:** files in parallel (`--parallel`), each with its own aggregator, merged deterministically (ordered by path). Limit: a single huge file is read sequentially; splitting by byte ranges is possible for CSV but conflicts with quoted newlines.
* **Localisation:** parsing uses the *provider's* culture; the console table uses `--culture`; csv/json output is always invariant so it is machine-stable.
* **Security:** no dynamic code/regex on input; field length cap and unterminated-quote handling (hostile files cannot exhaust memory); error text is clipped and stripped of control characters (log injection); CSV output is defused against spreadsheet formula injection (`=`, `+`, `-`, `@` prefixes); descriptions are never echoed unescaped; config parsed with plain typed deserialisation; no network access.
* **Extensibility:** new provider → JSON; new format → `IRecordReader`; new output → writer; FX/"by provider" → aggregator key.
* **Known limits / next steps:** JSON wrapped in an envelope (`{"data":[…]}`) is not streamed yet; CSV-in-zip/gz, FX conversion, incremental runs (persisted dedup state) and a golden-file CLI test are the obvious follow-ups.

## AI usage

Built with Claude Code (Sonnet 5.5). The conversation transcript is in [`docs/ai-transcript.md`](docs/ai-transcript.md).
