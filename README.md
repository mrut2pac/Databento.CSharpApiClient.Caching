# Databento.CSharpApiClient.Caching

[![NuGet](https://img.shields.io/nuget/v/Databento.CSharpApiClient.Caching.svg)](https://www.nuget.org/packages/Databento.CSharpApiClient.Caching)
[![CI](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/LICENSE)
[![Databento](https://img.shields.io/badge/Databento-Historical%20API-474BD7)](https://databento.com)

A disk cache and archive for [Databento.CSharpApiClient](https://github.com/mrut2pac/Databento.CSharpApiClient), so each day of Databento data is paid for once.

- **Cached client:** the client's time-series calls, served per symbol and UTC day from the cache, and downloaded only for the days it lacks.
- **Batch jobs:** ranges too large for the time-series calls. They check what the cache already holds and buy only the missing days, priced first and kept under a cost cap.
- **Archive:** a compactor folds the day files into Parquet that DuckDB, pandas or any Parquet reader can query, or into [DbnPack](#archive-formats), each symbol-day's DBN recoded into compact blocks, a 1-second or order-book day in 15-minute slices, that a client read finds in one positional read and decodes back to the exact DBN, reading only the slices a range covers. An unpacker turns the archive back into day files.
- **Export:** the whole cache or a part of it, chosen by dataset, schema, group and date range, written fresh as Hive-partitioned Parquet by month or by day, for DuckDB, Spark or pandas; it reads a snapshot of the cache, so no compaction is needed first.
- **Backup and restore:** the whole cache as one checked tar, or split into tars of a maximum size.
- **Performance:** on a cache of real Databento data, about 0.2 ms to read a contract's day of 1-minute OPRA quotes from day files and 0.3 ms from a DbnPack archive, and 4.4 ms for a day of 1-second quotes from DbnPack; [measured](#performance) for day files and both archive formats, on real data and on 2 million synthetic contract-days.

See [CHANGELOG.md](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/CHANGELOG.md) for the version history.

## Installation

```
dotnet add package Databento.CSharpApiClient.Caching
```

It brings in `Databento.CSharpApiClient`, Parquet.Net, `ZstdSharp.Port` and `Microsoft.Extensions.Logging.Abstractions`, and targets .NET 8.

## The cached client

```csharp
using Databento.CSharpApiClient;
using Databento.CSharpApiClient.Caching;
using Databento.CSharpApiClient.DataModel;

using CachedDatabentoClient client = new CachedDatabentoClient(new CachedDatabentoClientOptions
{
    Databento = new DatabentoHistoricalOptions { ApiKey = Environment.GetEnvironmentVariable("DATABENTO_API_KEY") },
    CacheRoot = @"D:\MarketData\Databento",
});

ICbboRecord[] quotes = await client.GetCbbo1mAsync(
    Datasets.OpraPillar,
    "SPXW  261016C06600000",
    new DateTimeOffset(2026, 10, 15, 13, 30, 0, TimeSpan.Zero),
    new DateTimeOffset(2026, 10, 15, 20, 15, 0, TimeSpan.Zero));
```

The first call downloads the whole UTC day of 2026-10-15 for that symbol, saves it and returns the records in the range. Any later call that touches that day, from this process or another one on the same cache root, reads it from disk.

- **Methods:** cbbo-1s, cbbo-1m, bbo-1s, bbo-1m, tcbbo, tbbo, trades, ohlcv-1s, ohlcv-1m, ohlcv-1h, ohlcv-1d, statistics, imbalance and status, async and sync, for one symbol or several, returning the client's record interfaces in time order.
- **Market by order:** `StreamMboAsync` streams mbo records, for one symbol or several merged by `ts_recv`, so a front-month day of several GB is never held whole: a cached day is read a slice at a time, and a day not cached is downloaded, one symbol-day per request, into its day file as it arrives and served from there. `GetMboAsync` returns the same records as one array, several GB for a front-month day. For symbol by symbol instead, call the one-symbol overload for each symbol: it holds one slice instead of one per symbol.
- **Only final days are saved:** a day is saved once it has ended plus `SettleDelay` (30 minutes by default, at least 15 minutes), and an empty day, or a replacement of a cached one, only when Databento lists its condition as `available`. Anything else is served but not saved, and asked for again next time.
- **With a live license** Databento serves today through the historical API about 15 minutes behind real time. A range reaching into today is served as far as Databento has it, and today is not saved until it has ended plus `SettleDelay`, so every request that reaches into today downloads it again until it settles; under a live license those downloads cost nothing. Without one, usage-based access never reaches the day still trading: today is refused past the available end and served empty, or thrown under `AvailableEndRefusal.Throw`.
- **Cache modes:** `CacheMode.Use`, the default, serves the cache and downloads what it lacks; `CacheOnly` never asks Databento, for working from a backup at no cost; `Bypass` downloads again and corrects a cached day.
- **Interfaces:** the client is also an `IDatabentoTimeseriesClient`, the Databento client's own interface, so code written against it takes the cache unchanged; the interface's calls for the schemas the cache does not hold, mbp-1, mbp-10, cmbp-1 and definition, throw `NotSupportedException` and ask Databento nothing.
- **Owner and readers:** one process owns a cache and downloads into it, holding `owner.lock` in its root, so a second owner fails when it opens. Other processes open it with `Role = CacheRole.Reader`: a reader serves only what is cached and never downloads or writes; its API key serves only Databento's metadata and symbology calls. `CacheRole.Offline` reads the same way with no key and no call to Databento at all.

The [cached client reference](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/cached-client.md) has the saving rules, requests past the available end, `EnsureCachedAsync` for hydrating the cache without reading it, and when to change each option.

## Batch jobs

```csharp
string[] symbols = { "SPXW  261016C06600000", "SPXW  261016P06600000" };

BatchReport batch = await client.RunBatchJobAsync(
    Datasets.OpraPillar,
    "cbbo-1m",
    symbols,
    new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero),
    new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero),
    maxCostUsd: 5m);
```

For ranges too large for the time-series calls. It first checks what the cache already holds, symbol by symbol, and asks Databento only for the final symbol-days it lacks, split into runs of consecutive missing days, so a cached day between two missing ones is not bought again. It returns once they are saved, and the time-series calls then serve them. Databento prices the jobs first; past `maxCostUsd` it throws `BatchJobTooExpensiveException` and submits nothing. A job on the account that already covers those days, submitted by this process, another one or any other tool, queued, running or done and not about to expire, is downloaded at no cost rather than bought again. `IngestBatchFolderAsync` saves a batch download folder you already have, made by any tool, once each file its `manifest.json` lists, `metadata.json`, `condition.json` and `symbology.json` among them, is there at the size and SHA-256 listed; a folder split by size needs the manifest, and a day not yet settled is left out. An mbo batch file, split any way, is read once as a stream and spilled by symbol-day into scratch files under `BatchDownloadFolder`, then each day is written into its day file, so no day is held in memory.

## The cache

A cache root holds a day file per symbol and UTC day, as zstd-compressed DBN that Databento's own tools read as it is, or, for the order-book schemas, as a `.dbnday` file, a one-day [DbnPack](#archive-formats) that only the cache reads, and, once compacted, an archive file per dataset, schema, group and month:

```
<cache root>\
  metadata.json
  owner.lock
  OPRA.PILLAR\cbbo-1m\2026\10\
    16\
      SPXW%20%20261016C06600000_2026-10-16.UTC.dbn.zst
    OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261118T021500.full.parquet
```

Caches written by 1.x are read as they are, except the gzipped JSON day files of versions before 1.7.0 and a cache of format version 1, or a backup of one, which is refused: [Upgrading from 1.x](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/cache-files.md#upgrading-from-1x) says how to keep those days. The [cache files reference](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/cache-files.md) describes every file and format version.

## Compaction

**Compaction is optional.** The archive takes far fewer files and less disk, and backs up and restores in seconds. Which form reads a contract's day fastest depends on the data: on real quotes with 3.0.0, day files read 1-minute options fastest and [DbnPack](#archive-formats) 1-second ones, and on 1-minute CME futures DbnPack was ahead with one reader and day files with eight; Parquet, measured with 1.10.0, was the slowest at both resolutions. On the [benchmark](#performance)'s synthetic 1-minute quotes, with 3.0.0, and the Parquet archive with 1.10.0:

| | Day files | Parquet archive | DbnPack archive |
|---|--:|--:|--:|
| A random read of a contract's day, 1 reader | 0.5 ms | 4.0 ms | 1.5 ms |
| Random reads a second, 8 readers | 17,765 | 643 | 2,065 |
| Peak working set, 8 random readers | 1.3 GB | 6.0 GB | 1.9 GB |
| Files | 2.07 million | 102 | 102 |
| Disk | 17.9 GB | 10.1 GB | 8.6 GB |

The day files' 1.3 GB is mostly memory the benchmark's earlier steps left in its process: the same reads of the unpacked day files peaked at 0.6 GB.

```csharp
DatabentoArchiveCompactor compactor = new DatabentoArchiveCompactor(new ArchiveCompactorOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    CompactionMode = CompactionMode.Auto,   // Auto, Delta, Full or Rebuild
});

ArchiveCompactionReport report = await compactor.CompactAsync(cancellationToken);
```

Each new file is checked against its sources (record by record by default, or byte by byte for a DbnPack day copied as its blocks) and published by a rename, so a reader always finds the previous version or the new one. `CompactionMode.Auto` adds a delta file and rebuilds the month once deltas pile up; `Rebuild` rewrites the whole archive with the current settings, for after an upgrade that changes how files are written. **Run the compactor with Server GC**, or more groups at once can end up slower, not faster.

### Archive formats

- **`Parquet`**, the default: a column per field, for analytics with DuckDB, pandas or any Parquet reader, and for the client.
- **`DbnPack`**: each symbol-day's DBN recoded into blocks, its records transformed word by word and shuffled before zstd, that decode back to the exact DBN bytes, with an index that finds a day in one positional read, for a cache read by contract-day. A day of a 1-second or order-book schema is kept in 15-minute slices, decoded in parallel, and a read of part of a day reads only the slices it covers. The format is described in [docs/dbnpack-format.md](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/dbnpack-format.md), and how its blocks compare as a transport for historical data with DBN compressed with zstd and with day files sent as stored, measured on real data, in [docs/transport.md](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/transport.md).

Set `ArchiveFormat` once: the cache records it, and a run converts each month it reaches. A cache set to DbnPack cannot be opened by versions before 1.10.0, once compacted by 1.10.0 or later, as its files are then `DBNPK02`.

### Unpacking

`DatabentoArchiveUnpacker` writes the archive back as day files, for a cache that turned out slower compacted than its readers can live with. Scope it by dataset, schema, group or months, and run it with `DryRun` first: day files take more room than the archive.

The [compaction reference](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/compaction.md) has the modes in detail, format conversion, Server GC and unpacking.

## Exporting to Parquet

`DatabentoCacheExport` writes the cache, or a part of it, as a Parquet dataset in Hive partition folders, a file per group, for DuckDB, Spark, pandas or anyone without this package. It works on any cache, compacted or not, in either archive format, takes no lock and never changes the cache, and it reads an order-book day such as a front-month mbo day a 15-minute slice at a time, so no day is held whole:

```csharp
DatabentoCacheExport export = new DatabentoCacheExport(new CacheExportOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    ParentDirectory = @"D:\Exports",           // must exist; each run makes a new folder in it
    Label = "FullData",
    Schemas = new[] { "cbbo-1m" },              // optional: Datasets, Schemas, Groups, FirstDay, LastDay
    FirstDay = new DateOnly(2025, 1, 1),
});

CacheExportReport report = await export.ExportAsync(cancellationToken);
```

```
D:\Exports\FullData_20261129T231502\
  export-manifest.json
  dataset=OPRA.PILLAR/schema=cbbo-1m/month=2025-03/SPXW.OPT.parquet       or day=2025-03-06
```

```sql
SELECT raw_symbol, count(*)
FROM read_parquet('D:/Exports/FullData_20261129T231502/**/*.parquet', hive_partitioning = true)
WHERE schema = 'cbbo-1m' AND month = '2025-03'
GROUP BY raw_symbol;
```

Each run writes a new timestamped folder by default. `OutputDirectoryMode.Fixed` writes the same folder every time, replacing the previous export only when the folder holds exactly what its manifest says. The [export reference](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/export.md) covers the folder modes, cleanup after a stopped run, and measured times.

## Backup and restore

```csharp
IBackupStore store = new LocalDirectoryBackupStore(@"E:\Backups\Databento");

CacheBackupReport backup = await new DatabentoCacheBackup(new CacheBackupOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    Store = store,
    StagingFolder = @"E:\Backups\Staging",
    Retention = BackupRetention.KeepLast(5),     // or BackupRetention.Calendar(12): this month's, then one a month
    MaxTarBytes = 4_000_000_000,                 // optional: split into tars of at most this size; default 0, one tar
}).BackUpAsync(cancellationToken: cancellationToken);

CacheRestoreReport restore = await new DatabentoCacheRestore(new CacheRestoreOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    Store = store,
    StagingFolder = @"D:\Restore",
    InUseChecker = new MyServiceIsRunningChecker(),   // your ICacheInUseChecker, or null
}).RestoreAsync(backup.Name, cancellationToken);
```

A backup is one tar of the whole cache with every file's SHA-256, read back before it is stored, or several tars of at most `MaxTarBytes` each for a store that caps a file's size; a restore checks it all again before it touches the cache. **Shut down the application that uses the cache before a restore.** The [backup and restore reference](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/backup-restore.md) explains what a restore keeps, moves aside or deletes, and how it detects a cache in use.

## Inspecting and verifying a cache

```csharp
CacheInfoReport info = await DatabentoCacheInfo.ReadAsync(@"D:\MarketData\Databento", store, cancellationToken);

CacheVerifyReport verify = await new DatabentoCacheVerifier(new CacheVerifierOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    CountsOnly = false,                              // true reads only each file's header and index
    BackupStore = store,                             // each backup read and checked against its SHA-256 and manifest too; null for none
}).VerifyAsync(cancellationToken);
```

`DatabentoCacheInfo` reads what a cache holds from its file names and archive indexes: its format, each dataset's schemas with their files, symbols, days and sizes, any restore in progress or lock file, and the backups of a store. It takes no lock and changes nothing. `DatabentoCacheVerifier` reads every day file and the files of each archive's current version, decodes every record, and reports each file that cannot be read or holds records of another symbol or day, or other counts than its index says. It changes nothing either: a bad day file is yours to delete so the day is downloaded again. It holds the cache's lock while it runs, so no compaction, backup, restore or unpack moves files under it, and it is refused while a restore is in progress.

## Command-line tool

`databento-cache`, the [Databento.CSharpApiClient.Caching.Tool](https://www.nuget.org/packages/Databento.CSharpApiClient.Caching.Tool) package, released with the library at the same version, runs these operations without a host program: `info`, `verify`, `compact`, `unpack`, `backup`, `restore`, `export parquet`, `show`, which prints a symbol's cached records as JSON lines or CSV, as Databento's JSON encoding names their fields, and `export dbn`, which writes them as one DBN file that Databento's `dbn` tool reads, compressed with zstd when its name ends in `.zst`, both from the day file or the archive, never downloading. It is not made or endorsed by Databento.

```
dotnet tool install --global Databento.CSharpApiClient.Caching.Tool
databento-cache info --cache-root D:\MarketData\Databento
databento-cache show OPRA.PILLAR cbbo-1m "SPXW  250908C06475000" 2025-09-05 --csv
```

Reports go to the output as text or with `--json` as the library's report object, progress to the error output, and each outcome has its own exit code; `compact`, `unpack` and `restore` take `--dry-run`, and `restore` works only on a cache named with `--cache-root` or `DATABENTO_CACHE_ROOT` and asks first unless given `--yes`. The [tool's README](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/src/Databento.CSharpApiClient.Caching.Tool/README.md) lists every command, its options and the exit codes.

## Performance

Measured with version 3.0.0, the Parquet archive with 1.10.0, as no later release changed the code that writes or reads it (3.0.0 moves the zstd library under it, whose effect on Parquet was not measured), and the benchmark app in [`benchmarks/`](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md), on an AMD Ryzen 9 3900X with an NVMe SSD, Windows 10, .NET 8 and Server GC. The app never calls Databento; run it on your own cache, or on generated data, to get the same report for your machine.

### On real data

A copy of a cache of real Databento data: 238 symbol-days of OPRA cbbo-1s over 22 days, 18,309 of OPRA cbbo-1m over 5 days and 167 of CME bbo-1m over 75 days, 0.23 GB of day files, compacted to 0.15 GB of Parquet or 0.14 GB of DbnPack. Reading one contract's day in random order, first pass on a new client, the mean read and the reads a second:

| Schema | Readers | Day files | Parquet archive | DbnPack archive |
|---|--:|--:|--:|--:|
| OPRA cbbo-1s | 1 | 7.0 ms, 143/s | 10.6 ms, 95/s | 4.4 ms, 226/s |
| OPRA cbbo-1s | 8 | 11.4 ms, 699/s | 56.5 ms, 141/s | 10.4 ms, 764/s |
| OPRA cbbo-1m | 1 | 0.2 ms, 4,029/s | 1.6 ms, 617/s | 0.3 ms, 3,057/s |
| OPRA cbbo-1m | 8 | 0.5 ms, 14,893/s | 8.0 ms, 1,002/s | 0.6 ms, 12,850/s |
| CME bbo-1m | 1 | 0.5 ms, 1,821/s | 1.6 ms, 627/s | 0.5 ms, 1,999/s |
| CME bbo-1m | 8 | 0.5 ms, 15,548/s | 4.0 ms, 1,997/s | 0.6 ms, 13,213/s |

Every read was checked against the source cache's day files, or, for the months it held only as archive files, the day files the unpacker wrote from them, after the restore and the unpack too: none differed. The full reports: [Parquet](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/benchmarks/results/1.10.0-real.md), [DbnPack](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/benchmarks/results/3.0.0-real-dbnpack.md).

### On synthetic data

740 trading days of generated SPXW and SPY options (cbbo-1m) and MES futures (bbo-1m), 2,074,220 contract-days and 811 million records, and, since 3.0.0, ES's order book (mbo), 740 days of 200,000 records. Reading one contract's day of quotes in random order, first pass on a new client:

| Cache | Readers | Mean | p99 | Reads/s |
|---|--:|--:|--:|--:|
| day files | 1 | 0.5 ms | 1.1 ms | 1,863 |
| day files | 8 | 0.4 ms | 0.9 ms | 17,765 |
| Parquet archive | 1 | 4.0 ms | 60.2 ms | 249 |
| Parquet archive | 8 | 12.4 ms | 119.7 ms | 643 |
| DbnPack archive | 1 | 1.5 ms | 42.4 ms | 667 |
| DbnPack archive | 8 | 3.9 ms | 110.4 ms | 2,065 |

Streaming one hour of ES's order book, about 8,300 records, at random with one reader took 3.9 ms from day files and 2.6 ms from the DbnPack archive; with eight, 2,742 and 2,862 hours a second.

| Step | Parquet, 1.10.0, quotes only | DbnPack, 3.0.0, with the order book |
|---|--:|--:|
| Compact the day files | 9:15, 17.87 GB to 10.08 GB | 7:35, 19.05 GB to 9.73 GB |
| Back up the archive | 0:26 | 0:23 |
| Restore it | 0:20 | 0:21 |
| Unpack it back into day files | 53:11 | 1:14:30 |

Of the DbnPack archive's 9.73 GB, the quotes are 8.56 GB. Every record read back after the restore and the unpack matched what was generated. The [performance reference](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/performance.md) has sequential reads, memory, the comparison with earlier releases and what the numbers mean.

## Logging

The options of the client, the compactor, the unpacker, the export, the backup, the restore and the verifier each take a `Microsoft.Extensions.Logging` `ILogger`, so the package's decisions show in the host's own logs:

```csharp
using CachedDatabentoClient client = new CachedDatabentoClient(new CachedDatabentoClientOptions
{
    Databento = new DatabentoHistoricalOptions { ApiKey = Environment.GetEnvironmentVariable("DATABENTO_API_KEY") },
    CacheRoot = @"D:\MarketData\Databento",
    Logger = loggerFactory.CreateLogger("Databento.Cache"),
});
```

A logger that throws loses its lines but never changes what the cache serves or writes. The [logging reference](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/logging.md) lists what each level logs and the event ids.

## License

MIT
