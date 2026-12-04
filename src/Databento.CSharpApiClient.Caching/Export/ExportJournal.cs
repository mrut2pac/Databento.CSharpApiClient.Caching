using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// <c>.exporting</c>: the files a run writes into its export folder, each added before it is created, so a run stopped by a power
    /// cut leaves a list the next run deletes by, and nothing else. A run holds its journal open with no sharing until it ends, which also
    /// keeps a second run out of the folder. Paths are relative to the folder, with forward slashes; an entry that would reach outside the
    /// folder is never trusted.
    /// </summary>
    internal sealed class ExportJournal : IDisposable
    {
        /// <summary>
        /// The journal's file name, in the export folder
        /// </summary>
        public const string FileName = ".exporting";

        /// <summary>
        /// What a file being written is named until it is complete
        /// </summary>
        public const string TemporarySuffix = ".writing";

        private readonly object writeLock = new();

        private readonly FileStream journalStream;

        private readonly List<string> written = new();

        private ExportJournal(string folder, FileStream journalStream, IReadOnlyList<string> previousRunFiles, bool previousHadBadLines)
        {
            this.Folder = folder;
            this.journalStream = journalStream;
            this.PreviousRunFiles = previousRunFiles;
            this.PreviousHadBadLines = previousHadBadLines;
        }

        /// <summary>
        /// Gets the export folder the journal lists files of, and sits in.
        /// </summary>
        public string Folder { get; }

        /// <summary>
        /// Gets the files a stopped run's journal listed when this one was opened: its whole lines that name a file inside the folder.
        /// </summary>
        public IReadOnlyList<string> PreviousRunFiles { get; }

        /// <summary>
        /// Gets whether the stopped run's journal held a whole line that names no file inside the folder, which no export writes.
        /// </summary>
        public bool PreviousHadBadLines { get; }

        /// <summary>
        /// Gets the files this run listed so far.
        /// </summary>
        public IReadOnlyList<string> Written
        {
            get
            {
                lock(this.writeLock)
                {
                    return this.written.ToArray();
                }
            }
        }

        /// <summary>
        /// Opens a folder's journal, taking the folder for this run, and reads what a stopped run listed in it. A last line with no end
        /// was being written when the run stopped, so its file was never created, and it is passed over.
        /// </summary>
        /// <param name="folder">The export folder, a full path</param>
        /// <param name="createNew">Whether the journal must be new: a folder just claimed</param>
        /// <returns>The journal, emptied of the stopped run's list, which <see cref="PreviousRunFiles"/> keeps</returns>
        /// <exception cref="IOException">Another run holds the journal, or, with <paramref name="createNew"/>, it is there already</exception>
        public static ExportJournal Open(string folder, bool createNew)
        {
            FileStream journalStream = new(Path.Combine(folder, FileName), createNew ? FileMode.CreateNew : FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                byte[] journalBytes = new byte[journalStream.Length];
                journalStream.ReadExactly(journalBytes);
                string[] lines = Encoding.UTF8.GetString(journalBytes).Split('\n');
                List<string> previousRunFiles = new();
                bool hasBadLines = false;

                // the last piece follows the last line end: empty, or a line the stopped run never finished
                foreach(string line in lines.Take(lines.Length - 1).Where(line => line.Length > 0))
                {
                    if(IsInside(folder, line))
                    {
                        previousRunFiles.Add(line);
                    }
                    else
                    {
                        hasBadLines = true;
                    }
                }

                return new ExportJournal(folder, journalStream, previousRunFiles, hasBadLines);
            }
            catch
            {
                journalStream.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Gets whether a path relative to the export folder names a file inside it: not empty, not rooted, no <c>..</c>, <c>.</c> or
        /// empty part, none of <c>\</c>, <c>:</c> or a control character, and inside the folder once made a full path
        /// </summary>
        /// <param name="folder">The export folder, a full path</param>
        /// <param name="relativePath">The path, with forward slashes</param>
        public static bool IsInside(string folder, string relativePath)
        {
            if(string.IsNullOrEmpty(relativePath) || relativePath.Any(character => character == '\\' || character == ':' || char.IsControl(character)) || relativePath.StartsWith('/'))
            {
                return false;
            }

            if(relativePath.Split('/').Any(part => part.Length == 0 || part == "." || part == ".."))
            {
                return false;
            }

            string fullPath = Path.GetFullPath(PathOf(folder, relativePath));
            return fullPath.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Lists what is in the export folder that no export wrote: files not in <paramref name="recognized"/>, folders that hold none of
        /// its files, and any link or junction, whose target an export never reaches. Links are not followed.
        /// </summary>
        /// <param name="folder">The export folder, a full path</param>
        /// <param name="recognized">The export's files, relative to the folder with forward slashes</param>
        /// <param name="comparer">How paths compare</param>
        /// <returns>The paths, relative with forward slashes, in ordinal order</returns>
        public static List<string> FindForeign(string folder, IReadOnlyCollection<string> recognized, StringComparer comparer)
        {
            HashSet<string> files = new(recognized.SelectMany(path => new[] { path, path + TemporarySuffix }).Append(FileName), comparer);
            HashSet<string> folders = new(recognized.SelectMany(AncestorsOf), comparer);
            List<string> foreign = new();
            Stack<DirectoryInfo> pending = new();
            pending.Push(new DirectoryInfo(folder));
            while(pending.Count > 0)
            {
                foreach(FileSystemInfo entry in pending.Pop().EnumerateFileSystemInfos())
                {
                    string relativePath = RelativePathOf(folder, entry.FullName);
                    if(entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.LinkTarget != null)
                    {
                        foreign.Add(relativePath);
                    }
                    else if(entry is DirectoryInfo directory)
                    {
                        if(folders.Contains(relativePath))
                        {
                            pending.Push(directory);
                        }
                        else
                        {
                            foreign.Add(relativePath);
                        }
                    }
                    else if(!files.Contains(relativePath))
                    {
                        foreign.Add(relativePath);
                    }
                }
            }

            foreign.Sort(StringComparer.Ordinal);
            return foreign;
        }

        /// <summary>
        /// Deletes the files listed that name a file inside the folder, each with its temporary name, then the folders this left empty, up
        /// to the export folder; a file not there is passed over, and so is an entry that names no file inside the folder.
        /// </summary>
        /// <param name="folder">The export folder, a full path</param>
        /// <param name="relativePaths">Files relative to the folder, with forward slashes</param>
        /// <exception cref="IOException">A file cannot be deleted, such as one held open</exception>
        /// <exception cref="InvalidOperationException">A folder on the way to a file is a link or junction</exception>
        public static void DeleteFiles(string folder, IEnumerable<string> relativePaths)
        {
            HashSet<string> parents = new(StringComparer.Ordinal);
            foreach(string relativePath in relativePaths.Where(path => IsInside(folder, path)))
            {
                // a link on the way would take the delete outside the folder
                string link = AncestorsOf(relativePath)
                    .Select(ancestor => PathOf(folder, ancestor))
                    .FirstOrDefault(
                        directory => Directory.Exists(directory) && (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) || new DirectoryInfo(directory).LinkTarget != null));
                if(link != null)
                {
                    throw new InvalidOperationException(Invariant($"{link} is a link, which an export never writes, so nothing under it is deleted."));
                }

                string path = PathOf(folder, relativePath);
                try
                {
                    File.Delete(path);
                    File.Delete(path + TemporarySuffix);
                }
                catch(DirectoryNotFoundException)
                {
                    // the file was already deleted along with its folder, as after a left-out file or a delete stopped part way, so
                    // only its journal line is left; any other failure still throws, so the journal is kept
                }

                parents.UnionWith(AncestorsOf(relativePath));
            }

            // deepest first, so a folder emptied by deleting its last subfolder goes too
            foreach(string parent in parents.OrderByDescending(parent => parent.Count(character => character == '/')))
            {
                string directory = PathOf(folder, parent);
                if(Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
        }

        /// <summary>
        /// Gets a file's full path from its path relative to the export folder
        /// </summary>
        public static string PathOf(string folder, string relativePath)
        {
            return Path.Combine(folder, relativePath.Replace('/', Path.DirectorySeparatorChar));
        }

        /// <summary>
        /// Gets a file's path relative to the export folder, with forward slashes
        /// </summary>
        public static string RelativePathOf(string folder, string path)
        {
            return Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/');
        }

        /// <summary>
        /// Lists a file before it is created, on disk at once, so a power cut cannot leave the file without its line
        /// </summary>
        /// <param name="relativePath">The file relative to the export folder, with forward slashes</param>
        public void Add(string relativePath)
        {
            byte[] lineBytes = Encoding.UTF8.GetBytes(relativePath + "\n");
            lock(this.writeLock)
            {
                this.journalStream.Write(lineBytes);
                this.journalStream.Flush(flushToDisk: true);
                this.written.Add(relativePath);
            }
        }

        /// <summary>
        /// Lists files about to be deleted, on disk at once, so a run stopped while it deletes them leaves the next run a list of every
        /// one, the ones already gone included
        /// </summary>
        /// <param name="relativePaths">The files relative to the export folder, with forward slashes</param>
        public void AddPendingDeletes(IEnumerable<string> relativePaths)
        {
            byte[] linesBytes = Encoding.UTF8.GetBytes(string.Concat(relativePaths.Select(path => path + "\n")));
            lock(this.writeLock)
            {
                this.journalStream.Write(linesBytes);
                this.journalStream.Flush(flushToDisk: true);
            }
        }

        /// <summary>
        /// Empties the journal, once the stopped run's files are deleted
        /// </summary>
        public void Clear()
        {
            lock(this.writeLock)
            {
                this.journalStream.SetLength(0);
                this.journalStream.Flush(flushToDisk: true);
            }
        }

        /// <summary>
        /// Closes the journal and deletes it
        /// </summary>
        public void CloseAndDelete()
        {
            this.journalStream.Dispose();
            File.Delete(Path.Combine(this.Folder, FileName));
        }

        public void Dispose()
        {
            this.journalStream.Dispose();
        }

        /// <summary>
        /// The folders a file is in, relative to the export folder: <c>a/b/c.parquet</c> is in <c>a/b</c> and <c>a</c>
        /// </summary>
        private static IEnumerable<string> AncestorsOf(string relativePath)
        {
            for(int end = relativePath.LastIndexOf('/'); end > 0; end = relativePath.LastIndexOf('/', end - 1))
            {
                yield return relativePath[..end];
            }
        }
    }
}
