# The cache's files

What a cache root holds. The [README](../README.md#the-cache) has the overview.

```
<cache root>\
  metadata.json                                         format version, day cutoff (UTC), archive format
  owner.lock                                            held by the cache's owner while it is open
  cache.lock                                            held while a compaction, unpack, backup or restore runs
  OPRA.PILLAR\cbbo-1m\2026\10\
    16\
      SPXW%20%20261016C06600000_2026-10-16.UTC.dbn.zst  day file: one symbol, one UTC day
    OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261118T021500.full.parquet
    OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261118T021500.delta.3.parquet
    OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261118T021500.full.dbnpack   in a cache set to DbnPack, in place of the two
  GLBX.MDP3\mbp-10\2026\10\
    16\
      ESZ6_2026-10-16.UTC.dbnday                        order-book day file: one symbol, one UTC day, as a one-day DbnPack
```

## Day files

Each holds one symbol's records for one UTC day as DBN, zstd-compressed, in a folder per day, so a month folder holds at most 31 day folders and its archive files. The file's metadata names its dataset, schema, day and symbol, so Databento's own tools (the `dbn` CLI, the Python `databento` package) and the client's `DbnReader` read it as it is. A file of no records means the day was asked for and holds no data.

The order-book schemas, `mbo`, `mbp-1` and `mbp-10`, whose front-month days run to tens of millions of records and gigabytes of DBN, keep their day files as `.dbnday` instead: a one-day [DbnPack](dbnpack-format.md#order-book-day-files), the day's DBN header as a block and its records in a block per 15-minute slice. The writer takes a day as a stream of records and holds about one slice of them whatever the day's size, as `StreamMboAsync` does with a download and a batch ingest with its files, while an unpack hands it a day it already holds; a read of part of a day decodes only the slices it covers, and a read of the whole day can take it a slice at a time. Its blocks are the ones compaction encodes for the day at its default settings. Databento's tools do not read a `.dbnday`, which only the cache reads; export the day to Parquet to query it with other tools.

## Archive files

The compactor folds day files into an archive, one per dataset, schema, group and month: in Parquet, the default, a full file and at most one delta; in [DbnPack](dbnpack-format.md), one file. The group is the parent symbol for OPRA options (`SPXW.OPT`) and CME futures (`MNQ.FUT`), and the symbol itself otherwise. The Parquet files have one column per record field, plus `raw_symbol` and `date`, so DuckDB, pandas or any Parquet reader can query them directly. DbnPack files are read by the cached client and unpacked by the unpacker.

## Format versions and earlier caches

`metadata.json` records the cache's format version and day cutoff, and, once a compaction has chosen one, its archive format.

- **Version 1, before 1.7.0:** day files were Databento's JSON records, gzip-compressed (`.json.gz`), in the month folder. 2.0.0 and later refuse a version 1 cache, and a backup of one, and neither read nor list `.json.gz` files in a cache of any version. To bring such a cache to 2.0.0 or later, see [Upgrading from 1.x](#upgrading-from-1x).
- **Version 2:** 1.x marks a cache of format version 1 version 2 when it opens it, rewriting no day file, so an older build refuses it rather than taking its DBN day files for missing days. It may still hold `.json.gz` day files.
- **Version 3, from 1.8.0:** a cache that records an archive format, which versions before 1.8.0 refuse rather than take its `.dbnpack` files' days for missing. It stays version 3 when converted back to Parquet.
- **Version 4, from 1.10.0:** a cache set to DbnPack, whose `.dbnpack` files may be `DBNPK02`, which 1.8 and 1.9 refuse rather than take those files' days for missing and download them again. A version 3 cache set to DbnPack is marked version 4 by the first compaction, before it writes a file; a Parquet cache stays version 3. It stays version 4 when converted back to Parquet.

`.dbnday` files take no new format version. A build before them serves no order-book schema, and its compaction, unpacking, verify, export and info take no `.dbnday` for a day file, so they leave it as it is; its backup copies every file of the root, and its restore puts a `.dbnday` of the backup in place.

> [!CAUTION]
> Going back to an older build is not supported.

### Upgrading from 1.x

2.0.0 and later read only DBN day files and archive files. A `.json.gz` day file, which versions before 1.7.0 wrote, is ignored: its day is taken as not cached, downloaded again when asked for and saved as a DBN day file, and the `.json.gz` file is left where it is. A cache keeps its `.json.gz` files whatever its format version until a compaction absorbs them, so a cache created before 1.7.0 may still hold some; search its root for `*.json.gz` to check. To keep those days without downloading them again, move them into the archive with 1.x before upgrading:

1. Upgrade to 1.11.0 and stop every client of the cache.
2. Run a compaction with 1.11.0, not as a dry run, with `MinDayAgeDays` 0, the default. It marks a version 1 cache version 2, absorbs the `.json.gz` day files into the archive and deletes them. Then check that no `.json.gz` file is left: one it could not read stays, listed in the report's `UnreadableDayFiles`.
3. Take a backup with 1.11.0. Going back to 1.x is a restore of it.
4. Upgrade to 2.0.0 or later.

A backup of a cache that held `.json.gz` files restores with 2.0.0 or later as it is, the `.json.gz` files ignored, except a backup of a version 1 cache, which they refuse: restore it with 1.11.0, then follow the steps above.
