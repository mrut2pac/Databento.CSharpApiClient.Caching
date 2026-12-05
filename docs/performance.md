# Performance

Every release is measured with the benchmark app in [`benchmarks/`](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) on the same machine. Since 1.10.0 it reads a copy of a cache of real Databento data first; every release also runs on the same synthetic data: 740 trading days of SPXW and SPY options (cbbo-1m) and MES futures (bbo-1m), 2,074,220 contract-days and 811 million records. The machine is an AMD Ryzen 9 3900X (24 logical cores) with 64 GB RAM and a Corsair MP600 PRO LPX NVMe SSD, on Windows 10, .NET 8 and Server GC. The app generates the synthetic data from a seed, reads real data only from a copy of an existing cache, and never calls Databento; run it to get the same report for your machine.

This page shows the current release and compares it with 1.8.0, the last release measured before it. Since 1.8.0 the suite runs twice, once for each archive format the compactor writes, Parquet and DbnPack, on the same day files. Each release's full reports, with every pass, repeat passes, allocations, garbage collections and committed memory, are [listed at the end](#full-reports).

## 1.10.0 on real data

A copy of a cache of real Databento data: 238 symbol-days of OPRA cbbo-1s over 22 days in July 2026, 18,309 of OPRA cbbo-1m over 5 days in March 2025 and 167 of CME bbo-1m over 75 days in the first quarter of 2025, 18,714 symbol-days and 0.23 GB of day files. The suite ran twice on it, with each archive format. Reading one contract's day in random order, first pass on a new client, the mean read and the reads a second:

| Schema | Readers | Day files | Parquet archive | DbnPack archive |
|---|--:|--:|--:|--:|
| OPRA cbbo-1s | 1 | 8.1 ms, 124/s | 10.6 ms, 95/s | 5.4 ms, 185/s |
| OPRA cbbo-1s | 8 | 19.0 ms, 420/s | 56.5 ms, 141/s | 16.7 ms, 479/s |
| OPRA cbbo-1m | 1 | 0.3 ms, 3,616/s | 1.6 ms, 617/s | 0.5 ms, 2,031/s |
| OPRA cbbo-1m | 8 | 0.7 ms, 12,197/s | 8.0 ms, 1,002/s | 0.9 ms, 9,104/s |
| CME bbo-1m | 1 | 0.6 ms, 1,646/s | 1.6 ms, 627/s | 0.6 ms, 1,549/s |
| CME bbo-1m | 8 | 0.8 ms, 9,395/s | 4.0 ms, 1,997/s | 0.9 ms, 8,450/s |

| Step | Parquet | DbnPack |
|---|--:|--:|
| Compact 18,714 day files, 0.23 GB, into 77 archive files | 0:21, to 0.15 GB | 0:21, to 0.14 GB |
| Unpack it back into day files | 0:29 | 0:29 |

The day file rows are from the Parquet run. Every read was checked against the source cache's day files, or, for the months it held only as archive files, the day files the unpacker wrote from them: none differed, 24,000 reads from the restored copy alone in each run.

- **For 1-second data the DbnPack archive is the fastest form,** 5.4 ms a day against 8.1 ms from day files with one reader.
- **For 1-minute data day files are the fastest,** with DbnPack as fast on CME futures; on OPRA options DbnPack served 2,031 reads a second against 3,616 with one reader, and 9,104 against 12,197 with eight.
- **Parquet is the slowest at both resolutions,** most of all with eight readers, who take turns on a file's single open reader.

## 1.10.0 on synthetic data

Reading one contract's day, first pass on a new client:

| Cache | Order | Readers | Mean | p99 | Reads/s | Peak working set |
|---|---|--:|--:|--:|--:|--:|
| day files | random | 1 | 0.7 ms | 1.9 ms | 1,461 | 363 MB |
| day files | sequential | 1 | 0.4 ms | 0.8 ms | 2,794 | 352 MB |
| day files | random | 8 | 0.5 ms | 1.5 ms | 16,186 | 379 MB |
| day files | sequential | 8 | 0.5 ms | 1.0 ms | 17,129 | 352 MB |
| Parquet archive | random | 1 | 4.0 ms | 60.2 ms | 249 | 4,201 MB |
| Parquet archive | sequential | 1 | 1.7 ms | 2.7 ms | 593 | 3,679 MB |
| Parquet archive | random | 8 | 12.4 ms | 119.7 ms | 643 | 5,977 MB |
| Parquet archive | sequential | 8 | 16.0 ms | 260.6 ms | 500 | 6,210 MB |
| DbnPack archive | random | 1 | 1.9 ms | 53.0 ms | 536 | 1,192 MB |
| DbnPack archive | sequential | 1 | 0.6 ms | 0.8 ms | 1,786 | 1,262 MB |
| DbnPack archive | random | 8 | 5.6 ms | 154.6 ms | 1,420 | 1,920 MB |
| DbnPack archive | sequential | 8 | 4.5 ms | 125.6 ms | 1,795 | 2,017 MB |

