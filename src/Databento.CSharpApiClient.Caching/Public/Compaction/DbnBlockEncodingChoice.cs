namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Which encoding a <see cref="ArchiveFormat.DbnPack"/> file's slice blocks are written in. A read decodes a block of either encoding, as its first byte names it, so files written
    /// under any choice give back the same records; the choice decides each block's size, the time to write it and the time to decode it.
    /// </summary>
    public enum DbnBlockEncodingChoice
    {
        /// <summary>
        /// Each 8-byte word of the records transformed by the schema's transform, the bytes shuffled, then zstd-compressed, the default for every schema but statistics; records not all of one
        /// size of 8-byte words, which no schema writes, are compressed as they are. On real days of quotes it came within 0.01 % of <see cref="Smallest"/>'s size in 40 to 50 % of its encoding time.
        /// </summary>
        WordTransformShuffleZstd = 0,

        /// <summary>
        /// Each slice encoded both ways, the smaller block kept: no block is larger than under either other choice, for the time of encoding every slice twice.
        /// Plain zstd is the smaller only for a slice of a record or a few.
        /// </summary>
        Smallest = 1,

        /// <summary>
        /// The records zstd-compressed as they are, as day files hold them: the default for statistics, whose symbol-days mostly hold a record or a few.
        /// </summary>
        ZstdOnly = 2,
    }
}
