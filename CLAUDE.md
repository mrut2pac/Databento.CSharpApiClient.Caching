# CLAUDE.md — Databento.CSharpApiClient.Caching

Guidelines for working on this repository with Claude Code or any AI coding assistant.

---

## Repo overview

A disk cache and Parquet archive on top of [Databento.CSharpApiClient](https://github.com/mrut2pac/Databento.CSharpApiClient) (.NET 8), so each day of Databento data is paid for once. It depends on the client's NuGet package, Parquet.Net, ZstdSharp.Port and Microsoft.Extensions.Logging.Abstractions, nothing else.

```
src/
  Databento.CSharpApiClient.Caching/            ← the library, the NuGet package: its entry points at the root
    Public/Client, Public/Compaction, Public/Backup  ← the other public types, by feature
    Exceptions/                                 ← the public exceptions
    Archive/, Backup/, Cache/, Client/, Compaction/, Logging/  ← internal
  Databento.CSharpApiClient.Caching.Tool/       ← databento-cache, a .NET tool package released with the library at its version; the library's public API only
benchmarks/
  Databento.CSharpApiClient.Caching.Benchmarks/ ← console app: synthetic data or a copy of an existing cache, times the cache, writes a Markdown report
  express/                                    ← express A/B of two builds of that app on a real cache (ABBA, noise floor), about 12 minutes
tests/
  Databento.CSharpApiClient.Caching.UnitTests/  ← deterministic, no network; the tool's tests too, under Tool/
  Databento.CSharpApiClient.Caching.IntegrationTests/  ← live Databento, costs money; Inconclusive without DATABENTO_API_KEY
  Databento.CSharpApiClient.Caching.Benchmarks.UnitTests/  ← the benchmark app's own tests, on invented day files
.github/workflows/ci.yml                        ← CI: build + unit tests on every push/PR
.github/workflows/publish.yml                   ← packs and pushes to NuGet.org on a v* tag, then creates the tag's GitHub Release from its CHANGELOG section
```

- **The client comes from NuGet**, as for any of its users (`PackageReference`, not a project reference). A client feature the package needs ships in a client release first, and the package then moves to that version.
- **Only the client's public API**: no `InternalsVisibleTo` from the client, no copies of its internals.

---

## Contribution model — PRs only, no direct commits

Every change goes through a Pull Request, squash-merged. Create a feature branch off `main`, build and test locally, push it and open a PR.

---

## Building

```bash
dotnet build Databento.CSharpApiClient.Caching.slnx              # Debug by default
dotnet build Databento.CSharpApiClient.Caching.slnx -c Release
```

Zero warnings required. `GenerateDocumentationFile=true` is enabled and `CS1591` is an error: every public member needs an XML doc comment.

---

## Tests

```bash
dotnet test tests/Databento.CSharpApiClient.Caching.UnitTests
dotnet test tests/Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
```

The unit tests write into temporary folders and never touch the network. A test that needs Windows file locking (an open handle that blocks a delete) is `Inconclusive` elsewhere; the rest run on every OS, the delete retries through a test hook.

**Live tests cost money.** `tests/Databento.CSharpApiClient.Caching.IntegrationTests` downloads whole UTC days from Databento with the key in `DATABENTO_API_KEY` (without it every test is `Inconclusive`; CI builds the project but never runs it). A full run costs under $0.15. `LiveBudget` prices every download first with the free cost endpoint and fails a test, without buying, when the run would pass its cap ($0.25, or `DATABENTO_LIVE_TEST_CAP_USD`); calls the cache must serve run after `CountingTransport.ForbidDownloads()`, which refuses any paid request. Never run them unfiltered without agreeing the cost first; add a test's downloads to `LiveBudget` before it buys anything, and keep the symbols and days cheap. What they check: `EnsureCachedAsync` saving two contracts in one request and then finding them without a request, every cached schema's day against Databento's own record count, which counts in 10-minute units, widening a range to them, so a part of a day it counts must start and end on them; 20 minutes of an ES back month's mbo served from its downloaded day and against the same count, a range across UTC midnight, empty days (not listed: saved; listed but empty: not saved), a batch job, parent-symbol groups against Databento's symbology, a downloaded cache through compaction, a backup split into parts, and restore, and the metadata and symbology pass-throughs against the plain client's answers (free calls).

---

## Measuring a performance change

Measure a change that should make the cache faster or slower with the express A/B: [`benchmarks/express`](benchmarks/express), described in [the benchmark README](benchmarks/Databento.CSharpApiClient.Caching.Benchmarks/README.md#express-ab-of-a-change). It takes about 12 minutes.

1. Publish the benchmark app of the base commit and of the change, each into its own folder.
2. Run `express.ps1` on a cache of real data.
3. Report what `compare-express.py` marks faster or slower.

- **Never trust one run of each build.** Read times move 10 % or more between runs.
- **Run it only on an idle machine,** and only after the machine's owner agrees.
- **A new data type is benchmarked in the release that adds it.** A change that adds a schema, a record kind or a day-file format extends the benchmark app to read it, on synthetic data and on a copy of real data once a cache holds some, with every read checked as the other schemas' are, so the release's own benchmark measures it.
- **The run folders hold results of real data and stay on the machine.** Changelog entries and PRs quote only medians and percent changes from them. A release's own benchmark on a copy of a real cache is the exception: its reports, timings and counts only, go into `benchmarks/results/<version>-real.md` and `<version>-real-dbnpack.md`, and the docs show them above the synthetic ones.

---

## Releasing to NuGet.org

**Code changes and version bumps are separate PRs**, so the history shows each release as its own step. A feature or fix PR adds its entry under CHANGELOG `[Unreleased]` and never touches `<Version>` or `<PackageReleaseNotes>`; the version bump is a `chore:` PR of its own, opened once every PR of the release is merged.

1. Decide whether the live tests must run first. Diff from the last `v*` tag to the commit that will be tagged: a run is needed when anything touches downloads, the day files, the archive or a restore, or when the last full run predates such a change. Price it and agree the cost first (see "Live tests cost money"), run it on that commit, and record the passed count, or "not needed" and why, in the bump PR's Testing section.
2. Sweep the docs for the version being released, before the bump PR: `README.md` (packed into the package, so it is the NuGet page of the version, fixed until the next release) and everything under `benchmarks/`. Read them whole, not only the lines a release touched. Every number, default, option name, behavior and file layout must hold for this version. A figure or report from an older version stays only as a comparison that names its version ("Against 1.6 on the same data, ..."); a table, row or report measured with an older version is measured again with this one or removed, never left beside current numbers as if current. Every schema and day-file format added since the last `v*` tag has rows in the release's own benchmark reports; one missing is a benchmark-app PR merged before the release's benchmark runs. A doc fix found here is a `docs:` PR merged before the bump PR, which itself only carries the version, the release notes, the CHANGELOG section and the release's own benchmark numbers.
3. Bump `<Version>` in the library's csproj, add its `<PackageReleaseNotes>` entry, and cut CHANGELOG `[Unreleased]` into a dated section with its compare link. Each entry of the release notes is one line in the csproj, however long: NuGet's page shows every line break as it is.
4. Merge the bump PR, then tag `main` and push the tag:
   ```bash
   git tag v1.2.3
   git push origin v1.2.3
   ```
5. `publish.yml` builds Release, packs the `.nupkg` and `.snupkg`, and pushes them to NuGet.org through NuGet Trusted Publishing: no API key is stored, but nuget.org needs a Trusted Publishing policy for this repository and `publish.yml`. `--skip-duplicate` makes a tag for a version already on NuGet.org a no-op.

**A package links its own tag.** Its release notes and its README, the package's NuGet page, link the CHANGELOG and the docs at `blob/v<version>/`, not `blob/main/`, which moves on after the release: the csproj names the tag in `<PackageReleaseNotes>`, and pack writes the README with its `blob/main/` links rewritten, leaving the repository's README as it is. CI packs the package and fails if it still links main. A manual `publish.yml` run must be started on the tag `v<version>` as its ref ("Use workflow from"), with its `version` input set to that version without the `v`; nothing checks the two agree. On `main` it would build main's code under that version and link a tag that may not exist. A manual run also creates no GitHub Release.

**Tags are the releases.** A `v*` tag is never deleted or moved: the packages link it, and a patch starts from it. No branch is kept for a released version.

**Patching a released version** that main has moved past, such as 1.9 once 1.10 is out:
1. Branch `release/X.Y` from the version's latest tag only when a fix is needed, and push it: `git switch -c release/1.9 v1.9.1`, `git push -u origin release/1.9`. CI runs on `release/**` as on `main`. A line released before packages linked their tag (1.9 and earlier) first gets that change cherry-picked onto the branch, so the patch does not link main.
2. Fix it there in a PR against `release/X.Y`. Then release it as steps 1 to 5 above say, with `release/X.Y` in place of `main`: the live-tests decision from the diff to the line's last tag, the docs sweep for this version, a `chore:` bump PR with its `<PackageReleaseNotes>` entry and CHANGELOG section, and the tag (`v1.9.2`) on the branch's merged commit; `publish.yml` publishes it.
3. Bring the fix to main if main has the bug too, and add the patch's CHANGELOG section to main's CHANGELOG, so main's history lists every release.
4. Delete the branch: the tag keeps the patch, and the next fix of the line starts from it.

---

## Market data

- **Never commit or share real market data.** Databento's terms forbid redistributing the data it sells, and this repo will be public. No file Databento (or any vendor) delivered goes into the repo, a PR, an issue or a test as it came: not DBN, JSON, CSV or Parquet records, not responses pasted into tests.
- **Fixtures are invented.** Write records by hand, or keep a real file's layout and replace every price, size, count, sequence, statistic and timestamp (`ts_event`, `ts_recv` and the rest) with invented values before it is committed, and say so in a `README.md` next to it. Symbols, instrument ids, record types and the folder files are format, not data, and may stay.

## Coding conventions

- **Dependencies:** the client, Parquet.Net, ZstdSharp.Port and Microsoft.Extensions.Logging.Abstractions only; the tool, a package of its own, adds System.CommandLine 2.0 (3.0 dropped net8.0) and names ZstdSharp.Port, which it compresses DBN with. Logging goes through the options' `ILogger` (`NullLogger.Instance` by default), with `[LoggerMessage]` methods in `Logging/CacheLog.cs` (stable event ids by component, at most 6 template arguments so the rendered message stays invariant, counts, symbols, days and paths but never prices or sizes, and never inside a per-record loop); every caller's logger is wrapped once in `NonThrowingLogger` where its options are copied, so a logger that throws loses its line and changes nothing: never call the caller's logger directly; results still come back as report objects, and progress through `IProgress<T>`.
- **Public surface stays small:** the cached client, `ICachedDatabentoClient` and its extensions, and the client's options, modes, role and event, the compactor, its options and report, the unpacker, its options and report, the day-check API, `EnsureCachedReport`, backup and restore (their options and reports, `IBackupStore`, `LocalDirectoryBackupStore`, `BackupRetention`, `ICacheInUseChecker`, `ExistingCacheFiles`), `DatabentoCacheInfo` and its reports, and the verifier, its options and report and `NotCachedException` and `BatchJobTooExpensiveException` are public; the archive format, naming, file handling, the backup tar (`Backup/`) and the client's download machinery (`Client/`) are `internal`.
- **The cached client's calls are the client's**, async and sync, same names and arguments plus a `CacheMode`, one set per schema the archive has columns for (`Client/CachedSchemas.cs`). A new schema is an archive schema, a row there and its calls: its async call for several symbols also goes on `ICachedDatabentoClient` (with a default implementation that throws `NotSupportedException`, so outside implementations keep compiling), its one-symbol and sync forms in `CachedDatabentoClientExtensions`, and, when the client's `IDatabentoTimeseriesClient` has it, a default implementation in `ICachedDatabentoClient` that serves it with `CacheMode.Use`. `CachedClientInterfaceTests` fails until they are there.
- **New calls get their synchronous forms as extensions only.** A call added to the cached client goes on the class and on `ICachedDatabentoClient` as async, and its sync form goes in `CachedDatabentoClientExtensions`, which serves the class too; the class gets no sync method of its own. The time-series calls' sync forms are extensions too since 2.0.0 (#157), and the batch calls' since 3.0.0.
- **Databento's metadata and symbology calls are passed through uncached** (`CachedDatabentoClient.Metadata.cs`), with the client's names, arguments and defaults, so one client serves the whole Historical API. A metadata call added to the client gets its pass-through here the same way.
- **Its unit tests talk to `FakeDatabento`**, an in-memory Databento behind the client's `IHttpTransport` (time series as a DBN stream of any cached schema, written with the client's `DbnWriter`, dataset range and conditions, symbology), so they exercise the real client. `CachedDatabentoClientCallTests.EveryPublicCall_IsCovered` fails when a call is added without its row in that test.
- **Batch fixtures mimic real folders:** `tests/.../Batch/Samples/` holds the layout of folders Databento made for small jobs (DBN and JSON, zstd or not, split by day, week or symbol, GLBX DBN v3, a never-listed symbol), with every market value invented (see its `README.md`) and the account id in the manifests' URLs replaced. The fake serves them as its jobs' files. What the real folders showed: no `symbology.json` (symbols come from each DBN file's metadata, or each JSON record with `map_symbols`), files cut by `ts_recv`'s UTC date, `split_size` of 1 to 10 GB only, and a submit naming an unlisted symbol accepted.
- **One owner per cache root:** a cached client opened as `CacheRole.Owner` holds `owner.lock` (`Cache/CacheOwnerLock.cs`) while it lives; a `CacheRole.Reader` or `CacheRole.Offline` client takes none and writes nothing (`Client/NonOwnerRefusals.cs`), and an offline client creates no Databento client. A backup leaves `owner.lock` out; a restore holds it for its run, so it refuses beside an owner and no owner opens during it.
- **One run at a time per cache root:** a compaction, a backup, a restore, an unpack and a verify each hold `cache.lock` (`Cache/CacheRootLock.cs`) while they run. A restore also writes `RESTORE_IN_PROGRESS`, which the cached client, the compactor, the backup, the unpacker and the verifier refuse to start on; `DatabentoCacheInfo` takes no lock and reports both; an owner already running is seen by the `owner.lock` the restore takes, and a reader, which takes no lock, is the caller's `ICacheInUseChecker` to report; on Windows the restore also refuses while an archive file is open, as a running client keeps them (best effort: Linux does not lock files).
- **Time comes from the options' internal `Clock`**, a `TimeProvider`, never `DateTime.Now`, so tests drive it.
- **Invariant formatting:** `Invariant($"...")`, from the global `using static System.FormattableString`.
- **Async:** `ConfigureAwait(false)` on every await, as in the client.
- **C# style:** Allman braces, 4-space indent, `this.` on instance members, no `var`, target-typed `new()` where the type is written on the same line (`.editorconfig` makes the full form a build warning wherever the type is apparent), the full `new Type(...)` in a `return` or a method argument. Test names read `Method_Scenario_Expectation`, and test doubles are named `Fake...`.
- **Line length:** a line of code or comment is at most 200 characters, and no shorter limit applies: a doc comment fills each line to about 200, its sentences sharing lines, and wraps at a sentence end or clause near the end of the line rather than inside parentheses or after an article. A longer call or signature breaks after its `(` with one argument per line, and a longer LINQ chain puts each call on its own line starting with `.`, each indented one level (`.editorconfig` sets `max_line_length = 200` for editors' guides; the build does not check it).
- **Folders, not namespaces:** every public type is in the `Databento.CSharpApiClient.Caching` namespace wherever its file is; a new public type goes into the `Public/` folder of its feature, an entry point at the root.
- **LF line endings** (`.gitattributes`); CI runs on Linux.

## Naming

A name says what the thing holds or does, specifically enough that a reader never has to look at its initializer or type to know. These rules apply to every name: public or private, members, parameters, locals, and tests.

- **Bytes say which bytes:** `compressedBytes`, `dbnBytes`, `frameBytes`, `indexBytes`, never `buffer`, `data`, `bytes` or `compressed` alone. A buffer larger than what it holds says so (`frameBuffer`, beside its `frameLength`).
- **Streams end in `Stream` and say what they carry:** `dbnStream`, `tarStream`, `jsonStream`, `lockFileStream`, never `stream`, `file`, `source`, `target`, `tar` or `gzip` alone.
- **Counts, lengths, sizes and offsets are numbers, and say of what:** `dayFileCount`, `compressedLength`, `blockOffset`, `plannedBytes`. A plural noun alone (`files`, `groups`, `kept`, `deleted`) is a collection, never an `int`. A bare plural noun (`Jobs`, `DayFiles`) never names a public count: it ends in `Count` (`DayFileCount`), as `FileCount` does.
- **Booleans read as a fact or an option:** `dbnBufferRented`, `isShuffled`, `allowPooledBuffer`, `overwrite`, never `rented` or `flag` alone.
- **Notification callbacks start with `on`:** an `Action` or `Func` that tells of something that happened is `onBytesRead`, `onDirectoryCreated`, never a name that reads as a value (`bytesRead`, `listed`). A strategy or factory the caller hands in is named for what it does (`deleteFile`, `createContext`).
- **Paths are strings, and say whose:** `manifestPath`, `temporaryPath`, `schemaDirectory`. A `FileInfo` or `DirectoryInfo` is `writtenFile`, `exportDirectory`.
- **Methods say what they produce or do,** with the verb first: `EncodeZstdFrameAsync`, `TryDecompressToStatedSize`, `GetMonthFolder`, `DropListingIfChanged`. Never `Run`, `Process`, `Handle`, `Do`, `Tell`, `Is` or `Create` alone. When two methods of one type are close (`RunAsync` and `RunCompactionAsync`), each name tells them apart.
- **One name, one meaning, within a type and within a method:** no two members, overloads, parameters or locals share a name for different things (`format` for both a `DayFileFormat` and an `ArchiveFormat`, `rowGroup` for both an `int` and a `DecodedRowGroup`). An overload that returns something else gets a name of its own (`EncodeDbnStreamAsync` beside `EncodeDbnAsync`).
- **No member hides a framework type:** no property named `Directory`, `Path`, `File` or `Stream`, which forces a `System.IO.` prefix beside it.
- **Constants say what they limit or hold:** `MaxPooledBufferSize`, `MaxStatedDayDataSize`, `FrameMagicNumber`, never `MaxSize` or `BufferSize` alone. A limit starts with `Max` or `Min`.
- **Units in the name when the type does not carry them:** `costUsd`, `refreshIntervalTicks`, `reportStepBytes`. A `TimeSpan` or `DateTime` carries its own unit.
- **Not findings:** `i`, `j` and `k` as loop indices, `ex` in a `catch`, a lambda parameter in a one-line LINQ call whose meaning is plain, `cancellationToken`, `path` for the one file path of a method, the parameters of a `[LoggerMessage]` method, which name the structured log properties (renamed only with a CHANGELOG entry, see #97), and the names of an interface or base member that an override must keep.
- **A public name that breaks a rule** is renamed by adding the new name and keeping the old one as an `[Obsolete("Use NewName. OldName is removed in X.0.0.")]` forwarder with `[EditorBrowsable(EditorBrowsableState.Never)]`, listed under the CHANGELOG's **Deprecated**. The forwarder is removed in the next major version. Never rename a public member outright in a minor release.
