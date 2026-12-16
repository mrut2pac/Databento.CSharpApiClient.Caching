using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;

namespace Databento.CSharpApiClient.Caching.Backup
{
    /// <summary>
    /// Writes and reads a backup tar: an uncompressed PAX tar of a cache root's files under their relative paths, with <c>manifest.json</c> (each file's path, size and SHA-256) as its last entry,
    /// since the hashes are taken from the bytes as they go into the tar.
    /// </summary>
    internal static class BackupTar
    {
        /// <summary>
        /// Name of the manifest's entry, the tar's last
        /// </summary>
        public const string ManifestEntryName = "manifest.json";

        /// <summary>
        /// Layout version of the manifest this build writes and reads
        /// </summary>
        public const int ManifestFormatVersion = 1;

        private const int FileStreamBufferSize = 1024 * 1024;

        /// <summary>
        /// Size of a tar block, which every header takes and every entry's data is padded to
        /// </summary>
        private const int TarBlockBytes = 512;

        /// <summary>
        /// The two zero blocks that end a tar
        /// </summary>
        private const int TarEndBytes = 2 * TarBlockBytes;

        /// <summary>
        /// The most a PAX entry's extended header adds besides the entry's name: its times, and its size past 8 GB
        /// </summary>
        private const int MaxPaxRecordBytes = 256;

        /// <summary>
        /// The most a manifest's JSON takes besides its files, and the most each file adds besides its escaped path
        /// </summary>
        private const int MaxManifestHeadJsonBytes = 512;

        private const int MaxManifestFileJsonBytes = 200;

        private static readonly JsonSerializerOptions ManifestJsonOptions = new()
        {
            WriteIndented = true,
        };

        /// <summary>
        /// Names Windows gives to devices, which no file can have, with or without an extension
        /// </summary>
        private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        /// <summary>
        /// Writes every file under the cache root into a new tar, then its manifest. Temporary files, the root's lock and a restore's marker are left out,
        /// and a file deleted between the listing and the copy is skipped.
        /// </summary>
        /// <param name="cacheRoot">The cache root to back up</param>
        /// <param name="tarPath">The tar to create; one already there is not overwritten</param>
        /// <param name="startUtc">When the backup started, recorded in the manifest</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="onBytesRead">What is told the bytes of each read of a cache file, for the run's progress, or <c>null</c></param>
        /// <returns>The manifest written</returns>
        public static async Task<BackupManifest> WriteAsync(string cacheRoot, string tarPath, DateTime startUtc, CancellationToken cancellationToken, Action<int> onBytesRead = null)
        {
            IReadOnlyList<BackupManifest> manifests = await WritePartsAsync(cacheRoot, _ => tarPath, startUtc, 0, cancellationToken, onBytesRead).ConfigureAwait(false);
            return manifests[0];
        }

