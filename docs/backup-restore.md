# Backup and restore

What `DatabentoCacheBackup` writes and how `DatabentoCacheRestore` puts it back. The [README](../README.md#backup-and-restore) has the example.

## Backups

A backup is one uncompressed tar of the whole cache root with a manifest of every file's size and SHA-256, read back before it goes into the store. A cache with more day files than `MaxBackupDayFiles` (10,000) is refused unless forced (`force: true`): compact it first, or set the limit above its count. A tar of millions of day files takes far longer to write and restore, since each is a tar entry of its own, checked and moved one by one.

Backups go wherever an `IBackupStore` keeps them. `LocalDirectoryBackupStore` is a local or synced folder, holding each backup's tar beside its hash in `sha256sum`'s format, so `sha256sum -c 20261119T021530.tar.sha256` checks one without the package. `Retention` keeps the last few (`BackupRetention.KeepLast`) or this month's and then one a month (`BackupRetention.Calendar`).

## Restores

A restore unpacks the backup into the staging folder and checks every file and the tar's hash before it touches the cache. Then it clears the cache as `ExistingFiles` says and moves the backup's files in:

- **`Keep`**, the default: deletes the archive files and keeps the cache's own day files, since they are served first and may be downloads made after the backup.
- **`MoveAside`**: moves everything into `<root>.bak_<yyyyMMddTHHmmss>` beside it, for a cache whose files can't be trusted, such as ones a faulty release wrote.
- **`Delete`**: deletes everything, for the same reason. With either of these the backup lands in a clean root, and day files downloaded since the backup are bought again when next asked for.

`DryRun` unpacks and checks a backup into `DryRunFolder` without touching the cache.

## Progress

Set `Progress` on either run's options to follow it; a handler that throws loses its report and changes nothing. Both estimate the time left by their recent pace, the bytes of their last 200 reports, or last two minutes when they took less.

- **A backup** tells a `CacheBackupProgress` as each step starts, and about a thousand times within each step that reads bytes. The steps (`Phase`) are `WritingTar`, `CheckingTar` and `Storing`. It goes by the cache's bytes, read twice: once as the files go into the tar, and once more as the tar is read back, counted in proportion to the files it holds. So `PercentDone` is 50 when the tar is written, and `BytesDone` of `PlannedBytes`, `Elapsed` and `EstimatedRemaining` follow from it. `IBackupStore.PutAsync` tells no progress, so `Storing` is told once, as it starts, at 100%, and the store's time is not in the estimate.
- **A restore** tells a `CacheRestoreProgress` as it starts reading the backup, about a thousand times while it reads, and as it starts moving the files in. The steps are `ReadingBackup` and `SwappingIn`; a dry run has only the first. It goes by the bytes of the backup's tar. `PlannedBytes`, `PercentDone` and `EstimatedRemaining` are `null` when the store's stream does not tell its length; `LocalDirectoryBackupStore`'s does.

## Shut the application down first

While a restore runs, `RESTORE_IN_PROGRESS` in the cache root keeps new cached clients, compactions, unpacks, exports and backups from starting, but a client already running is not stopped by it, and the archive files it holds open keep the restore from moving folders on Windows. So the restore refuses, with an `InvalidOperationException` and before it touches anything, while the cache's owner holds `owner.lock` (on Windows and Linux alike; the restore holds that lock itself while it runs, so no owner opens during it; see [Owner and readers](cached-client.md#owner-and-readers)), while an `ICacheInUseChecker` reports the application running, or while any archive file is open (it names them). The archive file check works on Windows, which refuses an exclusive open of a file another process holds, but not on Linux, where only `owner.lock` is locked. Readers take no lock, so a reader in another process is seen only on Windows, by its open archive files, and only while it has read one in the last minute or two, as a client closes a file no read used for that long: shut it down, or give the restore an `ICacheInUseChecker`.

## Extending

Two interfaces let a host plug in its own pieces: `IBackupStore`, where backups are kept, and `ICacheInUseChecker`, how a restore tells that the cache is in use.

### Your own backup store

`LocalDirectoryBackupStore` keeps backups in a folder. To keep them elsewhere, in cloud storage or on a backup server, implement `IBackupStore`. A backup reaches the store as a finished, checked tar in the staging folder, with its name (its start, UTC, `yyyyMMddTHHmmss`) and its SHA-256. The store must keep to this contract:

- **A backup is there whole or not at all.** On return from `PutAsync` it is complete; on a failure nothing of it is. A reader never sees one half put or half deleted.
- **`PutAsync` refuses a name the store already holds,** and may move the tar out of the staging folder rather than copy it.
- **`ListAsync` lists backup names only, oldest first,** and nothing else the store holds. The names sort by time, so ordinal order is oldest first.
- **`GetSha256Async` returns the hash given to `PutAsync`,** lowercase hex. A restore checks the tar against it.
- **`DeleteAsync` unlists the backup as soon as it starts,** even if the delete then fails part way.
- **`Location`** names the store in messages and reports.

A store on Azure Blob Storage, with each tar a blob and its hash in the blob's metadata. An upload is committed whole, so a half-put backup is never listed:

```csharp
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

public sealed class AzureBlobBackupStore : IBackupStore
{
    private readonly BlobContainerClient container;

    public AzureBlobBackupStore(BlobContainerClient container)
    {
        this.container = container;
    }

    public string Location => this.container.Uri.ToString();

    public async Task PutAsync(string name, string tarPath, string sha256, CancellationToken cancellationToken = default)
    {
        BlobUploadOptions options = new()
        {
            Metadata = new Dictionary<string, string> { ["sha256"] = sha256 },
            Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },   // refuses a name already there
        };
        await this.Blob(name).UploadAsync(tarPath, options, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        List<string> names = new();
        await foreach(BlobItem item in this.container.GetBlobsAsync(cancellationToken: cancellationToken))
        {
            if(item.Name.EndsWith(".tar", StringComparison.Ordinal))
            {
                names.Add(item.Name[..^".tar".Length]);
            }
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    public async Task<Stream> OpenReadAsync(string name, CancellationToken cancellationToken = default)
    {
        return await this.Blob(name).OpenReadAsync(cancellationToken: cancellationToken);
    }

    public async Task<string> GetSha256Async(string name, CancellationToken cancellationToken = default)
    {
        BlobProperties properties = await this.Blob(name).GetPropertiesAsync(cancellationToken: cancellationToken);
        return properties.Metadata["sha256"];
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        await this.Blob(name).DeleteIfExistsAsync(cancellationToken: cancellationToken);
    }

    private BlobClient Blob(string name)
    {
        return this.container.GetBlobClient(name + ".tar");
    }
}
```

Pass it as the `Store` of both `CacheBackupOptions` and `CacheRestoreOptions`. `Retention` then deletes old backups through its `DeleteAsync`, as it does in a folder.

### Telling the restore the cache is in use

A restore sees a running owner by its `owner.lock`, which it takes for its run, but not a reader in another process, nor anything else of yours that uses the cache. Implement `ICacheInUseChecker` to tell it: its one method, `IsInUse()`, is asked before the restore writes its `RESTORE_IN_PROGRESS` marker, again after, and once more just before the cache changes. While it returns `true` the restore refuses with an `InvalidOperationException`, changing nothing, and an exception it throws stops the restore the same way.

A host that runs as a Windows service can be checked by the service's status (the `System.ServiceProcess.ServiceController` package):

```csharp
using System.ServiceProcess;

public sealed class WindowsServiceInUseChecker : ICacheInUseChecker
{
    private readonly string serviceName;

    public WindowsServiceInUseChecker(string serviceName)
    {
        this.serviceName = serviceName;
    }

    public bool IsInUse()
    {
        using ServiceController service = new(this.serviceName);
        return service.Status != ServiceControllerStatus.Stopped;
    }
}
```

Any other host can be checked by its process name, which also works on Linux, where the restore's open-file check does not. This one refuses the restore while `MarketDataService.exe` runs:

```csharp
using System.Diagnostics;

public sealed class MarketDataServiceChecker : ICacheInUseChecker
{
    public bool IsInUse()
    {
        // the process name without ".exe"
        Process[] running = Process.GetProcessesByName("MarketDataService");
        foreach(Process process in running)
        {
            process.Dispose();
        }

        return running.Length > 0;
    }
}
```

```csharp
CacheRestoreReport restore = await new DatabentoCacheRestore(new CacheRestoreOptions
{
    CacheRoot = @"D:\MarketData\Databento",
    Store = store,
    StagingFolder = @"D:\Restore",
    InUseChecker = new MarketDataServiceChecker(),
}).RestoreAsync(backupName, cancellationToken);
```

Several hosts on one cache can be checked with one checker that asks each in turn.
