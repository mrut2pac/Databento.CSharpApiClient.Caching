# Performance

The numbers behind the [README](../README.md#performance)'s summary.

Measured with the benchmark app in [`benchmarks/`](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) on synthetic data: 740 trading days of SPXW and SPY options (cbbo-1m) and MES futures (bbo-1m), 2,074,220 contract-days and 811 million records. The machine was an AMD Ryzen 9 3900X (24 logical cores) with 64 GB RAM and a Corsair MP600 PRO LPX NVMe SSD, on Windows 10, .NET 8 and Server GC. The app generates its data from a seed and never calls Databento; run it to get the same report for your machine. The [full report](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/blob/main/benchmarks/report.md) has every pass, repeat passes, allocations and committed memory. It is one full run, its archive passes run again once the default budget became 2 GiB.

Reading one contract's day, first pass on a new client, with version 1.7.0:

| Cache | Order | Readers | Mean | p99 | Reads/s | Peak working set |
|---|---|--:|--:|--:|--:|--:|
| day files | random | 1 | 1.3 ms | 4.9 ms | 771 | 358 MB |
| day files | sequential | 1 | 0.8 ms | 3.7 ms | 1,199 | 346 MB |
| day files | random | 8 | 1.3 ms | 4.8 ms | 6,081 | 357 MB |
| day files | sequential | 8 | 1.4 ms | 5.3 ms | 5,700 | 374 MB |
| archive | random | 1 | 6.5 ms | 95.0 ms | 154 | 4,597 MB |
| archive | sequential | 1 | 1.9 ms | 3.2 ms | 526 | 3,653 MB |
| archive | random | 8 | 16.2 ms | 205.9 ms | 495 | 5,999 MB |
| archive | sequential | 8 | 19.1 ms | 275.6 ms | 418 | 6,571 MB |

Repeating the same reads on the same client, the archive served a random read in 1.7 ms with 1 reader and 3.5 ms with 8 (2,262 reads a second).

| Step | Time | Rate | Peak working set |
|---|--:|--:|--:|
| Compact 2,074,220 day files into 102 Parquet files, 17.88 GB to 10.08 GB | 19:12 | 1,800 files/s | 2.3 GB |
| Back up the archive: 103 files, 10.08 GB | 0:30 | 319 MB/s | 4.7 GB |
| Restore it | 0:24 | 396 MB/s | 1.6 GB |
| Unpack it back into 2,074,220 day files | 35:40 | 969 files/s | 5.2 GB |

The steps run one after another in one process, so a step's peak working set can include memory an earlier step left behind. The restored archive (in the full run, before its archive passes were run again) and the unpacked day files were read again with the same queries, and every record matched what was generated: 8,000 reads of each.

Against 1.6 on the same data, a random read from day files went from 2.6 ms to 1.3 ms, as they are DBN rather than gzipped JSON, and from the archive from 62.7 ms to 6.5 ms: the default `ArchiveMemoryBudget` of 2 GiB keeps all 102 months of this archive open, where 1.6 kept 32 and reparsed a footer on most random reads. Compaction went from 32:52 to 19:12 and the archive from 13.0 GB to 10.1 GB, with row groups of 8,192 rows.

- **Day files are the fastest to read,** by 2 to 5 times against the Parquet archive with one reader, and by more with eight: readers of one archive file take turns on its single open reader (418 reads a second against 5,700 for day files). A random read of a month the budget closed opens its file and parses its footer again. [DbnPack](compaction.md#archive-formats) is the archive format built for reading a symbol-day; [#41](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/41) and [#45](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/45) explain why the Parquet archive will not get much faster.
- **The archive backs up and restores in seconds;** day files take far longer, since each is a tar entry of its own, checked and moved one by one.
- **These are not cold-disk reads:** the operating system's file cache serves part of each first pass, and first passes over the archive vary from run to run with what it holds; sequential ones with 1 reader took 1.9 ms in this run and up to 3.0 ms in others. Synthetic quotes compress differently from real ones, 12.4 bytes a record in this archive.

