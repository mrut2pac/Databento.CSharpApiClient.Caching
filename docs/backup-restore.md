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

## Shut the application down first

While a restore runs, `RESTORE_IN_PROGRESS` in the cache root keeps new cached clients, compactions, unpacks, exports and backups from starting, but a running client is not seen, and the archive files it holds open keep the restore from moving folders on Windows. So the restore refuses, with an `InvalidOperationException` and before it touches anything, while an `ICacheInUseChecker` reports the application running, or while any archive file is open (it names them). That second check works on Windows, which refuses an exclusive open of a file another process holds, but not on Linux, which does not lock files: there, shut the application down or give the restore an `ICacheInUseChecker`.
