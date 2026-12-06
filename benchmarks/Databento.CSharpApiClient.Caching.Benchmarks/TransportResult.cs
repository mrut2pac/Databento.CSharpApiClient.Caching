using System.Collections.Generic;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// What the transport step measured for one shape of response of one dataset and schema
    /// </summary>
    internal sealed class TransportResult
    {
        /// <summary>
        /// Gets or sets the dataset, e.g. <c>OPRA.PILLAR</c>.
        /// </summary>
        public string Dataset { get; set; }

        /// <summary>
        /// Gets or sets the schema, e.g. <c>cbbo-1m</c>.
        /// </summary>
        public string Schema { get; set; }

        /// <summary>
        /// Gets or sets the shape of the responses: <c>day</c>, <c>month</c> or <c>chain</c> (see <see cref="TransportShape"/>).
        /// </summary>
        public string Shape { get; set; }

        /// <summary>
        /// Gets or sets the number of responses.
        /// </summary>
        public int Responses { get; set; }

        /// <summary>
        /// Gets or sets the fewest symbol-days a response held: days of a month, or contracts of a chain.
        /// </summary>
        public int MinSymbolDays { get; set; }

        /// <summary>
        /// Gets or sets the most symbol-days a response held.
        /// </summary>
        public int MaxSymbolDays { get; set; }

        /// <summary>
        /// Gets or sets the records of all the responses.
        /// </summary>
        public long Records { get; set; }

        /// <summary>
        /// Gets or sets the bytes of those records, uncompressed.
        /// </summary>
        public long RecordBytes { get; set; }

        /// <summary>
        /// Gets or sets each encoding's figures: a stream at each zstd level, then the blocks under each encoding choice.
        /// </summary>
        public List<TransportEncodingResult> Encodings { get; set; } = new List<TransportEncodingResult>();
    }

    /// <summary>
    /// What one encoding of a shape's responses took, all the responses together, on one core
    /// </summary>
    internal sealed class TransportEncodingResult
    {
        /// <summary>
        /// Gets or sets the encoding: <c>zstd 3</c> for a stream at that level, <c>DbnBlock ZstdOnly</c> for blocks under that <see cref="DbnBlockEncodingChoice"/>,
        /// or <c>DbnBlock stored</c> for the blocks compaction wrote, sent as they are; their <see cref="EncodeMs"/> is the server's time to read them from disk.
        /// </summary>
        public string Encoding { get; set; }

        /// <summary>
        /// Gets or sets the bytes sent.
        /// </summary>
        public long Bytes { get; set; }

        /// <summary>
        /// Gets or sets the time the server took to encode them, milliseconds.
        /// </summary>
        public double EncodeMs { get; set; }

        /// <summary>
        /// Gets or sets the time the client took to decode them back to DBN records, milliseconds.
        /// </summary>
        public double DecodeMs { get; set; }

        /// <summary>
        /// Gets or sets the blocks sent; 0 for a stream.
        /// </summary>
        public long Blocks { get; set; }

        /// <summary>
        /// Gets or sets how many of those blocks were in plain zstd, encoding 0.
        /// </summary>
        public long ZstdBlocks { get; set; }

        /// <summary>
        /// Gets or sets the bytes of the records the client decoded and dropped as outside the window asked for; 0 but for stored blocks.
        /// </summary>
        public long ExcessRecordBytes { get; set; }

        /// <summary>
        /// Gets or sets the bytes of the records the client kept from the stored blocks, those of the responses they sent; 0 but for stored blocks, and in results written before it.
        /// </summary>
        public long KeptRecordBytes { get; set; }

        /// <summary>
        /// Gets or sets the responses this encoding could not send, left out of its figures; for stored blocks, a response a symbol-day of which is in no DbnPack file of the cache.
        /// </summary>
        public int SkippedResponses { get; set; }
    }
}
