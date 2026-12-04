using System;
using System.IO.Compression;

using Parquet;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// How an export writes its Parquet files: rows per row group, and the columns' compression and its level
    /// </summary>
    internal sealed record ExportParquetSettings(int RowGroupSize, ExportCompression Compression, CompressionLevel CompressionLevel)
    {
        /// <summary>
        /// Gets the Parquet.Net writer options of these settings
        /// </summary>
        public ParquetOptions ToParquetOptions()
        {
            return new ParquetOptions
            {
                CompressionMethod = this.Compression switch
                {
                    ExportCompression.Zstd => CompressionMethod.Zstd,
                    ExportCompression.Snappy => CompressionMethod.Snappy,
                    ExportCompression.Gzip => CompressionMethod.Gzip,
                    ExportCompression.None => CompressionMethod.None,
                    _ => throw new ArgumentOutOfRangeException(nameof(this.Compression), this.Compression, "No such compression."),
                },
                CompressionLevel = this.CompressionLevel,
            };
        }
    }
}
