# Performance

Every release is measured with the benchmark app in [`benchmarks/`](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) on the same machine. Since 1.10.0 it reads a copy of a cache of real Databento data first; every release also runs on the same synthetic data: 740 trading days of SPXW and SPY options (cbbo-1m) and MES futures (bbo-1m), 2,074,220 contract-days and 811 million records. The machine is an AMD Ryzen 9 3900X (24 logical cores) with 64 GB RAM and a Corsair MP600 PRO LPX NVMe SSD, on Windows 10, .NET 8 and Server GC. The app generates the synthetic data from a seed, reads real data only from a copy of an existing cache, and never calls Databento; run it to get the same report for your machine.

This page shows the current release and compares it with earlier ones. Since 1.8.0 the suite runs twice, once for each archive format the compactor writes, Parquet and DbnPack, on the same day files. 1.11.0, 2.0.0 and 2.4.0 ran only the DbnPack suites, as none changed the Parquet archive; the Parquet figures are 1.10.0's. 2.2.0 and 2.3.0 changed neither archive's paths, so their figures are 2.0.0's. Each release's full reports, with every pass, repeat passes, allocations, garbage collections and committed memory, are [listed at the end](#full-reports).

2.0.0 changes two paths measured here: the client no longer looks for a gzipped JSON day file in the month folder before it reads a day from the archive, one file check less on each day not in a day file, and compaction cuts a symbol-day's slices from a list of record ranges, so it can encode a day of more than 2,097,152 records a few slices at a time ([#152](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/152), [#159](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/159)). Its figures were from a run on an idle machine; a first run of 2.0.0, while other programs were busy on it, read slower across the board and was set aside.

2.2.0 caches three more schemas, tbbo, imbalance and status, and moves to Databento.CSharpApiClient 3.0.0; it changes none of the paths measured here ([#168](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/168)). It was checked with the express A/B in [`benchmarks/express/`](../benchmarks/express/express.ps1) against 2.1.2 on the real data below, and every read of both builds matched; its figures are 2.0.0's.

2.4.0 adds the order-book schemas, mbo with a client call to read it, mbp-1 and mbp-10 without one yet, whose day files are `.dbnday` files of their own, and checks a batch folder more closely before it saves a day ([#87](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/87), [#188](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/188), [#195](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/195)); 2.3.0 splits a backup into tars of a given size, which the suite, setting none, writes as one tar as before ([#24](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/24)). None of it is on the paths the suite reads, and an express A/B of 2.3.0 against 2.4.0's code on the real data, each build twice, found no row outside its own run-to-run spread. The figures below are 2.4.0's, from main at 5c3a468, the code of the release; the reports' package line reads 2.3.0, as the version bump came after them. Windows' scheduled defragmentation ran during parts of the night: the real-data figures below are from a third run of that suite, on an idle machine, after it had overlapped two, and on synthetic data it overlapped the first 27 minutes of the unpack, so the unpack's time is an upper bound, while every other time and every read pass on this page is from an idle machine.

## 2.4.0 on real data

A copy of a cache of real Databento data: 238 symbol-days of OPRA cbbo-1s over 22 days in July 2026, 18,309 of OPRA cbbo-1m over 5 days in March 2025 and 167 of CME bbo-1m over 75 days in the first quarter of 2025, 18,714 symbol-days and 0.23 GB of day files. Reading one contract's day in random order, first pass on a new client, the mean read and the reads a second:

| Schema | Readers | Day files | Parquet archive, 1.10.0 | DbnPack archive |
|---|--:|--:|--:|--:|
| OPRA cbbo-1s | 1 | 7.0 ms, 142/s | 10.6 ms, 95/s | 4.7 ms, 215/s |
| OPRA cbbo-1s | 8 | 12.8 ms, 623/s | 56.5 ms, 141/s | 13.0 ms, 616/s |
| OPRA cbbo-1m | 1 | 0.3 ms, 3,184/s | 1.6 ms, 617/s | 0.4 ms, 2,840/s |
| OPRA cbbo-1m | 8 | 0.6 ms, 13,503/s | 8.0 ms, 1,002/s | 0.7 ms, 11,575/s |
| CME bbo-1m | 1 | 0.6 ms, 1,769/s | 1.6 ms, 627/s | 0.5 ms, 1,906/s |
| CME bbo-1m | 8 | 0.6 ms, 13,801/s | 4.0 ms, 1,997/s | 0.7 ms, 12,100/s |

| Step | Parquet, 1.10.0 | DbnPack |
|---|--:|--:|
| Compact 18,714 day files, 0.23 GB, into 77 archive files | 0:21, to 0.15 GB | 0:16, to 0.14 GB |
| Unpack it back into day files | 0:29 | 0:24 |

The day file rows are from the DbnPack run. Every read was checked against the source cache's day files, or, for the months it held only as archive files, the day files the unpacker wrote from them: none differed, 24,000 reads from the restored copy alone.

- **For 1-second data the DbnPack archive is the fastest form with one reader,** 4.7 ms a day against 7.0 ms from day files; with eight the two are even, 616 reads a second against 623.
- **For 1-minute options day files are the fastest,** 3,184 reads a second against the DbnPack archive's 2,840 with one reader and 13,503 against 11,575 with eight; on CME futures DbnPack is ahead with one reader, 1,906 against 1,769, and day files with eight, 13,801 against 12,100.
- **Parquet is the slowest at both resolutions,** most of all with eight readers, who take turns on a file's single open reader.
- **Against 2.0.0, compaction took the same 0:16 and the unpack 0:24 against 0:23;** with one reader day files and the DbnPack archive read within 4% of 2.0.0, and with eight they served 6 to 17% fewer reads a second, day files and the archive alike: 616 against 738 from the 1-second archive, 13,801 against 14,715 from CME day files. 2.2.0's run of the same suite, not published, served fewer still with eight readers, 386 a second from the 1-second archive, so the eight-reader passes move with the run.

## 2.4.0 on synthetic data

Reading one contract's day, first pass on a new client:

| Cache | Order | Readers | Mean | p99 | Reads/s | Peak working set |
|---|---|--:|--:|--:|--:|--:|
| day files | random | 1 | 0.7 ms | 1.3 ms | 1,440 | 369 MB |
| day files | sequential | 1 | 0.5 ms | 0.8 ms | 2,182 | 352 MB |
| day files | random | 8 | 0.7 ms | 1.7 ms | 11,932 | 369 MB |
| day files | sequential | 8 | 0.6 ms | 1.3 ms | 13,544 | 346 MB |
| Parquet archive, 1.10.0 | random | 1 | 4.0 ms | 60.2 ms | 249 | 4,201 MB |
| Parquet archive, 1.10.0 | sequential | 1 | 1.7 ms | 2.7 ms | 593 | 3,679 MB |
| Parquet archive, 1.10.0 | random | 8 | 12.4 ms | 119.7 ms | 643 | 5,977 MB |
| Parquet archive, 1.10.0 | sequential | 8 | 16.0 ms | 260.6 ms | 500 | 6,210 MB |
| DbnPack archive | random | 1 | 1.6 ms | 46.4 ms | 629 | 1,085 MB |
| DbnPack archive | sequential | 1 | 0.5 ms | 0.5 ms | 2,163 | 1,237 MB |
| DbnPack archive | random | 8 | 4.3 ms | 125.8 ms | 1,857 | 1,799 MB |
| DbnPack archive | sequential | 8 | 4.2 ms | 121.1 ms | 1,925 | 2,281 MB |

The day file rows are from the DbnPack run. Repeating the same reads on the same client, a random read took 1.49 ms from the Parquet archive and 0.28 ms from the DbnPack archive with 1 reader, and with 8 readers the DbnPack archive served 22,808 random reads a second, day files 28,887.

| Step | Parquet, 1.10.0 | DbnPack |
|---|--:|--:|
| Compact 2,074,220 day files, 17.87 GB, into 102 archive files | 9:15, to 10.08 GB | 8:02, to 8.56 GB |
| Back up the archive: 103 files | 0:26 | 0:21 |
| Restore it | 0:20 | 0:20 |
| Unpack it back into 2,074,220 day files | 53:11 | 1:06:17 |
| Peak working set of the backup, the restore and the unpack | 4.7 GB, 1.6 GB, 4.7 GB | 1.9 GB, 0.1 GB, 1.0 GB |

The steps run one after another in one process, so a step's peak working set can include memory an earlier step left behind; in 2.4.0's run the restore, the unpack and the reads after them ran a second time, in a process of their own, to repeat the reads of the unpacked day files, which the defragmentation had overlapped, so the restore's and the unpack's peaks hold no memory left by earlier steps. The restore's 0:20 is from the first run, on an idle machine; its 0.1 GB peak and the report's 0:27 are the second run's, which the defragmentation overlapped. The restored archive and the unpacked day files were read again with the same queries, and every record matched what was generated: 8,000 reads of each.

- **The DbnPack archive reads a contract's day 2.5 times as fast as the Parquet archive at random with one reader, 2.9 times with eight, and 3.9 times as fast in sequence with eight, in a third of the memory.** Eight readers share an open DbnPack file's handle and read it in parallel, while readers of a Parquet file take turns on its single open reader, so eight read it no faster than one (500 reads a second against 593). [#41](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/41) and [#45](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/45) explain why the Parquet archive will not get much faster.
- **Day files are still the fastest for random reads with one reader on this synthetic data,** 0.7 ms against 1.6 ms.
- **Against 2.0.0, first passes over the archive read about as fast,** 1.6 ms against 1.5 ms at random with one reader and 1,857 reads a second against 1,945 with eight, and repeated random reads with eight readers, which the file cache serves, served 22,808 a second against 23,652.
- **Day files read slower than in 2.0.0's run,** 11,932 random reads a second with eight readers against 17,990, and the unpacked copy 15,928 against 28,208. 2.2.0's two runs, not published, read the day files nearly as slowly, 12,969 and 12,862. It is not the code: an A/B of 2.0.0, 2.2.0 and 2.4.0's code reading the same unpacked day files, each build four times in turn, read them equally fast, about 30,000 random reads a second with eight readers, and the very first pass of it, before the file cache held them, read 9,894. A first pass reads as fast as the file cache lets it, which in this suite depends on what earlier steps left there.
- **Compaction took 8:02 against 2.0.0's 7:47, to the same 8.56 GB.** The unpack took 1:06:17 against 1:18:08, bound by the disk as it writes 2 million files.
- **These are not cold-disk reads:** the operating system's file cache serves part of each first pass, and first passes over the archive vary from run to run with what it holds.

## 2.4.0's mbo on synthetic data

The benchmark app reads mbo since 2.4.0: an hour of a symbol-day at a time through `StreamMboAsync`, the records counted as they come and not kept, each hour checked against the generated day cut to it. The mini suite, `benchmark-mini.json`, adds ES's order book at 200,000 records a day, about 8,300 an hour, over 260 days; its Parquet archive, the suite's default, gives an hour's whole day, while day files give only the slices that cover it. Every hour read matched.

| An hour of ES mbo, first pass | Mean | p99 | Hours a second | Records a second |
|---|--:|--:|--:|--:|
| Day files, random, 1 reader | 3.9 ms | 8.9 ms | 259 | 2.2 M |
| Day files, random, 8 readers | 2.6 ms | 3.6 ms | 3,070 | 25.6 M |
| Parquet archive, random, 1 reader | 54.2 ms | 335.2 ms | 18 | 154 K |
| Parquet archive, random, 8 readers | 105.7 ms | 548.9 ms | 75 | 624 K |
| Parquet archive, sequential, 8 readers | 229.8 ms | 687.3 ms | 34 | 284 K |

- **An hour from day files reads in a few milliseconds and keeps almost nothing:** 4 MB of heap after the pass, as the stream holds one slice at a time.
- **From a Parquet archive an hour costs its whole day,** about 15 times a day file's hour; sequential reads with eight readers take turns on a file's single open reader, as quotes' do.
- **Windows' scheduled defragmentation ran during the restored copy's passes and the unpack,** so those times in [the report](../benchmarks/results/2.4.0-mini-mbo.md) are upper bounds; the passes above ran on an idle machine. The full suite measures mbo, and a DbnPack archive's hours, from the next release on.

## Compared with earlier releases

| | 1.8.0 Parquet | 1.10.0 Parquet | 1.8.0 DbnPack | 1.10.0 DbnPack | 1.11.0 DbnPack | 2.0.0 DbnPack | 2.4.0 DbnPack |
|---|--:|--:|--:|--:|--:|--:|--:|
| A random read from day files, 1 reader | 0.8 ms | 0.7 ms | 0.8 ms | 0.7 ms | 0.6 ms | 0.6 ms | 0.7 ms |
| Random reads a second from day files, 8 readers | 8,234 | 16,186 | 7,960 | 15,664 | 15,574 | 17,990 | 11,932 |
| A random read from the archive, 1 reader | 4.3 ms | 4.0 ms | 1.7 ms | 1.9 ms | 1.6 ms | 1.5 ms | 1.6 ms |
| Its p99 | 64.6 ms | 60.2 ms | 33.5 ms | 53.0 ms | 45.4 ms | 44.0 ms | 46.4 ms |
| Random reads a second from the archive, 8 readers | 474 | 643 | 1,644 | 1,420 | 2,026 | 1,945 | 1,857 |
| Sequential reads a second from the archive, 8 readers | 424 | 500 | 1,703 | 1,795 | 2,080 | 2,151 | 1,925 |
| The same random reads repeated, a second, 8 readers | 1,739 | 2,963 | 9,166 | 16,690 | 19,490 | 23,652 | 22,808 |
| Peak working set, sequential archive reads with 8 readers | 6.7 GB | 6.2 GB | 1.6 GB | 2.0 GB | 2.2 GB | 2.2 GB | 2.3 GB |
| Compaction | 16:14 | 9:15 | 16:02 | 10:47 | 7:25 | 7:47 | 8:02 |
| Archive | 10.08 GB | 10.08 GB | 10.03 GB | 8.56 GB | 8.56 GB | 8.56 GB | 8.56 GB |
| Backup, then restore of the archive | 0:28, then 0:22 | 0:26, then 0:20 | 0:29, then 0:22 | 0:23, then 0:17 | 0:20, then 0:15 | 0:23, then 0:18 | 0:21, then 0:20 |
| Unpack | 56:12 | 53:11 | 1:02:45 | 55:08 | 1:17:30 | 1:18:08 | 1:06:17 |

Since 1.8.0, day files are written as one zstd frame that states its size and read into a pooled buffer ([#86](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/86)), every DBN record is parsed in place by Databento.CSharpApiClient 2.9.1, and DbnPack files are written as `DBNPK02`, in a new encoding decoded 8 records at a time ([#83](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/83), [#85](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/85)); in 1.11.0, a DbnPack slice is encoded once, in the schema's encoding, instead of both ways ([#144](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/144)). The reads of a release whose read path did not change, such as 1.11.0's, or changed little, such as 2.0.0's, move from run to run with what the operating system's file cache holds. The [CHANGELOG](../CHANGELOG.md) lists every change.

## Full reports

- 2.4.0: [on real data](../benchmarks/results/2.4.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/2.4.0-dbnpack.md), DbnPack archive; [the mini suite with ES's mbo](../benchmarks/results/2.4.0-mini-mbo.md), Parquet archive
- 2.0.0, also the figures of 2.2.0 and 2.3.0: [on real data](../benchmarks/results/2.0.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/2.0.0-dbnpack.md), DbnPack archive
- 1.11.0: [on real data](../benchmarks/results/1.11.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/1.11.0-dbnpack.md), DbnPack archive
- 1.10.0: on real data, [Parquet archive](../benchmarks/results/1.10.0-real.md) and [DbnPack archive](../benchmarks/results/1.10.0-real-dbnpack.md); on synthetic data, [Parquet archive](../benchmarks/results/1.10.0.md) and [DbnPack archive](../benchmarks/results/1.10.0-dbnpack.md)
- [1.8.0, Parquet archive](../benchmarks/results/1.8.0.md) and [1.8.0, DbnPack archive](../benchmarks/results/1.8.0-dbnpack.md)
- [1.7.0](../benchmarks/results/1.7.0.md)
- [1.6.2](../benchmarks/results/1.6.2.md)
