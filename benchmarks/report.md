# Databento.CSharpApiClient.Caching benchmark

Made by the benchmark app in this repository's `benchmarks/` folder, on synthetic data it generates from `benchmark.json`: no market data is downloaded and Databento is never called. Run it to get this report for your own machine and settings.

Machine: AMD Ryzen 9 3900X 12-Core Processor, 24 logical cores, 64 GB RAM, Microsoft Windows 10.0.19045, .NET 8.0.34, Server GC.

Disk: Corsair MP600 PRO LPX NVMe SSD, D:\ (NTFS, 2,000 GB); the cache, the backup and the restored copy are all on it.

Data: synthetic, 740 trading days from 2024-01-01 to 2026-10-30, seed 20261127.

Package: Databento.CSharpApiClient.Caching 1.7.0+83cc35fec2d9d65a4337907a2bd9073c42300aa5; the client's `ArchiveMemoryBudget` 2,048 MiB, as the query steps ran.

| Root | Schema | Contracts a day | Records a contract-day | Symbol-days |
|---|---|--:|--:|--:|
| SPXW | OPRA.PILLAR cbbo-1m | 2,000 | 390 | 1,480,000 |
| SPY | OPRA.PILLAR cbbo-1m | 800 | 390 | 592,000 |
| MES | GLBX.MDP3 bbo-1m | 3 | 1,380 | 2,220 |

## Summary

Reading one contract's day, first pass on a new client. *Day files* is the cache as downloads leave it; *archive* is after compaction into monthly Parquet files; *unpacked* is the restored archive unpacked back into day files.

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
| unpacked | random | 1 | 0.9 ms | 4.7 ms | 1,122 | 1,338 MB |
| unpacked | sequential | 1 | 0.7 ms | 2.6 ms | 1,349 | 695 MB |
| unpacked | random | 8 | 1.5 ms | 6.8 ms | 5,294 | 708 MB |
| unpacked | sequential | 8 | 1.5 ms | 4.9 ms | 5,365 | 720 MB |

## Steps

*Peak working set* is the process's memory held in RAM, shared pages such as the runtime's included; *peak committed* is the private memory it committed, which Server GC sets well above it, one heap per core.

| Step | What | Time | Rate | Peak working set | Peak committed | Cores busy |
|---|---|--:|--:|--:|--:|--:|
| seed | 2,074,220 day files, 17.88 GB | 53:27 | 647 files/s | 0.4 GB | 0.4 GB | 1.6 |
| compact | 2,074,220 day files into 102 Parquet files, 17.88 GB to 10.08 GB | 19:12 | 1,800 files/s, 0.7 M rows/s | 2.3 GB | 2.4 GB | 6.6 |
| backup | 103 files, 10.08 GB | 0:30 | 319 MB/s | 4.7 GB | 4.9 GB | 1.0 |
| restore | 103 files, 10.08 GB | 0:24 | 396 MB/s | 1.6 GB | 1.8 GB | 0.9 |
| unpack | 102 archive files into 2,074,220 day files, 10.08 GB to 17.88 GB | 35:40 | 969 files/s | 5.2 GB | 5.4 GB | 4.6 |

## Reading a contract's day

One call per symbol-day, `CacheMode.CacheOnly`. *Random* picks symbol-days anywhere in the data; *sequential* reads runs of up to 200 neighboring contracts of one day, calls and puts in strike order, expiration by expiration. *First* is a new client; *repeat* is the same reads again on it. *Allocated a read* is the garbage each read leaves for the collector; *heap kept* is the managed heap after the pass and a full collection, with the client still open.

