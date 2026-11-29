# Databento.CSharpApiClient.Caching

[![NuGet](https://img.shields.io/nuget/v/Databento.CSharpApiClient.Caching.svg)](https://www.nuget.org/packages/Databento.CSharpApiClient.Caching)
[![CI](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/LICENSE)
[![Databento](https://img.shields.io/badge/Databento-Historical%20API-474BD7)](https://databento.com)

A disk cache and archive for [Databento.CSharpApiClient](https://github.com/mrut2pac/Databento.CSharpApiClient), so each day of Databento data is paid for once.

- **Cached client:** the client's time-series calls, served per symbol and UTC day from the cache, and downloaded only for the days it lacks.
- **Batch jobs:** ranges too large for the time-series calls, priced first and kept under a cost cap.
- **Archive:** a compactor folds the day files into Parquet that DuckDB, pandas or any Parquet reader can query, or into [DbnPack](#archive-formats), the day's DBN kept in blocks that a client read finds in one positional read.
- **Export:** the whole cache or a part of it, chosen by dataset, schema, group and date range, written fresh as Hive-partitioned Parquet by month or by day, for DuckDB, Spark or pandas; it reads a snapshot of the cache, so no compaction is needed first. See [Exporting to Parquet](#exporting-to-parquet).
- **Backup and restore:** the whole cache as one checked tar.
- **Performance:** about 1.3 ms to read a contract's day from day files, and about 6,000 reads a second with 8 readers; [measured](#performance) on 2 million synthetic contract-days, for day files and for the archive.

See [CHANGELOG.md](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/CHANGELOG.md) for the version history.

## Installation

```
dotnet add package Databento.CSharpApiClient.Caching
```

It brings in `Databento.CSharpApiClient`, Parquet.Net and `Microsoft.Extensions.Logging.Abstractions`, and targets .NET 8.

## The cached client

```csharp
using Databento.CSharpApiClient;
using Databento.CSharpApiClient.Caching;
using Databento.CSharpApiClient.DataModel;

using CachedDatabentoClient client = new CachedDatabentoClient(new CachedDatabentoClientOptions
{
    Databento = new DatabentoOptions { ApiKey = Environment.GetEnvironmentVariable("DATABENTO_API_KEY") },
    CacheRoot = @"D:\MarketData\Databento",
});

ICbboRecord[] quotes = await client.GetCbbo1mAsync(
    Datasets.OpraPillar,
    "SPXW  261016C06600000",
    new DateTimeOffset(2026, 10, 15, 13, 30, 0, TimeSpan.Zero),
    new DateTimeOffset(2026, 10, 15, 20, 15, 0, TimeSpan.Zero));
```

The first call downloads the whole UTC day of 2026-10-15 for that symbol, saves it and returns the records in the range. Any later call that touches that day, from this process or another one on the same cache root, reads it from disk.

- **Calls:** cbbo-1s, cbbo-1m, bbo-1s, bbo-1m, tcbbo, trades, ohlcv-1s, ohlcv-1m, ohlcv-1h, ohlcv-1d and statistics, async and sync, for one symbol or several. They take the client's arguments plus a `CacheMode`, and return the client's record interfaces (`ICbboRecord`, `ITradeRecord`, ...) in time order. For several symbols, only the symbol-days the cache lacks are downloaded, at most 2,000 symbols a download request (`MaxSymbolsPerRequest`).
- **Days.** A record's day is the UTC date of the timestamp Databento filters a range on: `ts_recv` where the schema has one, else `ts_event`. A downloaded day with records is saved once its UTC day has ended plus `SettleDelay` (15 minutes by default, at most 24 hours); a newer day is served but not saved. A symbol's download covers its first to its last missing day in one request, so ask for runs of days rather than scattered ones.
- **No metadata calls before a download.** A download goes straight to Databento, with no dataset range or conditions read before it, and one that answers records for every day it asks for reads neither after it, except a Bypass over cached days (a symbology refusal, or an empty day under `CacheWhenNotListed`, still makes the free symbology lookup). The cache asks for whole UTC days, so a request for today ends at tomorrow 00:00, past the available end, and Databento refuses it (`DataEndAfterAvailableEnd`, or `DataStartAfterAvailableEnd` for a request starting at or past the end). The cache then reads the dataset range once, cuts the request at that schema's end and sends it once more; if that is refused too, or the range cannot be read, the refusal propagates. The end is remembered, and until the next line of the `AvailableEndRefreshInterval` grid on the UTC clock (15 minutes by default, dividing a day evenly: an end read at 00:20 is used until 00:30) every request past it is cut before it is sent; after that the next request goes uncut. The days a cut leaves out are, by default (`AvailableEndRefusal.ServeEmpty`), served up to the end, empty past it, and not saved (a settled day among them is logged at Information, so a backtest sees it); with `AvailableEndRefusal.Throw` the call throws the client's `DatabentoHttpException` once the days before the end are saved (for a request cut at a remembered end, a 422 of the same case naming that end). Every other refusal (a schema not fully available, no license, ...) throws each time, and nothing of the refused request is saved. `CheckAvailabilityFirst = true` reads the dataset range and the conditions of the days not yet known final before each download instead: the request is cut at the available end, days past it are served empty, and only days whose condition is `available`, or with no condition listed, are saved.
- **Condition guard on the suspect saves.** Databento serves only the days it has published, so a day with records is saved whatever its condition. The two saves an outage could make wrong are guarded: an empty day is saved (under any `EmptyDayPolicy`, and as a `BypassMissAction.Replace`) and a `CacheMode.Bypass` download replaces a cached day only when Databento's condition for the day is `available` (or it lists none for the day but does for a later one, as for a weekend). Otherwise the day is served as downloaded and not saved, and a cached file is kept. The conditions are read once per download request, only for the days about to be saved this way, and a day found `available` is never asked about again; a failed read saves none of them and is logged, never thrown.
- **Empty days.** By default (`EmptyDayPolicy.CacheWhenNotListed`) a day with no records is saved as empty only when Databento's free symbology lookup confirms the symbol was not listed that day, and its condition is `available`. An empty answer for a listed symbol, such as a weekend, is served but not saved.
- **Cache only.** `CacheMode.CacheOnly` serves what the cache holds and never asks Databento anything: when a symbol-day is missing, the call throws `NotCachedException` naming them. Use it to work from a restored backup at no cost, or while Databento should not be reached.
- **Filling the cache without reading it.** `EnsureCachedAsync(dataset, schema, symbols, startUtc, endUtc)` makes sure the cache holds a range's symbol-days and returns no records. It finds the cached ones by day file name and the archive's index, reading no record. It downloads the others as a `CacheMode.Use` call would: in as few requests as `MaxSymbolsPerRequest` allows, under the same saving rules and `AvailableEndRefusal`, and keeping nothing in memory once saved. Its `EnsureCachedReport` counts the symbol-days found cached, saved, past the available end and not settled, and lists those the cache still lacks, so a host filling the cache for many symbols logs one line and knows which are there.
- **Downloading again.** `CacheMode.Bypass` downloads the days again, serves the download, and replaces a cached day once it is settled and its condition is `available`, whatever the record counts (so a cached day holding duplicates is corrected); `BypassMissAction` says what happens to a cached day Databento now answers with no records.
- **Transport.** `DatabentoTransport.Dbn`, the default. `Json` is obsolete and to be removed in a later major version: the cache saves and serves the same DBN records either way, converting JSON records as they arrive, so it only costs time.
- **Interfaces.** `CachedDatabentoClient` is an `ICachedDatabentoClient`, whose calls take a `CacheMode`, and an `IDatabentoTimeseriesClient`, the Databento client's own interface, whose calls read the cache (`CacheMode.Use`). Code that takes an `IDatabentoTimeseriesClient` takes the cache or either Databento client, chosen by configuration; code that needs `Bypass` or batch jobs takes an `ICachedDatabentoClient`, and tests can hand either a fake. An implementation of either writes only the 11 async calls for several symbols, with a `CacheMode` for `ICachedDatabentoClient`: the client's own calls are bridged to those with `Use`, and extension methods add the one-symbol and synchronous forms. Two differences from the Databento clients: the cache refuses `ALL_SYMBOLS` (it needs the raw symbols), and its own methods name the cancellation token `ct` where the interfaces say `cancellationToken`.
- **Unreadable archive files** raise `ArchiveFileUnreadable`, for the host to alarm on. Meanwhile the days only that file holds are downloaded again, and the file is left in place for you to restore or remove.

### Choosing the options

The defaults suit a backtest or research host. Change one when its row describes you:

| Option | Default | Change it when |
|---|---|---|
| `SettleDelay` | 15 minutes | Your license serves a UTC day right after midnight and you want more margin for Databento to finalize it before it is saved for good (up to 24 hours). A day with records is saved without a condition check, so this delay is what keeps a just-ended day from being locked in incomplete. |
| `AvailableEndRefusal` | `ServeEmpty` | Your code must tell "not published yet" from "no data": `Throw` makes a range past the available end throw instead of coming back empty. With `ServeEmpty`, watch the Information log, which names any settled day served empty. |
| `AvailableEndRefreshInterval` | 15 minutes | You need a newly published day sooner after Databento publishes it (shorter), or want fewer range reads (longer). It must divide a day evenly. |
| `CheckAvailabilityFirst` | `false` | You prefer a metadata read before every download over an occasional refused request, or want only `available` days saved. It costs up to two metadata calls per download, which a burst of downloads can find rate-limited. |
| `EmptyDays` | `CacheWhenNotListed` | `CacheAlways` saves every settled empty day whose condition is `available`, so weekends and quiet contracts are never asked for again; `Never` saves no empty day. |
| `ArchiveMemoryBudget` | 2 GiB | Your reads range over more group-months than it holds and the host has memory to spare (larger), or the host is short of memory (smaller). An open month of real SPXW options is estimated at about 50 MB, a month of one stock under 1 MB; at most 256 group-months stay open whatever the budget. |
| `MaxSymbolsPerRequest` | 2,000 | You want smaller requests, for example to spread a large download over more, shorter calls. |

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

For ranges too large for the time-series calls: it saves the final symbol-days the cache lacks through Databento batch jobs and returns once they are saved, and the time-series calls then serve them. Databento prices the jobs first; past `maxCostUsd` it throws `BatchJobTooExpensiveException` and submits nothing. A job submitted before that covers the range, and is not expired, is downloaded again at no cost. `IngestBatchFolderAsync` saves a batch download folder you already have, made by any tool.

## The cache

```
<cache root>\
  metadata.json                                         format version, day cutoff (UTC), archive format
  OPRA.PILLAR\cbbo-1m\2026\10\
    16\
      SPXW%20%20261016C06600000_2026-10-16.UTC.dbn.zst  day file: one symbol, one UTC day
    OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261118T021500.full.parquet
    OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261118T021500.delta.3.parquet
    OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261118T021500.full.dbnpack   in a cache set to DbnPack, in place of the two
```

- **Day files.** Each holds one symbol's records for one UTC day as DBN, zstd-compressed, in a folder per day, so a month folder holds at most 31 day folders and its archive files. The file's metadata names its dataset, schema, day and symbol, so Databento's own tools (the `dbn` CLI, the Python `databento` package) and the client's `DbnReader` read it as it is. A file of no records means the day was asked for and holds no data.
- **Caches of earlier versions.** Before 1.7.0 day files were Databento's JSON records, gzip-compressed (`.json.gz`), in the month folder. They are still read, from where they are, after the day file of the same day if there is one; the compactor absorbs them like any day file, and a backup of such a cache restores as it is. Opening a cache of format version 1 marks it version 2 in `metadata.json`, rewriting no day file, so an older build refuses it rather than taking its DBN day files for missing days. Going back to an older build is not supported.
- **Archive files.** The compactor folds day files into an archive, one per dataset, schema, group and month: in Parquet, the default, a full file and at most one delta; in [DbnPack](#archive-formats), one file. The group is the parent symbol for OPRA options (`SPXW.OPT`) and CME futures (`MNQ.FUT`), and the symbol itself otherwise.
- **Reading the archive.** The Parquet files have one column per record field, plus `raw_symbol` and `date`, so DuckDB, pandas or any Parquet reader can query them directly. DbnPack files are read by the cached client and unpacked by the unpacker.

## Compaction

**Compaction is optional.** Day files are the fastest way to read a contract's day: in the [benchmark](#performance), a random read took 1.3 ms from day files against 6.5 ms from the archive, and 8 readers in random order made 6,081 reads a second against 495, with a fraction of the memory. A cache read mostly by contract-day can stay as day files. Compact it for fewer files and less disk (2.07 million day files became 102 Parquet files, 17.9 GB became 10.1 GB), for a backup and restore that take seconds (30 s and 24 s for the archive; 2 million day files take far longer, each a tar entry of its own), or to query it with DuckDB, pandas or any Parquet reader. A cache of day files backs up and restores as it is: set `MaxBackupDayFiles` above its count, or back up with `force: true`.

```csharp
DatabentoArchiveCompactor compactor = new DatabentoArchiveCompactor(new ArchiveCompactorOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    CompactionMode = CompactionMode.Auto,   // a new delta generation, or a rebuild past the thresholds
});

ArchiveCompactionReport report = await compactor.CompactAsync(cancellationToken);
```

Each new file is written under a temporary name, checked against its sources (record by record, by default) and published by a rename. Only then are the files it replaces and its day files deleted, so a reader always finds the previous version or the new one. A run holds `cache.lock` in the cache root, so two runs never overlap.

`CompactionMode` chooses what a run writes for a group-month that already has a full file: `Auto`, the default, a new delta generation until a delta grows past its limits, then a rebuild; `Delta`, always a delta; `Full`, always a rebuild of the months with new day files or a delta. `Rebuild` rewrites every group-month, also one with only a full file, with the run's settings: run it once after an upgrade that changed how files are written, such as 1.7.0's 8,192-row groups, which months compacted by 1.6 do not have. It rewrites the whole archive every time, and a stopped run starts over.

The options also choose how empty days are kept, how new files are verified, and how old a day must be before it is archived. Optional `IArchiveDayCheck`s flag suspect days in the run's report.

### Archive formats

`ArchiveFormat` chooses what the archive files are written in, one format per cache:

- **`Parquet`**, the default: a column per field, for analytics with DuckDB, pandas or any Parquet reader, and for the client.
- **`DbnPack`**: each symbol-day kept as a block of its DBN, shuffled and delta-encoded before zstd, with an index that finds a block in one positional read, for a cache read by contract-day. A month is one `.dbnpack` file, rebuilt whole, with its new days in their place, by each compaction that adds days; `CompactionMode` and the delta limits apply to Parquet only, except `Rebuild`, which rewrites every DbnPack month too. `DbnBlockOrder` keeps a file's symbol-days by symbol then day (the default, which suits reading one contract over consecutive days) or by day then symbol. The format is described in [docs/dbnpack-format.md](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/docs/dbnpack-format.md).

```csharp
DatabentoArchiveCompactor compactor = new DatabentoArchiveCompactor(new ArchiveCompactorOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    ArchiveFormat = ArchiveFormat.DbnPack,   // recorded in metadata.json; later runs keep it unless set
});
```

The format is recorded in `metadata.json` when a run that is no dry run starts with another format than the one recorded, so later runs keep it with the option left unset. A run set to the other format converts each group-month it reaches, with or without new day files, and the client reads both formats meanwhile. Unpacking, backup and restore handle both. A cache that records a format is format version 3, which versions before 1.8.0 refuse rather than take its `.dbnpack` files' days for missing; it stays version 3 when converted back to Parquet.

**Run the compactor with Server GC.** With several groups compacted at once (`MaxParallelGroups`) the compactor allocates fast, and the default Workstation GC stops every thread for each collection, so more groups can end up slower, not faster. Set `<ServerGarbageCollection>true</ServerGarbageCollection>` in the host's project file and check that its `.runtimeconfig.json` has `"System.GC.Server": true`; a misspelled property name is ignored without a warning. Compacting about 4 million day files with 16 groups at once, on a real cache with an earlier version, Server GC took the estimate from about 15 hours to 37 minutes and CPU use from about 20% to 64%, with memory staying under 2.5 GB.

## Unpacking

Compaction can be undone. `DatabentoArchiveUnpacker` writes the archive back as DBN day files, for a cache read mostly by contract-day that turned out slower compacted than its readers can live with:

| | Day files | Archive |
|---|--:|--:|
| A random read of a contract's day, 1 reader | 1.3 ms | 6.5 ms |
| Random reads a second, 8 readers | 6,081 | 495 |
| Files | 2.07 million | 102 |
| Disk | 17.9 GB | 10.1 GB |

(The [benchmark](#performance)'s cache.)

```csharp
DatabentoArchiveUnpacker unpacker = new DatabentoArchiveUnpacker(new ArchiveUnpackerOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    Schema = "cbbo-1m",                        // optional scope: Dataset, Schema, Group, FirstMonth, LastMonth
    Group = "SPXW.OPT",
    FirstMonth = new DateOnly(2026, 1, 1),
    LastMonth = new DateOnly(2026, 6, 1),
    DryRun = true,                             // counts the day files and their bytes, against FreeBytes
});

ArchiveUnpackReport report = await unpacker.UnpackAsync(cancellationToken);
```

For each group-month in scope it writes every symbol-day the archive serves, empty days included, into its day folder, reads each back and checks it, and only then deletes the month's full file and delta. A stop or a failure leaves both, and reads stay right, since day files are served first; a rerun keeps the day files already written. A day file or legacy day file already there is kept, being what the cache serves. Day files take more room than the archive, so run it with `DryRun` first: its report gives the bytes the day files need and the drive's free space. Each file also takes up to a cluster more on disk, so allow a few KB a symbol-day on top: about 4 GB over 2 million symbol-days with 4 KB clusters. A run holds `cache.lock`, as a compaction does. Run it with no cached client open: one reads a day being unpacked from its new day file, but a read that looked for the day file just before it was written and then finds the archive gone serves the day as not cached.

A day file that cannot be read is replaced by the archive's copy, which is what the cache would serve. An older archive file of the group, which a stopped compaction left, is deleted with the version when every day it holds with records now has a day file; when one has none, the group fails and keeps its archive, since that older file would otherwise become the version served. Compact the group first, then unpack it.

## Exporting to Parquet

`DatabentoCacheExport` writes a range of the cache to a folder as a Parquet dataset in Hive partition folders, a file per group, for DuckDB, Spark, pandas or anyone without this package. It works on any cache, compacted or not, in either archive format, and reads every symbol-day as the cached client serves it:

```
D:\Exports\FullData_20261129T231502\       OutputDirectoryMode.Timestamped, the default: a new folder each run
  export-manifest.json
  dataset=OPRA.PILLAR/schema=cbbo-1m/month=2025-03/SPXW.OPT.parquet       ExportPartitioning.Month, the default
  dataset=OPRA.PILLAR/schema=cbbo-1m/day=2025-03-06/SPXW.OPT.parquet      ExportPartitioning.Day
```

```csharp
DatabentoCacheExport export = new DatabentoCacheExport(new CacheExportOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    Directory = @"D:\Exports",                 // must exist; the export's folder is made in it
    Label = "FullData",                         // the folder's prefix; with OutputDirectoryMode.Fixed, its name
    Schemas = new[] { "cbbo-1m" },              // optional range: Datasets, Schemas, Groups, FirstDay, LastDay
    FirstDay = new DateOnly(2025, 1, 1),
});

CacheExportReport report = await export.ExportAsync(cancellationToken);
```

```sql
SELECT raw_symbol, count(*)
FROM read_parquet('D:/Exports/FullData_20261129T231502/**/*.parquet', hive_partitioning = true)
WHERE schema = 'cbbo-1m' AND month = '2025-03'
GROUP BY raw_symbol;
```

The columns are the archive's: `raw_symbol` and `date` first, then the schema's fields, in symbol, day and time order; the day partition key is `day`, since `date` is a column. `RowGroupSize` (8,192), `Compression` (Zstd, Snappy, Gzip or none) and `CompressionLevel` set how the files are written. `export-manifest.json` records when the export ran, with which range and settings, and every file it wrote and left out.

Each export is fresh and whole. It takes a snapshot of the cache when it starts and takes no lock, so the cached client, compaction and backup carry on, and it never changes the cache. A file whose cache files are gone, changed since the start or unreadable is left out whole, named with why in the report and the manifest, and the rest is published. The manifest is written last: a folder with one holds a complete export.

`OutputDirectoryMode` chooses where in `Directory` an export goes, and an export never deletes a file it cannot prove an export wrote:

- **`Timestamped`**, the default: each run writes a new folder, `<Label>_<start, UTC>` or the time alone, a second later when the name is taken, so nothing is ever overwritten. Point a query at one export's folder, not at `Directory`, or it reads every run together. Removing old exports is up to you.
- **`Fixed`**: each run writes `<Directory>\<Label>`, replacing the export there. **It deletes the folder's previous export first: point it at a folder used for nothing else, and read nothing from it while an export runs.** The folder must hold the previous export exactly as its manifest says: the manifest matches the SHA-256 written beside it (`export-manifest.json.sha256`, which `sha256sum -c` checks), every file it lists is there with the size and last write time it records, and nothing else is in the folder. Anything off, an older version's export included, stops the run before anything is deleted, naming what is off, so the folder can be cleaned by hand. The folder is then renamed to `<Label>.deleting` before anything in it is deleted: while a file in it is held open, say by DuckDB, the rename fails and nothing changes, and a run stopped while deleting leaves that folder for the next run to finish.

While it writes, an export lists each file in a journal, `.exporting`, before creating it. A failed or canceled run deletes its own files. A run a power cut stopped leaves its journal, and the next run deletes the files it lists and the folders they leave empty: in `Fixed` mode the folder's, before writing; in `Timestamped` mode those of each folder of `Directory` named like a timestamped export, of any label, that has a journal and no manifest. A folder that also holds anything the export did not write is kept and reported, and nothing outside an export folder is ever deleted: a manifest or journal entry that would reach outside the folder is not trusted, and a link or junction inside it is never followed. An export folder that is the cache root, holds it or sits inside it is refused.

On three months of real OPRA cbbo-1m and GLBX bbo-1m, 195,834 symbol-days and 81 million rows, one export at a time:

| From | By month | By day | One month by month |
|---|--:|--:|--:|
| A Parquet archive, 0.98 GB | 102 s | 174 s | 31 s |
| Day files, 1.29 GB | 324 s | 207 s | 66 s |
| Export size | 0.79 GB, 468 files | 0.62 GB, 2,207 files | 0.24 GB, 142 files |

The two caches exported to the same bytes, file for file. On the [benchmark](#performance)'s synthetic cache, 34 months of options and futures in a 12.99 GB Parquet archive, 811 million rows:

| By month | By day | One month by month |
|--:|--:|--:|
| 1,167 s, 10.03 GB, 102 files | 1,947 s, 8.18 GB, 2,220 files | 32 s, 0.32 GB, 3 files |

An export reads and writes one file at a time, on one to two cores, with a peak of about 1.3 GB of memory.

## Backup and restore

```csharp
IBackupStore store = new LocalDirectoryBackupStore(@"E:\Backups\Databento");

CacheBackupReport backup = await new DatabentoCacheBackup(new CacheBackupOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    Store = store,
    StagingFolder = @"E:\Backups\Staging",
    Retention = BackupRetention.KeepLast(5),     // or BackupRetention.Calendar(12): this month's, then one a month
}).BackUpAsync(cancellationToken: cancellationToken);

CacheRestoreReport restore = await new DatabentoCacheRestore(new CacheRestoreOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    Store = store,
    StagingFolder = @"D:\Restore",
    InUseChecker = new MyServiceIsRunningChecker(),   // your ICacheInUseChecker, or null
}).RestoreAsync(backup.Name, cancellationToken);
```

A backup is one uncompressed tar of the whole cache root with a manifest of every file's size and SHA-256, read back before it goes into the store. A cache with more day files than `MaxBackupDayFiles` (10,000) is refused unless forced: compact it first.

A restore unpacks the backup into the staging folder and checks every file and the tar's hash before it touches the cache. Then it clears the cache as `ExistingFiles` says and moves the backup's files in. By default (`Keep`) it deletes the archive files and keeps the cache's own day files, since they are served first and may be downloads made after the backup. For a cache whose files can't be trusted, such as ones a faulty release wrote, `MoveAside` moves everything into `<root>.bak_<yyyyMMddTHHmmss>` beside it and `Delete` deletes everything; either way the backup lands in a clean root, and day files downloaded since the backup are bought again when next asked for. While it runs, `RESTORE_IN_PROGRESS` in the cache root keeps new cached clients, compactions, unpacks and backups from starting. Shut down the application that uses the cache before a restore: a running client is not seen, and it holds archive files open, which keeps the restore from moving folders on Windows. The restore refuses with an `InvalidOperationException`, before it touches anything, while an `ICacheInUseChecker` reports the application running, or while any archive file is open (it names them), as a running client keeps those it reads. That second check is best effort: it works on Windows, which refuses an exclusive open of a file another process holds, but not on Linux, which does not lock files, so there shut the application down or give the restore an `ICacheInUseChecker`. `DryRun` unpacks and checks a backup into `DryRunFolder` without touching the cache.

Backups go wherever an `IBackupStore` keeps them; `LocalDirectoryBackupStore` is a local or synced folder, holding each backup's tar beside its hash in `sha256sum`'s format, so `sha256sum -c 20261119T021530.tar.sha256` checks one without the package.

## Performance

Measured with the benchmark app in [`benchmarks/`](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) on synthetic data: 740 trading days of SPXW and SPY options (cbbo-1m) and MES futures (bbo-1m), 2,074,220 contract-days and 811 million records. The machine was an AMD Ryzen 9 3900X (24 logical cores) with 64 GB RAM and a Corsair MP600 PRO LPX NVMe SSD, on Windows 10, .NET 8 and Server GC. The app generates its data from a seed and never calls Databento; run it to get the same report for your machine. The [full report](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/benchmarks/report.md) has every pass, repeat passes, allocations and committed memory. It is one full run, its archive passes run again once the default budget became 2 GiB.

Reading one contract's day, first pass on a new client, with version 1.7.0:

| Cache | Order | Readers | Mean | p99 | Reads/s | Peak working set |
|---|---|--:|--:|--:|--:|--:|
| day files | random | 1 | 1.3 ms | 4.9 ms | 771 | 358 MB |
| day files | sequential | 1 | 0.8 ms | 3.7 ms | 1,199 | 346 MB |
| day files | random | 8 | 1.3 ms | 4.8 ms | 6,081 | 357 MB |
| day files | sequential | 8 | 1.4 ms | 5.3 ms | 5,700 | 374 MB |
| archive | random | 1 | 6.5 ms | 95.0 ms | 154 | 4,597 MB |
| archive | sequential | 1 | 1.9 ms | 3.2 ms | 526 | 3,653 MB |
| archive | random | 8 | 16.2 ms | 205.9 ms | 495 | 5,999 MB |
| archive | sequential | 8 | 19.1 ms | 275.6 ms | 418 | 6,571 MB |

Repeating the same reads on the same client, the archive served a random read in 1.7 ms with 1 reader and 3.5 ms with 8 (2,262 reads a second).

| Step | Time | Rate | Peak working set |
|---|--:|--:|--:|
| Compact 2,074,220 day files into 102 Parquet files, 17.88 GB to 10.08 GB | 19:12 | 1,800 files/s | 2.3 GB |
| Back up the archive: 103 files, 10.08 GB | 0:30 | 319 MB/s | 4.7 GB |
| Restore it | 0:24 | 396 MB/s | 1.6 GB |
| Unpack it back into 2,074,220 day files | 35:40 | 969 files/s | 5.2 GB |

The steps run one after another in one process, so a step's peak working set can include memory an earlier step left behind.

The restored archive (in the full run, before its archive passes were run again) and the unpacked day files were read again with the same queries, and every record matched what was generated: 8,000 reads of each.

Against 1.6 on the same data, a random read from day files went from 2.6 ms to 1.3 ms, as they are DBN rather than gzipped JSON, and from the archive from 62.7 ms to 6.5 ms: the default `ArchiveMemoryBudget` of 2 GiB keeps all 102 months of this archive open, where 1.6 kept 32 and reparsed a footer on most random reads. Compaction went from 32:52 to 19:12 and the archive from 13.0 GB to 10.1 GB, with row groups of 8,192 rows.

- **Day files are the fastest to read,** by 2 to 5 times against the archive with one reader, and by more with eight: readers of one archive file take turns on its single open reader (418 reads a second against 5,700 for day files). A random read of a month the budget closed opens its file and parses its footer again. See [#44](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/44) for an archive format built for reading a symbol-day, and [#41](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/41) and [#45](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/45) for why the Parquet archive will not get much faster.
- **The archive backs up and restores in seconds;** day files take far longer, since each is a tar entry of its own, checked and moved one by one.
- The operating system's file cache serves part of each first pass, so these are not cold-disk reads, and first passes over the archive vary from run to run with what the cache holds: sequential ones with 1 reader took 1.9 ms in this run and up to 3.0 ms in others. Synthetic quotes compress differently from real ones, 12.4 bytes a record in this archive.

## Logging

The client's, the compactor's, the unpacker's, the backup's and the restore's options each take a `Microsoft.Extensions.Logging` `ILogger`, so the package's decisions show in the host's own logs. Without one (the default, and `null`) nothing is logged; a line below the logger's level is never formatted.

```csharp
ILogger logger = loggerFactory.CreateLogger("Databento.Cache");

using CachedDatabentoClient client = new CachedDatabentoClient(new CachedDatabentoClientOptions
{
    Databento = new DatabentoOptions { ApiKey = Environment.GetEnvironmentVariable("DATABENTO_API_KEY") },
    CacheRoot = @"D:\MarketData\Databento",
    Logger = logger,
});
```

- **Information:** each download request to Databento (schema, dataset, the symbol or how many, the UTC days and window) and what came back (records, how many of the symbols had any, how long it took); a cached day a bypass replaced, with the cached and the new record counts; settled days served only up to the available end; batch jobs reused, priced, submitted, done and saved; a compaction's start and end, the archive format it recorded (3021), and the temporary files a stopped run left that it deleted; an unpack's start and end; each step of a backup and a restore; a compaction, unpack, backup or restore the caller canceled.
- **Debug:** each request served (symbols, range, cache mode); each symbol-day served from its day file or the archive (the file, the record count) or not cached; each save, a day file kept, a day served but not saved (not final, and why), empty days saved or not and why; a cached day a bypass kept, and why; an available end read after a refusal past it, and when it is read again; a wait for another request downloading the same days; each compacted group's files written, verified and published, or nothing to publish; a compaction delete tried again; each unpacked group's day files written and kept.
- **Warning:** a download from Databento that failed (with the exception), a symbology refusal and the request sent again with the listed symbols, or a refusal that cannot be resolved; a failed dataset range read for the available end; a failed condition read for the days about to be saved empty or replaced; a failed symbology lookup for empty days; a day file that cannot be parsed (deleted, or not deleted) or read; a batch job that could not be saved; a compaction refused (a restore in progress, `cache.lock` held, no `metadata.json`), a compaction file left for the next run, an orphan archive file kept, an unreadable day file, suspect days; an unpack refused, archive files an unpack could not delete; a backup or restore refused, left staging files deleted, old backups that cannot be deleted; a day served but not saved, as its records cannot be written as DBN (1031); a client opened with the obsolete JSON transport (1032).
- **Error:** an unreadable archive file (also raised as `ArchiveFileUnreadable`), a compacted group that failed or did not verify, a group that failed to unpack, a compaction, unpack, backup or restore that failed (with the exception).

Event ids are stable: 1000s the cached client, 2000s its batch jobs, 3000s the compactor, 4000s the backup, 5000s the restore, 6000s the unpacker. Counts, symbols, days and paths are logged, never prices or sizes. The rendered message formats days, times and amounts with the invariant culture; structured sinks get the raw values.

**A logger's methods shall not throw** (`Log`, `IsEnabled`, `BeginScope`). The package nevertheless catches and drops anything a logger throws, so a failing logger loses its lines but never changes what the cache serves or writes. A logger is called from several threads at once (concurrent client requests, parallel compaction groups), so it must be thread-safe, as the `Microsoft.Extensions.Logging` loggers are.

## License

MIT
