using System;
using System.IO.Compression;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Export
{
    /// <summary>
    /// The defaults of <see cref="CacheExportOptions"/>, and the settings an export refuses
    /// </summary>
    [TestClass]
    public class CacheExportOptionsTests
    {
        [TestMethod]
        public void Directory_IsObsoleteAndForwardsToParentDirectory()
        {
            CacheExportOptions options = new()
            {
                ParentDirectory = "exports",
            };

#pragma warning disable CS0618
            Assert.AreEqual("exports", options.Directory);
            options.Directory = "other exports";
#pragma warning restore CS0618
            Assert.AreEqual("other exports", options.ParentDirectory);
            Assert.IsTrue(Attribute.IsDefined(typeof(CacheExportOptions).GetProperty("Directory"), typeof(ObsoleteAttribute)));
        }

        [TestMethod]
        public void Validate_Defaults_AreAsDocumented()
        {
            CacheExportOptions options = new();

            Assert.AreEqual(OutputDirectoryMode.Timestamped, options.OutputDirectoryMode);
            Assert.IsNull(options.Label);
            Assert.AreEqual(0, options.Datasets.Count);
            Assert.AreEqual(0, options.Schemas.Count);
            Assert.AreEqual(0, options.Groups.Count);
            Assert.IsNull(options.FirstDay);
            Assert.IsNull(options.LastDay);
            Assert.AreEqual(ExportPartitioning.Month, options.Partitioning);
            Assert.AreEqual(8192, options.RowGroupSize);
            Assert.AreEqual(ExportCompression.Zstd, options.Compression);
            Assert.AreEqual(CompressionLevel.Optimal, options.CompressionLevel);
            Assert.AreSame(TimeProvider.System, options.TimeProvider);
            Assert.AreSame(NullLogger.Instance, options.Logger);
            Assert.IsNull(options.Progress);
        }

        [TestMethod]
        public void Validate_Complete_DoesNotThrow()
        {
            Valid().Validate();
        }

        [TestMethod]
        [DataRow("no cache root", nameof(CacheExportOptions.CacheRoot))]
        [DataRow("no directory", nameof(CacheExportOptions.ParentDirectory))]
        [DataRow("fixed with no label", nameof(CacheExportOptions.Label))]
        [DataRow("label with a separator", nameof(CacheExportOptions.Label))]
        [DataRow("label of dots", nameof(CacheExportOptions.Label))]
        [DataRow("row group size 0", nameof(CacheExportOptions.RowGroupSize))]
        [DataRow("row group size -1", nameof(CacheExportOptions.RowGroupSize))]
        [DataRow("first day after last day", nameof(CacheExportOptions.FirstDay))]
        [DataRow("empty dataset", nameof(CacheExportOptions.Datasets))]
        [DataRow("whitespace schema", nameof(CacheExportOptions.Schemas))]
        [DataRow("null group", nameof(CacheExportOptions.Groups))]
        [DataRow("unknown schema", nameof(CacheExportOptions.Schemas))]
        [DataRow("no dataset name", nameof(CacheExportOptions.Datasets))]
        [DataRow("undefined output directory mode", nameof(CacheExportOptions.OutputDirectoryMode))]
        [DataRow("undefined partitioning", nameof(CacheExportOptions.Partitioning))]
        [DataRow("undefined compression", nameof(CacheExportOptions.Compression))]
        [DataRow("undefined compression level", nameof(CacheExportOptions.CompressionLevel))]
        [DataRow("no time provider", nameof(CacheExportOptions.TimeProvider))]
        [DataRow("no logger", nameof(CacheExportOptions.Logger))]
        public void Validate_Refuses(string setting, string optionName)
        {
            CacheExportOptions options = Valid();
            switch(setting)
            {
                case "no cache root": options.CacheRoot = " "; break;
                case "no directory": options.ParentDirectory = null; break;
                case "fixed with no label": options.OutputDirectoryMode = OutputDirectoryMode.Fixed; break;
                case "label with a separator": options.Label = "a" + System.IO.Path.DirectorySeparatorChar + "b"; break;
                case "label of dots": options.Label = ".."; break;
                case "row group size 0": options.RowGroupSize = 0; break;
                case "row group size -1": options.RowGroupSize = -1; break;
                case "first day after last day": options.FirstDay = new DateOnly(2025, 3, 7); options.LastDay = new DateOnly(2025, 3, 6); break;
                case "empty dataset": options.Datasets = new[] { "OPRA.PILLAR", string.Empty }; break;
                case "whitespace schema": options.Schemas = new[] { " " }; break;
                case "null group": options.Groups = new string[] { null }; break;
                case "unknown schema": options.Schemas = new[] { "cbbo1m" }; break;
                case "no dataset name": options.Datasets = new[] { "opra.pillar" }; break;
                case "undefined output directory mode": options.OutputDirectoryMode = (OutputDirectoryMode)9; break;
                case "undefined partitioning": options.Partitioning = (ExportPartitioning)9; break;
                case "undefined compression": options.Compression = (ExportCompression)9; break;
                case "undefined compression level": options.CompressionLevel = (CompressionLevel)9; break;
                case "no time provider": options.TimeProvider = null; break;
                case "no logger": options.Logger = null; break;
                default: Assert.Fail(setting); break;
            }

            ArgumentException exception = Assert.ThrowsException<ArgumentException>(options.Validate, setting);
            StringAssert.Contains(exception.Message, optionName, setting);
        }

        [TestMethod]
        public void Validate_FirstDayEqualToLastDay_DoesNotThrow()
        {
            CacheExportOptions options = Valid();
            options.FirstDay = new DateOnly(2025, 3, 6);
            options.LastDay = new DateOnly(2025, 3, 6);

            options.Validate();
        }

        private static CacheExportOptions Valid()
        {
            return new CacheExportOptions
            {
                CacheRoot = @"C:\cache",
                ParentDirectory = @"C:\exports",
            };
        }
    }
}
