# The cached client

How `CachedDatabentoClient` decides what to download, what to save and what to serve. The [README](../README.md#the-cached-client) has the quick start.

## Methods and days

- **Methods:** cbbo-1s, cbbo-1m, bbo-1s, bbo-1m, tcbbo, tbbo, trades, ohlcv-1s, ohlcv-1m, ohlcv-1h, ohlcv-1d, statistics, imbalance and status, async and sync, for one symbol or several. They take the client's arguments plus a `CacheMode`, and return the client's record interfaces (`ICbboRecord`, `ITradeRecord`, ...) in time order. For several symbols, only the symbol-days the cache lacks are downloaded, at most 2,000 symbols a request (`MaxSymbolsPerRequest`).
- **Market by order:** `StreamMboAsync` streams mbo, for one symbol or several merged by `ts_recv`, a tie in the order given, so a front-month day of several GB is never held whole: a cached day is read a slice at a time, from its `.dbnday` file or the month's DbnPack (a Parquet month gives the day whole), and a day not cached is downloaded, one symbol-day per request, straight into its `.dbnday` file and then read from there. `GetMboAsync` returns the same records gathered into one array, a front-month day being several GB as one. For symbol by symbol, call the one-symbol overload for each symbol: it holds one slice instead of one per symbol.
- **Days:** a record's day is the UTC date of the timestamp Databento filters a range on: `ts_recv` where the schema has one, else `ts_event`. A day with records is saved once it has ended plus `SettleDelay` (30 minutes by default, 15 minutes to 24 hours); a newer day is served but not saved, so with a live license, which serves today about 15 minutes behind real time at no cost, every request reaching into today downloads it again until it settles. A symbol's download covers its first to its last missing day in one request, so ask for runs of days rather than scattered ones; mbo is downloaded a symbol-day per request.

## Cache modes

- **`CacheMode.Use`**, the default: each symbol-day from its day file, else from the archive, else downloaded and, once [final](#methods-and-days), saved as a new day file.
- **`CacheMode.CacheOnly`**: serves what the cache holds and never asks Databento anything; a missing symbol-day throws `NotCachedException`, naming them. Use it to work from a restored backup at no cost, or while Databento should not be reached.
- **`CacheMode.Bypass`**: downloads the days again, serves the download, and replaces a cached day once it is settled and its condition is `available`, whatever the record counts, so a cached day holding duplicates is corrected. `BypassMissAction` says what happens to a cached day Databento now answers with no records.

## Errors

- **`NotCachedException`** means the cache does not hold a symbol-day the call needed and was not allowed to download it: `CacheOnly`, or a reader or offline client. It names the symbol-days.
- **`IOException`** never means a day is missing. The cache could not be read or written just then:
  - a month folder could not be listed;
  - a day file could not be saved;
  - a cache file another process holds open without sharing it, such as an antivirus scan of a file compaction just wrote, an indexer or a backup tool, was still held after 750 ms of tries.

  The last is temporary: the same call can be tried again once the other process lets go. Before 1.10 such a file was read as not cached, so `CacheOnly` threw `NotCachedException` and `Use` downloaded the day again.

## Owner and readers

A cache has one owner: the process that downloads into it. Other processes may read it beside the owner. `CachedDatabentoClientOptions.Role` says which a client is:

- **`CacheRole.Owner`**, the default, works as described on this page. While it is open, it holds `owner.lock` in the cache root, opened with no sharing, and it creates the root for it if needed, so an owner needs a root it can write: open a read-only copy as a reader (of a cache at version 2, as a reader refuses version 1; see below). A second owner of the same root, in this process or another, fails when it opens with an `InvalidOperationException` naming the file. Otherwise both would pay for the days the first one is downloading. The lock is released when the owner is disposed, or by the operating system when its process dies; on Linux a killed process leaves the file behind unlocked, and the next owner takes it. Dispose an owner before opening the next one on its root: one left to the garbage collector holds the lock until it is finalized. A file system that takes no locks, such as some network mounts, does not keep two owners apart. The lock is separate from `cache.lock`, which compaction, unpack, backup and restore hold for a run. A backup leaves `owner.lock` out. A restore holds `owner.lock` itself while it runs, as it replaces the cache: it refuses to start while an owner is open, and an owner opening during it fails, saying a restore is in progress.
- **`CacheRole.Reader`** serves what the cache holds and writes nothing to it:
  - **Every call reads as `CacheOnly` does**, `Use` (the default argument) and the `IDatabentoTimeseriesClient` calls included. A missing symbol-day throws `NotCachedException`, and nothing is downloaded. `Use` cannot be refused here: it is every call's default argument and the mode the interface calls pass, so a call written without a mode would fail.
  - **`CacheMode.Bypass` throws** `InvalidOperationException`, since it always downloads.
  - **The calls that save days throw** `InvalidOperationException`: `EnsureCachedAsync`, `RunBatchJobAsync` and `IngestBatchFolderAsync`, in every form.
  - **It never writes `metadata.json`.**
  - **A day file that cannot be parsed is kept**, where an owner deletes it and downloads the day again.
  - **It needs an API key**, as the owner does, and fails when it opens without one. The key serves only the metadata and symbology pass-throughs, which touch no cache data; a reader creates no download client.
  - **It takes no lock**, so any number of readers open beside the owner and beside each other.
- **`CacheRole.Offline`** reads exactly as a reader does, but makes no call to Databento at all, for a machine with no key or no connection. `Databento` may be `null` or have no key, and a key given is ignored: an offline client creates no Databento client. The metadata and symbology calls throw `InvalidOperationException`, saying the client is in Offline mode. Like a reader, it takes no lock.

## Empty days and the condition guard

- **Empty days:** by default (`EmptyDayPolicy.CacheWhenNotListed`) a day with no records is saved as empty only when Databento's free symbology lookup confirms the symbol was not listed that day, and its condition is `available`. An empty answer for a listed symbol, such as a weekend, is served but not saved.
- **The condition guard:** Databento serves only the days it has published, so a day with records is saved whatever its condition. The two saves an outage could make wrong are guarded: an empty day is saved (under any `EmptyDayPolicy`, and as a `BypassMissAction.Replace`), and a `Bypass` download replaces a cached day, only when Databento's condition for the day is `available`, or it lists none for the day but does for a later one, as for a weekend. Otherwise the day is served as downloaded and not saved, and a cached file is kept. The conditions are read once per download request, only for the days about to be saved this way, and a day found `available` is never asked about again; a failed read saves none of them and is logged, never thrown.

## Days past the available end

A download goes straight to Databento, with no metadata read before it, and one that returns records for every day it asks for reads none after it either. The exceptions are a `Bypass` over cached days, and the free symbology lookup that a symbology refusal or an empty day under `CacheWhenNotListed` still makes.

The cache asks for whole UTC days, so a request for today ends at tomorrow 00:00, past the available end, and Databento refuses it (`DataEndAfterAvailableEnd`, or `DataStartAfterAvailableEnd` for a request starting at or past the end). The cache then reads the dataset range once, cuts the request at that schema's end and sends it once more; if that is refused too, or the range cannot be read, the refusal propagates. The end is remembered until the next line of the `AvailableEndRefreshInterval` grid on the UTC clock (15 minutes by default, dividing a day evenly: an end read at 00:20 is used until 00:30), and every request past it meanwhile is cut before it is sent.

- **`AvailableEndRefusal.ServeEmpty`**, the default: the days a cut leaves out are served up to the end, empty past it, and not saved. A settled day among them is logged at Information, so a backtest sees it.
- **`AvailableEndRefusal.Throw`**: the call throws the client's `DatabentoHttpException` once the days before the end are saved; for a request cut at a remembered end, a 422 of the same case naming that end.

Every other refusal (a schema not fully available, no license, ...) throws each time, and nothing of the refused request is saved. `CheckAvailabilityFirst = true` reads the dataset range and the conditions of the days not yet known final before each download instead: the request is cut at the available end, days past it are served empty, and only days whose condition is `available`, or that have none listed, are saved.

## Hydrating the cache

`EnsureCachedAsync(dataset, schema, symbols, startUtc, endUtc)` makes sure the cache holds a range's symbol-days and returns no records: it hydrates the cache ahead of the reads that will need it. It finds the cached ones by day file name and the archive's index, reading no record, and downloads the others as a `Use` call would, in as few requests as `MaxSymbolsPerRequest` allows, under the same saving rules and `AvailableEndRefusal`, keeping nothing in memory once saved. Mbo is downloaded as `StreamMboAsync` downloads it, one symbol-day per request straight into its `.dbnday` file, and none is read back. Its `EnsureCachedReport` counts the symbol-days found cached, saved, past the available end and not settled, and lists those the cache still lacks, so a host hydrating the cache for many symbols logs one line and knows which are there.

To follow a long hydration, pass an `IProgress<EnsureCachedProgress>` (an overload, and `EnsureCached` for the synchronous form). It is told once the cache is searched and again as each download request's symbol-days are done. A report carries `SymbolDayCount`, `FoundCachedCount`, `ToDownloadCount`, `SymbolDaysDone`, `PercentDone`, `Elapsed` and `EstimatedRemaining`. The percent and the estimate go by the symbol-days to download, as the cached ones cost no download. A handler that throws loses its report and changes nothing. The estimate goes by the symbol-days of the last 200 downloads, or last two minutes when they took less, the recent pace.

## Downloading only what is missing

Every call under `CacheMode.Use`, for one symbol or thousands, and `EnsureCachedAsync`, first looks for each of its symbol-days in the cache: the day file, else the archive. Only the symbol-days it does not find are downloaded, so a call over a range that is mostly cached buys only the gaps, and a call over a range wholly cached sends nothing to Databento. `CacheMode.Bypass` skips the cache and downloads every day it asks for.

### Asking for the same days at once

Within a process, a symbol-day is downloaded by one call at a time. Each call claims the symbol-days it is about to download, per cache root, dataset, schema, symbol and day, and every client of the process on that cache root shares the claims:

- **A call that finds a day claimed by another call waits for that call to finish,** then reads the day from the cache, so the day is downloaded once, however many calls ask for it. Event 1007 logs the wait at Debug.
- **If the other call did not save the day,** because it is not settled, is past the available end or failed, the waiting call claims it and asks Databento for it itself.
- **Under `CacheMode.Bypass` a waiting call downloads the day again** rather than reading it, as a bypass asks.

**A cache has one owner: the process that downloads into it.** Downloads are not coordinated between processes, so a second owner of a cache root fails when it opens (see [Owner and readers](#owner-and-readers)). Other processes read the cache as readers, which never download.

## Batch jobs

`RunBatchJobAsync(dataset, schema, symbols, startUtc, endUtc, maxCostUsd)` hydrates the cache through Databento's batch jobs, for ranges too large for the time-series calls:

1. **What is missing.** For each symbol, it finds the days the cache already holds, by day file name and the archive's index, reading no record, and counts them as already cached.
2. **Final days only.** It keeps the missing days Databento lists as final and leaves the others out of the jobs, for the time-series calls to fetch once they are final. The report lists the days left out.
3. **Runs of missing days.** It splits each symbol's missing days into runs of consecutive days, so a cached day between two missing ones is not bought again. Symbols with the same run share a job query, at most `MaxSymbolsPerRequest` to a query.
4. **Jobs already on the account.** A job that covers a query is used instead of a new one: one from the last 31 days, queued, running or done and not about to expire, whoever submitted it, this process, another one or any other tool. Its files are downloaded at no cost.
5. **The price first.** Databento prices every new query. If the total is above `maxCostUsd`, it throws `BatchJobTooExpensiveException` and submits nothing.
6. **Submit, wait, save.** It submits the new jobs, waits for them, downloads their files and saves each final symbol-day as a day file. A day file already there is kept. When a submission gets no answer (the connection drops or it times out), Databento may have created the job all the same. So it looks through the account's jobs every 10 seconds for up to a minute: a job that covers the query is used, and only when none shows up is it submitted again, three times at most. If the last of those listings gets no answer either, it submits nothing again and throws an `IOException` saying that it is not known whether the submission reached Databento, with the submission's error inside; the next call reuses the job if it exists. A job Databento lists later than that is bought again, which `BatchReport` does not show and which can take the cost above `maxCostUsd`. A submission Databento refuses is not repeated.

In the process that owns the cache, one batch runs at a time, and a second waits for the first, so it finds the days the first saved and buys none of them again. `BatchReport` names the jobs submitted and reused and the cost, counts the symbol-days saved, saved empty and already cached, and lists the days left out.

`IngestBatchFolderAsync(path)` saves a batch download folder you already have, made by any tool, under the same rules: a symbol-day already cached is kept. The folder needs the `metadata.json` and `condition.json` Databento puts in it. Its `manifest.json` is checked first: every file it lists must be there at its size and SHA-256, `metadata.json`, `condition.json` and `symbology.json` among them, and every data file there must be listed, or the folder is refused before any day is saved. A folder split by size needs the manifest, since nothing else tells a part of a day missing. A folder of whole-day files can go without one, but then nothing tells a missing file: its days are left uncached, or saved as empty under `EmptyDayPolicy.CacheAlways`, so keep the manifest with the folder. Only days that have settled by the client's clock, their end plus `SettleDelay` past, are saved, as the time-series calls take a day, so a folder holding today never saves it; such a day is in `DaysLeftOut`.

An mbo batch file is not read whole, however the folder is split, by symbol or not, by day, week, month or none, or by size. Each data file, or each group of files split by size, is read once as a stream, and its records are spilled in the order read into a scratch file per symbol-day under `BatchDownloadFolder`. Once the file or group is read, each scratch file is written into its `.dbnday` file, one at a time, and deleted. Memory holds about one 15-minute slice of records and at most 512 more per symbol-day of the file or group, with a scratch file open for each, and no day is saved before all its records are read: a file that cannot be read saves no day of it. The scratch files take as much room as the group's records as uncompressed DBN. A process that ends mid-ingest can leave its spill folder behind; each mbo ingest first deletes the spill folders under `BatchDownloadFolder` last written more than a day ago.

Both take an `IProgress<BatchProgress>` in an overload, with `RunBatchJob` and `IngestBatchFolder` for the synchronous forms. A report names its `Phase`, one of three `BatchPhase` steps:
- `WaitingForJob`: told at each poll of a job Databento runs, with Databento's own percent, 0 until it gives one (a queued job has none).
- `DownloadingFiles`: told as the job's files start downloading, about a hundred times while they download, and after each file. It goes by `BytesDone` of the `PlannedBytes` Databento lists for them.
- `SavingDayFiles`: told as the saving starts and after each data file is read, by `FilesDone` of `FileCount`.

`JobId`, `JobNumber` and `JobCount` say which job a step is for; a folder ingested on its own has only the saving step, with no job. `PercentDone` is the step's own. There is no estimate of the whole, since Databento's queue and running time are not known ahead. A handler that throws loses its report and changes nothing.

## Interfaces

`CachedDatabentoClient` is an `ICachedDatabentoClient`, whose calls take a `CacheMode`, and an `IDatabentoTimeseriesClient`, the Databento client's own interface, whose calls read the cache (`Use`, which a [reader](#owner-and-readers) serves as `CacheOnly`). Code that takes an `IDatabentoTimeseriesClient` takes the cache or either Databento client, chosen by configuration; code that needs `Bypass` or batch jobs takes an `ICachedDatabentoClient`, and tests can hand either a fake.

An implementation of either writes only the 15 async calls for several symbols and `StreamMboAsync`, with a `CacheMode` for `ICachedDatabentoClient`: the client's own calls are bridged to those with `Use`, and extension methods add the one-symbol and synchronous forms. Two differences from the Databento clients: the cache refuses `ALL_SYMBOLS`, as it needs the raw symbols, and the interface's calls for schemas the cache does not hold, mbp-1, mbp-10, cmbp-1 and definition, throw `NotSupportedException` and ask Databento nothing.

## Unreadable archive files

An unreadable archive file raises `ArchiveFileUnreadable`, for the host to alarm on. Meanwhile the days only that file holds are downloaded again, and the file is left in place for you to restore or remove.

A day's read from a file already open that the disk fails is not taken for an unreadable file: the file is opened again and the read tried once more, and a second failure throws the `IOException` to the caller rather than downloading the day again. A `CacheMode.Bypass` whose cached copy cannot be read, the disk failing or another process holding the file, throws the same way and saves nothing: try it again once the file reads.

## Choosing the options

The defaults suit a backtest or research host. Change one when its row describes you:

| Option | Default | Change it when |
|---|---|---|
| `SettleDelay` | 30 minutes | Your license serves a UTC day right after midnight and you want more margin for Databento to finalize it before it is saved for good (up to 24 hours), or less (down to 15 minutes, how far a live license's data trails real time, which leaves no margin if Databento runs late). A day with records is saved without a condition check, so this delay is what keeps a just-ended day from being locked in incomplete. |
| `AvailableEndRefusal` | `ServeEmpty` | Your code must tell "not published yet" from "no data": `Throw` makes a range past the available end throw instead of coming back empty. With `ServeEmpty`, watch the Information log, which names any settled day served empty. |
| `AvailableEndRefreshInterval` | 15 minutes | You need a newly published day sooner after Databento publishes it (shorter), or want fewer range reads (longer). It must divide a day evenly. |
| `CheckAvailabilityFirst` | `false` | You prefer a metadata read before every download over an occasional refused request, or want only `available` days saved. It costs up to two metadata calls per download, which a burst of downloads can find rate-limited. |
| `EmptyDayPolicy` | `CacheWhenNotListed` | `CacheAlways` saves every settled empty day whose condition is `available`, so weekends and quiet contracts are never asked for again; `Never` saves no empty day. |
| `ArchiveIndexMemoryBudget` | 2 GiB | The host is short of memory (smaller), or your reads range over more group-months than its indexes hold (larger). It bounds the archive files' indexes, not the open files: the benchmark's real cache of 77 DbnPack files takes 7.5 MB of indexes in all. Files are kept open apart, up to `MaxOpenArchiveFiles`, each closed after one to two minutes without a read. |
| `MaxOpenArchiveFiles` | 512 | The host may hold fewer open files than the operating system's limit allows (smaller), or reads range over more than 512 archive files at once and the limit is higher (larger). |
| `OpenParquetFileMemoryBudget` | 2 GiB | A Parquet archive: the host is short of memory (smaller), or your reads go back and forth over more group-months than it keeps open (larger). Each open Parquet file keeps its footer and the row group it last decoded, about 50 MB for a month of SPXW options. A DbnPack archive takes nothing from it. |
| `MaxSliceDecodesPerRead` | 4, or the processor count when there are fewer | A DbnPack archive keeps a 1-second schema's day in 15-minute slices, and one read decodes and parses up to this many of them at once. Many reads run at once already (smaller, down to 1), or a host reads few whole 1-second days at a time on many cores (larger). A read of part of a day decodes only the slices it covers. |
| `Role` | `Owner` | The process only reads a cache another process downloads into: `Reader` never downloads or writes, and its API key serves only the metadata and symbology calls. `Offline` reads the same way with no key and no call to Databento. |
| `MaxSymbolsPerRequest` | 2,000 | You want smaller requests, for example to spread a large download over more, shorter calls. |
