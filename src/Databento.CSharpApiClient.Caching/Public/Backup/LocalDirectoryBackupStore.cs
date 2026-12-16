using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Backup;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Keeps the backups in a local folder as <c>&lt;name&gt;.tar</c> with its hash in <c>&lt;name&gt;.tar.sha256</c>, in the format <c>sha256sum -c</c> checks, and a split backup as
    /// <c>&lt;name&gt;.part001of003.tar</c>, <c>&lt;name&gt;.part002of003.tar</c> and on, named with how many parts there are, each beside its own hash. Each tar comes in under a
    /// <c>.partial</c> name, which is never listed, and is renamed once whole, part 1 last; a backup is listed once its first tar is there, so the folder (which a sync tool may watch)
    /// only ever lists a finished backup. A delete removes the first tar first. The staging folder may be on another volume, where the tars are copied in rather than moved.
    /// </summary>
    public sealed class LocalDirectoryBackupStore : IBackupStore
    {
        private const string TarExtension = ".tar";

        private const string HashExtension = ".sha256";

        private const string PartialExtension = ".partial";

        private const string PartInfix = ".part";

        private const string PartCountInfix = "of";

        /// <summary>
        /// Length of a backup's name, <c>yyyyMMddTHHmmss</c>, which starts the names of its files
        /// </summary>
        private const int BackupNameLength = 15;

        private readonly string folder;

        /// <summary>
        /// Creates a store over a folder, which is created when the first backup is put
        /// </summary>
        /// <param name="folder">The folder the backups are kept in</param>
        /// <exception cref="ArgumentException"><paramref name="folder"/> is <c>null</c> or empty</exception>
        public LocalDirectoryBackupStore(string folder)
        {
            ArgumentException.ThrowIfNullOrEmpty(folder);
            this.folder = folder;
        }

        /// <summary>
        /// Gets the folder the backups are kept in.
        /// </summary>
        public string Location => this.folder;

        /// <inheritdoc/>
        [Obsolete("Use PutAsync(name, parts, cancellationToken). PutAsync(name, tarPath, sha256, cancellationToken) is removed in 3.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public Task PutAsync(string name, string tarPath, string sha256, CancellationToken cancellationToken = default)
        {
            ThrowIfNotBackupName(name);
            return this.PutAsync(name, new[] { new BackupPart(tarPath, sha256) }, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task PutAsync(string name, IReadOnlyList<BackupPart> parts, CancellationToken cancellationToken = default)
        {
            ThrowIfNotBackupName(name);
            ArgumentNullException.ThrowIfNull(parts);
            if(parts.Count == 0 || parts.Any(part => part == null))
            {
                throw new ArgumentException("A backup is put as one part or more, none null.", nameof(parts));
            }

            if(this.HoldsFilesOf(name))
            {
                throw new IOException(Invariant($"{this.folder} already holds a backup named {name}."));
            }

            Directory.CreateDirectory(this.folder);

            // what this put created, deleted again on a failure; the first part's tar comes last, so the backup is not listed before then
            List<string> createdPaths = new();
            try
            {
                for(int partNumber = parts.Count; partNumber >= 1; --partNumber)
                {
                    BackupPart part = parts[partNumber - 1];
                    string tarTarget = this.GetTarPath(name, partNumber, parts.Count);
                    string hashTarget = tarTarget + HashExtension;
                    string partialTarPath = tarTarget + PartialExtension;

                    // a partial file a stopped put left is this name's, so it is replaced
                    bool sameVolume = string.Equals(Path.GetPathRoot(Path.GetFullPath(part.TarPath)), Path.GetPathRoot(Path.GetFullPath(this.folder)), StringComparison.OrdinalIgnoreCase);
                    // listed before the move, as a copy to another volume that fails part way may leave its partial file
                    createdPaths.Add(partialTarPath);
                    File.Move(part.TarPath, partialTarPath, overwrite: true);
                    if(!sameVolume)
                    {
                        // the move was a copy: it is read back and flushed before older backups may be deleted on the strength of it
                        await ThrowIfCopyDiffersAsync(partialTarPath, part.Sha256, cancellationToken).ConfigureAwait(false);
                    }

                    createdPaths.Add(hashTarget);
                    await WriteHashAsync(hashTarget, part.Sha256, Path.GetFileName(tarTarget), cancellationToken).ConfigureAwait(false);
                    File.Move(partialTarPath, tarTarget);
                    createdPaths.Add(tarTarget);
                }
            }
            catch
            {
                foreach(string createdPath in createdPaths)
                {
                    TryDelete(createdPath);
                }

                throw;
            }
        }

        /// <inheritdoc/>
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<string> names = !Directory.Exists(this.folder) ? Array.Empty<string>()
                : Directory.EnumerateFiles(this.folder, "*" + TarExtension)
                    .Select(Path.GetFileName)
                    .Select(GetListedBackupName)
                    .Where(name => name != null)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToList();

            return Task.FromResult(names);
        }

        /// <inheritdoc/>
        /// <exception cref="FileNotFoundException">The folder holds no backup of the name</exception>
        public Task<int> GetPartCountAsync(string name, CancellationToken cancellationToken = default)
        {
            ThrowIfNotBackupName(name);
            return Task.FromResult(this.GetPartCount(name));
        }

        /// <inheritdoc/>
        [Obsolete("Use OpenReadAsync(name, part, cancellationToken). OpenReadAsync(name, cancellationToken) is removed in 3.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public Task<Stream> OpenReadAsync(string name, CancellationToken cancellationToken = default)
        {
            return this.OpenReadAsync(name, 1, cancellationToken);
        }

        /// <inheritdoc/>
        public Task<Stream> OpenReadAsync(string name, int part, CancellationToken cancellationToken = default)
        {
            ThrowIfNotBackupName(name);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(part);
            Stream tarStream = new FileStream(this.GetStoredTarPath(name, part), FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult(tarStream);
        }

        /// <inheritdoc/>
        [Obsolete("Use GetSha256Async(name, part, cancellationToken). GetSha256Async(name, cancellationToken) is removed in 3.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public Task<string> GetSha256Async(string name, CancellationToken cancellationToken = default)
        {
            return this.GetSha256Async(name, 1, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<string> GetSha256Async(string name, int part, CancellationToken cancellationToken = default)
        {
            ThrowIfNotBackupName(name);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(part);

            // "<hash>  <file name>", as sha256sum writes it, or the hash alone
            string line = await File.ReadAllTextAsync(this.GetStoredTarPath(name, part) + HashExtension, Encoding.ASCII, cancellationToken).ConfigureAwait(false);
            return line.Split((char[])null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        }

        /// <inheritdoc/>
        public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
        {
            ThrowIfNotBackupName(name);

            // the first tar first: a hash or a later part left without it is not listed
            string tarPath = this.GetTarPath(name, 1, 1);
            File.Delete(tarPath);
            List<string> partFileNames = this.ListPartFileNames(name);
            foreach(string partFileName in partFileNames.Where(fileName => ParsePartNumber(name, fileName, TarExtension, out _) == 1))
            {
                File.Delete(Path.Combine(this.folder, partFileName));
            }

            File.Delete(tarPath + HashExtension);
            foreach(string partFileName in partFileNames)
            {
                File.Delete(Path.Combine(this.folder, partFileName));
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Gets the backup a tar in the folder is listed as: its own name for the tar of a backup of one tar, the backup's name for a split backup's first part, else <c>null</c>
        /// </summary>
        private static string GetListedBackupName(string fileName)
        {
            if(!fileName.EndsWith(TarExtension, StringComparison.Ordinal) || fileName.Length < BackupNameLength + TarExtension.Length)
            {
                return null;
            }

            string name = fileName[..BackupNameLength];
            if(!BackupName.IsValid(name))
            {
                return null;
            }

            return fileName.Length == BackupNameLength + TarExtension.Length || ParsePartNumber(name, fileName, TarExtension, out _) == 1 ? name : null;
        }

        /// <summary>
        /// Gets the part a file of a split backup holds, from its name <c>&lt;name&gt;.partNNNofMMM</c> and the extension, or 0 when it is no such file
        /// </summary>
        /// <param name="name">The backup's name</param>
        /// <param name="fileName">The file's name</param>
        /// <param name="extension">The extension the file's name ends in</param>
        /// <param name="partCount">Set to the number of parts the name says the backup has, or 0 when it is no such file</param>
        private static int ParsePartNumber(string name, string fileName, string extension, out int partCount)
        {
            partCount = 0;
            string prefix = name + PartInfix;
            if(!fileName.StartsWith(prefix, StringComparison.Ordinal) || !fileName.EndsWith(extension, StringComparison.Ordinal))
            {
                return 0;
            }

            // only the numbers as the store writes them, so a stray file of another spelling is never read as a part
            string[] numbers = fileName[prefix.Length..^extension.Length].Split(PartCountInfix);
            if(numbers.Length != 2 || !TryParsePartNumber(numbers[0], out int partNumber) || !TryParsePartNumber(numbers[1], out int statedPartCount)
                || statedPartCount < 2 || partNumber > statedPartCount)
            {
                return 0;
            }

            partCount = statedPartCount;
            return partNumber;
        }

        /// <summary>
        /// Parses a number of a part's file name, which is written with three digits at least and no more than it needs
        /// </summary>
        private static bool TryParsePartNumber(string digits, out int number)
        {
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0
                && string.Equals(digits, number.ToString("000", CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        private static void ThrowIfNotBackupName(string name)
        {
            if(!BackupName.IsValid(name))
            {
                throw new ArgumentException(Invariant($"{name} is not a backup's name (yyyyMMddTHHmmss, UTC)."), nameof(name));
            }
        }

        private static async Task ThrowIfCopyDiffersAsync(string path, string sha256, CancellationToken cancellationToken)
        {
            FileStream copiedTarStream = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using(copiedTarStream.ConfigureAwait(false))
            {
                string copiedSha256;
                using(HashingReadStream hashingStream = new(copiedTarStream, leaveOpen: true))
                {
                    await hashingStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
                    copiedSha256 = hashingStream.GetHashHex();
                }

                if(!string.Equals(copiedSha256, sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException(Invariant($"The copy of the backup in {path} has SHA-256 {copiedSha256}, not {sha256}."));
                }

                copiedTarStream.Flush(flushToDisk: true);
            }
        }

        /// <summary>
        /// Writes the hash file as <c>sha256sum</c> does, <c>&lt;hash&gt; &lt;file name&gt;</c> and a line feed, so <c>sha256sum -c</c> checks the tar beside it
        /// </summary>
        private static async Task WriteHashAsync(string path, string sha256, string tarFileName, CancellationToken cancellationToken)
        {
            FileStream hashFileStream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await using(hashFileStream.ConfigureAwait(false))
            {
                await hashFileStream.WriteAsync(Encoding.ASCII.GetBytes(Invariant($"{sha256.ToLowerInvariant()}  {tarFileName}\n")), cancellationToken).ConfigureAwait(false);
                hashFileStream.Flush(flushToDisk: true);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                // the put's own failure is the one reported; a partial file is never listed, and the next put of the name replaces it
            }
        }

        /// <summary>
        /// Gets where a part of a backup of the given number of parts is kept: <c>&lt;name&gt;.tar</c> for a backup of one tar, else <c>&lt;name&gt;.partNNNofMMM.tar</c>
        /// </summary>
        private string GetTarPath(string name, int part, int partCount)
        {
            return Path.Combine(this.folder, partCount == 1 ? name + TarExtension : Invariant($"{name}{PartInfix}{part:000}{PartCountInfix}{partCount:000}{TarExtension}"));
        }

        /// <summary>
        /// Gets where a part of a backup in the folder is kept, whether the backup is one tar or split
        /// </summary>
        /// <exception cref="FileNotFoundException">The folder holds no backup of the name</exception>
        private string GetStoredTarPath(string name, int part)
        {
            return this.GetTarPath(name, part, this.GetPartCount(name));
        }

        /// <summary>
        /// Gets the number of parts of a backup in the folder: 1 for <c>&lt;name&gt;.tar</c>, else the number its first part's name says, as every part's name does
        /// </summary>
        /// <exception cref="FileNotFoundException">The folder holds no backup of the name</exception>
        private int GetPartCount(string name)
        {
            string tarPath = this.GetTarPath(name, 1, 1);
            if(File.Exists(tarPath))
            {
                return 1;
            }

            foreach(string partFileName in this.ListPartFileNames(name))
            {
                if(ParsePartNumber(name, partFileName, TarExtension, out int partCount) == 1)
                {
                    return partCount;
                }
            }

            throw new FileNotFoundException(Invariant($"{this.folder} holds no backup named {name}."), tarPath);
        }

        /// <summary>
        /// Lists the names of a split backup's files in the folder, its parts' tars and hashes
        /// </summary>
        private List<string> ListPartFileNames(string name)
        {
            return !Directory.Exists(this.folder) ? new List<string>()
                : Directory.EnumerateFiles(this.folder, name + PartInfix + "*")
                    .Select(Path.GetFileName)
                    .Where(fileName => ParsePartNumber(name, fileName, TarExtension, out _) > 0 || ParsePartNumber(name, fileName, TarExtension + HashExtension, out _) > 0)
                    .ToList();
        }

        /// <summary>
        /// Gets whether the folder holds a file of a backup of the name, of one tar or split
        /// </summary>
        private bool HoldsFilesOf(string name)
        {
            string tarPath = this.GetTarPath(name, 1, 1);
            return File.Exists(tarPath) || File.Exists(tarPath + HashExtension) || this.ListPartFileNames(name).Count > 0;
        }
    }
}
