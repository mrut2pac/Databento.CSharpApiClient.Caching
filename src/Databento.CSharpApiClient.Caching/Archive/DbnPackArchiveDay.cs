using System;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// A symbol-day for <see cref="DbnPackArchive"/> to write: its records, to encode, or the blocks of an archive file that holds it, to
    /// copy as they are
    /// </summary>
    /// <typeparam name="TSource">Record interface</typeparam>
    internal sealed class DbnPackArchiveDay<TSource>
        where TSource : class, IRecord
    {
        private DbnPackArchiveDay(string symbol, DateTime date, ArchiveSymbolDay<TSource> encodedDay, DbnPackDay copiedBlocks, DbnPackSliceLength copiedSliceLength, int recordCount)
        {
            this.CopiedSliceLength = copiedSliceLength;
            this.Symbol = symbol;
            this.Date = date.Date;
            this.EncodedDay = encodedDay;
            this.CopiedBlocks = copiedBlocks;
            this.RecordCount = recordCount;
        }

        /// <summary>
        /// Gets the Databento raw symbol.
        /// </summary>
        public string Symbol { get; }

        /// <summary>
        /// Gets the UTC day.
        /// </summary>
        public DateTime Date { get; }

        /// <summary>
        /// Gets the day to encode, with its records; <c>null</c> for a copied day.
        /// </summary>
        public ArchiveSymbolDay<TSource> EncodedDay { get; }

        /// <summary>
        /// Gets the records to encode; <c>null</c> for a copied day.
        /// </summary>
        public TSource[] Records => this.EncodedDay?.Records;

        /// <summary>
        /// Gets the blocks to copy; <c>null</c> for a day to encode.
        /// </summary>
        public DbnPackDay CopiedBlocks { get; }

        /// <summary>
        /// Gets the slice length of the file the blocks were copied from; 0 for a day to encode.
        /// </summary>
        public DbnPackSliceLength CopiedSliceLength { get; }

        /// <summary>
        /// Gets how many records the day holds: its records, or its slices' counts.
        /// </summary>
        public int RecordCount { get; }

        /// <summary>
        /// Gets a day to encode from its records
        /// </summary>
        public static DbnPackArchiveDay<TSource> Encoded(ArchiveSymbolDay<TSource> symbolDay)
        {
            ArgumentNullException.ThrowIfNull(symbolDay);
            return new DbnPackArchiveDay<TSource>(symbolDay.Symbol, symbolDay.Date, symbolDay, null, 0, symbolDay.Records.Length);
        }

        /// <summary>
        /// Gets a day to copy as its blocks, read from another file of the same schema, whose slices are of the length given
        /// </summary>
        /// <exception cref="ArgumentException">The blocks are of another symbol-day</exception>
        public static DbnPackArchiveDay<TSource> Copied(string symbol, DateTime date, DbnPackDay blocks, DbnPackSliceLength sliceLength)
        {
            ArgumentException.ThrowIfNullOrEmpty(symbol);
            ArgumentNullException.ThrowIfNull(blocks);
            if(!string.Equals(blocks.Symbol, symbol, StringComparison.Ordinal) || blocks.Day != date.Day)
            {
                throw new ArgumentException(Invariant($"The blocks of {blocks.Symbol} day {blocks.Day} are not {symbol} {date:yyyy-MM-dd}'s."), nameof(blocks));
            }

            return new DbnPackArchiveDay<TSource>(symbol, date, null, blocks, sliceLength, blocks.Slices.Sum(slice => slice.RecordCount));
        }
    }
}
