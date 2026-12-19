using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// Spills the records of a batch file, or of a group of files split by size, into a scratch file per symbol-day as they are read, in the order read, so each day can then be written
    /// into its day file on its own. A scratch file holds the day's records as short DBN chunks, each after its length, written unbuffered, and memory holds at most one
    /// chunk's records per symbol-day. The scratch files are deleted once read or when the spill is disposed.
    /// </summary>
    internal sealed class SymbolDaySpill<TSource, TRecord> : IAsyncDisposable
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        /// <summary>
        /// How many records a chunk holds, so a symbol-day's records waiting in memory stay few however many symbol-days a file holds
        /// </summary>
        private const int ChunkRecordCount = 512;

        private readonly DayFileFormat<TSource, TRecord> format;

        private readonly string dataset;

        private readonly string folder;

        private readonly Dictionary<SymbolDay, ScratchFile> files = new();

        private readonly MemoryStream chunkStream = new();

        /// <summary>
        /// Creates a spill whose scratch files go into a folder of its own under a parent folder, created once a record comes
        /// </summary>
        public SymbolDaySpill(DayFileFormat<TSource, TRecord> format, string dataset, string parentFolder)
        {
            this.format = format;
            this.dataset = dataset;
            this.folder = Path.Combine(parentFolder, Invariant($"spill_{Guid.NewGuid():N}"));
        }

        /// <summary>
        /// Adds a record to its symbol-day's scratch file, after the ones added before
        /// </summary>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        public async Task AddAsync(SymbolDay symbolDay, TRecord record, CancellationToken cancellationToken)
        {
            if(!this.files.TryGetValue(symbolDay, out ScratchFile file))
            {
                DbnMetadata metadata = DayFile.CreateCheckedMetadata(this.format, this.dataset, symbolDay.Symbol, symbolDay.Day, Array.Empty<TRecord>());
                Directory.CreateDirectory(this.folder);
                file = new ScratchFile(Path.Combine(this.folder, Invariant($"{this.files.Count}.dbn")), metadata);
                this.files.Add(symbolDay, file);
            }

            file.Pending.Add(record);
            if(file.Pending.Count == ChunkRecordCount)
            {
                await this.FlushAsync(symbolDay, file, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Reads a symbol-day's records back, in the order they were added, then deletes its scratch file. The chunks map no instrument id to a symbol, so the records come back
        /// without one: the day file writer takes the symbol on its own.
        /// </summary>
        public async IAsyncEnumerable<TRecord> ReadAsync(SymbolDay symbolDay, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            ScratchFile file = this.files[symbolDay];
            await this.FlushAsync(symbolDay, file, cancellationToken).ConfigureAwait(false);
            Stream stream = file.Stream;
            stream.Position = 0;
            byte[] lengthBytes = new byte[sizeof(int)];
            while(stream.Position < stream.Length)
            {
                await stream.ReadExactlyAsync(lengthBytes, cancellationToken).ConfigureAwait(false);
                byte[] chunk = new byte[BinaryPrimitives.ReadInt32LittleEndian(lengthBytes)];
                await stream.ReadExactlyAsync(chunk, cancellationToken).ConfigureAwait(false);
                using(MemoryStream chunkReader = new(chunk, writable: false))
                {
                    await foreach(TRecord record in this.format.ReadDbn(chunkReader, cancellationToken).ConfigureAwait(false))
                    {
                        yield return record;
                    }
                }
            }

            this.files.Remove(symbolDay);
            await stream.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Deletes every scratch file left, and the spill's folder
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            foreach(ScratchFile file in this.files.Values)
            {
                try
                {
                    await file.Stream.DisposeAsync().ConfigureAwait(false);
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                {
                    // unbuffered, so nothing is left to write; the file goes with the folder
                }
            }

            this.files.Clear();
            await this.chunkStream.DisposeAsync().ConfigureAwait(false);
            try
            {
                if(Directory.Exists(this.folder))
                {
                    Directory.Delete(this.folder, recursive: true);
                }
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                // a scratch folder under the temporary or batch download folder; its files were opened to be deleted on close
            }
        }

        /// <summary>
        /// Writes the records waiting in memory as one DBN chunk after its length
        /// </summary>
        private async Task FlushAsync(SymbolDay symbolDay, ScratchFile file, CancellationToken cancellationToken)
        {
            if(file.Pending.Count == 0)
            {
                return;
            }

            this.chunkStream.SetLength(0);
            await DayFile.WriteDbnAsync(this.chunkStream, this.format, file.Metadata, symbolDay.Symbol, symbolDay.Day, file.Pending, cancellationToken).ConfigureAwait(false);
            byte[] lengthBytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, (int)this.chunkStream.Length);
            await file.Stream.WriteAsync(lengthBytes, cancellationToken).ConfigureAwait(false);
            await file.Stream.WriteAsync(this.chunkStream.GetBuffer().AsMemory(0, (int)this.chunkStream.Length), cancellationToken).ConfigureAwait(false);
            file.Pending.Clear();
        }

        /// <summary>
        /// A symbol-day's scratch file, opened unbuffered to be deleted on close, the metadata its chunks are encoded under, and its records not yet written
        /// </summary>
        private sealed class ScratchFile
        {
            public ScratchFile(string path, DbnMetadata metadata)
            {
                this.Stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                this.Metadata = metadata;
            }

            public FileStream Stream { get; }

            public DbnMetadata Metadata { get; }

            public List<TRecord> Pending { get; } = new List<TRecord>(ChunkRecordCount);
        }
    }
}
