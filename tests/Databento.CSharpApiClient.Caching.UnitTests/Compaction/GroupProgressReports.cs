using System.Collections.Generic;
using System.Linq;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    /// <summary>
    /// The reports a compaction or an unpack tells as each group starts, without those it tells as each finishes
    /// </summary>
    internal static class GroupProgressReports
    {
        public static IReadOnlyList<ArchiveCompactionProgress> Started(this FakeProgress<ArchiveCompactionProgress> progress)
        {
            return progress.Reports.Where(report => !report.GroupEnded).ToList();
        }

        public static IReadOnlyList<ArchiveUnpackProgress> Started(this FakeProgress<ArchiveUnpackProgress> progress)
        {
            return progress.Reports.Where(report => !report.GroupEnded).ToList();
        }
    }
}
