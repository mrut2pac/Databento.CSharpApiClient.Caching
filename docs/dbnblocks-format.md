# The DbnBlocks format

A DbnBlocks file (`.dbnblk`) holds many symbol-days of [DBN](https://databento.com/docs/standards-and-conventions/databento-binary-encoding), Databento's binary encoding, each as a block of its own, with an index that finds a block by `(symbol, day)` in one positional read. The cache writes one per dataset, schema, group and month, as it does a Parquet archive file; the format itself knows nothing of the cache, and holds any symbol-days of one month.

Each block is the DBN of one symbol-day, shuffled and delta-encoded before zstd, so a schema's regular fields cost almost nothing while every block still decodes on its own and gives back the exact DBN bytes. On real data a month in one DbnBlocks file took 67.7% of the size of the same days as separate `.dbn.zst` day files, and about the size of the same month as a Parquet archive file (105%); see [#44](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/44) for the measurements.

## File layout

```
magic                "DBNBLK01", 8 bytes
blocks               one per symbol-day, one after another, in the file's block order
index                where each block sits
trailer              index offset, index length, magic
```

Every integer is little-endian. Strings are UTF-8.

### Trailer

The last 20 bytes of the file:

| Bytes | Field | Type |
|--:|---|---|
| 8 | offset of the index from the start of the file | i64 |
| 4 | length of the index | i32 |
| 8 | `"DBNBLK01"` | |

The index ends where the trailer starts: `index offset + index length = file length − 20`. A reader checks both copies of the magic and this sum before trusting the index.

### Index

| Field | Type |
|---|---|
| metadata length | i32 |
| metadata | that many bytes, UTF-8: what the file is, in its writer's words |
| block order | u8: 1 day then symbol, 2 symbol then day |
| symbol count | i32 |
| for each symbol, in ordinal order: | |
| &nbsp;&nbsp;symbol length | u16 |
| &nbsp;&nbsp;symbol | that many bytes, UTF-8 |
| &nbsp;&nbsp;day count | i32 |
| &nbsp;&nbsp;for each day, in order: | |
| &nbsp;&nbsp;&nbsp;&nbsp;day of the month | u8, 1 to 31 |
| &nbsp;&nbsp;&nbsp;&nbsp;block offset | i64, from the start of the file |
| &nbsp;&nbsp;&nbsp;&nbsp;block length | i32 |
| &nbsp;&nbsp;&nbsp;&nbsp;record count | i32 |

A symbol-day is listed once. The block order decides only which blocks sit next to each other on disk; a reader finds a block through the index whatever the order. Day then symbol suits reading every contract of a day, symbol then day reading one contract over consecutive days, since the operating system then reads the next day ahead.

The cache puts the file's identity in the metadata as JSON: dataset, schema, group, month, day cutoff, build time, and `"format": "dbnblocks"`. A file copied or renamed still says what it holds.

### Block

A block's first byte names its encoding:

| Byte | Encoding | Written when |
|--:|---|---|
| 0 | zstd-compressed DBN, as a `.dbn.zst` day file holds it | the day's records are not all of one size, a whole number of 8-byte words |
| 1 | shuffle + delta, then zstd | the day's records are all of one size, as a schema's are |

The rest of the block is one zstd frame. A day with no records is a DBN header alone, and is still encoding 1.

## Encoding 1: shuffle + delta

The DBN of a symbol-day is a header ("DBN", a version byte, the metadata's length as u32, the metadata) followed by its records. A record's first byte is its length in 4-byte units; within a schema every record has the same length, 80 bytes for bbo-1m and cbbo-1m.

Writing a block:

1. **Keep the header as it is.**
2. **Replace each record by its difference from the previous one,** 8 bytes at a time, as unsigned 64-bit integers that wrap around. The first record stays as it is.
3. **Shuffle the records byte by byte:** byte *j* of record *i* goes to position `j × count + i` after the header, so all records' byte 0 come first, then all their byte 1, and so on.
4. **Compress the header and the shuffled records with zstd** (the cache uses level 3), into one frame after the encoding byte.

Reading a block runs the steps backwards: decompress; take the record length from the first byte after the header, which is the first record's length byte in both layouts, and the count from the bytes left; unshuffle; add each record to the one before it, from the second on, 8 bytes at a time; and parse the result as ordinary DBN. The decoded bytes are exactly the DBN the block was written from; the cache writes a symbol-day's DBN as it writes the day's day file.

Why it compresses: within a symbol-day most fields are constant (record type, publisher, instrument id, reserved bytes) or step evenly (timestamps of 1-minute records), and prices move a few ticks. Their differences are zeros, a repeated step or small numbers, whose high bytes are `00`, or `ff` after a fall. Shuffled, those bytes become runs as long as the day, which zstd stores in a few bytes. DBN puts its fields on 8-byte boundaries, so prices and timestamps line up with the 8-byte words; two smaller fields sharing a word can pass a borrow between them, which costs a little compression and nothing in exactness. A jump or a skipped minute makes one record's difference large and touches only a few bytes of a few planes.

## A worked example

Four records of two 8-byte fields, `ts_event` and `bid_px`, one minute apart from 2025-03-06 14:31 UTC, the bid going 5.10, 5.10, 5.15, 5.10 (DBN prices are integers in units of 1e-9).

Raw records, little-endian, `ts_event | bid_px`:

```
5.10 14:31  00 68 d3 ce 2a 3d 2a 18 | 00 d3 fb 2f 01 00 00 00
5.10 14:32  00 c0 1a c7 38 3d 2a 18 | 00 d3 fb 2f 01 00 00 00
5.15 14:33  00 18 62 bf 46 3d 2a 18 | 80 c3 f6 32 01 00 00 00
5.10 14:34  00 70 a9 b7 54 3d 2a 18 | 00 d3 fb 2f 01 00 00 00
```

After the delta, each record minus the one before it:

```
record 0    00 68 d3 ce 2a 3d 2a 18 | 00 d3 fb 2f 01 00 00 00
minus 0     00 58 47 f8 0d 00 00 00 | 00 00 00 00 00 00 00 00   one minute, an unchanged bid
minus 1     00 58 47 f8 0d 00 00 00 | 80 f0 fa 02 00 00 00 00   one minute, +0.05
minus 2     00 58 47 f8 0d 00 00 00 | 80 0f 05 fd ff ff ff ff   one minute, -0.05, wrapped
```

After the shuffle, plane *j* holding byte *j* of every record:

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

After the first record, all eight `ts_event` planes are a run of one byte: `00` in the high bytes, and the one-minute step, `58 47 f8 0d`, in the low ones. The `bid_px` planes hold the two moves and are mostly `00`: a bid that does not move at all is a run in every plane. A real day has 390 to 1,380 records, so each plane is that long, and a run compresses to a few bytes.

## Reading and writing

- A writer writes the blocks in the order the index names, and refuses a symbol-day out of that order or twice, so a file never claims an order it does not have.
- A reader keeps the index in memory, about 24 bytes a symbol-day, and reads a block with one positional read, so concurrent reads share one handle and take no lock.
- The cache writes a file under a temporary name, reads it back against its sources, and publishes it by a rename, so a reader never sees half a file. A file is never changed once written: the cache rebuilds it whole, with the new days in their place.
- The format is versioned by its magic: a change to the layout or a new encoding that a reader of this version would misread takes a new magic, `DBNBLK02`.
