using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// The cache root's <c>metadata.json</c>: the format version of its files and the day cutoff they are cut by. It is written when the first file is saved into an empty root,
    /// and a root whose metadata this build does not accept is refused by everything that opens it. Version 1, a cache of gzipped JSON day files only, is refused: 1.x marks it version 2
    /// when it opens it, and its compaction absorbs the JSON day files, which this build neither reads nor lists.
    /// </summary>
    internal sealed class CacheMetadata
    {
        /// <summary>
        /// Name of the file in the cache root
        /// </summary>
        public const string FileName = "metadata.json";

        /// <summary>
        /// The format version this build writes for a cache of Parquet archive files, as versions before it did
        /// </summary>
        public const int CurrentFormatVersion = 2;

        /// <summary>
        /// The format version of a cache that records its archive format, Parquet: 1.8 and 1.9 wrote it for either format. A build before 1.8 refuses the cache rather than take its archive files'
        /// days for missing and download them again.
        /// </summary>
        public const int ArchiveFormatVersion = 3;

        /// <summary>
        /// The format version of a cache whose DbnPack files may be <c>DBNPK02</c>, which builds before it cannot read: recorded once a cache is set to DbnPack,
        /// or a version 3 cache set to DbnPack is compacted, so an older build refuses the cache rather than taking those files' days for missing and downloading them again
        /// </summary>
        public const int DbnPack02FormatVersion = 4;

        /// <summary>
        /// The format version of caches of gzipped JSON day files only, written before 1.7, which this build refuses
        /// </summary>
        public const int JsonDayFileFormatVersion = 1;

        /// <summary>
        /// The day cutoff of a cache whose days are UTC calendar days, as Databento cuts its data; the only one for now
        /// </summary>
        public const string UtcCutoff = "UTC";

        private const string ParquetName = "parquet";

        /// <summary>
        /// The package, as a refusal names it
        /// </summary>
        private const string PackageName = "Databento.CSharpApiClient.Caching";

        /// <summary>
        /// What a refusal of a newer cache tells the caller to do
        /// </summary>
        private const string UpgradeAdvice = "Upgrade the package to open this cache; nothing in it was changed.";

        private const string DbnPackName = "dbnpack";

        private CacheMetadata(int formatVersion, string dayCutoff, ArchiveFormat archiveFormat)
        {
            this.FormatVersion = formatVersion;
            this.DayCutoff = dayCutoff;
            this.ArchiveFormat = archiveFormat;
        }

        /// <summary>
        /// Gets the format version of the cache's files.
        /// </summary>
        public int FormatVersion { get; }

        /// <summary>
        /// Gets the tag of the day cutoff the cache's days are cut by, which every file name carries, e.g. <c>UTC</c>.
        /// </summary>
        public string DayCutoff { get; }

        /// <summary>
        /// Gets the format the cache's archive files are written in: Parquet unless the metadata records another.
        /// </summary>
        public ArchiveFormat ArchiveFormat { get; }

        /// <summary>
        /// Reads a cache root's metadata
        /// </summary>
        /// <param name="cacheRoot">Cache root</param>
        /// <returns>The metadata, or <c>null</c> when the root has none</returns>
        /// <exception cref="InvalidDataException">The file is not metadata this build accepts: malformed, or of another format version or cutoff</exception>
        public static CacheMetadata Read(string cacheRoot)
        {
            ArgumentException.ThrowIfNullOrEmpty(cacheRoot);

            string path = Path.Combine(cacheRoot, FileName);
            string json;
            try
            {
                json = File.ReadAllText(path, Encoding.UTF8);
            }
            catch(Exception ex) when(ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                return null;
            }

            return Parse(json, path);
        }

        /// <summary>
        /// Reads a cache root's metadata, writing it first when the root has none, so the first file saved into an empty root finds it there.
        /// Of two writers at once, the first rename wins and the other reads its file.
        /// </summary>
        /// <param name="cacheRoot">Cache root, created when missing</param>
        /// <returns>The metadata</returns>
        /// <exception cref="InvalidDataException">The root's file is not metadata this build accepts</exception>
        public static CacheMetadata EnsureCreated(string cacheRoot)
        {
            CacheMetadata existing = Read(cacheRoot);
            if(existing != null)
            {
                return existing;
            }

            Directory.CreateDirectory(cacheRoot);
            string path = Path.Combine(cacheRoot, FileName);
            try
            {
                Write(path, CurrentFormatVersion, UtcCutoff, ArchiveFormat.Parquet, overwrite: false);
            }
            catch(IOException) when(File.Exists(path))
            {
                // another writer's file got there first
            }

            return Read(cacheRoot) ?? throw new InvalidDataException(Invariant($"{path} was written but cannot be found."));
        }

        /// <summary>
        /// Tells whether a compaction in an archive format must record it before it writes a file: when the cache records another format, or records DbnPack at a version older builds read,
        /// whose next DbnPack files are <c>DBNPK02</c>
        /// </summary>
        public bool MustRecord(ArchiveFormat archiveFormat)
        {
            return archiveFormat != this.ArchiveFormat || (archiveFormat == ArchiveFormat.DbnPack && this.FormatVersion < DbnPack02FormatVersion);
        }

        /// <summary>
        /// Records the format a cache's archive files are written in: DbnPack as format version 4, Parquet as version 3 or the version the cache has when higher.
        /// A cache keeps its version from then on, whatever format it records, since it may still hold files of the other.
        /// </summary>
        /// <param name="cacheRoot">Cache root, holding metadata</param>
        /// <param name="archiveFormat">The format to record</param>
        /// <returns>The metadata as written</returns>
        /// <exception cref="InvalidDataException">The root holds no metadata this build accepts</exception>
        public static CacheMetadata SetArchiveFormat(string cacheRoot, ArchiveFormat archiveFormat)
        {
            CacheMetadata existing = Read(cacheRoot) ?? throw new InvalidDataException(Invariant($"{Path.Combine(cacheRoot, FileName)} is missing."));
            int formatVersion = Math.Max(existing.FormatVersion, archiveFormat == ArchiveFormat.DbnPack ? DbnPack02FormatVersion : ArchiveFormatVersion);
            if(existing.FormatVersion == formatVersion && existing.ArchiveFormat == archiveFormat)
            {
                return existing;
            }

            Write(Path.Combine(cacheRoot, FileName), formatVersion, existing.DayCutoff, archiveFormat, overwrite: true);
            return new CacheMetadata(formatVersion, existing.DayCutoff, archiveFormat);
        }

        /// <summary>
        /// Writes the metadata under a temporary name, then renames it into place
        /// </summary>
        private static void Write(string path, int formatVersion, string dayCutoff, ArchiveFormat archiveFormat, bool overwrite)
        {
            string temporaryPath = Invariant($"{path}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temporaryPath, ToJson(formatVersion, dayCutoff, archiveFormat), new UTF8Encoding(false));
                File.Move(temporaryPath, path, overwrite);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        private static CacheMetadata Parse(string json, string path)
        {
            int formatVersion;
            string dayCutoff;
            string archiveFormatName = null;
            try
            {
                using(JsonDocument document = JsonDocument.Parse(json))
                {
                    formatVersion = document.RootElement.GetProperty("format_version").GetInt32();
                    dayCutoff = document.RootElement.GetProperty("day_cutoff").GetString();
                    if(formatVersion >= ArchiveFormatVersion)
                    {
                        archiveFormatName = document.RootElement.GetProperty("archive_format").GetString();
                    }
                }
            }
            catch(Exception ex) when(ex is JsonException || ex is KeyNotFoundException || ex is InvalidOperationException || ex is FormatException)
            {
                throw new InvalidDataException(Invariant($"{path} is not the metadata of a Databento cache: {ex.Message}"), ex);
            }

            if(formatVersion > DbnPack02FormatVersion)
            {
                throw new InvalidDataException(Invariant($"{path} says format version {formatVersion}, so a newer version of {PackageName} wrote this cache; this build reads ")
                    + Invariant($"versions {CurrentFormatVersion} to {DbnPack02FormatVersion}. {UpgradeAdvice}"));
            }

            if(formatVersion == JsonDayFileFormatVersion)
            {
                throw new InvalidDataException(Invariant($"{path} says format version {JsonDayFileFormatVersion}, a cache of gzipped JSON day files, which {PackageName} 2.0 and later do not read. ")
                    + "Compact the cache with version 1.11, restoring it first with 1.11 if this is a backup, which moves its JSON day files into the archive; "
                    + "check that no .json.gz file is left, then use it with this version.");
            }

            if(formatVersion < JsonDayFileFormatVersion)
            {
                throw new InvalidDataException(Invariant($"{path} says format version {formatVersion}, which no version of {PackageName} writes, ")
                    + "so it is not the metadata of a cache this package wrote.");
            }

            ArchiveFormat archiveFormat = archiveFormatName switch
            {
                null or ParquetName => ArchiveFormat.Parquet,
                DbnPackName => ArchiveFormat.DbnPack,
                _ => throw new InvalidDataException(Invariant($"{path} says archive format '{archiveFormatName}', which this build does not know, so a newer version of {PackageName} may have ")
                    + Invariant($"written this cache; this build reads '{ParquetName}' and '{DbnPackName}'. {UpgradeAdvice}")),
            };

            if(!string.Equals(dayCutoff, UtcCutoff, StringComparison.Ordinal))
            {
                throw new InvalidDataException(Invariant($"{path} says day cutoff '{dayCutoff}', which this build does not know, so a newer version of {PackageName} may have written this cache; ")
                    + Invariant($"this build reads '{UtcCutoff}'. {UpgradeAdvice}"));
            }

            return new CacheMetadata(formatVersion, dayCutoff, archiveFormat);
        }

        private static string ToJson(int formatVersion, string dayCutoff, ArchiveFormat archiveFormat)
        {
            using(MemoryStream jsonStream = new())
            {
                using(Utf8JsonWriter writer = new(jsonStream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("format_version", formatVersion);
                    writer.WriteString("day_cutoff", dayCutoff);
                    if(formatVersion >= ArchiveFormatVersion)
                    {
                        writer.WriteString("archive_format", archiveFormat == ArchiveFormat.DbnPack ? DbnPackName : ParquetName);
                    }
                    writer.WriteEndObject();
                }

                return Encoding.UTF8.GetString(jsonStream.ToArray());
            }
        }
    }
}
