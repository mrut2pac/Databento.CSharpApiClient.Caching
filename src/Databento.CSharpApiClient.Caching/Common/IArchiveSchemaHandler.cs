using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Compaction;
using Databento.CSharpApiClient.Caching.Export;
using Databento.CSharpApiClient.Caching.Unpack;
using Databento.CSharpApiClient.Caching.Verify;

namespace Databento.CSharpApiClient.Caching.Common
{
    /// <summary>
    /// How a compaction run reads the day files of one Databento schema and writes its archive files, and an unpack run turns them back
    /// </summary>
    internal interface IArchiveSchemaHandler
    {
        /// <summary>
        /// Gets the Databento schema, e.g. <c>cbbo-1m</c>.
        /// </summary>
        string Schema { get; }

        /// <summary>
        /// Builds the next version of one archive file of the schema
        /// </summary>
        /// <param name="request">The file and its day files</param>
        /// <param name="run">What the run's groups share</param>
        /// <param name="cancellationToken">Cancellation token</param>
        Task CompactAsync(ArchiveGroupRequest request, CompactionRun run, CancellationToken cancellationToken);

        /// <summary>
        /// Writes one archive version of the schema back as day files, then retires it
        /// </summary>
        /// <param name="request">The version and its group-month</param>
        /// <param name="run">What the run's groups share</param>
        /// <param name="cancellationToken">Cancellation token</param>
        Task UnpackAsync(ArchiveUnpackRequest request, UnpackRun run, CancellationToken cancellationToken);

        /// <summary>
        /// Exports one group-month of an export's snapshot to its Parquet files
        /// </summary>
        /// <param name="groupMonth">The group-month as the snapshot listed it</param>
        /// <param name="run">What the export's group-months share</param>
        /// <param name="cancellationToken">Cancellation token</param>
        Task ExportAsync(ExportGroupMonth groupMonth, ExportRun run, CancellationToken cancellationToken);

        /// <summary>
        /// Reads one month folder of the schema for a verify run, adding what it finds to the run's report
        /// </summary>
        /// <param name="folder">The month folder</param>
        /// <param name="run">What the run's month folders share</param>
        /// <param name="cancellationToken">Cancellation token</param>
        Task VerifyAsync(MonthFolder folder, VerifyRun run, CancellationToken cancellationToken);

        /// <summary>
        /// Opens an archive file of the schema and reads its index
        /// </summary>
        /// <param name="path">Full path of the file</param>
        /// <param name="cancellationToken">Cancellation token, which ends a wait while another handle holds the file</param>
        /// <returns>The file's index</returns>
        Task<ArchiveIndex> ReadArchiveIndexAsync(string path, CancellationToken cancellationToken);
    }
}
