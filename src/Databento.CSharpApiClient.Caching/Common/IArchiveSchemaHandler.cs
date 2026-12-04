using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Compaction;
using Databento.CSharpApiClient.Caching.Export;
using Databento.CSharpApiClient.Caching.Unpack;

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
    }
}
