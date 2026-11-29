# Logging

What the package logs, at which level and under which event ids. The [README](../README.md#logging) shows how to pass a logger.

## By level

- **Information:** each download request to Databento (schema, dataset, the symbol or how many, the UTC days and window) and what came back (records, how many of the symbols had any, how long it took); a cached day a bypass replaced, with the cached and the new record counts; settled days served only up to the available end; batch jobs reused, priced, submitted, done and saved; a compaction's start and end, the archive format it recorded (3021), and the temporary files a stopped run left that it deleted; an unpack's start and end; an export's start and end, and an incomplete export a stopped run left that it deleted; each step of a backup and a restore; a compaction, unpack, backup or restore the caller canceled.
- **Debug:** each request served (symbols, range, cache mode); each symbol-day served from its day file or the archive (the file, the record count) or not cached; each save, a day file kept, a day served but not saved (not final, and why), empty days saved or not and why; a cached day a bypass kept, and why; an available end read after a refusal past it, and when it is read again; a wait for another request downloading the same days; each compacted group's files written, verified and published, or nothing to publish; a compaction delete tried again; each unpacked group's day files written and kept.
- **Warning:** a download from Databento that failed (with the exception), a symbology refusal and the request sent again with the listed symbols, or a refusal that cannot be resolved; a failed dataset range read for the available end; a failed condition read for the days about to be saved empty or replaced; a failed symbology lookup for empty days; a day file that cannot be parsed (deleted, or not deleted) or read; a batch job that could not be saved; a compaction refused (a restore in progress, `cache.lock` held, no `metadata.json`), a compaction file left for the next run, an orphan archive file kept, an unreadable day file, suspect days; an unpack refused, archive files an unpack could not delete; an export refused, a file an export left out, an incomplete export kept, and why; a backup or restore refused, left staging files deleted, old backups that cannot be deleted; a day served but not saved, as its records cannot be written as DBN (1031); a client opened with the obsolete JSON transport (1032).
- **Error:** an unreadable archive file (also raised as `ArchiveFileUnreadable`), a compacted group that failed or did not verify, a group that failed to unpack, a compaction, unpack, export, backup or restore that failed (with the exception).

## Event ids

Event ids are stable: 1000s the cached client, 2000s its batch jobs, 3000s the compactor, 4000s the backup, 5000s the restore, 6000s the unpacker, 7000s the export. Counts, symbols, days and paths are logged, never prices or sizes. The rendered message formats days, times and amounts with the invariant culture; structured sinks get the raw values.

## The logger

Without a logger (the default, and `null`) nothing is logged, and a line below the logger's level is never formatted.

**A logger's methods shall not throw** (`Log`, `IsEnabled`, `BeginScope`). The package nevertheless catches and drops anything a logger throws, so a failing logger loses its lines but never changes what the cache serves or writes. A logger is called from several threads at once (concurrent client requests, parallel compaction groups), so it must be thread-safe, as the `Microsoft.Extensions.Logging` loggers are.
