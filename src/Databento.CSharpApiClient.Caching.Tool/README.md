# databento-cache

The disk cache of [Databento.CSharpApiClient.Caching](https://www.nuget.org/packages/Databento.CSharpApiClient.Caching) from the command line: compact, unpack, back up, restore, export, verify and inspect a cache, and print or export a symbol's cached records as JSON, CSV or DBN, without writing a host program.

Not made or endorsed by Databento. It uses only the library's public API, released with it at the same version.

```
dotnet tool install --global Databento.CSharpApiClient.Caching.Tool
databento-cache --help
```

## Finding the cache

Every command works on one cache root: `--cache-root`, else the `DATABENTO_CACHE_ROOT` environment variable, else the current folder or the nearest folder above it that holds the cache's `metadata.json`.

## Commands

| Command | What it does |
|---|---|
| `info` | What the cache holds: its format, each dataset's schemas with their day files, archive files, symbols, days and sizes, any restore in progress or lock file, and with `--backup-folder` its backups. Reads file names and archive indexes only, takes no lock. |
| `verify` | Reads every day file and the files of each archive's current version, decodes every record, and reports each file that cannot be read or holds records of another symbol or day, or other counts than its index says. `--counts-only` reads only headers and indexes. `--backup-folder` checks each backup against its SHA-256. Changes nothing, and is refused while a restore is in progress. |
| `show` | A symbol's records for a UTC day or range, read the way the cached client reads them: from the day file, else the archive. Never downloads and needs no API key. |
| `export dbn` | The same records as one DBN file, zstd-compressed when its name ends in `.zst`, with the dataset, schema, range and symbol mapping in its metadata, so Databento's `dbn` tool and Python client read it as they read a download. |
| `compact` | Folds day files into archive files, checked before the day files are deleted. |
| `unpack` | Writes the archive back as day files. |
| `backup` | The whole cache as one checked tar in a folder, with `--keep-last` retention. |
| `restore` | Puts a backup back, after asking, or with `--yes`, into a cache named with `--cache-root` or `DATABENTO_CACHE_ROOT`, never one found from the current folder. `--in-use-process` and `--in-use-file` refuse while the application using the cache runs. |
| `export parquet` | A range of the cache as a Parquet dataset in Hive partition folders, for DuckDB, Spark or pandas. |

`compact`, `unpack` and `restore` take `--dry-run`, which changes nothing in the cache: `compact` and `restore` write into a folder of their own, `unpack` measures what it would write. `<command> --help` lists each command's options.

```
databento-cache info --cache-root D:\cache --backup-folder E:\backups
databento-cache verify --counts-only
databento-cache show OPRA.PILLAR cbbo-1m "SPXW  250908C06475000" 2025-09-05 --csv -o day.csv
databento-cache export dbn OPRA.PILLAR cbbo-1m "SPXW  250908C06475000" 2025-09-01 2025-09-05 -o week.dbn.zst
databento-cache compact --dry-run --json
databento-cache restore latest --backup-folder E:\backups --in-use-process MyService
```

## Output

- **Reports** go to the output as text, or with `--json` as the library's report object, for a script to read.
- **Progress** goes to the error output, so it stays out of a report or records piped on; `--quiet` leaves it out.
- **`show`** writes one JSON object a line, as Databento's JSON encoding names the fields, or with `--csv` a header and a row a record, each level's fields numbered as `dbn` names them (`bid_px_00`). Times are ISO 8601 and prices decimal, as the cache keeps them: to 100 ns, so no nanosecond integers are written. `--map-symbols` adds each record's raw symbol, `--limit` stops after so many records, and `-o` writes to a file, replaced only with `--force`.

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
