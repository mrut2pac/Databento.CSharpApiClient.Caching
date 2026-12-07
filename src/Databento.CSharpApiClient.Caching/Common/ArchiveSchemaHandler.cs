using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Compaction;
using Databento.CSharpApiClient.Caching.Export;
using Databento.CSharpApiClient.Caching.Unpack;
using Databento.CSharpApiClient.Caching.Verify;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Common
{
    /// <summary>
    /// A Databento schema as a compaction run sees it: its archive columns and its day files
    /// </summary>
    /// <typeparam name="TSource">Record interface</typeparam>
    /// <typeparam name="TRecord">Record type day files and archive reads give</typeparam>
    internal sealed class ArchiveSchemaHandler<TSource, TRecord> : IArchiveSchemaHandler
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        public ArchiveSchemaHandler(DayFileFormat<TSource, TRecord> dayFileFormat)
        {
            this.DayFileFormat = dayFileFormat;
        }

        public string Schema => this.DayFileFormat.Schema;

        /// <summary>
        /// Gets the schema's day files.
        /// </summary>
        public DayFileFormat<TSource, TRecord> DayFileFormat { get; }

        /// <summary>
        /// Gets the archive columns of the schema.
        /// </summary>
        public ArchiveRecordSchema<TSource, TRecord> RecordSchema => this.DayFileFormat.RecordSchema;

        public Task CompactAsync(ArchiveGroupRequest request, CompactionRun run, CancellationToken cancellationToken)
        {
            return new ArchiveGroupCompaction<TSource, TRecord>(this, request, run).RunAsync(cancellationToken);
        }

        public Task UnpackAsync(ArchiveUnpackRequest request, UnpackRun run, CancellationToken cancellationToken)
        {
            return new ArchiveGroupUnpacking<TSource, TRecord>(this, request, run).RunAsync(cancellationToken);
        }

        public Task ExportAsync(ExportGroupMonth groupMonth, ExportRun run, CancellationToken cancellationToken)
        {
            return new ArchiveGroupExport<TSource, TRecord>(this, groupMonth, run).RunAsync(cancellationToken);
        }

        public Task VerifyAsync(MonthFolder folder, VerifyRun run, CancellationToken cancellationToken)
        {
            return new MonthFolderVerification<TSource, TRecord>(this, folder, run).RunAsync(cancellationToken);
        }

        public async Task<ArchiveIndex> ReadArchiveIndexAsync(string path, CancellationToken cancellationToken)
        {
            IArchiveFileReader<TRecord> reader = await ArchiveFileOpener.OpenAsync(path, this.DayFileFormat, cancellationToken: cancellationToken).ConfigureAwait(false);
            await using(reader.ConfigureAwait(false))
            {
                return reader.Index;
            }
        }
    }
}
