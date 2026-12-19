# Exporting to Parquet

How `DatabentoCacheExport` reads the cache, writes its folder and cleans up after itself. The [README](../README.md#exporting-to-parquet) has the overview and an example.

## What it writes

An export folder holds a Hive partition tree, `dataset=`, then `schema=`, then `month=` or `day=`, with a Parquet file per archive group in each partition, and the manifest at the top. By month (`ExportPartitioning.Month`, the default), a file holds the group's whole month:

```
D:\Exports\FullData_20261129T231502\
  export-manifest.json
  export-manifest.json.sha256
  dataset=GLBX.MDP3\
    schema=bbo-1m\
      month=2024-01\
        MES.FUT.parquet
      month=2024-02\
        MES.FUT.parquet
  dataset=OPRA.PILLAR\
    schema=cbbo-1m\
      month=2024-01\
        SPXW.OPT.parquet
        SPY.OPT.parquet
      month=2024-02\
        SPXW.OPT.parquet
        SPY.OPT.parquet
```

By day (`ExportPartitioning.Day`), a file holds the group's day, and there is a folder for each day with data, so none for a weekend:

```
D:\Exports\FullData_20261129T231502\
  export-manifest.json
  export-manifest.json.sha256
  dataset=OPRA.PILLAR\
    schema=cbbo-1m\
      day=2024-01-04\
        SPXW.OPT.parquet
        SPY.OPT.parquet
      day=2024-01-05\
        SPXW.OPT.parquet
        SPY.OPT.parquet
      day=2024-01-08\
        SPXW.OPT.parquet
        SPY.OPT.parquet
```

DuckDB, Spark and pandas read the folder names as columns, `dataset`, `schema` and `month` or `day`, so a query filters on them without opening the other files. Month files are fewer and larger, for scans over long ranges; day files are many and small, for reading a few days at a time. On the caches measured below, by day wrote from 5 to 22 times as many files as by month.

The columns are the archive's: `raw_symbol` and `date` first, then the schema's fields, in symbol, day and time order; the day partition key is `day`, since `date` is a column. `RowGroupSize` (8,192), `Compression` (Zstd, Snappy, Gzip or none) and `CompressionLevel` set how the files are written. `export-manifest.json` records when the export ran, with which range and settings, and every file it wrote and left out.

## A snapshot, never a lock

Each export is fresh and whole. It takes a snapshot of the cache when it starts and takes no lock, so the cached client, compaction and backup carry on, and it never changes the cache. It reads every symbol-day as the cached client serves it, its day file first, else the archive's copy in either format. An order-book day, `mbo`, `mbp-1` or `mbp-10`, is read and written a slice at a time, from its `.dbnday` file or a DbnPack month, so memory holds one 15-minute slice and one row group however large the day; a Parquet month gives the day whole. A file whose cache files are gone, changed since the start or unreadable is left out whole, named with why in the report and the manifest, and the rest is published. The manifest is written last: a folder with one holds a complete export. An export refuses a cache being restored, and stops if a restore starts.

## Progress

An export writes the group-months of its snapshot one after another. Set `Progress` to be told a `CacheExportProgress` as each one starts. It carries the group-month (`Dataset`, `Schema`, `Group`, `Year`, `Month`), `GroupMonthNumber` of `PlannedGroupMonths`, `GroupMonthsFinished`, `BytesDone` of `PlannedBytes` and `PercentDone`. It also carries `Elapsed`, the time spent on group-months, not counting the cleanup and listing before them, and `EstimatedRemaining`, which is `null` until the export has a pace: a finished group-month that read bytes, or any finished group-month when no bytes were planned. Group-months differ in size by orders of magnitude, so the percent and the estimate go by the bytes the export reads, not by group-months. Each group-month weighs its day files plus its archive files, in proportion to the days of the month the export covers, as only those are read. The last report comes as the last group-month starts; the manifest is written after it. Reports come on the export's thread, one at a time, and a handler that throws loses its report and changes nothing. The log has events 7001 and 7002 at the start and the end, and nothing per group-month. The estimate goes by the work of about the last 100 group-months, or the last two minutes when they took less, the recent pace, not the export's average; until then it goes by the pace since the first group-month finished.

## Output folders

`OutputDirectoryMode` chooses where in `ParentDirectory` an export goes, and an export never deletes a file it cannot prove an export wrote:

- **`Timestamped`**, the default: each run writes a new folder, `<Label>_<start, UTC>` or the time alone, a second later when the name is taken, so nothing is ever overwritten. Point a query at one export's folder, not at `ParentDirectory`, or it reads every run together. Removing old exports is up to you.
- **`Fixed`**: each run writes `<ParentDirectory>\<Label>`, replacing the export there. **It deletes the folder's previous export first: point it at a folder used for nothing else, and read nothing from it while an export runs.** It deletes only an export it can prove is untouched, checked against the previous export's [manifest](#the-manifest); anything off stops the run with nothing deleted. [How a Fixed run replaces the previous export](#how-a-fixed-run-replaces-the-previous-export) gives each step.

## The manifest

`export-manifest.json` is written last, once every file is in place, so a folder with one holds a complete export. It records the run, its range and settings, and every file written, with its size and last write time, and every file left out, with why. Paths use forward slashes, as Hive readers name files, relative to the export's folder:

```json
{
  "format_version": 1,
  "started_utc": "2026-11-30T02:15:00.1234567Z",
  "ended_utc": "2026-11-30T02:15:32.7654321Z",
  "package_version": "1.8.0\u002B5d152c09fa02762d103308cfbe835d07371ab3f9",
  "cache_root": "D:\\MarketData\\Databento",
  "options": {
    "datasets": [],
    "schemas": [ "cbbo-1m" ],
    "groups": [],
    "first_day": "2024-01-01",
    "last_day": "2024-02-29",
    "partitioning": "Month",
    "row_group_size": 8192,
    "compression": "Zstd",
    "compression_level": "Optimal"
  },
  "files": [
    {
      "path": "dataset=OPRA.PILLAR/schema=cbbo-1m/month=2024-01/SPXW.OPT.parquet",
      "first_day": "2024-01-01",
      "last_day": "2024-01-31",
      "symbol_days": 46000,
      "rows": 17940000,
      "bytes": 230694446,
      "last_write_utc": "2026-11-30T02:15:21.4419003Z"
    },
    {
      "path": "dataset=OPRA.PILLAR/schema=cbbo-1m/month=2024-01/SPY.OPT.parquet",
      "first_day": "2024-01-01",
      "last_day": "2024-01-31",
      "symbol_days": 18400,
      "rows": 7176000,
      "bytes": 84518219,
      "last_write_utc": "2026-11-30T02:15:29.0187356Z"
    }
  ],
  "left_out": [
    {
      "path": "dataset=OPRA.PILLAR/schema=cbbo-1m/month=2024-02/SPXW.OPT.parquet",
      "reason": "OPRA.PILLAR_cbbo-1m_SPXW.OPT_2024-02.UTC_20261127T154229.full.parquet changed or was deleted after the export started."
    }
  ]
}
```

Beside it, `export-manifest.json.sha256` holds the manifest's SHA-256 in the format `sha256sum` writes, so `sha256sum -c export-manifest.json.sha256` checks it without the package:

```
4f0d8b5e2a9c71d3e6b8a0f42c5d9e17b3a6c8d0e2f4a6b8c0d2e4f6a8b0c2d4  export-manifest.json
```

The options are recorded as they were given: an empty list means every dataset, schema or group, and a missing day means no bound. `left_out` names each file the run could not write whole, and why; running the export again writes it.

## How a Fixed run replaces the previous export

A `Fixed` run deletes the previous export only when the folder holds it exactly as the manifest says. Each check guards against one way a folder can stop being the export's own: an edited manifest, a file replaced or touched since, a file dropped into the folder. Anything off stops the run before anything is deleted, naming what is off, so the folder can be cleaned by hand or another `Label` given. In order:

1. **Finish an earlier deletion.** A `<Label>.deleting` folder a stopped run left is deleted first, as step 7 does.
2. **Take the folder.** The run opens the folder's `.exporting` journal for itself alone; while another export holds it, this one is refused.
3. **Trust the manifest.** Its SHA-256 must match the line in `export-manifest.json.sha256`, its `format_version` must be this version's, and every path it lists must stay inside the folder: no `..`, no rooted path. A manifest that fails any of these is not trusted, and the files it lists count as no export's.
4. **Check every file it lists.** Each must be there, `bytes` long, last written at exactly `last_write_utc`. A file copied in over it, or opened and saved again, fails this.
5. **Nothing else in the folder.** The run walks the folder without following links. Anything not in the manifest, not the manifest, its hash or the journal, and not a file a stopped run's journal lists stops the run: a file, a folder or a link or junction. An older version's export stops it too, as its manifest is of another version.
6. **Set it aside.** The run writes the list of the export's files into the journal and renames the folder to `<Label>.deleting`. While a file in the folder is held open, say by DuckDB, the rename fails and nothing changes; close it and run again.
7. **Delete.** The run deletes the files its journal lists, then the folders they leave empty, then the folder. Anything else found in it by then stops the run, naming it, once the export's own files are gone. A run stopped part way leaves `<Label>.deleting` with its list, and the next run finishes it in step 1.

Then the run creates `<ParentDirectory>\<Label>` afresh and writes the new export into it, the manifest last.

## After a failure or a power cut

While it writes, an export lists each file in a journal, `.exporting`, before creating it. A failed or canceled run deletes its own files. A run a power cut stopped leaves its journal, and the next run deletes the files it lists and the folders they leave empty: in `Fixed` mode the folder's, before writing; in `Timestamped` mode those of each folder of `ParentDirectory` named like a timestamped export, of any label, that has a journal and no manifest. A folder that also holds anything the export did not write is kept and reported, and nothing outside an export folder is ever deleted: a manifest or journal entry that would reach outside the folder is not trusted, and a link or junction inside it is never followed. An export folder that is the cache root, holds it or sits inside it is refused.

## Measured

On three months of real OPRA cbbo-1m and GLBX bbo-1m, 195,834 symbol-days and 81 million rows, one export at a time:

| From | By month | By day | One month by month |
|---|--:|--:|--:|
| A Parquet archive, 0.98 GB | 102 s | 174 s | 31 s |
| Day files, 1.29 GB | 324 s | 207 s | 66 s |
| Export size | 0.79 GB, 468 files | 0.62 GB, 2,207 files | 0.24 GB, 142 files |

The two caches exported to the same bytes, file for file. On the benchmark's synthetic cache, 34 months of options and futures in a 12.99 GB Parquet archive, 811 million rows:

| By month | By day | One month by month |
|--:|--:|--:|
| 1,167 s, 10.03 GB, 102 files | 1,947 s, 8.18 GB, 2,220 files | 32 s, 0.32 GB, 3 files |

An export reads and writes one file at a time, on one to two cores, with a peak of about 1.3 GB of memory.
