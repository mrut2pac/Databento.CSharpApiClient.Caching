# DbnBlock as a transport

What a server and a client would gain by sending historical data as [DbnBlocks](dbnpack-format.md#block) instead of DBN compressed with zstd, measured offline on real data. This package sends nothing over a network: the page measures what a protocol would carry, for Databento or anyone serving DBN, and how the block formats read from disk compared with day files and Parquet.

**In short:** blocks are about 40% smaller than DBN compressed at zstd level 3 for one symbol's data, 1-minute or 1-second, over a day or a month, 30% smaller for an hour of 1-minute data, and about 24% smaller for a whole options chain's day. Written in encoding 2 alone, as compaction writes them since 1.11, they also encode faster than zstd 3, in half to 85% of its time, and decode about as fast, so they deliver sooner at every link speed measured. Sent as compaction stored them, they cost the server a read of the blocks instead of an encode, but an hour of a schema kept a block a day sends the whole day. They suit storing and serving historical requests. They do not suit live streaming, as a block is written from a whole slice and decoded whole.

## What was measured

The [benchmark app](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md)'s `transport` step, on a copy of a real cache, so the figures can be measured again with any release:

- **The data:** August to October 2026: 170,742 real symbol-days of OPRA cbbo-1m, 2,790 of OPRA cbbo-1s and 85 of GLBX bbo-1m.
- **The blocks:** as compaction writes them into `DBNPK02` files, with the schema's word transforms, a block a day, or one for each 15 minutes of a 1-second day.
- **The machine:** the [benchmark](performance.md)'s, an AMD Ryzen 9 3900X with an NVMe SSD, Windows 10, .NET 8. Every figure is from one core.

A response was sent in three ways:

- **Stream:** one DBN stream of the response's records, compressed whole with zstd at level 3, 9 or 19, since Databento's level is not known. A response of many instruments has its records in time order, as a multi-symbol response arrives.
- **Blocks:** each symbol-day's records cut into slices and each slice encoded with `DbnBlock.FromRecords`, back to back, at zstd level 3, under each `DbnBlockEncodingChoice`: `WordTransformShuffleZstd`, [encoding 2](dbnpack-format.md#encoding-2-per-word-transform--shuffle) alone, compaction's default since 1.11; `Smallest`, both encodings and the smaller kept, as 1.10's compaction wrote every block; and `ZstdOnly`, plain zstd alone.
- **Stored blocks:** the blocks compaction wrote into the cache's DbnPack files, sent as they are, so the server encodes nothing; the client decodes them and keeps the records in the window asked for. A schema kept a block a day sends the whole day for an hour of it.

Only the records were compared: the per-response metadata, which a stream carries once and blocks once each, was left out of both. Every figure is a response's mean, over the responses of its shape. *Bytes* is what one response sends, *encode* the server's compression, *decode* the client's decompression back to DBN, for stored blocks with the records outside the window found and dropped; parsing the records costs the same either way and is left out. *Send* is the bytes' time over the link, and *combined delivery* adds the server's encode, the send and the client's decode. Every response was decoded back and checked to hold exactly its records. Up to 1,000 responses of each shape were picked at random from the seed, and the first of each shape was sent once untimed to warm up.

*No figure includes reading the records from disk, which every form needs and the [performance page](performance.md) measures: the times are the bytes and their coding alone. A real request also adds its protocol's: a connection, a TLS handshake, HTTP headers and at least one round trip, the same whatever the response's size. That buries the saving on a small response, such as one symbol's 1-minute day, whose blocks save 2.6 KB and deliver 0.24 ms sooner at 100 Mb/s, and matters less as responses grow: a 1-second day's blocks save 90 KB and 8.7 ms, a chain's 118 KB and 12 ms.*

## Whole responses

In each table, the bold row is the encoding compaction writes by default. A second table under each gives a response's combined delivery, the server's encode, the send over the wire and the client's decode added; in it, the stored blocks' row is in bold italic where it delivers sooner than the default at both link speeds.

### 1-minute options: OPRA cbbo-1m

One symbol, one hour: 1,000 responses sampled, of 3.83 KB of records each on average; the hour as one block, or the day's stored block, of which 88.4% of the records were outside the hour and dropped.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 0.842 KB | 100% | 0.019 ms | 0.005 ms | 0.067 ms | 0.007 ms |
| zstd 9 | 0.816 KB | 96.8% | 0.119 ms | 0.004 ms | 0.065 ms | 0.007 ms |
| zstd 19 | 0.764 KB | 90.7% | 1.69 ms | 0.005 ms | 0.061 ms | 0.006 ms |
| **DbnBlock WordTransformShuffleZstd** | **0.592 KB** | **70.3%** | **0.016 ms** | **0.008 ms** | **0.047 ms** | **0.005 ms** |
| DbnBlock Smallest | 0.591 KB | 70.1% | 0.033 ms | 0.007 ms | 0.047 ms | 0.005 ms |
| DbnBlock ZstdOnly | 0.843 KB | 100.1% | 0.017 ms | 0.005 ms | 0.067 ms | 0.007 ms |
| DbnBlock stored | 3.71 KB | 439.9% | 0 ms | 0.036 ms | 0.296 ms | 0.030 ms |

Combined delivery - server encode + send over wire + client decode; stored blocks have no server encode:

| Encoding | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 0.091 ms | 0.031 ms |
| zstd 9 | 0.188 ms | 0.129 ms |
| zstd 19 | 1.76 ms | 1.71 ms |
| **DbnBlock WordTransformShuffleZstd** | **0.071 ms** | **0.028 ms** |
| DbnBlock Smallest | 0.087 ms | 0.044 ms |
| DbnBlock ZstdOnly | 0.090 ms | 0.029 ms |
| DbnBlock stored | 0.333 ms | 0.066 ms |

One symbol, one day: 1,000 responses sampled, of 33.1 KB of records each on average; a block a day.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 6.35 KB | 100% | 0.109 ms | 0.026 ms | 0.508 ms | 0.051 ms |
| zstd 9 | 6.10 KB | 96.0% | 0.490 ms | 0.022 ms | 0.488 ms | 0.049 ms |
| zstd 19 | 5.66 KB | 89.0% | 17.0 ms | 0.028 ms | 0.453 ms | 0.045 ms |
| **DbnBlock WordTransformShuffleZstd** | **3.74 KB** | **58.9%** | **0.073 ms** | **0.035 ms** | **0.299 ms** | **0.030 ms** |
| DbnBlock Smallest | 3.74 KB | 58.9% | 0.172 ms | 0.034 ms | 0.299 ms | 0.030 ms |
| DbnBlock ZstdOnly | 6.35 KB | 100.0% | 0.104 ms | 0.125 ms | 0.508 ms | 0.051 ms |
| DbnBlock stored | 3.74 KB | 58.9% | 0 ms | 0.034 ms | 0.299 ms | 0.030 ms |

Combined delivery - server encode + send over wire + client decode; stored blocks have no server encode:

| Encoding | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 0.643 ms | 0.186 ms |
| zstd 9 | 1.00 ms | 0.561 ms |
| zstd 19 | 17.5 ms | 17.1 ms |
| **DbnBlock WordTransformShuffleZstd** | **0.407 ms** | **0.138 ms** |
| DbnBlock Smallest | 0.505 ms | 0.236 ms |
| DbnBlock ZstdOnly | 0.737 ms | 0.280 ms |
| ***DbnBlock stored*** | ***0.334 ms*** | ***0.064 ms*** |

One symbol, a month: 1,000 responses sampled, of 1 to 15 days and 98.7 KB of records each on average; a block a day.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 18.9 KB | 100% | 0.403 ms | 0.082 ms | 1.51 ms | 0.151 ms |
| zstd 9 | 18.0 KB | 95.3% | 1.61 ms | 0.067 ms | 1.44 ms | 0.144 ms |
| zstd 19 | 16.6 KB | 87.7% | 46.5 ms | 0.083 ms | 1.33 ms | 0.133 ms |
| **DbnBlock WordTransformShuffleZstd** | **11.2 KB** | **59.3%** | **0.205 ms** | **0.085 ms** | **0.898 ms** | **0.090 ms** |
| DbnBlock Smallest | 11.2 KB | 59.3% | 0.482 ms | 0.083 ms | 0.898 ms | 0.090 ms |
| DbnBlock ZstdOnly | 19.0 KB | 100.6% | 0.299 ms | 0.087 ms | 1.52 ms | 0.152 ms |
| DbnBlock stored | 11.2 KB | 59.3% | 0 ms | 0.097 ms | 0.898 ms | 0.090 ms |

Combined delivery - server encode + send over wire + client decode; stored blocks have no server encode:

| Encoding | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 2.00 ms | 0.636 ms |
| zstd 9 | 3.12 ms | 1.82 ms |
| zstd 19 | 47.9 ms | 46.7 ms |
| **DbnBlock WordTransformShuffleZstd** | **1.19 ms** | **0.379 ms** |
| DbnBlock Smallest | 1.46 ms | 0.655 ms |
| DbnBlock ZstdOnly | 1.91 ms | 0.538 ms |
| ***DbnBlock stored*** | ***0.996 ms*** | ***0.187 ms*** |

A whole options chain, one day: 1,000 responses sampled, of 1 to 2,278 contracts and 3.29 MB of records each on average; a block per contract.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 492 KB | 100% | 8.80 ms | 2.67 ms | 39.3 ms | 3.93 ms |
| zstd 9 | 474 KB | 96.3% | 48.9 ms | 2.38 ms | 37.9 ms | 3.79 ms |
| zstd 19 | 355 KB | 72.2% | 1,449 ms | 2.34 ms | 28.4 ms | 2.84 ms |
| **DbnBlock WordTransformShuffleZstd** | **374 KB** | **76.1%** | **6.03 ms** | **2.68 ms** | **29.9 ms** | **2.99 ms** |
| DbnBlock Smallest | 374 KB | 76.1% | 15.0 ms | 2.72 ms | 29.9 ms | 2.99 ms |
| DbnBlock ZstdOnly | 633 KB | 128.8% | 9.12 ms | 2.69 ms | 50.7 ms | 5.07 ms |
| DbnBlock stored | 374 KB | 76.1% | 0 ms | 2.76 ms | 29.9 ms | 2.99 ms |

Combined delivery - server encode + send over wire + client decode; stored blocks have no server encode:

| Encoding | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 50.8 ms | 15.4 ms |
| zstd 9 | 89.2 ms | 55.1 ms |
| zstd 19 | 1,480 ms | 1,454 ms |
| **DbnBlock WordTransformShuffleZstd** | **38.6 ms** | **11.7 ms** |
| DbnBlock Smallest | 47.7 ms | 20.7 ms |
| DbnBlock ZstdOnly | 62.5 ms | 16.9 ms |
| ***DbnBlock stored*** | ***32.7 ms*** | ***5.75 ms*** |

### 1-second options: OPRA cbbo-1s

One symbol, one hour: 1,000 responses sampled, of 195 KB of records each on average; a block each 15 minutes, so the stored blocks hold the hour alone.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 30.0 KB | 100% | 0.640 ms | 0.145 ms | 2.40 ms | 0.240 ms |
| zstd 9 | 28.3 KB | 94.5% | 2.81 ms | 0.099 ms | 2.26 ms | 0.226 ms |
| zstd 19 | 25.9 KB | 86.4% | 91.8 ms | 0.133 ms | 2.07 ms | 0.207 ms |
| **DbnBlock WordTransformShuffleZstd** | **18.0 KB** | **60.1%** | **0.387 ms** | **0.155 ms** | **1.44 ms** | **0.144 ms** |
| DbnBlock Smallest | 18.0 KB | 60.1% | 0.842 ms | 0.154 ms | 1.44 ms | 0.144 ms |
| DbnBlock ZstdOnly | 30.4 KB | 101.5% | 0.521 ms | 0.204 ms | 2.43 ms | 0.243 ms |
| DbnBlock stored | 18.0 KB | 60.1% | 0 ms | 0.177 ms | 1.44 ms | 0.144 ms |

Combined delivery - server encode + send over wire + client decode; stored blocks have no server encode:

| Encoding | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 3.18 ms | 1.03 ms |
| zstd 9 | 5.17 ms | 3.13 ms |
| zstd 19 | 94.0 ms | 92.2 ms |
| **DbnBlock WordTransformShuffleZstd** | **1.98 ms** | **0.686 ms** |
| DbnBlock Smallest | 2.44 ms | 1.14 ms |
| DbnBlock ZstdOnly | 3.16 ms | 0.968 ms |
| ***DbnBlock stored*** | ***1.62 ms*** | ***0.322 ms*** |

One symbol, one day: 1,000 responses sampled, of 1.53 MB of records each on average; a block each 15 minutes.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 231 KB | 100% | 4.18 ms | 1.14 ms | 18.5 ms | 1.85 ms |
| zstd 9 | 224 KB | 96.8% | 22.2 ms | 0.868 ms | 17.9 ms | 1.79 ms |
| zstd 19 | 199 KB | 86.2% | 541 ms | 0.994 ms | 15.9 ms | 1.59 ms |
| **DbnBlock WordTransformShuffleZstd** | **141 KB** | **60.8%** | **2.63 ms** | **1.18 ms** | **11.2 ms** | **1.12 ms** |
| DbnBlock Smallest | 141 KB | 60.8% | 6.08 ms | 1.21 ms | 11.2 ms | 1.12 ms |
| DbnBlock ZstdOnly | 237 KB | 102.6% | 3.58 ms | 1.09 ms | 19.0 ms | 1.90 ms |
| DbnBlock stored | 141 KB | 60.8% | 0 ms | 1.19 ms | 11.2 ms | 1.12 ms |

Combined delivery - server encode + send over wire + client decode; stored blocks have no server encode:

| Encoding | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 23.8 ms | 7.17 ms |
| zstd 9 | 40.9 ms | 24.8 ms |
| zstd 19 | 558 ms | 543 ms |
| **DbnBlock WordTransformShuffleZstd** | **15.1 ms** | **4.94 ms** |
| DbnBlock Smallest | 18.5 ms | 8.41 ms |
| DbnBlock ZstdOnly | 23.6 ms | 6.57 ms |
| ***DbnBlock stored*** | ***12.4 ms*** | ***2.32 ms*** |

A month of one symbol measured as a day did: the cache's 1-second contracts hold one or two days each a month, so its 1,000 responses sampled held 1.54 MB of records each on average, 143 KB as blocks, 60.8% of zstd 3, encoded in 2.69 ms against zstd 3's 4.20 ms.

### 1-minute futures: GLBX bbo-1m

The cache held only 85 symbol-days of it, so fewer responses were sampled: 85 for an hour and for a day, and 9 for a month, of 2 to 24 days each. The sizes hold; the times are too small to rely on. Each row is one response's mean; 95.0% of the records of the hour's stored blocks were outside it and dropped.

| Shape | Records | zstd 3 | DbnBlock | Of zstd 3 | Stored |
|---|--:|--:|--:|--:|--:|
| One symbol, one hour | 4.39 KB | 1.81 KB | 1.17 KB | 64.5% | 19.0 KB |
| One symbol, one day | 87.5 KB | 32.6 KB | 19.0 KB | 58.2% | 19.0 KB |
| One symbol, a month | 826 KB | 301 KB | 179 KB | 59.6% | 179 KB |

### What the tables show

- **Blocks are about 40% smaller for one symbol,** 1-minute or 1-second, a day or a month: 58% to 61% of zstd 3, smaller than zstd 19 at a fraction of its time. An hour of 1-minute data, at most 60 records, leaves less to save, 70%.
- **Grouping by instrument is what does it.** A chain's stream already compresses better than one symbol's, 6.7 times against 5.2, as zstd finds the many contracts quoting the same minute, so blocks save about a quarter there. Only zstd 19 is smaller on chains, at about 165 times zstd 3's encode time: fine for files built once and downloaded many times, too slow for a server answering requests.
- **Encoding 2 alone encodes faster than zstd 3,** in 51% to 84% of its time, and in 40% to 48% of `Smallest`'s, for the same bytes within 0.2%: `Smallest` kept plain zstd for up to 10% of the blocks of an hour of 1-minute data, a few records each, and 3% of 1-second slices, saving almost nothing. Decode is within a tenth of zstd 3's for months, chains and 1-second data; a 1-minute day or hour decodes a third to 60% slower, a few microseconds a response, as its few records leave a block's fixed cost showing.
- **So blocks deliver sooner at every link speed measured.** Their encode and decode together take no longer than zstd 3's, the same for an hour of 1-minute data and less for every other shape, and their bytes are fewer. Under 1.10's `Smallest`, which encoded every slice twice, they delivered sooner only below about 125 to 770 Mb/s for each core encoding, depending on the shape. Plain zstd in blocks, `ZstdOnly`, is no smaller than a stream: the gain is the word transforms', not the cutting into blocks.
- **Stored blocks save the server the encode where a response's window is whole slices:** the same bytes as encoding 2 and the client's same decode. The server still reads them, as every form reads its records, and that read is left out of the tables with the others'. Measured apart, from files compaction had just written, it took 0.63 ms a 1-second day, against 2.63 ms to encode it, but 8.27 ms a chain, whose contracts are one small read each, against 6.03 ms to encode them: many small reads cost more than encoding the same blocks from memory.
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
