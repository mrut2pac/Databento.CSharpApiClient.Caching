# The DbnBlock and DbnPack formats

Two file formats for [DBN](https://databento.com/docs/standards-and-conventions/databento-binary-encoding), Databento's binary encoding, built on one unit, the block:

| File | Extension | Holds | Layout |
|---|---|---|---|
| DbnBlock | `.dbnblock` | one symbol's records over one time slice, such as a day | one [block](#block): an encoding byte, then a zstd frame |
| DbnPack | `.dbnpack` | many blocks | a magic, blocks, an [index](#dbnpack-index) and a [trailer](#dbnpack-trailer) |
| DbnPack | `.dbnday` | one symbol-day of an order-book schema, as the cache's day file | as `.dbnpack`, of one symbol-day ([order-book day files](#order-book-day-files)) |

A block holds DBN bytes of one symbol over one time slice, transformed word by word and shuffled before zstd, so a schema's regular fields cost almost nothing, while it still decodes on its own and gives back the exact bytes. A `.dbnblock` file is a block and nothing else: its symbol and slice are in its name, as a `.dbn.zst` day file's symbol and day are, and it is read with one open and one read. A `.dbnpack` file pays for an index once, to hold many blocks and find any of them by its symbol and slice with one positional read; the cache writes one per dataset, schema, group and month, as it does a Parquet archive file. The formats know nothing of the cache.

On three months of real OPRA and CME data, 195,834 symbol-days, `.dbnblock` files of encoding 1 took 65.6% of the size of the same days as `.dbn.zst` day files, and month `DBNPK01` `.dbnpack` files of encoding 1, as 1.8 and 1.9 write them, 66.0% (50.5% on disk, where a pack wastes no cluster per day); a Parquet archive of the same months took 76.1% (58.3% on disk). See [#44](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/44) for the measurements, [#71](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/71) for [encoding 2](#encoding-2-per-word-transform--shuffle)'s, and [DbnBlock as a transport](transport.md) for what blocks would gain as a transport for historical data, and how each form reads part of a day.

## DbnBlock file layout

```
block                the encoding byte, then one zstd frame
```

That is the whole file. Its name says its symbol and slice; the block says how to decode it.

## DbnPack file layout

```
magic                "DBNPK02", 7 bytes
blocks               for each symbol-day, in the file's block order: its header block, then a block per slice with records
index                where each block sits
trailer              index offset, index length, magic
```

Every integer is little-endian. Strings are UTF-8. The two digits of the magic are the format's version. The cache writes version 2 and reads versions 1 and 2; a reader refuses a magic it does not know, or a file whose two magics differ, rather than misreading it.

A version 2 file keeps each symbol-day as blocks one after another: the day's DBN header (`DBN`, the version byte, the metadata's length and the metadata) as a block of its own, then the day's records cut into slices of time, a block for each slice that has records. Put one after another, the decoded blocks are the day's exact DBN. So a day's slices decode in parallel, and a read of part of a day decodes the header and the slices it covers, never the rest.

A version 1 file (`DBNPK01`, 1.8 and 1.9) keeps each symbol-day whole in one block of [encoding 0 or 1](#block).

### DbnPack trailer

The last 19 bytes of the file:

| Bytes | Field | Type |
|--:|---|---|
| 8 | offset of the index from the start of the file | i64 |
| 4 | length of the index | i32 |
| 7 | the magic, `"DBNPK02"` | |

The index ends where the trailer starts: `index offset + index length = file length − 19`. A reader checks both copies of the magic and this sum before trusting the index.

### DbnPack index

| Field | Type |
|---|---|
| metadata length | i32 |
| metadata | that many bytes, UTF-8: what the file is, in its writer's words |
| block order | u8: 1 day then symbol, 2 symbol then day |
| slice length | u8: 1 a day, 2 an hour, 3 thirty minutes, 4 fifteen minutes |
| symbol count | i32 |
| for each symbol, in ordinal order: | |
| &nbsp;&nbsp;symbol length | u16 |
| &nbsp;&nbsp;symbol | that many bytes, UTF-8 |
| &nbsp;&nbsp;block count | i32 |
| &nbsp;&nbsp;for each block, by day, then the header block and the slices in order: | 10 bytes |
| &nbsp;&nbsp;&nbsp;&nbsp;day and slice | u16: day of the month in bits 0-4 (1 to 31), slice number in bits 5-11, bit 12 set when the slice [holds an earlier record](#out-of-order-records), bits 13-15 zero |
| &nbsp;&nbsp;&nbsp;&nbsp;block length | u32 |
| &nbsp;&nbsp;&nbsp;&nbsp;record count | u32 |

Slices are numbered from 00:00 UTC, as the cache's days are UTC days, and a slice length divides a day evenly. The header block takes slice number 127, past every slice, and holds no records; each day of a symbol starts with it, and its slices follow in rising order, each with at least one record. Only a slice with records gets a block.

The index holds no offsets: a file's blocks fill it from the magic up to the index, a symbol-day's blocks one after another, the symbol-days in the file's block order. A reader sorts the symbol-days by that order and adds up the lengths as it loads the index, and checks that the last block ends where the index starts. The block order decides only which days sit next to each other on disk. Day then symbol suits reading every contract of a day, symbol then day reading one contract over consecutive days, since the operating system then reads the next day ahead. A symbol-day is listed once.

The cache puts the file's identity in the metadata as JSON: dataset, schema, group, month, day cutoff, build time, and `"format": "dbnpack"`. A file copied or renamed still says what it holds.

An order-book day file's metadata is JSON too: `"kind": "day_file"`, the dataset, schema, symbol and date. A reader refuses a day file of another schema, or one that holds other than the one symbol-day of the date its metadata names.

A version 1 index has no slice length, and lists for each symbol its days: day of the month (u8), block offset (i64, from the start of the file), block length (i32) and record count (i32).

### Slices

The cache cuts the 1-second schemas (cbbo-1s, bbo-1s, ohlcv-1s) and the order book schemas (mbo, mbp-1, mbp-10), which its archive code handles though the cached client does not serve them, into 15-minute slices, 96 a day, and keeps every other schema's day in one slice. A record goes into the slice of its filter time, the time the cache trims a range by: `ts_recv`, or `ts_event` for a schema without it.

#### Out-of-order records

A record whose time falls in an earlier slice than the record before it stays in that record's slice, so a day's header and slices always concatenate to its exact DBN. Bit 12 of the slice's entry says it holds such a record. A read of a range then also reads every slice after the range with that bit set, since a record of the range may sit there. A record with a time before the day goes to slice 0, which then has the bit set; one after the day's end goes to the last slice.

A range read returns the records of the slices it read, and the caller keeps those stamped inside the range. The quote in force at the start of a range, written before it, is not among them unless its slice was read.

### Order-book day files

The cache keeps an `mbo`, `mbp-1` or `mbp-10` day file as a `DBNPK02` file of one symbol-day, `.dbnday`, in the day folder where a `.dbn.zst` day file of another schema goes. It holds the day's header block and its 15-minute slices, the blocks compaction encodes for the day at its default settings: the same slicing, [out-of-order records](#out-of-order-records) included, encoding 2 at zstd level 3. A writer takes the day's records as a stream: it writes each slice's block, once a record of a later slice arrives, into a scratch file beside the file being written, and once the records end it writes the magic, the header block, which names every instrument id of the day and so can only be encoded then, the slices copied from the scratch file, the index and the trailer. The file is written under a temporary name and renamed into place. Memory holds about one slice's records whatever the day's size. A range read reads the header block and the slices the range covers, as a month file's does; a read of the whole day can take one slice's block at a time.

## Block

A block, alone in a `.dbnblock` file or one of many in a `.dbnpack` file, starts with a byte naming its encoding:

| Byte | Encoding | Holds | Written |
|--:|---|---|---|
| 0 | zstd as it is | any bytes: a day file's DBN, a day's header, or records not all of one size | a version 2 file's header blocks, slices of records of more than one size, and the slices of statistics, whose symbol-days mostly hold a record or a few, or of any schema the compactor's options set to plain zstd, or where it comes out smaller under `Smallest` |
| 1 | delta + shuffle, then zstd | a whole DBN, its records all of one size | version 1 files only; still read |
| 2 | per-word transform + shuffle, then zstd | records alone, all of one size | a version 2 file's slices of every schema but statistics, unless the compactor's options say otherwise |

Then comes one zstd frame, after encoding 2's record size and transforms. A reader refuses an encoding it does not know rather than misreading it.

## Encoding 2: per-word transform + shuffle

```
encoding             2
record size          u8, in 4-byte units, as a DBN record's first byte gives it: a whole number of 8-byte words, at most 1,016 bytes
transforms           2 bits for each 8-byte word of a record, word 0 in the low bits of the first byte: 0 none, 1 delta, 2 zigzag delta;
                     (words + 3) / 4 bytes, the bits past the last word zero
frame                zstd of the records, transformed and shuffled
```

Writing a block:

1. **Transform each 8-byte word of each record,** as unsigned 64-bit integers that wrap around, each word as its transform says:
   - **none:** the word as it is;
   - **delta:** the word minus the same word of the record before (0 for the first record);
   - **zigzag delta:** that difference read as signed and zigzagged, `(d << 1) ^ (d >> 63)`, so -1 is 1, 1 is 2 and -2 is 3.
2. **Shuffle the records byte by byte:** byte *j* of record *i* goes to position `j × count + i`.
3. **Compress the result with zstd**, at level 3 unless the compactor's `DbnBlockCompressionLevel` names another (see [compaction.md](compaction.md)); a frame decodes the same whatever level wrote it.

Reading runs the steps backwards: decompress; take the count from the bytes and the record size; unshuffle; undo each word's transform, adding each delta to the word before, from the first record on; the result is the exact records.

The transforms suit the words: delta on timestamps, which only move forward; zigzag delta on prices, whose falls then store a small value instead of filling the high byte planes with `0xff`; none on sizes, flags and ids, whose repeats delta would turn into noise. The block names its own transforms, so blocks of one schema written with different tables, or copied from one file into another, still decode.

The cache's tables:

| Schema | Transforms of the record's 8-byte words, from word 0 |
|---|---|
| cbbo-1s, cbbo-1m (80 bytes) | 0 header: none · 1 `ts_event`: delta · 2 `price`: zigzag · 3 size, action, side, flags, depth: none · 4 `ts_recv`: delta · 5 `ts_in_delta`, `sequence`: none · 6 `bid_px`: zigzag · 7 `ask_px`: zigzag · 8 sizes: none · 9 publishers: none |
| bbo-1s, bbo-1m (80 bytes) | as CBBO's, but 5 `sequence`: delta |
| tcbbo (80 bytes) | as CBBO's, but 0 header: delta · 9 publishers: delta |
| trades (48 bytes) | 0 header: delta · 1 `ts_event`: zigzag · 2 `price`: zigzag · 3 size, action, side, flags, depth: delta · 4 `ts_recv`: delta · 5 `ts_in_delta`, `sequence`: delta |
| ohlcv-1s, -1m, -1h, -1d, -eod (56 bytes) | 0 header: delta · 1 `ts_event`: delta · 2-5 `open`, `high`, `low`, `close`: zigzag · 6 `volume`: none |
| statistics (80 bytes) | none on every word: a symbol-day holds a record or a few, which no difference shrinks |
| mbo (56 bytes) | 0 header: delta · 1 `ts_event`: zigzag · 2 `order_id`: zigzag · 3 `price`: zigzag · 4 size, flags, channel, action, side: none · 5 `ts_recv`: zigzag · 6 `ts_in_delta`, `sequence`: delta |
| mbp-1 (80 bytes) | 0 header: delta · 1 `ts_event`: zigzag · 2 `price`: zigzag · 3 size, action, side, flags, depth: none · 4 `ts_recv`: zigzag · 5 `ts_in_delta`, `sequence`: delta · 6 `bid_px_00`: zigzag · 7 `ask_px_00`: zigzag · 8 sizes: zigzag · 9 counts: none |
| mbp-10 (368 bytes) | words 0-9 as mbp-1's, then each of levels 1 to 9: prices zigzag, sizes none, counts none |
| tbbo (80 bytes) | 0 header: delta · 1 `ts_event`: delta · 2 `price`: zigzag · 3 size, action, side, flags, depth: none · 4 `ts_recv`: delta · 5 `ts_in_delta`, `sequence`: delta · 6 `bid_px_00`: zigzag · 7 `ask_px_00`: zigzag · 8 sizes: none · 9 counts: none |
| imbalance (112 bytes) | 0 header: delta · 1 `ts_event`: delta · 2 `ts_recv`: delta · 3 `ref_price`: zigzag · 4 `auction_time`: none · 5 `cont_book_clr_price`: zigzag · 6 `auct_interest_clr_price`: zigzag · 7-13 the other prices, the quantities and the codes: none |
| status (40 bytes) | 0 header: zigzag · 1 `ts_event`: none · 2 `ts_recv`: none · 3 action, reason, trading event, `is_trading`, `is_quoting`: none · 4 `is_short_sell_restricted`: zigzag |
| any other schema | zigzag delta on every word |

Each table was picked word by word, the transform whose word compressed smallest on its own, on real days ([#83](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/83)): a month of one group for bbo-1m, trades, tcbbo, statistics and ohlcv-1s; the same run on cbbo-1m picked the CBBO table below again. As a share of the same symbol-days' records compressed with zstd as they are, at level 3, in whole-day blocks:

| Schema | None on every word | Delta on every word (encoding 1) | Zigzag delta on every word | The schema's table |
|---|--:|--:|--:|--:|
| cbbo-1m | 77.2 % | 66.5 % | 63.4 % | **59.5 %** |
| bbo-1m | 70.3 % | 66.2 % | 63.3 % | **58.0 %** |
| tcbbo | 85.9 % | 80.8 % | 72.7 % | **69.4 %** |
| trades | 67.0 % | 60.4 % | 56.2 % | **55.8 %** |
| ohlcv-1s | 92.6 % | 100.8 % | 71.2 % | **68.6 %** |
| statistics | 108.9 % | 108.9 % | 116.3 % | **108.9 %** |

In encoding 2 a statistics symbol-day's block takes more than its records compressed as they are, by the few bytes of the block's own head: a record or a few leave nothing to shuffle. Keeping the smaller of the two kept plain zstd for most statistics, definition and status blocks on the measured days, and never for a block of a few hundred records or more. So the writer writes statistics and status in plain zstd and every other schema in encoding 2, unless the compactor's options say otherwise ([compaction.md](compaction.md)). A status symbol-day is as small: on the measured day, the 13,313 XNAS.ITCH symbols held 6 records each at the median and 16 at most, under 1 KB, where the two encodings differ by a few bytes. Its table below was measured on the whole venue's day in one block, which the cache never writes. Choosing each block's own table word by word, or a table sampled from a tenth of the blocks, came within 0.1 % of the fixed tables, never below them.

### The schemas the client added in 2.10.0

They were measured the same way on one bought day of each, one instrument a day as the cache would keep it: XLU for mbo, mbp-1 and mbp-10 and QQQ for tbbo and imbalance on XNAS.ITCH, an SPXW option for cmbp-1, every SPXW option for definition and every XNAS.ITCH symbol for status. The archive code has the tables of mbo, mbp-1, mbp-10, tbbo, imbalance and status, the cache's tables above, though the cached client does not offer mbo, mbp-1 and mbp-10 ([#94](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/94)); the cache leaves cmbp-1 and definition out ([#168](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/168)), so their rows are measurements only. A block names its own transforms, so adding a table later changes no format.

| Schema | Transforms, from word 0 (N none, D delta, Z zigzag delta) | Zigzag on every word | The table |
|---|---|--:|--:|
| mbo (56 bytes) | D Z Z Z N Z D | 78.9 % | **71.8 %** |
| mbp-1 (80 bytes) | D Z Z N Z D Z Z Z N | 72.8 % | **65.8 %** |
| mbp-10 (368 bytes) | D Z Z N Z D, then level 0 Z Z Z N, then each of levels 1 to 9 Z Z N N | 80.7 % | **72.5 %** |
| tbbo (80 bytes) | D D Z N D D Z Z N N | 84.9 % | **73.8 %** |
| cmbp-1 (80 bytes) | N Z Z N Z N Z Z N Z | 86.4 % | **82.2 %** |
| imbalance (112 bytes) | D D D Z N Z Z N N N N N N N, from 528 records only | 68.0 % | **66.4 %** |
| status (40 bytes) | Z N N N Z | 103.7 % | **98.7 %** |
| definition (360 bytes) | none on every word: one record an instrument-day | 107.9 % | **107.8 %** |

The CBBO table was measured on every restored real day, 2,905 cbbo-1s and 195,667 cbbo-1m ([#71](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/71)). As a share of the days' `.dbn.zst` size, at level 3:

| Encoding | 1s, 15-minute slices | 1s, whole day | 1m |
|---|--:|--:|--:|
| delta, then shuffle (encoding 1) | 71.3 % | 69.2 % | 65.6 % |
| zigzag delta on every word, then shuffle | 66.1 % | 59.1 % | 61.9 % |
| the CBBO table, then shuffle (encoding 2) | **60.6 %** | **51.7 %** | **58.2 %** |

Encode and decode took the same time as encoding 1's within noise.

## Encoding 1: delta + shuffle

The DBN of a version 1 block is a header ("DBN", a version byte, the metadata's length as u32, the metadata) followed by its records. A record's first byte is its length in 4-byte units; within a schema every record has the same length, 80 bytes for bbo-1m and cbbo-1m.

Writing a block:

1. **Keep the header as it is.**
2. **Replace each record by its difference from the previous one,** 8 bytes at a time, as unsigned 64-bit integers that wrap around. The first record stays as it is.
3. **Shuffle the records byte by byte:** byte *j* of record *i* goes to position `j × count + i` after the header, so all records' byte 0 come first, then all their byte 1, and so on.
4. **Compress the header and the shuffled records with zstd** (the cache used level 3), into one frame after the encoding byte.

Reading a block runs the steps backwards: decompress; take the record length from the first byte after the header, which is the first record's length byte in both layouts, and the count from the bytes left; unshuffle; add each record to the one before it, from the second on, 8 bytes at a time; and parse the result as ordinary DBN. The decoded bytes are exactly the DBN the block was written from. A slice with no records is a DBN header alone, and is still encoding 1.

Why it compresses: within one symbol's slice most fields are constant (record type, publisher, instrument id, reserved bytes) or step evenly (timestamps of 1-minute records), and prices move a few ticks. Their differences are zeros, a repeated step or small numbers, whose high bytes are `00`, or `ff` after a fall. Shuffled, those bytes become runs as long as the slice, which zstd stores in a few bytes. DBN puts its fields on 8-byte boundaries, so prices and timestamps line up with the 8-byte words; two smaller fields sharing a word can pass a borrow between them, which costs a little compression and nothing in exactness. A jump or a skipped minute makes one record's difference large and touches only a few bytes of a few planes.

## A worked example

Four records of two 8-byte fields, `ts_event` and `bid_px`, one minute apart from 2025-03-06 14:31 UTC, the bid going 5.10, 5.10, 5.15, 5.10 (DBN prices are integers in units of 1e-9). A real record starts with its length byte and has more fields; these two stand in for a whole record. They are written first in encoding 2, as the cache writes a slice today, then in encoding 1, as 1.8 and 1.9 wrote a day.

Raw records, little-endian, `ts_event | bid_px`:

```
5.10 14:31  00 68 d3 ce 2a 3d 2a 18 | 00 d3 fb 2f 01 00 00 00
5.10 14:32  00 c0 1a c7 38 3d 2a 18 | 00 d3 fb 2f 01 00 00 00
5.15 14:33  00 18 62 bf 46 3d 2a 18 | 80 c3 f6 32 01 00 00 00
5.10 14:34  00 70 a9 b7 54 3d 2a 18 | 00 d3 fb 2f 01 00 00 00
```

### In encoding 2

The cache's tables give these two words their usual transforms: delta on `ts_event`, a timestamp, and zigzag delta on `bid_px`, a price. The block starts `02 04 09`: encoding 2, a record of 4 units of 4 bytes (a real record's length byte gives this), and the transforms byte, word 0's delta (binary `01`) in its low two bits and word 1's zigzag delta (binary `10`) in the next two.

**The per-word transform.** Each word is replaced by its difference from the same word of the record before, the first record's from 0. `ts_event` keeps that difference as it is. `bid_px` zigzags it: a difference *d* of 0 or more is stored as 2*d*, and a negative one as -2*d* - 1, so 0, -1, 1, -2, 2 become 0, 1, 2, 3, 4 and a fall costs the same bytes as a rise of the same size:

```
record 0    00 68 d3 ce 2a 3d 2a 18 | 00 a6 f7 5f 02 00 00 00   the time; 5.10 from 0, zigzagged to 10,200,000,000
minus 0     00 58 47 f8 0d 00 00 00 | 00 00 00 00 00 00 00 00   one minute; an unchanged bid
minus 1     00 58 47 f8 0d 00 00 00 | 00 e1 f5 05 00 00 00 00   one minute; +0.05, +50,000,000 zigzagged to 100,000,000
minus 2     00 58 47 f8 0d 00 00 00 | ff e0 f5 05 00 00 00 00   one minute; -0.05, -50,000,000 zigzagged to 99,999,999
```

**The shuffle.** Plane *j* holds byte *j* of every record, so `ts byte j` is plane *j* and `px byte j` plane 8 + *j*:

```
ts byte 0   00 00 00 00        px byte 0   00 00 00 ff
ts byte 1   68 58 58 58        px byte 1   a6 00 e1 e0
ts byte 2   d3 47 47 47        px byte 2   f7 00 f5 f5
ts byte 3   ce f8 f8 f8        px byte 3   5f 00 05 05
ts byte 4   2a 0d 0d 0d        px byte 4   02 00 00 00
ts byte 5   3d 00 00 00        px byte 5   00 00 00 00
ts byte 6   2a 00 00 00        px byte 6   00 00 00 00
ts byte 7   18 00 00 00        px byte 7   00 00 00 00
```

After the first record, all eight `ts_event` planes are a run of one byte: `00` in the high bytes, and the one-minute step, `58 47 f8 0d`, in the low ones. The `bid_px` moves fill only bytes 0 to 3, the rise and the fall alike, and bytes 4 to 7 are `00` after the first record. A real day has 390 to 1,380 records, so each plane is that long, and a run compresses to a few bytes. Reading undoes it: unshuffle, unzigzag each `bid_px` value (`(v >> 1) ^ (0 - (v & 1))`, unsigned 64-bit, wrapping), and add each difference to the word before, from the first record on.

### In encoding 1

Encoding 1 takes every word's plain difference from the record before:

```
record 0    00 68 d3 ce 2a 3d 2a 18 | 00 d3 fb 2f 01 00 00 00
minus 0     00 58 47 f8 0d 00 00 00 | 00 00 00 00 00 00 00 00   one minute, an unchanged bid
minus 1     00 58 47 f8 0d 00 00 00 | 80 f0 fa 02 00 00 00 00   one minute, +0.05
minus 2     00 58 47 f8 0d 00 00 00 | 80 0f 05 fd ff ff ff ff   one minute, -0.05, wrapped
```

Shuffled:

```
ts byte 0   00 00 00 00        px byte 0   00 00 80 80
ts byte 1   68 58 58 58        px byte 1   d3 00 f0 0f
ts byte 2   d3 47 47 47        px byte 2   fb 00 fa 05
ts byte 3   ce f8 f8 f8        px byte 3   2f 00 02 fd
ts byte 4   2a 0d 0d 0d        px byte 4   01 00 00 ff
ts byte 5   3d 00 00 00        px byte 5   00 00 00 ff
ts byte 6   2a 00 00 00        px byte 6   00 00 00 ff
ts byte 7   18 00 00 00        px byte 7   00 00 00 ff
```

The `ts_event` planes are the same as in encoding 2. The fall wraps around to `ff` in all of `bid_px`'s high bytes, so a bid that moves both ways breaks the runs of `00` in planes 4 to 7, where encoding 2's zigzag keeps them. This is why encoding 2 takes cbbo-1m days to 58.2 % of their `.dbn.zst` size where encoding 1 took 65.6 %; the CBBO table also leaves sizes, flags and ids untransformed, since their repeats are runs already.

## Reading and writing

- A writer writes the blocks in the order the index names, and refuses a symbol-day out of that order or twice, or a slice out of order, past the day's last or of no records, so a file never claims an order it does not have.
- A reader keeps the index in memory, about 40 bytes a symbol-day and 12 a block. A whole-day read is one positional read of the day's blocks, whose slices are then decoded and parsed in parallel, at most `MaxSliceDecodesPerRead` at once (4 by default, or the processor count when there are fewer); a range read reads the header block and the slices it covers, one positional read for each run of them next to one another. Concurrent reads share one handle and take no lock.
- The cache writes a file under a temporary name, reads it back against its sources, and publishes it by a rename, so a reader never sees half a file. A file is never changed once written: the cache rebuilds it whole, with the new days in their place. The days it keeps are copied as their blocks, with their slice numbers, record counts and flags, when the old file is version 2 of the slice length the schema gets and the day's header block is a DBN header alone of the version the cache writes, in encoding 0, and its slices are in encoding 0 or 2; any other day is decoded and encoded again. So a version 1 file is rewritten as version 2 when its month is compacted again, and one never rewritten stays readable.
- A pack is versioned by its magic: a change to its layout takes a new magic. A block is versioned by its encoding byte: a new encoding takes a new value, which a reader that does not know it refuses rather than misreads.
- The cache writes `.dbnpack` files, and `.dbnday` files for the order-book schemas' day files; `.dbnblock` files are defined here for day files in the block encoding, which the cache does not write yet.
