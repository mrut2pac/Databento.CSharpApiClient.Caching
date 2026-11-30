# Compaction and unpacking

How `DatabentoArchiveCompactor` builds the archive and `DatabentoArchiveUnpacker` takes it apart. The [README](../README.md#compaction) has the overview and examples.

## How a file is published

Each new file is written under a temporary name, checked against its sources (record by record, by default) and published by a rename. Only then are the files it replaces and its day files deleted, so a reader always finds the previous version or the new one. A run holds `cache.lock` in the cache root, so two runs never overlap.

The options also choose how empty days are kept, how new files are verified, and how old a day must be before it is archived. Optional `IArchiveDayCheck`s flag suspect days in the run's report.

## Compaction modes

`CompactionMode` chooses what a run writes for a group-month that already has a full file:

- **`Auto`**, the default: a new delta generation, or a rebuild once the next generation would reach `MaxDeltaGeneration` (9) or the delta outgrows `MaxDeltaSizePercent` (25%) of the full file.
- **`Delta`**: always a new delta generation.
- **`Full`**: always a rebuild, of each month with new day files or a delta.
- **`Rebuild`**: a rebuild of every month, also one with only a full file, with the run's settings. Run it once after an upgrade that changes how files are written, such as 1.7.0's 8,192-row groups, which months compacted by 1.6 do not have. It rewrites the whole archive every time, and a stopped run starts over.

A DbnPack month has no delta: it is rebuilt whole, with its new days in their place, by each compaction that adds days, so the delta modes and limits apply to Parquet only. `Rebuild` rewrites every DbnPack month too.

## Archive formats

`ArchiveFormat` chooses what the archive files are written in, one format per cache:

- **`Parquet`**, the default: a column per field, for analytics with DuckDB, pandas or any Parquet reader, and for the client.
- **`DbnPack`**: each symbol-day's DBN recoded into a block, delta-encoded and shuffled before zstd, that decodes back to the exact DBN bytes, with an index that finds a block in one positional read, for a cache read by contract-day. A month is one `.dbnpack` file. `DbnBlockOrder` keeps a file's symbol-days by symbol then day (the default, which suits reading one contract over consecutive days) or by day then symbol. The format is described in [dbnpack-format.md](dbnpack-format.md).

The format is recorded in `metadata.json` when a run that is no dry run starts with another format than the one recorded, so later runs keep it with the option left unset. A run set to the other format converts each group-month it reaches, with or without new day files, and the client reads both formats meanwhile. Unpacking, export, backup and restore handle both. Recording a format makes the cache format version 3 ([format versions](cache-files.md#format-versions-and-earlier-caches)).

## Progress

A run first counts the groups and day files it will compact, then tells `Progress` an `ArchiveCompactionProgress` as it starts each group: `GroupNumber` of `PlannedGroups`, `GroupsFinished`, `DayFilesDone` of `PlannedDayFiles`, `PercentDone` (0 to under 100), `Elapsed` and `EstimatedRemaining`. Groups differ in size by orders of magnitude, so the percent and the estimate go by day files. They go by groups finished instead when the run rewrites groups whole with no day files to pace them by: a `Rebuild`, a run that converts groups to the other archive format, a `Full` run that folds a delta into a group with no day files, or a run that found no day files at all. One such group in the plan is enough, so a conversion with a handful of new day files still goes by groups. A run whose day files outgrow its plan, as days saved meanwhile add to it, goes by groups from then on. `EstimatedRemaining` is `null` until the run has a pace: a group finished, with day files when it goes by day files.

## Server GC

With several groups compacted at once (`MaxParallelGroups`) the compactor allocates fast, and the default Workstation GC stops every thread for each collection, so more groups can end up slower, not faster. Set `<ServerGarbageCollection>true</ServerGarbageCollection>` in the host's project file and check that its `.runtimeconfig.json` has `"System.GC.Server": true`; a misspelled property name is ignored without a warning. Compacting about 4 million day files with 16 groups at once, on a real cache with an earlier version, Server GC took the estimate from about 15 hours to 37 minutes and CPU use from about 20% to 64%, with memory staying under 2.5 GB.

## Unpacking

For each group-month in scope the unpacker writes every symbol-day the archive serves, empty days included, into its day folder, reads each back and checks it, and only then deletes the month's archive files. A stop or a failure leaves them, and reads stay right, since day files are served first; a rerun keeps the day files already written. A day file or legacy day file already there is kept, being what the cache serves. A run holds `cache.lock`, as a compaction does.

- **Run it with `DryRun` first:** day files take more room than the archive, and its report gives the bytes they need and the drive's free space. Each file also takes up to a cluster more on disk, so allow a few KB a symbol-day on top: about 4 GB over 2 million symbol-days with 4 KB clusters.
- **Run it with no cached client open:** one reads a day being unpacked from its new day file, but a read that looked for the day file just before it was written and then finds the archive gone serves the day as not cached.
- **Unreadable and stray files:** a day file that cannot be read is replaced by the archive's copy, which is what the cache would serve. An older archive file of the group, which a stopped compaction left, is deleted with the version when every day it holds with records now has a day file; when one has none, the group fails and keeps its archive, since that older file would otherwise become the version served. Compact the group first, then unpack it.
