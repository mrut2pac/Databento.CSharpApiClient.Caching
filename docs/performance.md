# Performance

Every release is measured with the benchmark app in [`benchmarks/`](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) on the same machine. Since 1.10.0 it reads a copy of a cache of real Databento data first; every release also runs on the same synthetic data: 740 trading days of SPXW and SPY options (cbbo-1m) and MES futures (bbo-1m), 2,074,220 contract-days and 811 million records, to which 3.0.0's run adds ES's order book (mbo), 740 days and 148 million records. The machine is an AMD Ryzen 9 3900X (24 logical cores) with 64 GB RAM and a Corsair MP600 PRO LPX NVMe SSD, on Windows 10, .NET 8 and Server GC. The app generates the synthetic data from a seed, reads real data only from a copy of an existing cache, and never calls Databento; run it to get the same report for your machine.

This page shows the current release and compares it with earlier ones. Since 1.8.0 the suite runs twice, once for each archive format the compactor writes, Parquet and DbnPack, on the same day files. 1.11.0, 2.0.0, 2.4.0 and 3.0.0 ran only the DbnPack suites, as none changed how the Parquet archive is written or read; the Parquet figures are 1.10.0's. 3.0.0 does move the zstd library under both formats, `ZstdSharp.Port`, from 0.8.8 to 0.9.1, whose effect on the Parquet archive was not measured. 2.2.0 and 2.3.0 changed neither archive's paths, so their figures are 2.0.0's. Each release's full reports, with every pass, repeat passes, allocations, garbage collections and committed memory, are [listed at the end](#full-reports).

2.0.0 changes two paths measured here: the client no longer looks for a gzipped JSON day file in the month folder before it reads a day from the archive, one file check less on each day not in a day file, and compaction cuts a symbol-day's slices from a list of record ranges, so it can encode a day of more than 2,097,152 records a few slices at a time ([#152](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/152), [#159](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/159)). Its figures were from a run on an idle machine; a first run of 2.0.0, while other programs were busy on it, read slower across the board and was set aside.

2.2.0 caches three more schemas, tbbo, imbalance and status, and moves to Databento.CSharpApiClient 3.0.0; it changes none of the paths measured here ([#168](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/168)). It was checked with the express A/B in [`benchmarks/express/`](../benchmarks/express/express.ps1) against 2.1.2 on the real data below, and every read of both builds matched; its figures are 2.0.0's.

2.4.0 adds the order-book schemas, mbo with a client call to read it, mbp-1 and mbp-10 without one yet, whose day files are `.dbnday` files of their own, and checks a batch folder more closely before it saves a day ([#87](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/87), [#188](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/188), [#195](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/195)); 2.3.0 splits a backup into tars of a given size, which the suite, setting none, writes as one tar as before ([#24](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/24)). None of it is on the paths the suite reads, and an express A/B of 2.3.0 against 2.4.0's code on the real data, each build twice, found no row outside its own run-to-run spread. Its reports' package line reads 2.3.0, as the version bump came after them. Windows' scheduled defragmentation overlapped part of its synthetic run's unpack, so that time is an upper bound.

3.0.0 moves to Databento.CSharpApiClient 4.0.1, whose DBN reader every day file and DbnPack read goes through, and removes calls and counts kept for older versions, none of them on the paths measured here. An express A/B of 2.4.0 against the move to the new client, on real data, each build twice, found 22 of 24 rows within their run-to-run spread, one 8.5% faster and one 4.5% slower, that one's repeat pass within the spread. The figures below are 3.0.0's, from main at 3d0f28e, the code of the release, on an idle machine; the reports' package line reads 2.4.0, as the version bump came after them.

## 3.0.0 on real data

A copy of a cache of real Databento data: 238 symbol-days of OPRA cbbo-1s over 22 days in July 2026, 18,309 of OPRA cbbo-1m over 5 days in March 2025 and 167 of CME bbo-1m over 75 days in the first quarter of 2025, 18,714 symbol-days and 0.23 GB of day files. Reading one contract's day in random order, first pass on a new client, the mean read and the reads a second:

| Schema | Readers | Day files | Parquet archive, 1.10.0 | DbnPack archive |
|---|--:|--:|--:|--:|
| OPRA cbbo-1s | 1 | 7.0 ms, 143/s | 10.6 ms, 95/s | 4.4 ms, 226/s |
| OPRA cbbo-1s | 8 | 11.4 ms, 699/s | 56.5 ms, 141/s | 10.4 ms, 764/s |
| OPRA cbbo-1m | 1 | 0.2 ms, 4,029/s | 1.6 ms, 617/s | 0.3 ms, 3,057/s |
| OPRA cbbo-1m | 8 | 0.5 ms, 14,893/s | 8.0 ms, 1,002/s | 0.6 ms, 12,850/s |
| CME bbo-1m | 1 | 0.5 ms, 1,821/s | 1.6 ms, 627/s | 0.5 ms, 1,999/s |
| CME bbo-1m | 8 | 0.5 ms, 15,548/s | 4.0 ms, 1,997/s | 0.6 ms, 13,213/s |

| Step | Parquet, 1.10.0 | DbnPack |
|---|--:|--:|
| Compact 18,714 day files, 0.23 GB, into 77 archive files | 0:21, to 0.15 GB | 0:13, to 0.14 GB |
| Unpack it back into day files | 0:29 | 0:27 |

The day file rows are from the DbnPack run. Every read was checked against the source cache's day files, or, for the months it held only as archive files, the day files the unpacker wrote from them: none differed, 24,000 reads from the restored copy alone.

- **For 1-second data the DbnPack archive is the fastest form,** 4.4 ms a day against 7.0 ms from day files with one reader, and 764 reads a second against 699 with eight.
- **For 1-minute options day files are the fastest,** 4,029 reads a second against the DbnPack archive's 3,057 with one reader and 14,893 against 12,850 with eight; on CME futures DbnPack is ahead with one reader, 1,999 against 1,821, and day files with eight, 15,548 against 13,213.
- **Parquet is the slowest at both resolutions,** most of all with eight readers, who take turns on a file's single open reader.
- **Against 2.4.0, none of the passes in the table read slower.** With eight readers they served 9 to 24% more reads a second, day files and the archive alike, which is a return to 2.0.0's figures rather than a gain: 764 from the 1-second archive against 2.4.0's 616 and 2.0.0's 738, 15,548 from CME day files against 13,801 and 14,715. The eight-reader passes move that much with the run. With one reader they served 1 to 8% more, but for 1-minute options from day files, 4,029 against 3,184 and 2.0.0's 3,098, a first pass whose repeat gained 11%. Compaction took 0:13 against 0:16 and the unpack 0:27 against 0:24.

## 3.0.0 on synthetic data

Reading one contract's day of quotes, first pass on a new client:

| Cache | Order | Readers | Mean | p99 | Reads/s | Peak working set |
|---|---|--:|--:|--:|--:|--:|
| day files | random | 1 | 0.5 ms | 1.1 ms | 1,863 | 2,317 MB |
| day files | sequential | 1 | 0.3 ms | 0.4 ms | 3,324 | 1,789 MB |
| day files | random | 8 | 0.4 ms | 0.9 ms | 17,765 | 1,273 MB |
| day files | sequential | 8 | 0.4 ms | 0.6 ms | 20,317 | 1,104 MB |
| Parquet archive, 1.10.0 | random | 1 | 4.0 ms | 60.2 ms | 249 | 4,201 MB |
| Parquet archive, 1.10.0 | sequential | 1 | 1.7 ms | 2.7 ms | 593 | 3,679 MB |
| Parquet archive, 1.10.0 | random | 8 | 12.4 ms | 119.7 ms | 643 | 5,977 MB |
| Parquet archive, 1.10.0 | sequential | 8 | 16.0 ms | 260.6 ms | 500 | 6,210 MB |
| DbnPack archive | random | 1 | 1.5 ms | 42.4 ms | 667 | 1,345 MB |
| DbnPack archive | sequential | 1 | 0.5 ms | 0.5 ms | 2,025 | 1,376 MB |
| DbnPack archive | random | 8 | 3.9 ms | 110.4 ms | 2,065 | 1,892 MB |
| DbnPack archive | sequential | 8 | 3.5 ms | 109.8 ms | 2,272 | 2,121 MB |

The day file rows are from the DbnPack run. Repeating the same reads on the same client, a random read took 1.49 ms from the Parquet archive and 0.28 ms from the DbnPack archive with 1 reader, and with 8 readers the DbnPack archive served 23,340 random reads a second, day files 31,911.

The steps' data is not the same on both sides: 3.0.0's run also holds ES's order book, 740 day files, 1.18 GB in all, which the 1.10.0 run did not have.

| Step | Parquet, 1.10.0, quotes only | DbnPack, with ES's order book |
|---|--:|--:|
| Day files compacted | 2,074,220, 17.87 GB | 2,074,960, 19.05 GB |
| Compact them | 9:15, to 102 files, 10.08 GB | 7:35, to 136 files, 9.73 GB |
| Back up the archive | 0:26 | 0:23 |
| Restore it | 0:20 | 0:21 |
| Unpack it back into day files | 53:11 | 1:14:30 |
| Peak working set of the backup, the restore and the unpack | 4.7 GB, 1.6 GB, 4.7 GB | 3.1 GB, 1.1 GB, 4.7 GB |

The quotes are 8.56 GB of the DbnPack archive, in 102 files, and ES's order book 1.18 GB, in 34. The steps run one after another in one process, so a step's peak working set can include memory an earlier step left behind: the day files' 2.3 GB above is mostly what generating them left, and the same quotes read from the unpacked day files peaked at 0.5 to 0.7 GB. The restored archive and the unpacked day files were read again with the same queries, and every record matched what was generated: 8,800 reads of each.

- **The DbnPack archive reads a contract's day 2.7 times as fast as the Parquet archive at random with one reader, 3.2 times with eight, and 4.5 times as fast in sequence with eight, in a third of the memory.** Eight readers share an open DbnPack file's handle and read it in parallel, while readers of a Parquet file take turns on its single open reader, so eight read it no faster than one (500 reads a second against 593). [#41](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/41) and [#45](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/45) explain why the Parquet archive will not get much faster.
- **Day files are still the fastest for random reads with one reader on this synthetic data,** 0.5 ms against 1.5 ms.
- **Against 2.4.0, the archive reads about as fast,** 1.5 ms against 1.6 ms at random with one reader and 2,065 reads a second against 1,857 with eight; repeated random reads with eight readers, which the file cache serves, came at 23,340 a second against 22,808.
- **Day files read faster than in 2.4.0's run, most likely from the file cache, not the code:** 17,765 random reads a second with eight readers against 11,932, and 29,299 against 15,928 from the unpacked copy. A first pass reads as fast as the file cache lets it, which in this suite depends on what earlier steps left there. 2.0.0's run read them as 3.0.0's did, 17,990 and 28,208, and an A/B of 2.0.0, 2.2.0 and 2.4.0's code on the same unpacked day files, each build four times in turn, read them equally fast, about 30,000 a second; the express A/B above found the new client no faster on day files.
- **Compaction took 7:35 against 2.4.0's 8:02, with the order book's records on top.** The unpack took 1:14:30 against 1:06:17, bound by the disk as it writes 2 million files; 2.0.0's took 1:18:08.
- **These are not cold-disk reads:** the operating system's file cache serves part of each first pass, and first passes over the archive vary from run to run with what it holds.

## 3.0.0's mbo on synthetic data

The benchmark app reads mbo an hour of a symbol-day at a time through `StreamMboAsync`, the records counted as they come and not kept, each hour checked against the generated day cut to it. The full suite holds ES's order book at 200,000 records a day, about 8,300 an hour, over 740 days, and 3.0.0's is the first full run to read it, and the first to read it from a DbnPack archive. The Parquet rows are 2.4.0's mini suite, over 260 days. Every hour read matched.

| An hour of ES mbo, first pass | Mean | p99 | Hours a second | Records a second |
|---|--:|--:|--:|--:|
| Day files, random, 1 reader | 3.9 ms | 7.4 ms | 254 | 2.1 M |
| Day files, random, 8 readers | 2.9 ms | 4.4 ms | 2,742 | 22.9 M |
| Day files, sequential, 8 readers | 3.1 ms | 12.7 ms | 2,548 | 21.2 M |
| DbnPack archive, random, 1 reader | 2.6 ms | 3.2 ms | 382 | 3.2 M |
| DbnPack archive, random, 8 readers | 2.7 ms | 3.7 ms | 2,862 | 23.9 M |
| DbnPack archive, sequential, 8 readers | 2.8 ms | 3.9 ms | 2,833 | 23.6 M |
| Parquet archive, 2.4.0, random, 1 reader | 54.2 ms | 335.2 ms | 18 | 154 K |
| Parquet archive, 2.4.0, random, 8 readers | 105.7 ms | 548.9 ms | 75 | 624 K |
| Parquet archive, 2.4.0, sequential, 8 readers | 229.8 ms | 687.3 ms | 34 | 284 K |

- **An hour reads in a few milliseconds from day files and from DbnPack alike, and keeps almost nothing:** 4 to 7 MB of heap after a pass, as the stream holds one slice at a time. Both hold the same blocks; repeated on the same client, a random hour took 2.4 ms from day files and 2.5 ms from the archive with one reader.
- **From a Parquet archive an hour costs its whole day,** about 20 times a DbnPack archive's hour with one reader; sequential reads with eight readers take turns on a file's single open reader, as quotes' do. For order-book data read by the hour, keep day files or compact to DbnPack.

## Compared with earlier releases

| | 1.8.0 Parquet | 1.10.0 Parquet | 1.8.0 DbnPack | 1.10.0 DbnPack | 1.11.0 DbnPack | 2.0.0 DbnPack | 2.4.0 DbnPack | 3.0.0 DbnPack |
|---|--:|--:|--:|--:|--:|--:|--:|--:|
| A random read from day files, 1 reader | 0.8 ms | 0.7 ms | 0.8 ms | 0.7 ms | 0.6 ms | 0.6 ms | 0.7 ms | 0.5 ms |
| Random reads a second from day files, 8 readers | 8,234 | 16,186 | 7,960 | 15,664 | 15,574 | 17,990 | 11,932 | 17,765 |
| A random read from the archive, 1 reader | 4.3 ms | 4.0 ms | 1.7 ms | 1.9 ms | 1.6 ms | 1.5 ms | 1.6 ms | 1.5 ms |
| Its p99 | 64.6 ms | 60.2 ms | 33.5 ms | 53.0 ms | 45.4 ms | 44.0 ms | 46.4 ms | 42.4 ms |
| Random reads a second from the archive, 8 readers | 474 | 643 | 1,644 | 1,420 | 2,026 | 1,945 | 1,857 | 2,065 |
| Sequential reads a second from the archive, 8 readers | 424 | 500 | 1,703 | 1,795 | 2,080 | 2,151 | 1,925 | 2,272 |
| The same random reads repeated, a second, 8 readers | 1,739 | 2,963 | 9,166 | 16,690 | 19,490 | 23,652 | 22,808 | 23,340 |
| Peak working set, sequential archive reads with 8 readers | 6.7 GB | 6.2 GB | 1.6 GB | 2.0 GB | 2.2 GB | 2.2 GB | 2.3 GB | 2.1 GB |
| Compaction | 16:14 | 9:15 | 16:02 | 10:47 | 7:25 | 7:47 | 8:02 | 7:35 * |
| Archive | 10.08 GB | 10.08 GB | 10.03 GB | 8.56 GB | 8.56 GB | 8.56 GB | 8.56 GB | 8.56 GB |
| Backup, then restore of the archive | 0:28, then 0:22 | 0:26, then 0:20 | 0:29, then 0:22 | 0:23, then 0:17 | 0:20, then 0:15 | 0:23, then 0:18 | 0:21, then 0:20 | 0:23, then 0:21 * |
| Unpack | 56:12 | 53:11 | 1:02:45 | 55:08 | 1:17:30 | 1:18:08 | 1:06:17 | 1:14:30 * |

The reads and the archive's size are the quotes' in every column. The times marked * also cover ES's order book, 1.18 GB of day files the other columns' runs did not have.

Since 1.8.0, day files are written as one zstd frame that states its size and read into a pooled buffer ([#86](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/86)), every DBN record is parsed in place by Databento.CSharpApiClient 2.9.1, and DbnPack files are written as `DBNPK02`, in a new encoding decoded 8 records at a time ([#83](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/83), [#85](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/85)); in 1.11.0, a DbnPack slice is encoded once, in the schema's encoding, instead of both ways ([#144](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/144)). The reads of a release whose read path did not change, such as 1.11.0's, or changed little, such as 2.0.0's, move from run to run with what the operating system's file cache holds. The [CHANGELOG](../CHANGELOG.md) lists every change.

## Full reports

- 3.0.0: [on real data](../benchmarks/results/3.0.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/3.0.0-dbnpack.md), ES's mbo included, DbnPack archive
- 2.4.0: [on real data](../benchmarks/results/2.4.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/2.4.0-dbnpack.md), DbnPack archive; [the mini suite with ES's mbo](../benchmarks/results/2.4.0-mini-mbo.md), Parquet archive
- 2.0.0, also the figures of 2.2.0 and 2.3.0: [on real data](../benchmarks/results/2.0.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/2.0.0-dbnpack.md), DbnPack archive
- 1.11.0: [on real data](../benchmarks/results/1.11.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/1.11.0-dbnpack.md), DbnPack archive
- 1.10.0: on real data, [Parquet archive](../benchmarks/results/1.10.0-real.md) and [DbnPack archive](../benchmarks/results/1.10.0-real-dbnpack.md); on synthetic data, [Parquet archive](../benchmarks/results/1.10.0.md) and [DbnPack archive](../benchmarks/results/1.10.0-dbnpack.md)
- [1.8.0, Parquet archive](../benchmarks/results/1.8.0.md) and [1.8.0, DbnPack archive](../benchmarks/results/1.8.0-dbnpack.md)
- [1.7.0](../benchmarks/results/1.7.0.md)
- [1.6.2](../benchmarks/results/1.6.2.md)
