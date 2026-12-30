# Logging

What the package logs, at which level and under which event ids. The [README](../README.md#logging) shows how to pass a logger.

## By level

- **Information:** each download request to Databento (schema, dataset, the symbol or how many, the UTC days and window) and what came back (records, how many of the symbols had any, how long it took); a cached day a bypass replaced, with the cached and the new record counts; settled days served only up to the available end; batch jobs reused, priced, submitted, found after a submission got no answer, waited for (their state at Databento, when it changes and once a minute at the default `BatchPollInterval`), done and saved; a compaction's start and end, the archive format it recorded (3021), and the temporary files a stopped run left that it deleted; an unpack's start and end; an export's start and end, and an incomplete export a stopped run left that it deleted; each step of a backup and a restore; a verification's start and end, with the files read and how many failed; a compaction, unpack, backup, restore or verification the caller canceled.
- **Debug:** each request served (symbols, range, cache mode); each symbol-day served from its day file or the archive (the file, the record count) or not cached; each save, a day file kept, a day served but not saved (not final, and why), empty days saved or not and why; a cached day a bypass kept, and why; an available end read after a refusal past it, and when it is read again; a wait for another request downloading the same days; each compacted group's files written, verified and published, or nothing to publish; a compaction delete tried again; each unpacked group's day files written and kept.
- **Warning:** a download from Databento that failed (with the exception), a symbology refusal and the request sent again with the listed symbols, or a refusal that cannot be resolved; a failed dataset range read for the available end; a failed condition read for the days about to be saved empty or replaced; a failed symbology lookup for empty days; a day file that cannot be parsed (deleted, or not deleted) or read; a batch job submission, or the listing of the jobs after one, that got no answer; a batch job that could not be saved; a compaction refused (a restore in progress, `cache.lock` held, no `metadata.json`), a compaction file left for the next run, an orphan archive file kept, an unreadable day file, suspect days; an unpack refused, archive files an unpack could not delete; an export refused, a file an export left out, an incomplete export kept, and why; a file that failed verification, and a verification refused; a staging folder a backup or restore created and left files in (4014, 5012), and the files a canceled or failed compaction dry run wrote and could not delete (3022); a backup or restore refused, left staging files deleted, old backups that cannot be deleted; a day served but not saved, as its records cannot be written as DBN (1031).
- **Error:** an unreadable archive file (also raised as `ArchiveFileUnreadable`), a compacted group that failed or did not verify, a group that failed to unpack, a compaction, unpack, export, backup, restore or verification that failed (with the exception).

## Event ids

Event ids are stable: 1000s the cached client, 2000s its batch jobs, 3000s the compactor, 4000s the backup, 5000s the restore, 6000s the unpacker, 7000s the export, 8000s the verifier. Counts, symbols, days and paths are logged, never prices or sizes. The rendered message formats days, times and amounts with the invariant culture; structured sinks get the raw values.

## The logger

Without a logger (the default, and `null`) nothing is logged, and a line below the logger's level is never formatted.

**A logger's methods shall not throw** (`Log`, `IsEnabled`, `BeginScope`). The package nevertheless catches and drops anything a logger throws, so a failing logger loses its lines but never changes what the cache serves or writes. A logger is called from several threads at once (concurrent client requests, parallel compaction groups), so it must be thread-safe, as the `Microsoft.Extensions.Logging` loggers are.

## Writing your own logger

Any `ILogger` works, so a host can route the package's events wherever it needs them: its own log, a file, an alarm. Keep to the two rules above: never throw, and be safe to call from several threads at once.

This one forwards every line to the host's logger and also raises the host's alarm for each error, such as an unreadable archive file (1022) or a compaction group that failed (3013):

```csharp
using Microsoft.Extensions.Logging;

public sealed class AlarmingLogger : ILogger
{
    private readonly ILogger inner;

    private readonly Action<string> raiseAlarm;

    public AlarmingLogger(ILogger inner, Action<string> raiseAlarm)
    {
        this.inner = inner;
        this.raiseAlarm = raiseAlarm;
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => this.inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error || this.inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
    {
        if(this.inner.IsEnabled(logLevel))
        {
            this.inner.Log(logLevel, eventId, state, exception, formatter);
        }

        if(logLevel >= LogLevel.Error)
        {
            try
            {
                this.raiseAlarm($"Databento cache event {eventId.Id}: {formatter(state, exception)}");
            }
            catch(Exception)
            {
                // an alarm that cannot be raised must not fail the cache; the line above is in the log
            }
        }
    }
}
```

And this one appends a line per event to a file, taking a lock so concurrent calls never interleave, and dropping a line it cannot write:

```csharp
using Microsoft.Extensions.Logging;

public sealed class FileLogger : ILogger
{
    private readonly object writeLock = new();

    private readonly string path;

    private readonly LogLevel minimumLevel;

    public FileLogger(string path, LogLevel minimumLevel = LogLevel.Information)
    {
        this.path = path;
        this.minimumLevel = minimumLevel;
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= this.minimumLevel;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
    {
        if(!this.IsEnabled(logLevel))
        {
            return;
        }

        string line = $"{DateTime.UtcNow:O} {logLevel} {eventId.Id} {formatter(state, exception)}";
        if(exception != null)
        {
            line += $" ({exception.GetType().Name}: {exception.Message})";
        }

        try
        {
            lock(this.writeLock)
            {
                File.AppendAllText(this.path, line + Environment.NewLine);
            }
        }
        catch(IOException)
        {
            // a line that cannot be written is lost, never thrown
        }
    }
}
```

Give it to each part's options as its `Logger`:

```csharp
ILogger logger = new AlarmingLogger(loggerFactory.CreateLogger("Databento.Cache"), message => alarms.Raise(message));

CachedDatabentoClientOptions clientOptions = new() { CacheRoot = cacheRoot, Logger = logger };
ArchiveCompactorOptions compactorOptions = new() { CacheRoot = cacheRoot, Logger = logger };
```

The event id tells which part a line came from (the 1000s the client, 3000s the compactor, and so on), so a logger can also filter by it, say to alarm only on the compactor's errors.
