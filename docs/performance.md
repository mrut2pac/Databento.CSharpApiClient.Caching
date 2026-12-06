# Performance

Every release is measured with the benchmark app in [`benchmarks/`](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) on the same machine. Since 1.10.0 it reads a copy of a cache of real Databento data first; every release also runs on the same synthetic data: 740 trading days of SPXW and SPY options (cbbo-1m) and MES futures (bbo-1m), 2,074,220 contract-days and 811 million records. The machine is an AMD Ryzen 9 3900X (24 logical cores) with 64 GB RAM and a Corsair MP600 PRO LPX NVMe SSD, on Windows 10, .NET 8 and Server GC. The app generates the synthetic data from a seed, reads real data only from a copy of an existing cache, and never calls Databento; run it to get the same report for your machine.

This page shows the current release and compares it with earlier ones. Since 1.8.0 the suite runs twice, once for each archive format the compactor writes, Parquet and DbnPack, on the same day files. 1.11.0 changes only how compaction writes DbnPack files, a slice in one encoding instead of both ([#144](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/144)), so only the DbnPack suites ran again; the Parquet figures are 1.10.0's. Each release's full reports, with every pass, repeat passes, allocations, garbage collections and committed memory, are [listed at the end](#full-reports).

## 1.11.0 on real data

A copy of a cache of real Databento data: 238 symbol-days of OPRA cbbo-1s over 22 days in July 2026, 18,309 of OPRA cbbo-1m over 5 days in March 2025 and 167 of CME bbo-1m over 75 days in the first quarter of 2025, 18,714 symbol-days and 0.23 GB of day files. Reading one contract's day in random order, first pass on a new client, the mean read and the reads a second:

| Schema | Readers | Day files | Parquet archive, 1.10.0 | DbnPack archive |
|---|--:|--:|--:|--:|
| OPRA cbbo-1s | 1 | 7.3 ms, 137/s | 10.6 ms, 95/s | 4.6 ms, 219/s |
| OPRA cbbo-1s | 8 | 13.4 ms, 595/s | 56.5 ms, 141/s | 12.3 ms, 650/s |
| OPRA cbbo-1m | 1 | 0.3 ms, 3,484/s | 1.6 ms, 617/s | 0.4 ms, 2,563/s |
| OPRA cbbo-1m | 8 | 0.6 ms, 13,590/s | 8.0 ms, 1,002/s | 0.7 ms, 11,267/s |
| CME bbo-1m | 1 | 0.5 ms, 1,819/s | 1.6 ms, 627/s | 0.6 ms, 1,744/s |
| CME bbo-1m | 8 | 0.6 ms, 13,059/s | 4.0 ms, 1,997/s | 0.7 ms, 11,046/s |

| Step | Parquet, 1.10.0 | DbnPack |
|---|--:|--:|
| Compact 18,714 day files, 0.23 GB, into 77 archive files | 0:21, to 0.15 GB | 0:16, to 0.14 GB |
| Unpack it back into day files | 0:29 | 0:25 |

The day file rows are from the DbnPack run. Every read was checked against the source cache's day files, or, for the months it held only as archive files, the day files the unpacker wrote from them: none differed, 24,000 reads from the restored copy alone.

- **For 1-second data the DbnPack archive is the fastest form,** 4.6 ms a day against 7.3 ms from day files with one reader.
- **For 1-minute data day files are the fastest,** with DbnPack close behind on CME futures; on OPRA options DbnPack served 2,563 reads a second against 3,484 with one reader, and 11,267 against 13,590 with eight.
- **Parquet is the slowest at both resolutions,** most of all with eight readers, who take turns on a file's single open reader.
- **Against 1.10.0, compaction took 0:16 instead of 0:21, to the same size,** and the DbnPack archive served 4.6 ms reads of 1-second data against 5.4 ms. Day files, whose code did not change, also read faster with eight readers in this run, 13,059 reads a second of CME data against 9,395, so compare across runs with care.

## 1.11.0 on synthetic data

Reading one contract's day, first pass on a new client:

| Cache | Order | Readers | Mean | p99 | Reads/s | Peak working set |
|---|---|--:|--:|--:|--:|--:|
| day files | random | 1 | 0.6 ms | 1.2 ms | 1,579 | 361 MB |
| day files | sequential | 1 | 0.3 ms | 0.7 ms | 2,878 | 351 MB |
| day files | random | 8 | 0.5 ms | 2.8 ms | 15,574 | 362 MB |
| day files | sequential | 8 | 0.5 ms | 1.8 ms | 16,593 | 346 MB |
| Parquet archive, 1.10.0 | random | 1 | 4.0 ms | 60.2 ms | 249 | 4,201 MB |
| Parquet archive, 1.10.0 | sequential | 1 | 1.7 ms | 2.7 ms | 593 | 3,679 MB |
| Parquet archive, 1.10.0 | random | 8 | 12.4 ms | 119.7 ms | 643 | 5,977 MB |
| Parquet archive, 1.10.0 | sequential | 8 | 16.0 ms | 260.6 ms | 500 | 6,210 MB |
| DbnPack archive | random | 1 | 1.6 ms | 45.4 ms | 620 | 1,256 MB |
| DbnPack archive | sequential | 1 | 0.5 ms | 0.5 ms | 1,990 | 1,266 MB |
| DbnPack archive | random | 8 | 3.9 ms | 112.5 ms | 2,026 | 1,849 MB |
| DbnPack archive | sequential | 8 | 3.8 ms | 91.6 ms | 2,080 | 2,238 MB |

The day file rows are from the DbnPack run. Repeating the same reads on the same client, a random read took 1.49 ms from the Parquet archive and 0.33 ms from the DbnPack archive with 1 reader, and with 8 readers the DbnPack archive served 19,490 random reads a second, day files 30,558.

| Step | Parquet, 1.10.0 | DbnPack |
|---|--:|--:|
| Compact 2,074,220 day files, 17.87 GB, into 102 archive files | 9:15, to 10.08 GB | 7:25, to 8.56 GB |
| Back up the archive: 103 files | 0:26 | 0:20 |
| Restore it | 0:20 | 0:15 |
| Unpack it back into 2,074,220 day files | 53:11 | 1:17:30 |
| Peak working set of the backup, the restore and the unpack | 4.7 GB, 1.6 GB, 4.7 GB | 1.9 GB, 0.8 GB, 1.8 GB |

The steps run one after another in one process, so a step's peak working set can include memory an earlier step left behind. The restored archive and the unpacked day files were read again with the same queries, and every record matched what was generated: 8,000 reads of each.

- **DbnPack compaction is now faster than Parquet's:** 7:25 against 1.10.0's 10:47, 31% less, to the same 8.56 GB, as each slice is encoded once instead of twice, in 2.0 GB of working set against 3.6 GB.
- **The DbnPack archive reads a contract's day 2.5 times as fast as the Parquet archive at random with one reader, 3.2 times with eight, and 4.2 times as fast in sequence with eight, in a third of the memory.** Eight readers share an open DbnPack file's handle and read it in parallel, while readers of a Parquet file take turns on its single open reader, so eight read it no faster than one (500 reads a second against 593). [#41](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/41) and [#45](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/45) explain why the Parquet archive will not get much faster.
- **Day files are still the fastest for random reads with one reader on this synthetic data,** 0.6 ms against 1.6 ms.
- **The unpack took 1:17:30 against 1.10.0's 55:08,** with no change to its code or to how a block is decoded, and 0.8 cores busy against 1.5, waiting on the disk as it wrote 2 million files; the unpack of real data was faster than with 1.10.0, 0:25 against 0:29. Unpacking writes a file per day and is bound by the disk, which served it slower during this run.
- **These are not cold-disk reads:** the operating system's file cache serves part of each first pass, and first passes over the archive vary from run to run with what it holds.

## Compared with earlier releases

| | 1.8.0 Parquet | 1.10.0 Parquet | 1.8.0 DbnPack | 1.10.0 DbnPack | 1.11.0 DbnPack |
|---|--:|--:|--:|--:|--:|
| A random read from day files, 1 reader | 0.8 ms | 0.7 ms | 0.8 ms | 0.7 ms | 0.6 ms |
| Random reads a second from day files, 8 readers | 8,234 | 16,186 | 7,960 | 15,664 | 15,574 |
| A random read from the archive, 1 reader | 4.3 ms | 4.0 ms | 1.7 ms | 1.9 ms | 1.6 ms |
| Its p99 | 64.6 ms | 60.2 ms | 33.5 ms | 53.0 ms | 45.4 ms |
| Random reads a second from the archive, 8 readers | 474 | 643 | 1,644 | 1,420 | 2,026 |
| Sequential reads a second from the archive, 8 readers | 424 | 500 | 1,703 | 1,795 | 2,080 |
| The same random reads repeated, a second, 8 readers | 1,739 | 2,963 | 9,166 | 16,690 | 19,490 |
| Peak working set, sequential archive reads with 8 readers | 6.7 GB | 6.2 GB | 1.6 GB | 2.0 GB | 2.2 GB |
| Compaction | 16:14 | 9:15 | 16:02 | 10:47 | 7:25 |
| Archive | 10.08 GB | 10.08 GB | 10.03 GB | 8.56 GB | 8.56 GB |
| Backup, then restore of the archive | 0:28, then 0:22 | 0:26, then 0:20 | 0:29, then 0:22 | 0:23, then 0:17 | 0:20, then 0:15 |
| Unpack | 56:12 | 53:11 | 1:02:45 | 55:08 | 1:17:30 |

Since 1.8.0, day files are written as one zstd frame that states its size and read into a pooled buffer ([#86](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/86)), every DBN record is parsed in place by Databento.CSharpApiClient 2.9.1, and DbnPack files are written as `DBNPK02`, in a new encoding decoded 8 records at a time ([#83](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/83), [#85](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/85)); in 1.11.0, a DbnPack slice is encoded once, in the schema's encoding, instead of both ways ([#144](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/144)). The reads of a release whose read path did not change, such as 1.11.0's, move from run to run with what the operating system's file cache holds. The [CHANGELOG](../CHANGELOG.md) lists every change.

## Full reports

- 1.11.0, the current release: [on real data](../benchmarks/results/1.11.0-real-dbnpack.md) and [on synthetic data](../benchmarks/results/1.11.0-dbnpack.md), DbnPack archive
- 1.10.0: on real data, [Parquet archive](../benchmarks/results/1.10.0-real.md) and [DbnPack archive](../benchmarks/results/1.10.0-real-dbnpack.md); on synthetic data, [Parquet archive](../benchmarks/results/1.10.0.md) and [DbnPack archive](../benchmarks/results/1.10.0-dbnpack.md)
- [1.8.0, Parquet archive](../benchmarks/results/1.8.0.md) and [1.8.0, DbnPack archive](../benchmarks/results/1.8.0-dbnpack.md)
- [1.7.0](../benchmarks/results/1.7.0.md)
- [1.6.2](../benchmarks/results/1.6.2.md)
