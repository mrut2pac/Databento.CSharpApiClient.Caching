# Compaction and unpacking

How `DatabentoArchiveCompactor` builds the archive and `DatabentoArchiveUnpacker` takes it apart. The [README](../README.md#compaction) has the overview and examples.

## How a file is published

Each new file is written under a temporary name, checked against its sources (by default RecordsOrBlocks: record by record, and a DbnPack day copied as its blocks byte by byte) and published by a rename. Only then are the files it replaces and its day files deleted, so a reader always finds the previous version or the new one. A run holds `cache.lock` in the cache root, so two runs never overlap.

The options also choose how empty days are kept, how new files are verified, and how old a day must be before it is archived. Optional `IArchiveDayCheck`s flag suspect days in the run's report.

## Compaction modes

`CompactionMode` chooses what a run writes for a group-month that already has a full file:

- **`Auto`**, the default: a new delta generation, or a rebuild once the next generation would reach `MaxDeltaGeneration` (9) or the delta outgrows `MaxDeltaSizePercent` (25%) of the full file.
- **`Delta`**: always a new delta generation.
- **`Full`**: always a rebuild, of each month with new day files or a delta.
- **`Rebuild`**: a rebuild of every month, also one with only a full file, with the run's settings. Run it once after an upgrade that changes how files are written, such as 1.7.0's 8,192-row groups, which months compacted by 1.6 do not have. It rewrites the whole archive every time, and a stopped run starts over.

A DbnPack month has no delta: it is rebuilt whole, with its new days in their place, by each compaction that adds days, so the delta modes and limits apply to Parquet only. The rebuild encodes only the new days. Each day it keeps is copied as its blocks, byte for byte, unless its blocks are not in the layout and encodings compaction writes today: a `DBNPK01` file's, a file of another slice length, or a day whose header is of another DBN version. Those days are encoded again, once. A copy keeps the blocks as they are, with the transforms and zstd level they were written with. Under the default `Verification`, `RecordsOrBlocks`, each copied day's blocks in the new file are compared byte by byte with its source's, and the day is decoded once and its records counted, instead of being compared record by record with records decoded from the same bytes. `EveryRecord` compares the blocks too, and then every record as well. Under `CountsOnly` or `None` a copied day is never decoded, so a source block that has gone bad on disk is copied as it is, where encoding the day again would have failed the group. With `DayChecks` for the schema, a copied day is decoded so the checks can summarize it. `Rebuild` rewrites every DbnPack month too, and encodes every day again, so a month picks up the run's settings.

## Archive formats

`ArchiveFormat` chooses what the archive files are written in, one format per cache:

- **`Parquet`**, the default: a column per field, for analytics with DuckDB, pandas or any Parquet reader, and for the client.
- **`DbnPack`**: each symbol-day's DBN recoded into blocks, its records transformed word by word and shuffled before zstd, that decode back to the exact DBN bytes, with an index that finds a day in one positional read, for a cache read by contract-day. A 1-second schema's day is kept in 15-minute slices, so a read of part of it reads only those slices. A month is one `.dbnpack` file, written as `DBNPK02`; a `DBNPK01` file from 1.8 or 1.9 is still read, and rewritten as `DBNPK02` when its month is compacted again. `DbnBlockOrder` keeps a file's symbol-days by symbol then day (the default, which suits reading one contract over consecutive days) or by day then symbol. The format is described in [dbnpack-format.md](dbnpack-format.md).

`DbnBlockCompressionLevel` sets the zstd level a DbnPack file's blocks are written at, from 1 to 19, 3 by default, the level day files are written at. A higher level trades compaction time for disk; reads take the same time at any level, and nothing in a file records the level, as a zstd frame decodes the same whatever level wrote it. zstd's levels above 19 are left out: on a whole-day block of a large schema each compressor would take hundreds of MB. On real days of the cache, with the per-word encoding:

| Level | 1-second data, 15-minute slices | 1-minute data | Encoding time |
|--:|--:|--:|--:|
| 3 | 60.6 % | 58.2 % | 1× |
| 9 | 58.0 % | 56.7 % | about 1.5–4× |
| 19 | 53.6 % | 54.7 % | about 20–30× |

The sizes are a share of the same days' `.dbn.zst` day files. A run copies the days a file keeps as their blocks, so they keep the level they were written at, and only the days it encodes take the new level; a `CompactionMode.Rebuild` run encodes every day again, at the level set.

The format is recorded in `metadata.json` when a run that is no dry run starts with another format than the one recorded, so later runs keep it with the option left unset. A run set to the other format converts each group-month it reaches, with or without new day files, and the client reads both formats meanwhile. Unpacking, export, backup and restore handle both. Recording Parquet makes the cache format version 3. Recording DbnPack makes it version 4, which 1.8 and 1.9 refuse; the first run on a version 3 DbnPack cache marks it version 4 too, before it writes a `DBNPK02` file, and a cache converted back to Parquet stays version 4 ([format versions](cache-files.md#format-versions-and-earlier-caches)). Stop hosts of 1.8 or 1.9 before the first compaction by 1.10 of a DbnPack cache: one already open does not read the version again, and would take the days of each `DBNPK02` file it cannot read for missing.

## Progress

A run first plans its work: the groups, the day files and the bytes it will read. It then tells `Progress` an `ArchiveCompactionProgress` as each group starts and again as it finishes (`GroupEnded`), so a run with fewer groups than `MaxParallelGroups`, all of them running at once, still moves, and the last group's finish is told at 100: `GroupNumber` of `PlannedGroups`, `GroupsFinished`, `DayFilesDone` of `PlannedDayFiles`, `BytesDone` of `PlannedBytes`, `PercentDone` (0 to 100), `Elapsed` and `EstimatedRemaining`. The percent and the estimate go by bytes, as neither groups nor day files measure the work. Groups differ in size by orders of magnitude, and a group that is rebuilt reads its whole archive file for even one new day file: a DbnPack file at every run that adds days, a Parquet file in `Full` or `Rebuild` mode, or in `Auto` mode once its delta reaches `MaxDeltaGeneration` or `MaxDeltaSizePercent`. So a group weighs its day files plus the archive files it takes in: its full file and delta when it is rebuilt or converted to the other format, or its previous delta when it gets the next one. A group that is only cleaned reads nothing. A run with no day files, such as a conversion, goes by the archive files it rewrites. A run that plans no bytes, or whose day files saved meanwhile outgrow its plan, goes by groups finished. `EstimatedRemaining` is `null` until the run has a pace: a finished group that read bytes, or any finished group when it goes by groups. The estimate goes by the recent pace, the work of about its last 100 groups, so a run whose later months are larger or slower than its first ones is not told it is nearly done; until then it goes by the pace since the first group finished. Groups compacted at once each hold part of the work until they end, so each running group counts as done by the time it has run at a finished group's pace, at most 95% of it.

## Server GC

With several groups compacted at once (`MaxParallelGroups`) the compactor allocates fast, and the default Workstation GC stops every thread for each collection, so more groups can end up slower, not faster. Set `<ServerGarbageCollection>true</ServerGarbageCollection>` in the host's project file and check that its `.runtimeconfig.json` has `"System.GC.Server": true`; a misspelled property name is ignored without a warning. Compacting about 4 million day files with 16 groups at once, on a real cache with an earlier version, Server GC took the estimate from about 15 hours to 37 minutes and CPU use from about 20% to 64%, with memory staying under 2.5 GB.

## Unpacking

For each group-month in scope the unpacker writes every symbol-day the archive serves, empty days included, into its day folder, reads each back and checks it, and only then deletes the month's archive files. A stop or a failure leaves them, and reads stay right, since day files are served first; a rerun keeps the day files already written. A day file or legacy day file already there is kept, being what the cache serves. A run holds `cache.lock`, as a compaction does.

- **Progress:** set `Progress` to be told an `ArchiveUnpackProgress` as each group-month starts and again as it finishes (`GroupEnded`), with `GroupNumber` of `PlannedGroups`, `GroupsFinished`, `BytesDone` of `PlannedBytes`, `PercentDone`, `Elapsed` and `EstimatedRemaining`. With a handler set, the run lists its group-months first, so it knows its size. It goes by the bytes of each group-month's archive files, as group-months differ in size by orders of magnitude. A handler that throws loses its report and changes nothing. The estimate goes by the work of about the last 100 group-months, the recent pace, not the run's average; until then it goes by the pace since the first group-month finished.
- **Run it with `DryRun` first:** day files take more room than the archive, and its report gives the bytes they need and the drive's free space. Each file also takes up to a cluster more on disk, so allow a few KB a symbol-day on top: about 4 GB over 2 million symbol-days with 4 KB clusters.
- **Run it with no cached client open:** one reads a day being unpacked from its new day file, but a read that looked for the day file just before it was written and then finds the archive gone serves the day as not cached.
- **Unreadable and stray files:** a day file that cannot be read is replaced by the archive's copy, which is what the cache would serve. An older archive file of the group, which a stopped compaction left, is deleted with the version when every day it holds with records now has a day file; when one has none, the group fails and keeps its archive, since that older file would otherwise become the version served. Compact the group first, then unpack it.
