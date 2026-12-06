# DbnBlock as a transport

What a server and a client would gain by sending historical data as [DbnBlocks](dbnpack-format.md#block) instead of DBN compressed with zstd, measured offline on real data. This package sends nothing over a network: the page measures what a protocol would carry, for Databento or anyone serving DBN, and how the block formats read from disk compared with day files and Parquet.

**In short:** blocks are about 40% smaller than DBN compressed at zstd level 3 for one symbol's data, 1-minute or 1-second, over a day or a month, 30% smaller for an hour of 1-minute data, and about 24% smaller for a whole options chain's day. Written in encoding 2 alone, as compaction writes them since 1.11, they also encode faster than zstd 3, in half to 85% of its time, and decode about as fast, so they deliver sooner at every link speed measured. Sent as compaction stored them, they cost the server a read instead of an encode, a quarter of the time for a 1-second day, but an hour of a schema kept a block a day sends the whole day. They suit storing and serving historical requests. They do not suit live streaming, as a block is written from a whole slice and decoded whole.

## What was measured

The [benchmark app](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md)'s `transport` step, on a copy of a real cache, so the figures can be measured again with any release:

- **The data:** August to October 2026: 170,742 real symbol-days of OPRA cbbo-1m, 2,790 of OPRA cbbo-1s and 85 of GLBX bbo-1m.
- **The blocks:** as compaction writes them into `DBNPK02` files, with the schema's word transforms, a block a day, or one for each 15 minutes of a 1-second day.
- **The machine:** the [benchmark](performance.md)'s, an AMD Ryzen 9 3900X with an NVMe SSD, Windows 10, .NET 8. Every figure is from one core.

A response was sent in three ways:

- **Stream:** one DBN stream of the response's records, compressed whole with zstd at level 3, 9 or 19, since Databento's level is not known. A response of many instruments has its records in time order, as a multi-symbol response arrives.
- **Blocks:** each symbol-day's records cut into slices and each slice encoded with `DbnBlock.FromRecords`, back to back, at zstd level 3, under each `DbnBlockEncodingChoice`: `WordTransformShuffleZstd`, [encoding 2](dbnpack-format.md#encoding-2-per-word-transform--shuffle) alone, compaction's default since 1.11; `Smallest`, both encodings and the smaller kept, as 1.10's compaction wrote every block; and `ZstdOnly`, plain zstd alone.
- **Stored blocks:** the blocks compaction wrote into the cache's DbnPack files, sent as they are. The server reads the slices the response covers and decodes nothing; the client decodes them and keeps the records in the window asked for. A schema kept a block a day sends the whole day for an hour of it.

Only the records were compared: the per-response metadata, which a stream carries once and blocks once each, was left out of both. *Encode* is the server's compression, or for stored blocks its read of them from the cache's files, much of it served by the operating system's file cache, as compaction had just written them; the other forms encode responses held in memory. *Decode* is the client's decompression back to DBN, for stored blocks with the records outside the window found and dropped; parsing the records costs the same either way and is left out. *Delivered* adds encode, the bytes over the link and decode, for all the responses one after another. Every response was decoded back and checked to hold exactly its records. Up to 1,000 responses of each shape were picked at random from the seed, and the first of each shape was sent once untimed to warm up.

## Whole responses

### 1-minute options: OPRA cbbo-1m

One symbol, one hour: 1,000 responses, 3.8 MB of records; the hour as one block, or the day's stored block. 88.4% of the stored blocks' records were outside the hour and dropped.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 0.84 MB | 100% | 19 ms | 5 ms | 0.09 s | 0.03 s |
| zstd 9 | 0.82 MB | 96.8% | 119 ms | 4 ms | 0.19 s | 0.13 s |
| zstd 19 | 0.76 MB | 90.7% | 1,694 ms | 5 ms | 1.76 s | 1.71 s |
| **DbnBlock WordTransformShuffleZstd** | **0.59 MB** | **70.3%** | **16 ms** | **8 ms** | **0.07 s** | **0.03 s** |
| DbnBlock Smallest | 0.59 MB | 70.1% | 33 ms | 7 ms | 0.09 s | 0.04 s |
| DbnBlock ZstdOnly | 0.84 MB | 100.1% | 17 ms | 5 ms | 0.09 s | 0.03 s |
| DbnBlock stored | 3.71 MB | 439.9% | 37 ms | 36 ms | 0.37 s | 0.10 s |

One symbol, one day: 1,000 responses, 33.1 MB of records; a block a day.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 6.35 MB | 100% | 109 ms | 26 ms | 0.64 s | 0.19 s |
| zstd 9 | 6.10 MB | 96.0% | 490 ms | 22 ms | 1.00 s | 0.56 s |
| zstd 19 | 5.66 MB | 89.0% | 17,032 ms | 28 ms | 17.51 s | 17.11 s |
| **DbnBlock WordTransformShuffleZstd** | **3.74 MB** | **58.9%** | **73 ms** | **35 ms** | **0.41 s** | **0.14 s** |
| DbnBlock Smallest | 3.74 MB | 58.9% | 172 ms | 34 ms | 0.51 s | 0.24 s |
| DbnBlock ZstdOnly | 6.35 MB | 100.0% | 104 ms | 125 ms | 0.74 s | 0.28 s |
| DbnBlock stored | 3.74 MB | 58.9% | 45 ms | 34 ms | 0.38 s | 0.11 s |

One symbol, a month: 1,000 responses of 1 to 15 days, 98.7 MB of records; a block a day.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 18.92 MB | 100% | 403 ms | 82 ms | 2.00 s | 0.64 s |
| zstd 9 | 18.04 MB | 95.3% | 1,614 ms | 67 ms | 3.12 s | 1.82 s |
| zstd 19 | 16.60 MB | 87.7% | 46,484 ms | 83 ms | 47.90 s | 46.70 s |
| **DbnBlock WordTransformShuffleZstd** | **11.23 MB** | **59.3%** | **205 ms** | **85 ms** | **1.19 s** | **0.38 s** |
| DbnBlock Smallest | 11.23 MB | 59.3% | 482 ms | 83 ms | 1.46 s | 0.66 s |
| DbnBlock ZstdOnly | 19.04 MB | 100.6% | 299 ms | 87 ms | 1.91 s | 0.54 s |
| DbnBlock stored | 11.23 MB | 59.3% | 113 ms | 97 ms | 1.11 s | 0.30 s |

A whole options chain, one day: 1,000 responses of 1 to 2,278 contracts, 3,289.9 MB of records; a block per contract.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 491.62 MB | 100% | 8,798 ms | 2,670 ms | 50.80 s | 15.40 s |
| zstd 9 | 473.53 MB | 96.3% | 48,950 ms | 2,378 ms | 89.21 s | 55.12 s |
| zstd 19 | 354.80 MB | 72.2% | 1,449,022 ms | 2,335 ms | 1,479.74 s | 1,454.20 s |
| **DbnBlock WordTransformShuffleZstd** | **374.03 MB** | **76.1%** | **6,032 ms** | **2,678 ms** | **38.63 s** | **11.70 s** |
| DbnBlock Smallest | 374.03 MB | 76.1% | 15,020 ms | 2,724 ms | 47.67 s | 20.74 s |
| DbnBlock ZstdOnly | 633.20 MB | 128.8% | 9,116 ms | 2,694 ms | 62.47 s | 16.87 s |
| DbnBlock stored | 374.03 MB | 76.1% | 8,270 ms | 2,762 ms | 40.95 s | 14.02 s |

### 1-second options: OPRA cbbo-1s

One symbol, one hour: 1,000 responses, 195.0 MB of records; a block each 15 minutes, so the stored blocks hold the hour alone.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 29.97 MB | 100% | 640 ms | 145 ms | 3.18 s | 1.03 s |
| zstd 9 | 28.31 MB | 94.5% | 2,805 ms | 99 ms | 5.17 s | 3.13 s |
| zstd 19 | 25.90 MB | 86.4% | 91,821 ms | 133 ms | 94.03 s | 92.16 s |
| **DbnBlock WordTransformShuffleZstd** | **18.02 MB** | **60.1%** | **387 ms** | **155 ms** | **1.98 s** | **0.69 s** |
| DbnBlock Smallest | 18.02 MB | 60.1% | 842 ms | 154 ms | 2.44 s | 1.14 s |
| DbnBlock ZstdOnly | 30.41 MB | 101.5% | 521 ms | 204 ms | 3.16 s | 0.97 s |
| DbnBlock stored | 18.02 MB | 60.1% | 461 ms | 177 ms | 2.08 s | 0.78 s |

One symbol, one day: 1,000 responses, 1,526.7 MB of records; a block each 15 minutes.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Delivered at 100 Mb/s | At 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 231.13 MB | 100% | 4,183 ms | 1,140 ms | 23.81 s | 7.17 s |
| zstd 9 | 223.78 MB | 96.8% | 22,151 ms | 868 ms | 40.92 s | 24.81 s |
| zstd 19 | 199.24 MB | 86.2% | 540,882 ms | 994 ms | 557.81 s | 543.47 s |
| **DbnBlock WordTransformShuffleZstd** | **140.53 MB** | **60.8%** | **2,635 ms** | **1,184 ms** | **15.06 s** | **4.94 s** |
| DbnBlock Smallest | 140.52 MB | 60.8% | 6,078 ms | 1,212 ms | 18.53 s | 8.41 s |
| DbnBlock ZstdOnly | 237.19 MB | 102.6% | 3,577 ms | 1,091 ms | 23.64 s | 6.57 s |
| DbnBlock stored | 140.53 MB | 60.8% | 630 ms | 1,195 ms | 13.07 s | 2.95 s |

A month of one symbol measured as a day did, but for the stored blocks' read: the cache's 1-second contracts hold one or two days each a month, so its 1,000 responses were 1,537.0 MB of records, 60.8% of zstd 3 as blocks, encoded in 2,685 ms against zstd 3's 4,196 ms, and the stored blocks read in 1,576 ms.

### 1-minute futures: GLBX bbo-1m

The cache held only 85 symbol-days of it, so each shape has 85 responses or fewer, of a few MB: the sizes hold, the times are too small to rely on. 95.0% of the records of the hour's stored blocks were outside it.

| Shape | Records | zstd 3 | DbnBlock | Of zstd 3 | Stored |
|---|--:|--:|--:|--:|--:|
| One symbol, one hour, 85 responses | 0.4 MB | 0.15 MB | 0.10 MB | 64.5% | 1.61 MB |
| One symbol, one day, 85 responses | 7.4 MB | 2.77 MB | 1.61 MB | 58.2% | 1.61 MB |
| One symbol, a month, 9 responses of 2 to 24 days | 7.4 MB | 2.71 MB | 1.61 MB | 59.6% | 1.61 MB |

### What the tables show

- **Blocks are about 40% smaller for one symbol,** 1-minute or 1-second, a day or a month: 58% to 61% of zstd 3, smaller than zstd 19 at a fraction of its time. An hour of 1-minute data, at most 60 records, leaves less to save, 70%.
- **Grouping by instrument is what does it.** A chain's stream already compresses better than one symbol's, 6.7 times against 5.2, as zstd finds the many contracts quoting the same minute, so blocks save about a quarter there. Only zstd 19 is smaller on chains, at about 165 times zstd 3's encode time: fine for files built once and downloaded many times, too slow for a server answering requests.
- **Encoding 2 alone encodes faster than zstd 3,** in 51% to 84% of its time, and in 40% to 46% of `Smallest`'s, for the same bytes within 0.2%: `Smallest` kept plain zstd for up to 10% of the blocks of an hour of 1-minute data, a few records each, and 3% of 1-second slices, saving almost nothing. Decode is within a tenth of zstd 3's for months, chains and 1-second data; a 1-minute day or hour decodes a third to 60% slower, a few microseconds a response, as its few records leave a block's fixed cost showing.
- **So blocks deliver sooner at every link speed measured.** Their encode and decode together take no longer than zstd 3's, the same for an hour of 1-minute data and less for every other shape, and their bytes are fewer. Under 1.10's `Smallest`, which encoded every slice twice, they delivered sooner only below about 100 to 350 Mb/s for each core encoding. Plain zstd in blocks, `ZstdOnly`, is no smaller than a stream: the gain is the word transforms', not the cutting into blocks.
- **Stored blocks save the server the encode where a response's window is whole slices.** For a 1-second day the read took a quarter of encoding's time, 630 ms against 2,635 ms, and for a 1-minute day or month a little over half. Reading many small blocks costs more than encoding them from memory: a chain's 99,631 blocks read in 8,270 ms, against 6,032 ms to encode, and a 1-second hour's in 461 ms against 387 ms.
- **For an hour of a schema kept a block a day, stored blocks send the whole day:** 4.4 times zstd 3's bytes for an hour of 1-minute options, of which the client drops 88% of the records. A server would send such hours encoded on demand, or a store would cut those schemas into shorter slices.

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

**Better for storing and serving historical data:** one symbol over an hour, days or months, or every contract of a chain for a day. There blocks are about 40% smaller than zstd level 3 for one symbol and about a quarter smaller for a chain, and encode faster than zstd 3; a store of blocks pays the encode once, and serves whole days or 15-minute slices of 1-second data with a read.

**Not for live streaming:** a block needs its whole slice before it is written, and must be decoded whole before any record of it is read. The 15-minute slices of 1-second data shorten the wait, not remove it.

To measure it again, run the benchmark app's `transport` step on a real cache, as its [README](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) shows.
