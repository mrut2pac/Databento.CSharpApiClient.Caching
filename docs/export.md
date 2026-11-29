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

Each export is fresh and whole. It takes a snapshot of the cache when it starts and takes no lock, so the cached client, compaction and backup carry on, and it never changes the cache. It reads every symbol-day as the cached client serves it, its day file first, else the archive's copy in either format. A file whose cache files are gone, changed since the start or unreadable is left out whole, named with why in the report and the manifest, and the rest is published. The manifest is written last: a folder with one holds a complete export. An export refuses a cache being restored, and stops if a restore starts.

## Output folders

`OutputDirectoryMode` chooses where in `Directory` an export goes, and an export never deletes a file it cannot prove an export wrote:

- **`Timestamped`**, the default: each run writes a new folder, `<Label>_<start, UTC>` or the time alone, a second later when the name is taken, so nothing is ever overwritten. Point a query at one export's folder, not at `Directory`, or it reads every run together. Removing old exports is up to you.
- **`Fixed`**: each run writes `<Directory>\<Label>`, replacing the export there. **It deletes the folder's previous export first: point it at a folder used for nothing else, and read nothing from it while an export runs.** The folder must hold the previous export exactly as its manifest says: the manifest matches the SHA-256 written beside it (`export-manifest.json.sha256`, which `sha256sum -c` checks), every file it lists is there with the size and last write time it records, and nothing else is in the folder. Anything off, an older version's export included, stops the run before anything is deleted, naming what is off, so the folder can be cleaned by hand. The folder is then renamed to `<Label>.deleting` before anything in it is deleted: while a file in it is held open, say by DuckDB, the rename fails and nothing changes, and a run stopped while deleting leaves that folder for the next run to finish.

## After a failure or a power cut

While it writes, an export lists each file in a journal, `.exporting`, before creating it. A failed or canceled run deletes its own files. A run a power cut stopped leaves its journal, and the next run deletes the files it lists and the folders they leave empty: in `Fixed` mode the folder's, before writing; in `Timestamped` mode those of each folder of `Directory` named like a timestamped export, of any label, that has a journal and no manifest. A folder that also holds anything the export did not write is kept and reported, and nothing outside an export folder is ever deleted: a manifest or journal entry that would reach outside the folder is not trusted, and a link or junction inside it is never followed. An export folder that is the cache root, holds it or sits inside it is refused.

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
