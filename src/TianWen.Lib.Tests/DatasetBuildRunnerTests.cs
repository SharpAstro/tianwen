using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.AI.Imaging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// End-to-end coverage for <see cref="DatasetBuildRunner"/> (dataset builder P0/#43, the
    /// one-command exit gate). Lays out a synthetic archive (lights under a session directory, a
    /// SHARED dark library beside it), runs the full build, and asserts the complete output contract:
    /// archive-wide calibration resolved + cached, fp16 tiles + JSONL manifest written, pinned split
    /// + PSF/noise report produced, and the in-run zero-skew parity gate green.
    /// </summary>
    public class DatasetBuildRunnerTests(ITestOutputHelper output) : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsrun-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        /// <summary>Copies the fixture lights as header-valid but data-truncated FITS with shifted
        /// DATE-OBS (so they don't dedup against the source lights). Discovery only reads headers,
        /// so the copies form a session that passes the scan and then explodes at register time; 
        /// the fault-isolation case (a bad frame surfacing hours into a bake must skip its session,
        /// never abort the run).</summary>
        private static void WriteTruncatedCopies(string srcDir, string dstDir)
        {
            Directory.CreateDirectory(dstDir);
            foreach (var src in Directory.GetFiles(srcDir, "light_*.fits"))
            {
                var bytes = File.ReadAllBytes(src);
                // Shift the minutes of DATE-OBS (fixture stamps T00:00:0i) for dedup-distinct copies.
                PatchAscii(bytes, "T00:00:0", "T00:59:0");
                File.WriteAllBytes(Path.Combine(dstDir, Path.GetFileName(src)), bytes[..HeaderEnd(bytes)]);
            }
        }

        /// <summary>Patches EVERY occurrence (DATE-OBS plus any sibling date card carrying the same
        /// timestamp) so the exposure start is guaranteed shifted wherever the parser reads it.</summary>
        private static void PatchAscii(byte[] bytes, string find, string replace)
        {
            var findBytes = System.Text.Encoding.ASCII.GetBytes(find);
            var replaceBytes = System.Text.Encoding.ASCII.GetBytes(replace);
            replaceBytes.Length.ShouldBe(findBytes.Length);
            var patched = 0;
            for (var idx = bytes.AsSpan().IndexOf(findBytes); idx >= 0;)
            {
                replaceBytes.CopyTo(bytes, idx);
                patched++;
                var next = bytes.AsSpan(idx + findBytes.Length).IndexOf(findBytes);
                idx = next < 0 ? -1 : idx + findBytes.Length + next;
            }
            patched.ShouldBeGreaterThan(0, $"'{find}' not found -- fixture DATE-OBS format changed?");
        }

        /// <summary>The tiles under <paramref name="dir"/>, without their noise planes, which share the .f16 suffix.</summary>
        private static string[] TileFiles(string dir) =>
            [.. Directory.GetFiles(dir, "*" + DatasetTileExporter.TileExtension, SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(DatasetDegradationExporter.SigmaTileExtension, StringComparison.Ordinal))];

        /// <summary>Byte offset of the end of the primary header (the 2880-block containing END).</summary>
        private static int HeaderEnd(byte[] bytes)
        {
            for (var i = 0; i + 4 <= bytes.Length; i += 80)
            {
                if (bytes[i] == 'E' && bytes[i + 1] == 'N' && bytes[i + 2] == 'D' && bytes[i + 3] == ' ')
                {
                    return (i / 2880 + 1) * 2880;
                }
            }
            throw new InvalidOperationException("No FITS END card found");
        }

        [Fact]
        public async Task Run_SyntheticArchive_ProducesTilesManifestSplitReport_ParityGreen_SkipsBrokenSession()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            // Lights under <root>/M42/LIGHT (a session); darks under <root>/DARK (a shared cal library,
            // resolved by header match -- NOT by folder).
            var lightsDir = Path.Combine(root, "M42", "LIGHT");
            var darksDir = Path.Combine(root, "DARK");
            Directory.CreateDirectory(lightsDir);
            Directory.CreateDirectory(darksDir);
            RgbBayerSyntheticFixture.WriteSyntheticLights(lightsDir);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(darksDir);
            // A second, BROKEN session: header-valid but data-truncated lights. Sorts before M42
            // ("BROKEN" < "M42" ordinal), so it also proves a leading failure doesn't derail the
            // parity gate on the session that does export.
            WriteTruncatedCopies(lightsDir, Path.Combine(root, "BROKEN", "LIGHT"));

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),   // fixture lights are 1s
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,                     // fixture has 8 lights
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
                TestFraction = 0.15,
            };

            // Progress<T> marshals every callback onto the thread pool, so a report can land AFTER
            // this test method has returned. ITestOutputHelper then throws "There is no currently
            // active test", which xUnit v3 raises as a CATASTROPHIC failure: the whole run fails with
            // a zero failed-test count, on whichever arch loses the race. So buffer the reports and
            // write them once the run is over; a late enqueue is then harmless.
            var progressLines = new ConcurrentQueue<string>();
            var progress = new Progress<string>(progressLines.Enqueue);
            var result = await DatasetBuildRunner.RunAsync(options, logger: null, progress: progress, cancellationToken: ct);

            var reported = new List<string>();
            while (progressLines.TryDequeue(out var progressLine))
            {
                reported.Add(progressLine);
                output.WriteLine(progressLine);
            }

            // Where the session's frames went, on the CONSOLE. SessionRegistrar logs a gate line and
            // a census per session, but the CLI's console floor is Warning in Release, so an
            // eleven-hour bake printed 26 warnings and nothing else while 607 of 11,221 lights were
            // dropped. Asserted on the reported line rather than on a log, because the log was never
            // the thing that was missing.
            reported.ShouldContain(
                l => l.Contains("subs (gate -", StringComparison.Ordinal)
                     && l.Contains("registration -", StringComparison.Ordinal),
                "a registered session must report where its frames went, without raising the log floor");

            // Both sessions discovered; the good one registered, the broken one fault-isolated
            // (counted, logged, skipped) instead of aborting the run.
            result.Sessions.ShouldBe(2);
            result.Registered.ShouldBe(1);
            result.Failed.ShouldBe(1);
            result.TotalTiles.ShouldBeGreaterThan(0);

            // The in-run zero-skew gate ran and is byte-exact.
            result.ParityChecked.ShouldBeTrue();
            result.ParityMaxDiff.ShouldBe(0.0);

            // Manifest: one JSONL row per tile.
            File.Exists(result.ManifestPath).ShouldBeTrue();
            var manifestLines = File.ReadAllLines(result.ManifestPath).Count(l => l.Trim().Length > 0);
            manifestLines.ShouldBe(result.TotalTiles);

            // Tiles on disk, and beside every one its noise plane (which shares the .f16 suffix, so is counted apart).
            var tileFiles = TileFiles(Path.Combine(outDir, "tiles"));
            tileFiles.Length.ShouldBe(result.TotalTiles);
            foreach (var tile in tileFiles)
            {
                File.Exists(DatasetDegradationExporter.SigmaPathFor(tile)).ShouldBeTrue($"{tile} has no plane");
            }

            // Calibration was resolved archive-wide and the dark master cached (build-once).
            var mastersDir = Path.Combine(outDir, "masters");
            Directory.Exists(mastersDir).ShouldBeTrue();
            Directory.GetFiles(mastersDir, "master_dark_*.fits").Length.ShouldBe(1);

            // Pinned split + PSF/noise report written.
            File.Exists(result.SplitPath).ShouldBeTrue();
            File.Exists(result.ReportPath).ShouldBeTrue();
            (await File.ReadAllTextAsync(result.ReportPath, ct)).ShouldContain("Field-radius PSF profile");

            // Scratch cleaned up (peak disk bounded to one session).
            Directory.Exists(Path.Combine(outDir, "_scratch")).ShouldBeFalse();

            output.WriteLine($"sessions={result.Sessions} registered={result.Registered} tiles={result.TotalTiles} test={result.TestSessions}");
        }

        [Fact]
        public async Task Run_RequireDark_SkipsSessionWithNoDarkInsteadOfRegisteringUncalibrated()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            // Lights only -- no dark library anywhere, so no master dark can resolve (models a camera
            // whose darks were never shot, e.g. the QHY294/Newtonian rig in the real 2026 archive).
            var lightsDir = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(lightsDir);
            RgbBayerSyntheticFixture.WriteSyntheticLights(lightsDir);

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
                RequireDarkCalibration = true,
            };

            var result = await DatasetBuildRunner.RunAsync(options, logger: null, progress: null, cancellationToken: ct);

            // The one session is discovered but skipped for lack of a dark -- not registered, not a
            // failure, and nothing exported (an uncalibrated N2N pair is not a valid training sample).
            result.Sessions.ShouldBe(1);
            result.Registered.ShouldBe(0);
            result.Failed.ShouldBe(0);
            result.SkippedNoDark.ShouldBe(1);
            result.TotalTiles.ShouldBe(0);
            File.Exists(result.ManifestPath).ShouldBeFalse();
        }

        [Fact]
        public async Task Run_ASessionBakedWithNoCalibrationMaster_RecordsThatNoneWasApplied()
        {
            // "Applied none" and "not recorded" are two answers. A record written before the store captured
            // calibration is null; a session the bake integrated with no dark and no flat (the Seagull 2022-02-05
            // HaOIII once its borrowed broadband flat was refused) records an EMPTY provenance, or every reader
            // of the store, the gradient exporter's HasFlat among them, takes "none" for "unknown".
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var lightsDir = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(lightsDir);
            RgbBayerSyntheticFixture.WriteSyntheticLights(lightsDir);

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var result = await DatasetBuildRunner.RunAsync(options, logger: null, progress: null, cancellationToken: ct);

            result.Registered.ShouldBe(1);
            var record = (await DatasetPsfStore.ReadAsync(result.PsfStorePath, cancellationToken: ct)).Values.ShouldHaveSingleItem();
            record.Calibration.ShouldNotBeNull("no master applied is a fact the store records, not a gap");
            record.Calibration.IsEmpty.ShouldBeTrue();
        }

        /// <summary>Full-file copies with shifted DATE-OBS; a second VALID session (unlike
        /// <see cref="WriteTruncatedCopies"/>, whose copies explode at register time), so the
        /// resume test has two completed sessions to checkpoint.</summary>
        private static void WriteShiftedCopies(string srcDir, string dstDir)
        {
            Directory.CreateDirectory(dstDir);
            foreach (var src in Directory.GetFiles(srcDir, "light_*.fits"))
            {
                var bytes = File.ReadAllBytes(src);
                PatchAscii(bytes, "T00:00:0", "T00:59:0");
                File.WriteAllBytes(Path.Combine(dstDir, Path.GetFileName(src)), bytes);
            }
        }

        /// <summary>
        /// Two builds over one output directory must not both proceed. The failure they produce
        /// otherwise is not a race that merely loses work, it is a wipe that reads like a pipeline
        /// bug: the per-session scratch is deleted in a <c>finally</c>, so the run that finishes
        /// first removes the warped subs the other is still tiling, and the loser dies on
        /// <c>FileNotFoundException: warped_0113.fits</c> while the winner's manifest and PSF record
        /// look perfectly complete. This cost a full 8-minute validation session and about an hour of
        /// misdirected diagnosis, so the guard is pinned rather than trusted.
        ///
        /// <para>Also asserts the two things that make the lock safe to leave in place: it does NOT
        /// survive the process (nothing to clean up by hand after a kill, since a stale lock file
        /// that blocked every later run would be worse than the collision), and the scratch root's
        /// own lock sits BESIDE the tree rather than inside it, or the held handle would block the
        /// per-session wipe it exists to protect.</para>
        /// </summary>
        [Fact]
        public async Task Run_RefusesToStartWhileAnotherBuildHoldsTheOutputDirectory()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "out");
            Directory.CreateDirectory(outDir);
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            // Stand in for the other process by holding its lock exactly as it would.
            var lockPath = Path.Combine(outDir, DatasetBuildRunner.RunLockFileName);
            using (new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var refused = await Should.ThrowAsync<InvalidOperationException>(
                    () => DatasetBuildRunner.RunAsync(options, cancellationToken: ct));
                // Refused before any work: the message has to name the way out, and the archive scan
                // (seek-bound, minutes on a spindle) must not have run.
                refused.Message.ShouldContain(outDir);
                refused.Message.ShouldContain("--out");
                Directory.Exists(Path.Combine(outDir, "tiles")).ShouldBeFalse();
            }

            // The file is deliberately left behind here: a lock is a live handle, never a tombstone,
            // so a leftover path (a copied output directory, a share that kept the entry) must not
            // refuse a run that nothing is actually holding.
            File.Exists(lockPath).ShouldBeTrue();
            var built = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            built.Registered.ShouldBe(1);
            // Neither lock outlives the run, and the scratch tree is gone rather than blocked open.
            File.Exists(lockPath).ShouldBeFalse();
            var scratchRoot = Path.Combine(outDir, "_scratch");
            Directory.Exists(scratchRoot).ShouldBeFalse();
            File.Exists(scratchRoot + ".lock").ShouldBeFalse();
        }

        [Fact]
        public async Task Run_ReportOnly_ReRendersFromTheStore_WithNoArchiveAndNoWork()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "out");
            var built = await DatasetBuildRunner.RunAsync(
                new DatasetBuildOptions
                {
                    ArchiveRoots = [root],
                    OutputDir = outDir,
                    MinExposure = TimeSpan.FromSeconds(0.5),
                    MaxExposure = TimeSpan.FromMinutes(5),
                    MinSubsPerSession = 4,
                    TileSize = 64,
                    CellsPerSession = 20,
                    SubsPerCell = 3,
                },
                cancellationToken: ct);
            built.Registered.ShouldBe(1);
            File.Exists(built.ReportPath).ShouldBeTrue();
            var manifestBefore = File.ReadAllBytes(built.ManifestPath);

            // Delete the archive outright: a re-render must read the OUTPUT directory only, which is
            // what lets it run with the archive disk unmounted. If it still scanned, this would fail
            // rather than merely being slow, which is the point of deleting instead of mocking.
            Directory.Delete(root, recursive: true);
            File.Delete(built.ReportPath);

            var rendered = await DatasetBuildRunner.RunAsync(
                new DatasetBuildOptions { ArchiveRoots = [], OutputDir = outDir, ReportOnly = true },
                cancellationToken: ct);

            File.Exists(rendered.ReportPath).ShouldBeTrue();
            rendered.ReportPath.ShouldBe(built.ReportPath);
            // Session set comes from the manifest, and nothing was registered, exported or measured.
            rendered.Sessions.ShouldBe(1);
            rendered.Registered.ShouldBe(0);
            rendered.Failed.ShouldBe(0);
            rendered.PsfRemeasured.ShouldBe(0);
            rendered.PsfMissing.ShouldBe(0);
            rendered.TotalTiles.ShouldBe(built.TotalTiles);
            // The manifest is a checkpoint a re-render has no business touching.
            File.ReadAllBytes(built.ManifestPath).ShouldBe(manifestBefore);

            var md = await File.ReadAllTextAsync(rendered.ReportPath, ct);
            md.ShouldContain("Field-radius PSF profile");
        }

        [Fact]
        public async Task Run_Resume_SkipsCheckpointedSessions_AndCompletesTheInterruptedOne()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));
            WriteShiftedCopies(m42, Path.Combine(root, "N43", "LIGHT"));

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(2);

            // Simulate a stop that landed AFTER M42's export and DURING N43's: rows append as the
            // LAST step of an export, so the interrupted N43 has none, plus the torn half-row the
            // kill left behind.
            var rows = File.ReadAllLines(first.ManifestPath).Where(l => l.Trim().Length > 0).ToArray();
            var m42Rows = rows.Where(l =>
                JsonSerializer.Deserialize(l, DatasetManifestJsonContext.Default.TileManifestRow)!
                    .SessionId.StartsWith("M42|", StringComparison.Ordinal)).ToArray();
            m42Rows.Length.ShouldBeInRange(1, rows.Length - 1); // both sessions really are in the manifest
            File.WriteAllText(first.ManifestPath, string.Join('\n', m42Rows) + "\n{\"tile\":\"torn-mid-wr");

            var resumedRun = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);

            // M42 checkpointed, N43 re-exported; totals line up with the uninterrupted run.
            resumedRun.Resumed.ShouldBe(1);
            resumedRun.Registered.ShouldBe(1);
            resumedRun.TotalTiles.ShouldBe(first.TotalTiles);
            resumedRun.ParityChecked.ShouldBeTrue(); // the re-exported session fed the parity gate

            // Manifest healed + complete: every row parseable, per-session counts match the
            // uninterrupted run: M42's rows were neither dropped nor duplicated.
            var counts = await DatasetTileExporter.ReadManifestCheckpointsAsync(first.ManifestPath, ct);
            counts.Values.Sum(c => c.TileCount).ShouldBe(first.TotalTiles);
            counts.Single(kv => kv.Key.StartsWith("M42|", StringComparison.Ordinal)).Value.TileCount.ShouldBe(m42Rows.Length);

            // Resume again with everything complete: nothing re-runs, manifest byte-identical.
            var manifestBytes = File.ReadAllBytes(first.ManifestPath);
            var third = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);
            third.Resumed.ShouldBe(2);
            third.Registered.ShouldBe(0);
            third.TotalTiles.ShouldBe(first.TotalTiles);
            third.ParityChecked.ShouldBeFalse(); // nothing exported this run to gate
            File.ReadAllBytes(first.ManifestPath).ShouldBe(manifestBytes);
        }

        /// <summary>
        /// The integrated session master is retained, named with the SAME slug as its tile directory,
        /// and never rewritten once present.
        ///
        /// <para><b>Why this artifact matters more than it looks.</b> The master is the only perishable
        /// output of a build: scratch is wiped per session, so afterwards it exists nowhere, and the
        /// field-radius PSF profile (the input to the deconvolver's position-varying sweep) is measured
        /// ON it. Recovering anything measured there therefore meant registering the whole session
        /// again, which cost two full 7h16m archive re-runs in two days, once for a star-detection fix
        /// and once for an FWHM estimator fix. Neither needed the subs; both needed only a master the
        /// run had already built and discarded.</para>
        ///
        /// <para>The not-rewritten half is the load-bearing assertion. A resume must not spend 108 MB
        /// of I/O per already-retained session, and the write goes via a <c>.partial</c> temp name
        /// precisely so a kill mid-write cannot leave a truncated FITS that a later run would mistake
        /// for a complete one, which is the manifest-claims-missing-tiles bug in another costume.</para>
        /// </summary>
        [Fact]
        public async Task Run_RetainsTheSessionMaster_WithTheTileSlug_AndDoesNotRewriteItOnResume()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var solver = new FixedPlateSolver(new WCS(5.5881, -5.3911) { CRPix1 = 10, CRPix2 = 20, CD1_1 = -0.001, CD1_2 = 0, CD2_1 = 0, CD2_2 = 0.001 });
            var first = await DatasetBuildRunner.RunAsync(options, plateSolver: solver, cancellationToken: ct);
            first.Registered.ShouldBe(1);

            var mastersDir = Path.Combine(outDir, "session-masters");
            // Through the store's own enumerator, never a bare *.fits glob: the coverage sidecar is
            // a .fits in this same folder, so a glob counts every master twice and reports it as an
            // extra master rather than as the new file it is.
            var masters = RetainedMasterStore.EnumerateMasters(outDir).ToArray();
            masters.Length.ShouldBe(1, "one registered session, one retained master");
            // No .partial survives a clean run: the temp name is moved into place, never left behind.
            Directory.GetFiles(mastersDir, "*.partial").ShouldBeEmpty();

            // The master's name is the tile directory's name, so one traces to the other directly.
            var tileDirs = Directory.GetDirectories(Path.Combine(outDir, "tiles"));
            tileDirs.Length.ShouldBe(1);
            Path.GetFileNameWithoutExtension(masters[0]).ShouldBe(Path.GetFileName(tileDirs[0]));

            // It is a readable FITS carrying the integration, not a stub.
            Image.TryReadFitsFile(masters[0], out var master, out var wcs).ShouldBeTrue();
            master.ShouldNotBeNull();
            master.Width.ShouldBeGreaterThan(0);
            master.Height.ShouldBeGreaterThan(0);

            // And it has its place on the sky, though its lights do not say where they point: the solver is asked without it, where it used not to be asked at all.
            solver.Asked.ShouldHaveSingleItem().Origin.ShouldBeNull();
            wcs.ShouldNotBeNull().CenterRA.ShouldBe(5.5881, 1e-6);
            output.WriteLine($"retained master {Path.GetFileName(masters[0])}: {master.Width}x{master.Height}x{master.ChannelCount}");

            // Resume with everything already done: the master must not be rewritten.
            var stampBefore = File.GetLastWriteTimeUtc(masters[0]);
            var lengthBefore = new FileInfo(masters[0]).Length;
            var second = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);
            second.Resumed.ShouldBe(1);
            File.GetLastWriteTimeUtc(masters[0]).ShouldBe(stampBefore);
            new FileInfo(masters[0]).Length.ShouldBe(lengthBefore);

            // Opting out writes nothing, so a caller short of disk can genuinely decline it.
            var optOutDir = Path.Combine(_dir, "out-noretain");
            var third = await DatasetBuildRunner.RunAsync(
                options with { OutputDir = optOutDir, RetainSessionMasters = false }, cancellationToken: ct);
            third.Registered.ShouldBe(1);
            Directory.Exists(Path.Combine(optOutDir, "session-masters")).ShouldBeFalse();
        }

        /// <summary>
        /// <c>--session</c> builds only the named sessions, and the split it writes is the one the whole archive
        /// gets: a store of a few eval fields must hold out exactly what the full bake holds out, or a subset
        /// store silently trains on a test session.
        /// </summary>
        [Fact]
        public async Task Run_WithSessionPatterns_BuildsOnlyTheNamedSessions_AndSplitsOverTheWholeArchive()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));
            WriteShiftedCopies(m42, Path.Combine(root, "N43", "LIGHT"));
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = Path.Combine(_dir, "all"),
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
                TestFraction = 0.5,
            };

            var all = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            all.Registered.ShouldBe(2);
            var subset = await DatasetBuildRunner.RunAsync(
                options with { OutputDir = Path.Combine(_dir, "subset"), SessionPatterns = ["*M42*"] }, cancellationToken: ct);

            subset.Registered.ShouldBe(1);
            var rows = File.ReadAllLines(subset.ManifestPath).Where(l => l.Trim().Length > 0).ToArray();
            rows.Length.ShouldBeGreaterThan(0);
            rows.ShouldAllBe(l => l.Contains("M42", StringComparison.OrdinalIgnoreCase));
            File.ReadAllText(subset.SplitPath).ShouldBe(File.ReadAllText(all.SplitPath));
        }

        /// <summary>
        /// The stop file ends a bake between sessions: the one in progress finishes and is recorded, the next never
        /// starts, the file is consumed, and a resume builds only what is left. A stop file left from an earlier run
        /// is cleared at the start rather than obeyed, or every run after a stop would end before its first session.
        /// </summary>
        [Fact]
        public async Task Run_StopFile_StopsBetweenSessions_AndAResumeBuildsOnlyTheRest()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));
            WriteShiftedCopies(m42, Path.Combine(root, "N43", "LIGHT"));
            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
                TestFraction = 0.5,
                Resume = true,
            };
            var stopPath = Path.Combine(outDir, DatasetBuildRunner.StopFileName);
            Directory.CreateDirectory(outDir);
            File.WriteAllText(stopPath, "left by an earlier run");

            // Raised while the FIRST session builds, synchronously, so the stop is in place before the loop looks.
            var lines = new List<string>();
            var progress = new SyncProgress(line =>
            {
                lines.Add(line);
                if (line.StartsWith("[dataset] (1/2)", StringComparison.Ordinal) && !File.Exists(stopPath))
                {
                    File.WriteAllText(stopPath, "stop");
                }
            });
            var stoppedRun = await DatasetBuildRunner.RunAsync(options, logger: null, progress: progress, cancellationToken: ct);

            lines.ShouldContain(l => l.Contains("cleared a stop file", StringComparison.Ordinal));
            stoppedRun.Stopped.ShouldBeTrue();
            stoppedRun.Registered.ShouldBe(1);
            File.Exists(stopPath).ShouldBeFalse();

            var resumed = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            resumed.Stopped.ShouldBeFalse();
            resumed.Resumed.ShouldBe(1);
            resumed.Registered.ShouldBe(1);
            resumed.TotalTiles.ShouldBeGreaterThan(stoppedRun.TotalTiles);
        }

        private sealed class SyncProgress(Action<string> report) : IProgress<string>
        {
            public void Report(string value) => report(value);
        }

        /// <summary>
        /// A resume re-does a session whose INPUTS changed or whose retained master lacks what the
        /// recipe now writes beside it, and leaves the rest alone. "Are the files there" answered
        /// neither: on the 2026-09-19 store, 37 staged masters lacked the coverage plane every staged
        /// master now carries, and nothing short of deleting their files by hand could make a re-bake
        /// touch only them.
        /// </summary>
        [Fact]
        public async Task Run_Resume_RedoesASessionWhoseInputsMovedOrWhoseMasterIsIncomplete_AndOnlyThat()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));
            var n43 = Path.Combine(root, "N43", "LIGHT");
            WriteShiftedCopies(m42, n43);

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(2);
            var ledgerPath = Path.Combine(outDir, "stats", DatasetSessionLedger.FileName);
            (await DatasetSessionLedger.ReadAsync(ledgerPath, cancellationToken: ct)).Count
                .ShouldBe(2, "every completed session is in the ledger");

            // Nothing moved: everything resumes, nothing is redone, the manifest is byte-identical.
            var manifestBytes = File.ReadAllBytes(first.ManifestPath);
            var quiet = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);
            quiet.Resumed.ShouldBe(2);
            quiet.Redone.ShouldBe(0);
            File.ReadAllBytes(first.ManifestPath).ShouldBe(manifestBytes);

            // One light of N43 re-written: that session's inputs moved, M42's did not.
            var touched = Directory.GetFiles(n43, "*.fits")[0];
            File.SetLastWriteTimeUtc(touched, File.GetLastWriteTimeUtc(touched).AddMinutes(7));
            var afterTouch = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);
            afterTouch.Redone.ShouldBe(1);
            afterTouch.Registered.ShouldBe(1);
            afterTouch.Resumed.ShouldBe(1);
            afterTouch.TotalTiles.ShouldBe(first.TotalTiles, "the redone session's tiles replace the old rows, never join them");
            var counts = await DatasetTileExporter.ReadManifestCheckpointsAsync(first.ManifestPath, ct);
            counts.Values.Sum(c => c.TileCount).ShouldBe(first.TotalTiles);

            // A retained master stripped of its coverage plane is incomplete, and that alone re-does
            // the session: the case of every staged master baked before the plane existed.
            var m42Master = RetainedMasterStore.EnumerateMasters(outDir)
                .Single(p => Path.GetFileName(p).StartsWith("M42", StringComparison.Ordinal));
            // Both slots and both forms: a sidecar is stored compressed, so deleting the logical
            // name alone leaves the real file behind and the master still reads as complete.
            foreach (var logical in new[]
                     {
                         IntegrationFitsWriter.RejectionPathFor(m42Master),
                         IntegrationFitsWriter.CoveragePathFor(m42Master),
                     })
            {
                foreach (var candidate in new[] { logical, IntegrationFitsWriter.CompressedPathFor(logical) })
                {
                    if (File.Exists(candidate))
                    {
                        File.Delete(candidate);
                    }
                }
            }
            var afterStrip = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);
            afterStrip.Redone.ShouldBe(1);
            afterStrip.Resumed.ShouldBe(1);
            IntegrationFitsWriter.TryReadCoverageMap(m42Master, out var coverage).ShouldBeTrue("the redone master carries its plane again");
            coverage?.Release();

            // A store older than the ledger: no entries at all. A session is adopted only when its PSF
            // record PROVES the lights are today's (registered plus dropped, path for path); these
            // records do, so nothing is redone and the ledger is rebuilt from them.
            File.Delete(ledgerPath);
            var adopted = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);
            adopted.Redone.ShouldBe(0);
            adopted.Resumed.ShouldBe(2);
            var entries = await DatasetSessionLedger.ReadAsync(ledgerPath, cancellationToken: ct);
            entries.Count.ShouldBe(2, "adopted sessions are written to the ledger");

            // A record proves the lights and not the recipe, so they are entered as the oldest one a resume keeps (#2815). Such a session
            // stays as it is, and the run says so; one of a recipe before that is made again, as today's.
            entries.Values.ShouldAllBe(static e => e.RecipeVersion == DatasetSessionLedger.OldestKeptRecipe);
            var lines = new List<string>();
            var kept = await DatasetBuildRunner.RunAsync(options with { Resume = true }, logger: null, progress: new SyncProgress(lines.Add), cancellationToken: ct);
            kept.Redone.ShouldBe(0);
            lines.Count(static l => l.Contains($"kept as recipe {DatasetSessionLedger.OldestKeptRecipe} made it; --rebuild-session", StringComparison.Ordinal)).ShouldBe(2);
            var older = entries.Values.First() with { RecipeVersion = DatasetSessionLedger.OldestKeptRecipe - 1 };
            await DatasetSessionLedger.AppendAsync(ledgerPath, older, ct);
            (await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct)).Redone.ShouldBe(1);
            (await DatasetSessionLedger.ReadAsync(ledgerPath, cancellationToken: ct))[older.SessionId].RecipeVersion.ShouldBe(DatasetSessionLedger.RecipeVersion);

            // A record that cannot prove it (one from before the dropped-sub column) reads as stale:
            // missing an edge case is tolerable, skipping a session that should be processed is not.
            File.Delete(ledgerPath);
            var psfPath = Path.Combine(outDir, "stats", DatasetPsfStore.FileName);
            var records = await DatasetPsfStore.ReadAsync(psfPath, cancellationToken: ct);
            File.Delete(psfPath);
            foreach (var record in records.Values)
            {
                await DatasetPsfStore.AppendAsync(psfPath, record with { DroppedSubs = null }, ct);
            }
            var unprovable = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);
            unprovable.Redone.ShouldBe(2, "an unprovable session is re-done, never trusted");
            unprovable.TotalTiles.ShouldBe(first.TotalTiles);
        }

        /// <summary>
        /// A session the recipe before this one made is kept by a resume, tile for tile: the grid moved into the
        /// rectangle every sub reaches (#2980), and that costs no store a bake. The run says which recipe made it.
        /// </summary>
        [Fact]
        public async Task Run_Resume_LeavesASessionOfThePreviousRecipeAsItIs()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };
            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(1);
            var ledgerPath = Path.Combine(outDir, "stats", DatasetSessionLedger.FileName);
            var made = (await DatasetSessionLedger.ReadAsync(ledgerPath, cancellationToken: ct)).Values.ShouldHaveSingleItem();
            made.Program.ShouldBe(BuildInfo.Program);

            // The entry as the previous recipe wrote it: its version, and the fingerprint of that version.
            var frames = (await SessionDiscovery.ScanAsync(options, cancellationToken: ct)).Frames;
            var session = SessionDiscovery.GroupSessions(frames, options).Sessions.ShouldHaveSingleItem();
            var digest = DatasetSessionLedger.CalibrationDigest(CalibrationResolver.Choose(
                session, CalibrationResolver.GroupCalibration(frames.Select(f => f.Frame)), options.RequireGainMatch, options.MaxDarkTemperatureDelta));
            DatasetSessionLedger.FingerprintOf(session, digest, options.RecipeKey()).ShouldBe(made.Fingerprint, "the fingerprint is computed as the run computes it");
            var previous = DatasetSessionLedger.RecipeVersion - 1;
            var older = made with { RecipeVersion = previous, Fingerprint = DatasetSessionLedger.FingerprintOf(session, digest, options.RecipeKey(), previous) };
            await DatasetSessionLedger.AppendAsync(ledgerPath, older, ct);

            var tiles = TileFiles(outDir).Order(StringComparer.Ordinal).ToArray();
            tiles.ShouldNotBeEmpty();
            var tileBytes = tiles.Select(File.ReadAllBytes).ToArray();
            var manifestBytes = File.ReadAllBytes(first.ManifestPath);

            var lines = new List<string>();
            var resumed = await DatasetBuildRunner.RunAsync(options with { Resume = true }, logger: null, progress: new SyncProgress(lines.Add), cancellationToken: ct);

            resumed.Redone.ShouldBe(0);
            resumed.Resumed.ShouldBe(1);
            lines.ShouldContain(l => l.Contains($"kept as recipe {previous} made it", StringComparison.Ordinal));
            TileFiles(outDir).Order(StringComparer.Ordinal).ToArray().ShouldBe(tiles);
            for (var i = 0; i < tiles.Length; i++)
            {
                File.ReadAllBytes(tiles[i]).ShouldBe(tileBytes[i], tiles[i]);
            }
            File.ReadAllBytes(first.ManifestPath).ShouldBe(manifestBytes);
            (await DatasetSessionLedger.ReadAsync(ledgerPath, cancellationToken: ct))[older.SessionId].RecipeVersion.ShouldBe(previous);
        }

        /// <summary>
        /// A resume redoes a session whose lights moved and resumes the rest, and <c>--rebuild-session</c>
        /// rebuilds exactly the sessions it names.
        /// </summary>
        [Fact]
        public async Task Run_Resume_RedoesAMovedSession_AndRebuildsOnlyTheNamedSessions()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));
            var n43 = Path.Combine(root, "N43", "LIGHT");
            WriteShiftedCopies(m42, n43);

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(2);

            // A session whose lights moved since is redone; the other resumes.
            var touched = Directory.GetFiles(n43, "*.fits")[0];
            File.SetLastWriteTimeUtc(touched, File.GetLastWriteTimeUtc(touched).AddMinutes(7));
            var afterTouch = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);
            afterTouch.Redone.ShouldBe(1, "the session whose lights moved");
            afterTouch.Resumed.ShouldBe(1);

            // Named rebuilds: exactly the matching session, case-insensitively; a pattern matching nothing
            // rebuilds nothing.
            var named = await DatasetBuildRunner.RunAsync(
                options with { Resume = true, RebuildSessionPatterns = ["*m42*"] }, cancellationToken: ct);
            named.Redone.ShouldBe(1);
            named.Resumed.ShouldBe(1);
            named.TotalTiles.ShouldBe(first.TotalTiles, "the rebuilt session's tiles replace its rows, never join them");

            var none = await DatasetBuildRunner.RunAsync(
                options with { Resume = true, RebuildSessionPatterns = ["*no-such-session*"] }, cancellationToken: ct);
            none.Redone.ShouldBe(0);
            none.Resumed.ShouldBe(2);
        }

        /// <summary>
        /// A kept session of an older recipe stays whole (#2914's review): where a resume would register it again, to recover its
        /// retained master or to measure a PSF record from its lights, it is made again, so no stack of today's recipe is left beside
        /// the older one's tiles. A re-measure that reads the retained master leaves it kept.
        /// </summary>
        [Fact]
        public async Task Run_Resume_MakesAKeptSessionAgain_WhereItWouldBeRegisteredAgain()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };
            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(1);
            var ledgerPath = Path.Combine(outDir, "stats", DatasetSessionLedger.FileName);
            var psfPath = Path.Combine(outDir, "stats", DatasetPsfStore.FileName);

            // The store as an older recipe left it: with no ledger, a record that proves the lights is entered as the oldest kept one.
            async Task<string> KeptAsync()
            {
                File.Delete(ledgerPath);
                (await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct)).Redone.ShouldBe(0);
                var entry = (await DatasetSessionLedger.ReadAsync(ledgerPath, cancellationToken: ct)).Values.ShouldHaveSingleItem();
                entry.RecipeVersion.ShouldBe(DatasetSessionLedger.OldestKeptRecipe);
                return entry.SessionId;
            }

            async Task MadeAgainAsync(DatasetBuildOptions resume, string night)
            {
                var run = await DatasetBuildRunner.RunAsync(resume, cancellationToken: ct);
                run.Redone.ShouldBe(1);
                run.TotalTiles.ShouldBe(first.TotalTiles);
                RetainedMasterStore.Exists(outDir, night).ShouldBeTrue();
                (await DatasetSessionLedger.ReadAsync(ledgerPath, cancellationToken: ct))[night].RecipeVersion
                    .ShouldBe(DatasetSessionLedger.RecipeVersion);
            }

            // Its retained master measured again is the older recipe's own stack, so it stays kept.
            var night = await KeptAsync();
            (await DatasetBuildRunner.RunAsync(options with { Resume = true, ForcePsfRemeasure = true }, cancellationToken: ct))
                .Redone.ShouldBe(0);

            // Its retained master gone.
            RetainedMasterStore.Remove(outDir, night);
            await MadeAgainAsync(options with { Resume = true }, night);

            // Its PSF record gone, and asked for.
            night = await KeptAsync();
            File.Delete(psfPath);
            await MadeAgainAsync(options with { Resume = true, FillMissingPsf = true }, night);
        }

        /// <summary>
        /// A night that is re-done takes its two flip sides with it (#2891's review). A side is written under an id of
        /// its own, so clearing the night's id alone kept the side's old master (the store never writes over a file that
        /// is there) and put the side's new rows beside its old ones, every tile of it counted twice, while the ledger
        /// said the night was baked by today's recipe.
        /// </summary>
        [Fact]
        public async Task Run_Resume_ARedoneNightTakesItsFlipSidesWithIt()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };
            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(1);

            // What an earlier bake left of the night's two sides: a master, tiles and their rows. This archive's session
            // crosses no meridian, so nothing writes a side again and whatever is found afterwards is a leftover.
            var night = (await DatasetTileExporter.ReadManifestCheckpointsAsync(first.ManifestPath, ct)).Keys.ShouldHaveSingleItem();
            var nightRow = JsonSerializer.Deserialize(
                File.ReadLines(first.ManifestPath).First(), DatasetManifestJsonContext.Default.TileManifestRow).ShouldNotBeNull();
            RetainedMasterStore.TryRead(outDir, night, out var master).ShouldBeTrue();
            string[] sides = [.. new[] { SessionRegistrar.FlipSideFirst, SessionRegistrar.FlipSideSecond }
                .Select(side => $"{night}|{ImagingSession.FlipSideKey}={side}")];
            string SideTiles(string side) => Path.Combine(outDir, "tiles", DatasetTileExporter.Sanitize(side));
            foreach (var side in sides)
            {
                RetainedMasterStore.Write(outDir, side, master!, frameCount: 4).ShouldBeTrue();
                Directory.CreateDirectory(SideTiles(side));
                File.WriteAllBytes(Path.Combine(SideTiles(side), "old" + DatasetTileExporter.TileExtension), [0, 0]);
                await DatasetTileExporter.AppendManifestAsync(first.ManifestPath,
                    [nightRow with { SessionId = side, Tile = $"tiles/{DatasetTileExporter.Sanitize(side)}/old{DatasetTileExporter.TileExtension}" }], ct);
            }
            master!.Release();
            (await DatasetTileExporter.ReadManifestCheckpointsAsync(first.ManifestPath, ct)).Keys.ShouldBe([night, .. sides], ignoreOrder: true);

            var redone = await DatasetBuildRunner.RunAsync(
                options with { Resume = true, RebuildSessionPatterns = ["*M42*"] }, cancellationToken: ct);

            redone.Redone.ShouldBe(1);
            var after = await DatasetTileExporter.ReadManifestCheckpointsAsync(first.ManifestPath, ct);
            after.Keys.ShouldHaveSingleItem("the sides' old rows went with the night's").ShouldBe(night);
            after[night].TileCount.ShouldBe(first.TotalTiles);
            RetainedMasterStore.Exists(outDir, night).ShouldBeTrue("the night has its new master");
            foreach (var side in sides)
            {
                RetainedMasterStore.Exists(outDir, side).ShouldBeFalse($"{side}: the old master");
                Directory.Exists(SideTiles(side)).ShouldBeFalse($"{side}: the old tiles");
            }
        }

        /// <summary>
        /// A forced PSF re-measure must read the RETAINED master instead of re-registering the session.
        /// This is the payoff for retention and the whole reason it exists: re-registering every
        /// exported session costs a full re-read of the archive (measured at over seven hours on the
        /// real one) for a measurement that never needed the subs, only the master they produced.
        ///
        /// <para>Asserted as a MATCHED PAIR, because a counter on its own proves nothing: force once
        /// with the master present and once with it deleted, and the two runs must disagree. Without
        /// the second half a counter that was simply always incremented would pass.</para>
        ///
        /// <para>The sub metrics are why the prior RECORD is needed as well as the FITS. They come from
        /// the frame gate at registration time and exist nowhere on a master, so they are carried
        /// through from the stored record verbatim, which is also what makes a gap-fill
        /// (<c>--fill-missing-psf</c>, no record by definition) unable to use this path.</para>
        /// </summary>
        [Fact]
        public async Task Run_ForcedPsfRemeasure_ReadsTheRetainedMaster_InsteadOfReRegistering()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "remeasure-archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "remeasure-out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(1);
            first.PsfRemeasuredFromMaster.ShouldBe(0, "nothing to re-measure on a first run");

            var masters = RetainedMasterStore.EnumerateMasters(outDir).ToArray();
            masters.Length.ShouldBe(1);
            var before = await DatasetPsfStore.ReadAsync(first.PsfStorePath, null, ct);
            before.Count.ShouldBe(1);
            var priorRecord = before.Values.Single();

            // Force a re-measure with the master on disk: it must take the cheap path.
            var stampBefore = File.GetLastWriteTimeUtc(masters[0]);
            var cheap = await DatasetBuildRunner.RunAsync(
                options with { Resume = true, ForcePsfRemeasure = true }, cancellationToken: ct);

            cheap.PsfRemeasured.ShouldBe(1);
            cheap.PsfRemeasuredFromMaster.ShouldBe(1, "the retained master was there, so nothing needed re-registering");
            cheap.Registered.ShouldBe(0, "a re-measure from a retained master registers nothing");
            // Reading a master must not rewrite it.
            File.GetLastWriteTimeUtc(masters[0]).ShouldBe(stampBefore);

            // The record is refreshed, and the parts that cannot be re-derived from a master are
            // carried through rather than lost or invented.
            var after = await DatasetPsfStore.ReadAsync(cheap.PsfStorePath, null, ct);
            var refreshed = after.Values.Single();
            refreshed.SessionId.ShouldBe(priorRecord.SessionId);
            refreshed.OpticalTrain.ShouldBe(priorRecord.OpticalTrain);
            refreshed.MasterStrategy.ShouldBe(priorRecord.MasterStrategy, "the strategy is the master's, never re-guessed");
            refreshed.SubFwhm.ShouldBe(priorRecord.SubFwhm, "sub metrics exist only in the record");
            refreshed.SubHfd.ShouldBe(priorRecord.SubHfd);
            refreshed.SubEllipticity.ShouldBe(priorRecord.SubEllipticity);
            // Master-derived values are genuinely re-measured off the same pixels, so they reproduce.
            refreshed.MasterNoiseRelative.ShouldBe(priorRecord.MasterNoiseRelative, tolerance: 1e-9);
            refreshed.BinsByChannel.ShouldNotBeNull();
            priorRecord.BinsByChannel.ShouldNotBeNull();
            refreshed.BinsByChannel.Length.ShouldBe(priorRecord.BinsByChannel.Length);
            refreshed.BinsByChannel[0].Length.ShouldBe(priorRecord.BinsByChannel[0].Length);

            output.WriteLine(
                $"cheap re-measure: remeasured={cheap.PsfRemeasured} fromMaster={cheap.PsfRemeasuredFromMaster} registered={cheap.Registered}");

            // The other half of the pair: delete the master and force again. Same options, same
            // archive, and now it MUST fall back to re-registering, which is what proves the counter
            // above is discriminating rather than always set.
            File.Delete(masters[0]);
            var expensive = await DatasetBuildRunner.RunAsync(
                options with { Resume = true, ForcePsfRemeasure = true }, cancellationToken: ct);

            expensive.PsfRemeasured.ShouldBe(1);
            expensive.PsfRemeasuredFromMaster.ShouldBe(0, "no retained master, so it had to re-register");
            expensive.Registered.ShouldBe(1);
            // Re-registering re-retains, so the next forced re-measure would be cheap again.
            File.Exists(masters[0]).ShouldBeTrue();

            output.WriteLine(
                $"fallback re-measure: remeasured={expensive.PsfRemeasured} fromMaster={expensive.PsfRemeasuredFromMaster} registered={expensive.Registered}");
        }

        /// <summary>
        /// The measure-only pass (<c>RemeasureSubs</c>) gives an existing record's subs an identity by
        /// re-reading the lights and nothing else: nothing registers, the master's fields carry over
        /// byte for byte, and the record says its subs are now the gate's survivors. Beside it, a record
        /// written by a fresh run already carries the identity, aligned with its widths, so the pass is
        /// for the archive's older records and not a step every build needs.
        /// </summary>
        [Fact]
        public async Task Run_RemeasureSubs_RewritesThePerSubArraysWithoutRegistering_AndKeepsTheMastersFields()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "subs-archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "subs-out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(1);
            var prior = (await DatasetPsfStore.ReadAsync(first.PsfStorePath, null, ct)).Values.Single();

            // A fresh record carries the identity already, aligned with the widths, and names the
            // registered set as what the arrays describe.
            prior.SubSelection.ShouldBe(DatasetPsfNoiseReport.SubsRegistered);
            prior.SubFile.ShouldNotBeNull();
            prior.SubFile.Length.ShouldBe(prior.SubFwhm.Length);
            prior.SubEpochUtc.ShouldNotBeNull();
            prior.SubEpochUtc.Length.ShouldBe(prior.SubFwhm.Length);
            prior.SubAirmass.ShouldNotBeNull();
            prior.SubAirmass.Length.ShouldBe(prior.SubFwhm.Length);
            prior.SubFile.ShouldAllBe(f => File.Exists(f), "each sub names the light it was measured on");
            // The synthetic lights carry no site and no target, so the air mass is unknown, not a number.
            prior.SubAirmass.ShouldAllBe(a => float.IsNaN(a));

            var subs = await DatasetBuildRunner.RunAsync(
                options with { Resume = true, RemeasureSubs = true }, cancellationToken: ct);
            subs.PsfSubsRemeasured.ShouldBe(1);
            subs.Registered.ShouldBe(0, "the measure-only pass registers nothing");
            subs.PsfRemeasured.ShouldBe(0, "and it is not a master re-measure");

            var after = (await DatasetPsfStore.ReadAsync(subs.PsfStorePath, null, ct)).Values.Single();
            after.SubSelection.ShouldBe(DatasetPsfNoiseReport.SubsGateSurvivors);
            after.SubFile.ShouldNotBeNull();
            after.SubFile.Length.ShouldBe(after.SubFwhm.Length);
            after.SubFile.Length.ShouldBeGreaterThan(0);
            // Every light the fixture writes registers, so the survivors ARE the registered set here and
            // the same frame measures the same width on the same pixels through the same analyzer.
            after.SubFile.OrderBy(f => f, StringComparer.Ordinal).ShouldBe(prior.SubFile.OrderBy(f => f, StringComparer.Ordinal));
            for (var i = 0; i < after.SubFile.Length; i++)
            {
                var j = Array.IndexOf(prior.SubFile, after.SubFile[i]);
                after.SubFwhm[i].ShouldBe(prior.SubFwhm[j]);
                after.SubEpochUtc![i].ShouldBe(prior.SubEpochUtc[j]);
            }

            // Carried over, never re-derived: the master did not change.
            after.MasterNoiseRelative.ShouldBe(prior.MasterNoiseRelative);
            after.MasterStrategy.ShouldBe(prior.MasterStrategy);
            after.OpticalTrain.ShouldBe(prior.OpticalTrain);
            after.RadiusSampling.ShouldBe(prior.RadiusSampling);

            // The two passes are separate by construction.
            await Should.ThrowAsync<ArgumentException>(() => DatasetBuildRunner.RunAsync(
                options with { Resume = true, RemeasureSubs = true, ForcePsfRemeasure = true }, cancellationToken: ct));

            output.WriteLine($"subs re-measure: {subs.PsfSubsRemeasured} session(s), {after.SubFile.Length} subs, selection {after.SubSelection}");
        }

        private DatasetBuildOptions DebayerOptions(string name, out string root)
        {
            root = Path.Combine(_dir, name + "-archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));
            return new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = Path.Combine(_dir, name + "-out"),
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };
        }

        /// <summary>A store is baked by one named demosaic that keeps colour: None and Auto are refused up front.</summary>
        [Theory]
        [InlineData(DebayerAlgorithm.None)]
        [InlineData(DebayerAlgorithm.BilinearMono)]
        [InlineData(DebayerAlgorithm.Auto)]
        public async Task Run_RefusesADebayerAStoreCannotBeBakedBy(DebayerAlgorithm debayer)
        {
            var options = DebayerOptions("refused-" + debayer, out _);
            await Should.ThrowAsync<ArgumentException>(() => DatasetBuildRunner.RunAsync(
                options with { Debayer = debayer }, cancellationToken: TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// Every call in <see cref="DatasetBuildRunner"/> that measures or registers frames hands on <c>options.Debayer</c>, so the
        /// measure-only subs pass cannot drift back to the VNG default while the build uses another demosaic. A source guard,
        /// because the per-sub widths this fixture gives are identical under VNG and MHCHeld, so a behaviour test cannot see it.
        /// </summary>
        [Fact]
        [Trait("Category", "Invariant")]
        public void EveryMeasureAndRegisterCallInTheRunnerPassesTheDebayerOption()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string? file = null;
            while (dir is not null && file is null)
            {
                var candidate = Path.Combine(dir.FullName, "src", "TianWen.AI.Imaging", "DatasetBuildRunner.cs");
                file = File.Exists(candidate) ? candidate : null;
                dir = dir.Parent;
            }

            if (file is null)
            {
                return; // sources not beside the binary (a packaged run)
            }

            var text = File.ReadAllText(file);
            var calls = System.Text.RegularExpressions.Regex.Matches(text, @"\b(MeasureAsync|RemeasureSubsAsync|RegisterAsync)\s*\(");
            calls.Count.ShouldBeGreaterThanOrEqualTo(2, "the runner's registration and subs-remeasure calls were expected");
            foreach (System.Text.RegularExpressions.Match m in calls)
            {
                var end = text.IndexOf(';', m.Index);
                text.AsSpan(m.Index, end - m.Index).Contains("debayerAlgorithm: options.Debayer", StringComparison.Ordinal)
                    .ShouldBeTrue($"{m.Groups[1].Value} at offset {m.Index} must follow the build's demosaic");
            }
        }

        /// <summary>
        /// <c>Debayer</c> reaches the registration (a build by MHCHeld has a different master than one by VNG), and the
        /// measure-only subs pass runs under that option and reproduces the build's per-sub HFD (and the green width where
        /// the fixture's profile fit yields one; on this synthetic field it does not). That the pass hands the
        /// option on is pinned by the source guard above, not here.
        /// </summary>
        [Fact]
        public async Task Run_Debayer_ReachesRegistration_AndTheRemeasureSubsPassReproducesTheBuildHfd()
        {
            var ct = TestContext.Current.CancellationToken;
            // A session above the drizzle gate is Bayer-drizzled and demosaics nothing; the gate is set out of reach so
            // this one is demosaiced and warped, which is the path the option governs.
            var options = DebayerOptions("debayer", out _) with { DrizzleMinFrames = DatasetSyntheticFixtures.DrizzlesNothing };

            var vngRun = await DatasetBuildRunner.RunAsync(
                options with { OutputDir = Path.Combine(_dir, "debayer-vng-out"), Debayer = DebayerAlgorithm.VNG }, cancellationToken: ct);
            var vng = (await DatasetPsfStore.ReadAsync(vngRun.PsfStorePath, null, ct)).Values.Single();

            var heldOptions = options with { Debayer = DebayerAlgorithm.MHCHeld };
            var heldRun = await DatasetBuildRunner.RunAsync(heldOptions, cancellationToken: ct);
            var held = (await DatasetPsfStore.ReadAsync(heldRun.PsfStorePath, null, ct)).Values.Single();

            output.WriteLine($"noise vng {vng.MasterNoiseRelative} held {held.MasterNoiseRelative}; ell equal {held.SubEllipticity.SequenceEqual(vng.SubEllipticity)}");
            held.MasterNoiseRelative.ShouldNotBe(vng.MasterNoiseRelative, "the demosaic reached the registration, so the master differs");

            var subs = await DatasetBuildRunner.RunAsync(
                heldOptions with { Resume = true, RemeasureSubs = true }, cancellationToken: ct);
            subs.PsfSubsRemeasured.ShouldBe(1);
            var after = (await DatasetPsfStore.ReadAsync(subs.PsfStorePath, null, ct)).Values.Single();
            for (var i = 0; i < after.SubFile!.Length; i++)
            {
                var j = Array.IndexOf(held.SubFile!, after.SubFile[i]);
                j.ShouldBeGreaterThanOrEqualTo(0);
                // NaN equals NaN under ShouldBe, so a column is compared only where it holds a real width.
                float.IsFinite(after.SubHfd[i]).ShouldBeTrue("a NaN HFD would make the comparison vacuous");
                after.SubHfd[i].ShouldBe(held.SubHfd[j], "the subs pass reproduces the build's HFD");
                // This synthetic star field gives the green profile fit nothing to fit (NaN in both), so the green
                // width is pinned only where a fit exists; the HFD above is the column this test stands on.
                float.IsNaN(after.SubFwhmGreen![i]).ShouldBe(float.IsNaN(held.SubFwhmGreen![j]));
                if (float.IsFinite(held.SubFwhmGreen[j]))
                {
                    after.SubFwhmGreen[i].ShouldBe(held.SubFwhmGreen[j], "the subs pass reproduces the build's green width");
                }
            }
        }

        /// <summary>
        /// A resumed run must not narrow the PSF/noise report. It used to: the report was in-memory
        /// derived state rewritten at the end of every run, so resuming an archive where only one
        /// session needed work replaced a whole-archive report with a one-session one, and the rest
        /// could not be recovered (the field-radius profile is measured on the session master, which
        /// lives in scratch wiped per session). This drives a real two-session build, resumes it, and
        /// asserts the rendered report still describes BOTH.
        /// </summary>
        [Fact]
        public async Task Run_Resume_KeepsThePsfReportCoveringEverySessionEverMeasured()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));
            WriteShiftedCopies(m42, Path.Combine(root, "N43", "LIGHT"));

            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = Path.Combine(_dir, "out"),
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(2);
            var fullReport = await File.ReadAllTextAsync(first.ReportPath, ct);
            fullReport.ShouldContain("- Sessions: 2");
            (await DatasetPsfStore.ReadAsync(first.PsfStorePath, cancellationToken: ct)).Count.ShouldBe(2);

            // Resume with everything already exported: nothing is re-registered, which is precisely
            // the case that used to destroy the report.
            var resumed = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);
            resumed.Registered.ShouldBe(0);
            resumed.Resumed.ShouldBe(2);
            resumed.PsfMissing.ShouldBe(0);

            var afterResume = await File.ReadAllTextAsync(first.ReportPath, ct);
            afterResume.ShouldContain("- Sessions: 2");
            // Byte-identical, not merely non-empty: rebuilt from the store in a deterministic order,
            // so a resume is a no-op on the report rather than a re-derivation that could drift.
            afterResume.ShouldBe(fullReport);
        }

        /// <summary>
        /// --fill-missing-psf fills GAPS and --force-psf RE-MEASURES REGARDLESS, and the difference matters
        /// because the sessions whose records are wrong after an estimator change are exactly the ones
        /// that already have a record. The gap-fill cannot reach them by construction, so before the
        /// force flag existed the only way to re-measure was to delete the whole store by hand, which
        /// also discarded the records of sessions that were still fine.
        /// </summary>
        [Fact]
        public async Task Run_ForcePsf_ReMeasuresSessionsThatAlreadyHaveARecord_WhereFillMissingPsfWillNot()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = Path.Combine(_dir, "out"),
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(1);
            var tilesDir = Path.Combine(options.OutputDir, "tiles");
            var tilesAfterFirst = TileFiles(tilesDir).Length;

            // Gap-fill has no gap to fill, so it resumes without measuring anything.
            var regen = await DatasetBuildRunner.RunAsync(
                options with { Resume = true, FillMissingPsf = true }, cancellationToken: ct);
            regen.Resumed.ShouldBe(1);
            regen.PsfRemeasured.ShouldBe(0);

            // Force re-measures the very same session.
            var forced = await DatasetBuildRunner.RunAsync(
                options with { Resume = true, ForcePsfRemeasure = true }, cancellationToken: ct);
            forced.PsfRemeasured.ShouldBe(1);
            forced.Resumed.ShouldBe(0);
            // A PSF-only pass used to count as Registered, because it re-registered the session purely
            // to rebuild the master the measurement needs. It no longer has to: the master was retained
            // at export, so the re-measure reads it and registers NOTHING. That is the point of
            // retention, and on the real archive it is the difference between minutes and seven hours.
            // Both counters are asserted, since PsfRemeasured alone cannot say which path ran.
            forced.Registered.ShouldBe(0);
            forced.PsfRemeasuredFromMaster.ShouldBe(1);

            // Tiles are untouched by a re-measure, and the tile count is still banked.
            TileFiles(tilesDir).Length.ShouldBe(tilesAfterFirst);
            forced.TotalTiles.ShouldBe(first.TotalTiles);

            // Last-wins by id, so the store gained a line but the report still covers one session.
            var store = await DatasetPsfStore.ReadAsync(first.PsfStorePath, cancellationToken: ct);
            store.Count.ShouldBe(1);
            (await File.ReadAllLinesAsync(first.PsfStorePath, ct))
                .Count(l => l.Trim().Length > 0).ShouldBe(2);
        }

        /// <summary>
        /// The manifest is a claim about the past, not proof. Deleting a session's tiles used to leave
        /// resume reporting "already exported", skipping it, and finishing with exit 0 while counting
        /// tiles that were gone; the manifest and the filesystem then disagreed with nothing to say
        /// so. A checkpoint is now honoured only if the tiles are actually there.
        /// </summary>
        [Fact]
        public async Task Run_Resume_ReRegistersASessionWhoseTilesWentMissing()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(1);
            first.TotalTiles.ShouldBeGreaterThan(0);

            // Wipe the tiles but leave the manifest claiming them, exactly the state a manual cleanup
            // (or a half-deleted output dir) leaves behind.
            var tileDir = Directory.GetDirectories(Path.Combine(outDir, "tiles")).Single();
            Directory.Delete(tileDir, recursive: true);

            var resumed = await DatasetBuildRunner.RunAsync(options with { Resume = true }, cancellationToken: ct);

            resumed.Resumed.ShouldBe(0);        // NOT treated as already done
            resumed.Registered.ShouldBe(1);     // re-registered instead
            resumed.TotalTiles.ShouldBe(first.TotalTiles);
            TileFiles(tileDir).Length.ShouldBe(first.TotalTiles);
            (await DatasetTileExporter.ReadManifestCheckpointsAsync(first.ManifestPath, ct)).Values.Sum(c => c.TileCount)
                .ShouldBe(first.TotalTiles, "the new rows replace the old ones, never join them");
        }

        /// <summary>
        /// A session with no manifest rows (a run killed between writing its master and appending its rows, or a run without
        /// <c>--resume</c> into a used folder) is baked from nothing (#2980): the retained master is never written over, so an old
        /// one would stand beside the new tiles, and a tile file of another grid would be counted for a new one.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Run_ASessionWithNoManifestRows_KeepsNeitherTheOldMasterNorItsTileFiles(bool resume)
        {
            var ct = TestContext.Current.CancellationToken;
            var (options, first, night) = await BakeOneNightAsync(ct);
            var outDir = options.OutputDir;

            RetainedMasterStore.TryRead(outDir, night, out var master).ShouldBeTrue();
            var width = master!.Width;
            master.Release();
            // Another image as its retained master, and tile files no row will list, in the night's folder and its sides'.
            var other = new Image([new float[8, 8]], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { SensorType = SensorType.Monochrome });
            RetainedMasterStore.Remove(outDir, night);
            RetainedMasterStore.Write(outDir, night, other).ShouldBeTrue();
            string[] sides = [.. new[] { SessionRegistrar.FlipSideFirst, SessionRegistrar.FlipSideSecond }
                .Select(side => $"{night}|{ImagingSession.FlipSideKey}={side}")];
            string TilesOf(string id) => Path.Combine(outDir, "tiles", DatasetTileExporter.Sanitize(id));
            var stray = "x999_y999_master" + DatasetTileExporter.TileExtension;
            File.WriteAllBytes(Path.Combine(TilesOf(night), stray), [0, 0]);
            foreach (var side in sides)
            {
                RetainedMasterStore.Write(outDir, side, other).ShouldBeTrue();
                Directory.CreateDirectory(TilesOf(side));
                File.WriteAllBytes(Path.Combine(TilesOf(side), stray), [0, 0]);
            }
            if (resume)
            {
                await DatasetTileExporter.RemoveSessionRowsAsync(first.ManifestPath, [night], ct);
            }

            var again = await DatasetBuildRunner.RunAsync(options with { Resume = resume }, cancellationToken: ct);

            again.Registered.ShouldBe(1);
            again.Failed.ShouldBe(0);
            RetainedMasterStore.TryRead(outDir, night, out var rebuilt).ShouldBeTrue();
            rebuilt!.Width.ShouldBe(width, "the night has the master of this run");
            rebuilt.Release();
            var listed = (await File.ReadAllLinesAsync(first.ManifestPath, ct))
                .Select(static l => JsonSerializer.Deserialize(l, DatasetManifestJsonContext.Default.TileManifestRow).ShouldNotBeNull().Tile)
                .Select(t => Path.Combine(outDir, t.Replace('/', Path.DirectorySeparatorChar)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            TileFiles(TilesOf(night)).ShouldAllBe(f => listed.Contains(f), "only the listed tiles stand");
            TileFiles(TilesOf(night)).Length.ShouldBe(listed.Count);
            foreach (var side in sides)
            {
                RetainedMasterStore.Exists(outDir, side).ShouldBeFalse($"{side}: the old master");
                Directory.Exists(TilesOf(side)).ShouldBeFalse($"{side}: the old tiles");
            }
        }

        /// <summary>A PSF-only pass registers the session again and leaves its tiles and its master as they are.</summary>
        [Fact]
        public async Task Run_APsfOnlyPass_LeavesTilesAndMasterAlone()
        {
            var ct = TestContext.Current.CancellationToken;
            var (options, _, night) = await BakeOneNightAsync(ct);
            var outDir = options.OutputDir;
            File.Delete(Path.Combine(outDir, "stats", DatasetPsfStore.FileName));
            var tileDir = Path.Combine(outDir, "tiles", DatasetTileExporter.Sanitize(night));
            File.WriteAllBytes(Path.Combine(tileDir, "stray" + DatasetTileExporter.TileExtension), [0, 0]);
            var tiles = TileFiles(tileDir);
            var masterBytes = await File.ReadAllBytesAsync(RetainedMasterStore.PathFor(outDir, night), ct);

            var psf = await DatasetBuildRunner.RunAsync(options with { Resume = true, FillMissingPsf = true }, cancellationToken: ct);

            psf.PsfRemeasured.ShouldBe(1);
            TileFiles(tileDir).ShouldBe(tiles, ignoreOrder: true);
            (await File.ReadAllBytesAsync(RetainedMasterStore.PathFor(outDir, night), ct)).ShouldBe(masterBytes);
        }

        private async Task<(DatasetBuildOptions Options, DatasetBuildRunner.RunResult First, string Night)> BakeOneNightAsync(CancellationToken ct)
        {
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = Path.Combine(_dir, "out"),
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };
            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            first.Registered.ShouldBe(1);
            var night = (await DatasetTileExporter.ReadManifestCheckpointsAsync(first.ManifestPath, ct)).Keys.ShouldHaveSingleItem();
            return (options, first, night);
        }

        /// <summary>A fresh (non-resume) run over an output dir that already has a manifest rotates it
        /// aside rather than deleting it: the tiles it describes are still on disk, and erasing the
        /// only record of them leaves them unaccounted for.</summary>
        [Fact]
        public async Task Run_WithoutResume_RotatesAnExistingManifestInsteadOfDeletingIt()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            var m42 = Path.Combine(root, "M42", "LIGHT");
            Directory.CreateDirectory(m42);
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(m42);
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = Path.Combine(_dir, "out"),
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            var original = await File.ReadAllBytesAsync(first.ManifestPath, ct);

            await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);

            var rotated = first.ManifestPath + ".bak-1";
            File.Exists(rotated).ShouldBeTrue();
            (await File.ReadAllBytesAsync(rotated, ct)).ShouldBe(original);

            // A third fresh run rotates to the next free index rather than clobbering the first backup.
            await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            File.Exists(first.ManifestPath + ".bak-2").ShouldBeTrue();
        }

        [Fact]
        public async Task Run_IsIdempotent_ReusesMasterCacheAndReproducesTileCount()
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(_dir, "archive");
            Directory.CreateDirectory(Path.Combine(root, "M42", "LIGHT"));
            Directory.CreateDirectory(Path.Combine(root, "DARK"));
            RgbBayerSyntheticFixture.WriteSyntheticLights(Path.Combine(root, "M42", "LIGHT"));
            RgbBayerSyntheticFixture.WriteSyntheticDarks(Path.Combine(root, "DARK"));

            var outDir = Path.Combine(_dir, "out");
            var options = new DatasetBuildOptions
            {
                ArchiveRoots = [root],
                OutputDir = outDir,
                MinExposure = TimeSpan.FromSeconds(0.5),
                MaxExposure = TimeSpan.FromMinutes(5),
                MinSubsPerSession = 4,
                TileSize = 64,
                CellsPerSession = 20,
                SubsPerCell = 3,
            };

            var first = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);
            var darkMtime = File.GetLastWriteTimeUtc(Directory.GetFiles(Path.Combine(outDir, "masters"), "master_dark_*.fits").Single());

            var second = await DatasetBuildRunner.RunAsync(options, cancellationToken: ct);

            // Same tile count; the dark master was a cache hit (not rebuilt).
            second.TotalTiles.ShouldBe(first.TotalTiles);
            File.GetLastWriteTimeUtc(Directory.GetFiles(Path.Combine(outDir, "masters"), "master_dark_*.fits").Single())
                .ShouldBe(darkMtime);
            // Manifest is regenerated fresh (not doubled by the re-run's appends).
            File.ReadAllLines(second.ManifestPath).Count(l => l.Trim().Length > 0).ShouldBe(second.TotalTiles);
        }
    }
}
