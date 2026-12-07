# DbnBlock as a transport

How historical data could be sent: as DBN compressed with zstd for each response, as [DbnBlocks](dbnpack-format.md#block) encoded for each response, or as a cache already stores it, its zstd day files or its DbnPack blocks sent as they are. All of it is measured offline on real data. This package sends nothing over a network: the page measures what each way would carry and cost, for anyone serving DBN, and leaves what that is worth to whoever serves it.

**In short:** for one symbol, blocks take 58% to 61% of the bytes of DBN compressed at zstd level 3, over a day or a month, 1-minute or 1-second; 65% to 70% for an hour of 1-minute data, and 76% for a whole options chain's day. Encoded for each response, they encode in half to 70% of zstd 3's time and deliver sooner at both link speeds measured. Sent as a cache stores them, neither blocks nor day files cost the server an encode: stored blocks are the same bytes as blocks encoded for the response, while stored day files are the size of zstd 3, as they are zstd 3, plus each file's DBN header. Both send their whole stored unit, so an hour of a schema stored a day to a unit sends the whole day; decoding the unit on the server and sending only the hour sends 6 to 18 times fewer bytes, at a fraction of a millisecond of server work. Blocks suit storing and serving historical requests, not live streaming, as a block is written from a whole slice and decoded whole.

## What was measured

The [benchmark app](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md)'s `transport` step, on a copy of a real cache, so the figures can be measured again with any release:

- **The data:** August to October 2026: 170,742 real symbol-days of OPRA cbbo-1m, 2,790 of OPRA cbbo-1s and 85 of GLBX bbo-1m.
- **The blocks:** as compaction writes them into `DBNPK02` files, with the schema's word transforms, a block a day, or one for each 15 minutes of a 1-second day.
- **The machine:** the [benchmark](performance.md)'s, an AMD Ryzen 9 3900X with an NVMe SSD, Windows 10, .NET 8. Every figure is from one core.

A response was sent in these ways:

- **Stream:** one DBN stream of the response's records, compressed whole with zstd at level 3, 9 or 19, since Databento's level is not known. A response of many instruments has its records in time order, as a multi-symbol response arrives.
- **Blocks:** each symbol-day's records cut into slices and each slice encoded with `DbnBlock.FromRecords`, back to back, at zstd level 3, under each `DbnBlockEncodingChoice`: `WordTransformShuffleZstd`, [encoding 2](dbnpack-format.md#encoding-2-per-word-transform--shuffle) alone, compaction's default since 1.11; `Smallest`, both encodings and the smaller kept, as 1.10's compaction wrote every block; and `ZstdOnly`, plain zstd alone.
- **DbnBlock stored:** the blocks compaction wrote into the cache's DbnPack files, sent as they are.
- **zstd day files stored:** the cache's `.dbn.zst` day files, sent as they are, each with its DBN header and metadata, which every other way leaves out.
- **Filtered:** for an hour of a schema stored a day to a unit, the stored day decoded on the server, cut to the hour and encoded again, as blocks or as one zstd 3 stream, the forms the cache stored it in.

The stored ways cost the server no encode; the client decodes what it gets and keeps the records of the window asked for. Every response was decoded back and checked to hold exactly its records, and each stored response was priced without decoding, from the DbnPack index's record counts or from the size a day file's zstd frame states, and the price checked against what the client decoded: every one matched.

Only the records were compared: the per-response metadata, which a stream carries once and blocks once each, was left out but for the day files, which carry theirs inside. Every figure is a response's mean, over the responses of its shape. *Bytes* is what one response sends, *encode* the server's compression, *decode* the client's decompression back to DBN, and for a stored way the client's dropping of the records outside the window; parsing the records costs the same either way and is left out. *Send* is the bytes' time over the link, and *delivery* adds the server's work, the send and the client's decode. Up to 1,000 responses of each shape were picked at random from the seed, and each way was warmed up on the first response it could send.

*No figure includes reading the records from disk, which every way needs and the [performance page](performance.md) measures: the times are the bytes and their coding alone; the stored ways' reads are given apart, under each shape of options. A real request also adds its protocol's: a connection, a TLS handshake, HTTP headers and at least one round trip, the same whatever the response's size. That buries the difference on a small response, such as one symbol's 1-minute day, whose blocks are 2.6 KB smaller than zstd 3 and deliver 0.37 ms sooner at 100 Mb/s, and matters less as responses grow: a 1-second day's blocks are 90 KB smaller and deliver 9.6 ms sooner, a chain's 118 KB and 12.8 ms.*

*The figures are from one run of the benchmark as of 2.0.0, every way measured in turn on the same responses. Against an earlier run of the same data on the same machine, its encodes took up to about 3 times as long and its deliveries up to about 1.4 times, a few figures unchanged or lower, so compare rows of one table, not figures across runs; the sizes do not move.*

## Whole responses

In each table, the bold row is the encoding compaction writes by default. A second table gives a response's delivery, the server's encode, the send over the wire and the client's decode added, and a third the ways that send what the cache stores.

### 1-minute options: OPRA cbbo-1m

One symbol, one hour: 1,000 responses sampled, of 3.83 KB of records each on average; the hour as one block.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 0.842 KB | 100% | 0.042 ms | 0.005 ms | 0.067 ms | 0.007 ms |
| zstd 9 | 0.816 KB | 96.8% | 0.151 ms | 0.004 ms | 0.065 ms | 0.007 ms |
| zstd 19 | 0.764 KB | 90.7% | 1.77 ms | 0.006 ms | 0.061 ms | 0.006 ms |
| **DbnBlock WordTransformShuffleZstd** | **0.592 KB** | **70.3%** | **0.025 ms** | **0.010 ms** | **0.047 ms** | **0.005 ms** |
| DbnBlock Smallest | 0.591 KB | 70.1% | 0.048 ms | 0.008 ms | 0.047 ms | 0.005 ms |
| DbnBlock ZstdOnly | 0.843 KB | 100.1% | 0.024 ms | 0.006 ms | 0.067 ms | 0.007 ms |

| Delivery | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 0.114 ms | 0.054 ms |
| zstd 9 | 0.221 ms | 0.162 ms |
| zstd 19 | 1.84 ms | 1.79 ms |
| **DbnBlock WordTransformShuffleZstd** | **0.082 ms** | **0.039 ms** |
| DbnBlock Smallest | 0.104 ms | 0.062 ms |
| DbnBlock ZstdOnly | 0.098 ms | 0.037 ms |

Sent as stored, a day to a unit: the stored ways send the whole day, of which the client drops 88.4% of the records; the filtered ways decode the day on the server and send the hour. *Server* is that decode, cut and encode. The server's read of the stored day took 0.061 ms for blocks and 0.147 ms for a day file.

| Way | Bytes | Of zstd 3 | Server | Client decode | Delivered at 100 Mb/s | Delivered at 1 Gb/s | Records dropped |
|---|--:|--:|--:|--:|--:|--:|--:|
| DbnBlock stored | 3.71 KB | 439.9% | 0 ms | 0.056 ms | 0.353 ms | 0.086 ms | 88.4% |
| zstd day files stored | 6.39 KB | 758.6% | 0 ms | 0.034 ms | 0.545 ms | 0.085 ms | 88.4% |
| zstd day files filtered | 0.842 KB | 100.0% | 0.081 ms | 0.004 ms | 0.152 ms | 0.092 ms | 0% |
| DbnBlock filtered | 0.592 KB | 70.3% | 0.068 ms | 0.008 ms | 0.123 ms | 0.080 ms | 0% |

One symbol, one day: 1,000 responses sampled, of 33.1 KB of records each on average; a block a day.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 6.35 KB | 100% | 0.344 ms | 0.027 ms | 0.508 ms | 0.051 ms |
| zstd 9 | 6.10 KB | 96.0% | 0.649 ms | 0.023 ms | 0.488 ms | 0.049 ms |
| zstd 19 | 5.66 KB | 89.0% | 18.4 ms | 0.045 ms | 0.453 ms | 0.045 ms |
| **DbnBlock WordTransformShuffleZstd** | **3.74 KB** | **58.9%** | **0.174 ms** | **0.040 ms** | **0.299 ms** | **0.030 ms** |
| DbnBlock Smallest | 3.74 KB | 58.9% | 0.324 ms | 0.038 ms | 0.299 ms | 0.030 ms |
| DbnBlock ZstdOnly | 6.35 KB | 100.0% | 0.195 ms | 0.038 ms | 0.508 ms | 0.051 ms |

| Delivery | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 0.880 ms | 0.422 ms |
| zstd 9 | 1.16 ms | 0.721 ms |
| zstd 19 | 18.9 ms | 18.5 ms |
| **DbnBlock WordTransformShuffleZstd** | **0.512 ms** | **0.243 ms** |
| DbnBlock Smallest | 0.661 ms | 0.392 ms |
| DbnBlock ZstdOnly | 0.741 ms | 0.284 ms |

| Sent as stored | Bytes | Of zstd 3 | Client decode | Delivered at 100 Mb/s | Delivered at 1 Gb/s | Server's read |
|---|--:|--:|--:|--:|--:|--:|
| DbnBlock stored | 3.74 KB | 58.9% | 0.042 ms | 0.342 ms | 0.072 ms | 0.080 ms |
| zstd day files stored | 6.46 KB | 101.7% | 0.029 ms | 0.546 ms | 0.081 ms | 0.315 ms |

One symbol, a month: 1,000 responses sampled, of 1 to 15 days and 98.7 KB of records each on average; a block a day.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 18.9 KB | 100% | 0.670 ms | 0.093 ms | 1.51 ms | 0.151 ms |
| zstd 9 | 18.0 KB | 95.3% | 1.95 ms | 0.073 ms | 1.44 ms | 0.144 ms |
| zstd 19 | 16.6 KB | 87.7% | 52.4 ms | 0.107 ms | 1.33 ms | 0.133 ms |
| **DbnBlock WordTransformShuffleZstd** | **11.2 KB** | **59.3%** | **0.344 ms** | **0.101 ms** | **0.898 ms** | **0.090 ms** |
| DbnBlock Smallest | 11.2 KB | 59.3% | 0.714 ms | 0.100 ms | 0.898 ms | 0.090 ms |
| DbnBlock ZstdOnly | 19.0 KB | 100.6% | 0.418 ms | 0.099 ms | 1.52 ms | 0.152 ms |

| Delivery | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 2.28 ms | 0.914 ms |
| zstd 9 | 3.46 ms | 2.16 ms |
| zstd 19 | 53.8 ms | 52.6 ms |
| **DbnBlock WordTransformShuffleZstd** | **1.34 ms** | **0.536 ms** |
| DbnBlock Smallest | 1.71 ms | 0.904 ms |
| DbnBlock ZstdOnly | 2.04 ms | 0.669 ms |

| Sent as stored | Bytes | Of zstd 3 | Client decode | Delivered at 100 Mb/s | Delivered at 1 Gb/s | Server's read |
|---|--:|--:|--:|--:|--:|--:|
| DbnBlock stored | 11.2 KB | 59.3% | 0.127 ms | 1.02 ms | 0.217 ms | 0.146 ms |
| zstd day files stored | 19.4 KB | 102.3% | 0.084 ms | 1.63 ms | 0.239 ms | 0.503 ms |

A whole options chain, one day: 1,000 responses sampled, of 1 to 2,278 contracts and 3.29 MB of records each on average; a block per contract.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 492 KB | 100% | 10.4 ms | 3.36 ms | 39.3 ms | 3.93 ms |
| zstd 9 | 474 KB | 96.3% | 56.9 ms | 3.03 ms | 37.9 ms | 3.79 ms |
| zstd 19 | 355 KB | 72.2% | 1,902 ms | 3.34 ms | 28.4 ms | 2.84 ms |
| **DbnBlock WordTransformShuffleZstd** | **374 KB** | **76.1%** | **7.26 ms** | **3.15 ms** | **29.9 ms** | **2.99 ms** |
| DbnBlock Smallest | 374 KB | 76.1% | 17.2 ms | 3.33 ms | 29.9 ms | 2.99 ms |
| DbnBlock ZstdOnly | 633 KB | 128.8% | 10.5 ms | 3.05 ms | 50.7 ms | 5.07 ms |

| Delivery | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 53.1 ms | 17.7 ms |
| zstd 9 | 97.8 ms | 63.7 ms |
| zstd 19 | 1,933 ms | 1,908 ms |
| **DbnBlock WordTransformShuffleZstd** | **40.3 ms** | **13.4 ms** |
| DbnBlock Smallest | 50.5 ms | 23.5 ms |
| DbnBlock ZstdOnly | 64.2 ms | 18.7 ms |

| Sent as stored | Bytes | Of zstd 3 | Client decode | Delivered at 100 Mb/s | Delivered at 1 Gb/s | Server's read |
|---|--:|--:|--:|--:|--:|--:|
| DbnBlock stored | 374 KB | 76.1% | 3.53 ms | 33.5 ms | 6.53 ms | 8.98 ms |
| zstd day files stored | 644 KB | 131.0% | 2.86 ms | 54.4 ms | 8.01 ms | 9.10 ms |

### 1-second options: OPRA cbbo-1s

One symbol, one hour: 1,000 responses sampled, of 195 KB of records each on average; a block each 15 minutes, so the stored blocks hold the hour alone and none is filtered.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 30.0 KB | 100% | 1.07 ms | 0.170 ms | 2.40 ms | 0.240 ms |
| zstd 9 | 28.3 KB | 94.5% | 3.64 ms | 0.126 ms | 2.26 ms | 0.226 ms |
| zstd 19 | 25.9 KB | 86.4% | 104 ms | 0.171 ms | 2.07 ms | 0.207 ms |
| **DbnBlock WordTransformShuffleZstd** | **18.0 KB** | **60.1%** | **0.544 ms** | **0.167 ms** | **1.44 ms** | **0.144 ms** |
| DbnBlock Smallest | 18.0 KB | 60.1% | 1.05 ms | 0.167 ms | 1.44 ms | 0.144 ms |
| DbnBlock ZstdOnly | 30.4 KB | 101.5% | 0.632 ms | 0.144 ms | 2.43 ms | 0.243 ms |

| Delivery | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 3.64 ms | 1.48 ms |
| zstd 9 | 6.03 ms | 3.99 ms |
| zstd 19 | 107 ms | 105 ms |
| **DbnBlock WordTransformShuffleZstd** | **2.15 ms** | **0.856 ms** |
| DbnBlock Smallest | 2.66 ms | 1.36 ms |
| DbnBlock ZstdOnly | 3.21 ms | 1.02 ms |

| Sent as stored | Bytes | Of zstd 3 | Client decode | Delivered at 100 Mb/s | Delivered at 1 Gb/s | Server's read | Records dropped |
|---|--:|--:|--:|--:|--:|--:|--:|
| DbnBlock stored | 18.0 KB | 60.1% | 0.217 ms | 1.66 ms | 0.361 ms | 0.778 ms | 0.0% |
| zstd day files stored | 232 KB | 772.7% | 1.43 ms | 20.0 ms | 3.28 ms | 0.494 ms | 87.2% |

One symbol, one day: 1,000 responses sampled, of 1.53 MB of records each on average; a block each 15 minutes.

| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |
|---|--:|--:|--:|--:|--:|--:|
| zstd 3 | 231 KB | 100% | 5.53 ms | 1.59 ms | 18.5 ms | 1.85 ms |
| zstd 9 | 224 KB | 96.8% | 29.8 ms | 1.11 ms | 17.9 ms | 1.79 ms |
| zstd 19 | 199 KB | 86.2% | 671 ms | 1.23 ms | 15.9 ms | 1.59 ms |
| **DbnBlock WordTransformShuffleZstd** | **141 KB** | **60.8%** | **3.29 ms** | **1.46 ms** | **11.2 ms** | **1.12 ms** |
| DbnBlock Smallest | 141 KB | 60.8% | 7.26 ms | 1.53 ms | 11.2 ms | 1.12 ms |
| DbnBlock ZstdOnly | 237 KB | 102.6% | 4.23 ms | 1.33 ms | 19.0 ms | 1.90 ms |

| Delivery | At 100 Mb/s | At 1 Gb/s |
|---|--:|--:|
| zstd 3 | 25.6 ms | 8.97 ms |
| zstd 9 | 48.8 ms | 32.7 ms |
| zstd 19 | 688 ms | 674 ms |
| **DbnBlock WordTransformShuffleZstd** | **16.0 ms** | **5.87 ms** |
| DbnBlock Smallest | 20.0 ms | 9.91 ms |
| DbnBlock ZstdOnly | 24.5 ms | 7.45 ms |

| Sent as stored | Bytes | Of zstd 3 | Client decode | Delivered at 100 Mb/s | Delivered at 1 Gb/s | Server's read |
|---|--:|--:|--:|--:|--:|--:|
| DbnBlock stored | 141 KB | 60.8% | 1.76 ms | 13.0 ms | 2.88 ms | 5.54 ms |
| zstd day files stored | 231 KB | 100.1% | 1.44 ms | 19.9 ms | 3.29 ms | 0.686 ms |

A month of one symbol measured as a day did: the cache's 1-second contracts hold one or two days each a month, so its 1,000 responses held 1.54 MB of records each on average, 143 KB as blocks, 60.8% of zstd 3, encoded in 3.25 ms against zstd 3's 5.38 ms; stored, the blocks delivered in 13.1 ms at 100 Mb/s and the day files in 20.2 ms.

### 1-minute futures: GLBX bbo-1m

The cache held only 85 symbol-days of it, so fewer responses were sampled: 85 for an hour and for a day, and 9 for a month, of 2 to 24 days each. The sizes hold; the samples are too few to rely on its times. Each row is one response's mean; the stored ways send an hour's whole day, of which the client drops 95.0% of the records, where the filtered ways send 1.17 KB as blocks or 1.81 KB as zstd 3.

| Shape | Records | zstd 3 | DbnBlock | Of zstd 3 | DbnBlock stored | zstd day files stored |
|---|--:|--:|--:|--:|--:|--:|
| One symbol, one hour | 4.39 KB | 1.81 KB | 1.17 KB | 64.5% | 19.0 KB | 32.7 KB |
| One symbol, one day | 87.5 KB | 32.6 KB | 19.0 KB | 58.2% | 19.0 KB | 32.7 KB |
| One symbol, a month | 826 KB | 301 KB | 179 KB | 59.6% | 179 KB | 309 KB |

### What the tables show

- **Blocks take 58% to 61% of zstd 3's bytes for one symbol,** 1-minute or 1-second, a day or a month, fewer than zstd 19 in a fraction of its time. An hour of 1-minute data, at most 60 records, leaves less to save: 64.5% to 70.3%.
- **Grouping by instrument is what does it.** A chain's stream already compresses better than one symbol's, 6.7 times against 5.2, as zstd finds the many contracts quoting the same minute, so blocks take 76% of it there. Only zstd 19 is smaller on chains, at about 180 times zstd 3's encode time.
- **Encoding 2 alone encodes in 51% to 70% of zstd 3's time,** and in 42% to 54% of `Smallest`'s, for the same bytes within 0.2%: `Smallest` kept plain zstd for 9.7% of the blocks of an hour of 1-minute data, a few records each, and 3% of 1-second slices. Decode is within a tenth of zstd 3's for months, chains and 1-second data; a 1-minute day decodes half again as long, and an hour twice, a few microseconds a response, as its few records leave a block's fixed cost showing.
- **So blocks encoded for the response deliver sooner than zstd 3 for every shape, at both link speeds.** Plain zstd in blocks, `ZstdOnly`, is no smaller than a stream: the difference is the word transforms', not the cutting into blocks.
- **Sent as stored, blocks are the same bytes as blocks encoded for the response, with no encode:** where a response is whole stored units, they delivered soonest of every way at both speeds, a 1-minute day in 0.342 ms at 100 Mb/s against 0.512 ms encoded and 0.880 ms for zstd 3, a chain in 33.5 ms against 40.3 and 53.1.
- **Stored day files are zstd 3 already,** so they send about zstd 3's bytes with no encode, 0.1% to 2.6% more for one symbol, the DBN header each carries, and 31% more for a chain, whose every contract is a file of its own with its own header and frame. Where a response is whole days, they deliver later than stored blocks at both speeds, and sooner than zstd 3 encoded for the response, but for a chain at 100 Mb/s, where their extra bytes cost more than the encode they save: 54.4 ms against 53.1.
- **An hour of a schema stored a day to a unit sends the whole day** when sent as stored: for 1-minute options 4.4 times zstd 3's bytes as blocks and 7.6 times as day files, of which the client drops 88% of the records; for futures 10.5 and 18.1 times. Filtering on the server, a decode of the day, the cut and an encode of the hour, took 0.068 ms for blocks and 0.081 ms for a day file, and sent the hour's own size. At 100 Mb/s it delivered sooner than sending the day, for options and futures alike; at 1 Gb/s sending the day was about as fast, within 10% either way for options, and 12% to 26% faster for futures, on their few samples. A 1-second hour needs no filter: its 15-minute blocks hold the hour alone, where its day file sends the whole day.
- **The server's read of what is stored,** measured apart and mostly from the operating system's file cache, is the one cost the stored ways keep. It was below the encode it replaces for one symbol's 1-minute day or month, 0.080 ms of blocks against 0.174 ms to encode a day, and above it for an hour, 0.061 ms against 0.025 ms, and above it for a chain, 8.98 ms of blocks or 9.10 ms of day files against 7.26 ms to encode the contracts, which are one small read each. A 1-second day read from DbnPack took 5.54 ms, from its day file 0.686 ms.
- **Every stored response was priced without decoding,** from the DbnPack index's record counts or from the size a day file's zstd frame states, and each price matched the records the client decoded.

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
- **Windows inside a stored unit.** Sent as stored, a block or a day file carries its whole slice or day; a window inside it is cut by the client, or by the server decoding and encoding again.
- **Exactness.** A block decodes to the exact DBN bytes it was written from, so a client keeps using its DBN reader.
- **Versioning.** A block starts with a byte naming its encoding, so a new encoding takes a new value, which an older client refuses rather than misreads.

Not measured: which zstd level Databento uses, real network effects (TCP, latency, HTTP), schemas other than bbo and cbbo, and the per-response metadata.

## Where it fits

**Storing and serving historical data:** one symbol over an hour, days or months, or every contract of a chain for a day. There blocks take 58% to 61% of zstd 3's bytes for one symbol and 76% for a chain, and encode in less of its time; a store of blocks pays the encode once and serves whole days, or 15-minute slices of 1-second data, with a read. Day files serve the same whole days at about zstd 3's size for one symbol, and 31% above it for a chain, a file per contract.

**Not live streaming:** a block needs its whole slice before it is written, and must be decoded whole before any record of it is read. The 15-minute slices of 1-second data shorten the wait, not remove it.

To measure it again, run the benchmark app's `transport` step on a real cache, as its [README](../benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md) shows.
