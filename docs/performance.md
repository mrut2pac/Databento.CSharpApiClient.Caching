# Performance

Every release is measured with the benchmark app in [`benchmarks/`](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) on the same machine. Since 1.10.0 it reads a copy of a cache of real Databento data first; every release also runs on the same synthetic data: 740 trading days of SPXW and SPY options (cbbo-1m) and MES futures (bbo-1m), 2,074,220 contract-days and 811 million records. The machine is an AMD Ryzen 9 3900X (24 logical cores) with 64 GB RAM and a Corsair MP600 PRO LPX NVMe SSD, on Windows 10, .NET 8 and Server GC. The app generates the synthetic data from a seed, reads real data only from a copy of an existing cache, and never calls Databento; run it to get the same report for your machine.

This page shows the current release and compares it with earlier ones. Since 1.8.0 the suite runs twice, once for each archive format the compactor writes, Parquet and DbnPack, on the same day files. 1.11.0 and 2.0.0 ran only the DbnPack suites, as neither changed the Parquet archive; the Parquet figures are 1.10.0's. 2.2.0 changed neither archive's paths, so its figures are 2.0.0's. Each release's full reports, with every pass, repeat passes, allocations, garbage collections and committed memory, are [listed at the end](#full-reports).

2.0.0 changes two paths measured here: the client no longer looks for a gzipped JSON day file in the month folder before it reads a day from the archive, one file check less on each day not in a day file, and compaction cuts a symbol-day's slices from a list of record ranges, so it can encode a day of more than 2,097,152 records a few slices at a time ([#152](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/152), [#159](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/159)). The figures below are from a run on an idle machine; a first run of 2.0.0, while other programs were busy on it, read slower across the board and was set aside.

2.2.0 caches three more schemas, tbbo, imbalance and status, and moves to Databento.CSharpApiClient 3.0.0; it changes none of the paths measured here ([#168](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/168)). The express A/B in [`benchmarks/express/`](../benchmarks/express/express.ps1), which runs 2.1.2 and 2.2.0 one after the other twice each on the real data below and reads every day back from both, found the two read alike: in three runs, a few of the 24 figures each time came out faster or slower beyond the noise, in both directions, and none did so twice, while every read matched. The full suites were run for 2.2.0 too, but Windows' scheduled drive optimization of the SSD ran every other hour that night and slowed reads that 2.2.0 did not touch, day files included, so their figures were set aside and those below are still 2.0.0's.

## 2.0.0 on real data

A copy of a cache of real Databento data: 238 symbol-days of OPRA cbbo-1s over 22 days in July 2026, 18,309 of OPRA cbbo-1m over 5 days in March 2025 and 167 of CME bbo-1m over 75 days in the first quarter of 2025, 18,714 symbol-days and 0.23 GB of day files. Reading one contract's day in random order, first pass on a new client, the mean read and the reads a second:

| Schema | Readers | Day files | Parquet archive, 1.10.0 | DbnPack archive |
|---|--:|--:|--:|--:|
| OPRA cbbo-1s | 1 | 7.3 ms, 137/s | 10.6 ms, 95/s | 4.6 ms, 218/s |
| OPRA cbbo-1s | 8 | 11.8 ms, 677/s | 56.5 ms, 141/s | 10.8 ms, 738/s |
| OPRA cbbo-1m | 1 | 0.3 ms, 3,098/s | 1.6 ms, 617/s | 0.4 ms, 2,740/s |
| OPRA cbbo-1m | 8 | 0.6 ms, 14,329/s | 8.0 ms, 1,002/s | 0.6 ms, 12,957/s |
| CME bbo-1m | 1 | 0.6 ms, 1,735/s | 1.6 ms, 627/s | 0.5 ms, 1,903/s |
| CME bbo-1m | 8 | 0.5 ms, 14,715/s | 4.0 ms, 1,997/s | 0.6 ms, 13,359/s |

| Step | Parquet, 1.10.0 | DbnPack |
|---|--:|--:|
| Compact 18,714 day files, 0.23 GB, into 77 archive files | 0:21, to 0.15 GB | 0:16, to 0.14 GB |
| Unpack it back into day files | 0:29 | 0:23 |

The day file rows are from the DbnPack run. Every read was checked against the source cache's day files, or, for the months it held only as archive files, the day files the unpacker wrote from them: none differed, 24,000 reads from the restored copy alone.

- **For 1-second data the DbnPack archive is the fastest form,** 4.6 ms a day against 7.3 ms from day files with one reader, and 738 reads a second against 677 with eight.
- **For 1-minute options day files are the fastest,** 3,098 reads a second against the DbnPack archive's 2,740 with one reader and 14,329 against 12,957 with eight; on CME futures the two are close, DbnPack ahead with one reader and day files with eight.
- **Parquet is the slowest at both resolutions,** most of all with eight readers, who take turns on a file's single open reader.
- **Against 1.11.0, compaction took the same 0:16 and the unpack 0:23 against 0:25;** the DbnPack archive served 14 to 21% more reads a second with eight readers and up to 9% more with one, and day files, whose read path did not change, read faster with eight readers in this run, 14,715 reads a second of CME data against 13,059.

## 2.0.0 on synthetic data

Reading one contract's day, first pass on a new client:

| Cache | Order | Readers | Mean | p99 | Reads/s | Peak working set |
|---|---|--:|--:|--:|--:|--:|
| day files | random | 1 | 0.6 ms | 1.1 ms | 1,657 | 370 MB |
| day files | sequential | 1 | 0.3 ms | 0.5 ms | 3,159 | 345 MB |
| day files | random | 8 | 0.4 ms | 1.1 ms | 17,990 | 360 MB |
| day files | sequential | 8 | 0.4 ms | 0.8 ms | 17,979 | 353 MB |
| Parquet archive, 1.10.0 | random | 1 | 4.0 ms | 60.2 ms | 249 | 4,201 MB |
| Parquet archive, 1.10.0 | sequential | 1 | 1.7 ms | 2.7 ms | 593 | 3,679 MB |
| Parquet archive, 1.10.0 | random | 8 | 12.4 ms | 119.7 ms | 643 | 5,977 MB |
| Parquet archive, 1.10.0 | sequential | 8 | 16.0 ms | 260.6 ms | 500 | 6,210 MB |
| DbnPack archive | random | 1 | 1.5 ms | 44.0 ms | 652 | 1,308 MB |
| DbnPack archive | sequential | 1 | 0.5 ms | 0.5 ms | 2,160 | 1,302 MB |
| DbnPack archive | random | 8 | 4.1 ms | 116.4 ms | 1,945 | 1,776 MB |
| DbnPack archive | sequential | 8 | 3.7 ms | 117.1 ms | 2,151 | 2,225 MB |

The day file rows are from the DbnPack run. Repeating the same reads on the same client, a random read took 1.49 ms from the Parquet archive and 0.29 ms from the DbnPack archive with 1 reader, and with 8 readers the DbnPack archive served 23,652 random reads a second, day files 29,907.

| Step | Parquet, 1.10.0 | DbnPack |
|---|--:|--:|
| Compact 2,074,220 day files, 17.87 GB, into 102 archive files | 9:15, to 10.08 GB | 7:47, to 8.56 GB |
| Back up the archive: 103 files | 0:26 | 0:23 |
| Restore it | 0:20 | 0:18 |
| Unpack it back into 2,074,220 day files | 53:11 | 1:18:08 |
| Peak working set of the backup, the restore and the unpack | 4.7 GB, 1.6 GB, 4.7 GB | 1.9 GB, 0.9 GB, 1.9 GB |

The steps run one after another in one process, so a step's peak working set can include memory an earlier step left behind. The restored archive and the unpacked day files were read again with the same queries, and every record matched what was generated: 8,000 reads of each.

- **The DbnPack archive reads a contract's day 2.6 times as fast as the Parquet archive at random with one reader, 3.0 times with eight, and 4.3 times as fast in sequence with eight, in a third of the memory.** Eight readers share an open DbnPack file's handle and read it in parallel, while readers of a Parquet file take turns on its single open reader, so eight read it no faster than one (500 reads a second against 593). [#41](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/41) and [#45](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/45) explain why the Parquet archive will not get much faster.
- **Day files are still the fastest for random reads with one reader on this synthetic data,** 0.6 ms against 1.5 ms.
- **Against 1.11.0, first passes over the archive read about as fast,** 1.5 ms against 1.6 ms at random with one reader and 1,945 reads a second against 2,026 with eight, and repeated random reads with eight readers, which the file cache serves, rose to 23,652 a second from 19,490. Day files served 17,990 random reads a second with eight readers against 15,574.
- **Compaction took 7:47 against 1.11.0's 7:25, to the same 8.56 GB.** The unpack took 1:18:08 against 1:17:30, bound by the disk as it writes 2 million files.
- **These are not cold-disk reads:** the operating system's file cache serves part of each first pass, and first passes over the archive vary from run to run with what it holds.

## Compared with earlier releases

| | 1.8.0 Parquet | 1.10.0 Parquet | 1.8.0 DbnPack | 1.10.0 DbnPack | 1.11.0 DbnPack | 2.0.0 DbnPack |
|---|--:|--:|--:|--:|--:|--:|
| A random read from day files, 1 reader | 0.8 ms | 0.7 ms | 0.8 ms | 0.7 ms | 0.6 ms | 0.6 ms |
| Random reads a second from day files, 8 readers | 8,234 | 16,186 | 7,960 | 15,664 | 15,574 | 17,990 |
| A random read from the archive, 1 reader | 4.3 ms | 4.0 ms | 1.7 ms | 1.9 ms | 1.6 ms | 1.5 ms |
| Its p99 | 64.6 ms | 60.2 ms | 33.5 ms | 53.0 ms | 45.4 ms | 44.0 ms |
| Random reads a second from the archive, 8 readers | 474 | 643 | 1,644 | 1,420 | 2,026 | 1,945 |
| Sequential reads a second from the archive, 8 readers | 424 | 500 | 1,703 | 1,795 | 2,080 | 2,151 |
| The same random reads repeated, a second, 8 readers | 1,739 | 2,963 | 9,166 | 16,690 | 19,490 | 23,652 |
| Peak working set, sequential archive reads with 8 readers | 6.7 GB | 6.2 GB | 1.6 GB | 2.0 GB | 2.2 GB | 2.2 GB |
| Compaction | 16:14 | 9:15 | 16:02 | 10:47 | 7:25 | 7:47 |
| Archive | 10.08 GB | 10.08 GB | 10.03 GB | 8.56 GB | 8.56 GB | 8.56 GB |
| Backup, then restore of the archive | 0:28, then 0:22 | 0:26, then 0:20 | 0:29, then 0:22 | 0:23, then 0:17 | 0:20, then 0:15 | 0:23, then 0:18 |
| Unpack | 56:12 | 53:11 | 1:02:45 | 55:08 | 1:17:30 | 1:18:08 |

Since 1.8.0, day files are written as one zstd frame that states its size and read into a pooled buffer ([#86](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/86)), every DBN record is parsed in place by Databento.CSharpApiClient 2.9.1, and DbnPack files are written as `DBNPK02`, in a new encoding decoded 8 records at a time ([#83](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/83), [#85](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/85)); in 1.11.0, a DbnPack slice is encoded once, in the schema's encoding, instead of both ways ([#144](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/144)). The reads of a release whose read path did not change, such as 1.11.0's, or changed little, such as 2.0.0's, move from run to run with what the operating system's file cache holds. The [CHANGELOG](../CHANGELOG.md) lists every change.

## Full reports

- 2.0.0, also the figures of 2.2.0: [on real data](../benchmarks/results/2.0.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/2.0.0-dbnpack.md), DbnPack archive
- 1.11.0: [on real data](../benchmarks/results/1.11.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/1.11.0-dbnpack.md), DbnPack archive
- 1.10.0: on real data, [Parquet archive](../benchmarks/results/1.10.0-real.md) and [DbnPack archive](../benchmarks/results/1.10.0-real-dbnpack.md); on synthetic data, [Parquet archive](../benchmarks/results/1.10.0.md) and [DbnPack archive](../benchmarks/results/1.10.0-dbnpack.md)
- [1.8.0, Parquet archive](../benchmarks/results/1.8.0.md) and [1.8.0, DbnPack archive](../benchmarks/results/1.8.0-dbnpack.md)
- [1.7.0](../benchmarks/results/1.7.0.md)
- [1.6.2](../benchmarks/results/1.6.2.md)
