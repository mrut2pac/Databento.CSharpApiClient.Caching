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
```

## Day files

Each holds one symbol's records for one UTC day as DBN, zstd-compressed, in a folder per day, so a month folder holds at most 31 day folders and its archive files. The file's metadata names its dataset, schema, day and symbol, so Databento's own tools (the `dbn` CLI, the Python `databento` package) and the client's `DbnReader` read it as it is. A file of no records means the day was asked for and holds no data.

## Archive files

The compactor folds day files into an archive, one per dataset, schema, group and month: in Parquet, the default, a full file and at most one delta; in [DbnPack](dbnpack-format.md), one file. The group is the parent symbol for OPRA options (`SPXW.OPT`) and CME futures (`MNQ.FUT`), and the symbol itself otherwise. The Parquet files have one column per record field, plus `raw_symbol` and `date`, so DuckDB, pandas or any Parquet reader can query them directly. DbnPack files are read by the cached client and unpacked by the unpacker.

## Format versions and earlier caches

`metadata.json` records the cache's format version and day cutoff, and, once a compaction has chosen one, its archive format.

- **Version 1, before 1.7.0:** day files were Databento's JSON records, gzip-compressed (`.json.gz`), in the month folder. They are still read, from where they are, after the day file of the same day if there is one; the compactor absorbs them like any day file, and a backup of such a cache restores as it is.
- **Version 2:** opening a cache of format version 1 marks it version 2, rewriting no day file, so an older build refuses it rather than taking its DBN day files for missing days.
- **Version 3, from 1.8.0:** a cache that records an archive format, which versions before 1.8.0 refuse rather than take its `.dbnpack` files' days for missing. It stays version 3 when converted back to Parquet.
- **Version 4, from 1.10.0:** a cache set to DbnPack, whose `.dbnpack` files may be `DBNPK02`, which 1.8 and 1.9 refuse rather than take those files' days for missing and download them again. A version 3 cache set to DbnPack is marked version 4 by the first compaction, before it writes a file; a Parquet cache stays version 3. It stays version 4 when converted back to Parquet.

> [!CAUTION]
> Going back to an older build is not supported.
