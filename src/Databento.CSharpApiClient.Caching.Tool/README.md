# databento-cache

The disk cache of [Databento.CSharpApiClient.Caching](https://www.nuget.org/packages/Databento.CSharpApiClient.Caching) from the command line: inspect and verify a cache, read a symbol's cached records as JSON, CSV or DBN, export the cache as Parquet, compact and unpack it, back it up and restore it, without writing a host program. It never downloads and needs no API key.

Not made or endorsed by Databento. It uses only the library's public API, released with it at the same version.

```
dotnet tool install --global Databento.CSharpApiClient.Caching.Tool
databento-cache --help
databento-cache <command> --help
```

Already installed? This brings it to the latest version:

```
dotnet tool update --global Databento.CSharpApiClient.Caching.Tool
```

It needs the .NET 8 runtime or later.

## Finding the cache

Every command works on one cache root: `--cache-root`, else the `DATABENTO_CACHE_ROOT` environment variable, else the current folder or the nearest folder above it that holds the cache's `metadata.json`. Set `DATABENTO_CACHE_ROOT` once and every command finds the cache from any folder.

## Options every command takes

| Option | Default | What it does |
|---|---|---|
| `--cache-root` | see above | The cache's root folder. |
| `--json` | | Write the report as JSON, the library's report object as it is. For `show`, write the records as JSON lines. |
| `--quiet`, `-q` | | Write no progress to the error output. |
| `--help`, `-h` | | List the command's arguments and options. |

## Using it while the cache is in use

The application that owns the cache, the cached client holding `owner.lock` in its root, can keep running through `info`, `verify`, `show`, `export`, `compact` and `backup`: compaction replaces a file only once its new form is written and checked, so a reader always finds the old version or the new one. Stop it for `unpack`, which does not check, and for `restore`, which refuses while it runs. `verify`, `compact`, `unpack`, `backup` and `restore` hold `cache.lock` in the root while they run, so one of them is refused while another runs on the same cache.

## Commands

### info

| Option | Default | What it does |
|---|---|---|
| `--backup-folder` | | A folder of backups to list too. |

Every command also takes `--cache-root`, `--json`, `--quiet` and `--help`: see [Options every command takes](#options-every-command-takes).

What the cache holds and what state it is in: its format version and archive format, then for each dataset and schema the symbols, symbol-days and date range, the day files and archive files and their sizes. It says when a restore is in progress or `owner.lock` is there. It reads file names and archive indexes only, takes no lock and changes nothing. With `--backup-folder` it lists the backups there too.

As text, each schema is written as soon as it is read, and the format, state and total at the end; a progress line goes to the error output each time another percent of the month folders is read. `--json` writes the whole report at the end.

```
# What is in the cache that DATABENTO_CACHE_ROOT names
databento-cache info

# Another cache, with the backups kept for it
databento-cache info --cache-root D:\cache --backup-folder E:\backups
```

### verify

| Option | Default | What it does |
|---|---|---|
| `--dataset` | every dataset | The only dataset read, e.g. `OPRA.PILLAR`. |
| `--schema` | every schema | The only schema read, e.g. `cbbo-1m`. |
| `--first-day` | the earliest | The first UTC day read, yyyy-MM-dd. |
| `--last-day` | the latest | The last UTC day read, yyyy-MM-dd. |
| `--counts-only` | | Read only each day file's zstd header and each archive file's index, no record: fast, but a bad block is found only without it. |
| `--backup-folder` | | A folder of backups, each read whole, every part of a split one, and checked against its SHA-256 and its manifest too. |
| `--max-parallel-folders` | 1 | How many month folders are read at once. |

Every command also takes `--cache-root`, `--json`, `--quiet` and `--help`: see [Options every command takes](#options-every-command-takes).

Reads every day file and the files of each archive's current version, decodes every record, and reports each file that cannot be read, holds records of another symbol or day, or holds other counts than its index says. `--counts-only` reads only each day file's zstd header and each archive file's index: fast, but a bad block inside a file is found only without it. `--dataset`, `--schema`, `--first-day` and `--last-day` narrow what is read, and `--backup-folder` reads each backup there, every part of a split one, and checks it against its SHA-256 and its manifest. It changes nothing, and is refused while a restore is in progress. Exit code 4 means it read everything but some files failed; the report names them.

```
# A quick check of the whole cache
databento-cache verify --counts-only

# Every record of one schema for one month, after a disk scare
databento-cache verify --dataset OPRA.PILLAR --schema cbbo-1m --first-day 2025-09-01 --last-day 2025-09-30

# The backups, each against its SHA-256 and its manifest
databento-cache verify --counts-only --backup-folder E:\backups
```

### show

| Argument | What it is |
|---|---|
| `dataset` | The dataset, e.g. `OPRA.PILLAR`. |
| `schema` | The schema: cbbo-1s, cbbo-1m, bbo-1s, bbo-1m, tcbbo, tbbo, trades, ohlcv-1s, ohlcv-1m, ohlcv-1h, ohlcv-1d, statistics, imbalance or status. |
| `symbol` | The raw symbol, quoted when it holds spaces, e.g. `"SPXW  250908C06475000"`. |
| `first-day` | The first UTC day, yyyy-MM-dd. |
| `last-day` | The last UTC day, yyyy-MM-dd, inclusive. Optional: the first day. |

| Option | Default | What it does |
|---|---|---|
| `--csv` | | Write CSV with a header, the JSON fields as columns, each level's numbered as dbn writes them. |
| `--map-symbols`, `-s` | | Add each record's raw symbol, in a symbol field. |
| `--limit` | | Write at most this many records. |
| `--output`, `-o` | the output | Write to this file instead of the output. |
| `--force`, `-f` | | Replace the `--output` file when it exists. |

Every command also takes `--cache-root`, `--json`, `--quiet` and `--help`: see [Options every command takes](#options-every-command-takes).

A symbol's records for a UTC day or a range of days, read the way the cached client reads them: from the day file, else the archive. Give the dataset, the schema, the raw symbol, quoted when it holds spaces, the first day and optionally the last.

It writes one JSON object a line, with the field names of Databento's JSON encoding, or with `--csv` a header and a row a record, each book level's fields numbered as `dbn` names them (`bid_px_00`). Times are ISO 8601 and prices decimal numbers, close to what Databento writes with `pretty_ts` and `pretty_px` but not byte for byte: the tool reads times to 100 ns, so no nanosecond integers are written, and an undefined price is written as `"NaN"`. `--map-symbols` adds each record's raw symbol, `--limit` stops after so many records, and `-o` writes to a file, replaced only with `--force`. So `show -o` is also the way to save records as JSON lines or CSV.

Exit code 5 means the cache does not hold some of the days asked for; it never downloads them.

```
# The first few records of an option's day
databento-cache show OPRA.PILLAR cbbo-1m "SPXW  250908C06475000" 2025-09-05 --limit 5

# A day as CSV, for a spreadsheet
databento-cache show OPRA.PILLAR cbbo-1m "SPXW  250908C06475000" 2025-09-05 --csv -o day.csv

# A week as JSON lines, each record with its symbol
databento-cache show OPRA.PILLAR cbbo-1m "SPXW  250908C06475000" 2025-09-02 2025-09-05 --map-symbols -o week.jsonl
```

A script can check that the days a backtest needs are cached before it runs: `show` with `--limit 1` exits with 5 when a day is missing. Every day of the range counts, so give trading days: a weekend or a holiday is cached only when its owner keeps empty days (`EmptyDayPolicy.CacheAlways`). `--limit` caps what is written, not what is read.

```powershell
databento-cache show GLBX.MDP3 bbo-1m MESZ5 2025-09-08 2025-09-12 --limit 1 --quiet > $null
if ($LASTEXITCODE -eq 5) { "Some of that week is not cached" }
```

### export dbn

| Argument | What it is |
|---|---|
| `dataset` | The dataset, e.g. `OPRA.PILLAR`. |
| `schema` | The schema: cbbo-1s, cbbo-1m, bbo-1s, bbo-1m, tcbbo, tbbo, trades, ohlcv-1s, ohlcv-1m, ohlcv-1h, ohlcv-1d, statistics, imbalance or status. |
| `symbol` | The raw symbol, quoted when it holds spaces, e.g. `"SPXW  250908C06475000"`. |
| `first-day` | The first UTC day, yyyy-MM-dd. |
| `last-day` | The last UTC day, yyyy-MM-dd, inclusive. Optional: the first day. |

| Option | Default | What it does |
|---|---|---|
| `--output`, `-o` | required | The DBN file written: zstd-compressed when its name ends in `.zst`, e.g. `day.dbn.zst`, else plain DBN. |
| `--force`, `-f` | | Replace the `--output` file when it exists. |

Every command also takes `--cache-root`, `--json`, `--quiet` and `--help`: see [Options every command takes](#options-every-command-takes).

The same records as `show`, written as one DBN file, zstd-compressed when its name ends in `.zst`, with the dataset, schema, range and symbol mapping in its metadata. Databento's `dbn` tool and its Python client read it as they read a download, though its times are to 100 ns, as the tool reads them.

```
# A week of an option, for Python
databento-cache export dbn OPRA.PILLAR cbbo-1m "SPXW  250908C06475000" 2025-09-02 2025-09-05 -o week.dbn.zst
```

```python
import databento as db
df = db.DBNStore.from_file("week.dbn.zst").to_df()
```

### export parquet

| Option | Default | What it does |
|---|---|---|
| `--output`, `-o` | required | The folder the export's folder is written under; created when missing. |
| `--label` | | The name of the export's folder, or its start with `--output-mode Timestamped`. |
| `--output-mode` | `Timestamped` | `Timestamped` writes a new folder each run; `Fixed` replaces the one of the same label. |
| `--dataset` | every dataset | A dataset exported, e.g. `OPRA.PILLAR`; may be given more than once. |
| `--schema` | every schema | A schema exported, e.g. `cbbo-1m`; may be given more than once. |
| `--group` | every group | A group exported, e.g. `SPXW.OPT`; may be given more than once. |
| `--first-day` | the earliest | The first UTC day exported, yyyy-MM-dd. |
| `--last-day` | the latest | The last UTC day exported, yyyy-MM-dd. |
| `--partitioning` | `Month` | A Parquet file for each group and `Month`, or for each `Day`. |
| `--compression` | `Zstd` | The Parquet files' compression: `Zstd`, `Snappy`, `Gzip` or `None`. |

Every command also takes `--cache-root`, `--json`, `--quiet` and `--help`: see [Options every command takes](#options-every-command-takes).

A range of the cache as a Parquet dataset in Hive partition folders, `dataset=`, `schema=`, then `month=` or `day=`, with a file for each group in each, for DuckDB, Spark or pandas. `--dataset`, `--schema` and `--group` may each be given more than once; `--first-day` and `--last-day` bound the range. `--partitioning Month`, the default, writes a file for each group and month, `Day` one for each day. Each run writes a new folder under `-o`, named by `--label` and its start time; `--output-mode Fixed` replaces the folder of the same label instead, for an export refreshed on a schedule. It changes nothing in the cache.

```
# One option root's September, for a colleague's research
databento-cache export parquet -o E:\exports --dataset OPRA.PILLAR --schema cbbo-1m --group SPXW.OPT --first-day 2025-09-01 --last-day 2025-09-30 --label spxw-sep

# A nightly refresh of the futures quotes, always in E:\exports\mes
databento-cache export parquet -o E:\exports --dataset GLBX.MDP3 --schema bbo-1m --group MES.FUT --label mes --output-mode Fixed
```

```sql
-- DuckDB
SELECT * FROM read_parquet('E:/exports/spxw-sep*/**/*.parquet', hive_partitioning = true) LIMIT 10;
```

### compact

| Option | Default | What it does |
|---|---|---|
| `--archive-format` | the cache's own | The format of the files written: `Parquet` or `DbnPack`; the cache's `metadata.json` records it. |
| `--mode` | `Auto` | `Auto` chooses a delta or a full rebuild for each group; `Full` and `Delta` force one; `Rebuild` rewrites every archive file. |
| `--min-day-age-days` | 0 | Leave out the day files of the last N days, which may still be downloaded again. |
| `--verification` | `RecordsOrBlocks` | How each file written is read back before what it replaces is deleted: `RecordsOrBlocks`, `EveryRecord`, `CountsOnly` or `None`. |
| `--max-parallel-groups` | 1 | How many groups are compacted at once. |
| `--dry-run` | | Write and verify the new files into a folder of their own, changing nothing in the cache. |
| `--dry-run-folder` | `<cache root>.compact-dry-run` | Where a dry run writes. |

Every command also takes `--cache-root`, `--json`, `--quiet` and `--help`: see [Options every command takes](#options-every-command-takes).

Folds the cache's day files into archive files, one for each dataset, schema, group and month, each checked against its sources before the day files it replaces are deleted. The archive takes far fewer files and less disk, and backs up and restores in seconds. `--min-day-age-days` leaves out the days of the last N days. `--mode Rebuild` rewrites every archive file. `--dry-run` writes and checks the new files into a folder of their own, `<cache root>.compact-dry-run` beside the root unless `--dry-run-folder` names another, and changes nothing in the cache; that folder needs room for every file the run writes, the whole archive for a conversion, and is kept for you to look at or delete: the report names it, with its files' count and size. A canceled dry run deletes the files it wrote, and the folder when it created it. Exit code 4 means some groups were not compacted, or some day files could not be read and were left out; the report names them and the next run tries them again.

`--archive-format` changes the format of the archive: Parquet, which other tools can query, or DbnPack, which reads a contract's day faster and takes less disk. The run records the format in the cache's `metadata.json` before it writes anything, so later runs keep it without the option and a run stopped halfway is finished in the same format by the next. It converts every month it reaches, and the client reads both formats meanwhile. A cache set to DbnPack is format version 4, which versions before 1.10 refuse to open.

```
# See what a compaction would do, then do it
databento-cache compact --dry-run
databento-cache compact

# Keep the last week as day files
databento-cache compact --min-day-age-days 7

# Switch the archive from Parquet to DbnPack, with a backup to go back to
databento-cache backup --backup-folder E:\backups
databento-cache compact --archive-format DbnPack --dry-run
databento-cache compact --archive-format DbnPack
databento-cache info
```

When it changes: as soon as the run holds `cache.lock`, before it writes any archive file, the run writes the new format into `metadata.json`; a `--dry-run` writes nothing there. From then on the cache is set to DbnPack, and each run converts every month it reaches, so later runs keep converting without the option.

If the run is stopped, by Ctrl+C, a crash or a reboot, the cache is left part DbnPack and part Parquet, which is safe: each month's new file replaces the old one only once it is written and checked, and the client reads both formats. A month being written when it stopped keeps its Parquet file, and the temporary file is deleted by the next compaction. Run `databento-cache compact` again, with or without `--archive-format`, to convert the rest; `info` shows the formats each schema's archive files are in.

Going back is the same run with `--archive-format Parquet`, though the cache stays format version 4, or a restore of the backup, which brings the version back too.

### unpack

| Option | Default | What it does |
|---|---|---|
| `--dataset` | every dataset | The only dataset unpacked, e.g. `OPRA.PILLAR`. |
| `--schema` | every schema | The only schema unpacked, e.g. `cbbo-1m`. |
| `--group` | every group | The only group unpacked, e.g. `SPXW.OPT`. |
| `--first-month` | the earliest | The first month unpacked, yyyy-MM. |
| `--last-month` | the latest | The last month unpacked, yyyy-MM. |
| `--max-parallel-groups` | 1 | How many group-months are unpacked at once. |
| `--dry-run` | | Measure the day files that would be written, changing nothing in the cache. |

Every command also takes `--cache-root`, `--json`, `--quiet` and `--help`: see [Options every command takes](#options-every-command-takes).

Writes the archive back as day files. `--dataset`, `--schema`, `--group`, `--first-month` and `--last-month` narrow it to part of the archive. `--dry-run` measures the day files it would write, against the drive's free space, and changes nothing. A cache of day files takes many more files and more disk than its archive.

It works a group-month at a time: it writes every day the archive file serves, empty days included, reads each back and checks it, and only then deletes that month's archive files, the older ones a stopped compaction left included. A day file already there and readable is kept, as it is what the cache serves. Archive files stay when:

- **it is a dry run;**
- **the run stops or fails partway through a month:** that month keeps its archive files beside the day files written so far, and a run again keeps those day files and finishes the month;
- **a day file does not read back as written:** it is deleted, and the month fails and keeps its archive;
- **an older archive file holds a day with records that no day file now has:** the month fails and keeps everything, as deleting the newer file would make the older one the version served; compact the group, then unpack it;
- **a file cannot be deleted,** such as one open in another program: the report lists it as left.

A month that failed is named in the report, and the run exits with 4. Stop the application that owns the cache first: a read that looked for a day file just before it was written and then finds the archive gone serves the day as not cached.

```
# One month back as day files, to look at or replace them
databento-cache unpack --dataset OPRA.PILLAR --schema cbbo-1m --first-month 2025-09 --last-month 2025-09

# How much disk the whole cache would take as day files
databento-cache unpack --dry-run
```

### backup

| Option | Default | What it does |
|---|---|---|
| `--backup-folder` | required | The folder the backups are kept in, one tar each, or its parts under `--max-tar-size`, with its SHA-256. |
| `--keep-last` | 5 | How many backups are kept; older ones are deleted once this one is in. |
| `--staging-folder` | `<cache root>.backup-staging` | Where the tar, or every part, is written and checked before it goes into the backup folder, with room for the whole cache. |
| `--max-day-files` | 10,000 | Refuse when the cache holds more day files than this, which a compaction folds into a few archive files first. |
| `--max-tar-size` | no limit | The most a tar may take, in MiB or GiB, as `4000M` or `4G`, at least `100M`; a larger backup is split into parts under it. |
| `--force` | | Back up even when the cache holds more day files than `--max-day-files`. |

Every command also takes `--cache-root`, `--json`, `--quiet` and `--help`: see [Options every command takes](#options-every-command-takes).

The whole cache as one tar in `--backup-folder`, or as parts under `--max-tar-size`, with a manifest of every file's size and SHA-256, read back before it is kept, beside a `.sha256` file that `sha256sum -c`, run in that folder, checks without this tool. The tar, or every part, is written in a staging folder beside the cache, or `--staging-folder`, with room for the whole cache; a staging folder the run created is deleted when the run ends, one that was there is kept. Backups are named by their UTC start time, `yyyyMMddTHHmmss`; `--keep-last`, 5 by default, deletes the older ones once the new one is in. A cache of more than 10,000 day files is refused, as each day file is a tar entry of its own: compact it first, or raise `--max-day-files`, or give `--force`.

`--max-tar-size` splits a backup larger than it into parts, `<name>.part001of003.tar`, `<name>.part002of003.tar` and on, named with how many there are, each under the size with its own `.sha256`, for a drive or a sync service that caps a file's size: FAT32 takes 4 GiB less a byte, so give it `4000M`. No file is split across parts, so a cache holding a file too large for a part of its own is refused before anything is written. `info` lists a split backup once, with its parts, `restore` reads every part and checks each before it touches the cache, and `--keep-last` deletes every part of an old backup.

```
# Back up and keep the last 7
databento-cache backup --backup-folder E:\backups --keep-last 7

# Back up onto a FAT32 drive, in parts under its 4 GiB file limit
databento-cache backup --backup-folder F:\backups --max-tar-size 4000M
```

### restore

| Argument | What it is |
|---|---|
| `backup` | The backup's name, yyyyMMddTHHmmss, or `latest`. |

| Option | Default | What it does |
|---|---|---|
| `--backup-folder` | required | The folder the backups are kept in. |
| `--existing-files` | `Keep` | What happens to the files the cache holds: `Keep` keeps its day files, `MoveAside` and `Delete` clear the root first. |
| `--yes`, `-y` | | Restore without asking first. |
| `--in-use-process` | | Refuse while a process of this name runs, such as the service that uses the cache. May be given more than once. |
| `--in-use-file` | | Refuse while this file exists, such as a lock file the application using the cache holds. May be given more than once. |
| `--staging-folder` | `<cache root>.restore-staging` | Where the backup is unpacked and checked, on the cache root's volume. |
| `--dry-run` | | Unpack and check the backup into a folder of its own, changing nothing in the cache. |
| `--dry-run-folder` | `<cache root>.restore-dry-run` | Where a dry run unpacks. |

Every command also takes `--cache-root`, `--json`, `--quiet` and `--help`: see [Options every command takes](#options-every-command-takes).

Puts a backup back: the one named, or `latest`. It asks first, unless given `--yes`, and with its input redirected it needs `--yes`; it then unpacks the backup into a staging folder beside the cache, with room for the whole backup, and checks every file before it touches the cache; a staging folder the run created is deleted when the run ends, one that was there is kept. It works only on a cache named with `--cache-root` or `DATABENTO_CACHE_ROOT`, never one found from the current folder, and is refused while the cache's owner holds `owner.lock`. `--in-use-process` and `--in-use-file` refuse it too while a named process runs or a named file exists.

`--existing-files` says what happens to the cache's files: `Keep`, the default, deletes the archive files and keeps the day files, which may be downloads made after the backup; `MoveAside` moves everything into a folder beside the root and `Delete` deletes it, for a cache whose files cannot be trusted. `--dry-run` unpacks and checks the backup into a folder of its own and changes nothing.

A restore puts back the cache as it was backed up, its archive format included, whatever the cache is set to now: the backup's `metadata.json` and archive files replace the cache's. A cache backed up in Parquet and converted to DbnPack since is Parquet again after a restore of that backup, at the format version it had then, and the next `compact` keeps Parquet. Run `compact --archive-format DbnPack` again to convert it.

```
# Rehearse, then restore the latest backup, refused while MyService runs
databento-cache restore latest --backup-folder E:\backups --dry-run
databento-cache restore latest --backup-folder E:\backups --in-use-process MyService

# Move a cache to another disk: back it up, then restore into the new, empty root
databento-cache backup --backup-folder E:\backups
databento-cache restore latest --backup-folder E:\backups --cache-root F:\cache --yes
```

## Scripts and scheduled jobs

- **Reports** go to the output as text, or with `--json` as the library's report object, for a script to read.
- **Progress** goes to the error output, so it stays out of a report or records piped on; `--quiet` leaves it out.
- **Ctrl+C** stops a command cleanly. A compaction stopped halfway leaves temporary files the next one deletes, and an unpack run again keeps the day files already written. A restore stopped before it starts swapping clears its staging folder, and once swapping it runs to the end.

A nightly job that compacts, backs up and checks the cache, stopping at the first step that does not end cleanly:

```powershell
databento-cache compact --quiet;                                      if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
databento-cache backup --backup-folder E:\backups --keep-last 7 --quiet; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
databento-cache verify --counts-only --quiet
exit $LASTEXITCODE
```

## Exit codes

| Code | Meaning |
|--:|---|
| 0 | Done, nothing wrong found. |
| 1 | Failed: an error of the library or the file system. |
| 2 | The arguments are not valid, or no cache root was found. |
| 3 | Refused: another run holds the cache's lock, a restore is in progress, the cache is in use, or the restore was not confirmed. |
| 4 | Ran to the end, but part failed: a group not compacted or unpacked, a file a verify could not read, a file left out of an export. |
| 5 | `show` or `export dbn` was asked for days the cache does not hold. |
| 130 | Stopped with Ctrl+C. |
