# The DbnBlock and DbnPack formats

Two file formats for [DBN](https://databento.com/docs/standards-and-conventions/databento-binary-encoding), Databento's binary encoding, built on one unit, the block:

| File | Extension | Holds | Layout |
|---|---|---|---|
| DbnBlock | `.dbnblock` | one symbol's records over one time slice, such as a day | one [block](#block): an encoding byte, then a zstd frame |
| DbnPack | `.dbnpack` | many blocks | a magic, blocks, an [index](#dbnpack-index) and a [trailer](#dbnpack-trailer) |

A block holds the DBN records of one symbol over one time slice, such as a day, delta-encoded and shuffled before zstd, so a schema's regular fields cost almost nothing, while it still decodes on its own and gives back the exact DBN bytes. A `.dbnblock` file is a block and nothing else: its symbol and slice are in its name, as a `.dbn.zst` day file's symbol and day are, and it is read with one open and one read. A `.dbnpack` file pays for an index once, to hold many blocks and find any of them by its symbol and slice with one positional read; the cache writes one per dataset, schema, group and month, as it does a Parquet archive file. The formats know nothing of the cache.

On three months of real OPRA and CME data, 195,834 symbol-days, `.dbnblock` files took 65.6% of the size of the same days as `.dbn.zst` day files, and month `.dbnpack` files 66.0% (50.5% on disk, where a pack wastes no cluster per day); a Parquet archive of the same months took 76.1% (58.3% on disk). See [#44](https://github.com/mrut2pac/Databento.CSharpApiClient.Caching/issues/44) for the measurements, and [DbnBlock as a transport](transport.md) for what blocks would gain as a transport for historical data, and how each form reads part of a day.

## DbnBlock file layout

```
block                the encoding byte, then one zstd frame
```

That is the whole file. Its name says its symbol and slice; the block says how to decode it.

## DbnPack file layout

```
magic                "DBNPK01", 7 bytes
blocks               one per symbol and slice, one after another, in the file's block order
index                where each block sits
trailer              index offset, index length, magic
```

Every integer is little-endian. Strings are UTF-8. The two digits of the magic are the format's version.

### DbnPack trailer

The last 19 bytes of the file:

| Bytes | Field | Type |
|--:|---|---|
| 8 | offset of the index from the start of the file | i64 |
| 4 | length of the index | i32 |
| 7 | `"DBNPK01"` | |

The index ends where the trailer starts: `index offset + index length = file length − 19`. A reader checks both copies of the magic and this sum before trusting the index.

### DbnPack index

In `DBNPK01` every slice is a whole UTC day, so the index finds a block by its symbol and day of the month. A layout with shorter slices would take a new version of the pack.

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

The cache puts the file's identity in the metadata as JSON: dataset, schema, group, month, day cutoff, build time, and `"format": "dbnpack"`. A file copied or renamed still says what it holds.

## Block

A block, alone in a `.dbnblock` file or one of many in a `.dbnpack` file, starts with a byte naming its encoding:

| Byte | Encoding | Written when |
|--:|---|---|
| 0 | zstd-compressed DBN, as a `.dbn.zst` day file holds it | the slice's records are not all of one size, a whole number of 8-byte words |
| 1 | delta + shuffle, then zstd | the slice's records are all of one size, as a schema's are |

The rest of the block is one zstd frame. A slice with no records is a DBN header alone, and is still encoding 1.

## Encoding 1: delta + shuffle

The DBN of a block's slice is a header ("DBN", a version byte, the metadata's length as u32, the metadata) followed by its records. A record's first byte is its length in 4-byte units; within a schema every record has the same length, 80 bytes for bbo-1m and cbbo-1m.

Writing a block:

1. **Keep the header as it is.**
2. **Replace each record by its difference from the previous one,** 8 bytes at a time, as unsigned 64-bit integers that wrap around. The first record stays as it is.
3. **Shuffle the records byte by byte:** byte *j* of record *i* goes to position `j × count + i` after the header, so all records' byte 0 come first, then all their byte 1, and so on.
4. **Compress the header and the shuffled records with zstd** (the cache uses level 3), into one frame after the encoding byte.

Reading a block runs the steps backwards: decompress; take the record length from the first byte after the header, which is the first record's length byte in both layouts, and the count from the bytes left; unshuffle; add each record to the one before it, from the second on, 8 bytes at a time; and parse the result as ordinary DBN. The decoded bytes are exactly the DBN the block was written from; the cache writes a symbol-day's DBN as it writes the day's day file.

Why it compresses: within one symbol's slice most fields are constant (record type, publisher, instrument id, reserved bytes) or step evenly (timestamps of 1-minute records), and prices move a few ticks. Their differences are zeros, a repeated step or small numbers, whose high bytes are `00`, or `ff` after a fall. Shuffled, those bytes become runs as long as the slice, which zstd stores in a few bytes. DBN puts its fields on 8-byte boundaries, so prices and timestamps line up with the 8-byte words; two smaller fields sharing a word can pass a borrow between them, which costs a little compression and nothing in exactness. A jump or a skipped minute makes one record's difference large and touches only a few bytes of a few planes.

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
- A pack is versioned by its magic: a change to its layout takes a new magic, `DBNPK02`. A block is versioned by its encoding byte: a new encoding takes a new value, which a reader that does not know it refuses rather than misreads.
- The cache writes `.dbnpack` files; `.dbnblock` files are defined here for day files in the block encoding, which the cache does not write yet.
