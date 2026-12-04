# DbnBlock as a transport

What a server and a client would gain by sending historical data as [DbnBlocks](dbnpack-format.md#block) instead of DBN compressed with zstd, measured offline on real data. This package sends nothing over a network: the page measures what a protocol would carry, for Databento or anyone serving DBN, and how the block formats read from disk compared with day files and Parquet.

**In short:** for one symbol's 1-minute data, blocks are about a third smaller than DBN compressed at zstd level 3, and encode and decode as fast, so they deliver sooner at any bandwidth measured. For a whole options chain the saving is a fifth. For 1-second data blocks are still about 30% smaller but slower to encode and decode, so they deliver sooner only on slower links. They suit storing and serving historical requests of a day or more. They do not suit live streaming, and a block of 1-second data is slower to read part of than a day file.

**Measured with 1.8 and 1.9,** whose DbnPack files (`DBNPK01`) hold each symbol-day as one block of encoding 1. Since 1.10 the cache writes `DBNPK02` files, of blocks of [encoding 2](dbnpack-format.md#encoding-2-per-word-transform--shuffle), with 1-second days cut into 15-minute slices, so a range read decodes only the slices it covers: [the DbnPack format](dbnpack-format.md) has their sizes.

## What was measured

- **1-minute data:** 195,834 real symbol-days of OPRA cbbo-1m and GLBX bbo-1m, January to March 2025.
- **1-second data:** 2,905 real symbol-days of OPRA cbbo-1s.
- **The machine:** the [benchmark](performance.md)'s, an AMD Ryzen 9 3900X with an NVMe SSD, Windows 10, .NET 8. Every figure is from one core, with the file cache warm.

A response was encoded in two ways:

- **Stream:** one DBN stream of the response's records, compressed whole with zstd at level 3, 9 or 19, since Databento's level is not known. A response of many instruments has its records in time order, as a multi-symbol response arrives.
- **Blocks:** one DbnBlock per instrument-day, back to back, at zstd level 3.

Only the records were compared: the per-response metadata, which a stream carries once and blocks once each, was left out of both. *Encode* is the server's compression, *decode* the client's decompression back to DBN; parsing the records costs the same either way and is left out. *Delivered* adds encode, the bytes over the link and decode, for all the responses one after another. Every response was decoded back and checked to hold exactly its records.

## Whole responses

One symbol, one day: 2,000 responses, 66.3 MB of records.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 13.07 MB | 100% | 238 ms | 126 ms | 1.41 s | 0.47 s |
| zstd 9 | 12.48 MB | 95.5% | 1,092 ms | 121 ms | 2.21 s | 1.31 s |
| zstd 19 | 11.57 MB | 88.6% | 35,922 ms | 120 ms | 36.97 s | 36.13 s |
| **DbnBlock** | **8.43 MB** | **64.5%** | **179 ms** | **128 ms** | **0.98 s** | **0.37 s** |

One symbol, a month: 147 responses, 81.3 MB of records.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 15.52 MB | 100% | 327 ms | 202 ms | 1.77 s | 0.65 s |
| zstd 9 | 14.75 MB | 95.0% | 1,793 ms | 193 ms | 3.17 s | 2.10 s |
| zstd 19 | 13.35 MB | 86.0% | 35,626 ms | 234 ms | 36.93 s | 35.97 s |
| **DbnBlock, a block a day** | **10.12 MB** | **65.2%** | **260 ms** | **180 ms** | **1.25 s** | **0.52 s** |

A whole options chain, one day: 8 responses of 642 to 2,333 contracts, 227.6 MB of records.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 35.90 MB | 100% | 687 ms | 577 ms | 4.14 s | 1.55 s |
| zstd 9 | 34.42 MB | 95.9% | 4,427 ms | 601 ms | 7.78 s | 5.30 s |
| zstd 19 | 25.43 MB | 70.8% | 155,248 ms | 623 ms | 157.91 s | 156.07 s |
| **DbnBlock, a block per contract** | **28.74 MB** | **80.1%** | **621 ms** | **443 ms** | **3.36 s** | **1.29 s** |

- **Grouping by instrument is what does it.** The delta and shuffle of the [block encoding](dbnpack-format.md#encoding-1-delta--shuffle) applied to a chain's time-ordered stream made it larger (105% of zstd 3), as consecutive records there belong to different contracts. A 128 MB zstd window added nothing either.
- **A chain's stream already compresses better than one symbol's** (6.3 times against 5.1), as zstd finds the many contracts quoting the same minute, so blocks save a fifth there rather than a third.
- **Only zstd 19 is smaller on chains,** at about 225 times zstd 3's encode time: fine for files built once and downloaded many times, too slow for a server answering requests.

For 1-second data the size saving holds and the speed does not: a whole day of one symbol, 1,000 responses of 1,568 MB of records, took 164.2 MB as blocks against 238.2 MB at zstd 3 (68.9%), but encodes and decodes slower, 5.7 s and 5.6 s against 4.7 s and 3.5 s, so it delivered sooner at 100 Mb/s (24.4 s against 27.2 s) and later at 1 Gb/s (12.6 s against 10.1 s).

## Reading part of a day

A window of a symbol's day, starting at a random time within its records, read from disk with one reader: a `.dbn.zst` day file is streamed and stopped past the window's end; a `.dbnblock` file and a DbnPack day of 1.8 and 1.9, one block, must be decoded whole first. 1,000 symbol-days of each:

| Window | 1-minute: `.dbn.zst` | `.dbnblock` | 1-second: `.dbn.zst` | `.dbnblock` | DbnPack, kept open |
|---|--:|--:|--:|--:|--:|
| 15 minutes | 0.26 ms | 0.23 ms | 2.7 ms | 8.3 ms | 9.3 ms |
| 30 minutes | 0.25 ms | 0.24 ms | 3.4 ms | 8.2 ms | 8.0 ms |
| 1 hour | 0.22 ms | 0.19 ms | 4.2 ms | 8.6 ms | 8.5 ms |
| The whole day | 0.47 ms | 0.44 ms | 14.9 ms | 16.4 ms | 16.2 ms |

Sent as a response of the window's records only, a block took this share of zstd 3's bytes:

| Window | 1-minute | 1-second |
|---|--:|--:|
| 15 minutes | 89.3% | 69.1% |
| 30 minutes | 81.4% | 68.5% |
| 1 hour | 74.0% | 67.1% |
| The whole day | 64.5% | 68.9% |

- **A 1-minute day is small enough that a block is read and decoded whole in less time than a day file is streamed,** whatever the window.
- **A 1-second day is not:** a block costs about 8 ms however small the window, against 2.7 ms to stream 15 minutes from a day file. Since 1.10 a DbnPack file cuts a 1-second day into 15-minute slices ([#67](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/67)), so a window reads only the slices it covers.
- **Few records leave less to save:** 15 minutes of 1-minute data is 14 records, and a block saves a tenth of the bytes there.

## Reading whole days

A random symbol-day read whole from disk, the file opened, read, decoded and its records parsed, one reader, 20,000 reads. The month files stay open, as the cached client keeps them. The rows of each column come from two runs of the same probe, so compare within a run more than across:

| Form | 1-minute | 1-second |
|---|--:|--:|
| `.dbn.zst` day file | 0.40 ms | 12.2 ms |
| `.dbnblock` day file | 0.33 ms | 19.6 ms |
| DbnPack month file | 0.28 ms | 21.1 ms |
| Parquet month file | 0.89 ms | 6.0 ms |

| Form | 1-minute size | 1-second size |
|---|--:|--:|
| `.dbn.zst` day files | 100% | 100% |
| `.dbnblock` day files | 65.6% | 69.2% |
| DbnPack month files | 66.0% | 69.2% |
| Parquet month files | 76.1% | 82.5% |

DbnPack reads a 1-minute day fastest, and Parquet a 1-second day. On disk, rounded up to 4 KB clusters, 1-minute DbnPack month files took 50.5% of the day files and Parquet 58.3%, as a month file wastes no cluster per day.

## What a protocol would have to handle

- **Order.** Blocks arrive grouped by instrument, each in time order. A client that wants one time-ordered stream across instruments merges the blocks, a cheap merge since each is sorted.
- **Whole slices.** A block holds one instrument over a time slice, a day in every measurement here, and is written from the whole slice, so a server sends it once the slice is complete, and a client decodes it whole before it reads a record of it. That is right for historical data, wrong for a live feed.
- **Exactness.** A block decodes to the exact DBN bytes it was written from, so a client keeps using its DBN reader.
- **Versioning.** A block starts with a byte naming its encoding, so a new encoding takes a new value, which an older client refuses rather than misreads.

Not measured: which zstd level Databento uses, real network effects (TCP, latency, HTTP), schemas other than bbo and cbbo, and the per-response metadata.

## Where it fits

**Better for storing and serving historical data in units of a day or more:** one symbol over days or months, or every contract of a chain for a day. There blocks are a third to a fifth smaller than zstd level 3, at the same speed for 1-minute data; for 1-second data they are about 30% smaller and slower to encode and decode.

**Not for live streaming, nor for less than a day of fine-grained data:** a block needs its whole slice before it is written, and must be decoded whole before any record of it is read. Slices shorter than a day, which DbnPack files hold for 1-second data since 1.10 ([#67](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/67)), narrow the second limit, not the first.
