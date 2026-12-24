# Benchmarks

A console app that measures the cache on your own machine: writing day files, reading a contract's day, or an hour of an order book's, from day files and from the archive, in Parquet or DbnPack, compaction, backup, restore and unpacking the archive back into day files. It runs on **synthetic data** by default: every quote is generated from a seed in `benchmark.json`. It can also run on [a copy of a cache you already have](#on-your-own-cache). Nothing is downloaded and no step calls Databento, so it costs nothing and needs no API key.

## What it generates

Each weekday from `StartDate` to `EndDate` (there is no holiday calendar), for each instrument:

- **Options** (`"Kind": "Option"`, OPRA `cbbo-1m`): calls and puts on `2 × StrikesPerSide` strikes around the money, for the next `Expirations` trading days, so a contract is quoted on several days, as real options are.
- **Futures** (`"Kind": "Future"`, CME `bbo-1m`): the next `Expirations` quarterly contract months, e.g. `MESZ6`.
- **Futures' order books** (`"Kind": "FutureMbo"`, CME `mbo`): the same contract months, each day a stream of orders added, cancelled, modified, traded and filled a few ticks from a wandering price, saved as `.dbnday` files as the cache saves an mbo download. They have the shape of an order book's records, not a book that adds up.

Each contract-day has `RecordsPerDay` records, one a minute from `FirstMinuteUtc`, or for an order book spread evenly from `FirstMinuteUtc` to the end of the day. The prices follow a seeded random walk; they look like quotes but are not market data. The shipped `benchmark.json` generates SPXW, SPY and MES quotes and ES's order book, 200,000 records a day, from 2024-01-01 to 2026-10-30: about 2.07 million contract-days and 959 million records, 148 million of them mbo.

## Running it

```bash
dotnet build benchmarks/Databento.CSharpApiClient.Caching.Benchmarks -c Release
cd benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/bin/Release/net8.0
./Databento.CSharpApiClient.Caching.Benchmarks all --settings benchmark.json
```

Set `WorkFolder` first: everything is written under it. With the shipped settings and `ArchiveFormat` set to `DbnPack`, `all` took 152 minutes with 3.0.0 on the machine in [its report](../results/3.0.0-dbnpack.md), and at its end the work folder held the compacted cache and the backup, 9.7 GB each, beside the unpacked copy, 19 GB of day files and more on disk, as each file takes at least a cluster. With a Parquet archive it was last run with 1.10.0, before ES's order book was added: 92 minutes, and 10 GB each for the cache and the backup. Excluding the folder from antivirus scanning makes the day-file steps much faster, since every file written or read is otherwise scanned.

### The mini suite

`benchmark-mini.json` measures the same things in under 45 minutes, for a before-and-after of a change while it is worked on; the full suite is for the numbers a release states. It keeps the four instruments and the queries but covers 12 months, with SPXW on 60 strikes a side instead of 100: about 521,000 contract-days, a quarter of the full suite's. It has 48 group-months, all of whose indexes the default `ArchiveIndexMemoryBudget` keeps. With 2.4.0 it took 41 minutes on the machine in [its report](../results/2.4.0-mini-mbo.md), Windows' scheduled defragmentation overlapping the end of it, and at its end the work folder held the compacted cache and the backup, 3.4 GB each, beside the unpacked copy, 5.0 GB of day files and more on disk. With 1.7.0, before ES's order book was added, it took 16 to 18 minutes.

```bash
./Databento.CSharpApiClient.Caching.Benchmarks all --settings benchmark-mini.json
```

Its numbers compare with another run of the mini suite on the same machine, not with the full suite's: its month files are smaller, and so are their footers.

`all` runs these steps in order. Each can also be run alone, and each saves its results under `WorkFolder/results/<run>`:

| Step | What it does |
|---|---|
| `seed` | Writes every contract-day as a day file, the way the cache saves a download. A day file already there is kept, so an interrupted seed resumes. |
| `query` | Reads symbol-days through `CachedDatabentoClient` in `CacheMode.CacheOnly`, one call per contract-day: in random order, then in runs of up to 200 neighboring contracts of one day (calls and puts in strike order, expiration by expiration), with each of `QueryParallelism` concurrent readers. An order-book schema is read instead an hour at a time through `StreamMboAsync`, its records counted as they come and not kept, as a front-month day is several GB: `OrderBookQueries` hours a pass (200 by default), picked at random among the 24 UTC hours of its symbol-days, then in runs of consecutive hours of one symbol-day through its last, each checked against the day cut to the hour, one hour at a time. From day files and DbnPack the client reads only the slices an hour covers; from a Parquet archive it reads the hour's whole day, several GB for a front month. Run before `compact` it reads day files; run after, the archive. `ArchiveMemoryBudgetMiB`, when set, is the client's `ArchiveIndexMemoryBudget`, in MiB. |
| `compact` | Runs `DatabentoArchiveCompactor` with `MaxParallelGroups`. `ArchiveFormat`, when set (`Parquet` or `DbnPack`), is the compactor's `ArchiveFormat`; the shipped settings leave it unset, so the archive is Parquet. |
| `rebuild` | Runs `DatabentoArchiveCompactor` in `CompactionMode.Rebuild` on the compacted cache, rewriting every group-month with the current settings, and reports the months rewritten and the size before and after. `ArchiveFormat`, when set, converts as it rebuilds. Not part of `all`. |
| `backup` | Backs the cache up with `DatabentoCacheBackup` to `WorkFolder/backups`. |
| `restore` | Restores that backup into `WorkFolder/restored`, which must be empty. |
| `verify` | Runs the queries against the restored cache. |
| `unpack` | Unpacks the restored cache's archive back into day files with `DatabentoArchiveUnpacker` and `MaxParallelGroups`. |
| `unpacked` | Runs the queries against the unpacked cache: day files again, as unpacking wrote them. |
| `export` | Exports the cache to Parquet with `DatabentoCacheExport` three times, into `export/` under the work folder: the whole cache by month, by day, and its first month alone. Not part of `all`. |
| `report` | Writes `report.md` into the run's results folder from its saved results. |

Every long step prints a progress line every 10 seconds. `seed` prints the day files written and its own rate. `compact`, `rebuild`, `unpack`, `export`, `backup` and `restore` print the percent and the time left that the package's `Progress` reports, by the bytes each reads, with the group or step it is in.

### Runs

Each run keeps its results and report in a folder of its own, `WorkFolder/results/<run>`, so earlier runs stay to compare with. `all`, `seed` and `import` start a new run, named by its UTC start time (`20261128T192321`); any other step adds to the latest run, by name; `--run <name>` names the run to start or add to, and `report --run <name>` writes an earlier run's report again.

The cache, backups, staging and restored copy are one run's data, not kept: `all` refuses a `WorkFolder` that holds them, so an earlier run's data is never measured as this one's, and `all --clean` deletes them first, keeping every run's results. A `WorkFolder` used before runs were kept has its results directly in `results`, which no run reads.

To measure a cache kept as day files instead, run `seed`, `query`, `backup`, `restore`, `verify` and `report` one at a time in a new `WorkFolder`, leaving out `compact`. The day files, the backup's tar and the restored copy then take about three times the day files' 19 GB at the peak, and backing up and restoring 2 million day files takes hours, as each is a tar entry of its own. [`benchmarks/results/`](../results) holds the reports of each release measured, a page per data set and archive format, and [docs/performance.md](../../docs/performance.md) shows the current release's and compares them with earlier ones.

Every query step also checks every field of each read against the records the generator makes for it, in a pass outside the timing, and fails if any differ. The data and the queries come from `Seed`, so two runs with the same settings generate and read the same records.

The app runs at below-normal priority with Server GC, so other work on the machine keeps its share. The query timings include the operating system's file cache: the first pass on a new client may find files the previous pass read.

## On your own cache

Synthetic random-walk quotes compress and read differently from real ones, so the app can measure a cache of real data instead. Name it with `SourceCache` and leave out `StartDate`, `EndDate` and `Instruments`, which the cache answers:

```json
{
  "WorkFolder": "D:\\CacheBench",
  "SourceCache": "D:\\MarketData\\Cache",
  "MaxParallelGroups": 8,
  "RandomQueries": 2000,
  "SequentialQueries": 2000,
  "QueryParallelism": [ 1, 8 ],
  "Seed": 20261127
}
```

The source may hold day files, archive files or both, of any schema the cached client serves; it is only read, so its owner can keep it open, but not while a compaction, an unpack or a backup runs on it, which `import` refuses. The work folder must lie outside it, and it outside the work folder. `all` then runs `import` in place of `seed`:

| Step | What it does |
|---|---|
| `import` | Copies the source into `WorkFolder/reference`, leaving out its locks, unpacks any archive file in that copy into day files with `DatabentoArchiveUnpacker`, and copies the reference into `WorkFolder/cache`, which the steps after it measure. |
| `transport` | Sends historical responses from the reference's day files two ways, on one core: as one DBN stream compressed whole with zstd at each of `TransportLevels` (3, 9 and 19 by default), and as DbnBlocks, each symbol-day cut and encoded as compaction writes it, under each `DbnBlockEncodingChoice`. It also sends what a cache stores, as it is, with no work on the server: the reference's day files, each a symbol-day's DBN compressed whole, its header and metadata included, which every other form leaves out, and, when the run's cache was compacted to DbnPack (`ArchiveFormat` set, `compact` run before `transport`), the blocks compaction stored, read from the cache's files; the client decodes them and keeps the records in the window asked for, so an hour of a whole-day unit sends the whole day. For an hour of a schema stored a day to a unit it also sends each cut on the server: the day files and the stored blocks decoded, kept to the hour and encoded again, the server's decode, cut and encode timed. It checks what a server could price each stored response at without decoding: the stored blocks' records from the DbnPack index, and the DBN size each day file's zstd frame states. For each dataset and schema it sends up to `TransportResponses` (1,000 by default) responses of each shape: one whole UTC hour of a symbol's day, picked among the hours it has records in, a symbol's day, a symbol's month, and, for options of a 1-minute or longer schema, a root's whole chain on a day. It times each encode and decode, checks every response decodes to exactly its records, and the report gives each shape a table of a response's mean bytes, encode and decode times and send time at 100 Mb/s and 1 Gb/s, and a table of its combined delivery, the server's encode, the send and the client's decode added, none including reading the records from disk, and a *Sent as stored* table of the stored and cut models, with how much of what each sent the client dropped and how each is priced. An order-book schema is left out, as a response of a day of it is several GB in memory at once. Not part of `all`. |

The other steps run as on generated data, with two differences:

- **Each schema has its own passes.** A second's data reads far slower than a minute's, so the query passes run once for each dataset and schema of the cache, and the report gives each its rows. A random pass picks symbol-days anywhere in the schema's data; a sequential one reads runs of up to 200 symbols of one day in name order, which for options is root, expiration, call or put, then strike. An mbo pass reads hours of its symbol-days, as on generated data, each checked against the reference's day cut to the hour.
- **Reads are checked against the reference.** Every record read is compared, value by value, with the symbol-day's day file in `reference`, read directly rather than through the cache. Where the source held archive files, those day files are what the unpacker wrote from them.

The report describes the cache by dataset and schema: its symbol-days, days, first and last day. The work folder holds the cache twice, as the reference and as the cache measured, both day files, beside the backup and the restored copy. The settings and the work folder stay on your machine: the data is yours. The report holds none of its records, only the run's timings and counts and the cache's datasets, schemas and date ranges, so it can be shared if you choose.

`seed` refuses settings with `SourceCache`, and `import` settings without it.

## Express A/B of a change

A single run's read times move by 10 % or more from one run to the next, more than many changes gain or lose, so one run of each build cannot tell them apart. [`benchmarks/express`](../express) compares two builds on your own cache in about 12 minutes, so a change can be measured while it is worked on.

`express.ps1` (PowerShell 7) runs the builds in the order before, after, after, before. For each format (DbnPack by default, `-Formats DbnPack,Parquet` for both), a run imports the source cache into a work folder of its own, compacts it and reads the archive. It reads the day files once, after the first format's import.

A pass is 300 random and 300 sequential reads, at 1 and 8 readers. As each build runs twice, its own run-to-run spread is the noise floor, never below 3 %. `compare-express.py` gives one row per step, format, schema and pass, with the change, the noise and a verdict: faster, slower or within noise. It fails if any read differs from the reference.

Publish each build into a folder of its own, from a checkout of the commit to measure:

```bash
dotnet publish benchmarks/Databento.CSharpApiClient.Caching.Benchmarks -c Release -o <apps>/<build>
```

Then compare them:

```powershell
./express.ps1 -Before <apps>/main -After <apps>/change -Source <your cache> -WorkRoot <work folder> -Name main-vs-change
python compare-express.py <work folder>/main-vs-change
```

`express.ps1` refuses to start while another benchmark runs, and keeps only each run's results, deleting its data. With DbnPack alone it took about 12 minutes on a cache of a few hundred symbol-days of quotes, about 24 with both formats.

A verdict is about the builds on this cache and machine, not a number for a release, which the full suite gives. About one row in two dozen is a false "faster" or "slower", so a single row past the noise by a few percent is not a finding. Run it on an idle machine: other load moves the times more than most changes do.
