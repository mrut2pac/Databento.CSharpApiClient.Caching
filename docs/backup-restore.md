# Backup and restore

What `DatabentoCacheBackup` writes and how `DatabentoCacheRestore` puts it back. The [README](../README.md#backup-and-restore) has the example.

## Backups

A backup is one uncompressed tar of the whole cache root, or several when `MaxTarBytes` splits it, with a manifest of every file's size and SHA-256, read back before it goes into the store. A cache with more day files than `MaxBackupDayFiles` (10,000) is refused unless forced (`force: true`): compact it first, or set the limit above its count. A tar of millions of day files takes far longer to write and restore, since each is a tar entry of its own, checked and moved one by one.

Backups go wherever an `IBackupStore` keeps them. `LocalDirectoryBackupStore` is a local or synced folder, holding each backup's tar, or each of its parts, beside its hash in `sha256sum`'s format, so `sha256sum -c 20261119T021530.tar.sha256` checks one without the package. `Retention` keeps the last few (`BackupRetention.KeepLast`) or this month's and then one a month (`BackupRetention.Calendar`).

### Splitting a backup into parts

A store or file system may cap a file's size (FAT32 at 4 GiB less a byte, many cloud uploads at a few GB), or copy large files poorly. `MaxTarBytes` splits a backup that would pass it into several tars, its parts, each at most that many bytes. Each part is a tar of its own, ending in a manifest of the files it holds that also says which part it is of how many, so any one part shows how many there should be. A file is never split across parts, so a cache holding a file too large for a part of its own, with its headers and a manifest, is refused before anything is written; compacted archive files are the largest, a month of a schema each. `MaxTarBytes` is 0 by default, for no limit: the backup is one tar, as before parts, and so is a backup that fits under the limit.

`LocalDirectoryBackupStore` keeps a split backup of three parts as `20261119T021530.part001of003.tar`, `.part002of003.tar` and `.part003of003.tar`, each beside its own `.sha256`, so a part gone is plain to see in the folder and so `sha256sum -c` checks each part. It lists the backup once, by its name, and retention counts it once and deletes every part. Every part is written and read back in the staging folder before any goes into the store, so the staging folder still needs room for the whole cache.

A restore reads every part into the staging folder and checks each against its manifest and its stored hash, and checks the parts against each other: all of the one backup, numbered in order, each saying the backup has as many parts as the store keeps, and none holding a file another holds. A part missing, damaged or of another backup refuses the restore before it touches the cache. Backups written before parts, and split backups from a store that kept them, restore the same way.

## Restores

A restore unpacks the backup into the staging folder, every part of a split one, and checks every file and each tar's hash before it touches the cache. Then it clears the cache as `ExistingFiles` says and moves the backup's files in:

- **`Keep`**, the default: deletes the archive files and keeps the cache's own day files, since they are served first and may be downloads made after the backup.
- **`MoveAside`**: moves everything into `<root>.bak_<yyyyMMddTHHmmss>` beside it, for a cache whose files can't be trusted, such as ones a faulty release wrote.
- **`Delete`**: deletes everything, for the same reason. With either of these the backup lands in a clean root, and day files downloaded since the backup are bought again when next asked for.

`DryRun` unpacks and checks a backup into `DryRunFolder` without touching the cache.

## Progress

Set `Progress` on either run's options to follow it; a handler that throws loses its report and changes nothing. Both estimate the time left by their recent pace, the bytes of their last 200 reports, or last two minutes when they took less.

- **A backup** tells a `CacheBackupProgress` as each step starts, and about a thousand times within each step that reads bytes. The steps (`Phase`) are `WritingTar`, `CheckingTar` and `Storing`. It goes by the cache's bytes, read twice: once as the files go into the tar, or into each part in turn, and once more as the tars are read back, counted in proportion to the files they hold. So `PercentDone` is 50 when every tar is written, and `BytesDone` of `PlannedBytes`, `Elapsed` and `EstimatedRemaining` follow from it. The store's `PutAsync` tells no progress, so `Storing` is told once, as it starts, at 100%, and the store's time is not in the estimate.
- **A restore** tells a `CacheRestoreProgress` as it starts reading the backup, or each part, about a thousand times while it reads, and as it starts moving the files in. The steps are `ReadingBackup` and `SwappingIn`; a dry run has only the first. It goes by the bytes of the backup's tars, which for a split backup it opens once each before reading to add up. `PlannedBytes`, `PercentDone` and `EstimatedRemaining` are `null` when the store's streams do not tell their length; `LocalDirectoryBackupStore`'s do.

## Shut the application down first

While a restore runs, `RESTORE_IN_PROGRESS` in the cache root keeps new cached clients, compactions, unpacks, exports and backups from starting, but a client already running is not stopped by it, and the archive files it holds open keep the restore from moving folders on Windows. So the restore refuses, with an `InvalidOperationException` and before it touches anything, while the cache's owner holds `owner.lock` (on Windows and Linux alike; the restore holds that lock itself while it runs, so no owner opens during it; see [Owner and readers](cached-client.md#owner-and-readers)), while an `ICacheInUseChecker` reports the application running, or while any archive file is open (it names them). The archive file check works on Windows, which refuses an exclusive open of a file another process holds, but not on Linux, where only `owner.lock` is locked. Readers take no lock, so a reader in another process is seen only on Windows, by its open archive files, and only while it has read one in the last minute or two, as a client closes a file no read used for that long: shut it down, or give the restore an `ICacheInUseChecker`.

## Extending

Two interfaces let a host plug in its own pieces: `IBackupStore`, where backups are kept, and `ICacheInUseChecker`, how a restore tells that the cache is in use.

### Your own backup store

`LocalDirectoryBackupStore` keeps backups in a folder. To keep them elsewhere, in cloud storage or on a backup server, implement `IBackupStore`. A backup reaches the store as its finished, checked tars in the staging folder, one unless `MaxTarBytes` split it, each with its SHA-256, under the backup's name (its start, UTC, `yyyyMMddTHHmmss`). The store must keep to this contract:

- **A backup is there whole or not at all, every part.** On return from `PutAsync` it is complete; on a failure nothing of it is. A reader never sees one half put or half deleted.
- **`PutAsync` refuses a name the store already holds,** and may move the tars out of the staging folder rather than copy them.
- **`ListAsync` lists backup names only, oldest first, each once however many parts it has,** and nothing else the store holds. The names sort by time, so ordinal order is oldest first.
- **`GetPartCountAsync` returns the number of parts,** 1 for a backup that is not split. Counting to the highest part kept is enough: a part missing below it fails its read, and one missing after it is found by the manifests.
- **`OpenReadAsync` and `GetSha256Async` take the part, from 1,** and return its bytes and the hash given to `PutAsync` with it, lowercase hex. A restore checks each part against it.
- **`DeleteAsync` deletes every part, and unlists the backup as soon as it starts,** even if the delete then fails part way.
- **`Location`** names the store in messages and reports.

Before 2.3 the calls had no part: `PutAsync(name, tarPath, sha256)`, `OpenReadAsync(name)` and `GetSha256Async(name)`. They are obsolete and leave `IBackupStore` in 3.0.0; until then a store implements them too, forwarding to the part calls as below. A store that forwards them so must implement every part call: their default implementations call the calls without a part, and the two would call each other without end. A store written before 2.3 keeps compiling and working: the part calls' default implementations serve it for a backup of one tar, and a split put into it throws `NotSupportedException`.

A store on Azure Blob Storage, with each part a blob and its hash in the blob's metadata. A backup of one tar stays `<name>.tar`, as before parts, so the backups already there are still listed and restored, and a split one is `<name>.part001.tar` and on. An upload is committed whole, and part 1 goes up last with the number of parts, so a half-put backup is never listed:

```csharp
using System.Globalization;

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

    public async Task PutAsync(string name, IReadOnlyList<BackupPart> parts, CancellationToken cancellationToken = default)
    {
        if(await this.Blob(name, 1, 1).ExistsAsync(cancellationToken) || await this.Blob(name, 1, 2).ExistsAsync(cancellationToken))
        {
            throw new IOException($"{this.Location} already holds a backup named {name}.");
        }

        try
        {
            // part 1 last: the backup is listed once it is there
            for(int part = parts.Count; part >= 1; --part)
            {
                Dictionary<string, string> metadata = new() { ["sha256"] = parts[part - 1].Sha256 };
                if(part == 1)
                {
                    metadata["parts"] = parts.Count.ToString(CultureInfo.InvariantCulture);
                }

                BlobUploadOptions options = new()
                {
                    Metadata = metadata,
                    Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },   // refuses a name already there
                };
                await this.Blob(name, part, parts.Count).UploadAsync(parts[part - 1].TarPath, options, cancellationToken);
            }
        }
        catch
        {
            for(int part = 2; part <= parts.Count; ++part)
            {
                await this.Blob(name, part, parts.Count).DeleteIfExistsAsync();
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        List<string> names = new();
        await foreach(BlobItem item in this.container.GetBlobsAsync(cancellationToken: cancellationToken))
        {
            // "<name>.tar" for a backup of one tar, "<name>.part001.tar" for a split one's first part
            string stem = item.Name.EndsWith(".part001.tar", StringComparison.Ordinal) ? item.Name[..^".part001.tar".Length]
                : item.Name.EndsWith(".tar", StringComparison.Ordinal) && !item.Name.Contains(".part", StringComparison.Ordinal) ? item.Name[..^".tar".Length]
                : null;
            if(stem != null)
            {
                names.Add(stem);
            }
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    public async Task<int> GetPartCountAsync(string name, CancellationToken cancellationToken = default)
    {
        if(await this.Blob(name, 1, 1).ExistsAsync(cancellationToken))
        {
            return 1;
        }

        BlobProperties properties = await this.Blob(name, 1, 2).GetPropertiesAsync(cancellationToken: cancellationToken);
        return int.Parse(properties.Metadata["parts"], CultureInfo.InvariantCulture);
    }

    public async Task<Stream> OpenReadAsync(string name, int part, CancellationToken cancellationToken = default)
    {
        return await (await this.StoredBlobAsync(name, part, cancellationToken)).OpenReadAsync(cancellationToken: cancellationToken);
    }

    public async Task<string> GetSha256Async(string name, int part, CancellationToken cancellationToken = default)
    {
        BlobProperties properties = await (await this.StoredBlobAsync(name, part, cancellationToken)).GetPropertiesAsync(cancellationToken: cancellationToken);
        return properties.Metadata["sha256"];
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        // the first tar first, which unlists the backup, then whatever parts are left, so a delete that stopped part way finishes the next time
        await this.Blob(name, 1, 1).DeleteIfExistsAsync(cancellationToken: cancellationToken);
        await this.Blob(name, 1, 2).DeleteIfExistsAsync(cancellationToken: cancellationToken);
        await foreach(BlobItem item in this.container.GetBlobsAsync(prefix: name + ".part", cancellationToken: cancellationToken))
        {
            await this.container.DeleteBlobIfExistsAsync(item.Name, cancellationToken: cancellationToken);
        }
    }

    // the calls without a part, which leave IBackupStore in 3.0.0
    public Task PutAsync(string name, string tarPath, string sha256, CancellationToken cancellationToken = default)
    {
        return this.PutAsync(name, new[] { new BackupPart(tarPath, sha256) }, cancellationToken);
    }

    public Task<Stream> OpenReadAsync(string name, CancellationToken cancellationToken = default)
    {
        return this.OpenReadAsync(name, 1, cancellationToken);
    }

    public Task<string> GetSha256Async(string name, CancellationToken cancellationToken = default)
    {
        return this.GetSha256Async(name, 1, cancellationToken);
    }

    private async Task<BlobClient> StoredBlobAsync(string name, int part, CancellationToken cancellationToken)
    {
        BlobClient oneTar = this.Blob(name, 1, 1);
        return part == 1 && await oneTar.ExistsAsync(cancellationToken) ? oneTar : this.Blob(name, part, 2);
    }

    private BlobClient Blob(string name, int part, int partCount)
    {
        return this.container.GetBlobClient(partCount == 1 ? $"{name}.tar" : $"{name}.part{part:000}.tar");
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
