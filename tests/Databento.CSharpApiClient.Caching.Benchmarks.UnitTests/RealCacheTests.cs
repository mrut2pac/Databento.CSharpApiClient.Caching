using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class RealCacheTests
    {
        private static readonly DateTime Day1 = new(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc);

        private static readonly DateTime Day2 = new(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public void List_DayFilesOfTwoSchemas_GroupsThemByDatasetAndSchemaInDayThenSymbolOrder()
        {
            using TestCache cache = new();
            cache.WriteCbbo("SPXW  261016P06600000", Day2);
            cache.WriteCbbo("SPXW  261016C06600000", Day2);
            cache.WriteCbbo("SPXW  261016C06600000", Day1);
            cache.WriteBbo("MESZ6", Day1);

            RealCache listed = RealCache.List(cache.Root);

            CollectionAssert.AreEqual(new[] { "GLBX.MDP3 bbo-1m", "OPRA.PILLAR cbbo-1m" }, listed.Groups.Select(group => group.Dataset + " " + group.Schema).ToArray());
            CollectionAssert.AreEqual(
                new[] { "SPXW  261016C06600000 2026-10-15", "SPXW  261016C06600000 2026-10-16", "SPXW  261016P06600000 2026-10-16" },
                listed.Groups[1].SymbolDays.Select(symbolDay => Invariant($"{symbolDay.Symbol} {symbolDay.Day:yyyy-MM-dd}")).ToArray());
            CollectionAssert.AreEqual(new[] { Day1, Day2 }, listed.Groups[1].Days.ToArray());
            Assert.AreEqual(4, listed.SymbolDayCount);
        }

        [TestMethod]
        public void List_FilesThatAreNoDayFiles_LeavesThemOut()
        {
            using TestCache cache = new();
            string kept = cache.WriteCbbo("SPY   261016C00600000", Day1);
            File.WriteAllText(kept + ".tmp", "half a file");
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(kept), "notes.txt"), "not a day file");
            string unknownSchema = Path.Combine(cache.Root, Datasets.OpraPillar, "definition", "2026", "10", "15");
            Directory.CreateDirectory(unknownSchema);
            File.Copy(kept, Path.Combine(unknownSchema, Path.GetFileName(kept)));

            RealCache listed = RealCache.List(cache.Root);

            Assert.AreEqual(1, listed.SymbolDayCount);
            Assert.AreEqual(kept, listed.PathOf(listed.Groups[0].SymbolDays[0]));
        }

        [TestMethod]
        public void List_DayFileInAnotherDaysFolder_LeavesItOutAsTheCacheDoes()
        {
            using TestCache cache = new();
            string kept = cache.WriteCbbo("SPY   261016C00600000", Day1);
            string otherDay = cache.WriteCbbo("SPY   261016P00600000", Day2);
            File.Copy(kept, Path.Combine(Path.GetDirectoryName(otherDay), Path.GetFileName(kept)));

            RealCache listed = RealCache.List(cache.Root);

            Assert.AreEqual(2, listed.SymbolDayCount);
            Assert.AreEqual(kept, listed.PathOf(listed.Groups[0].SymbolDays[0]));
        }

        [TestMethod]
        public void List_MboDayFile_ListsItFromItsDbnDayFile()
        {
            using TestCache cache = new();
            string written = cache.WriteMbo("ESZ6", Day1, 10, TimeSpan.FromMinutes(1));

            RealCache listed = RealCache.List(cache.Root);

            Assert.AreEqual("GLBX.MDP3 mbo", listed.Groups.Single().Dataset + " " + listed.Groups.Single().Schema);
            Assert.AreEqual(written, listed.PathOf(listed.Groups[0].SymbolDays.Single()));
            StringAssert.EndsWith(written, ".dbnday");
        }

        [TestMethod]
        public void List_MboDayFileAsDbnZst_LeavesItOutAsTheCacheDoes()
        {
            using TestCache cache = new();
            cache.WriteMboAsDbnZst("ESZ6", Day1, 10);
            string kept = cache.WriteMbo("ESZ6", Day2, 10, TimeSpan.FromMinutes(1));

            RealCache listed = RealCache.List(cache.Root);

            Assert.AreEqual(1, listed.SymbolDayCount);
            Assert.AreEqual(kept, listed.PathOf(listed.Groups[0].SymbolDays[0]));
        }

        [TestMethod]
        public void List_NoMetadata_Throws()
        {
            using TestCache cache = new();
            string folder = Path.Combine(cache.Folder, "empty");
            Directory.CreateDirectory(folder);

            Assert.ThrowsException<InvalidDataException>(() => RealCache.List(folder));
        }

        [TestMethod]
        public void PickRandom_SameSeed_PicksTheSameSymbolDaysFromTheListOnly()
        {
            SymbolDay[] symbolDays = Enumerable.Range(0, 50).Select(index => new SymbolDay(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, Invariant($"S{index:D2}"), Day1)).ToArray();

            List<SymbolDay> first = RealCache.PickRandom(symbolDays, 200, seed: 7);
            List<SymbolDay> again = RealCache.PickRandom(symbolDays, 200, seed: 7);

            Assert.AreEqual(200, first.Count);
            CollectionAssert.AreEqual(first, again);
            Assert.IsTrue(first.All(symbolDays.Contains));
            Assert.IsTrue(first.Distinct().Count() > 30, "picks spread over the list");
        }

        [TestMethod]
        public void PickSequential_RunsOfNeighbors_StayInOneDayInSymbolOrderUpToTheRunLength()
        {
            List<SymbolDay> symbolDays = new();
            foreach(DateTime day in new[] { Day1, Day2 })
            {
                symbolDays.AddRange(Enumerable.Range(0, 300).Select(index => new SymbolDay(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, Invariant($"S{index:D3}"), day)));
            }

            List<SymbolDay> picked = RealCache.PickSequential(symbolDays, 1000, seed: 3);

            Assert.AreEqual(1000, picked.Count);
            CollectionAssert.AreEqual(picked, RealCache.PickSequential(symbolDays, 1000, seed: 3));

            // a run is neighbors in the list, each the symbol-day after the one before: never past the last symbol of its day, nor longer
            // than the run length
            List<int> runLengths = new();
            int length = 0;
            for(int index = 0; index < picked.Count; ++index)
            {
                bool next = index > 0 && symbolDays.IndexOf(picked[index]) == symbolDays.IndexOf(picked[index - 1]) + 1;
                Assert.IsFalse(next && picked[index].Day != picked[index - 1].Day, Invariant($"pick {index} runs on into the next day"));
                if(!next && length > 0)
                {
                    runLengths.Add(length);
                }

                length = next ? length + 1 : 1;
            }

            runLengths.Add(length);
            Assert.IsTrue(runLengths.Max() <= RealCache.SequentialRunLength, Invariant($"a run of {runLengths.Max()}"));
            Assert.IsTrue(runLengths.Count < 100, "runs are longer than one symbol-day");
        }
    }
}
