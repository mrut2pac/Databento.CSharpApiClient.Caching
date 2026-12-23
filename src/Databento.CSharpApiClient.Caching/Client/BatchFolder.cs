using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// A Databento batch download folder: the query its <c>metadata.json</c> records, the dataset conditions of its <c>condition.json</c>, and its data files, DBN or JSON, zstd-compressed or not,
    /// split by day, week, month or none, by symbol, or by size
    /// </summary>
    internal sealed class BatchFolder
    {
        private const string MetadataFileName = "metadata.json";

        private const string ConditionFileName = "condition.json";

        private const string ManifestFileName = "manifest.json";

        private const string Sha256HashPrefix = "sha256:";

        private const string DateFormat = "yyyy-MM-dd";

        /// <summary>
        /// The folder's own files, which hold no records
        /// </summary>
        private static readonly HashSet<string> NonDataFileNames = new(StringComparer.OrdinalIgnoreCase) { MetadataFileName, ConditionFileName, ManifestFileName, "symbology.json" };

        private BatchFolder()
        {
        }

        /// <summary>
        /// Gets the folder's path.
        /// </summary>
        public string FolderPath { get; private init; }

        /// <summary>
        /// Gets the Databento dataset of the job.
        /// </summary>
        public string Dataset { get; private init; }

        /// <summary>
        /// Gets the Databento schema of the job, e.g. <c>cbbo-1m</c>.
        /// </summary>
        public string Schema { get; private init; }

        /// <summary>
        /// Gets the raw symbols the job asked for.
        /// </summary>
        public IReadOnlyList<string> Symbols { get; private init; }

        /// <summary>
        /// Gets the start of the job's range, UTC.
        /// </summary>
        public DateTime StartUtc { get; private init; }

        /// <summary>
        /// Gets the end of the job's range, UTC, exclusive.
        /// </summary>
        public DateTime EndUtc { get; private init; }

        /// <summary>
        /// Gets whether the data files are split by size, so a day's records may span several of them.
        /// </summary>
        public bool SplitBySize { get; private init; }

        /// <summary>
        /// Gets the dataset condition of each date <c>condition.json</c> lists.
        /// </summary>
        public IReadOnlyDictionary<DateTime, string> Conditions { get; private init; }

        /// <summary>
        /// Gets the data files' full paths, in name order.
        /// </summary>
        public IReadOnlyList<string> DataFiles { get; private init; }

        /// <summary>
        /// Reads a folder's metadata and lists its data files
        /// </summary>
        /// <param name="path">The folder</param>
        /// <param name="filesChecked">Whether the data files were checked against their SHA-256 as they were downloaded, as a job's own download is: then <c>manifest.json</c> is not
        /// needed, and only the sizes it lists are checked</param>
        /// <param name="cancellationToken">Cancellation token, which ends the hashing of a data file</param>
        /// <returns>The folder</returns>
        /// <exception cref="DirectoryNotFoundException">There is no such folder</exception>
        /// <exception cref="InvalidDataException">The folder is no batch download this cache takes: no <c>metadata.json</c> or <c>condition.json</c>, a query of other than raw symbols, CSV files,
        /// data files that are not the query's encoding, a file that is not as <c>manifest.json</c> lists it, a data file it does not list, or a folder split by size with no manifest</exception>
        /// <exception cref="IOException">A listed file cannot be read to be hashed</exception>
        public static BatchFolder Read(string path, bool filesChecked = false, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(path);
            if(!Directory.Exists(path))
            {
                throw new DirectoryNotFoundException(Invariant($"There is no batch folder {path}."));
            }

            string metadataPath = Path.Combine(path, MetadataFileName);
            string conditionPath = Path.Combine(path, ConditionFileName);
            if(!File.Exists(metadataPath) || !File.Exists(conditionPath))
            {
                throw new InvalidDataException(Invariant($"{path} holds no {MetadataFileName} and {ConditionFileName}: it is no Databento batch download."));
            }

            try
            {
                using(JsonDocument metadata = JsonDocument.Parse(File.ReadAllText(metadataPath)))
                {
                    JsonElement query = metadata.RootElement.GetProperty("query");
                    JsonElement customizations = metadata.RootElement.GetProperty("customizations");
                    string stypeIn = query.GetProperty("stype_in").GetString();
                    if(!string.Equals(stypeIn, SymbolTypes.RawSymbol, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(Invariant($"The job asked for {stypeIn} symbols; the cache is keyed by raw symbols only."));
                    }

                    string encoding = query.GetProperty("encoding").GetString();
                    if(!string.Equals(encoding, "dbn", StringComparison.Ordinal) && !string.Equals(encoding, "json", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(Invariant($"The job's files are {encoding}; only DBN and JSON files are taken."));
                    }

                    List<string> dataFiles = ListDataFiles(path, encoding);
                    bool splitBySize = customizations.TryGetProperty("split_size", out JsonElement splitSize) && splitSize.ValueKind == JsonValueKind.Number;
                    CheckAgainstManifest(path, dataFiles, splitBySize, filesChecked, cancellationToken);
                    return new BatchFolder
                    {
                        FolderPath = path,
                        Dataset = query.GetProperty("dataset").GetString(),
                        Schema = query.GetProperty("schema").GetString(),
                        Symbols = query.GetProperty("symbols").EnumerateArray().Select(symbol => symbol.GetString()).Distinct(StringComparer.Ordinal).ToList(),
                        StartUtc = FromNanoseconds(query.GetProperty("start").GetInt64()),
                        EndUtc = FromNanoseconds(query.GetProperty("end").GetInt64()),
                        SplitBySize = splitBySize,
                        Conditions = ReadConditions(conditionPath),
                        DataFiles = dataFiles,
                    };
                }
            }
            catch(Exception ex) when(ex is JsonException || ex is KeyNotFoundException || ex is InvalidOperationException || ex is FormatException)
            {
                throw new InvalidDataException(Invariant($"{path} has a {MetadataFileName} or {ConditionFileName} that cannot be read: {ex.Message}"), ex);
            }
        }

        /// <summary>
        /// Tells whether a data file is DBN, rather than JSON
        /// </summary>
        public static bool IsDbn(string path)
        {
            return path.EndsWith(".dbn", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".dbn.zst", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Tells whether a data file is zstd-compressed
        /// </summary>
        public static bool IsZstd(string path)
        {
            return path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Gets the UTC days the job's range holds whole, and of those the ones that are final: settled, their end plus the settle delay past, as the time-series calls take a day,
        /// and of a condition that is <c>available</c>, or of none at all (a day the dataset has no data for)
        /// </summary>
        /// <param name="nowUtc">The time now, by the client's clock</param>
        /// <param name="settleDelay">How long after its end a day settles</param>
        /// <param name="leftOut">The days the range touches that are not final, or not whole</param>
        /// <returns>The final whole days</returns>
        public List<DateTime> GetFinalDays(DateTimeOffset nowUtc, TimeSpan settleDelay, out List<DateTime> leftOut)
        {
            List<DateTime> finalDays = new();
            leftOut = new List<DateTime>();
            DateTime last = this.EndUtc.AddTicks(-1).Date;
            for(DateTime day = this.StartUtc.Date; day <= last; day = day.AddDays(1))
            {
                bool whole = day >= this.StartUtc && day.AddDays(1) <= this.EndUtc;
                bool available = !this.Conditions.TryGetValue(day, out string condition) || string.Equals(condition, "available", StringComparison.Ordinal);
                bool settled = CachedTimeseries.IsSettled(day, nowUtc, settleDelay);
                (whole && available && settled ? finalDays : leftOut).Add(DateTime.SpecifyKind(day, DateTimeKind.Utc));
            }

            return finalDays;
        }

        /// <summary>
        /// Checks every file <c>manifest.json</c> lists is in the folder at its listed size and SHA-256, its <c>metadata.json</c>, <c>condition.json</c> and <c>symbology.json</c>
        /// among them, and that it lists every data file there, so a folder copied in part, or a file damaged, edited or added from another download, is refused before any day is
        /// saved. A folder split by size needs a manifest, as nothing else tells a missing part; a job's own download, whose files were checked as they came, needs neither the
        /// manifest nor the hashes.
        /// </summary>
        /// <exception cref="InvalidDataException">A listed file is missing, of another size or another SHA-256, or listed with no SHA-256, a data file is not listed, or a folder
        /// split by size has no manifest</exception>
        private static void CheckAgainstManifest(string path, List<string> dataFiles, bool splitBySize, bool filesChecked, CancellationToken cancellationToken)
        {
            string manifestPath = Path.Combine(path, ManifestFileName);
            if(!File.Exists(manifestPath))
            {
                if(splitBySize && !filesChecked)
                {
                    throw new InvalidDataException(Invariant($"{path} is split by size and holds no manifest.json, so a missing part of a day cannot be told."));
                }

                return;
            }

            HashSet<string> listedNames = new(StringComparer.OrdinalIgnoreCase);
            using(JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath)))
            {
                foreach(JsonElement fileEntry in manifest.RootElement.GetProperty("files").EnumerateArray())
                {
                    string name = fileEntry.GetProperty("filename").GetString();
                    if(string.Equals(Path.GetFileName(name), ManifestFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    listedNames.Add(Path.GetFileName(name));
                    FileInfo info = new(Path.Combine(path, Path.GetFileName(name)));
                    long listedSize = fileEntry.GetProperty("size").GetInt64();
                    if(!info.Exists || info.Length != listedSize)
                    {
                        throw new InvalidDataException(Invariant($"{name}, which manifest.json lists at {listedSize} bytes, is {(info.Exists ? Invariant($"{info.Length} bytes") : "missing")}: the ")
                            + Invariant($"folder is not whole."));
                    }

                    if(!filesChecked)
                    {
                        ThrowIfOtherHash(info.FullName, name, fileEntry, cancellationToken);
                    }
                }
            }

            string unlisted = filesChecked ? null : dataFiles.Select(Path.GetFileName).FirstOrDefault(name => !listedNames.Contains(name));
            if(unlisted != null)
            {
                throw new InvalidDataException(Invariant($"{unlisted} is not in manifest.json: the folder holds a file of another download."));
            }
        }

        /// <summary>
        /// Checks a file's SHA-256 is the one its manifest entry lists
        /// </summary>
        /// <exception cref="InvalidDataException">The entry lists no SHA-256, or the file has another</exception>
        private static void ThrowIfOtherHash(string filePath, string name, JsonElement fileEntry, CancellationToken cancellationToken)
        {
            string listedHash = fileEntry.TryGetProperty("hash", out JsonElement hash) && hash.ValueKind == JsonValueKind.String ? hash.GetString() : null;
            if(listedHash == null || !listedHash.StartsWith(Sha256HashPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(Invariant($"manifest.json lists {name} with no SHA-256, so it cannot be checked."));
            }

            string fileHash;
            using(FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
            using(IncrementalHash sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = new byte[1 << 20];
                int bytesRead;
                while((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    sha256.AppendData(buffer, 0, bytesRead);
                }

                fileHash = Convert.ToHexString(sha256.GetHashAndReset());
            }

            if(!string.Equals(listedHash.Substring(Sha256HashPrefix.Length), fileHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(Invariant($"{name} has SHA-256 {fileHash.ToLowerInvariant()}, where manifest.json lists {listedHash}: the file is damaged or of another download."));
            }
        }

        private static DateTime FromNanoseconds(long nanoseconds)
        {
            return DateTime.SpecifyKind(DateTime.UnixEpoch.AddTicks(nanoseconds / 100), DateTimeKind.Utc);
        }

        private static Dictionary<DateTime, string> ReadConditions(string path)
        {
            Dictionary<DateTime, string> conditions = new();
            using(JsonDocument document = JsonDocument.Parse(File.ReadAllText(path)))
            {
                foreach(JsonElement day in document.RootElement.EnumerateArray())
                {
                    DateTime date = DateTime.ParseExact(day.GetProperty("date").GetString(), DateFormat, CultureInfo.InvariantCulture);
                    conditions[date] = day.GetProperty("condition").GetString();
                }
            }

            return conditions;
        }

        /// <summary>
        /// Lists the folder's data files, refusing any that is not the query's encoding
        /// </summary>
        private static List<string> ListDataFiles(string path, string encoding)
        {
            List<string> dataFiles = new();
            foreach(string filePath in Directory.GetFiles(path).OrderBy(filePath => filePath, StringComparer.Ordinal))
            {
                string name = Path.GetFileName(filePath);
                if(NonDataFileNames.Contains(name))
                {
                    continue;
                }

                string extension = name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? Path.GetExtension(name.Substring(0, name.Length - 4)) : Path.GetExtension(name);
                if(!string.Equals(extension, "." + encoding, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(Invariant($"{name} is not a {encoding} file, as the job's other files are."));
                }

                dataFiles.Add(filePath);
            }

            return dataFiles;
        }
    }
}
