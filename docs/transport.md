# DbnBlock as a transport

What a server and a client would gain by sending historical data as [DbnBlocks](dbnpack-format.md#block) instead of DBN compressed with zstd, measured offline on real data. This package sends nothing over a network: the page measures what a protocol would carry, for Databento or anyone serving DBN, and how the block formats read from disk compared with day files and Parquet.

**In short:** blocks are about 40% smaller than DBN compressed at zstd level 3 for one symbol's data, 1-minute or 1-second, over a day or a month, 30% smaller for an hour of 1-minute data, and about 24% smaller for a whole options chain's day. Under 1.10's compaction, which encoded every block both ways and kept the smaller, they encode slower, and decode about as fast. So they deliver sooner on links up to roughly 100 to 350 Mb/s for each core encoding, depending on the response, and later above. They suit storing and serving historical requests. They do not suit live streaming, as a block is written from a whole slice and decoded whole.

## What was measured

The [benchmark app](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md)'s `transport` step, on a copy of a real cache, so the figures can be measured again with any release:

- **The data:** August to October 2026: 170,742 real symbol-days of OPRA cbbo-1m, 2,790 of OPRA cbbo-1s and 85 of GLBX bbo-1m.
- **The blocks:** as 1.10 compaction wrote them into `DBNPK02` files, now `DbnBlockEncodingChoice.Smallest`, of [encoding 2](dbnpack-format.md#encoding-2-per-word-transform--shuffle) with the schema's word transforms, a block a day, or one for each 15 minutes of a 1-second day.
- **The machine:** the [benchmark](performance.md)'s, an AMD Ryzen 9 3900X with an NVMe SSD, Windows 10, .NET 8. Every figure is from one core, with the responses in memory.

A response was encoded in two ways:

- **Stream:** one DBN stream of the response's records, compressed whole with zstd at level 3, 9 or 19, since Databento's level is not known. A response of many instruments has its records in time order, as a multi-symbol response arrives.
- **Blocks:** each symbol-day's records cut into slices and each slice encoded with `DbnBlock.FromRecords`, back to back, at zstd level 3. As 1.10's compaction did, it encodes each slice both as plain zstd and with the word transforms and keeps the smaller, so *encode* includes both. Compaction now writes encoding 2 alone by default, at 40 to 50 % of that time ([compaction.md](compaction.md)); the tables are to be measured again for it.

Only the records were compared: the per-response metadata, which a stream carries once and blocks once each, was left out of both. *Encode* is the server's compression, *decode* the client's decompression back to DBN; parsing the records costs the same either way and is left out. *Delivered* adds encode, the bytes over the link and decode, for all the responses one after another. Every response was decoded back and checked to hold exactly its records. Up to 1,000 responses of each shape were picked at random from the seed, and the first of each shape was sent once untimed to warm up.

## Whole responses

### 1-minute options: OPRA cbbo-1m

One symbol, one hour: 1,000 responses, 3.8 MB of records; the hour as one block.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 0.84 MB | 100% | 20 ms | 5 ms | 0.09 s | 0.03 s |
| zstd 9 | 0.82 MB | 96.8% | 125 ms | 4 ms | 0.19 s | 0.14 s |
| zstd 19 | 0.76 MB | 90.7% | 1,765 ms | 5 ms | 1.83 s | 1.78 s |
| **DbnBlock** | **0.59 MB** | **70.1%** | **38 ms** | **8 ms** | **0.09 s** | **0.05 s** |

One symbol, one day: 1,000 responses, 33.1 MB of records; a block a day.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 6.35 MB | 100% | 118 ms | 25 ms | 0.65 s | 0.19 s |
| zstd 9 | 6.10 MB | 96.0% | 518 ms | 21 ms | 1.03 s | 0.59 s |
| zstd 19 | 5.66 MB | 89.0% | 17,475 ms | 28 ms | 17.96 s | 17.55 s |
| **DbnBlock** | **3.74 MB** | **58.9%** | **201 ms** | **34 ms** | **0.53 s** | **0.26 s** |

One symbol, a month: 1,000 responses of 1 to 15 days, 98.7 MB of records; a block a day.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 18.92 MB | 100% | 355 ms | 78 ms | 1.95 s | 0.58 s |
| zstd 9 | 18.04 MB | 95.3% | 1,534 ms | 60 ms | 3.04 s | 1.74 s |
| zstd 19 | 16.60 MB | 87.7% | 46,835 ms | 80 ms | 48.24 s | 47.05 s |
| **DbnBlock** | **11.23 MB** | **59.3%** | **523 ms** | **84 ms** | **1.50 s** | **0.70 s** |

A whole options chain, one day: 1,000 responses of 1 to 2,278 contracts, 3,289.9 MB of records; a block per contract.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 491.62 MB | 100% | 8,500 ms | 2,526 ms | 50.36 s | 14.96 s |
| zstd 9 | 473.53 MB | 96.3% | 46,652 ms | 2,280 ms | 86.81 s | 52.72 s |
| zstd 19 | 354.80 MB | 72.2% | 1,420,461 ms | 2,237 ms | 1,451.08 s | 1,425.54 s |
| **DbnBlock** | **374.03 MB** | **76.1%** | **14,828 ms** | **2,566 ms** | **47.32 s** | **20.39 s** |

### 1-second options: OPRA cbbo-1s

One symbol, one hour: 1,000 responses, 195.0 MB of records; a block each 15 minutes.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 29.97 MB | 100% | 613 ms | 141 ms | 3.15 s | 0.99 s |
| zstd 9 | 28.31 MB | 94.5% | 2,764 ms | 93 ms | 5.12 s | 3.08 s |
| zstd 19 | 25.90 MB | 86.4% | 91,125 ms | 128 ms | 93.33 s | 91.46 s |
| **DbnBlock** | **18.02 MB** | **60.1%** | **865 ms** | **151 ms** | **2.46 s** | **1.16 s** |

One symbol, one day: 1,000 responses, 1,526.7 MB of records; a block each 15 minutes.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 231.13 MB | 100% | 4,021 ms | 1,082 ms | 23.59 s | 6.95 s |
| zstd 9 | 223.78 MB | 96.8% | 20,963 ms | 825 ms | 39.69 s | 23.58 s |
| zstd 19 | 199.24 MB | 86.2% | 535,666 ms | 946 ms | 552.55 s | 538.21 s |
| **DbnBlock** | **140.52 MB** | **60.8%** | **6,054 ms** | **1,143 ms** | **18.44 s** | **8.32 s** |

A month of one symbol measured the same as a day: the cache's 1-second contracts hold one or two days each a month, so its 1,000 responses were 1,537.0 MB of records, 60.8% of zstd 3 as blocks.

### 1-minute futures: GLBX bbo-1m

The cache held only 85 symbol-days of it, so each shape has 85 responses or fewer, of a few MB: the sizes hold, the times are too small to rely on.

| Shape | Records | zstd 3 | DbnBlock | Of zstd 3 |
|---|--:|--:|--:|--:|
| One symbol, one hour, 85 responses | 0.4 MB | 0.15 MB | 0.10 MB | 64.4% |
| One symbol, one day, 85 responses | 7.4 MB | 2.77 MB | 1.61 MB | 58.2% |
| One symbol, a month, 9 responses of 2 to 24 days | 7.4 MB | 2.71 MB | 1.61 MB | 59.6% |

### What the tables show

- **Blocks are about 40% smaller for one symbol,** 1-minute or 1-second, a day or a month: 58% to 61% of zstd 3, smaller than zstd 19 at a fraction of its time. An hour of 1-minute data, at most 60 records, leaves less to save, 70%.
- **Grouping by instrument is what does it.** A chain's stream already compresses better than one symbol's, 6.7 times against 5.2, as zstd finds the many contracts quoting the same minute, so blocks save about a quarter there. Only zstd 19 is smaller on chains, at about 170 times zstd 3's encode time: fine for files built once and downloaded many times, too slow for a server answering requests.
- **Blocks encode slower:** 1.4 to 1.9 times zstd 3's time, as each slice is encoded both ways and the smaller kept. Decode is within a tenth of zstd 3's for months, chains and 1-second data; a 1-minute day or hour decodes a third to 60% slower, a few microseconds a response, as its few records leave a block's fixed cost showing.
- **So where blocks deliver sooner depends on the link.** Their bytes saved outweigh their extra encode and decode below about 100 Mb/s for an hour of one symbol's 1-minute data, 230 Mb/s for its day, 350 Mb/s for its month or for 1-second data, and 150 Mb/s for a chain; above, zstd 3 delivers sooner. These are for one core: a server encoding on many cores in parallel moves each of them up, and one that stores blocks already encoded, as the cache does, pays no encode at all.

## Reading part of a day

Measured with 1.8 and 1.9 by a one-off probe, on January to March 2025, before 1.10 cut 1-second days into 15-minute slices; the `transport` step does not measure it. A window of a symbol's day, starting at a random time within its records, read from disk with one reader: a `.dbn.zst` day file is streamed and stopped past the window's end; a `.dbnblock` file and a DbnPack day of 1.8 and 1.9, one block, must be decoded whole first. 1,000 symbol-days of each:

| Window | 1-minute: `.dbn.zst` | `.dbnblock` | 1-second: `.dbn.zst` | `.dbnblock` | DbnPack, kept open |
|---|--:|--:|--:|--:|--:|
| 15 minutes | 0.26 ms | 0.23 ms | 2.7 ms | 8.3 ms | 9.3 ms |
| 30 minutes | 0.25 ms | 0.24 ms | 3.4 ms | 8.2 ms | 8.0 ms |
| 1 hour | 0.22 ms | 0.19 ms | 4.2 ms | 8.6 ms | 8.5 ms |
| The whole day | 0.47 ms | 0.44 ms | 14.9 ms | 16.4 ms | 16.2 ms |

- **A 1-minute day is small enough that a block is read and decoded whole in less time than a day file is streamed,** whatever the window.
- **A 1-second day was not:** a block of a whole day cost about 8 ms however small the window, against 2.7 ms to stream 15 minutes from a day file. Since 1.10 a DbnPack file cuts a 1-second day into 15-minute slices ([#67](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/67)), so a window reads only the slices it covers.

## Reading whole days

Measured with 1.8 and 1.9 by the same probe; the `transport` step does not measure it. A random symbol-day read whole from disk, the file opened, read, decoded and its records parsed, one reader, 20,000 reads. The month files stay open, as the cached client keeps them. The rows of each column come from two runs of the same probe, so compare within a run more than across:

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

DbnPack read a 1-minute day fastest, and Parquet a 1-second day. On disk, rounded up to 4 KB clusters, 1-minute DbnPack month files took 50.5% of the day files and Parquet 58.3%, as a month file wastes no cluster per day. [The DbnPack format](dbnpack-format.md) has the sizes of 1.10's `DBNPK02` files.

## What a protocol would have to handle

- **Order.** Blocks arrive grouped by instrument, each in time order. A client that wants one time-ordered stream across instruments merges the blocks, a cheap merge since each is sorted.
- **Whole slices.** A block holds one instrument over a time slice, a day, or 15 minutes of 1-second data, and is written from the whole slice, so a server sends it once the slice is complete, and a client decodes it whole before it reads a record of it. That is right for historical data, wrong for a live feed.
- **Exactness.** A block decodes to the exact DBN bytes it was written from, so a client keeps using its DBN reader.
- **Versioning.** A block starts with a byte naming its encoding, so a new encoding takes a new value, which an older client refuses rather than misreads.

Not measured: which zstd level Databento uses, real network effects (TCP, latency, HTTP), schemas other than bbo and cbbo, and the per-response metadata.

## Where it fits

**Better for storing and serving historical data:** one symbol over an hour, days or months, or every contract of a chain for a day. There blocks are about 40% smaller than zstd level 3 for one symbol and about a quarter smaller for a chain, at a slower encode, which a store of blocks pays once.

**Not for live streaming:** a block needs its whole slice before it is written, and must be decoded whole before any record of it is read. The 15-minute slices of 1-second data shorten the wait, not remove it.

To measure it again, run the benchmark app's `transport` step on a real cache, as its [README](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) shows.