        /// <summary>
        /// Writes every file under the cache root as <see cref="WriteAsync"/> does, into one tar or, past <paramref name="maxTarBytes"/>, into parts of at most that many bytes, each ending
        /// in a manifest of its own files that says which part it is of how many; a file is never split across parts. A backup that fits in one tar is written as without a limit.
        /// The parts are cut as the files go in, and each manifest is added once the last part is cut, when the count is known.
        /// </summary>
        /// <param name="cacheRoot">The cache root to back up</param>
        /// <param name="getPartPath">Gets the tar to create for a part, from 1; one already there is not overwritten</param>
        /// <param name="startUtc">When the backup started, recorded in each manifest</param>
        /// <param name="maxTarBytes">The most bytes a tar may take, or 0 for no limit</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="onBytesRead">What is told the bytes of each read of a cache file, for the run's progress, or <c>null</c></param>
        /// <returns>The manifests written, part 1 first</returns>
        /// <exception cref="InvalidOperationException">A file is too large for a part of its own</exception>
        public static async Task<IReadOnlyList<BackupManifest>> WritePartsAsync(
            string cacheRoot,
            Func<int, string> getPartPath,
            DateTime startUtc,
            long maxTarBytes,
            CancellationToken cancellationToken,
            Action<int> onBytesRead = null)
        {
            List<PartWriter> partWriters = new();
            PartWriter partWriter = null;
            try
            {
                foreach(string sourcePath in Directory.EnumerateFiles(cacheRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string entryName = Path.GetRelativePath(cacheRoot, sourcePath).Replace(Path.DirectorySeparatorChar, '/');
                    if(IsLeftOut(sourcePath, entryName))
                    {
                        continue;
                    }

                    if(entryName == ManifestEntryName)
                    {
                        throw new IOException(Invariant($"{sourcePath} has the name of the backup's manifest, so the cache root cannot be backed up."));
                    }

                    FileStream sourceFileStream = OpenCacheFileOrNull(sourcePath);
                    if(sourceFileStream == null)
                    {
                        continue;
                    }

                    await using(sourceFileStream.ConfigureAwait(false))
                    {
                        long fileBytes = sourceFileStream.Length;
                        if(maxTarBytes > 0 && partWriter != null && !partWriter.HasRoomFor(entryName, fileBytes, maxTarBytes))
                        {
                            await partWriter.CloseAsync(cancellationToken).ConfigureAwait(false);
                            partWriter = null;
                        }

                        if(partWriter == null)
                        {
                            if(maxTarBytes > 0 && !PartWriter.FitsInAPartOfItsOwn(entryName, fileBytes, maxTarBytes))
                            {
                                throw CreateFileTooLargeException(entryName, fileBytes, maxTarBytes);
                            }

                            partWriter = new PartWriter(getPartPath(partWriters.Count + 1), startUtc);
                            partWriters.Add(partWriter);
                        }

                        await partWriter.WriteFileAsync(sourcePath, sourceFileStream, entryName, onBytesRead, cancellationToken).ConfigureAwait(false);
                    }
                }

                if(partWriters.Count == 0)
                {
                    partWriters.Add(new PartWriter(getPartPath(1), startUtc));
                }

                // a backup that fits in one tar has the manifest of before parts
                List<BackupManifest> manifests = new();
                int partCount = partWriters.Count;
                for(int part = 1; part <= partCount; ++part)
                {
                    manifests.Add(partCount == 1
                        ? await partWriters[0].FinishAsync(null, null, maxTarBytes, cancellationToken).ConfigureAwait(false)
                        : await partWriters[part - 1].FinishAsync(part, partCount, maxTarBytes, cancellationToken).ConfigureAwait(false));
                }

                return manifests;
            }
            finally
            {
                foreach(PartWriter writtenPart in partWriters)
                {
                    await writtenPart.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Throws when a file under the cache root is too large for a part of <paramref name="maxTarBytes"/> of its own, with its headers and manifest, before any is written
        /// </summary>
        /// <exception cref="InvalidOperationException">A file is too large for a part of its own</exception>
        public static void ThrowIfAFileExceedsAPart(string cacheRoot, long maxTarBytes)
        {
            foreach(string sourcePath in Directory.EnumerateFiles(cacheRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string entryName = Path.GetRelativePath(cacheRoot, sourcePath).Replace(Path.DirectorySeparatorChar, '/');
                if(IsLeftOut(sourcePath, entryName))
                {
                    continue;
                }

                long fileBytes;
                try
                {
                    fileBytes = new FileInfo(sourcePath).Length;
                }
                catch(Exception ex) when(ex is FileNotFoundException || ex is DirectoryNotFoundException)
                {
                    // a day file replaced, or an archive file a run retired, since the listing
                    continue;
                }

                if(!PartWriter.FitsInAPartOfItsOwn(entryName, fileBytes, maxTarBytes))
                {
                    throw CreateFileTooLargeException(entryName, fileBytes, maxTarBytes);
                }
            }
        }

        /// <summary>
        /// Throws unless a tar's manifest says it is the part the store keeps it as: a tar of a backup of one tar says nothing, and of a split backup each part says its number
        /// and how many parts there are, so any one part shows a part the store lost
        /// </summary>
        /// <exception cref="InvalidDataException">The manifest is of another part, or of a backup of another number of parts than the store keeps</exception>
        public static void ThrowIfNotThePart(BackupManifest partManifest, string partLabel, int part, int partCount)
        {
            int statedPart = partManifest.Part ?? 1;
            int statedPartCount = partManifest.PartCount ?? 1;
            if(statedPart != part)
            {
                throw new InvalidDataException(Invariant($"{partLabel} holds the manifest of part {statedPart}."));
            }

            if(statedPartCount != partCount)
            {
                throw new InvalidDataException(statedPartCount > partCount
                    ? Invariant($"{partLabel} is of a backup of {statedPartCount} parts, but the store keeps {partCount}: a part is missing.")
                    : Invariant($"{partLabel} is of a backup of {statedPartCount} part(s), but the store keeps {partCount}."));
            }
        }

        /// <summary>
        /// Gets the bytes of the cache root's files <see cref="WriteAsync"/> would write, for the run's progress; a file gone meanwhile counts for nothing
        /// </summary>
        public static long MeasureBytes(string cacheRoot)
        {
            long totalBytes = 0;
            foreach(string sourcePath in Directory.EnumerateFiles(cacheRoot, "*", SearchOption.AllDirectories))
            {
                string entryName = Path.GetRelativePath(cacheRoot, sourcePath).Replace(Path.DirectorySeparatorChar, '/');
                if(IsLeftOut(sourcePath, entryName))
                {
                    continue;
                }

                try
                {
                    totalBytes += new FileInfo(sourcePath).Length;
                }
                catch(Exception ex) when(ex is FileNotFoundException || ex is DirectoryNotFoundException)
                {
                    // a day file replaced, or an archive file a run retired, since the listing
                }
            }

            return totalBytes;
        }

        /// <summary>
        /// Reads a backup tar front to back and checks it holds exactly the files its manifest lists, each of the listed size and SHA-256, under paths that stay inside the cache root,
        /// and nothing else; the stream is read to its end.
        /// </summary>
        /// <param name="tarStream">The tar's bytes</param>
        /// <param name="extractFolder">The folder the files are written into under their relative paths, or <c>null</c> to only check them</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="earlierPartPaths">The paths the earlier parts of a split backup held, compared ignoring case, which this tar's are added to; <c>null</c> for a backup of one tar</param>
        /// <returns>The tar's manifest</returns>
        /// <exception cref="InvalidDataException">The tar is damaged, differs from its manifest, or holds a file an earlier part held</exception>
        public static async Task<BackupManifest> ReadAsync(Stream tarStream, string extractFolder, CancellationToken cancellationToken, HashSet<string> earlierPartPaths = null)
        {
            // paths match exactly, as a case-sensitive disk reads them; two differing only in case would collide on a case-insensitive one
            Dictionary<string, BackupManifestFile> found = new(StringComparer.Ordinal);
            HashSet<string> foundIgnoringCase = earlierPartPaths ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            BackupManifest manifest = null;
            try
            {
                TarReader reader = new(tarStream, leaveOpen: true);
                await using(reader.ConfigureAwait(false))
                {
                    TarEntry entry;
                    while((entry = await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false)) != null)
                    {
                        if(manifest != null)
                        {
                            throw new InvalidDataException(Invariant($"The backup holds {entry.Name} after its manifest."));
                        }

                        if(entry.EntryType != TarEntryType.RegularFile)
                        {
                            throw new InvalidDataException(Invariant($"The backup's entry {entry.Name} is a {entry.EntryType}, not a file."));
                        }

                        if(entry.Name == ManifestEntryName)
                        {
                            manifest = await ReadManifestAsync(entry, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        string relativePath = ToRelativePath(entry.Name);
                        if(!foundIgnoringCase.Add(entry.Name))
                        {
                            throw new InvalidDataException(Invariant($"The backup holds {entry.Name} twice."));
                        }

                        string extractPath = extractFolder == null ? null : ToExtractPath(extractFolder, relativePath);
                        found.Add(entry.Name, await ReadEntryAsync(entry, extractPath, cancellationToken).ConfigureAwait(false));
                    }
                }

                // the end-of-archive blocks, so a hash of the stream covers the whole tar
                await tarStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(ex is FormatException || ex is EndOfStreamException || ex is JsonException)
            {
                throw new InvalidDataException(Invariant($"The backup is damaged: {ex.Message}"), ex);
            }

            CheckAgainstManifest(manifest, found);
            return manifest;
        }

        /// <summary>
        /// Gets whether a cache root's file stays out of its backup: a temporary file still being written, the root's locks, or a restore's marker
        /// </summary>
        private static bool IsLeftOut(string sourcePath, string entryName)
        {
            return sourcePath.EndsWith(ArchiveFileName.TemporaryFileExtension, StringComparison.OrdinalIgnoreCase)
                || (!entryName.Contains('/') && CacheRootLock.IsLockFile(entryName))
                || string.Equals(entryName, CacheRestoreMarker.FileName, StringComparison.Ordinal);
        }

        private static FileStream OpenCacheFileOrNull(string sourcePath)
        {
            try
            {
                return new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileStreamBufferSize, useAsync: true);
            }
            catch(Exception ex) when(ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                // a day file replaced, or an archive file a run retired, between the listing and the copy
                return null;
            }
        }

        private static InvalidOperationException CreateFileTooLargeException(string entryName, long fileBytes, long maxTarBytes)
        {
            return new InvalidOperationException(
                Invariant($"{entryName} is {fileBytes:N0} bytes, which with its tar headers and its part's manifest is more than MaxTarBytes ({maxTarBytes:N0}) allows a part, and a file is ")
                    + Invariant($"never split across parts, so the cache was not backed up: raise MaxTarBytes."));
        }

        private static long RoundUpToTarBlock(long bytes)
        {
            return (bytes + TarBlockBytes - 1) / TarBlockBytes * TarBlockBytes;
        }

        private static async Task<BackupManifest> ReadManifestAsync(TarEntry entry, CancellationToken cancellationToken)
        {
            if(entry.DataStream == null)
            {
                throw new InvalidDataException("The backup's manifest is empty.");
            }

            BackupManifest manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(entry.DataStream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if(manifest?.Files == null)
            {
                throw new InvalidDataException("The backup's manifest lists no files.");
            }

            if(manifest.FormatVersion != ManifestFormatVersion)
            {
                throw new InvalidDataException(Invariant($"The backup's manifest is of format version {manifest.FormatVersion}; this build reads version {ManifestFormatVersion}."));
            }

            return manifest;
        }

        /// <summary>
        /// Hashes an entry's bytes, writing them to <paramref name="extractPath"/> unless it is <c>null</c>
        /// </summary>
        private static async Task<BackupManifestFile> ReadEntryAsync(TarEntry entry, string extractPath, CancellationToken cancellationToken)
        {
            // the entry's data belongs to the reader, which moves past it on the next entry
            HashingReadStream hashingStream = new(entry.DataStream ?? Stream.Null, leaveOpen: true);
            await using(hashingStream.ConfigureAwait(false))
            {
                if(extractPath == null)
                {
                    await hashingStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(extractPath));
                    FileStream extractFileStream = new(extractPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileStreamBufferSize, useAsync: true);
                    await using(extractFileStream.ConfigureAwait(false))
                    {
                        await hashingStream.CopyToAsync(extractFileStream, FileStreamBufferSize, cancellationToken).ConfigureAwait(false);
                        extractFileStream.Flush(flushToDisk: true);
                    }

                    File.SetLastWriteTimeUtc(extractPath, entry.ModificationTime.UtcDateTime);
                }

                return new BackupManifestFile
                {
                    RelativePath = entry.Name,
                    Size = hashingStream.BytesRead,
                    Sha256 = hashingStream.GetHashHex(),
                };
            }
        }

        /// <summary>
        /// Turns an entry's name into a path below the cache root: <c>/</c>-separated names, none empty, <c>.</c>, <c>..</c> or holding a character a file name cannot,
        /// so no entry can be written outside the folder it is restored into
        /// </summary>
        private static string ToRelativePath(string entryName)
        {
            string[] names = entryName.Split('/');
            if(names.Any(name => name.Length == 0 || name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] { '\\', ':' }) >= 0
                || name.EndsWith('.') || name.EndsWith(' ') || DeviceNames.Contains(name.Split('.')[0])))
            {
                throw new InvalidDataException(Invariant($"The backup's entry {entryName} is not a path inside the cache root."));
            }

            if(names.Length == 1
                && (string.Equals(names[0], CacheRootLock.FileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(names[0], CacheOwnerLock.FileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(names[0], CacheRestoreMarker.FileName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException(Invariant($"The backup holds {entryName}, a file only a running cached client, compaction, backup or restore writes."));
            }

            return Path.Combine(names);
        }

        /// <summary>
        /// Gets where an entry is extracted to, checked once more to be inside the folder
        /// </summary>
        private static string ToExtractPath(string extractFolder, string relativePath)
        {
            string path = Path.GetFullPath(Path.Combine(extractFolder, relativePath));
            if(!CacheFolders.IsInside(path, extractFolder))
            {
                throw new InvalidDataException(Invariant($"The backup's entry {relativePath} is not a path inside the cache root."));
            }

            return path;
        }

        private static void CheckAgainstManifest(BackupManifest manifest, Dictionary<string, BackupManifestFile> found)
        {
            if(manifest == null)
            {
                throw new InvalidDataException("The backup has no manifest.");
            }

            HashSet<string> listed = new(StringComparer.Ordinal);
            foreach(BackupManifestFile file in manifest.Files)
            {
                if(!listed.Add(file.RelativePath ?? string.Empty))
                {
                    throw new InvalidDataException(Invariant($"The backup's manifest lists {file.RelativePath} twice."));
                }

                if(!found.TryGetValue(file.RelativePath ?? string.Empty, out BackupManifestFile held))
                {
                    throw new InvalidDataException(Invariant($"The backup's manifest lists {file.RelativePath}, which the backup does not hold."));
                }

                if(held.Size != file.Size || !string.Equals(held.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(Invariant($"The backup's {file.RelativePath} differs from its manifest: {held.Size:N0} bytes, SHA-256 {held.Sha256}, listed ")
                        + Invariant($"as {file.Size:N0} bytes, {file.Sha256}."));
                }
            }

            string extra = found.Keys.FirstOrDefault(path => !listed.Contains(path));
            if(extra != null)
            {
                throw new InvalidDataException(Invariant($"The backup holds {extra}, which its manifest does not list."));
            }

            if(manifest.FileCount != manifest.Files.Count || manifest.TotalBytes != manifest.Files.Sum(file => file.Size))
            {
                throw new InvalidDataException(Invariant($"The backup's manifest counts {manifest.FileCount:N0} files, {manifest.TotalBytes:N0} bytes, but lists {manifest.Files.Count:N0}."));
            }
        }

        /// <summary>
        /// Writes one tar of a backup: its files, then its manifest, keeping count of the bytes its manifest may take, so a split backup can tell whether the next file still fits.
        /// A part cut before the last is closed without its manifest, and opened again to add it once the number of parts is known, so only one part's file is open at a time.
        /// </summary>
        private sealed class PartWriter : IAsyncDisposable
        {
            private readonly string tarPath;

            private readonly BackupManifest manifest;

            private FileStream tarStream;

            private TarWriter writer;

            private long filesBytes;

            private long maxManifestJsonBytes = MaxManifestHeadJsonBytes;

            public PartWriter(string tarPath, DateTime startUtc)
            {
                this.tarPath = tarPath;
                this.manifest = new BackupManifest
                {
                    FormatVersion = ManifestFormatVersion,
                    RunStartUtc = startUtc,
                };

                this.tarStream = new FileStream(tarPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileStreamBufferSize, useAsync: true);
                this.writer = new TarWriter(this.tarStream, TarEntryFormat.Pax, leaveOpen: true);
            }

            /// <summary>
            /// Gets whether a file fits in a part with nothing else but its manifest
            /// </summary>
            public static bool FitsInAPartOfItsOwn(string entryName, long fileBytes, long maxTarBytes)
            {
                return GetMaxEntryBytes(entryName, fileBytes) + GetMaxManifestEntryBytes(MaxManifestHeadJsonBytes + GetMaxManifestFileJsonBytes(entryName)) + TarEndBytes <= maxTarBytes;
            }

            /// <summary>
            /// Gets whether the file still fits in this part, with the part's manifest listing it and the tar's end
            /// </summary>
            public bool HasRoomFor(string entryName, long fileBytes, long maxTarBytes)
            {
                long manifestBytes = GetMaxManifestEntryBytes(this.maxManifestJsonBytes + GetMaxManifestFileJsonBytes(entryName));
                return this.tarStream.Position + GetMaxEntryBytes(entryName, fileBytes) + manifestBytes + TarEndBytes <= maxTarBytes;
            }

            /// <summary>
            /// Writes a cache file into the tar, hashing it as it goes in, and lists it in the manifest
            /// </summary>
            public async Task WriteFileAsync(string sourcePath, FileStream sourceFileStream, string entryName, Action<int> onBytesRead, CancellationToken cancellationToken)
            {
                HashingReadStream hashingStream = new(sourceFileStream, leaveOpen: true, sourceLength: sourceFileStream.Length, onBytesRead: onBytesRead);
                await using(hashingStream.ConfigureAwait(false))
                {
                    PaxTarEntry entry = new(TarEntryType.RegularFile, entryName)
                    {
                        DataStream = hashingStream,
                        ModificationTime = File.GetLastWriteTimeUtc(sourceFileStream.SafeFileHandle),
                    };

                    await this.writer.WriteEntryAsync(entry, cancellationToken).ConfigureAwait(false);
                    this.manifest.Files.Add(new BackupManifestFile
                    {
                        RelativePath = entryName,
                        Size = hashingStream.BytesRead,
                        Sha256 = hashingStream.GetHashHex(),
                    });
                    ++this.manifest.FileCount;
                    this.manifest.TotalBytes += hashingStream.BytesRead;
                    this.maxManifestJsonBytes += GetMaxManifestFileJsonBytes(entryName);
                }
            }

            /// <summary>
            /// Closes the part's file with its files in it and no manifest yet, which <see cref="FinishAsync"/> adds over the end the tar writer wrote, starting where the files end
            /// </summary>
            public async Task CloseAsync(CancellationToken cancellationToken)
            {
                this.filesBytes = this.tarStream.Position;
                await this.writer.DisposeAsync().ConfigureAwait(false);
                this.writer = null;
                await this.tarStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                await this.tarStream.DisposeAsync().ConfigureAwait(false);
                this.tarStream = null;
            }

            /// <summary>
            /// Writes the manifest as the tar's last entry, opening a closed part's file again after its files, ends the tar and flushes it to disk
            /// </summary>
            /// <param name="part">Which part of a split backup the tar is, or <c>null</c> for a backup of one tar</param>
            /// <param name="partCount">How many parts the split backup has, or <c>null</c> for a backup of one tar</param>
            /// <param name="maxTarBytes">The most bytes the tar may take, or 0 for no limit</param>
            /// <param name="cancellationToken">Cancellation token</param>
            /// <returns>The manifest written</returns>
            public async Task<BackupManifest> FinishAsync(int? part, int? partCount, long maxTarBytes, CancellationToken cancellationToken)
            {
                if(this.tarStream == null)
                {
                    this.tarStream = new FileStream(this.tarPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, FileStreamBufferSize, useAsync: true);
                    this.tarStream.Seek(this.filesBytes, SeekOrigin.Begin);
                    this.writer = new TarWriter(this.tarStream, TarEntryFormat.Pax, leaveOpen: true);
                }

                this.manifest.Part = part;
                this.manifest.PartCount = partCount;
                using(MemoryStream manifestStream = new(JsonSerializer.SerializeToUtf8Bytes(this.manifest, ManifestJsonOptions)))
                {
                    PaxTarEntry manifestEntry = new(TarEntryType.RegularFile, ManifestEntryName)
                    {
                        DataStream = manifestStream,
                    };

                    await this.writer.WriteEntryAsync(manifestEntry, cancellationToken).ConfigureAwait(false);
                }

                await this.writer.DisposeAsync().ConfigureAwait(false);
                this.writer = null;
                await this.tarStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                this.tarStream.Flush(flushToDisk: true);
                if(maxTarBytes > 0 && this.tarStream.Length > maxTarBytes)
                {
                    // the room each file was given is an upper bound, so this is a bug
                    throw new InvalidOperationException(Invariant($"Part {part} of the backup came to {this.tarStream.Length:N0} bytes, more than MaxTarBytes ({maxTarBytes:N0})."));
                }

                return this.manifest;
            }

            public async ValueTask DisposeAsync()
            {
                if(this.writer != null)
                {
                    await this.writer.DisposeAsync().ConfigureAwait(false);
                    this.writer = null;
                }

                if(this.tarStream != null)
                {
                    await this.tarStream.DisposeAsync().ConfigureAwait(false);
                    this.tarStream = null;
                }
            }

            /// <summary>
            /// Gets the most a file's entry takes: its header, its PAX extended header with its name and times, and its data padded to a block
            /// </summary>
            private static long GetMaxEntryBytes(string entryName, long fileBytes)
            {
                return TarBlockBytes + RoundUpToTarBlock(Encoding.UTF8.GetByteCount(entryName) + MaxPaxRecordBytes) + TarBlockBytes + RoundUpToTarBlock(fileBytes);
            }

            private static long GetMaxManifestEntryBytes(long manifestJsonBytes)
            {
                return GetMaxEntryBytes(ManifestEntryName, manifestJsonBytes);
            }

            private static long GetMaxManifestFileJsonBytes(string entryName)
            {
                return MaxManifestFileJsonBytes + JsonEncodedText.Encode(entryName).EncodedUtf8Bytes.Length;
            }
        }
    }
}