The day file rows are from the Parquet run; the DbnPack run read the same day files with the same means, and a p99 of 1.4 ms for random reads with 8 readers. Repeating the same reads on the same client, a random read took 1.49 ms from the Parquet archive and 0.36 ms from the DbnPack archive with 1 reader, and with 8 readers the DbnPack archive served 16,690 random reads a second, day files 26,346.

| Step | Parquet | DbnPack |
|---|--:|--:|
| Compact 2,074,220 day files, 17.87 GB, into 102 archive files | 9:15, to 10.08 GB | 10:47, to 8.56 GB |
| Back up the archive: 103 files | 0:26 | 0:23 |
| Restore it | 0:20 | 0:17 |
| Unpack it back into 2,074,220 day files | 53:11 | 55:08 |
| Peak working set of the backup, the restore and the unpack | 4.7 GB, 1.6 GB, 4.7 GB | 1.7 GB, 0.8 GB, 1.8 GB |

The steps run one after another in one process, so a step's peak working set can include memory an earlier step left behind. The restored archive and the unpacked day files were read again with the same queries, and every record matched what was generated: 8,000 reads of each, in both runs.

- **The DbnPack archive reads a contract's day about twice as fast as the Parquet archive at random, with one reader or eight, and 3.6 times as fast in sequence with eight, in a third of the memory.** Eight readers share an open DbnPack file's handle and read it in parallel, while readers of a Parquet file take turns on its single open reader, so eight read it no faster than one (500 reads a second against 593). [#41](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/41) and [#45](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/45) explain why the Parquet archive will not get much faster.
- **Day files are still the fastest for random reads with one reader on this synthetic data,** 0.7 ms against 1.9 ms.
- **A first pass over the DbnPack archive has a longer tail than with 1.8.0:** the p99 of a first random pass is 53.0 ms against 33.5 ms with one reader, and 154.6 ms against 101.8 ms with eight, while the median read is faster, 0.40 ms against 0.65 ms with one reader and 0.56 ms against 1.03 ms with eight. Every repeat pass is faster than with 1.8.0.
- **The DbnPack archive takes 8.56 GB, from 10.03 GB with 1.8.0's encoding; the Parquet archive 10.08 GB.** Synthetic quotes compress differently from real ones.
- **These are not cold-disk reads:** the operating system's file cache serves part of each first pass, and first passes over the archive vary from run to run with what it holds.

## Compared with 1.8.0

| | 1.8.0 Parquet | 1.10.0 Parquet | 1.8.0 DbnPack | 1.10.0 DbnPack |
|---|--:|--:|--:|--:|
| A random read from day files, 1 reader | 0.8 ms | 0.7 ms | 0.8 ms | 0.7 ms |
| Random reads a second from day files, 8 readers | 8,234 | 16,186 | 7,960 | 15,664 |
| A random read from the archive, 1 reader | 4.3 ms | 4.0 ms | 1.7 ms | 1.9 ms |
| Its p99 | 64.6 ms | 60.2 ms | 33.5 ms | 53.0 ms |
| Random reads a second from the archive, 8 readers | 474 | 643 | 1,644 | 1,420 |
| Sequential reads a second from the archive, 8 readers | 424 | 500 | 1,703 | 1,795 |
| The same random reads repeated, a second, 8 readers | 1,739 | 2,963 | 9,166 | 16,690 |
| Peak working set, sequential archive reads with 8 readers | 6.7 GB | 6.2 GB | 1.6 GB | 2.0 GB |
| Compaction | 16:14 | 9:15 | 16:02 | 10:47 |
| Archive | 10.08 GB | 10.08 GB | 10.03 GB | 8.56 GB |
| Backup, then restore of the archive | 0:28, then 0:22 | 0:26, then 0:20 | 0:29, then 0:22 | 0:23, then 0:17 |
| Unpack | 56:12 | 53:11 | 1:02:45 | 55:08 |

Since 1.8.0, day files are written as one zstd frame that states its size and read into a pooled buffer ([#86](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/86)), every DBN record is parsed in place by Databento.CSharpApiClient 2.9.1, and DbnPack files are written as `DBNPK02`, in a new encoding decoded 8 records at a time ([#83](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/83), [#85](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/85)); the [CHANGELOG](../CHANGELOG.md) lists every change.

## Full reports

- 1.10.0, the current release: on real data, [Parquet archive](../benchmarks/results/1.10.0-real.md) and [DbnPack archive](../benchmarks/results/1.10.0-real-dbnpack.md); on synthetic data, [Parquet archive](../benchmarks/results/1.10.0.md) and [DbnPack archive](../benchmarks/results/1.10.0-dbnpack.md)
- [1.8.0, Parquet archive](../benchmarks/results/1.8.0.md) and [1.8.0, DbnPack archive](../benchmarks/results/1.8.0-dbnpack.md)
- [1.7.0](../benchmarks/results/1.7.0.md)
- [1.6.2](../benchmarks/results/1.6.2.md)
