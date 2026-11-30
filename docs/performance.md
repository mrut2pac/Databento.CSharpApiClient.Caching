# Performance

Every release is measured with the benchmark app in [`benchmarks/`](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) on the same machine and the same synthetic data: 740 trading days of SPXW and SPY options (cbbo-1m) and MES futures (bbo-1m), 2,074,220 contract-days and 811 million records. The machine is an AMD Ryzen 9 3900X (24 logical cores) with 64 GB RAM and a Corsair MP600 PRO LPX NVMe SSD, on Windows 10, .NET 8 and Server GC. The app generates its data from a seed and never calls Databento; run it to get the same report for your machine.

This page shows the current release and compares it with the one before. Since 1.8.0 the suite runs twice, once for each archive format the compactor writes, Parquet and DbnPack, on the same day files. Each release's full reports, with every pass, repeat passes, allocations and committed memory, are [listed at the end](#full-reports).

## 1.8.0, the current release

Reading one contract's day, first pass on a new client:

| Cache | Order | Readers | Mean | p99 | Reads/s | Peak working set |
|---|---|--:|--:|--:|--:|--:|
| day files | random | 1 | 0.8 ms | 2.1 ms | 1,276 | 370 MB |
| day files | sequential | 1 | 0.6 ms | 1.3 ms | 1,651 | 366 MB |
| day files | random | 8 | 1.0 ms | 4.0 ms | 8,234 | 358 MB |
| day files | sequential | 8 | 1.0 ms | 2.2 ms | 8,003 | 370 MB |
| Parquet archive | random | 1 | 4.3 ms | 64.6 ms | 233 | 4,400 MB |
| Parquet archive | sequential | 1 | 1.9 ms | 3.2 ms | 528 | 3,710 MB |
| Parquet archive | random | 8 | 16.9 ms | 376.3 ms | 474 | 5,922 MB |
| Parquet archive | sequential | 8 | 18.8 ms | 271.0 ms | 424 | 6,717 MB |
| DbnPack archive | random | 1 | 1.7 ms | 33.5 ms | 595 | 1,272 MB |
| DbnPack archive | sequential | 1 | 0.7 ms | 1.3 ms | 1,369 | 1,007 MB |
| DbnPack archive | random | 8 | 4.9 ms | 101.8 ms | 1,644 | 1,397 MB |
| DbnPack archive | sequential | 8 | 4.5 ms | 91.3 ms | 1,703 | 1,550 MB |

The day file rows are from the Parquet run; the DbnPack run read the same day files within 10% of these means, with a p99 of 5.7 ms for random reads with 8 readers. Repeating the same reads on the same client, a random read took 1.7 ms from the Parquet archive and 0.6 ms from the DbnPack archive with 1 reader, and with 8 readers the DbnPack archive served 9,166 random reads a second, more than day files.

| Step | Parquet | DbnPack |
|---|--:|--:|
| Compact 2,074,220 day files, 17.88 GB, into 102 archive files | 16:14, to 10.08 GB | 16:02, to 10.03 GB |
| Back up the archive: 103 files | 0:28 | 0:29 |
| Restore it | 0:22 | 0:22 |
| Unpack it back into 2,074,220 day files | 56:12 | 1:02:45 |
| Peak working set of the backup, the restore and the unpack | 5.0 GB, 1.8 GB, 5.0 GB | 1.1 GB, 0.5 GB, 1.1 GB |

The steps run one after another in one process, so a step's peak working set can include memory an earlier step left behind. The restored archive and the unpacked day files were read again with the same queries, and every record matched what was generated: 8,000 reads of each, in both runs.

- **The DbnPack archive reads a contract's day about 2.5 times as fast as the Parquet archive with one reader, and 3.5 to 4 times with eight, in a quarter of the memory.** Eight readers share an open DbnPack file's handle and read it in parallel, while readers of a Parquet file take turns on its single open reader, so eight read it no faster than one (424 reads a second against 528). [#41](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/41) and [#45](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/45) explain why the Parquet archive will not get much faster.
- **Day files are still the fastest for random reads with one reader on this synthetic data,** 0.8 ms against 1.7 ms. On real quotes the order depends on the data: DbnPack read 1-minute contract-days faster than day files, and Parquet 1-second ones faster than either ([DbnBlock as a transport](transport.md#reading-whole-days)).
- **The two formats take about the same disk here,** 10.08 and 10.03 GB, and compact in the same time. Synthetic quotes compress differently from real ones, 12.4 bytes a record in either archive.
- **Unpacking took longer than in 1.7.0,** 56:12 against 35:40 for the same Parquet archive, with about half as many cores busy (2.2 against 4.6). The unpacker's code changed only in how it opens archive files, and the cause is not known yet; seeding the same day files took the same time as in 1.7.0.
- **These are not cold-disk reads:** the operating system's file cache serves part of each first pass, and first passes over the archive vary from run to run with what it holds.

## Compared with 1.7.0

| | 1.7.0 Parquet | 1.8.0 Parquet | 1.8.0 DbnPack |
|---|--:|--:|--:|
| A random read from day files, 1 reader | 1.3 ms | 0.8 ms | 0.8 ms |
| Random reads a second from day files, 8 readers | 6,081 | 8,234 | 7,960 |
| A random read from the archive, 1 reader | 6.5 ms | 4.3 ms | 1.7 ms |
| Random reads a second from the archive, 8 readers | 495 | 474 | 1,644 |
| Sequential reads a second from the archive, 8 readers | 418 | 424 | 1,703 |
| Peak working set, sequential archive reads with 8 readers | 6.6 GB | 6.7 GB | 1.6 GB |
| Compaction | 19:12 | 16:14 | 16:02 |
| Archive | 10.08 GB | 10.08 GB | 10.03 GB |
| Backup, then restore of the archive | 0:30, then 0:24 | 0:28, then 0:22 | 0:29, then 0:22 |
| Unpack | 35:40 | 56:12 | 1:02:45 |

No change in 1.8.0 was meant to speed up reads of day files or of a Parquet archive: first passes vary from run to run with what the operating system's file cache holds. DbnPack is new in 1.8.0.

## Full reports

- [1.8.0, Parquet archive](../benchmarks/results/1.8.0.md) and [1.8.0, DbnPack archive](../benchmarks/results/1.8.0-dbnpack.md), the current release
- [1.7.0](../benchmarks/results/1.7.0.md)
- [1.6.2](../benchmarks/results/1.6.2.md)
