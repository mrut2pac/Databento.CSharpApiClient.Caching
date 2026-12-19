using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Common;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Verify
{
    /// <summary>
    /// Reads one month folder of a schema for a verify run: each day file in its day folders, and the full file and delta of each group's current archive version, the files the cache
    /// serves. A full run decodes every symbol-day and checks that its records are of its symbol and day, and that an archive day holds as many records as its index says;
    /// a counts-only run reads each day file's zstd frame header and opens each archive file, which reads its index.
    /// </summary>
    /// <typeparam name="TSource">Record interface</typeparam>
    /// <typeparam name="TRecord">Record type day files and archive reads give</typeparam>
    internal sealed class MonthFolderVerification<TSource, TRecord>
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        private readonly ArchiveSchemaHandler<TSource, TRecord> handler;

        private readonly MonthFolder folder;

        private readonly VerifyRun run;

        public MonthFolderVerification(ArchiveSchemaHandler<TSource, TRecord> handler, MonthFolder folder, VerifyRun run)
        {
            this.handler = handler;
            this.folder = folder;
            this.run = run;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            await this.VerifyDayFilesAsync(cancellationToken).ConfigureAwait(false);
            await this.VerifyArchiveFilesAsync(cancellationToken).ConfigureAwait(false);
        }

        private string GetRelativePath(string path)
        {
            return Path.GetRelativePath(this.run.Options.CacheRoot, path);
        }

        private async Task VerifyDayFilesAsync(CancellationToken cancellationToken)
        {
            // versions before 1.7.0 wrote their JSON day files into the month folder
            this.run.Report.AddLegacyFilesIgnored(Directory.EnumerateFiles(this.folder.DirectoryPath, "*" + DayFileName.LegacyJsonExtension).LongCount());

            foreach(string dayDirectory in Directory.EnumerateDirectories(this.folder.DirectoryPath).Order(StringComparer.Ordinal))
            {
                string dayName = Path.GetFileName(dayDirectory);
                if(dayName.Length != 2 || !int.TryParse(dayName, NumberStyles.None, CultureInfo.InvariantCulture, out int dayOfMonth))
                {
                    continue;
                }

                foreach(string path in Directory.EnumerateFiles(dayDirectory).Order(StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if(path.EndsWith(DayFileName.LegacyJsonExtension, StringComparison.Ordinal))
                    {
                        this.run.Report.AddLegacyFilesIgnored(1);
                    }
                    else if(DayFileName.IsDayFile(path))
                    {
                        await this.VerifyDayFileAsync(path, dayOfMonth, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        private async Task VerifyDayFileAsync(string path, int dayOfMonth, CancellationToken cancellationToken)
        {
            if(!DayFileName.TryParse(Path.GetFileName(path), this.run.Cutoff, out string symbol, out DateTime date))
            {
                this.run.Report.DayFileChecked();
                this.Fail(CacheVerifyFileKind.DayFile, path, Invariant($"its name is no day file's of a cache cut by {this.run.Cutoff} days."));
                return;
            }

            if(!this.run.IsInRange(date))
            {
                return;
            }

            this.run.Report.DayFileChecked();
            if(date.Year != this.folder.Month.Year || date.Month != this.folder.Month.Month || date.Day != dayOfMonth)
            {
                this.Fail(CacheVerifyFileKind.DayFile, path, Invariant($"it is of {date:yyyy-MM-dd} but in the folder of another day, where the cache never looks for it."));
                return;
            }

            try
            {
                if(this.run.Options.CountsOnly)
                {
                    string problem = DbnDayFile.IsDbnDayFilePath(path)
                        ? await DbnDayFile.FindIndexProblemAsync(path, this.handler.DayFileFormat, cancellationToken).ConfigureAwait(false)
                        : await ReadFrameHeaderProblemAsync(path, cancellationToken).ConfigureAwait(false);
                    if(problem != null)
                    {
                        this.Fail(CacheVerifyFileKind.DayFile, path, problem);
                    }

                    return;
                }

                // an order-book day file is checked a slice at a time, as its day may be larger than memory holds
                int recordCount = 0;
                await foreach(TRecord[] records in this.ReadDayFileAsync(path, cancellationToken).ConfigureAwait(false))
                {
                    string recordProblem = this.FindRecordProblem(records, symbol, date);
                    if(recordProblem != null)
                    {
                        this.Fail(CacheVerifyFileKind.DayFile, path, recordProblem);
                        return;
                    }

                    recordCount += records.Length;
                }

                this.run.Report.SymbolDayChecked(recordCount);
            }
            catch(Exception ex) when(ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                // replaced by a client between the listing and the read, as a bypass download does: the new file is whole, being renamed into place
            }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {
                this.Fail(CacheVerifyFileKind.DayFile, path, ex.Message);
            }
        }

        /// <summary>
        /// Reads a day file's records: an order-book day file's a slice at a time, a <c>.dbn.zst</c>'s whole
        /// </summary>
        private async IAsyncEnumerable<TRecord[]> ReadDayFileAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if(DbnDayFile.IsDbnDayFilePath(path))
            {
                await foreach(TRecord[] records in DbnDayFile.ReadSlicesAsync(path, this.handler.DayFileFormat, null, cancellationToken).ConfigureAwait(false))
                {
                    yield return records;
                }

                yield break;
            }

            yield return await DayFile.ReadAsync(path, this.handler.DayFileFormat, cancellationToken).ConfigureAwait(false);
        }

        private static async Task<string> ReadFrameHeaderProblemAsync(string path, CancellationToken cancellationToken)
        {
            FileStream dayFileStream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
            await using(dayFileStream.ConfigureAwait(false))
            {
                byte[] headerBytes = new byte[ZstdFrame.MaxHeaderLength];
                int headerLength = await dayFileStream.ReadAtLeastAsync(headerBytes, headerBytes.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                return ZstdFrame.StartsFrame(headerBytes.AsSpan(0, headerLength)) ? null : "it starts no zstd frame.";
            }
        }

        /// <summary>
        /// Finds the first record not of the symbol-day: of another symbol, or with a filter time outside the UTC day
        /// </summary>
        /// <returns>What is wrong, or <c>null</c> when every record is of the symbol-day</returns>
        private string FindRecordProblem(IReadOnlyList<TRecord> records, string symbol, DateTime date)
        {
            DateTime dayEnd = date.AddDays(1);
            foreach(TRecord record in records)
            {
                if(record.Symbol != null && !string.Equals(record.Symbol, symbol, StringComparison.Ordinal))
                {
                    return Invariant($"it holds a record of {record.Symbol}, not {symbol}.");
                }

                DateTime? filterTime = this.handler.DayFileFormat.GetFilterTime(record);
                if(filterTime.HasValue && (filterTime.Value < date || filterTime.Value >= dayEnd))
                {
                    return Invariant($"it holds a record of {filterTime.Value:yyyy-MM-dd HH:mm:ss.fffffff} UTC, outside {date:yyyy-MM-dd}.");
                }
            }

            return null;
        }

        private async Task VerifyArchiveFilesAsync(CancellationToken cancellationToken)
        {
            if(!this.run.IsMonthInRange(this.folder.Month))
            {
                return;
            }

            string[] archiveFilePaths = ArchiveFileName.ListArchiveFiles(this.folder.DirectoryPath);
            HashSet<string> groups = new(StringComparer.Ordinal);
            foreach(string archiveFilePath in archiveFilePaths)
            {
                string fileName = Path.GetFileName(archiveFilePath);
                if(ArchiveFileName.TryParseGroup(fileName, this.folder.Dataset, this.handler.Schema, this.folder.Month.Year, this.folder.Month.Month, this.run.Cutoff, out string group))
                {
                    groups.Add(group);
                }
            }

            foreach(string group in groups.Order(StringComparer.Ordinal))
            {
                string prefix = ArchiveFileName.GetSearchPrefix(this.folder.Dataset, this.handler.Schema, group, this.folder.Month.Year, this.folder.Month.Month, this.run.Cutoff);
                ArchiveVersion version = ArchiveFileName.FindCurrentVersion(archiveFilePaths, prefix);
                if(version == null)
                {
                    continue;
                }

                foreach(string path in version.Paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await this.VerifyArchiveFileAsync(path, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task VerifyArchiveFileAsync(string path, CancellationToken cancellationToken)
        {
            this.run.Report.ArchiveFileChecked();
            IArchiveFileReader<TRecord> reader;
            try
            {
                reader = await ArchiveFileOpener.OpenAsync(path, this.handler.DayFileFormat, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {
                this.Fail(CacheVerifyFileKind.ArchiveFile, path, ex.Message);
                return;
            }

            await using(reader.ConfigureAwait(false))
            {
                if(this.run.Options.CountsOnly)
                {
                    return;
                }

                foreach(ArchiveIndexEntry entry in reader.Index.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DateTime date = new(this.folder.Month.Year, this.folder.Month.Month, entry.Day);
                    if(this.run.IsInRange(date))
                    {
                        await this.VerifyArchiveDayAsync(reader, entry, date, path).ConfigureAwait(false);
                    }
                }
            }
        }

        private async Task VerifyArchiveDayAsync(IArchiveFileReader<TRecord> reader, ArchiveIndexEntry entry, DateTime date, string path)
        {
            string symbolDay = Invariant($"{entry.Symbol} {date:yyyy-MM-dd}");
            try
            {
                TRecord[] records = await reader.ReadSymbolDayAsync(entry.Symbol, date).ConfigureAwait(false);
                if(records == null)
                {
                    this.Fail(CacheVerifyFileKind.ArchiveFile, path, Invariant($"{symbolDay}: its index lists the day, but the file does not hold it."));
                    return;
                }

                if(records.Length != entry.RecordCount)
                {
                    this.Fail(CacheVerifyFileKind.ArchiveFile, path, Invariant($"{symbolDay}: {records.Length:N0} records read where its index says {entry.RecordCount:N0}."));
                    return;
                }

                string recordProblem = this.FindRecordProblem(records, entry.Symbol, date);
                if(recordProblem != null)
                {
                    this.Fail(CacheVerifyFileKind.ArchiveFile, path, Invariant($"{symbolDay}: {recordProblem}"));
                    return;
                }

                this.run.Report.SymbolDayChecked(records.Length);
            }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {
                this.Fail(CacheVerifyFileKind.ArchiveFile, path, Invariant($"{symbolDay}: {ex.Message}"));
            }
        }

        private void Fail(CacheVerifyFileKind fileKind, string path, string error)
        {
            string relativePath = this.GetRelativePath(path);
            this.run.Report.Fail(fileKind, relativePath, error);
            this.run.Options.Logger.VerifyFileFailed(relativePath, error);
        }
    }
}