| Cache | Order | Readers | Pass | Mean | p50 | p95 | p99 | Reads/s | Records/s | Allocated a read | Heap kept | Peak working set | Peak committed |
|---|---|--:|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| day files | random | 1 | first | 1.29 ms | 1.00 ms | 2.99 ms | 4.86 ms | 771 | 301 K | 296 KB | 3 MB | 358 MB | 385 MB |
| day files | random | 1 | repeat | 0.49 ms | 0.46 ms | 0.73 ms | 1.00 ms | 2,019 | 787 K | 295 KB | 3 MB | 355 MB | 386 MB |
| day files | sequential | 1 | first | 0.83 ms | 0.65 ms | 1.96 ms | 3.69 ms | 1,199 | 468 K | 295 KB | 3 MB | 346 MB | 374 MB |
| day files | sequential | 1 | repeat | 0.48 ms | 0.44 ms | 0.67 ms | 0.93 ms | 2,081 | 812 K | 295 KB | 3 MB | 347 MB | 378 MB |
| day files | random | 8 | first | 1.30 ms | 0.99 ms | 3.41 ms | 4.84 ms | 6,081 | 2.4 M | 296 KB | 3 MB | 357 MB | 383 MB |
| day files | random | 8 | repeat | 1.02 ms | 0.88 ms | 1.49 ms | 2.26 ms | 7,827 | 3.1 M | 296 KB | 4 MB | 370 MB | 395 MB |
| day files | sequential | 8 | first | 1.40 ms | 1.11 ms | 3.57 ms | 5.28 ms | 5,700 | 2.2 M | 295 KB | 4 MB | 374 MB | 399 MB |
| day files | sequential | 8 | repeat | 1.23 ms | 0.91 ms | 1.51 ms | 2.66 ms | 6,495 | 2.5 M | 295 KB | 4 MB | 373 MB | 399 MB |
| unpacked | random | 1 | first | 0.89 ms | 0.50 ms | 2.91 ms | 4.71 ms | 1,122 | 438 K | 295 KB | 50 MB | 1,338 MB | 1,648 MB |
| unpacked | random | 1 | repeat | 0.47 ms | 0.45 ms | 0.71 ms | 1.01 ms | 2,104 | 821 K | 295 KB | 50 MB | 1,102 MB | 1,406 MB |
| unpacked | sequential | 1 | first | 0.74 ms | 0.49 ms | 1.46 ms | 2.65 ms | 1,349 | 526 K | 295 KB | 50 MB | 695 MB | 999 MB |
| unpacked | sequential | 1 | repeat | 0.50 ms | 0.47 ms | 0.74 ms | 0.95 ms | 1,999 | 779 K | 295 KB | 50 MB | 699 MB | 1,002 MB |
| unpacked | random | 8 | first | 1.50 ms | 0.96 ms | 2.62 ms | 6.83 ms | 5,294 | 2.1 M | 296 KB | 50 MB | 708 MB | 1,009 MB |
| unpacked | random | 8 | repeat | 1.45 ms | 0.98 ms | 1.73 ms | 3.33 ms | 5,502 | 2.1 M | 296 KB | 50 MB | 726 MB | 1,027 MB |
| unpacked | sequential | 8 | first | 1.49 ms | 0.98 ms | 2.19 ms | 4.91 ms | 5,365 | 2.1 M | 295 KB | 51 MB | 720 MB | 1,021 MB |
| unpacked | sequential | 8 | repeat | 1.48 ms | 0.96 ms | 1.68 ms | 3.63 ms | 5,409 | 2.1 M | 295 KB | 51 MB | 717 MB | 1,018 MB |
| archive | random | 1 | first | 6.50 ms | 2.67 ms | 5.78 ms | 94.98 ms | 154 | 60 K | 2,438 KB | 1,903 MB | 4,597 MB | 5,130 MB |
| archive | random | 1 | repeat | 1.66 ms | 1.55 ms | 2.41 ms | 3.20 ms | 601 | 234 K | 1,072 KB | 1,902 MB | 4,702 MB | 5,029 MB |
| archive | sequential | 1 | first | 1.90 ms | 1.43 ms | 2.35 ms | 3.20 ms | 526 | 205 K | 1,277 KB | 385 MB | 3,653 MB | 4,025 MB |
| archive | sequential | 1 | repeat | 1.53 ms | 1.42 ms | 2.31 ms | 2.90 ms | 653 | 255 K | 1,066 KB | 384 MB | 3,490 MB | 3,861 MB |
| archive | random | 8 | first | 16.16 ms | 4.09 ms | 9.34 ms | 205.95 ms | 495 | 193 K | 2,899 KB | 1,964 MB | 5,999 MB | 6,350 MB |
| archive | random | 8 | repeat | 3.52 ms | 3.01 ms | 5.79 ms | 8.79 ms | 2,262 | 883 K | 1,067 KB | 1,964 MB | 6,059 MB | 6,408 MB |
| archive | sequential | 8 | first | 19.11 ms | 10.78 ms | 16.41 ms | 275.57 ms | 418 | 163 K | 3,453 KB | 474 MB | 6,571 MB | 6,881 MB |
| archive | sequential | 8 | repeat | 10.76 ms | 11.04 ms | 13.49 ms | 16.42 ms | 742 | 289 K | 1,040 KB | 474 MB | 6,145 MB | 6,447 MB |

## Reading these numbers

- *First* passes are not cold reads: the operating system's file cache keeps what earlier passes and steps read, and a machine with more RAM than the archive serves most of it from memory.
- The synthetic quotes are random walks, and the archive holds 12.4 bytes a record here. Real quotes compress differently, so an archive of real data has another size for the same records.
- 8 readers read the archive sequentially at 418 reads a second, against 526 for 1: reads of one archive file take turns on its single open reader. Each reader count reads its own set of symbol-days, picked from the same seed.
