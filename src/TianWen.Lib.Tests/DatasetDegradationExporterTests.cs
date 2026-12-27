using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using TianWen.Lib.Geometry;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using TianWen.AI.Imaging;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Dataset.Training;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.Sources;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// The shared degradation exporter against a hand-built bake: a retained linear master, a P0
    /// manifest naming its cells, and the P0 tiles themselves, so the properties under test are the
    /// ones a real run depends on. The load-bearing one is parity: the clean tile this exporter derives
    /// from the RETAINED master must be the bytes P0 wrote from the in-memory one, or a "degraded pair"
    /// is two different frames rather than one frame plus a degradation.
    /// </summary>
    public class DatasetDegradationExporterTests(ITestOutputHelper output) : IDisposable
    {
        private const int W = 384;
        private const int H = 320;
        private const int TileSize = 256;
        private const string SessionId = "TestCam/None/Target/2026-01-01|TestCam|Target|None";

        private readonly string _root = Path.Combine(Path.GetTempPath(), "tianwen-degrade-tests", Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch (IOException)
            {
                // A leftover temp directory is not worth failing a test over.
            }
            GC.SuppressFinalize(this);
        }

        /// <summary>A linear master on an ADU-like scale: sky, a gradient, stars, and noise at the depth
        /// a 64-frame integration would have.</summary>
        private static Image SyntheticMaster(int stackedFrames = 64, bool withNoise = true, (float X, float Y)[]? sharedStars = null, string telescope = "",
            (float X, float Y, float R)? clippedTop = null)
        {
            var rng = new Random(4);
            var planes = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                var p = new float[H, W];
                for (var y = 0; y < H; y++)
                {
                    for (var x = 0; x < W; x++)
                    {
                        p[y, x] = 900f + (c * 120f) + (140f * x / (W - 1)) + (60f * y / (H - 1));
                    }
                }
                for (var s = 0; s < (sharedStars?.Length ?? 40); s++)
                {
                    // A shared scene puts the same round star at the same place in every channel; the default scene draws its own.
                    var cx = sharedStars is null ? (float)(8 + (rng.NextDouble() * (W - 16))) : sharedStars[s].X;
                    var cy = sharedStars is null ? (float)(8 + (rng.NextDouble() * (H - 16))) : sharedStars[s].Y;
                    var amp = sharedStars is null ? (float)(200 + (rng.NextDouble() * 6000)) : SharedStarAmplitude;
                    for (var y = Math.Max(0, (int)cy - 6); y < Math.Min(H, (int)cy + 6); y++)
                    {
                        for (var x = Math.Max(0, (int)cx - 6); x < Math.Min(W, (int)cx + 6); x++)
                        {
                            var dx = x - cx;
                            var dy = y - cy;
                            p[y, x] += amp * MathF.Exp(-((dx * dx) + (dy * dy)) / (2f * 1.6f * 1.6f));
                        }
                    }
                }
                if (clippedTop is { } top)
                {
                    // #2738: a star the sensor clipped, a flat disc at the ceiling in every channel.
                    for (var y = 0; y < H; y++)
                    {
                        for (var x = 0; x < W; x++)
                        {
                            if (((x - top.X) * (x - top.X)) + ((y - top.Y) * (y - top.Y)) <= top.R * top.R)
                            {
                                p[y, x] = 60000f;
                            }
                        }
                    }
                }
                var flat = new float[W * H];
                for (var y = 0; y < H; y++)
                {
                    for (var x = 0; x < W; x++)
                    {
                        flat[(y * W) + x] = p[y, x];
                    }
                }
                if (withNoise)
                {
                    LinearDegradation.AddNoiseInPlace(
                        flat,
                        NoiseField.White(W, H, rng),
                        new LinearDegradation.NoiseCalibration(0.0, 1000.0, 40.0, stackedFrames),
                        depthScale: 1.0 / Math.Sqrt(stackedFrames));
                }
                for (var y = 0; y < H; y++)
                {
                    for (var x = 0; x < W; x++)
                    {
                        p[y, x] = flat[(y * W) + x];
                    }
                }
                planes[c] = p;
            }
            return new Image(planes, BitDepth.Float32, maxValue: 65535f, minValue: 0f, pedestal: 0f,
                new ImageMeta { SensorType = SensorType.Color, Gain = 100, ExposureDuration = TimeSpan.FromSeconds(120), Telescope = telescope });
        }

        /// <summary>
        /// Builds the bake this exporter reads: the retained master, the P0 tiles for two cells, and the
        /// manifest rows describing them, all through the same helpers the real P0 path uses.
        /// </summary>
        private string BuildBake(int stackedFrames = 64, IntegrationStrategyKind? strategy = null, string name = "bake")
        {
            var bake = Path.Combine(_root, name);
            Directory.CreateDirectory(bake);
            var master = SyntheticMaster(stackedFrames);
            RetainedMasterStore.Write(bake, SessionId, master, frameCount: stackedFrames, strategy: strategy);

            var slug = DatasetTileExporter.Sanitize(SessionId);
            var tilesDir = Path.Combine(bake, "tiles", slug);
            Directory.CreateDirectory(tilesDir);

            var unit = DatasetTileExporter.ToUnitRange(master);
            var (stretched, applied, origMin, balances) = ChunkedNafnetRunner.ApplyInputStretch(unit);
            applied.ShouldBeTrue("the synthetic master must read as linear or the fixture is not testing the real path");
            origMin.ShouldNotBeNull();
            balances.ShouldNotBeNull();

            var rows = ImmutableArray.CreateBuilder<DatasetTileExporter.TileManifestRow>();
            foreach (var cell in new[] { new PixelPoint(0, 0), new PixelPoint(W - TileSize, H - TileSize) })
            {
                var file = $"x{cell.X}_y{cell.Y}_master.f16";
                var mad = DatasetTileExporter.WriteTile(stretched, cell, TileSize, Path.Combine(tilesDir, file), SessionId);
                rows.Add(new DatasetTileExporter.TileManifestRow(
                    $"tiles/{slug}/{file}", SessionId, "TestCam", DatasetTileExporter.FrameMaster, "",
                    cell.X, cell.Y, TileSize, 3, 100, 120.0, mad));
                // Two sub rows per cell so the shape measurement has a real pair to compare against, and
                // so the exporter can anchor its injected level on a sub's measured noise. They are made
                // the way a real sub differs from its master -- noise added in LINEAR at one sub's depth,
                // then the SAME stretch -- because the anchor is only testable against a known truth if
                // the fixture's subs carry the noise the fixture claims.
                for (var s = 0; s < 2; s++)
                {
                    var subFile = $"x{cell.X}_y{cell.Y}_s{s:D3}.f16";
                    var noisy = OneSubCopy(unit, origMin, balances, s);
                    var subMad = DatasetTileExporter.WriteTile(noisy, cell, TileSize, Path.Combine(tilesDir, subFile), SessionId);
                    noisy.Release();
                    rows.Add(new DatasetTileExporter.TileManifestRow(
                        $"tiles/{slug}/{subFile}", SessionId, "TestCam", DatasetTileExporter.FrameSub, $"sub{s}.fits",
                        cell.X, cell.Y, TileSize, 3, 100, 120.0, subMad));
                }
            }

            File.WriteAllLines(
                Path.Combine(bake, DatasetTileExporter.ManifestFileName),
                rows.Select(static r => JsonSerializer.Serialize(r)));

            if (!ReferenceEquals(stretched, unit))
            {
                stretched.Release();
            }
            if (!ReferenceEquals(unit, master))
            {
                unit.Release();
            }
            master.Release();
            return bake;
        }

        /// <summary>One sub's worth of noise on the unit-scaled linear master, stretched with the
        /// master's own parameters: what a registered sub of this session would look like.</summary>
        private static Image OneSubCopy(Image unitMaster, float[] origMin, double[] balances, int seed)
        {
            var rng = new Random(100 + seed);
            var planes = new float[unitMaster.ChannelCount][,];
            for (var c = 0; c < unitMaster.ChannelCount; c++)
            {
                var span = unitMaster.GetChannelSpan(c);
                var flat = span.ToArray();
                LinearDegradation.AddNoiseInPlace(
                    flat,
                    NoiseField.White(unitMaster.Width, unitMaster.Height, rng),
                    new LinearDegradation.NoiseCalibration(0.0, OneSubBackgroundUnit, OneSubSigmaUnit, 1),
                    depthScale: 1.0);
                var p = new float[unitMaster.Height, unitMaster.Width];
                for (var y = 0; y < unitMaster.Height; y++)
                {
                    for (var x = 0; x < unitMaster.Width; x++)
                    {
                        p[y, x] = flat[(y * unitMaster.Width) + x];
                    }
                }
                planes[c] = p;
            }
            var linear = new Image(planes, BitDepth.Float32, 1f, 0f, 0f, unitMaster.ImageMeta);
            var stretched = linear.MtfStretchWith(origMin, balances);
            linear.Release();
            return stretched;
        }

        /// <summary>The fixture's truth: one sub's noise at the background, on the unit-scaled linear
        /// scale the exporter works in (40 ADU of 65535, at a background of 1000 ADU).</summary>
        private const double OneSubSigmaUnit = 40.0 / 65535.0;

        private const double OneSubBackgroundUnit = 1000.0 / 65535.0;

        /// <summary>The halves fixture's one-sub noise per channel, ADU at a background of 1000: green at half red's,
        /// as a Bayer drizzle builds it from twice the photosites, so a calibration carried from channel 0 is wrong.</summary>
        private static readonly double[] HalfOneSubAdu = [40.0, 20.0, 30.0];

        /// <summary>
        /// A bake as recipe 3 writes one, with the half pair: a noise-free scene, two halves of it each carrying half
        /// the session's frames of noise (per channel, <see cref="HalfOneSubAdu"/>), the master their mean, and every
        /// tile stretched by its OWN frame's stretch with that stretch and its own estimated calibration on its row, as
        /// <c>DatasetTileExporter</c> stores them. Sub rows as <see cref="BuildBake"/> writes them, so the sub-MAD anchor
        /// still has its input. <paramref name="subScale"/> puts the subs on a unit scale that many times smaller than the
        /// master's, as a real bake does when each frame is divided by its own unit divisor (1.08 to 8.3, E16b's D2).
        /// </summary>
        private string BuildBakeWithHalves(int stackedFrames = 64, double subScale = 1.0, (float X, float Y)[]? sharedStars = null, TianWen.Lib.Astrometry.WCS? wcs = null, string telescope = "",
            (float X, float Y, float R)? clippedTop = null, IntegrationStrategyKind? strategy = null, string name = "bake-halves", string sessionId = SessionId)
        {
            var bake = Path.Combine(_root, name);
            Directory.CreateDirectory(bake);
            var truth = SyntheticMaster(stackedFrames, withNoise: false, sharedStars, telescope, clippedTop);
            var rng = new Random(11);
            var halfDepth = Math.Sqrt(2.0 / stackedFrames);
            var halves = new Image[2];
            for (var h = 0; h < 2; h++)
            {
                var planes = new float[3][,];
                for (var c = 0; c < 3; c++)
                {
                    var flat = truth.GetChannelSpan(c).ToArray();
                    LinearDegradation.AddNoiseInPlace(flat, NoiseField.White(W, H, rng),
                        new LinearDegradation.NoiseCalibration(0.0, 1000.0, HalfOneSubAdu[c], stackedFrames), halfDepth);
                    planes[c] = ToPlane(flat);
                }
                halves[h] = new Image(planes, BitDepth.Float32, 65535f, 0f, 0f, truth.ImageMeta);
            }
            var masterPlanes = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                var a = halves[0].GetChannelSpan(c);
                var b = halves[1].GetChannelSpan(c);
                var flat = new float[a.Length];
                for (var i = 0; i < flat.Length; i++)
                {
                    flat[i] = 0.5f * (a[i] + b[i]);
                }
                masterPlanes[c] = ToPlane(flat);
            }
            var master = new Image(masterPlanes, BitDepth.Float32, 65535f, 0f, 0f, truth.ImageMeta);
            // The master's TRUE standard error, as the stacker's sidecar would carry it: each half's noise at the truth's
            // level, over root 2 for the mean of the two.
            var errorPlanes = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                var calibration = new LinearDegradation.NoiseCalibration(0.0, 1000.0, HalfOneSubAdu[c], stackedFrames);
                var level = truth.GetChannelSpan(c);
                var flat = new float[level.Length];
                for (var i = 0; i < flat.Length; i++)
                {
                    flat[i] = (float)(calibration.SigmaAt(level[i], halfDepth) / Math.Sqrt(2.0));
                }
                errorPlanes[c] = ToPlane(flat);
            }
            var standardError = new Image(errorPlanes, BitDepth.Float32, 65535f, 0f, 0f, truth.ImageMeta);
            truth.Release();
            RetainedMasterStore.Write(bake, sessionId, master, frameCount: stackedFrames, wcs: wcs, standardError: standardError, strategy: strategy);

            var slug = DatasetTileExporter.Sanitize(sessionId);
            var tilesDir = Path.Combine(bake, "tiles", slug);
            Directory.CreateDirectory(tilesDir);
            var rows = ImmutableArray.CreateBuilder<DatasetTileExporter.TileManifestRow>();
            var frames = new (string Frame, Image Image)[]
            {
                (DatasetTileExporter.FrameMaster, master),
                (DatasetTileExporter.FrameHalfMasterA, halves[0]),
                (DatasetTileExporter.FrameHalfMasterB, halves[1]),
            };
            Image? masterUnit = null;
            foreach (var (frame, image) in frames)
            {
                var unit = DatasetTileExporter.ToUnitRange(image);
                var (stretched, applied, origMin, balances) = ChunkedNafnetRunner.ApplyInputStretch(unit);
                applied.ShouldBeTrue();
                origMin.ShouldNotBeNull();
                balances.ShouldNotBeNull();
                if (frame == DatasetTileExporter.FrameMaster)
                {
                    masterUnit = unit;
                }
                var frameStretches = origMin.Zip(balances, static (m, b) => new StretchedNoise.ChannelStretch(b, m)).ToArray();
                StretchedNoise.TryEstimateCalibration(unit, frameStretches, unit.AbsentPixels(), out var frameCalibrations).ShouldBeTrue();
                foreach (var cell in new[] { new PixelPoint(0, 0), new PixelPoint(W - TileSize, H - TileSize) })
                {
                    var file = $"x{cell.X}_y{cell.Y}_{frame}.f16";
                    var mad = DatasetTileExporter.WriteTile(stretched, cell, TileSize, Path.Combine(tilesDir, file), sessionId);
                    rows.Add(new DatasetTileExporter.TileManifestRow(
                        $"tiles/{slug}/{file}", sessionId, "TestCam", frame, "", cell.X, cell.Y, TileSize, 3, 100, 120.0, mad,
                        StretchOrigMin: [.. origMin.Select(static v => (double)v)], StretchBalance: balances,
                        NoisePedestal: frameCalibrations[0].PedestalAdu,
                        NoiseBackground: [.. frameCalibrations.Select(static k => k.BackgroundAdu)],
                        NoiseSigma: [.. frameCalibrations.Select(static k => k.OneSubSigmaAdu)]));
                }
                if (!ReferenceEquals(stretched, unit))
                {
                    stretched.Release();
                }
                if (frame != DatasetTileExporter.FrameMaster && !ReferenceEquals(unit, image))
                {
                    unit.Release();
                }
            }
            masterUnit.ShouldNotBeNull();
            // Two subs, each the scene plus one sub's noise per channel (the halves' own noise model), stretched by its OWN
            // stretch and its calibration estimated from its own linear frame, as recipe 3's tile export records a sub.
            for (var s = 0; s < 2; s++)
            {
                var subRng = new Random(200 + s);
                var subPlanes = new float[3][,];
                for (var c = 0; c < 3; c++)
                {
                    var flat = masterUnit.GetChannelSpan(c).ToArray();
                    var inv = (float)(1.0 / subScale);
                    for (var i = 0; i < flat.Length; i++)
                    {
                        flat[i] *= inv;
                    }
                    LinearDegradation.AddNoiseInPlace(flat, NoiseField.White(W, H, subRng),
                        new LinearDegradation.NoiseCalibration(0.0, OneSubBackgroundUnit / subScale, HalfOneSubAdu[c] / 65535.0 / subScale, 1), 1.0);
                    subPlanes[c] = ToPlane(flat);
                }
                var sub = new Image(subPlanes, BitDepth.Float32, 1f, 0f, 0f, masterUnit.ImageMeta);
                var (subStretched, subApplied, subMin, subBalance) = ChunkedNafnetRunner.ApplyInputStretch(sub);
                subApplied.ShouldBeTrue();
                subMin.ShouldNotBeNull();
                subBalance.ShouldNotBeNull();
                var stretches = subMin.Zip(subBalance, static (m, b) => new StretchedNoise.ChannelStretch(b, m)).ToArray();
                StretchedNoise.TryEstimateCalibration(sub, stretches, sub.AbsentPixels(), out var subCalibrations).ShouldBeTrue();
                foreach (var cell in new[] { new PixelPoint(0, 0), new PixelPoint(W - TileSize, H - TileSize) })
                {
                    var subFile = $"x{cell.X}_y{cell.Y}_s{s:D3}.f16";
                    var subMad = DatasetTileExporter.WriteTile(subStretched, cell, TileSize, Path.Combine(tilesDir, subFile), sessionId);
                    rows.Add(new DatasetTileExporter.TileManifestRow(
                        $"tiles/{slug}/{subFile}", sessionId, "TestCam", DatasetTileExporter.FrameSub, $"sub{s}.fits",
                        cell.X, cell.Y, TileSize, 3, 100, 120.0, subMad,
                        StretchOrigMin: [.. subMin.Select(static v => (double)v)], StretchBalance: subBalance,
                        NoisePedestal: subCalibrations[0].PedestalAdu,
                        NoiseBackground: [.. subCalibrations.Select(static k => k.BackgroundAdu)],
                        NoiseSigma: [.. subCalibrations.Select(static k => k.OneSubSigmaAdu)]));
                }
                if (!ReferenceEquals(subStretched, sub))
                {
                    subStretched.Release();
                }
                sub.Release();
            }
            File.WriteAllLines(Path.Combine(bake, DatasetTileExporter.ManifestFileName), rows.Select(static r => JsonSerializer.Serialize(r)));
            if (!ReferenceEquals(masterUnit, master))
            {
                masterUnit.Release();
            }
            master.Release();
            halves[0].Release();
            halves[1].Release();
            return bake;
        }

        private static float[,] ToPlane(float[] flat)
        {
            var p = new float[H, W];
            for (var y = 0; y < H; y++)
            {
                for (var x = 0; x < W; x++)
                {
                    p[y, x] = flat[(y * W) + x];
                }
            }
            return p;
        }

        /// <summary>
        /// E16b's anchor: each channel's one-sub noise comes back from the half pairs, at the background it was read at,
        /// and each channel's draw carries its own channel's noise, not channel 0's.
        /// </summary>
        [Fact]
        public async Task TheHalfPairAnchorCalibratesAndInjectsEachChannelOnItsOwnNoise()
        {
            var bake = BuildBakeWithHalves();
            var outDir = Path.Combine(_root, "degraded");
            var result = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 2, CellsPerSession: 0, Seed: 5, MinDepthScale: 0.1, MaxDepthScale: 0.2,
                    NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.HalfPairs),
                logger: null,
                TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(0);
            result.WorstParity.ShouldBe(0.0);

            var rows = ReadDegradationRows(outDir);
            rows.ShouldAllBe(r => r.NoiseAnchor == "half-pairs");
            var sigma = rows[0].OneSubSigmaPerChannel.ShouldNotBeNull();
            var background = rows[0].BackgroundPerChannel.ShouldNotBeNull();
            for (var c = 0; c < 3; c++)
            {
                // The truth at the background the anchor read: the fixture's noise is set at 1000 ADU and grows as shot
                // noise does, and the quiet pixels' median sits above it by the sky's gradient.
                var expected = HalfOneSubAdu[c] / 65535.0 * Math.Sqrt(background[c] / (1000.0 / 65535.0));
                output.WriteLine($"channel {c}: one sub {sigma[c]:E4} against {expected:E4} at background {background[c] * 65535.0:F0} ADU");
                sigma[c].ShouldBe(expected, expected * 0.05);
            }
            rows[0].OneSubSigma.ShouldBe(sigma[0], "the scalar columns stay channel 0's");

            // Each channel's injected noise, draw minus clean in stretched units, against the noise the plane model
            // predicts for THAT channel at the clean level: green must come out near half red's, not equal to it.
            var unit = DatasetTileExporter.ToUnitRange(RetainedMasterStore.TryRead(bake, SessionId, out var retained) ? retained : throw new InvalidOperationException("no master"));
            var (_, _, origMin, balances) = ChunkedNafnetRunner.ApplyInputStretch(unit);
            origMin.ShouldNotBeNull();
            balances.ShouldNotBeNull();
            foreach (var row in rows)
            {
                var clean = ReadTileChannels(outDir, CleanTileOf(row));
                var drawn = ReadTileChannels(outDir, row.Tile);
                for (var c = 0; c < 3; c++)
                {
                    var calibration = new LinearDegradation.NoiseCalibration(0.0, background[c], sigma[c], row.StackedFrames);
                    var stretch = new StretchedNoise.ChannelStretch(balances[c], origMin[c]);
                    var d = clean[c].Select((v, i) => (double)(drawn[c][i] - v)).ToArray();
                    var mean = d.Average();
                    var measured = Math.Sqrt(d.Sum(v => (v - mean) * (v - mean)) / d.Length);
                    var predicted = Math.Sqrt(clean[c].Average(v => Math.Pow(StretchedNoise.SigmaAt(v, stretch, calibration, row.DepthScale), 2)));
                    output.WriteLine($"draw {row.Draw} depth {row.DepthScale:F3} channel {c}: measured {measured:E3}, predicted {predicted:E3}, ratio {measured / predicted:F3}");
                    (measured / predicted).ShouldBe(1.0, 0.12);
                }
            }
        }

        /// <summary>
        /// A listed cell joins the export beside the seeded sample, and the sample, every draw of it, is byte for byte
        /// what the export makes without the list: the control and the arm of E16b come from one export this way.
        /// </summary>
        [Fact]
        public async Task AListedCellJoinsTheExportAndTheSampleStaysAsItWas()
        {
            var bake = BuildBake();
            var plain = Path.Combine(_root, "plain");
            var listed = Path.Combine(_root, "listed");
            await DatasetDegradationExporter.RunAsync(new DatasetDegradationExporter.Options(bake, plain, Draws: 2, CellsPerSession: 1, Seed: 5),
                logger: null, TestContext.Current.CancellationToken);
            var list = Path.Combine(_root, "cells.txt");
            DatasetCellList.Write(list, ["test"], [(SessionId, 0, 0), (SessionId, W - TileSize, H - TileSize)]);
            await DatasetDegradationExporter.RunAsync(new DatasetDegradationExporter.Options(bake, listed, Draws: 2, CellsPerSession: 1, Seed: 5, ExtraCellsPath: list),
                logger: null, TestContext.Current.CancellationToken);

            var plainRows = ReadDegradationRows(plain);
            var listedRows = ReadDegradationRows(listed);
            plainRows.Select(static r => (r.CellX, r.CellY)).Distinct().Count().ShouldBe(1);
            listedRows.Select(static r => (r.CellX, r.CellY)).Distinct().Count().ShouldBe(2, "the listed cell the sample did not hold joins it, and the one it held is not written twice");
            listedRows.Length.ShouldBe(4);
            foreach (var row in plainRows)
            {
                File.ReadAllBytes(Path.Combine(listed, row.Tile)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(plain, row.Tile)));
                File.ReadAllBytes(Path.Combine(listed, row.SigmaTile!)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(plain, row.SigmaTile!)));
            }
        }

        /// <summary>Listed cells only: a session joins for its listed cells and nothing of its sample, as a widened
        /// session joins E16b's arm for its bright cells alone.</summary>
        [Fact]
        public async Task ListedCellsOnlyExportsTheListAndNoSample()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "listed-only");
            var list = Path.Combine(_root, "cells.txt");
            DatasetCellList.Write(list, [], [(SessionId, W - TileSize, H - TileSize)]);
            await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 2, CellsPerSession: 1, Seed: 5, ExtraCellsPath: list, ListedCellsOnly: true),
                logger: null, TestContext.Current.CancellationToken);
            ReadDegradationRows(outDir).Select(static r => (r.CellX, r.CellY)).Distinct().ShouldBe([(W - TileSize, H - TileSize)]);
        }

        /// <summary>
        /// A rule that narrows the sample (the repaired plate's crowded cells, <c>--repaired-max-fill</c>, #2288) never refuses a
        /// listed cell: the sample leaves the cell out, the list still takes it. A listed Lagoon cell that the repair had filled
        /// past the share failed its whole session as "not a cell of the bake".
        /// </summary>
        [Fact]
        public void ACellARuleLeavesOutOfTheSampleIsStillTakenWhenListed()
        {
            List<(int X, int Y)> cells = [(0, 0), (256, 0), (512, 0), (0, 256), (256, 256)];
            var crowded = (256, 0);
            List<(int X, int Y)> pickable = [.. cells.Where(c => c != crowded)];
            var options = new DatasetDegradationExporter.Options("bake", "out", CellsPerSession: 0, Seed: 5);

            DatasetDegradationExporter.SelectCells(options, SessionId, cells, null, static c => c, sampleFrom: pickable)
                .ShouldNotContain(crowded, "the sample is drawn from the pickable cells");
            DatasetDegradationExporter.SelectCells(options, SessionId, cells, [crowded], static c => c, sampleFrom: pickable)
                .ShouldBe(cells, "the listed cell joins the sample, in row-major order");
            DatasetDegradationExporter.SelectCells(options with { ListedCellsOnly = true }, SessionId, cells, [crowded], static c => c, sampleFrom: pickable)
                .ShouldBe([crowded]);
        }

        /// <summary>A cell the bake does not have fails its session rather than being silently dropped.</summary>
        [Fact]
        public async Task AListedCellTheBakeDoesNotHaveFailsItsSession()
        {
            var bake = BuildBake();
            var list = Path.Combine(_root, "cells.txt");
            DatasetCellList.Write(list, [], [(SessionId, 7, 9)]);
            var result = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "out"), Draws: 1, CellsPerSession: 1, ExtraCellsPath: list),
                logger: null, TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(1);
        }

        /// <summary>The same refusal under the well-covered stretch, whose filter drops the cells outside its area: a list cut
        /// from another tile grid names none of the bake's cells and was dropped there without a word (#2980).</summary>
        [Fact]
        public async Task AListedCellTheBakeDoesNotHaveFailsItsSessionUnderTheWellCoveredStretchToo()
        {
            var bake = BuildBake();
            var list = Path.Combine(_root, "cells.txt");
            DatasetCellList.Write(list, [], [(SessionId, 7, 9)]);
            var result = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "out"), Draws: 1, CellsPerSession: 1, ExtraCellsPath: list, StretchWellCovered: true),
                logger: null, TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(1);
        }

        /// <summary>And in the noise check, which would otherwise read the sample and leave the listed cell out (#2980).</summary>
        [Fact]
        public async Task AListedCellTheBakeDoesNotHaveFailsTheNoiseCheck()
        {
            var bake = BuildBakeWithHalves();
            var list = Path.Combine(_root, "cells.txt");
            DatasetCellList.Write(list, [], [(SessionId, 7, 9)]);
            var refused = await Should.ThrowAsync<InvalidOperationException>(() => DatasetDegradationExporter.CheckInjectionAsync(
                bake, [], 1, 1, list, cancellationToken: TestContext.Current.CancellationToken));
            refused.Message.ShouldContain("is not a cell of the bake");
        }

        /// <summary>
        /// A folder whose rows for a session were cut at cells the bake no longer has (the session was baked again on another
        /// tile grid, #2980) refuses a forced export before any work, since the export appends rows and removes none. Without
        /// <c>--force</c> the session is skipped and the log says so, and a forced export over the same grid works as before.
        /// </summary>
        [Fact]
        public async Task AForcedExportIntoAFolderCutFromAnEarlierBakeIsRefused()
        {
            var ct = TestContext.Current.CancellationToken;
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "out");
            var options = new DatasetDegradationExporter.Options(bake, outDir, Draws: 1, CellsPerSession: 0);
            await DatasetDegradationExporter.RunAsync(options, logger: null, ct);

            var forced = await DatasetDegradationExporter.RunAsync(options with { Force = true }, logger: null, ct);
            forced.Failed.ShouldBe(0, "the same grid");
            forced.Sessions.Length.ShouldBe(1);

            // The session is baked again on another grid: its cells move.
            var manifest = Path.Combine(bake, DatasetTileExporter.ManifestFileName);
            File.WriteAllLines(manifest, File.ReadAllLines(manifest)
                .Select(static l => JsonSerializer.Deserialize<DatasetTileExporter.TileManifestRow>(l)!)
                .Select(static r => JsonSerializer.Serialize(r.CellX == 0 ? r : r with { CellX = r.CellX - 8 })));
            var before = Snapshot(outDir);

            var refused = await Should.ThrowAsync<InvalidOperationException>(
                () => DatasetDegradationExporter.RunAsync(options with { Force = true }, logger: null, ct));
            refused.Message.ShouldContain(SessionId);
            refused.Message.ShouldContain("empty folder");
            Snapshot(outDir).ShouldBe(before, "nothing was written");

            var log = new RecordingLogger();
            var skipped = await DatasetDegradationExporter.RunAsync(options, log, ct);
            skipped.Skipped.ShouldBe(1);
            log.Entries.ShouldContain(static e => e.Message.Contains("earlier bake", StringComparison.Ordinal));
            Snapshot(outDir).ShouldBe(before);

            static string[] Snapshot(string dir) =>
                [.. Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                    .Select(static f => $"{f} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))}")];
        }

        /// <summary>
        /// Check D2's machinery: on the halves fixture, whose half pairs and subs hold exactly the noise the anchors model,
        /// the half-pair and sub-calibration anchors' measured-over-predicted ratios are 1 in every channel, and the
        /// sub-MAD anchor's are not (it carries channel 0's noise to green, which holds half of it). And the stderr anchor,
        /// reading the master's sidecar (here its true standard error), is 1 too: E16c step 2's scale, smoothing and the
        /// halves' root of N (1/N_A + 1/N_B) / 2.
        /// </summary>
        [Fact]
        public async Task TheInjectionCheckReadsTheHalfPairAnchorAsAMatch()
        {
            var bake = BuildBakeWithHalves();
            var rows = await DatasetDegradationExporter.CheckInjectionAsync(bake, [], 0, 1, null, cancellationToken: TestContext.Current.CancellationToken);
            rows.Length.ShouldBeGreaterThan(0);
            foreach (var row in rows)
            {
                output.WriteLine($"x{row.X} y{row.Y} bright {row.Bright}: half-pairs {string.Join(" / ", row.HalfPairs.Select(v => v.ToString("F3")))}, " +
                    $"master-calibration {string.Join(" / ", row.MasterCalibration.Select(v => v.ToString("F3")))}, " +
                    $"sub-calibrations {string.Join(" / ", row.SubCalibrations.Select(v => v.ToString("F3")))}, sub-mad {string.Join(" / ", row.SubMad.Select(v => v.ToString("F3")))}, " +
                    $"stderr {string.Join(" / ", row.StandardError.Select(v => v.ToString("F3")))}");
                row.HalfPairs.ShouldAllBe(v => Math.Abs(v - 1.0) < 0.06);
                row.StandardError.ShouldAllBe(v => Math.Abs(v - 1.0) < 0.06);
                // The recorded calibrations are the estimator's reading of each frame, so they carry its error.
                row.MasterCalibration.ShouldAllBe(v => Math.Abs(v - 1.0) < 0.10);
                row.SubCalibrations.ShouldAllBe(v => Math.Abs(v - 1.0) < 0.10);
                // Green holds half of red's noise and the sub-MAD anchor carries red's calibration to it, so green reads half of
                // red's ratio whatever the anchor's overall level (which the subs' own stretch now moves as well).
                (row.SubMad[1] / row.SubMad[0]).ShouldBe(0.5, 0.08);
            }
        }

        /// <summary>
        /// What failed E16b's D2: subs on a unit scale four times smaller than the master's (each frame divided by its own
        /// divisor) read the sub anchor at sqrt(4) of the pair's noise, while the master's own calibration still matches.
        /// </summary>
        [Fact]
        public async Task ASubOffTheMastersScaleMissesAndTheMastersOwnCalibrationDoesNot()
        {
            var bake = BuildBakeWithHalves(subScale: 4.0);
            var rows = await DatasetDegradationExporter.CheckInjectionAsync(bake, [], 0, 1, null, cancellationToken: TestContext.Current.CancellationToken);
            rows.Length.ShouldBeGreaterThan(0);
            foreach (var row in rows)
            {
                output.WriteLine($"x{row.X} y{row.Y}: master-calibration {string.Join(" / ", row.MasterCalibration.Select(v => v.ToString("F3")))}, " +
                    $"sub-calibrations {string.Join(" / ", row.SubCalibrations.Select(v => v.ToString("F3")))}");
                row.MasterCalibration.ShouldAllBe(v => Math.Abs(v - 1.0) < 0.10);
                // One sub's sigma a quarter of the master-scale truth, read at a background a quarter of the master's: the
                // shot-noise model gives back a square root of the four, so the pair holds twice what the anchor predicts.
                row.SubCalibrations.ShouldAllBe(v => Math.Abs(v - 2.0) < 0.2);
            }
        }

        /// <summary>
        /// E16b's anchor as run (third amendment): each session on its master's own recorded calibration, one per channel,
        /// carried to one sub by sqrt(N). The export injects each channel's own noise with it, on the master's scale
        /// whatever the subs' scale is.
        /// </summary>
        [Fact]
        public async Task TheMasterCalibrationAnchorInjectsEachChannelOnTheMastersOwnNoise()
        {
            const int stackedFrames = 64;
            var bake = BuildBakeWithHalves(stackedFrames, subScale: 4.0);
            var outDir = Path.Combine(_root, "degraded-mastercal");
            var result = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 2, CellsPerSession: 0, Seed: 5, MinDepthScale: 0.1, MaxDepthScale: 0.2,
                    NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration),
                logger: null,
                TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(0);

            var rows = ReadDegradationRows(outDir);
            rows.ShouldAllBe(r => r.NoiseAnchor == "master-calibration");
            foreach (var row in rows)
            {
                row.StackedFrames.ShouldBe(stackedFrames);
                var sigma = row.OneSubSigmaPerChannel.ShouldNotBeNull();
                var background = row.BackgroundPerChannel.ShouldNotBeNull();
                for (var c = 0; c < 3; c++)
                {
                    var expected = HalfOneSubAdu[c] / 65535.0 * Math.Sqrt(Math.Max(0.25, background[c] / OneSubBackgroundUnit));
                    output.WriteLine($"x{row.CellX} draw {row.Draw} channel {c}: one sub {sigma[c]:E4} against {expected:E4} at background {background[c] * 65535.0:F0} ADU");
                    sigma[c].ShouldBe(expected, expected * 0.15);
                }
                (sigma[1] / sigma[0]).ShouldBe(0.5, 0.08, "green's own noise, not red's carried to it");
            }
        }

        /// <summary>
        /// The sub-calibration anchor, E16b's second amendment: each cell on its subs' own recorded calibrations, one per
        /// channel. On a fixture whose subs share the master's scale it injects each channel's own noise; D2 found a real
        /// bake's subs do not (<see cref="ASubOffTheMastersScaleMissesAndTheMastersOwnCalibrationDoesNot"/>).
        /// </summary>
        [Fact]
        public async Task TheSubCalibrationAnchorInjectsEachChannelOnItsSubsOwnNoise()
        {
            var bake = BuildBakeWithHalves();
            var outDir = Path.Combine(_root, "degraded-subcal");
            var result = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 2, CellsPerSession: 0, Seed: 5, MinDepthScale: 0.1, MaxDepthScale: 0.2,
                    NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.SubCalibrations),
                logger: null,
                TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(0);

            var rows = ReadDegradationRows(outDir);
            rows.ShouldAllBe(r => r.NoiseAnchor == "sub-calibrations");
            foreach (var row in rows)
            {
                var sigma = row.OneSubSigmaPerChannel.ShouldNotBeNull();
                var background = row.BackgroundPerChannel.ShouldNotBeNull();
                for (var c = 0; c < 3; c++)
                {
                    var expected = HalfOneSubAdu[c] / 65535.0 * Math.Sqrt(Math.Max(0.25, background[c] / OneSubBackgroundUnit));
                    output.WriteLine($"x{row.CellX} draw {row.Draw} channel {c}: one sub {sigma[c]:E4} against {expected:E4} at background {background[c] * 65535.0:F0} ADU");
                    sigma[c].ShouldBe(expected, expected * 0.15);
                }
                (row.OneSubSigmaPerChannel![1] / row.OneSubSigmaPerChannel[0]).ShouldBe(0.5, 0.08, "green's own noise, not red's carried to it");
            }
        }

        [Fact]
        public async Task TheCleanTileFromTheRetainedMasterIsTheByteThePipelineAlreadyWrote()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded");

            var result = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 2, CellsPerSession: 0),
                logger: null,
                TestContext.Current.CancellationToken);

            result.Failed.ShouldBe(0);
            result.Sessions.Length.ShouldBe(1);
            output.WriteLine($"parity against the bake's own master tile: {result.WorstParity:E3}");
            result.WorstParity.ShouldBe(0.0, "a retained master must reproduce the tile P0 exported from the in-memory one");
        }

        [Fact]
        public async Task ADrawIsTheCleanTilePlusNoiseAndNothingElse()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded");

            var result = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 3, CellsPerSession: 1, Seed: 5),
                logger: null,
                TestContext.Current.CancellationToken);

            var session = result.Sessions.Single();
            session.CleanTiles.ShouldBe(1);
            session.DegradedTiles.ShouldBe(3);

            var rows = ReadDegradationRows(outDir);
            rows.Length.ShouldBe(3);
            rows.Select(r => r.Seed).Distinct().Count().ShouldBe(3, "every draw needs its own noise field");
            rows.ShouldAllBe(r => r.DepthScale >= 0.1 && r.DepthScale <= 1.5);
            rows.ShouldAllBe(r => r.StackedFrames == 64);
            rows.ShouldAllBe(r => r.ExtraFwhmPx == 0.0);
            rows.ShouldAllBe(r => r.NoiseAnchor == "sub-noisemad");

            // The level anchor is the property most able to be quietly wrong: it crosses domains (a
            // stretched MAD from the manifest into a linear sigma) and nothing downstream would notice a
            // factor. The fixture's subs carry a known one-sub noise, so it can be checked against truth.
            //
            // It reads about 30 percent HIGH here and that is the expected direction: the manifest's
            // NoiseMad is a plain MAD of the whole tile, so the cell's gradient counts as noise. This
            // fixture's ramp is deliberately violent (140 ADU across 384 px against 40 ADU of sub noise,
            // where G1 measured a real master's whole-frame gradient at a median of 2.3 background
            // sigma), so the contamination here is an upper bound rather than a typical one. The
            // conversion ITSELF is pinned separately and to 5 percent, on a flat field, by
            // LinearDegradationTests.TheStretchedNoiseMeasurementConvertsBackToTheLinearSigmaItCameFrom.
            output.WriteLine($"one sub: truth {OneSubSigmaUnit:E3}, recovered {rows[0].OneSubSigma:E3} ({rows[0].OneSubSigma / OneSubSigmaUnit:F2}x)");
            rows[0].OneSubSigma.ShouldBe(OneSubSigmaUnit, OneSubSigmaUnit * 0.45);
            rows[0].OneSubSigma.ShouldBeGreaterThan(OneSubSigmaUnit * 0.9, "the anchor may be contaminated upward by structure, never short of the truth");

            // The draw must differ from the clean tile by noise ONLY: same scene, same level, and a
            // difference whose spread matches the level the row claims to have injected.
            var clean = ReadTile(outDir, CleanTileOf(rows[0]));
            var drawn = ReadTile(outDir, rows[0].Tile);
            var diff = new float[clean.Length];
            for (var i = 0; i < clean.Length; i++)
            {
                diff[i] = drawn[i] - clean[i];
            }
            var mean = diff.Average();
            var sd = Math.Sqrt(diff.Sum(v => (v - mean) * (v - mean)) / diff.Length);
            output.WriteLine($"draw 0: depth {rows[0].DepthScale:F3} x one-sub {rows[0].OneSubSigma:E3}; stretched diff mean {mean:E2}, sd {sd:E3}");

            ((double)Math.Abs(mean)).ShouldBeLessThan(sd, "an injection must not shift the level");
            sd.ShouldBeGreaterThan(0.0);
            // The stretch is monotone, so more injected noise must mean a wider difference; check the
            // ordering across the three draws rather than an absolute value the MTF curve would distort.
            var spreads = rows.Select(r =>
            {
                var d = ReadTile(outDir, r.Tile);
                var s = 0.0;
                for (var i = 0; i < d.Length; i++)
                {
                    var v = d[i] - clean[i];
                    s += v * v;
                }
                return (r.DepthScale, Rms: Math.Sqrt(s / d.Length));
            }).OrderBy(t => t.DepthScale).ToArray();
            foreach (var (depth, rms) in spreads)
            {
                output.WriteLine($"  depth {depth:F3} -> rms {rms:E3}");
            }
            spreads.Zip(spreads.Skip(1)).ShouldAllBe(p => p.Second.Rms > p.First.Rms);
        }

        /// <summary>
        /// E16's conditioning plane: every draw names a sidecar, and the sidecar says how noisy the draw is. The
        /// plane is the noise of the INPUT (the master's own depth and the injected draw's in quadrature), and
        /// draw minus clean holds the injected part alone, so the two agree once the master's share is added
        /// back, over the tile's luminance, which is what the plane is the noise of.
        /// <para>At SHALLOW depths only. The stretch clips at the master's own minimum, and this fixture's sky sits
        /// about 22 ADU above it: a draw of 1.26 subs injects about 65 ADU, most of whose negative excursions are cut
        /// off, and the measured noise fell 17 percent short of the plane. The plane models the unclipped noise,
        /// which is what a master's own noise is at inference; a 0.2-sub draw stays clear of the floor.</para>
        /// </summary>
        [Fact]
        public async Task EveryDrawCarriesItsNoisePlaneAndThePlaneIsTheDrawsNoise()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded");

            await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 3, CellsPerSession: 1, Seed: 5, MinDepthScale: 0.1, MaxDepthScale: 0.2),
                logger: null,
                TestContext.Current.CancellationToken);

            var rows = ReadDegradationRows(outDir);
            rows.ShouldAllBe(r => r.SigmaTile == DatasetDegradationExporter.SigmaPathFor(r.Tile));
            var clean = ReadTileChannels(outDir, CleanTileOf(rows[0]));

            // The clean master's own plane sits beside it by the same rule, at the master's depth, so it is
            // quieter than every draw's (whose input carries the master's noise and the draw's).
            var masterPlane = ReadTile(outDir, DatasetDegradationExporter.SigmaPathFor(CleanTileOf(rows[0])));
            masterPlane.ShouldAllBe(v => float.IsFinite(v) && v > 0f);
            foreach (var row in rows)
            {
                var path = Path.Combine(outDir, row.SigmaTile!.Replace('/', Path.DirectorySeparatorChar));
                new FileInfo(path).Length.ShouldBe(TileSize * TileSize * 2, "one channel of fp16, the tiles' own format");
                var plane = ReadTile(outDir, row.SigmaTile);
                plane.ShouldAllBe(v => float.IsFinite(v) && v > 0f);

                var drawn = ReadTileChannels(outDir, row.Tile);
                var lum = new double[TileSize * TileSize];
                for (var c = 0; c < 3; c++)
                {
                    for (var i = 0; i < lum.Length; i++)
                    {
                        lum[i] += (drawn[c][i] - clean[c][i]) / 3.0;
                    }
                }
                var mean = lum.Average();
                var injected = Math.Sqrt(lum.Sum(v => (v - mean) * (v - mean)) / lum.Length);
                var input = injected * Math.Sqrt((row.DepthScale * row.DepthScale) + (row.MasterDepth * row.MasterDepth)) / row.DepthScale;
                var predicted = plane.Average(v => (double)v) / StretchedNoise.PlaneScale;
                output.WriteLine($"depth {row.DepthScale:F3} (master {row.MasterDepth:F3}): measured input noise {input:E3}, plane {predicted:E3}, ratio {predicted / input:F3}");
                (predicted / input).ShouldBe(1.0, 0.12);
                // The master's plane is the same model at the master's depth alone.
                var masterPredicted = masterPlane.Average(v => (double)v) / StretchedNoise.PlaneScale;
                (masterPredicted / predicted).ShouldBe(row.MasterDepth / Math.Sqrt((row.DepthScale * row.DepthScale) + (row.MasterDepth * row.MasterDepth)), 0.03);
            }
        }

        [Fact]
        public async Task BlurModeWidensStarsAndLabelsTheWidthItAdded()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded-blur");

            await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(
                    bake, outDir, Mode: DatasetDegradationExporter.DegradationMode.Blur,
                    Draws: 2, CellsPerSession: 1, Seed: 9, MinExtraFwhmPx: 2.5, MaxExtraFwhmPx: 4.0),
                logger: null,
                TestContext.Current.CancellationToken);

            var rows = ReadDegradationRows(outDir);
            rows.ShouldAllBe(r => r.ExtraFwhmPx >= 2.5 && r.ExtraFwhmPx <= 4.0);
            rows.ShouldAllBe(r => r.MoffatBeta >= 1.5 && r.MoffatBeta <= 8.0);
            rows.ShouldAllBe(r => r.Mode == "Blur");

            // A blurred frame's brightest pixel is lower and its faint structure smoother: the peak of
            // the difference must be negative where the stars are.
            var clean = ReadTile(outDir, CleanTileOf(rows[0]));
            var blurred = ReadTile(outDir, rows[0].Tile);
            var cleanPeak = clean.Max();
            var blurredPeak = blurred.Max();
            output.WriteLine($"added {rows[0].ExtraFwhmPx:F2} px (beta {rows[0].MoffatBeta:F2}): peak {cleanPeak:F4} -> {blurredPeak:F4}");
            ((double)blurredPeak).ShouldBeLessThan(cleanPeak, "adding blur must lower the brightest pixel");
        }

        /// <summary>
        /// H2's label, and the invariant that makes it trustworthy: <b>a psf01 never appears without
        /// stars behind it.</b> `HfdPsfEstimator` falls back to a constant default radius when it finds
        /// none, and storing that as a training label would put a number nothing measured into the
        /// column a model conditions on. The exporter writes null instead, so a consumer drops the row.
        /// </summary>
        [Fact]
        public async Task APsf01LabelNeverAppearsWithoutStarsBehindIt()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded-psf01");

            await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(
                    bake, outDir, Mode: DatasetDegradationExporter.DegradationMode.Blur,
                    Draws: 3, CellsPerSession: 2, Seed: 21, MinExtraFwhmPx: 0.5, MaxExtraFwhmPx: 4.0),
                logger: null,
                TestContext.Current.CancellationToken);

            var rows = ReadDegradationRows(outDir);
            rows.Length.ShouldBeGreaterThan(0);

            foreach (var r in rows)
            {
                output.WriteLine($"added {r.ExtraFwhmPx:F2} px: clean FWHM {r.CleanFwhmPx?.ToString("F2") ?? "none"}, "
                    + $"psf01 estimated {r.Psf01Estimated?.ToString("F3") ?? "null"} from {r.Psf01Stars} stars, "
                    + $"psf01 from kernel {r.Psf01FromKernel?.ToString("F3") ?? "null"}");

                if (r.Psf01Stars == 0)
                {
                    r.Psf01Estimated.ShouldBeNull("the estimator's fallback radius is not a measurement");
                }
                else
                {
                    r.Psf01Estimated.ShouldNotBeNull();
                    r.Psf01Estimated!.Value.ShouldBeInRange(0.0, 1.0);
                }

                // The kernel-side label is available only when the CLEAN cell yielded a width to compose
                // the drawn one into; it is training-only by construction, which is H2's whole point.
                if (r.CleanFwhmPx is null)
                {
                    r.Psf01FromKernel.ShouldBeNull();
                }
                else
                {
                    r.Psf01FromKernel.ShouldNotBeNull();
                    r.Psf01FromKernel!.Value.ShouldBeInRange(0.0, 1.0);
                }
            }
        }

        /// <summary>
        /// The sweep's top is a RATIO to the frame's own width, not a pixel count. E1's oracle leaves a
        /// star about 1.6x too wide past 2x blur, so a draw beyond that teaches a problem nothing can
        /// solve; a fixed pixel cap cannot express that, being roughly 2x on one master and far past it
        /// on a sharper one. Asserted against the cell's OWN measured width, which is the quantity the
        /// bound is relative to.
        /// </summary>
        [Fact]
        [Trait("Category", "Heavy")]
        public async Task TheBlurSweepIsCappedAgainstTheFramesOwnWidthNotAPixelCount()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded-ratio-cap");

            await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(
                    bake, outDir, Mode: DatasetDegradationExporter.DegradationMode.Blur,
                    Draws: 8, CellsPerSession: 2, Seed: 5,
                    // A pixel cap far beyond anything the ratio permits, so only the ratio can be what
                    // bounds the draws: without it this asserts the pixel cap and passes for free.
                    MinExtraFwhmPx: 0.5, MaxExtraFwhmPx: 40.0, MaxBlurRatio: 1.5),
                logger: null,
                TestContext.Current.CancellationToken);

            var rows = ReadDegradationRows(outDir).Where(r => r.CleanFwhmPx is > 0).ToArray();
            Assert.SkipWhen(rows.Length == 0, "no row carried a clean width to bound against");

            foreach (var r in rows)
            {
                var own = r.CleanFwhmPx!.Value;
                // The realised width by composition where the row carries it (the ratio draw), else the
                // quadrature the pixel draw was capped by.
                var total = r.ComposedFwhmPx ?? Math.Sqrt((own * own) + (r.ExtraFwhmPx * r.ExtraFwhmPx));
                var ratio = total / own;
                output.WriteLine($"own {own:F2} px + nominal {r.ExtraFwhmPx:F2} = {total:F2} ({ratio:F2}x)");
                ratio.ShouldBeLessThanOrEqualTo(1.5 + 0.02, "the draw must respect the per-frame ratio cap");
            }

            // And the cap must BIND rather than sit unreached, or the assertion above is vacuous.
            rows.Max(r => r.ExtraFwhmPx).ShouldBeGreaterThan(rows.Min(r => r.CleanFwhmPx!.Value) * 0.5);
        }

        /// <summary>
        /// The draw is the blur RATIO and the kernel is solved to realise it as sampled (E1d found the
        /// pixel draw's nominal width under-delivered below 1.5 px: a nominal 1 px kernel blurs like 0.6
        /// to 0.8 px). Pinned two ways: the drawn ratio sits inside the requested range, and the realised
        /// ratio, the clean width composed with the kernel actually built, is within two percent of the
        /// drawn one wherever the pixel clamps did not bind. Read against a floor low enough that the
        /// clamp cannot be what makes it pass.
        /// </summary>
        [Fact]
        public async Task TheDrawIsABlurRatioAndTheSampledKernelRealisesIt()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded-ratio-draw");

            await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(
                    bake, outDir, Mode: DatasetDegradationExporter.DegradationMode.Blur,
                    Draws: 8, CellsPerSession: 2, Seed: 11,
                    MinExtraFwhmPx: 0.1, MaxExtraFwhmPx: 40.0, MinBlurRatio: 1.05, MaxBlurRatio: 1.6),
                logger: null,
                TestContext.Current.CancellationToken);

            var rows = ReadDegradationRows(outDir).Where(r => r.CleanFwhmPx is > 0).ToArray();
            Assert.SkipWhen(rows.Length == 0, "no row carried a clean width to draw a ratio against");

            foreach (var r in rows)
            {
                r.BlurRatioDrawn.ShouldNotBeNull();
                r.ComposedFwhmPx.ShouldNotBeNull();
                var drawn = r.BlurRatioDrawn.Value;
                var realised = r.ComposedFwhmPx.Value / r.CleanFwhmPx!.Value;
                output.WriteLine($"clean {r.CleanFwhmPx:F2} px, drawn {drawn:F3}x, nominal {r.ExtraFwhmPx:F2} px (beta {r.MoffatBeta:F2}), realised {realised:F3}x");
                drawn.ShouldBeInRange(1.05, 1.6);
                if (r.ExtraFwhmPx > 0.1 + 1e-9)
                {
                    realised.ShouldBe(drawn, drawn * 0.02, "the solved kernel must realise the drawn ratio as sampled");
                }
            }

            // For the record, not asserted: what a quadrature draw would have asked for at the light end.
            // The two corrections pull opposite ways (a heavy-winged Moffat widens the half maximum by
            // MORE than quadrature, the pixel sampling delivers LESS than nominal), so the solved width
            // can sit either side of it; the realised ratio above is the contract.
            foreach (var r in rows.Where(r => r.BlurRatioDrawn is < 1.2))
            {
                var own = r.CleanFwhmPx!.Value;
                var quadrature = own * Math.Sqrt((r.BlurRatioDrawn!.Value * r.BlurRatioDrawn.Value) - 1.0);
                output.WriteLine($"  light end: quadrature would ask {quadrature:F2} px, solved {r.ExtraFwhmPx:F2} px (beta {r.MoffatBeta:F2})");
            }
        }

        /// <summary>
        /// The estimator step's kernel on the row (E3.0 ground-work, pre-registered in
        /// deconvolver-training.md): where both profile fits return, the estimated width is read against the
        /// drawn kernel's EFFECTIVE width on the same core; the pre-registration predicts within 5 percent
        /// from a realised ratio of 1.3x up and kills at 20 percent, and the refusal fraction on 512 px cells
        /// between 20 and 50 percent. Asserted at the kill bound, printed at the prediction, because the
        /// fixture's synthetic plate is not the archive.
        /// </summary>
        [Fact]
        public async Task TheEstimatorsKernelIsWrittenOnTheRowAndReadsTheEffectiveWidth()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded-kernels");

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var run = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(
                    bake, outDir, Mode: DatasetDegradationExporter.DegradationMode.Blur,
                    Draws: 8, CellsPerSession: 2, Seed: 17,
                    MinBlurRatio: 1.1, MaxBlurRatio: 2.0, EstimateKernels: true),
                logger: null,
                TestContext.Current.CancellationToken);
            clock.Stop();

            var rows = ReadDegradationRows(outDir).Where(r => r.CleanFwhmPx is > 0).ToArray();
            Assert.SkipWhen(rows.Length == 0, "no row carried a clean width");
            output.WriteLine($"{rows.Length} rows in {clock.Elapsed.TotalSeconds:F1} s ({clock.Elapsed.TotalMilliseconds / Math.Max(1, rows.Length):F0} ms a draw, export included)");

            // The estimator's cost is reported per session, timed apart, and its shape is one detection per
            // cell (the clean side) plus one per draw (the observed window's own, as inference has it).
            // Fitting the observed side at the clean detections was measured on 2026-09-13 and taken out:
            // it moved the estimate past the pre-registered 0.02 px for a 13 percent saving.
            var session = run.Sessions.ShouldHaveSingleItem();
            var cost = session.Estimator.ShouldNotBeNull();
            cost.Draws.ShouldBe(session.Cells * 8);
            cost.Detections.ShouldBe(session.Cells + cost.Draws);
            output.WriteLine($"estimator: {cost.Draws} draws, {cost.Detections} detections, window {cost.WindowMs} ms, detect {cost.DetectMs} ms, fit {cost.FitMs} ms, {cost.MsPerDraw:F0} ms a draw");

            rows.ShouldAllBe(r => r.KernelSource == "estimated" || r.KernelSource == "drawn");
            rows.ShouldAllBe(r => r.EffectiveKernelFwhmPx.HasValue && r.EffectiveKernelFwhmPx.Value > 0);
            var estimated = rows.Where(r => r.KernelSource == "estimated").ToArray();
            var refused = rows.Length - estimated.Length;
            output.WriteLine($"estimated on {estimated.Length}, refused on {refused} ({100.0 * refused / rows.Length:F0} percent): "
                + string.Join("; ", rows.Where(r => r.KernelSource == "drawn").Select(r => r.KernelEstimateRefusal).Distinct()));
            foreach (var r in rows.OrderBy(r => r.ComposedFwhmPx / r.CleanFwhmPx))
            {
                var ratio = r.ComposedFwhmPx!.Value / r.CleanFwhmPx!.Value;
                output.WriteLine($"  realised {ratio:F3}x: clean fit {r.CleanFitFwhmPx?.ToString("F2") ?? "-"} ({r.CleanFitBeta?.ToString("F1") ?? "-"}), "
                    + $"observed fit {r.ObservedFitFwhmPx?.ToString("F2") ?? "-"} ({r.ObservedFitBeta?.ToString("F1") ?? "-"}), "
                    + $"kernel est {r.EstimatedKernelFwhmPx:F2} ({r.EstimatedKernelBeta:F1}) vs effective {r.EffectiveKernelFwhmPx:F2} (drawn {r.ExtraFwhmPx:F2}, beta {r.MoffatBeta:F1}) [{r.KernelSource}{(r.KernelEstimateRefusal is null ? "" : ": " + r.KernelEstimateRefusal)}]");
            }

            var readable = estimated.Where(r => r.ComposedFwhmPx / r.CleanFwhmPx >= 1.3).ToArray();
            Assert.SkipWhen(readable.Length == 0, "no estimated row at 1.3x or more to read the width against");
            foreach (var r in readable)
            {
                r.EstimatedKernelFwhmPx!.Value.ShouldBe(r.EffectiveKernelFwhmPx!.Value, r.EffectiveKernelFwhmPx.Value * 0.20,
                    "the estimated kernel width must read the effective width within the pre-registered kill bound at 1.3x and up");
            }
        }

        /// <summary>
        /// The solver's contract on its own: a ratio the bracket cannot reach returns the bound, and a
        /// reachable one is realised to a thousandth on a continuous-width core.
        /// </summary>
        [Theory]
        [InlineData(2.15, 1.10, 3.0)]
        [InlineData(2.15, 1.50, 2.5)]
        [InlineData(1.53, 1.30, 4.0)]
        [InlineData(2.81, 1.05, 6.0)]
        public void TheNominalWidthSolvedForARatioRealisesIt(double cleanFwhm, double ratio, double beta)
        {
            // The production bracket (the exporter's pixel bounds), timed, because the solve runs once
            // per draw and a full export is two hundred thousand of them.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var nominal = DatasetDegradationExporter.SolveNominalFwhmForRatio(cleanFwhm, ratio, beta, 1.0, 0.0, 0.5, 4.0);
            clock.Stop();
            var realised = TianWen.Lib.Imaging.Degradation.MoffatComposition.ComposedFwhm(
                cleanFwhm, TianWen.Lib.Imaging.Degradation.MoffatComposition.DefaultCoreBeta,
                TianWen.Lib.Imaging.Degradation.PsfKernel.Moffat(nominal, beta)) / cleanFwhm;
            var quadrature = cleanFwhm * Math.Sqrt((ratio * ratio) - 1.0);
            output.WriteLine($"core {cleanFwhm} px beta {beta}: ratio {ratio} needs nominal {nominal:F3} px (quadrature {quadrature:F3}), realised {realised:F4}x, solved in {clock.Elapsed.TotalMilliseconds:F1} ms");
            realised.ShouldBe(ratio, 0.005);

            // The bounds are honoured: a target below what the floor kernel gives returns the floor.
            DatasetDegradationExporter.SolveNominalFwhmForRatio(cleanFwhm, 1.0001, beta, 1.0, 0.0, 2.0, 4.0).ShouldBe(2.0);
        }

        /// <summary>
        /// The label has to MOVE with the blur, or it carries no information for the model to condition
        /// on. Skipped rather than asserted when the fixture yields no measurement, because a synthetic
        /// plate is not guaranteed to present stars the detector accepts, and a silently vacuous
        /// assertion is worse than an honest skip.
        /// </summary>
        [Fact]
        public async Task ThePsf01LabelRisesWithTheInjectedBlur()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded-psf01-monotone");

            await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(
                    bake, outDir, Mode: DatasetDegradationExporter.DegradationMode.Blur,
                    Draws: 8, CellsPerSession: 2, Seed: 33, MinExtraFwhmPx: 0.5, MaxExtraFwhmPx: 4.0),
                logger: null,
                TestContext.Current.CancellationToken);

            var measured = ReadDegradationRows(outDir)
                .Where(r => r.Psf01Estimated is not null)
                .OrderBy(r => r.ExtraFwhmPx)
                .ToArray();

            Assert.SkipWhen(measured.Length < 6, $"only {measured.Length} rows carried a measurement");

            var half = measured.Length / 2;
            var gentle = measured.Take(half).Average(r => r.Psf01Estimated!.Value);
            var heavy = measured.Skip(measured.Length - half).Average(r => r.Psf01Estimated!.Value);
            output.WriteLine($"psf01 over the gentlest {half} draws {gentle:F3}, over the heaviest {half} {heavy:F3}");
            heavy.ShouldBeGreaterThan(gentle, "a conditioning label that does not move with the blur conditions on nothing");
        }

        /// <summary>
        /// Subsetting cells must SAMPLE, not take a prefix: the P0 cells arrive sorted row-major, so a
        /// prefix is the top of the canvas and a training set drawn from it sees one edge of every
        /// frame. Seeded, so the same cells come back on a re-run.
        /// </summary>
        [Fact]
        public async Task SubsettingCellsSamplesInsteadOfTakingTheTopOfTheFrame()
        {
            var bake = BuildBake();
            var outA = Path.Combine(_root, "subset-a");
            var outB = Path.Combine(_root, "subset-b");
            var options = new DatasetDegradationExporter.Options(bake, outA, Draws: 1, CellsPerSession: 1, Seed: 3);

            await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);
            await DatasetDegradationExporter.RunAsync(options with { OutDir = outB }, logger: null, TestContext.Current.CancellationToken);

            var a = ReadDegradationRows(outA).Single();
            var b = ReadDegradationRows(outB).Single();
            (a.CellX, a.CellY).ShouldBe((b.CellX, b.CellY), "the same seed must pick the same cell");

            // The fixture's two cells are (0,0) and the bottom-right one; a prefix would always pick
            // (0,0), so a seed that lands on the other one is what proves this samples.
            var seeds = Enumerable.Range(1, 12).Select(async s =>
            {
                var dir = Path.Combine(_root, $"subset-s{s}");
                await DatasetDegradationExporter.RunAsync(options with { OutDir = dir, Seed = s }, logger: null, TestContext.Current.CancellationToken);
                var row = ReadDegradationRows(dir).Single();
                return (row.CellX, row.CellY);
            });
            var picked = (await Task.WhenAll(seeds)).Distinct().ToArray();
            output.WriteLine($"cells picked across 12 seeds: {string.Join(", ", picked.Select(p => $"({p.CellX},{p.CellY})"))}");
            picked.Length.ShouldBeGreaterThan(1, "a prefix would pick the same cell for every seed");
        }

        /// <summary>
        /// The level the model is DEPLOYED at must be interior to the range it is trained across, or the
        /// conditioning plane reads an out-of-distribution level at inference: the H0 domain skew again,
        /// one layer up. Deployment depth is the master's own 1/sqrt(StackedFrames) and it varies by a
        /// factor of four across one bake, so the bottom of the range is derived per session rather than
        /// fixed. Measured on the real pool before this was pinned: the fixed 0.1 floor sat ABOVE the
        /// master depth of 34 of 51 sessions.
        /// </summary>
        [Theory]
        [InlineData(15)]    // a shallow session: master depth 0.258, above the 0.1 clamp
        [InlineData(64)]    // 0.125
        [InlineData(257)]   // the deepest in the organized pool: 0.062
        public async Task TheDeploymentDepthIsInteriorToTheInjectedRange(int stackedFrames)
        {
            var bake = BuildBake(stackedFrames);
            var outDir = Path.Combine(_root, $"depth-{stackedFrames}");

            await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 24, CellsPerSession: 1, Seed: 7),
                logger: null,
                TestContext.Current.CancellationToken);

            var rows = ReadDegradationRows(outDir);
            var masterDepth = 1.0 / Math.Sqrt(stackedFrames);
            rows.ShouldAllBe(r => r.MasterDepth == masterDepth);
            var lowest = rows.Min(r => r.DepthScale);
            output.WriteLine($"N={stackedFrames}: master depth {masterDepth:F3}, drawn depths {lowest:F3} to {rows.Max(r => r.DepthScale):F3}");
            lowest.ShouldBeLessThan(masterDepth, "the deployed level must sit inside the range, not at or past its edge");
        }

        [Fact]
        public async Task TheExportIsResumableAndSkipsWhatItAlreadyDid()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded-resume");
            var options = new DatasetDegradationExporter.Options(bake, outDir, Draws: 1, CellsPerSession: 1);

            var first = await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);
            var second = await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);

            first.Sessions.Length.ShouldBe(1);
            second.Sessions.Length.ShouldBe(0);
            second.Skipped.ShouldBe(1);
            ReadDegradationRows(outDir).Length.ShouldBe(1, "a skipped session must not append its rows twice");
        }

        [Fact]
        public async Task ASessionFilterNamesThePoolWithoutExportingTheBake()
        {
            var bake = BuildBake();
            var outDir = Path.Combine(_root, "degraded-filtered");

            var none = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 1, CellsPerSession: 1, SessionFilters: ["Another-Object"]),
                logger: null,
                TestContext.Current.CancellationToken);
            var matched = await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, outDir, Draws: 1, CellsPerSession: 1, SessionFilters: ["Another-Object", "testcam/none/target"]),
                logger: null,
                TestContext.Current.CancellationToken);

            none.Sessions.Length.ShouldBe(0, "a filter nothing matches exports nothing, and is not an error");
            none.Skipped.ShouldBe(0);
            matched.Sessions.Length.ShouldBe(1, "the match is a case-insensitive substring of the session id");
            matched.Sessions[0].SessionId.ShouldBe(SessionId);
        }

        [Fact]
        public async Task WritingTheCacheIntoTheBakeIsRefused()
        {
            var bake = BuildBake();

            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                new DatasetDegradationExporter.Options(bake, bake),
                logger: null,
                TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task TheShapeMeasurementSeparatesTheTwoInjectionArms()
        {
            var bake = BuildBake();
            var white = Path.Combine(_root, "shape-white");
            var warped = Path.Combine(_root, "shape-warped");
            var baseOptions = new DatasetDegradationExporter.Options(bake, white, Draws: 2, CellsPerSession: 0, Seed: 21);

            await DatasetDegradationExporter.RunAsync(baseOptions, logger: null, TestContext.Current.CancellationToken);
            await DatasetDegradationExporter.RunAsync(
                baseOptions with { OutDir = warped, Shape = DatasetDegradationExporter.NoiseShape.Warped },
                logger: null,
                TestContext.Current.CancellationToken);

            var whiteShape = await DatasetDegradationExporter.MeasureShapeAsync(white, bake, cancellationToken: TestContext.Current.CancellationToken);
            var warpedShape = await DatasetDegradationExporter.MeasureShapeAsync(warped, bake, cancellationToken: TestContext.Current.CancellationToken);

            foreach (var m in whiteShape.Concat(warpedShape))
            {
                output.WriteLine($"{m.Label,-24} pairs {m.Pairs,3}  band0 {m.Band0:E2}  band1 {m.Band1:E2}  band1/band0 {m.Ratio:F3}");
            }

            var w = whiteShape.Single(m => m.Label == "injected draws");
            var p = warpedShape.Single(m => m.Label == "injected draws");
            w.Pairs.ShouldBeGreaterThan(0);
            p.Ratio.ShouldBeGreaterThan(w.Ratio, "the warped arm has to be measurably smoother than the white one, or the arms are one experiment");
            whiteShape.ShouldContain(m => m.Label == "real sub pairs" && m.Pairs > 0);
        }

        /// <summary>
        /// A pool of many sensors and stacking paths is not one noise shape, so an export can span a range
        /// (--warp-sigma to --warp-sigma-max, and --white-fraction of white draws). Two claims, both pinned:
        /// each draw's row says which shape IT got, and the range changes the shape and nothing else, since
        /// it draws from a stream of its own: the same seed at a fixed shape lands every draw on the same
        /// cell at the same depth.
        /// </summary>
        [Fact]
        public async Task AShapeRangeVariesEachDrawAndChangesNothingElse()
        {
            var bake = BuildBake();
            var fixedDir = Path.Combine(_root, "shape-fixed");
            var rangeDir = Path.Combine(_root, "shape-range");
            var fixedOptions = new DatasetDegradationExporter.Options(bake, fixedDir, Draws: 8, CellsPerSession: 0, Seed: 33,
                Shape: DatasetDegradationExporter.NoiseShape.Warped, WarpResampleSigma: 0.2);

            await DatasetDegradationExporter.RunAsync(fixedOptions, logger: null, TestContext.Current.CancellationToken);
            await DatasetDegradationExporter.RunAsync(
                fixedOptions with { OutDir = rangeDir, WarpResampleSigmaMax = 1.0, WhiteFraction = 0.4 },
                logger: null,
                TestContext.Current.CancellationToken);

            var fixedRows = ReadDegradationRows(fixedDir);
            var rangeRows = ReadDegradationRows(rangeDir);

            fixedRows.ShouldAllBe(r => r.Shape == "Warped" && r.WarpSigma == 0.2, "a fixed export records its one shape on every row");
            rangeRows.ShouldContain(r => r.Shape == "White");
            rangeRows.ShouldContain(r => r.Shape == "Warped");
            rangeRows.Where(r => r.Shape == "White").ShouldAllBe(r => r.WarpSigma == null, "a white draw carries no smoothing");
            var sigmas = rangeRows.Where(r => r.Shape == "Warped").Select(r => r.WarpSigma!.Value).ToArray();
            sigmas.ShouldAllBe(s => s >= 0.2 && s <= 1.0);
            sigmas.Distinct().Count().ShouldBeGreaterThan(1, "the range must actually vary the smoothing from draw to draw");

            var byKey = fixedRows.ToDictionary(r => (r.SessionId, r.CellX, r.CellY, r.Draw));
            rangeRows.Length.ShouldBe(fixedRows.Length);
            foreach (var r in rangeRows)
            {
                var f = byKey[(r.SessionId, r.CellX, r.CellY, r.Draw)];
                r.DepthScale.ShouldBe(f.DepthScale, $"draw {r.Draw} of cell ({r.CellX}, {r.CellY}) must sit at the same depth under both exports");
            }
        }

        /// <summary>
        /// A drizzled master's draws take the drizzle smoothing and a demosaiced (unlabelled) one's the ordinary one, by
        /// the master's own STRATEGY card: the two integrations leave their noise in two shapes (E16b, third amendment).
        /// </summary>
        [Fact]
        public async Task ADrizzledMastersDrawsTakeTheDrizzleShape()
        {
            var drizzled = BuildBake(strategy: IntegrationStrategyKind.BayerDrizzle, name: "bake-drizzle");
            var demosaiced = BuildBake(name: "bake-ahd");
            foreach (var (bake, expected) in new[] { (drizzled, 0.0), (demosaiced, 0.5) })
            {
                var outDir = Path.Combine(_root, "shape-" + Path.GetFileName(bake));
                var result = await DatasetDegradationExporter.RunAsync(
                    new DatasetDegradationExporter.Options(bake, outDir, Draws: 2, CellsPerSession: 0, Seed: 5,
                        Shape: DatasetDegradationExporter.NoiseShape.Warped, WarpResampleSigma: 0.5, DrizzleWarpResampleSigma: 0.0),
                    logger: null,
                    TestContext.Current.CancellationToken);
                result.Failed.ShouldBe(0);
                ReadDegradationRows(outDir).ShouldAllBe(r => r.Shape == "Warped" && r.WarpSigma == expected, Path.GetFileName(bake));
            }
        }

        /// <summary>
        /// The one rule every mode picks a session's smoothing by: a drizzle by its STRATEGY card, a mono master by its one
        /// channel (#1243: the demosaiced setting made a mono master's injected noise too blotchy), a demosaiced colour master
        /// the ordinary value, and an unset override falls back to it.
        /// </summary>
        [Theory]
        [InlineData(nameof(IntegrationStrategyKind.BayerDrizzle), 3, 0.0)]
        [InlineData("", 3, 0.5)]
        [InlineData("", 1, 0.2)]
        [InlineData(nameof(IntegrationStrategyKind.InRamAllFrames), 1, 0.2)]
        public void ASessionsSmoothingFollowsWhatMadeItsMastersNoise(string strategy, int channels, double expected)
        {
            var options = new DatasetDegradationExporter.Options("bake", "out", Shape: DatasetDegradationExporter.NoiseShape.Warped,
                WarpResampleSigma: 0.5, DrizzleWarpResampleSigma: 0.0, MonoWarpResampleSigma: 0.2);

            DatasetDegradationExporter.SessionOptions(options, strategy, channels).WarpResampleSigma.ShouldBe(expected);
            var grain = options with { GrainFromSensor = true };
            DatasetDegradationExporter.SessionOptions(grain, strategy, channels, DatasetSessionLedger.VngFloorOnFrameScaleRecipe - 1).GrainFromSensor
                .ShouldBe(strategy == "" && channels == 3, "only a demosaic leaves a demosaic's grain");
            DatasetDegradationExporter.SessionOptions(grain, strategy, channels, DatasetSessionLedger.VngFloorOnFrameScaleRecipe).GrainFromSensor
                .ShouldBeFalse("another demosaic made it (#2785)");
            DatasetDegradationExporter.SessionOptions(grain, strategy, channels, bakeRecipe: null).GrainFromSensor.ShouldBeFalse("nothing says which demosaic made it");
            DatasetDegradationExporter.SessionOptions(options with { MonoWarpResampleSigma = null }, "", 1).WarpResampleSigma.ShouldBe(0.5);
        }

        /// <summary>Every channel's FWHM in the Stars fixture's PSF store.</summary>
        private const double PlateFwhm = 2.5;

        /// <summary>The peak above sky of every star of the shared bright scene: well under saturation, well over the noise.</summary>
        private const float SharedStarAmplitude = 3000f;

        /// <summary>
        /// A scene for <c>BrightMeasured</c>: thirty round stars on a 6 by 5 grid, 55 and 50 px apart (beyond the 12 px crowding
        /// reach), 50 px or more from every edge (beyond the 36 px a stamp needs), the same star in every channel.
        /// </summary>
        private static (float X, float Y)[] BrightGrid()
            => [.. Enumerable.Range(0, 30).Select(static i => (50.25f + (55 * (i % 6)), 50.25f + (50 * (i / 6))))];

        /// <summary>
        /// Beyond this distance from every injected star the Stars fixture's draw is untouched. From the render's own reach: a
        /// 30,000 ADU saturated star, at 1.2 times its amplitude and width, falls under 0.02 of green's master noise by 29 px,
        /// the brightest unsaturated star by 15. (While the render wrote the whole box around a star, its corners reached 41.)
        /// </summary>
        private const double UntouchedBeyondPx = 40.0;

        // The plates store's field profile, the one the Stars mode draws with by default: not the PSF store's, so a test can
        // tell which one a star was drawn with.
        private const double FieldFwhm = 2.2;
        private const double FieldBeta = 2.8;

        /// <summary>
        /// The Stars mode end to end (star-remover-training.md, R1): a starless plate and its catalogue beside the bake, the
        /// master's per-channel PSF in the store. Each draw is the plate plus the stars <c>injections.jsonl</c> records and
        /// nothing else: far from every injected star the draw is the clean tile to the bit, at every star it is brighter, a
        /// random star keeps three FWHM from every subtracted site, and the same seed makes the same bytes.
        /// </summary>
        [Fact]
        public async Task AStarsDrawIsThePlatePlusTheRecordedStarsAndNothingElse()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, sites) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0);
            var result = await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(0);

            var rows = ReadDegradationRows(options.OutDir);
            var injections = ReadInjectionRows(options.OutDir);
            rows.Length.ShouldBe(4, "two cells, two draws each");
            injections.Length.ShouldBe(rows.Length);
            var exclusion = InjectionPopulation.ExclusionFwhm * PlateFwhm;
            foreach (var row in rows)
            {
                row.Mode.ShouldBe(nameof(DatasetDegradationExporter.DegradationMode.Stars));
                row.NoiseAnchor.ShouldBe("master-calibration");
                row.Placement.ShouldBe(nameof(InjectionPlacement.Random));
                row.Stretch.ShouldBe("master", "the master's own parameters unless the plate's are asked for (#1776, R2w's read)");
                row.StretchSkySlopeRatio.ShouldNotBeNull().Length.ShouldBe(3);
                File.Exists(Path.Combine(options.OutDir, row.SigmaTile.ShouldNotBeNull())).ShouldBeTrue();
                var injection = injections.Single(i => i.Tile == row.Tile);
                injection.Stars.Length.ShouldBe(row.InjectedStars.ShouldNotBeNull());
                injection.Placed.ShouldBe(injection.Requested, "an uncrowded frame has room for every star");
                injection.Requested.ShouldBeGreaterThan(0);
                row.InjectionShortfall.ShouldBe(0);
                row.InjectedSaturated.ShouldBe(1);
                injection.SaturatedFallback.ShouldBeFalse("the catalogue has a saturated star of its own");
                var clips = injection.Stars.Single(static s => s.Saturated).ClipLevel.ShouldNotBeNull();
                clips.Length.ShouldBe(3);
                double.IsFinite(clips[0]).ShouldBeTrue("red clipped");
                clips[1].ShouldBe(double.PositiveInfinity, "green was not clipped, so it takes no level");

                foreach (var star in injection.Stars)
                {
                    var fx = star.X + row.CellX;
                    var fy = star.Y + row.CellY;
                    sites.Min(s => Math.Sqrt(((s.X - fx) * (s.X - fx)) + ((s.Y - fy) * (s.Y - fy)))).ShouldBeGreaterThanOrEqualTo(exclusion);
                    star.FwhmPx.ShouldAllBe(static f => Math.Abs(f - FieldFwhm) < 1e-9, "drawn with the plate builder's own profile, not the PSF store's");
                    star.AxisRatio.ShouldBe(1.0, "no catalogue star is bright enough to measure an elongation on, so every star is round");
                }

                var clean = ReadTileChannels(options.OutDir, CleanTileOf(row));
                var drawn = ReadTileChannels(options.OutDir, row.Tile);
                var untouched = 0;
                var changedFar = 0;
                for (var y = 0; y < TileSize; y++)
                {
                    for (var x = 0; x < TileSize; x++)
                    {
                        if (injection.Stars.Any(s => ((s.X - x) * (s.X - x)) + ((s.Y - y) * (s.Y - y)) < UntouchedBeyondPx * UntouchedBeyondPx))
                        {
                            continue;
                        }
                        untouched++;
                        var i = (y * TileSize) + x;
                        for (var c = 0; c < 3; c++)
                        {
                            if (drawn[c][i] != clean[c][i])
                            {
                                if (changedFar++ < 5)
                                {
                                    var nearest = injection.Stars.MinBy(s => ((s.X - x) * (s.X - x)) + ((s.Y - y) * (s.Y - y)))!;
                                    var distance = Math.Sqrt(((nearest.X - x) * (nearest.X - x)) + ((nearest.Y - y) * (nearest.Y - y)));
                                    output.WriteLine($"  changed x{x} y{y} c{c}: {clean[c][i]} -> {drawn[c][i]}, nearest star {distance:F1} px: " +
                                        $"saturated {nearest.Saturated}, amplitude {string.Join("/", nearest.Amplitude.Select(static a => a.ToString("E3")))}, " +
                                        $"clip {string.Join("/", (nearest.ClipLevel ?? []).Select(static a => a.ToString("E3")))}, row background {string.Join("/", row.BackgroundPerChannel!.Select(static a => a.ToString("E3")))}, " +
                                        $"one sub {string.Join("/", row.OneSubSigmaPerChannel!.Select(static a => a.ToString("E3")))}, depth {row.MasterDepth:F3}");
                                }
                            }
                        }
                    }
                }
                var dimmer = 0;
                var inside = injection.Stars.Where(static s => !s.Saturated && s.X >= 0 && s.Y >= 0 && s.X < TileSize - 0.5 && s.Y < TileSize - 0.5).ToArray();
                foreach (var star in inside)
                {
                    var i = ((int)Math.Round(star.Y) * TileSize) + (int)Math.Round(star.X);
                    if (Enumerable.Range(0, 3).Any(c => !(drawn[c][i] > clean[c][i])))
                    {
                        dimmer++;
                    }
                }
                output.WriteLine($"{row.Tile}: {injection.Stars.Length} stars ({inside.Length} unsaturated inside the tile), {untouched} px far from all of them, {changedFar} of those changed, {dimmer} stars not brighter than the plate");
                untouched.ShouldBeGreaterThan(TileSize * TileSize / 8, "the check must cover a real share of the tile");
                changedFar.ShouldBe(0);
                inside.Length.ShouldBeGreaterThan(0);
                dimmer.ShouldBe(0);
            }

            // The plate's stretch (H6, every export before #1776) exports the same draws and says so on every row.
            var fromPlate = options with { OutDir = Path.Combine(_root, "stars-plate-stretch"), StretchFromMaster = false };
            (await DatasetDegradationExporter.RunAsync(fromPlate, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var plateRows = ReadDegradationRows(fromPlate.OutDir);
            plateRows.Length.ShouldBe(rows.Length);
            plateRows.ShouldAllBe(static r => r.Stretch == "plate");
            File.ReadAllText(Path.Combine(fromPlate.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldBe(File.ReadAllText(Path.Combine(options.OutDir, DatasetDegradationExporter.InjectionManifestFileName)), "the stretch moves no star");

            // A black point by sky noise (#2309) exports the same draws too and says its depth on every row, where an
            // export from the minimum says nothing.
            var atDepth = options with { OutDir = Path.Combine(_root, "stars-black-point"), BlackPointSigma = 40 };
            var atDepthRun = await DatasetDegradationExporter.RunAsync(atDepth, logger: null, TestContext.Current.CancellationToken);
            atDepthRun.Failed.ShouldBe(0);
            atDepthRun.Sessions.Length.ShouldBeGreaterThan(0);
            var depthRows = ReadDegradationRows(atDepth.OutDir);
            depthRows.Length.ShouldBe(rows.Length);
            depthRows.ShouldAllBe(static r => r.StretchBlackPointSigma == 40);
            rows.ShouldAllBe(static r => r.StretchBlackPointSigma == null);
            File.ReadAllText(Path.Combine(atDepth.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldBe(File.ReadAllText(Path.Combine(options.OutDir, DatasetDegradationExporter.InjectionManifestFileName)), "the black point moves no star");
            depthRows.Zip(rows).Any(pair => !File.ReadAllBytes(Path.Combine(atDepth.OutDir, pair.First.Tile))
                    .AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(options.OutDir, pair.Second.Tile))))
                .ShouldBeTrue("the tiles are stretched from another black point");

            // One folder holds one rule (#2336): an export by another black point into a folder that holds rows is
            // refused before any work, with --force as without it, and the rows there stay as they were.
            foreach (var force in new[] { false, true })
            {
                var byTheMinimum = atDepth with { BlackPointSigma = null, Force = force };
                var refused = await Should.ThrowAsync<InvalidOperationException>(
                    async () => await DatasetDegradationExporter.RunAsync(byTheMinimum, logger: null, TestContext.Current.CancellationToken));
                refused.Message.ShouldContain("one folder holds one rule");
                refused.Message.ShouldContain("40 sky-noise sigma");
            }
            var intoTheMinimums = options with { BlackPointSigma = 60 };
            (await Should.ThrowAsync<InvalidOperationException>(
                async () => await DatasetDegradationExporter.RunAsync(intoTheMinimums, logger: null, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("at each channel's minimum");
            ReadDegradationRows(atDepth.OutDir).ShouldAllBe(static r => r.StretchBlackPointSigma == 40);
            ReadDegradationRows(atDepth.OutDir).Length.ShouldBe(depthRows.Length);
            ReadDegradationRows(options.OutDir).Length.ShouldBe(rows.Length);
            // The same rule into its own folder again is no refusal: every session is there already, so each one the first
            // run exported is skipped and none is exported a second time (#2350).
            var atDepthAgain = await DatasetDegradationExporter.RunAsync(atDepth, logger: null, TestContext.Current.CancellationToken);
            atDepthAgain.Failed.ShouldBe(0);
            atDepthAgain.Sessions.ShouldBeEmpty("no session is exported again");
            atDepthAgain.Skipped.ShouldBe(atDepthRun.Skipped + atDepthRun.Sessions.Length, "the first run's sessions are skipped, beside what it skipped itself");
            ReadDegradationRows(atDepth.OutDir).Length.ShouldBe(depthRows.Length);

            // A black point by quantile (R11) says its quantile on every row and no depth; a depth beside it is the depth bounded by
            // the quantile (#2870), whose rows say both; one folder holds one quantile; the same quantile again skips its sessions.
            var atQuantile = options with { OutDir = Path.Combine(_root, "stars-black-point-quantile"), BlackPointQuantile = 1e-3 };
            var atQuantileRun = await DatasetDegradationExporter.RunAsync(atQuantile, logger: null, TestContext.Current.CancellationToken);
            atQuantileRun.Failed.ShouldBe(0);
            atQuantileRun.Sessions.Length.ShouldBeGreaterThan(0);
            var quantileRows = ReadDegradationRows(atQuantile.OutDir);
            quantileRows.Length.ShouldBe(rows.Length);
            quantileRows.ShouldAllBe(static r => r.StretchBlackPointQuantile == 1e-3 && r.StretchBlackPointSigma == null);
            rows.ShouldAllBe(static r => r.StretchBlackPointQuantile == null);
            var bounded = atQuantile with { OutDir = Path.Combine(_root, "stars-both"), BlackPointSigma = 40 };
            (await DatasetDegradationExporter.RunAsync(bounded, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            ReadDegradationRows(bounded.OutDir).ShouldAllBe(static r => r.StretchBlackPointQuantile == 1e-3 && r.StretchBlackPointSigma == 40);
            foreach (var force in new[] { false, true })
            {
                var otherQuantile = await Should.ThrowAsync<InvalidOperationException>(async () => await DatasetDegradationExporter.RunAsync(
                    atQuantile with { BlackPointQuantile = 1e-2, Force = force }, logger: null, TestContext.Current.CancellationToken));
                otherQuantile.Message.ShouldContain("0.001 quantile");
            }
            (await Should.ThrowAsync<InvalidOperationException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { BlackPointQuantile = 1e-3 }, logger: null, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("with no quantile");
            var atQuantileAgain = await DatasetDegradationExporter.RunAsync(atQuantile, logger: null, TestContext.Current.CancellationToken);
            atQuantileAgain.Failed.ShouldBe(0);
            atQuantileAgain.Sessions.ShouldBeEmpty("no session is exported again");
            ReadDegradationRows(atQuantile.OutDir).Length.ShouldBe(quantileRows.Length);

            // The same seed, the same bytes: every star and every tile, and reading the stars back changes none of them.
            var again = options with { OutDir = Path.Combine(_root, "stars-again"), MeasureInjection = true };
            (await DatasetDegradationExporter.RunAsync(again, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            File.ReadAllText(Path.Combine(again.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldBe(File.ReadAllText(Path.Combine(options.OutDir, DatasetDegradationExporter.InjectionManifestFileName)));
            foreach (var row in rows)
            {
                File.ReadAllBytes(Path.Combine(again.OutDir, row.Tile)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(options.OutDir, row.Tile)));
            }

            var measure = File.ReadAllLines(Path.Combine(again.OutDir, DatasetDegradationExporter.InjectionMeasureFileName))
                .Where(static l => l.Length > 0)
                .Select(static l => JsonSerializer.Deserialize<DatasetDegradationExporter.InjectionMeasureRow>(l, ManifestJson)!)
                .Single();
            output.WriteLine($"measured: placed {measure.Placed}/{measure.Requested}, fitted {string.Join("/", measure.Fitted)}, " +
                $"FWHM ratio {string.Join("/", measure.FwhmRatio.Select(static v => v.ToString("F3")))}, beta ratio {string.Join("/", measure.BetaRatio.Select(static v => v.ToString("F3")))}, " +
                $"saturated plateau {measure.InjectedPlateauPx} px ({measure.InjectedSaturated}) against the master's {measure.RealPlateauPx} ({measure.RealSaturated}), clip passed {measure.ClipExceeded}");
            measure.Requested.ShouldBe(injections.Sum(static i => i.Requested));
            measure.Placed.ShouldBe(measure.Requested);
            measure.ClipExceeded.ShouldBe(0);
            measure.Fitted.Sum().ShouldBeGreaterThan(0, "the fixture's stars sit in the significance band");
            foreach (var (ratio, count) in measure.FwhmRatio.Zip(measure.Fitted))
            {
                if (count > 0)
                {
                    ratio.ShouldBe(1.0, 0.05, "a star is fitted back at the FWHM it was drawn with");
                }
            }
        }

        /// <summary>
        /// #1776: a plate's minimum sits in its deepest subtraction holes, so its own stretch is gentler at the sky than the
        /// master's, which is what inference stretches the master with. The stars stretch hands back the plate's parameters
        /// or, asked, the master's, exactly as the inference runner measures them, on the master's own unit scale; and its
        /// slope ratio reads the gap: well over 1 in the channel with the hole, 1 where the plate's floor is the master's.
        /// </summary>
        [Theory]
        [InlineData(1f)]
        [InlineData(1000f)]
        public void TheStarsStretchIsThePlatesOrTheMastersAndMeasuresTheGapBetween(float scale)
        {
            const int size = 128;
            var rng = new Random(3);
            var master = new float[3][,];
            var plate = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                (master[c], plate[c]) = (new float[size, size], new float[size, size]);
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        var sky = (0.01f + (0.0005f * (float)StarInjection.Gaussian(rng))) * scale;
                        (master[c][y, x], plate[c][y, x]) = (sky, sky);
                    }
                }
                // A few stars in the master; the plate has them subtracted.
                foreach (var (sx, sy) in new[] { (30, 40), (90, 70), (64, 110) })
                {
                    master[c][sy, sx] += 0.2f * scale;
                }
            }
            // One subtraction hole in red, deeper than any sky pixel.
            for (var y = 60; y < 63; y++)
            {
                for (var x = 60; x < 63; x++)
                {
                    plate[0][y, x] = 0.001f * scale;
                }
            }
            var masterImage = new Image(master, BitDepth.Float32, scale, 0f, 0f, new ImageMeta());
            var plateImage = new Image(plate, BitDepth.Float32, scale, 0f, 0f, new ImageMeta());
            var divisor = masterImage.ModelInputDivisor;
            var unitPlate = DatasetTileExporter.ToUnitRange(plateImage, divisor);
            var unitMaster = DatasetTileExporter.ToUnitRange(masterImage, divisor);

            var (masterApplied, masterMin, masterBalances) = ChunkedNafnetRunner.InputStretchParameters(unitMaster, unitMaster.AbsentPixels());
            var (plateApplied, plateMin, plateBalances) = ChunkedNafnetRunner.InputStretchParameters(unitPlate, unitPlate.AbsentPixels());
            masterApplied.ShouldBeTrue();
            plateApplied.ShouldBeTrue();

            var fromMaster = DatasetDegradationExporter.StarsStretch("test", masterImage, divisor, unitPlate, fromMaster: true);
            fromMaster.OrigMin.ShouldBe(masterMin.ShouldNotBeNull());
            fromMaster.Balances.ShouldBe(masterBalances.ShouldNotBeNull());
            var fromPlate = DatasetDegradationExporter.StarsStretch("test", masterImage, divisor, unitPlate, fromMaster: false);
            fromPlate.OrigMin.ShouldBe(plateMin.ShouldNotBeNull());
            fromPlate.Balances.ShouldBe(plateBalances.ShouldNotBeNull());
            fromPlate.SkySlopeRatio.ShouldBe(fromMaster.SkySlopeRatio);

            output.WriteLine($"scale {scale}: slope ratio master over plate {string.Join(" / ", fromMaster.SkySlopeRatio.Select(static r => r.ToString("F3")))}");
            fromMaster.SkySlopeRatio[0].ShouldBeGreaterThan(1.5, "the hole drops red's floor, so the plate's stretch is gentler at the sky");
            fromMaster.SkySlopeRatio[1].ShouldBe(1.0, 0.05, "green's plate floor is the master's");
            fromMaster.SkySlopeRatio[2].ShouldBe(1.0, 0.05);

            // With a depth (#2309) each side's black point lies that many sky-noise sigma under its own median, as the
            // runner sets it for a model whose contract states the depth, and the hole no longer sets the plate's stretch.
            const double depth = 40;
            var (depthApplied, depthMin, depthBalances) = ChunkedNafnetRunner.InputStretchParameters(unitMaster, unitMaster.AbsentPixels(), depth);
            depthApplied.ShouldBeTrue();
            var atDepth = DatasetDegradationExporter.StarsStretch("test", masterImage, divisor, unitPlate, fromMaster: true, blackPointSigma: depth);
            atDepth.OrigMin.ShouldBe(depthMin.ShouldNotBeNull());
            atDepth.Balances.ShouldBe(depthBalances.ShouldNotBeNull());
            atDepth.OrigMin.ShouldNotBe(fromMaster.OrigMin);
            output.WriteLine($"scale {scale}: at {depth} sigma, slope ratio master over plate {string.Join(" / ", atDepth.SkySlopeRatio.Select(static r => r.ToString("F3")))}");
            atDepth.SkySlopeRatio[0].ShouldBe(1.0, 0.05, "the hole is one of the plate's pixels and no longer its black point");
            atDepth.SkySlopeRatio[1].ShouldBe(1.0, 0.05);
            atDepth.SkySlopeRatio[2].ShouldBe(1.0, 0.05);
        }

        /// <summary>
        /// A line filter on a colour sensor leaves a channel too few stars for the PSF store to measure (the Rim Nebula's SII
        /// night has no blue profile): that channel takes the nearest measured channel's profile, and the session exports.
        /// </summary>
        [Fact]
        public async Task AChannelThePsfStoreCouldNotMeasureBorrowsItsNearestMeasuredChannel()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake,
                [new PsfProfileFit.Result(2.5, 3.0, 0.01, 0.02, 10), new PsfProfileFit.Result(3.0, 2.5, 0.01, 0.02, 10), null]);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars-borrowed"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, Profile: StarProfileFamily.Moffat);
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var stars = ReadInjectionRows(options.OutDir).SelectMany(static i => i.Stars).ToArray();
            stars.ShouldNotBeEmpty();
            stars.ShouldAllBe(static s => s.FwhmPx[0] == 2.5 && s.FwhmPx[1] == 3.0 && s.FwhmPx[2] == 3.0, "blue takes green's profile, its nearest");
            stars.ShouldAllBe(static s => s.Beta[2] == 2.5);
        }

        /// <summary>
        /// Synthetics S4 end to end: the fixture's plate is noise-free, so the noise it reads shares nothing between its
        /// channels, and with the option on the export is the export without it to the byte, every tile, plane and row; the
        /// option takes nothing from any draw's streams.
        /// </summary>
        [Fact]
        public async Task ANoiseCorrelationReadAsNoneLeavesEveryFileAsItWas()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars-independent"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SyntheticBackground: true);
            var correlated = options with { OutDir = Path.Combine(_root, "stars-correlated"), ChannelNoiseCorrelation = true };
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(correlated, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var files = Directory.GetFiles(Path.Combine(options.OutDir, "tiles"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(options.OutDir, f)).Order(StringComparer.Ordinal).ToArray();
            files.Length.ShouldBeGreaterThan(4);
            Directory.GetFiles(Path.Combine(correlated.OutDir, "tiles"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(correlated.OutDir, f)).Order(StringComparer.Ordinal).ShouldBe(files);
            foreach (var file in files)
            {
                File.ReadAllBytes(Path.Combine(correlated.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(options.OutDir, file)), file);
            }
            File.ReadAllText(Path.Combine(correlated.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldBe(File.ReadAllText(Path.Combine(options.OutDir, DatasetDegradationExporter.InjectionManifestFileName)));
        }

        /// <summary>
        /// Synthetics S4b end to end: the fixture's plate is noise-free, so there is no cross-structure to read, and with the
        /// option on every tile, plane and injection row is the export without it to the byte; the shared field is a stream of
        /// its own and nothing is drawn from it. Only the degradation rows say the option was on, and an export without it
        /// leaves them as they were.
        /// </summary>
        [Fact]
        public async Task ACrossStructureReadAsNoneLeavesEveryFileAsItWasAndTheRowsSayTheOptionWasOn()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars-unstructured"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SyntheticBackground: true);
            var explicitlyOff = options with { OutDir = Path.Combine(_root, "stars-structure-off"), ChannelNoiseStructure = false };
            var structured = options with { OutDir = Path.Combine(_root, "stars-structured"), ChannelNoiseStructure = true };
            foreach (var run in new[] { options, explicitlyOff, structured })
            {
                (await DatasetDegradationExporter.RunAsync(run, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }

            var files = Directory.GetFiles(Path.Combine(options.OutDir, "tiles"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(options.OutDir, f)).Order(StringComparer.Ordinal).ToArray();
            files.Length.ShouldBeGreaterThan(4);
            foreach (var other in new[] { explicitlyOff, structured })
            {
                Directory.GetFiles(Path.Combine(other.OutDir, "tiles"), "*", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(other.OutDir, f)).Order(StringComparer.Ordinal).ShouldBe(files);
                foreach (var file in files)
                {
                    File.ReadAllBytes(Path.Combine(other.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(options.OutDir, file)), file);
                }
                File.ReadAllText(Path.Combine(other.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                    .ShouldBe(File.ReadAllText(Path.Combine(options.OutDir, DatasetDegradationExporter.InjectionManifestFileName)));
            }
            ReadDegradationRows(options.OutDir).ShouldAllBe(static r => r.NoiseStructure == null && r.NoiseStructureShrink == null);
            ReadDegradationRows(explicitlyOff.OutDir).ShouldAllBe(static r => r.NoiseStructure == null && r.NoiseStructureShrink == null);
            ReadDegradationRows(structured.OutDir).ShouldAllBe(static r => r.NoiseStructure == "cross-lags" && r.NoiseStructureShrink != null);
        }

        /// <summary>
        /// #1241 end to end: a star-shapes file with a brightness trend per channel draws each channel's wing on its own, and
        /// <c>ClampWingRelations</c> holds every drawn star's channels to the envelope that file's real masters span. The fixture's
        /// field profile is one profile in all three channels, so an envelope of exactly green's light (every ratio 1) makes every
        /// clamped star's three gains equal; with the option off no row says anything of a clamp and the files are what they were,
        /// and an envelope no star leaves changes no byte of any tile, plane or row but the log's.
        /// </summary>
        [Fact]
        public async Task AWingRelationClampHoldsEveryStarToTheRealEnvelopeAndNothingElseMoves()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            StarShapeRow Row(string id, params double[][] lights)
                => new StarShapeRow(id, [.. lights.Select((l, b) => new StarShapeBand(100f * (b + 1), 50,
                    [.. l.Select(static v => new StarShapeChannel(v, v, 1.0, Stars: 50, Weight: 5000.0))], 100f * (b + 1)))]);
            // The master's own trend row: bands at 30, 100 and 400 sigma with a different gain and slope in every channel.
            float[] significance = [30f, 100f, 400f];
            double[] bright = [2.4, 1.5, 1.1];
            double[] slope = [0.7, 0.2, -0.3];
            var trend = new StarShapeRow(SessionId, [.. significance.Select(s => new StarShapeBand(s * 0.7f, 50,
                [.. bright.Select((g, c) => new StarShapeChannel(1.0, 1.0, g * Math.Pow(s / 400.0, slope[c]), Stars: 50, Weight: 5000.0))], s))],
                "TestCam", slope.ToImmutableArray());
            async Task<string> ShapesAsync(string name, params StarShapeRow[] others)
            {
                var path = Path.Combine(_root, name);
                await StarShape.AppendAsync(path, trend, TestContext.Current.CancellationToken);
                foreach (var other in others)
                {
                    await StarShape.AppendAsync(path, other, TestContext.Current.CancellationToken);
                }
                return path;
            }
            var narrow = await ShapesAsync("shapes-narrow.jsonl", Row("equal", [1.0, 1.0, 1.0]));
            var wide = await ShapesAsync("shapes-wide.jsonl", Row("wide", [0.001, 1.0, 0.001], [1000.0, 1.0, 1000.0]));
            // The trend row's own bands are in the envelope too (RealLight 1 in every channel), and so is the pair above.
            var baseOptions = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars-trend"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0, StarShapesPath: narrow);
            (await DatasetDegradationExporter.RunAsync(baseOptions, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var free = ReadInjectionRows(baseOptions.OutDir);
            var freeStars = free.SelectMany(static i => i.Stars).ToArray();
            freeStars.ShouldNotBeEmpty();
            freeStars.ShouldContain(static s => s.HaloGain != null && Math.Abs(s.HaloGain[0] - s.HaloGain[1]) > 0.05, "the trend draws the channels apart");
            File.ReadAllText(Path.Combine(baseOptions.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldNotContain("WingClamped", Case.Sensitive, "without the option no row says anything of a clamp");
            free.ShouldAllBe(static i => i.WingClamped == 0);

            var held = baseOptions with { OutDir = Path.Combine(_root, "stars-clamped"), ClampWingRelations = true };
            (await DatasetDegradationExporter.RunAsync(held, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var clamped = ReadInjectionRows(held.OutDir);
            clamped.Length.ShouldBe(free.Length);
            clamped.Sum(static i => i.WingClamped).ShouldBeGreaterThan(0);
            foreach (var (before, after) in free.Zip(clamped))
            {
                after.Stars.Length.ShouldBe(before.Stars.Length);
                for (var i = 0; i < after.Stars.Length; i++)
                {
                    (after.Stars[i].X, after.Stars[i].Y).ShouldBe((before.Stars[i].X, before.Stars[i].Y), "the stars keep their places");
                    after.Stars[i].Amplitude.ShouldBe(before.Stars[i].Amplitude, "and their brightness and colour");
                    var gains = after.Stars[i].HaloGain.ShouldNotBeNull();
                    gains[0].ShouldBe(gains[1], 1e-6, "an envelope of green's own light leaves every channel the wing green has");
                    gains[2].ShouldBe(gains[1], 1e-6);
                    gains[1].ShouldBe(before.Stars[i].HaloGain.ShouldNotBeNull()[1], 1e-9, "green is never moved");
                }
            }

            // No star leaves an envelope this wide, so nothing moves: every tile, plane and row but the clamp's own.
            var open = baseOptions with { OutDir = Path.Combine(_root, "stars-open"), StarShapesPath = wide, ClampWingRelations = true };
            var openFree = baseOptions with { OutDir = Path.Combine(_root, "stars-open-free"), StarShapesPath = wide };
            (await DatasetDegradationExporter.RunAsync(open, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(openFree, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            ReadInjectionRows(open.OutDir).ShouldAllBe(static i => i.WingClamped == 0);
            var files = Directory.GetFiles(Path.Combine(openFree.OutDir, "tiles"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(openFree.OutDir, f)).Order(StringComparer.Ordinal).ToArray();
            files.Length.ShouldBeGreaterThan(4);
            foreach (var file in files)
            {
                File.ReadAllBytes(Path.Combine(open.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(openFree.OutDir, file)), file);
            }
            File.ReadAllText(Path.Combine(open.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldBe(File.ReadAllText(Path.Combine(openFree.OutDir, DatasetDegradationExporter.InjectionManifestFileName)));

            // The option reads its envelope off the file and does not meet a wing cut.
            var noFile = baseOptions with { OutDir = Path.Combine(_root, "stars-no-file"), StarShapesPath = null, ClampWingRelations = true };
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(noFile, logger: null, TestContext.Current.CancellationToken));
            var cut = held with { OutDir = Path.Combine(_root, "stars-cut"), ChannelWingCut = 0.5 };
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(cut, logger: null, TestContext.Current.CancellationToken));
            var chromatic = held with { OutDir = Path.Combine(_root, "stars-chromatic"), ChromaticWidthRatio = 1.3 };
            var refused = await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(chromatic, logger: null, TestContext.Current.CancellationToken));
            refused.Message.ShouldContain("channel widths");
        }

        /// <summary>
        /// #1947: <c>NoiseScale</c> carries every plate cell at that many times the master's noise. The stars are the ones an
        /// export without it draws, to the byte of injections.jsonl; the clean tile is no longer the plate's, yet far from every
        /// star the draw is still its clean tile to the bit, since both carry the same added noise; the clean tile's conditioning
        /// plane is the scale times the plain one's; and every row says so. Refused on a synthetic background and outside (1, 16].
        /// </summary>
        [Fact]
        public async Task ANoiseScaleCarriesThePlateAtMoreNoiseAndMovesNoStar()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var plain = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars-plain"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0);
            var noisy = plain with { OutDir = Path.Combine(_root, "stars-noisy"), NoiseScale = 4.0 };
            (await DatasetDegradationExporter.RunAsync(plain, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(noisy, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            File.ReadAllText(Path.Combine(noisy.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldBe(File.ReadAllText(Path.Combine(plain.OutDir, DatasetDegradationExporter.InjectionManifestFileName)), "the noise moves no star");
            ReadDegradationRows(plain.OutDir).ShouldAllBe(static r => r.NoiseScale == null);
            var rows = ReadDegradationRows(noisy.OutDir);
            rows.Length.ShouldBe(4);
            rows.ShouldAllBe(static r => r.NoiseScale == 4.0);
            var injections = ReadInjectionRows(noisy.OutDir);
            foreach (var row in rows)
            {
                var clean = ReadTileChannels(noisy.OutDir, CleanTileOf(row));
                var plainClean = ReadTileChannels(plain.OutDir, CleanTileOf(row));
                var drawn = ReadTileChannels(noisy.OutDir, row.Tile);
                var stars = injections.Single(i => i.Tile == row.Tile).Stars;
                var moved = 0;
                var untouched = 0;
                var changedFar = 0;
                for (var i = 0; i < TileSize * TileSize; i++)
                {
                    int x = i % TileSize, y = i / TileSize;
                    var far = !stars.Any(s => ((s.X - x) * (s.X - x)) + ((s.Y - y) * (s.Y - y)) < UntouchedBeyondPx * UntouchedBeyondPx);
                    untouched += far ? 1 : 0;
                    for (var c = 0; c < 3; c++)
                    {
                        moved += clean[c][i] != plainClean[c][i] ? 1 : 0;
                        changedFar += far && drawn[c][i] != clean[c][i] ? 1 : 0;
                    }
                }
                moved.ShouldBeGreaterThan(TileSize * TileSize, "the clean tile carries the added noise");
                untouched.ShouldBeGreaterThan(TileSize * TileSize / 8);
                changedFar.ShouldBe(0, "the draw is laid on the same noisy cell as its clean tile");

                var sigma = ReadTile(noisy.OutDir, DatasetDegradationExporter.SigmaPathFor(CleanTileOf(row)));
                var plainSigma = ReadTile(plain.OutDir, DatasetDegradationExporter.SigmaPathFor(CleanTileOf(row)));
                var ratios = sigma.Zip(plainSigma, static (a, b) => b > 0 ? a / b : float.NaN).Where(float.IsFinite).Order().ToArray();
                ratios.Length.ShouldBeGreaterThan(TileSize * TileSize / 2);
                ratios[ratios.Length / 2].ShouldBe(4.0f, 0.5f, "the conditioning plane is at the shallower depth");
            }

            var synthetic = noisy with { OutDir = Path.Combine(_root, "stars-noisy-synthetic"), SyntheticBackground = true };
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(synthetic, logger: null, TestContext.Current.CancellationToken));
            var none = noisy with { OutDir = Path.Combine(_root, "stars-noisy-one"), NoiseScale = 1.0 };
            await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await DatasetDegradationExporter.RunAsync(none, logger: null, TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// #2227: a plate with no block to read its noise from does not fail the session. It keeps the recorded level, as
        /// a plate too quiet to believe does: its rows carry no plate ratio and the level every tile is drawn at is the
        /// one an export told to use the record gives. It used to throw, and neither behaviour had a test.
        /// </summary>
        [Fact]
        public async Task APlateWhoseNoiseCannotBeReadOrBelievedKeepsTheRecordedLevel()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var recorded = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars-holed-recorded"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 1,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                NoiseAsRecorded: true);
            (await DatasetDegradationExporter.RunAsync(recorded, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var probed = ReadDegradationRows(recorded.OutDir)[0];
            var recordedSigma = probed.OneSubSigmaPerChannel.ShouldNotBeNull().Select(s => s * probed.MasterDepth).ToArray();
            RetainedMasterStore.TryRead(bake, SessionId, out var fixtureMaster, logger: null).ShouldBeTrue();
            var divisor = fixtureMaster.ModelInputDivisor;
            fixtureMaster.Release();

            // The fixture's own plate is a noise-free ramp, which the bound does not believe (it reads under
            // StretchedNoise.MinPlateNoiseRatio of the record): that plate changes nothing either, the other half of the guard.
            var quiet = recorded with { OutDir = Path.Combine(_root, "stars-quiet-default"), NoiseAsRecorded = false };
            (await DatasetDegradationExporter.RunAsync(quiet, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var recordedOnQuiet = ReadDegradationRows(recorded.OutDir);
            foreach (var row in ReadDegradationRows(quiet.OutDir))
            {
                row.OneSubSigmaPerChannel.ShouldNotBeNull().ShouldBe(recordedOnQuiet.Single(r => r.Tile == row.Tile).OneSubSigmaPerChannel.ShouldNotBeNull(),
                    "a plate too quiet to believe leaves the level at the recorded one");
            }

            // The plate carries noise at 0.8 of the record, which the bound believes and lowers the level by (the test
            // below shows that on the same plate without holes). `holes` takes one pixel out of every 16 by 16 square:
            // every 32 px block then holds an absent pixel, so none is free to read the noise from, while nearly all of
            // the plate is still there to cut cells from.
            void WritePlate(bool holes)
            {
                var noiseRng = new Random(7);
                var planes = new float[3][,];
                for (var c = 0; c < 3; c++)
                {
                    var p = new float[H, W];
                    for (var y = 0; y < H; y++)
                    {
                        for (var x = 0; x < W; x++)
                        {
                            var gauss = Math.Sqrt(-2.0 * Math.Log(1.0 - noiseRng.NextDouble())) * Math.Cos(2.0 * Math.PI * noiseRng.NextDouble());
                            p[y, x] = holes && y % 16 == 8 && x % 16 == 8
                                ? float.NaN
                                : (float)(900.0 + (c * 120.0) + (140.0 * x / (W - 1)) + (60.0 * y / (H - 1)) + (0.8 * recordedSigma[c] * divisor * gauss));
                        }
                    }
                    planes[c] = p;
                }
                var plate = new Image(planes, BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
                plate.WriteToFitsFile(Path.Combine(platesRoot, "plates", DatasetTileExporter.Sanitize(SessionId) + "_plate.fits"));
                plate.Release();
            }

            // Premise: without the holes this plate IS read, so a null ratio below can only be the missing block.
            WritePlate(holes: false);
            var whole = recorded with { OutDir = Path.Combine(_root, "stars-whole-default"), NoiseAsRecorded = false };
            (await DatasetDegradationExporter.RunAsync(whole, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            ReadDegradationRows(whole.OutDir).ShouldAllBe(static r => r.PlateNoiseRatio != null, "premise: the plate's noise is read when a block is free");

            WritePlate(holes: true);
            (await DatasetDegradationExporter.RunAsync(recorded with { OutDir = Path.Combine(_root, "stars-holed-recorded-2") }, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            recorded = recorded with { OutDir = Path.Combine(_root, "stars-holed-recorded-2") };
            var byDefault = recorded with { OutDir = Path.Combine(_root, "stars-holed-default"), NoiseAsRecorded = false };
            (await DatasetDegradationExporter.RunAsync(byDefault, logger: null, TestContext.Current.CancellationToken)).Failed
                .ShouldBe(0, "a plate whose noise cannot be read is not a failed session");

            var recordedRows = ReadDegradationRows(recorded.OutDir);
            var rows = ReadDegradationRows(byDefault.OutDir);
            rows.Length.ShouldBeGreaterThan(0, "the session exported tiles");
            rows.Length.ShouldBe(recordedRows.Length);
            foreach (var row in rows)
            {
                row.PlateNoiseRatio.ShouldBeNull("no ratio was read, so none is recorded");
                row.OneSubSigmaPerChannel.ShouldNotBeNull().ShouldBe(recordedRows.Single(r => r.Tile == row.Tile).OneSubSigmaPerChannel.ShouldNotBeNull(),
                    "the level is the recorded one");
            }
        }

        /// <summary>
        /// #1786: by default each session's level is held to its plate's own estimate. With <c>NoiseAsRecorded</c> no row says
        /// anything of it; by default every row carries the ratio per channel and its one-sub sigma is the recorded export's times
        /// the ratio where the ratio is under 1 and the recorded one where it is not; the stars, knots and kept cores are the
        /// recorded export's to the byte of injections.jsonl, which holds at least one of each; and under a noise scale nothing is
        /// bounded. (The faint stars' cap keeps the recorded level too: the test after this one, on a larger catalogue.)
        /// </summary>
        [Fact]
        public async Task ThePlateBoundsTheNoiseLevelByDefaultAndMovesNoStar()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            await GiveThePlateNoiseAsync(bake, platesRoot, 0.8);

            // The scene the byte comparison holds has to be there, a knot and a kept core, and the fixture has few cells: the
            // first seed whose plain export draws both is the one compared.
            DatasetDegradationExporter.Options? found = null;
            for (var seed = 1; seed <= 24 && found is null; seed++)
            {
                var candidate = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, $"stars-recorded-{seed}"),
                    Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: seed,
                    NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                    SyntheticBackground: true, KeptCores: true, NoiseAsRecorded: true);
                (await DatasetDegradationExporter.RunAsync(candidate, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                var drawn = ReadInjectionRows(candidate.OutDir);
                if (drawn.Any(static i => i.Knots is { Length: > 0 }) && drawn.Any(static i => i.Core is not null))
                {
                    found = candidate;
                }
            }
            var plain = found.ShouldNotBeNull("no seed from 1 to 24 drew both a knot and a kept core");
            var bounded = plain with { OutDir = Path.Combine(_root, "stars-from-plate"), NoiseAsRecorded = false };
            (await DatasetDegradationExporter.RunAsync(bounded, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            File.ReadAllText(Path.Combine(bounded.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldBe(File.ReadAllText(Path.Combine(plain.OutDir, DatasetDegradationExporter.InjectionManifestFileName)), "the level moves no star, knot or core");
            var plainRows = ReadDegradationRows(plain.OutDir);
            plainRows.ShouldAllBe(static r => r.PlateNoiseRatio == null);
            var rows = ReadDegradationRows(bounded.OutDir);
            rows.Length.ShouldBe(plainRows.Length);
            var lowered = 0;
            foreach (var row in rows)
            {
                var was = plainRows.Single(r => r.Tile == row.Tile);
                var ratio = row.PlateNoiseRatio.ShouldNotBeNull();
                ratio.Length.ShouldBe(3);
                var sigma = row.OneSubSigmaPerChannel.ShouldNotBeNull();
                var wasSigma = was.OneSubSigmaPerChannel.ShouldNotBeNull();
                for (var c = 0; c < 3; c++)
                {
                    ratio[c].ShouldBeInRange(0.6, 1.0, $"channel {c}: the plate was given 0.8 of the recorded noise");
                    sigma[c].ShouldBe(wasSigma[c] * Math.Min(1.0, ratio[c]), wasSigma[c] * 1e-9, $"channel {c}");
                    lowered += ratio[c] < 1.0 ? 1 : 0;
                }
            }
            lowered.ShouldBeGreaterThan(0, "no channel of the fixture's plate reads under its record, so the lowering was not exercised");

            var scaled = bounded with { OutDir = Path.Combine(_root, "stars-from-plate-scaled"), SyntheticBackground = false, KeptCores = false, NoiseScale = 4.0 };
            var scaledRecorded = scaled with { OutDir = Path.Combine(_root, "stars-recorded-scaled"), NoiseAsRecorded = true };
            (await DatasetDegradationExporter.RunAsync(scaled, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(scaledRecorded, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var scaledRows = ReadDegradationRows(scaled.OutDir);
            var scaledRecordedRows = ReadDegradationRows(scaledRecorded.OutDir);
            scaledRows.Length.ShouldBeGreaterThan(0);
            scaledRows.Length.ShouldBe(scaledRecordedRows.Length);
            scaledRows.ShouldAllBe(static r => r.PlateNoiseRatio == null);
            foreach (var row in scaledRows)
            {
                row.OneSubSigmaPerChannel.ShouldNotBeNull().ShouldBe(scaledRecordedRows.Single(r => r.Tile == row.Tile).OneSubSigmaPerChannel.ShouldNotBeNull(),
                    "under a noise scale the level is the recorded one");
            }
        }

        /// <summary>
        /// #2642: with <c>BurntCores</c> the cell's own nebula is raised past its first channel's clip and the TARGET keeps it,
        /// clipped; every draw is clipped with it, so on the plateau a draw is its target and nowhere does it pass the plateau;
        /// the stars are the plain export's, star for star; and away from the core the target is the plain export's to the
        /// byte. The fixture's plate gets an H-alpha-like nebula (red over green 2.3) both cells hold.
        /// </summary>
        [Fact]
        public async Task ABurntCoreStaysInTheTargetClippedAndEveryDrawClipsWithIt()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            WriteNebulaPlate(platesRoot, cx: 192, cy: 160, sigma: 30.0, [2000.0, 870.0, 760.0]);

            // A core drawn well past its clip, so the plateau is there to read: the first seed whose export draws one.
            DatasetDegradationExporter.Options? found = null;
            for (var seed = 1; seed <= 16 && found is null; seed++)
            {
                var candidate = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, $"stars-burnt-{seed}"),
                    Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: seed,
                    NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                    SyntheticBackground: true, NoiseAsRecorded: true, BurntCores: 1.0);
                (await DatasetDegradationExporter.RunAsync(candidate, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                if (ReadInjectionRows(candidate.OutDir).Any(static i => i.Burnt is { Over: > 1.3 }))
                {
                    found = candidate;
                }
            }
            var burnt = found.ShouldNotBeNull("no seed from 1 to 16 drew a core past 1.3 times its clip");
            var plain = burnt with { OutDir = Path.Combine(_root, "stars-burnt-plain"), BurntCores = null };
            (await DatasetDegradationExporter.RunAsync(plain, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var burntRows = ReadInjectionRows(burnt.OutDir);
            var plainRows = ReadInjectionRows(plain.OutDir);
            burntRows.Length.ShouldBe(plainRows.Length);
            burntRows.ShouldAllBe(static r => r.Burnt != null, "both cells hold the nebula, and the share is 1");
            plainRows.ShouldAllBe(static r => r.Burnt == null);
            for (var i = 0; i < burntRows.Length; i++)
            {
                JsonSerializer.Serialize(burntRows[i] with { Burnt = null }, ManifestJson)
                    .ShouldBe(JsonSerializer.Serialize(plainRows[i], ManifestJson), "the core moves no star, knot or kept core");
            }

            var checkedCores = 0;
            foreach (var row in ReadDegradationRows(burnt.OutDir))
            {
                var core = burntRows.Single(r => r.Tile == row.Tile).Burnt.ShouldNotBeNull();
                var clean = ReadTileChannels(burnt.OutDir, CleanTileOf(row));
                var plainClean = ReadTileChannels(plain.OutDir, CleanTileOf(row));
                var drawn = ReadTileChannels(burnt.OutDir, row.Tile);
                var first = core.FirstClipped;
                first.ShouldBe(0, "an H-alpha-like nebula clips in red first");

                // Away from the window's cut the target is the plain export's.
                var reach = ((BurntCores.WindowCutSigmas + BurntCores.MaxLumpOffset) * core.SigmaMajorPx) + 2;
                for (var y = 0; y < TileSize; y++)
                {
                    for (var x = 0; x < TileSize; x++)
                    {
                        if (Math.Abs(x - core.X) > reach || Math.Abs(y - core.Y) > reach)
                        {
                            var i = (y * TileSize) + x;
                            for (var c = 0; c < 3; c++)
                            {
                                clean[c][i].ShouldBe(plainClean[c][i], $"channel {c} at ({x}, {y}), outside the core");
                            }
                        }
                    }
                }
                if (core.Over <= 1.0)
                {
                    continue;
                }
                checkedCores++;
                // The target holds the clipped core: its first channel's top is a plateau the plain target never reached.
                var top = clean[first].Max();
                top.ShouldBeGreaterThan(plainClean[first].Max(), "the core raises the nebula");
                var plateau = Enumerable.Range(0, clean[first].Length).Where(i => clean[first][i] == top).ToArray();
                plateau.Length.ShouldBeGreaterThanOrEqualTo(10, $"a core drawn {core.Over:F2} times its clip holds a plateau");
                // On the plateau the draw is its target, the stars clipped into it; nowhere does the draw pass it.
                foreach (var i in plateau)
                {
                    drawn[first][i].ShouldBe(top, $"pixel {i} on the plateau");
                }
                drawn[first].Max().ShouldBeLessThanOrEqualTo(top);
            }
            checkedCores.ShouldBeGreaterThan(0);
        }

        // The fixture's plate (BuildPlatesStoreAsync's sky) with a round nebula of the given peak per channel added.
        private static void WriteNebulaPlate(string platesRoot, int cx, int cy, double sigma, double[] peak)
        {
            var planes = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                var p = new float[H, W];
                for (var y = 0; y < H; y++)
                {
                    for (var x = 0; x < W; x++)
                    {
                        var r2 = ((x - cx) * (x - cx)) + ((y - cy) * (y - cy));
                        p[y, x] = (float)(900.0 + (c * 120.0) + (140.0 * x / (W - 1)) + (60.0 * y / (H - 1)) + (peak[c] * Math.Exp(-r2 / (2 * sigma * sigma))));
                    }
                }
                planes[c] = p;
            }
            var plate = new Image(planes, BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
            plate.WriteToFitsFile(Path.Combine(platesRoot, "plates", DatasetTileExporter.Sanitize(SessionId) + "_plate.fits"));
            plate.Release();
        }

        /// <summary>
        /// #2218: the faint stars' cap is read at the RECORDED level, as the knots and kept cores are, so the plate's bound
        /// moves no faint star. The catalogue here is large enough to fit the luminosity function the faint stars are drawn
        /// from, and the cap is one that cuts a draw's faint stars partway (some kept, some dropped), which is where a cap
        /// read at the bounded level would cut earlier: the default export's injections are the recorded export's to the byte.
        /// </summary>
        [Fact]
        public async Task TheFaintStarsCapIsReadAtTheRecordedLevelWhateverThePlateBounds()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var noise = await GiveThePlateNoiseAsync(bake, platesRoot, 0.8);
            await GiveTheCatalogueALuminosityFunctionAsync(platesRoot, noise);

            // A cap that bites partway: the first of a falling series at which some draw keeps faint stars and drops others.
            DatasetDegradationExporter.Options? found = null;
            var tried = new System.Text.StringBuilder();
            foreach (var cap in new[] { 0.1, 0.05, 0.02, 0.01, 0.005, 0.002, 0.001 })
            {
                var candidate = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, FormattableString.Invariant($"faint-recorded-{cap}")),
                    Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 1,
                    NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                    SyntheticBackground: true, FaintStarFloor: 3.0, FaintStarCap: cap, NoiseAsRecorded: true);
                (await DatasetDegradationExporter.RunAsync(candidate, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                var drawn = ReadInjectionRows(candidate.OutDir);
                tried.Append(CultureInfo.InvariantCulture, $" cap {cap}: kept {string.Join("/", drawn.Select(static i => i.Stars.Count(static st => st.Faint)))}, dropped {string.Join("/", drawn.Select(static i => i.FaintCapped))};");
                if (drawn.Any(static i => i.FaintCapped > 0 && i.Stars.Any(static st => st.Faint)))
                {
                    found = candidate;
                    break;
                }
            }
            var plain = found.ShouldNotBeNull($"no cap of the series cut a draw's faint stars partway:{tried}");
            var bounded = plain with { OutDir = Path.Combine(_root, "faint-from-plate"), NoiseAsRecorded = false };
            (await DatasetDegradationExporter.RunAsync(bounded, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            ReadDegradationRows(bounded.OutDir).Any(static r => r.PlateNoiseRatio is { } ratio && ratio.Any(static x => x < 1.0))
                .ShouldBeTrue("premise: the plate's bound lowered a channel's level, so a cap read at it would differ");
            File.ReadAllText(Path.Combine(bounded.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldBe(File.ReadAllText(Path.Combine(plain.OutDir, DatasetDegradationExporter.InjectionManifestFileName)),
                    "the cap is the scene's: the faint stars kept and dropped are the recorded export's");
        }

        /// <summary>The fixture's plate is a noise-free ramp, which no master less its stars is and which the bound does not
        /// believe (<c>StretchedNoise.MinPlateNoiseRatio</c>). This gives it noise at <paramref name="share"/> of what the
        /// master's record says, read off one export at the recorded level. Returned: that recorded noise per channel at
        /// the master's depth, in the plate's own units (the catalogue's amplitudes are in them).</summary>
        private async Task<double[]> GiveThePlateNoiseAsync(string bake, string platesRoot, double share)
        {
            var probe = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars-probe"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 1,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true);
            (await DatasetDegradationExporter.RunAsync(probe, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var probed = ReadDegradationRows(probe.OutDir)[0];
            var recordedSigma = probed.OneSubSigmaPerChannel.ShouldNotBeNull().Select(s => s * probed.MasterDepth).ToArray();
            RetainedMasterStore.TryRead(bake, SessionId, out var fixtureMaster, logger: null).ShouldBeTrue();
            var divisor = fixtureMaster.ModelInputDivisor;
            fixtureMaster.Release();
            var noiseRng = new Random(7);
            var noisyPlanes = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                var p = new float[H, W];
                for (var y = 0; y < H; y++)
                {
                    for (var x = 0; x < W; x++)
                    {
                        var gauss = Math.Sqrt(-2.0 * Math.Log(1.0 - noiseRng.NextDouble())) * Math.Cos(2.0 * Math.PI * noiseRng.NextDouble());
                        p[y, x] = (float)(900.0 + (c * 120.0) + (140.0 * x / (W - 1)) + (60.0 * y / (H - 1)) + (share * recordedSigma[c] * divisor * gauss));
                    }
                }
                noisyPlanes[c] = p;
            }
            var noisyPlate = new Image(noisyPlanes, BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
            noisyPlate.WriteToFitsFile(Path.Combine(platesRoot, "plates", DatasetTileExporter.Sanitize(SessionId) + "_plate.fits"));
            noisyPlate.Release();
            return [.. recordedSigma.Select(sigma => sigma * divisor)];
        }

        /// <summary>#2218: adds to the fixture's catalogue what the faint stars need. Eighty subtracted stars on a power law
        /// of slope 1 from 10 to 300 sigma, so the luminosity function can be fitted (<c>LuminosityFunction.MinFitStars</c>;
        /// the fixture's own thirteen all read 20), and fifteen from 6 to 10 sigma, the stars a faint star takes its colour
        /// from. Each star's peak is its significance times <paramref name="noise"/>, the master's own, so a faint star
        /// drawn at 3 sigma stands 3 sigma high and its light counts under the cap (a star of 5 sigma or more does not).
        /// The fixture's amplitudes are hundreds of sigma at 20 "sigma", which is why its faint stars never reached a cap.</summary>
        private static async Task GiveTheCatalogueALuminosityFunctionAsync(string platesRoot, double[] noise)
        {
            var path = StarlessCatalogue.PathFor(Path.Combine(platesRoot, "plates"), DatasetTileExporter.Sanitize(SessionId));
            var stars = (await StarlessCatalogue.ReadAsync(path, TestContext.Current.CancellationToken)).ToBuilder();
            var rng = new Random(22);
            for (var k = 0; k < 95; k++)
            {
                var u = rng.NextDouble();
                var significance = k < 80
                    ? LuminosityFunction.FitLowSigma / (1.0 - (u * (1.0 - (LuminosityFunction.FitLowSigma / LuminosityFunction.FitHighSigma))))
                    : 6.0 + (3.99 * u);
                var x = Math.Round(10 + (rng.NextDouble() * (W - 20)), 2);
                var y = Math.Round(10 + (rng.NextDouble() * (H - 20)), 2);
                var amplitudes = noise.Select(sigma => (float)(significance * sigma)).ToImmutableArray();
                stars.Add(new FittedStar((float)x, (float)y, (float)significance, amplitudes.Max(), 1f, 1000f, 5f, StarFitOutcome.Subtracted, false, false,
                    float.NaN, float.NaN, false, float.NaN, StarFitModel.Moffat, amplitudes));
            }
            await StarlessCatalogue.WriteAsync(path, stars.ToImmutable(), TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// #1870: <c>OuterHaloPath</c> draws a per-rig outer halo under every injected star. Off, no row says anything of it and
        /// a second run is byte-identical; on, the stars keep their places and brightness, each row records its rig's term, and
        /// the tiles change; a profile file without the master's rig draws nothing, says so, and leaves every tile as off.
        /// </summary>
        [Fact]
        public async Task AnOuterHaloIsDrawnPerRigRecordedPerStarAndOffChangesNothing()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            string Profile(string rig)
            {
                static double Core(int r) => Math.Pow(1.0 + (r * r / 9.0), -3.0);
                static string Median(Func<int, double> f) => string.Join(",", Enumerable.Range(0, 41).Select(r => f(r).ToString("R", CultureInfo.InvariantCulture)));
                var real = Median(static r => Core(r) + (4e-3 * Math.Pow(1.0 + (r * r / 36.0), -1.2)));
                var drawn = Median(Core);
                return $"{{\"schema\":1,\"rigs\":{{\"{rig}\":{{\"real\":{{\"core1\":{{\"stars\":50,\"channels\":{{\"L\":{{\"linear\":{{\"median\":[{real}]}}}}}}}}}}"
                    + $",\"synth11\":{{\"core1\":{{\"stars\":50,\"channels\":{{\"L\":{{\"linear\":{{\"median\":[{drawn}]}}}}}}}}}}}}}}}}";
            }
            var present = Path.Combine(_root, "halo-present.json");
            var absent = Path.Combine(_root, "halo-absent.json");
            await File.WriteAllTextAsync(present, Profile("TestCam"), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(absent, Profile("OtherCam"), TestContext.Current.CancellationToken);

            var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "halo-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0);
            var again = off with { OutDir = Path.Combine(_root, "halo-off-again") };
            var on = off with { OutDir = Path.Combine(_root, "halo-on"), OuterHaloPath = present };
            var missing = off with { OutDir = Path.Combine(_root, "halo-missing"), OuterHaloPath = absent };
            foreach (var o in new[] { off, again, on, missing })
            {
                (await DatasetDegradationExporter.RunAsync(o, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }
            string Manifest(DatasetDegradationExporter.Options o)
                => File.ReadAllText(Path.Combine(o.OutDir, DatasetDegradationExporter.InjectionManifestFileName));
            string[] TileFiles(DatasetDegradationExporter.Options o)
                => [.. Directory.GetFiles(Path.Combine(o.OutDir, "tiles"), "*", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(o.OutDir, f)).Order(StringComparer.Ordinal)];
            var files = TileFiles(off);
            files.Length.ShouldBeGreaterThan(4);

            Manifest(off).ShouldNotContain("OuterHalo", Case.Sensitive, "off, no row says anything of a halo");
            Manifest(again).ShouldBe(Manifest(off));
            foreach (var file in files)
            {
                File.ReadAllBytes(Path.Combine(again.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(off.OutDir, file)), file);
                File.ReadAllBytes(Path.Combine(missing.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(off.OutDir, file)), $"a rig the file lacks draws none: {file}");
            }
            Manifest(missing).ShouldBe(Manifest(off));

            var before = ReadInjectionRows(off.OutDir);
            var after = ReadInjectionRows(on.OutDir);
            after.Length.ShouldBe(before.Length);
            after.SelectMany(static i => i.Stars).ShouldNotBeEmpty();
            foreach (var (b, a) in before.Zip(after))
            {
                a.Stars.Length.ShouldBe(b.Stars.Length);
                for (var i = 0; i < a.Stars.Length; i++)
                {
                    (a.Stars[i].X, a.Stars[i].Y).ShouldBe((b.Stars[i].X, b.Stars[i].Y), "the stars keep their places");
                    a.Stars[i].Amplitude.ShouldBe(b.Stars[i].Amplitude, "and their brightness");
                    var halo = a.Stars[i].OuterHalo.ShouldNotBeNull();
                    halo.Length.ShouldBe(3);
                    halo.ShouldAllBe(static h => h.Rig == "TestCam" && h.Fraction > 0 && h.AlphaPx > 0 && h.Beta > 0);
                    b.Stars[i].OuterHalo.ShouldBeNull();
                }
            }
            files.Any(f => !File.ReadAllBytes(Path.Combine(on.OutDir, f)).SequenceEqual(File.ReadAllBytes(Path.Combine(off.OutDir, f))))
                .ShouldBeTrue("the halo changes at least one tile");
        }

        private DatasetDegradationExporter.Options SpikeOpticsOptions(string bake, string platesRoot, string name) => new(bake, Path.Combine(_root, name),
            Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 3,
            NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
            SyntheticBackground: true, NoiseAsRecorded: true, GiantStars: new GiantStarDraw(1.0));

        private static string[] ExportFiles(DatasetDegradationExporter.Options o)
            => [.. Directory.GetFiles(o.OutDir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(o.OutDir, f)).Order(StringComparer.Ordinal)];

        /// <summary>
        /// #2739: a refractor's session draws no spikes by its optics, so the option on a refractor (TELESCOP SH61 EDPH) is an
        /// export byte for byte the one without it in every file (tiles, sigma tiles and the three manifests), and so is an
        /// option-free export on any telescope (the option off is what it was).
        /// </summary>
        [Fact]
        public async Task SpikesByOpticsOnARefractorIsTheExportWithoutIt()
        {
            var bake = BuildBakeWithHalves(telescope: "SH61 EDPH");
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var plain = SpikeOpticsOptions(bake, platesRoot, "optics-plain");
            var byOptics = plain with { OutDir = Path.Combine(_root, "optics-refractor"), SpikesByOptics = true };
            var overridden = byOptics with { OutDir = Path.Combine(_root, "optics-none"), SpikeOpticsOverrides = [new SpikeOpticsOverride("TestCam", SpikeOptics.None, null)] };
            var log = new RecordingLogger();
            (await DatasetDegradationExporter.RunAsync(plain, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(byOptics, log, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(overridden, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var files = ExportFiles(plain);
            files.Length.ShouldBeGreaterThan(4);
            foreach (var o in new[] { byOptics, overridden })
            {
                ExportFiles(o).ShouldBe(files);
                foreach (var file in files)
                {
                    // The rows' own TopPx (a saturated star's top, #2739) is the one thing an optics export adds, even where it draws no spikes.
                    var actual = File.ReadAllBytes(Path.Combine(o.OutDir, file));
                    if (file.EndsWith(DatasetDegradationExporter.InjectionManifestFileName, StringComparison.Ordinal))
                    {
                        actual = System.Text.Encoding.UTF8.GetBytes(System.Text.RegularExpressions.Regex.Replace(System.Text.Encoding.UTF8.GetString(actual), "\"TopPx\":[^,}]*,?", ""));
                        actual = System.Text.Encoding.UTF8.GetBytes(System.Text.RegularExpressions.Regex.Replace(System.Text.Encoding.UTF8.GetString(actual), ",\\}", "}"));
                    }
                    actual.ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(plain.OutDir, file)), file);
                }
            }
            ReadInjectionRows(byOptics.OutDir).SelectMany(static i => i.Stars).ShouldAllBe(static s => s.Spikes == null);
            log.Messages.ShouldContain(static m => m.Contains("draw no spikes", StringComparison.Ordinal) && m.Contains("SH61 EDPH", StringComparison.Ordinal));
        }

        /// <summary>
        /// #2739: a reflector's session (TELESCOP SWQ8, the owner's Newtonian) draws four-vane spikes at ONE angle in every draw of
        /// every cell, in [0, 90) degrees where none is given, on giants and saturated stars alone; the option's angle is the
        /// session's where its stars show none, and the log says the kind, where it came from and where the angle did.
        /// </summary>
        [Fact]
        public async Task AReflectorsSpikesAreFourVaneAtOneAngleForTheWholeSession()
        {
            var bake = BuildBakeWithHalves(telescope: "SWQ8");
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var drawnAngle = SpikeOpticsOptions(bake, platesRoot, "optics-reflector") with { SpikesByOptics = true, SpikeShare = (1.0, 1.0) };
            var givenAngle = drawnAngle with { OutDir = Path.Combine(_root, "optics-reflector-given"), SpikeOpticsOverrides = [new SpikeOpticsOverride("TestCam", SpikeOptics.Reflector, 30.0)] };
            var log = new RecordingLogger();
            (await DatasetDegradationExporter.RunAsync(drawnAngle, log, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var givenLog = new RecordingLogger();
            (await DatasetDegradationExporter.RunAsync(givenAngle, givenLog, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var drawn = ReadInjectionRows(drawnAngle.OutDir).SelectMany(static i => i.Stars).Where(static s => s.Spikes is not null).Select(static s => s.Spikes!).ToArray();
            drawn.ShouldNotBeEmpty("a share of 1 gives every giant spikes");
            drawn.ShouldAllBe(static s => s.Lines == StarSpikeDraw.Lines);
            drawn.Select(static s => s.AngleDeg).Distinct().Count().ShouldBe(1, "one angle for every draw of every cell");
            drawn[0].AngleDeg.ShouldBeInRange(0.0, 90.0);
            log.Messages.ShouldContain(static m => m.Contains("optics from TELESCOP 'SWQ8'", StringComparison.Ordinal) && m.Contains("drawn once for the session", StringComparison.Ordinal));

            var given = ReadInjectionRows(givenAngle.OutDir).SelectMany(static i => i.Stars).Where(static s => s.Spikes is not null).Select(static s => s.Spikes!).ToArray();
            given.ShouldNotBeEmpty();
            given.ShouldAllBe(static s => s.Lines == StarSpikeDraw.Lines && Math.Abs(s.AngleDeg - 30.0) < 1e-9);
            givenLog.Messages.ShouldContain(static m => m.Contains("given by the option", StringComparison.Ordinal));
        }

        /// <summary>
        /// #2739: a camera lens (no TELESCOP) draws iris rays, never the four-vane spikes: the Samyang's nine blades, 18 rays (nine
        /// lines) where its stars read no iris fold, at one angle.
        /// </summary>
        [Fact]
        public async Task ALensDrawsIrisRaysAndNeverFourVaneSpikes()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = SpikeOpticsOptions(bake, platesRoot, "optics-lens") with { SpikesByOptics = true, SpikeShare = (1.0, 1.0) };
            var log = new RecordingLogger();
            (await DatasetDegradationExporter.RunAsync(options, log, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var spikes = ReadInjectionRows(options.OutDir).SelectMany(static i => i.Stars).Where(static s => s.Spikes is not null).Select(static s => s.Spikes!).ToArray();
            spikes.ShouldNotBeEmpty();
            spikes.ShouldAllBe(static s => s.Lines == SpikesByOptics.LinesForBlades(SpikesByOptics.DefaultBlades) && s.Lines != StarSpikeDraw.Lines);
            spikes.Select(static s => s.AngleDeg).Distinct().Count().ShouldBe(1);
            log.Messages.ShouldContain(static m => m.Contains("iris rays", StringComparison.Ordinal));
        }

        /// <summary>
        /// #1241: with <c>SpikesAsMeasured</c> an eight-blade lens draws eight rays on every saturated star wide enough, where the
        /// default draws its share and a lens's nine blades; it takes no share, and needs the optics.
        /// </summary>
        [Fact]
        public async Task SpikesAsMeasuredDrawTheLenssBladesOnEveryWideStar()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = SpikeOpticsOptions(bake, platesRoot, "optics-measured") with
            {
                SpikesByOptics = true, SpikesAsMeasured = true, SpikeOpticsOverrides = [new SpikeOpticsOverride("TestCam", SpikeOptics.Lens, 12.0) { Blades = 8 }],
            };
            var log = new RecordingLogger();
            (await DatasetDegradationExporter.RunAsync(options, log, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var everyStar = options with { OutDir = Path.Combine(_root, "optics-every"), SpikesAsMeasured = false, SpikeShare = (1.0, 1.0) };
            (await DatasetDegradationExporter.RunAsync(everyStar, cancellationToken: TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            DatasetDegradationExporter.SpikesRow[] Spikes(string outDir) => [.. ReadInjectionRows(outDir).SelectMany(static i => i.Stars).Where(static s => s.Spikes is not null).Select(static s => s.Spikes!)];
            var spikes = Spikes(options.OutDir);
            spikes.ShouldNotBeEmpty();
            spikes.ShouldAllBe(static s => s.Lines == 4 && Math.Abs(s.AngleDeg - 12.0) < 1e-9);
            spikes.Length.ShouldBe(Spikes(everyStar.OutDir).Length, "every star that can carry them does");
            spikes.ShouldAllBe(static s => s.FanDeg >= 15.0 && s.FanDeg <= 24.0, "a wide lens's rays are fans");
            // The 8-ray row's fall (1.9 to 3.0) reaches the exporter; the default's runs 0.8 to 2.0.
            spikes.ShouldAllBe(static s => s.Gamma >= 1.9 && s.Gamma <= 3.0, "the lens's measured fall-off");
            ShouldCarryLight(options.OutDir, 0.002, 0.02);
            Spikes(everyStar.OutDir).ShouldAllBe(static s => s.FanDeg == null);
            log.Messages.ShouldContain(static m => m.Contains("8 blades", StringComparison.Ordinal));

            // With no override the master's own cards decide: one that names no telescope and states no focal length draws none (#2761), though
            // the default calls it a lens.
            var byCards = options with { OutDir = Path.Combine(_root, "optics-cards"), SpikeOpticsOverrides = default };
            (await DatasetDegradationExporter.RunAsync(byCards, cancellationToken: TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            Spikes(byCards.OutDir).ShouldBeEmpty();

            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(options with { SpikeShare = (0.1, 0.2) }, cancellationToken: TestContext.Current.CancellationToken));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { SpikesByOptics = false, SpikeOpticsOverrides = default }, cancellationToken: TestContext.Current.CancellationToken));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { SpikeOpticsOverrides = [new SpikeOpticsOverride("TestCam", SpikeOptics.Lens, 12.0) { Blades = 6 }] }, cancellationToken: TestContext.Current.CancellationToken));
        }

        /// <summary>#1241: the Samyang 135, named on its master, draws its nine blades' eighteen fans.</summary>
        [Fact]
        public async Task SpikesAsMeasuredReadTheLensOffTheMastersCard()
        {
            var bake = BuildBakeWithHalves(telescope: "Samyang 135 f/2 ED");
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = SpikeOpticsOptions(bake, platesRoot, "optics-samyang") with { SpikesByOptics = true, SpikesAsMeasured = true };
            (await DatasetDegradationExporter.RunAsync(options, cancellationToken: TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var spikes = ReadInjectionRows(options.OutDir).SelectMany(static i => i.Stars).Where(static s => s.Spikes is not null).Select(static s => s.Spikes!).ToArray();
            spikes.ShouldNotBeEmpty();
            spikes.ShouldAllBe(static s => s.Lines == 9 && s.FanDeg >= 6.5 && s.FanDeg <= 10.0);
            ShouldCarryLight(options.OutDir, 0.0005, 0.015);
        }

        // A ray's light three top radii out, over the clip of the channel that sets it: the brightest clipped one, a giant's the one furthest
        // over its clip. A giant's share is of the clip less the sky under it, which the row does not hold, so it may read lower.
        // The 0.999 lower bound for a non-giant holds only while the ray's taper three top radii out is 0.25 or more: StarSpikeDraw.For
        // divides by max(taper, MinTaperToSolve), and under that the light is the share times the taper over 0.25. The scenes here have
        // small tops; a fixture with a wider top needs a lower bound, or it fails with a bare range error.
        private static void ShouldCarryLight(string outDir, double faintest, double brightest)
        {
            var read = 0;
            foreach (var star in ReadInjectionRows(outDir).SelectMany(static i => i.Stars))
            {
                if (star is not { Saturated: true, Spikes: { } row, ClipLevel: { } clips })
                {
                    continue;
                }
                var brightestClipped = Enumerable.Range(0, clips.Length).Where(c => double.IsFinite(clips[c]) && clips[c] > 0.0).MaxBy(c => star.Giant ? star.Amplitude[c] / clips[c] : star.Amplitude[c]);
                var ray = new DiffractionSpikes(row.AngleDeg * Math.PI / 180.0, row.Lines, row.Fraction, row.AlphaPx, row.Gamma, row.WidthPx, row.TaperPx ?? 0.0);
                var light = ray.AlongAt(3.0 * row.AlphaPx) / Math.Min(1.0, clips[brightestClipped] / star.Amplitude[brightestClipped]);
                light.ShouldBeInRange(faintest * (star.Giant ? 0.5 : 0.999), brightest * 1.001);
                read++;
            }
            read.ShouldBeGreaterThan(0);
        }

        /// <summary>
        /// #2192: <c>BrightMeasured</c> on a scene that carries it: thirty round, isolated, unsaturated stars in every channel.
        /// Off (explicit or default) the export is byte-identical in every file, injections.jsonl included, and no row says
        /// Measured. On, the rows of the measured stars say Measured, a tile moves, and the session log counts the measured stars.
        /// </summary>
        [Fact]
        public async Task BrightMeasuredOffChangesNothingAndOnWritesMeasuredRowsAndMovesTiles()
        {
            var grid = BrightGrid();
            var bake = BuildBakeWithHalves(sharedStars: grid);
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake, sharedStars: grid);
            var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "bright-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 0.0);
            var explicitOff = off with { OutDir = Path.Combine(_root, "bright-off-explicit"), BrightMeasured = false };
            var on = off with { OutDir = Path.Combine(_root, "bright-on"), BrightMeasured = true };
            var log = new RecordingLogger();
            foreach (var o in new[] { off, explicitOff })
            {
                (await DatasetDegradationExporter.RunAsync(o, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }
            (await DatasetDegradationExporter.RunAsync(on, log, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            string[] Files(DatasetDegradationExporter.Options o)
                => [.. Directory.GetFiles(o.OutDir, "*", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(o.OutDir, f)).Order(StringComparer.Ordinal)];
            var files = Files(off);
            files.Length.ShouldBeGreaterThan(4);
            Files(explicitOff).ShouldBe(files);
            foreach (var file in files)
            {
                File.ReadAllBytes(Path.Combine(explicitOff.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(off.OutDir, file)), file);
            }
            File.ReadAllText(Path.Combine(off.OutDir, DatasetDegradationExporter.InjectionManifestFileName)).ShouldNotContain("\"Measured\"", Case.Sensitive);

            log.Messages.ShouldNotContain(static m => m.Contains("drawn as without --bright-measured", StringComparison.Ordinal),
                "the scene carries enough measurable stars, so the session must not fall back");
            log.Messages.ShouldContain(static m => m.Contains("bright stars as the master shows them", StringComparison.Ordinal)
                && System.Text.RegularExpressions.Regex.IsMatch(m, @", [1-9]\d* measured,"));
            var stars = ReadInjectionRows(on.OutDir).SelectMany(static i => i.Stars).ToArray();
            stars.ShouldNotBeEmpty();
            stars.Count(static s => s.Measured).ShouldBeGreaterThan(0, "the rows of measured stars say so");
            files.Where(static f => f.StartsWith("tiles", StringComparison.Ordinal))
                .Any(f => !File.ReadAllBytes(Path.Combine(on.OutDir, f)).SequenceEqual(File.ReadAllBytes(Path.Combine(off.OutDir, f))))
                .ShouldBeTrue("measured stars change at least one tile");
        }

        /// <summary>
        /// #1241: <c>SaturatedByLevel</c> on a session whose catalogue flags nine stars saturated, six of them the scene's bright ones
        /// and three places where the master holds no star at all. On, the log counts the three, and no drawn saturated star carries a
        /// clip level as low as theirs. With only the six true ones flagged, on and off are byte-identical in every file: the option
        /// moves nothing but a falsely flagged star.
        /// </summary>
        [Fact]
        public async Task SaturatedByLevelMovesOnlyFalselyFlaggedStarsAndDrawsNoneAsSaturated()
        {
            var grid = BrightGrid();
            var bake = BuildBakeWithHalves(sharedStars: grid);
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake, sharedStars: grid);
            var cataloguePath = StarlessCatalogue.PathFor(Path.Combine(platesRoot, "plates"), DatasetTileExporter.Sanitize(SessionId));
            var rows = (await StarlessCatalogue.ReadAsync(cataloguePath, TestContext.Current.CancellationToken)).ToBuilder();
            for (var k = 0; k < 6; k++)
            {
                // A wing fit past the core, so each is a clipped star to the pool.
                rows[k] = rows[k] with { Saturated = true, ChannelAmplitudes = [4 * SharedStarAmplitude, 4 * SharedStarAmplitude, 4 * SharedStarAmplitude] };
            }
            await StarlessCatalogue.WriteAsync(cataloguePath, rows.ToImmutable(), TestContext.Current.CancellationToken);

            var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "level-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 4, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0);
            var allTrue = (Off: off with { OutDir = Path.Combine(_root, "level-true-off") }, On: off with { OutDir = Path.Combine(_root, "level-true-on"), SaturatedByLevel = true });
            foreach (var o in new[] { allTrue.Off, allTrue.On })
            {
                (await DatasetDegradationExporter.RunAsync(o, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }
            var files = Directory.GetFiles(allTrue.Off.OutDir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(allTrue.Off.OutDir, f)).ToArray();
            files.Length.ShouldBeGreaterThan(4);
            foreach (var file in files)
            {
                File.ReadAllBytes(Path.Combine(allTrue.On.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(allTrue.Off.OutDir, file)), file);
            }

            for (var k = 0; k < 3; k++)
            {
                rows.Add(rows[0] with { X = grid[k].X + 27f, Y = grid[k].Y + 25f });
            }
            await StarlessCatalogue.WriteAsync(cataloguePath, rows.ToImmutable(), TestContext.Current.CancellationToken);
            var on = off with { OutDir = Path.Combine(_root, "level-on"), SaturatedByLevel = true };
            var log = new RecordingLogger();
            (await DatasetDegradationExporter.RunAsync(off, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(on, log, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            log.Messages.ShouldContain(static m => m.Contains("3 of 9 stars flagged saturated never reach", StringComparison.Ordinal));
            double[] Clips(DatasetDegradationExporter.Options o)
                => [.. ReadInjectionRows(o.OutDir).SelectMany(static i => i.Stars).Where(static s => s.Saturated).Select(static s => s.ClipLevel.ShouldNotBeNull().Where(double.IsFinite).Max())];
            var (before, after) = (Clips(off), Clips(on));
            after.ShouldNotBeEmpty();
            before.Min().ShouldBeLessThan(0.5 * before.Max(), "without the option a place with no star is drawn as a burnt-out one");
            after.Min().ShouldBeGreaterThan(0.5 * before.Max());
        }

        /// <summary>#1241: a catalogue of 60 well measured stars in one colour (red to green to blue 2 : 4 : 1) and 120 faint ones fitted
        /// to another. With <c>ColoursFromBright</c> every star drawn has the first colour; without it some have the second. Beside the
        /// lobes, which are second-pass stars drawn as part of their bright one, it is refused.</summary>
        [Fact]
        public async Task WithColoursFromBrightEveryDrawnStarHasAWellMeasuredStarsColour()
        {
            var grid = BrightGrid();
            var bake = BuildBakeWithHalves(sharedStars: grid);
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake, sharedStars: grid);
            var cataloguePath = StarlessCatalogue.PathFor(Path.Combine(platesRoot, "plates"), DatasetTileExporter.Sanitize(SessionId));
            var star = (await StarlessCatalogue.ReadAsync(cataloguePath, TestContext.Current.CancellationToken)).First(static s => !s.Saturated);
            const float a = SharedStarAmplitude;
            await StarlessCatalogue.WriteAsync(cataloguePath,
            [
                .. Enumerable.Repeat(star with { Significance = 40f, ChannelAmplitudes = [0.2f * a, 0.4f * a, 0.1f * a] }, 60),
                .. Enumerable.Repeat(star with { Significance = 7f, ChannelAmplitudes = [0.03f * a, 0.001f * a, 0.03f * a] }, 120),
            ], TestContext.Current.CancellationToken);

            var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "colours-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 4, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot);
            var on = off with { OutDir = Path.Combine(_root, "colours-on"), ColoursFromBright = true };
            foreach (var o in new[] { off, on })
            {
                (await DatasetDegradationExporter.RunAsync(o, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }
            double[] RedToGreen(DatasetDegradationExporter.Options o)
                => [.. ReadInjectionRows(o.OutDir).SelectMany(static i => i.Stars).Where(static s => !s.Saturated).Select(static s => s.Amplitude[0] / s.Amplitude[1])];
            RedToGreen(off).ShouldContain(static v => v > 10.0, "the scene draws the faint stars' own colour");
            RedToGreen(on).ShouldNotBeEmpty();
            RedToGreen(on).ShouldAllBe(static v => Math.Abs(v - 0.5) < 1e-3);

            (await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                on with { StarLobes = true }, logger: null, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("lobe");
        }

        /// <summary>#1241: with <c>GrainFromSensor</c> a demosaiced colour master's draws take other noise over the same stars and say so in
        /// their rows, a flip side's by its night's ledger entry; a drizzled one's export, and one baked since VNG's floor was fixed (#2785),
        /// is the one without it to the byte; and it is refused beside a measured correlation.</summary>
        [Fact]
        public async Task TheSensorsGrainIsDrawnOnlyForAMasterOfTheDemosaicItCopies()
        {
            // A night's flip side is exported under an id of its own, and the bake writes the ledger's entry for the night alone.
            const string side = SessionId + "|" + ImagingSession.FlipSideKey + "=a";
            foreach (var (name, sessionId, drizzled, recipe) in new[]
            {
                ("grain-demosaiced", SessionId, false, DatasetSessionLedger.VngFloorOnFrameScaleRecipe - 1),
                ("grain-demosaiced-side", side, false, DatasetSessionLedger.VngFloorOnFrameScaleRecipe - 1),
                ("grain-drizzled", SessionId, true, DatasetSessionLedger.VngFloorOnFrameScaleRecipe - 1),
                ("grain-since-the-floor", SessionId, false, DatasetSessionLedger.VngFloorOnFrameScaleRecipe),
            })
            {
                var bake = drizzled ? BuildBakeWithHalves(strategy: IntegrationStrategyKind.BayerDrizzle, name: name, sessionId: sessionId)
                    : BuildBakeWithHalves(name: name, sessionId: sessionId);
                var stats = Path.Combine(bake, "stats");
                Directory.CreateDirectory(stats);
                await DatasetSessionLedger.AppendAsync(Path.Combine(stats, DatasetSessionLedger.FileName),
                    new DatasetSessionLedger.SessionLedgerEntry(SessionId, "test", recipe, DateTimeOffset.UnixEpoch, 1, "tiles"), TestContext.Current.CancellationToken);
                var drawn = name.StartsWith("grain-demosaiced", StringComparison.Ordinal);
                var (platesRoot, _) = await BuildPlatesStoreAsync(bake, sessionId: sessionId);
                var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, name + "-off"),
                    Mode: DatasetDegradationExporter.DegradationMode.Stars, Shape: DatasetDegradationExporter.NoiseShape.Warped, WarpResampleSigma: 0.5,
                    Draws: 2, CellsPerSession: 0, Seed: 5, NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot);
                var on = off with { OutDir = Path.Combine(_root, name + "-on"), GrainFromSensor = true };
                foreach (var o in new[] { off, on })
                {
                    (await DatasetDegradationExporter.RunAsync(o, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                }

                var (before, after) = (ReadDegradationRows(off.OutDir), ReadDegradationRows(on.OutDir));
                after.ShouldNotBeEmpty(name);
                after.Length.ShouldBe(before.Length);
                after.ShouldAllBe(r => r.SessionId == sessionId, name);
                after.ShouldAllBe(r => drawn ? r.Shape == "Sensor" && r.WarpSigma == null : r.Shape == "Warped" && r.WarpSigma == 0.5, name);
                File.ReadAllText(Path.Combine(on.OutDir, "injections.jsonl")).ShouldBe(File.ReadAllText(Path.Combine(off.OutDir, "injections.jsonl")), "the stars are the same ones");
                var same = after.Count(r => File.ReadAllBytes(Path.Combine(on.OutDir, r.Tile)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(off.OutDir, r.Tile))));
                same.ShouldBe(drawn ? 0 : after.Length, name);

                if (drawn)
                {
                    (await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                        on with { ChannelNoiseStructure = true }, logger: null, TestContext.Current.CancellationToken)))
                        .Message.ShouldContain("GrainFromSensor");
                }
            }
        }

        /// <summary>#1241: a held cell's stars carry a photo's betas (the fixture's one master, 2.8 in every channel) and not the
        /// range's; a photo the bake holds out gives none, and with no photo left, or a spread beside it, the export refuses.</summary>
        [Fact]
        public async Task AHeldCellsBetasComeFromThePhotosTheBakeDoesNotHoldOut()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "photo-betas"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot,
                StarBetaDraw: new StarBetaDraw(1.0, 1.3, 2.0), StarBetaFromPhotos: true);
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var stars = ReadInjectionRows(options.OutDir).SelectMany(static r => r.Stars).ToArray();
            stars.ShouldNotBeEmpty();
            stars.SelectMany(static s => s.Beta).ShouldAllBe(static b => Math.Abs(b - FieldBeta) < 1e-9);

            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { StarBetaDraw = new StarBetaDraw(1.0, 1.3, 2.0, channelSpread: 3.0) }, logger: null, TestContext.Current.CancellationToken));

            // Held out under the id it had before its masters carried a FILTER card, which still names it.
            await File.WriteAllTextAsync(Path.Combine(bake, DatasetSplitWriter.TestSessionsFileName), DatasetSplitWriter.WithoutFilter(SessionId) + "\t# FORCED\n", TestContext.Current.CancellationToken);
            (await Should.ThrowAsync<InvalidOperationException>(async () => await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("held-out");
        }

        /// <summary>#1241: the plate holds its builder's repairs at every subtracted site, so stars are placed anywhere on a synthetic
        /// background only, and there the rows say so.</summary>
        [Fact]
        public async Task StarsPlacedAnywhereNeedASyntheticBackground()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "anywhere"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, Placement: InjectionPlacement.Anywhere);
            (await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("synthetic background");

            (await DatasetDegradationExporter.RunAsync(options with { SyntheticBackground = true }, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var rows = ReadInjectionRows(options.OutDir);
            rows.ShouldNotBeEmpty();
            rows.ShouldAllBe(static r => r.Placement == nameof(InjectionPlacement.Anywhere));
        }

        /// <summary>
        /// #2288 end to end: the repaired plate runs through <c>RunAsync</c> (repair, background from the plate, release of the
        /// repaired copy), its options are refused where they mean nothing, and a listed cell survives a <c>RepairedMaxFill</c> that
        /// would leave it out of the sample.
        /// </summary>
        [Fact]
        public async Task ARepairedPlateRunsEndToEndAndAListedCellSurvivesItsMaxFill()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "repaired"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot,
                SyntheticBackground: true, RepairedPlate: true);

            // The option validation: a max fill needs the repaired plate and lies in (0, 1]; the repaired plate has no knots of its own.
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { RepairedPlate = false, RepairedMaxFill = 0.5, OutDir = Path.Combine(_root, "repaired-a") }, logger: null, TestContext.Current.CancellationToken));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { RepairedMaxFill = 0.0, OutDir = Path.Combine(_root, "repaired-b") }, logger: null, TestContext.Current.CancellationToken));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { RepairedMaxFill = 1.5, OutDir = Path.Combine(_root, "repaired-c") }, logger: null, TestContext.Current.CancellationToken));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { NebulaKnots = true, OutDir = Path.Combine(_root, "repaired-d") }, logger: null, TestContext.Current.CancellationToken));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { SyntheticBackground = false, OutDir = Path.Combine(_root, "repaired-e") }, logger: null, TestContext.Current.CancellationToken));

            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            ReadInjectionRows(options.OutDir).ShouldNotBeEmpty();

            // A share no cell can stay under leaves every cell out of the sample, and the listed one is still taken.
            var list = Path.Combine(_root, "repaired-cells.txt");
            var listed = (W - TileSize, H - TileSize);
            DatasetCellList.Write(list, [], [(SessionId, listed.Item1, listed.Item2)]);
            var narrowed = options with
            {
                OutDir = Path.Combine(_root, "repaired-narrowed"), CellsPerSession = 1, RepairedMaxFill = 1e-12,
                ExtraCellsPath = list, ListedCellsOnly = true,
            };
            var result = await DatasetDegradationExporter.RunAsync(narrowed, logger: null, TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(0);
            ReadDegradationRows(narrowed.OutDir).Select(static r => (r.CellX, r.CellY)).Distinct().ShouldBe([listed]);
        }

        /// <summary>
        /// The training board's review sets the drawn stars against the photo's own (#2870): with <c>PhotoTiles</c> each truth
        /// gets the stacked master beside it through the same stretch, which the board's index finds as the truth's sidecar,
        /// and nothing else an export writes changes by a byte.
        /// </summary>
        [Fact]
        public async Task PhotoTilesPutTheStackedMasterBesideEachTruthAndChangeNothingElse()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "photo-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot);
            var on = off with { OutDir = Path.Combine(_root, "photo-on"), PhotoTiles = true };
            (await DatasetDegradationExporter.RunAsync(off, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(on, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var offFiles = Directory.GetFiles(off.OutDir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(off.OutDir, f)).ToHashSet();
            var onFiles = Directory.GetFiles(on.OutDir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(on.OutDir, f)).ToHashSet();
            offFiles.ShouldNotContain(static f => f.EndsWith(DatasetDegradationExporter.PhotoTileExtension, StringComparison.Ordinal));
            foreach (var rel in offFiles)
            {
                File.ReadAllBytes(Path.Combine(on.OutDir, rel)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(off.OutDir, rel)), $"the photo changes nothing else: {rel}");
            }
            var truths = offFiles.Where(static f => f.EndsWith($"_{DatasetDegradationExporter.FrameClean}{DatasetTileExporter.TileExtension}", StringComparison.Ordinal)).ToArray();
            truths.ShouldNotBeEmpty();
            onFiles.Except(offFiles).ShouldBe(truths.Select(DatasetDegradationExporter.PhotoPathFor), ignoreOrder: true, "one photo per truth and nothing more");

            // The photo is the master and the truth the plate, through ONE stretch per channel, which is monotone: wherever the master
            // stands above the plate the photo stands at least as high as the truth, and the other way round, to fp16's rounding. A
            // photo through any other stretch (its own black point, its own midtone) breaks the order somewhere.
            RetainedMasterStore.TryRead(bake, SessionId, out var master, logger: null).ShouldBeTrue();
            Image.TryReadFitsFile(Path.Combine(platesRoot, "plates", DatasetTileExporter.Sanitize(SessionId) + "_plate.fits"), out var plate).ShouldBeTrue();
            try
            {
                var compared = 0;
                var clearlyAbove = 0;
                foreach (var truth in truths)
                {
                    var relative = truth.Replace(Path.DirectorySeparatorChar, '/');
                    TileExportIndex.SidecarsOf(on.OutDir, relative).ShouldContain(new TileSidecar("photo", DatasetDegradationExporter.PhotoPathFor(relative)));
                    var name = Path.GetFileName(relative);
                    var origin = name.Split('_');
                    var x0 = int.Parse(origin[0].AsSpan(1), CultureInfo.InvariantCulture);
                    var y0 = int.Parse(origin[1].AsSpan(1), CultureInfo.InvariantCulture);
                    var truthChannels = ReadTileChannels(on.OutDir, relative);
                    var photoChannels = ReadTileChannels(on.OutDir, DatasetDegradationExporter.PhotoPathFor(relative));
                    for (var c = 0; c < 3; c++)
                    {
                        var m = master.GetChannelSpan(c);
                        var q = plate.GetChannelSpan(c);
                        for (var y = 0; y < TileSize; y++)
                        {
                            for (var x = 0; x < TileSize; x++)
                            {
                                var at = ((y0 + y) * W) + x0 + x;
                                var i = (y * TileSize) + x;
                                if (m[at] > q[at])
                                {
                                    photoChannels[c][i].ShouldBeGreaterThanOrEqualTo(truthChannels[c][i] - 1e-3f, $"{truth} channel {c} pixel {i}: master above plate");
                                    // The margin is on the photo over the truth, both in stretched [0, 1] units; the master and plate are in ADU.
                                    if (photoChannels[c][i] > truthChannels[c][i] + 0.01f)
                                    {
                                        clearlyAbove++;
                                    }
                                }
                                else if (m[at] < q[at])
                                {
                                    photoChannels[c][i].ShouldBeLessThanOrEqualTo(truthChannels[c][i] + 1e-3f, $"{truth} channel {c} pixel {i}: master below plate");
                                }
                                compared++;
                            }
                        }
                    }
                    photoChannels.SelectMany(static p => p).ShouldContain(static v => v > 0f && v < 1f, "the photo is a picture, not a clipped plane");
                }
                compared.ShouldBeGreaterThan(0);
                // Equality satisfies the order checks above, so a photo that is a copy of the truth would pass them: where the master
                // stands above the plate (its stars) the photo must stand clearly (0.01 stretched) above the truth.
                clearlyAbove.ShouldBeGreaterThan(0, "the photo is the master, stars and all, not a copy of the truth");
            }
            finally
            {
                master.Release();
                plate.Release();
            }
        }

        /// <summary>
        /// #2192: where a session's pool holds fewer than the minimum measurable stars (the default fixture's channels each
        /// carry their own stars), <c>BrightMeasured</c> says it drew as without the option and every tile is as off.
        /// </summary>
        [Fact]
        public async Task BrightMeasuredFallsBackAndSaysSoWhenTooFewStarsMeasure()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "bright-fb-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot);
            var on = off with { OutDir = Path.Combine(_root, "bright-fb-on"), BrightMeasured = true };
            var log = new RecordingLogger();
            (await DatasetDegradationExporter.RunAsync(off, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(on, log, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            log.Messages.ShouldContain(static m => m.Contains("drawn as without --bright-measured", StringComparison.Ordinal));
            ReadInjectionRows(on.OutDir).SelectMany(static i => i.Stars).ShouldAllBe(static s => !s.Measured);
            foreach (var file in Directory.GetFiles(Path.Combine(off.OutDir, "tiles"), "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(off.OutDir, file);
                File.ReadAllBytes(Path.Combine(on.OutDir, rel)).ShouldBeTheSameBytesAs(File.ReadAllBytes(file), $"fell back, so as off: {rel}");
            }
        }

        /// <summary>
        /// R14's giant looks (<see cref="GiantStarDraw.Chromatic"/>, <see cref="GiantStarDraw.Pedestal"/>): the truth, every clean tile
        /// and its plane, is byte for byte the plain giant export's, every other star keeps its row to the byte, and the giant
        /// keeps its place, brightness and clip, since the looks draw from a stream of their own; the giant's row carries a
        /// pedestal and, on a colour master, far wings of more than one exponent.
        /// </summary>
        [Fact]
        public async Task AGiantsLooksLeaveTheTruthAndTheOtherStarsAsTheyWereAndShowInItsRow()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var plain = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "looks-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                GiantStars: new GiantStarDraw(1.0, 10.0, 10.0));
            var looked = plain with { OutDir = Path.Combine(_root, "looks-on"), GiantStars = new GiantStarDraw(1.0, 10.0, 10.0) { Chromatic = true, Pedestal = true } };
            foreach (var o in new[] { plain, looked })
            {
                (await DatasetDegradationExporter.RunAsync(o, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }
            foreach (var row in ReadDegradationRows(plain.OutDir))
            {
                var clean = CleanTileOf(row);
                File.ReadAllBytes(Path.Combine(looked.OutDir, clean)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(plain.OutDir, clean)), $"the truth: {clean}");
            }
            var before = ReadInjectionRows(plain.OutDir);
            var after = ReadInjectionRows(looked.OutDir);
            after.Length.ShouldBe(before.Length);
            var channels = 0;
            foreach (var (b, a) in before.Zip(after))
            {
                var others = a.Stars.Where(static s => !s.Giant).ToArray();
                JsonSerializer.Serialize(others, ManifestJson).ShouldBe(JsonSerializer.Serialize(b.Stars.Where(static s => !s.Giant).ToArray(), ManifestJson));
                var (g0, g1) = (b.Stars.Single(static s => s.Giant), a.Stars.Single(static s => s.Giant));
                (g1.X, g1.Y).ShouldBe((g0.X, g0.Y));
                g1.Amplitude.ShouldBe(g0.Amplitude);
                g1.ClipLevel.ShouldBe(g0.ClipLevel);
                g0.Pedestal.ShouldBeNull();
                var pedestal = g1.Pedestal.ShouldNotBeNull();
                pedestal.Fraction.ShouldBeGreaterThan(0.0);
                pedestal.HalfRadiusPx.ShouldBeGreaterThanOrEqualTo(2.0 * 10.0 - 1.0);
                var halo = g1.OuterHalo.ShouldNotBeNull();
                channels = halo.Length;
                if (halo.Length == 3)
                {
                    // The top channel keeps its exponent; the others are shallower when bluer than it.
                    halo.Select(static h => h.Beta).Distinct().Count().ShouldBeGreaterThan(1);
                }
            }
            channels.ShouldBeGreaterThan(0);
        }

        /// <summary>
        /// R14's bright-star looks together on the synthetic background, with M45's nebulae in half the cells: spikes at a given
        /// angle (<c>StarSpikeAngleDeg</c>, so the fixture need not show any), each nebula lit from off its star in the wide
        /// colour, and a giant on the faintest ground. A cell that draws no nebula keeps its truth byte for byte; every star but
        /// the giant keeps its row but for its spikes, which every saturated one carries at the given angle, ending at the
        /// render's reach; and every nebula row carries its light's centre at the asked share of its scale from its star, in the
        /// wide colour.
        /// </summary>
        [Fact]
        public async Task TheBrightStarLooksLeaveACellWithoutANebulaItsTruthAndEveryOtherStarItsRow()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var plain = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "bright-looks-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 3,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true, GiantStars: new GiantStarDraw(0.5), ReflectionNebulae: 0.5);
            var looked = plain with
            {
                OutDir = Path.Combine(_root, "bright-looks-on"),
                GiantStars = new GiantStarDraw(0.5) { OnFaintestBackground = true },
                StarSpikes = true,
                StarSpikeAngleDeg = 30.0,
                ReflectionOffset = (0.5, 2.0),
                ReflectionWideColour = true,
            };
            foreach (var o in new[] { plain, looked })
            {
                (await DatasetDegradationExporter.RunAsync(o, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }

            var before = ReadInjectionRows(plain.OutDir);
            var after = ReadInjectionRows(looked.OutDir);
            after.Length.ShouldBe(before.Length);
            var (plainCells, nebulae, spiked) = (0, 0, 0);
            foreach (var (b, a) in before.Zip(after))
            {
                a.Tile.ShouldBe(b.Tile);
                JsonSerializer.Serialize(a.Stars.Where(static s => !s.Giant).Select(static s => s with { Spikes = null }).ToArray(), ManifestJson)
                    .ShouldBe(JsonSerializer.Serialize(b.Stars.Where(static s => !s.Giant).ToArray(), ManifestJson), $"{a.Tile}: every other star's row");
                foreach (var s in a.Stars)
                {
                    if (!s.Saturated || s.Lobe)
                    {
                        s.Spikes.ShouldBeNull($"{a.Tile}: a star that does not clip draws no spikes");
                        continue;
                    }
                    var spikes = s.Spikes.ShouldNotBeNull($"{a.Tile}: a saturated star at ({s.X:F1}, {s.Y:F1})");
                    spikes.AngleDeg.ShouldBe(30.0, 1e-9);
                    spikes.Lines.ShouldBe(StarSpikeDraw.Lines);
                    if (!s.Giant)
                    {
                        spikes.TaperPx.ShouldBe(StarInjection.MaxRadiusPx, "a drawn star's spikes end where its render does");
                        spiked++;
                    }
                }
                b.Stars.ShouldAllBe(static s => s.Spikes == null);
                (a.Reflection is null).ShouldBe(b.Reflection is null, $"{a.Tile}: the same cells hold a nebula");
                if (a.Reflection is not { } nebula)
                {
                    plainCells++;
                    var clean = $"tiles/{DatasetTileExporter.Sanitize(a.SessionId)}/x{a.CellX}_y{a.CellY}_{DatasetDegradationExporter.FrameClean}.f16";
                    File.ReadAllBytes(Path.Combine(looked.OutDir, clean)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(plain.OutDir, clean)), $"the truth: {clean}");
                    continue;
                }
                nebulae++;
                b.Reflection.ShouldNotBeNull().LightX.ShouldBeNull("lit from its star, the row is as before");
                var (lightX, lightY) = (nebula.LightX.ShouldNotBeNull(), nebula.LightY.ShouldNotBeNull());
                var distance = Math.Sqrt(((lightX - nebula.X) * (lightX - nebula.X)) + ((lightY - nebula.Y) * (lightY - nebula.Y)));
                distance.ShouldBeInRange((0.5 * nebula.ScalePx) - 1e-9, (2.0 * nebula.ScalePx) + 1e-9, $"{a.Tile}: the light's offset");
                nebula.Colour[0].ShouldBeInRange(ReflectionNebulae.WideRedOverBlue.Min, ReflectionNebulae.WideRedOverBlue.Max);
                nebula.Colour[1].ShouldBeInRange(ReflectionNebulae.WideGreenOverBlue.Min, ReflectionNebulae.WideGreenOverBlue.Max);
                nebula.Colour[2].ShouldBe(1.0);
            }
            plainCells.ShouldBeGreaterThan(0, "a cell without a nebula was read");
            nebulae.ShouldBeGreaterThan(0, "a cell with a nebula was read");
            spiked.ShouldBeGreaterThan(0, "a drawn saturated star carried spikes");
        }

        /// <summary>
        /// #2292's <c>GiantStars</c>: off, no row says Giant; on, every draw gains one giant row, its flat top as wide as asked
        /// in the draw tile, while the clean tiles (the truth) and their planes are byte for byte the ones without it and every
        /// other star keeps its place, brightness and clip, since the giant draws from a stream of its own.
        /// </summary>
        [Fact]
        public async Task GiantStarsLeaveTheTruthAndTheOtherStarsAsTheyWereAndAddOneGiantADraw()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "giant-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0);
            var on = off with { OutDir = Path.Combine(_root, "giant-on"), GiantStars = new GiantStarDraw(1.0, 10.0, 10.0) };
            foreach (var o in new[] { off, on })
            {
                (await DatasetDegradationExporter.RunAsync(o, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }

            File.ReadAllText(Path.Combine(off.OutDir, DatasetDegradationExporter.InjectionManifestFileName))
                .ShouldNotContain("\"Giant\"", Case.Sensitive, "off, no row says anything of a giant");
            var rows = ReadDegradationRows(off.OutDir);
            rows.Length.ShouldBeGreaterThan(0);
            foreach (var row in rows)
            {
                var clean = CleanTileOf(row);
                File.ReadAllBytes(Path.Combine(on.OutDir, clean)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(off.OutDir, clean)), $"the truth: {clean}");
                var plane = DatasetDegradationExporter.SigmaPathFor(clean);
                File.ReadAllBytes(Path.Combine(on.OutDir, plane)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(off.OutDir, plane)), plane);
            }

            var before = ReadInjectionRows(off.OutDir);
            var after = ReadInjectionRows(on.OutDir);
            after.Length.ShouldBe(before.Length);
            var tops = new System.Collections.Generic.List<double>();
            foreach (var (b, a) in before.Zip(after))
            {
                var giants = a.Stars.Where(static s => s.Giant).ToArray();
                giants.Length.ShouldBe(1, $"{a.Tile}: one giant a draw at a share of 1");
                var others = a.Stars.Where(static s => !s.Giant).ToArray();
                others.Length.ShouldBe(b.Stars.Length);
                for (var i = 0; i < others.Length; i++)
                {
                    (others[i].X, others[i].Y).ShouldBe((b.Stars[i].X, b.Stars[i].Y), "the other stars keep their places");
                    others[i].Amplitude.ShouldBe(b.Stars[i].Amplitude, "and their brightness");
                    others[i].Saturated.ShouldBe(b.Stars[i].Saturated);
                }
                var giant = giants[0];
                giant.Saturated.ShouldBeTrue();
                giant.ClipLevel.ShouldNotBeNull().ShouldAllBe(static v => double.IsFinite(v) && v > 0);
                giant.OuterHalo.ShouldNotBeNull().ShouldAllBe(static h => h.Rig == GiantStarDraw.Source);

                // Read the giant's flat top back off the draw tile: the pixels of the brightest channel at its top, in a
                // window round its centre.
                var draw = ReadTileChannels(on.OutDir, a.Tile);
                var size = (int)Math.Round(Math.Sqrt(draw[0].Length));
                var c = Array.IndexOf(giant.Amplitude, giant.Amplitude.Max());
                var peak = draw[c][((int)Math.Round(giant.Y) * size) + (int)Math.Round(giant.X)];
                var flat = 0;
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        if (Math.Abs(x - giant.X) <= 20 && Math.Abs(y - giant.Y) <= 20 && draw[c][(y * size) + x] >= peak - 0.002f)
                        {
                            flat++;
                        }
                    }
                }
                tops.Add(Math.Sqrt(flat / Math.PI));
            }
            // The stretched tile holds the top a little wider than the linear 10 px (the stretch lifts the shoulder too), never
            // narrower than about the linear top less the virtual subs' scatter.
            tops.ShouldAllBe(static t => t >= 8.5 && t <= 16.0, string.Join(", ", tops));
        }

        /// <summary>
        /// <c>GiantTopFromSession</c>: a session's giants take their tops from its own largest real top, read off the master over its
        /// catalogued saturated stars, not from the draw's one range. The fixture's session holds a flat disc of radius 5 at the
        /// ceiling (clear of the 48 px edge window) with the saturated catalogue star on it, so its top reads about 5 px. Giants
        /// asked at 12 px read back near 12 or more without the option, and with it (factor 1.3) inside the session's top and 1.3 times
        /// it, read back off the draw tile as the giant test reads one, never at 12 px and never at the 2 px floor. Without
        /// GiantStars, or under a factor of 1, it is refused, and the message names the option.
        /// </summary>
        [Fact]
        public async Task GiantsHeldToTheirSessionTakeItsOwnLargestTop()
        {
            var bake = BuildBakeWithHalves(clippedTop: (100f, 100f, 5f));
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "giant-session"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                GiantStars: new GiantStarDraw(1.0, 12.0, 12.0), GiantTopFromSession: 1.3);
            var noGiants = await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { GiantStars = null, OutDir = Path.Combine(_root, "giant-session-a") }, logger: null, TestContext.Current.CancellationToken));
            noGiants.Message.ShouldContain(nameof(DatasetDegradationExporter.Options.GiantTopFromSession));
            var underOne = await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { GiantTopFromSession = 0.5, OutDir = Path.Combine(_root, "giant-session-b") }, logger: null, TestContext.Current.CancellationToken));
            underOne.Message.ShouldContain(nameof(DatasetDegradationExporter.Options.GiantTopFromSession));

            // The fixture session's own largest top, as the exporter reads it: the disc's, not the floor and not the draw's 12 px.
            RetainedMasterStore.TryRead(bake, SessionId, out var master, logger: null).ShouldBeTrue();
            double top;
            try
            {
                var planes = Enumerable.Range(0, master.ChannelCount).Select(c => master.GetChannelSpan(c).ToArray()).ToArray();
                var catalogue = await StarlessCatalogue.ReadAsync(StarlessCatalogue.PathFor(Path.Combine(platesRoot, "plates"), DatasetTileExporter.Sanitize(SessionId)),
                    TestContext.Current.CancellationToken);
                top = ClippedTopMagnitude.LargestTopPx(planes, master.Width, master.Height, catalogue).ShouldNotBeNull();
            }
            finally
            {
                master.Release();
            }
            top.ShouldBeInRange(4.0, 6.5);

            var withoutOptions = options with { GiantTopFromSession = null, OutDir = Path.Combine(_root, "giant-session-plain") };
            (await DatasetDegradationExporter.RunAsync(withoutOptions, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var plain = GiantTopsRead(withoutOptions.OutDir);
            var held = GiantTopsRead(options.OutDir);
            plain.ShouldNotBeEmpty();
            held.ShouldNotBeEmpty();
            // The stretched tile holds a top a little wider than the linear one (a 10 px giant reads 8.5 to 16 px there).
            plain.ShouldAllBe(static t => t >= 10.0, string.Join(", ", plain.Select(static t => t.ToString("F1", CultureInfo.InvariantCulture))));
            held.ShouldAllBe(t => t >= 0.8 * top && t <= (1.6 * 1.3 * top) + 1.5,
                $"session top {top:F1} px: {string.Join(", ", held.Select(static t => t.ToString("F1", CultureInfo.InvariantCulture)))}");
        }

        // The top each draw's giant reads at on its tile: the flat patch round its peak, as a circle's radius.
        private System.Collections.Generic.List<double> GiantTopsRead(string outDir)
        {
            var tops = new System.Collections.Generic.List<double>();
            foreach (var row in ReadInjectionRows(outDir))
            {
                var giant = row.Stars.Single(static s => s.Giant);
                var draw = ReadTileChannels(outDir, row.Tile);
                var size = (int)Math.Round(Math.Sqrt(draw[0].Length));
                var c = Array.IndexOf(giant.Amplitude, giant.Amplitude.Max());
                var peak = draw[c][((int)Math.Round(giant.Y) * size) + (int)Math.Round(giant.X)];
                var flat = 0;
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        if (Math.Abs(x - giant.X) <= 20 && Math.Abs(y - giant.Y) <= 20 && draw[c][(y * size) + x] >= peak - 0.002f)
                        {
                            flat++;
                        }
                    }
                }
                tops.Add(Math.Sqrt(flat / Math.PI));
            }
            return tops;
        }

        /// <summary>
        /// A plate store from before profiles were kept has no field profile, and its amplitudes mean nothing with another
        /// profile: the default (field) refuses the session and names the fix; the PSF store's Moffat still draws from it.
        /// </summary>
        [Fact]
        public async Task APlateWithoutItsFieldProfileIsRefusedUnlessAnotherProfileIsAskedFor()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake, fieldProfile: false);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars-no-profile"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot);
            options.Profile.ShouldBe(StarProfileFamily.Field);
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(1);

            var moffat = options with { OutDir = Path.Combine(_root, "stars-no-profile-moffat"), Profile = StarProfileFamily.Moffat };
            (await DatasetDegradationExporter.RunAsync(moffat, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            ReadInjectionRows(moffat.OutDir).SelectMany(static i => i.Stars).ShouldAllBe(static s => s.FwhmPx.All(static f => f == PlateFwhm));
        }

        /// <summary>
        /// #2824: the swelling bar reads the night's field profile, so a plate without one is refused under it even where the
        /// PSF store's Moffat draws; a width spread draws each plain star at its own width, its light kept, every star where the
        /// export without it puts it.
        /// </summary>
        [Fact]
        public async Task TheSwellingBarNeedsTheFieldProfileAndAWidthSpreadDrawsEachStarAtItsOwnWidth()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake, fieldProfile: false);
            var plain = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "spread-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, Profile: StarProfileFamily.Moffat);
            var barred = plain with { OutDir = Path.Combine(_root, "swelling-no-profile"), MaxFieldSwelling = 1.2 };
            (await DatasetDegradationExporter.RunAsync(barred, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(1,
                "the bar reads the field profile, which this plate has none of");

            var spread = new StarWidthSpread(0.12, 1.4);
            var wide = plain with { OutDir = Path.Combine(_root, "spread-on"), StarWidthSpread = spread };
            (await DatasetDegradationExporter.RunAsync(plain, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(wide, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var a = ReadInjectionRows(plain.OutDir).SelectMany(static i => i.Stars).ToArray();
            var b = ReadInjectionRows(wide.OutDir).SelectMany(static i => i.Stars).ToArray();
            b.Length.ShouldBe(a.Length);
            a.Length.ShouldBeGreaterThan(10, "premise: the export draws stars");
            var factors = new List<double>();
            for (var i = 0; i < a.Length; i++)
            {
                (b[i].X, b[i].Y, b[i].Saturated).ShouldBe((a[i].X, a[i].Y, a[i].Saturated));
                if (a[i].Saturated)
                {
                    b[i].FwhmPx.ShouldBe(a[i].FwhmPx, "a saturated star keeps its width");
                    continue;
                }
                var factor = b[i].FwhmPx[0] / a[i].FwhmPx[0];
                factor.ShouldBeInRange((1.0 / spread.MaxFactor) - 1e-3, spread.MaxFactor + 1e-3);
                for (var c = 0; c < a[i].FwhmPx.Length; c++)
                {
                    (b[i].FwhmPx[c] / a[i].FwhmPx[c]).ShouldBe(factor, 1e-3, "one factor for every colour");
                    b[i].Amplitude[c].ShouldBe(a[i].Amplitude[c] / (factor * factor), 1e-3 * a[i].Amplitude[c], "its light kept");
                }
                factors.Add(factor);
            }
            factors.Distinct().Count().ShouldBeGreaterThan(factors.Count / 2, "each star its own width");
        }

        /// <summary>H3's control: at-site placement puts every star on a site the plate builder subtracted.</summary>
        [Fact]
        public async Task AnAtSiteStarsDrawPutsEveryStarOnASubtractedSite()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, sites) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "stars-at-site"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot,
                Placement: InjectionPlacement.AtSite, SaturatedFraction: 0.0);
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var rows = ReadDegradationRows(options.OutDir);
            rows.ShouldAllBe(static r => r.Placement == nameof(InjectionPlacement.AtSite) && r.InjectedSaturated == 0);
            foreach (var injection in ReadInjectionRows(options.OutDir))
            {
                injection.Stars.Length.ShouldBe(injection.Requested);
                injection.Stars.Length.ShouldBeGreaterThan(0);
                foreach (var star in injection.Stars)
                {
                    var fx = star.X + injection.CellX;
                    var fy = star.Y + injection.CellY;
                    sites.Min(s => Math.Sqrt(((s.X - fx) * (s.X - fx)) + ((s.Y - fy) * (s.Y - fy)))).ShouldBeLessThanOrEqualTo(0.36);
                }
            }
        }

        /// <summary>The radius of the footprint the fixture's plate builder "subtracted" round each of its sites.</summary>
        private const double FootprintRadiusPx = 6.0;

        // The plate's subtracted footprint, as tianwen dataset starless-plates writes it: a disc round every site.
        private static void WriteSubtractedFootprint(string platesDir, string slug, (double X, double Y)[] sites)
        {
            var footprint = new BitMatrix(H, W);
            for (var y = 0; y < H; y++)
            {
                for (var x = 0; x < W; x++)
                {
                    footprint[y, x] = InFootprint(sites, x, y);
                }
            }
            var map = SourceDetectionWriter.MaskToImage(footprint);
            SourceDetectionWriter.WriteMap(StarlessMasks.SubtractedPathFor(platesDir, slug), map, "SUBTRACTED", wcs: null);
            map.Release();
        }

        private static bool InFootprint((double X, double Y)[] sites, int x, int y)
            => sites.Any(s => ((s.X - x) * (s.X - x)) + ((s.Y - y) * (s.Y - y)) <= FootprintRadiusPx * FootprintRadiusPx);

        private static bool[] ReadKeepMask(string root, string tile)
        {
            var bytes = File.ReadAllBytes(Path.Combine(root, StarRemovalMasks.KeepPathFor(tile).Replace('/', Path.DirectorySeparatorChar)));
            bytes.Length.ShouldBe(TileSize * TileSize * 2, "one channel of fp16, as the trainer's --prepare-keep reads it");
            var keep = new bool[TileSize * TileSize];
            for (var i = 0; i < keep.Length; i++)
            {
                var value = (float)BitConverter.ToHalf(bytes, i * 2);
                (value is 0f or 1f).ShouldBeTrue();
                keep[i] = value > 0.5f;
            }
            return keep;
        }

        private static DatasetDegradationExporter.Options RealPairOptions(string bake, string outDir, string platesRoot)
            => new DatasetDegradationExporter.Options(bake, outDir,
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, RealPairs: true);

        /// <summary>The digest of every file of a real-pairs export of the synthetic bake, taken at the code as it stood before
        /// the big-star target (#2738): tiles, keep planes and the manifests. Paths in text files are made relative to the test
        /// folder so the digest does not depend on where it ran.</summary>
        private static readonly (string File, string Sha256)[] RealPairsExportFilesBeforeBigStarTarget =
        [
            ("degradations.jsonl", "1481D8ED554A68D431516A0C202255040228D1EE1D617776957B96F01DF92C16"),
            ("injections.jsonl", "CA619D1BD98FC22D61F731F96DADC685374C2CE9CEA3D7B1607C3E0917262937"),
            ("plate-masks.rule", "F6C0B451EFC306DC93CC8BED4F594D82B4993330284AF3198E6D93A575336A9A"),
            ("tiles-manifest.jsonl", "DB6B4601A558E6C86C1FADCF7C368E67EBD525F1F5B61F8F8DE81403E297B706"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x0_y0_deg000.f16", "2E0CF2FBD8CE57C73983F93A9CFD06C2E9AB17068D7ED974D96577CC77358773"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x0_y0_deg000.keep.f16", "DE1505FC53E5E632D2E0B1DDC07821C1B593F1DA3EF51FFE81D455FD39EF3F6B"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x0_y0_deg000.sigma.f16", "5840F6162A34AA7A76C111563C31A310F8E7097F588BCC63D014CA5F0708C01E"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x0_y0_master.f16", "1C2550B127D985CDF9C6FAC73AFF47B4E1C56374FF1AC1F09EEF3FC386B6AF44"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x0_y0_master.sigma.f16", "BAFD695864BBCA4DDC7629411D1937B86663AD4A7DD8D4C5F5843502DF054EB6"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x128_y64_deg000.f16", "8834B57B278390CD68CE7921D9D7DF920A46B28EF5F8656D369D5E36F0D506BE"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x128_y64_deg000.keep.f16", "56635766F253B51C6213064E08311B0C776E5042425DEF224608665C3D9D5785"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x128_y64_deg000.sigma.f16", "ADA23CDBE5CE341BB871236E064A13A3C6455006E3B9FBB33822D296CAD3FA3E"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x128_y64_master.f16", "570CC250B70A54B4DC36BB532F235A48102CF4AB6F58D0805D585E5367530DD1"),
            ("tiles/TestCam_None_Target_2026-01-01_TestCam_Target_None/x128_y64_master.sigma.f16", "2A247FACC025551FD71CE8087A995101B8336DC8A8180CC1278D370B9267EEB7"),
        ];

        /// <summary>Each file of a folder by its relative path and SHA-256, paths inside text files made relative to the test folder.</summary>
        private static SortedDictionary<string, string> FileDigests(string folder, string testRoot)
        {
            var digests = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var variants = new[] { testRoot, testRoot.Replace('\\', '/'), testRoot.Replace("\\", "\\\\") };
            foreach (var path in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            {
                var file = Path.GetRelativePath(folder, path).Replace('\\', '/');
                var bytes = File.ReadAllBytes(path);
                if (file.EndsWith(".jsonl", StringComparison.Ordinal) || file.EndsWith(".json", StringComparison.Ordinal))
                {
                    var text = System.Text.Encoding.UTF8.GetString(bytes);
                    foreach (var v in variants)
                    {
                        text = text.Replace(v, "<root>", StringComparison.Ordinal);
                    }
                    bytes = System.Text.Encoding.UTF8.GetBytes(text);
                }
                digests[file] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            }
            return digests;
        }

        /// <summary>
        /// #2738: a real-pairs export without <c>--big-star-plates</c> is the export as it was before the option existed, file for file.
        /// The tiles and manifests come out of floating-point stretch and resample work, which is not bit-identical between
        /// Windows x64 and the other runners, so what is pinned is split by what carries no such math: the file list (every
        /// platform) and, where the pins were taken (Windows x64, from the code before the option), every file's SHA-256. On any
        /// platform a second export of the same bake with the option given and no clipped top in it must equal the export without
        /// it in every tile and every keep plane, so the option cannot move a byte where it has nothing to act on.
        /// </summary>
        [Fact]
        [Trait("Category", "Invariant")]
        public async Task ARealPairsExportWithoutTheBigStarOptionIsTheExportAsItWasBefore()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = RealPairOptions(bake, Path.Combine(_root, "real-before"), platesRoot);
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var digests = FileDigests(options.OutDir, _root);
            var listing = string.Join('\n', digests.Select(static d => $"(\"{d.Key}\", \"{d.Value}\"),"));

            string.Join('\n', digests.Keys).ShouldBe(
                string.Join('\n', RealPairsExportFilesBeforeBigStarTarget.Select(static p => p.File).Order(StringComparer.Ordinal)),
                listing);
            if (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64)
            {
                var differing = RealPairsExportFilesBeforeBigStarTarget.Where(p => digests[p.File] != p.Sha256).Select(static p => p.File).ToArray();
                differing.ShouldBeEmpty(listing);
            }

            // Platform-independent: the option with nothing to act on changes no tile and no keep plane.
            var classicalRoot = Path.Combine(_root, "classical-no-top");
            Directory.CreateDirectory(Path.Combine(classicalRoot, "plates"));
            WriteSkyPlate(Path.Combine(classicalRoot, "plates", DatasetTileExporter.Sanitize(SessionId) + "_plate.fits"), top: null);
            var with = RealPairOptions(bake, Path.Combine(_root, "real-option-no-top"), platesRoot) with { BigStarPlates = classicalRoot };
            (await DatasetDegradationExporter.RunAsync(with, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var withDigests = FileDigests(with.OutDir, _root);
            withDigests.Remove(DatasetDegradationExporter.BigStarTargetsFileName).ShouldBeTrue();
            File.ReadAllText(Path.Combine(with.OutDir, DatasetDegradationExporter.BigStarTargetsFileName)).ShouldBeEmpty();
            foreach (var (file, sha) in digests.Where(static d => d.Key.EndsWith(".f16", StringComparison.Ordinal)))
            {
                withDigests.ShouldContainKey(file);
                withDigests[file].ShouldBe(sha, file);
            }
            withDigests.Keys.Where(static f => f.EndsWith(".f16", StringComparison.Ordinal)).ShouldBe(digests.Keys.Where(static f => f.EndsWith(".f16", StringComparison.Ordinal)));
        }

        // A clipped round top of radius 10 near the first cell's corner, out of the second cell's window (x from 128).
        private static readonly (float X, float Y, float R) ClippedTop = (40f, 40f, 10f);

        private static (int X, int Y)[] ExportedCellsOf(string outDir)
            => [.. ReadDegradationRows(outDir).Select(static r => (r.CellX, r.CellY)).Distinct().Order()];

        /// <summary>
        /// #2738 point 2, end to end through the exporter: a clipped round top that the teacher's plate kept and the classical plate
        /// took gets the classical plate's pixels in its disc (the clean tile elsewhere is the export without the option, byte for
        /// byte), a big-star plane for the cell holding the disc and none for the other, and one row in
        /// <c>big-star-targets.jsonl</c> that says so; a plane is found by the one function the teacher-mask verb reads through.
        /// </summary>
        [Fact]
        public async Task ABigStarPlatesExportPutsTheClassicalPlateInTheDiscAndWritesItsPlaneAndRow()
        {
            var bake = BuildBakeWithHalves(clippedTop: ClippedTop);
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake, plateKeepsTop: ClippedTop);
            var classicalRoot = Path.Combine(_root, "classical-store");
            Directory.CreateDirectory(Path.Combine(classicalRoot, "plates"));
            var slug = DatasetTileExporter.Sanitize(SessionId);
            WriteSkyPlate(Path.Combine(classicalRoot, "plates", slug + "_plate.fits"), top: null);

            var without = RealPairOptions(bake, Path.Combine(_root, "real-no-big"), platesRoot);
            (await DatasetDegradationExporter.RunAsync(without, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            var with = RealPairOptions(bake, Path.Combine(_root, "real-big"), platesRoot) with { BigStarPlates = classicalRoot };
            (await DatasetDegradationExporter.RunAsync(with, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            // (b) the row.
            var rows = File.ReadAllLines(Path.Combine(with.OutDir, DatasetDegradationExporter.BigStarTargetsFileName))
                .Where(static l => l.Length > 0)
                .Select(static l => JsonSerializer.Deserialize<DatasetDegradationExporter.BigStarTargetRow>(l, ManifestJson)!).ToArray();
            var row = rows.ShouldHaveSingleItem();
            row.SessionId.ShouldBe(SessionId);
            row.Choice.ShouldBe(nameof(BigStarChoice.Classical), StringCompareShould.IgnoreCase);
            row.InnerRadiusPx.ShouldBeGreaterThan(ClippedTop.R - 1);
            row.X.ShouldBe(ClippedTop.X, 0.6);
            row.Y.ShouldBe(ClippedTop.Y, 0.6);

            // (a) the plane: the first cell's, and no other cell's; the verb's own lookup finds the same file.
            var cells = ExportedCellsOf(with.OutDir);
            cells.ShouldContain((0, 0));
            var withPlane = cells.Where(c => File.Exists(StarRemovalMasks.BigStarPlanePath(with.OutDir, SessionId, c.X, c.Y))).ToArray();
            withPlane.ShouldBe([(0, 0)]);
            row.ExportedCells.ShouldBe([[0, 0]]);
            ExportedCellsOf(without.OutDir).ShouldBe(cells);
            Directory.GetFiles(without.OutDir, "*" + StarRemovalMasks.BigStarTileExtension, SearchOption.AllDirectories).ShouldBeEmpty();
            var plane = ReadTile(with.OutDir, $"tiles/{slug}/x0_y0_{DatasetDegradationExporter.FrameForDraw(0)}.bigstar.f16");
            plane[(40 * TileSize) + 40].ShouldBe(1f);
            plane[(200 * TileSize) + 200].ShouldBe(0f);

            // (c) the clean tile: the classical plate (the sky, no disc) inside the disc, the export as it was outside it.
            var clean = $"tiles/{slug}/x0_y0_{DatasetDegradationExporter.FrameClean}.f16";
            var before = ReadTileChannels(without.OutDir, clean);
            var after = ReadTileChannels(with.OutDir, clean);
            var changed = 0;
            for (var c = 0; c < 3; c++)
            {
                for (var i = 0; i < before[c].Length; i++)
                {
                    int x = i % TileSize, y = i / TileSize;
                    var distance = Math.Sqrt(((x - ClippedTop.X) * (x - ClippedTop.X)) + ((y - ClippedTop.Y) * (y - ClippedTop.Y)));
                    if (distance > row.InnerRadiusPx + 1.5)
                    {
                        after[c][i].ShouldBe(before[c][i]);
                    }
                    else if (after[c][i] != before[c][i])
                    {
                        changed++;
                    }
                }
            }
            changed.ShouldBeGreaterThan(0, "the disc takes the classical plate's pixels, which are not the teacher's");
            after[0][(40 * TileSize) + 40].ShouldBeLessThan(before[0][(40 * TileSize) + 40], "the teacher's kept core is gone from the target");
        }

        /// <summary>#2738: a classical plate missing from the store is an error that names it, never a silent fallback.</summary>
        [Fact]
        public async Task ABigStarPlatesStoreWithAMissingPlateIsRefused()
        {
            var bake = BuildBakeWithHalves(clippedTop: ClippedTop);
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake, plateKeepsTop: ClippedTop);
            var empty = Path.Combine(_root, "empty-classical-store");
            Directory.CreateDirectory(Path.Combine(empty, "plates"));
            var options = RealPairOptions(bake, Path.Combine(_root, "real-missing"), platesRoot) with { BigStarPlates = empty };
            var result = await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(1, "the session whose classical plate is missing fails and says why");
        }

        /// <summary>R16's fixture frame: lambda Cen's field at 15"/px, about 1.6 by 1.3 degrees of the Milky Way in Centaurus,
        /// so its embedded Tycho-2 holds enough stars to read a zero point on.</summary>
        private static TianWen.Lib.Astrometry.WCS CatalogueFrameWcs()
        {
            const double scale = 15.0 / 3600.0;
            return new TianWen.Lib.Astrometry.WCS(11.5964, -63.0198)
            {
                CRPix1 = (W - 1) / 2.0, CRPix2 = (H - 1) / 2.0, CD1_1 = -scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = scale,
            };
        }

        /// <summary>
        /// R16's bake: the master solved as <see cref="CatalogueFrameWcs"/>, its stars drawn at its catalogued stars' places
        /// (all at one amplitude, so the zero point reads their magnitudes' median), the first one twice so the frame's
        /// brightest pixel, where a sensor's clip would stand, lies well above every other star; and the plates store's
        /// catalogue on the same sites.
        /// </summary>
        private async Task<(string Bake, string Plates, TianWen.Lib.Astrometry.Catalogs.ICelestialObjectDB Db)> BuildCatalogueBakeAsync()
        {
            var ct = TestContext.Current.CancellationToken;
            var db = await SharedCatalogDB.InitAsync(ct);
            var wcs = CatalogueFrameWcs();
            var scene = await CatalogueScene.FromSolutionAsync(wcs, W, H, db, ct);
            var onFrame = scene.Stars.Where(static s => s.X >= 20 && s.Y >= 20 && s.X < W - 20 && s.Y < H - 20).Select(static s => (s.X, s.Y)).ToArray();
            onFrame.Length.ShouldBeGreaterThan(40, "the fixture's field holds the catalogued stars a zero point is read over");
            (float X, float Y)[] shared = [.. onFrame, onFrame[0]];
            var bake = BuildBakeWithHalves(sharedStars: shared, wcs: wcs);
            var (plates, _) = await BuildPlatesStoreAsync(bake, sharedStars: shared);
            return (bake, plates, db);
        }

        /// <summary>
        /// R16 (#2713): a synthetic export with <c>--catalogue</c> writes beside each draw its catalogue planes (4 x 256 x 256
        /// fp16) and says on its manifest row the planes' version and that they come from a solution; the clean tile gets none
        /// and its row says nothing of them. Every other file is the export without the option, byte for byte, its manifest's
        /// rows but for the two fields: the entries take a stream of their own. The master's zero point is read, so the draws'
        /// planes hold the drawn stars a catalogue would list. One folder holds one rule.
        /// </summary>
        [Fact]
        public async Task ACatalogueExportWritesEachDrawsPlanesAndChangesNothingElse()
        {
            var (bake, platesRoot, db) = await BuildCatalogueBakeAsync();
            var without = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "catalogue-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 7,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SyntheticBackground: true,
                GiantStars: new GiantStarDraw(1.0));
            var with = without with { OutDir = Path.Combine(_root, "catalogue-on"), Catalogue = true, CatalogueDb = db };
            DatasetDegradationExporter.CatalogueRefusal(with).ShouldBeNull();
            (await DatasetDegradationExporter.RunAsync(without, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(with, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var offFiles = Directory.GetFiles(without.OutDir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(without.OutDir, f)).Order(StringComparer.Ordinal).ToArray();
            var onFiles = Directory.GetFiles(with.OutDir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(with.OutDir, f)).Order(StringComparer.Ordinal).ToArray();
            onFiles.Except(offFiles).ShouldAllBe(static f => f.EndsWith(DatasetDegradationExporter.CatalogueTileExtension, StringComparison.Ordinal));
            offFiles.Except(onFiles).ShouldBeEmpty();
            foreach (var file in offFiles.Where(static f => !f.EndsWith(DatasetTileExporter.ManifestFileName, StringComparison.Ordinal)))
            {
                File.ReadAllBytes(Path.Combine(with.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(without.OutDir, file)), file);
            }

            var offLines = File.ReadAllLines(Path.Combine(without.OutDir, DatasetTileExporter.ManifestFileName)).Where(static l => l.Length > 0).ToArray();
            var onLines = File.ReadAllLines(Path.Combine(with.OutDir, DatasetTileExporter.ManifestFileName)).Where(static l => l.Length > 0).ToArray();
            offLines.ShouldAllBe(static l => !l.Contains("Catalogue", StringComparison.Ordinal), "an export without the option writes the rows it always wrote");
            onLines.Length.ShouldBe(offLines.Length);
            var solvedDraws = 0;
            var starred = 0;
            foreach (var (on, off) in onLines.Zip(offLines))
            {
                var row = JsonSerializer.Deserialize<DatasetTileExporter.TileManifestRow>(on, ManifestJson).ShouldNotBeNull();
                var plain = JsonSerializer.Deserialize<DatasetTileExporter.TileManifestRow>(off, ManifestJson).ShouldNotBeNull();
                (row with { CatalogueVersion = null, CatalogueSolved = null }).ShouldBe(plain with { CatalogueVersion = null, CatalogueSolved = null });
                var planesPath = Path.Combine(with.OutDir, DatasetDegradationExporter.CataloguePathFor(row.Tile));
                if (row.Frame == DatasetDegradationExporter.FrameClean)
                {
                    on.ShouldNotContain("Catalogue", Case.Sensitive, "a target's row says nothing of the planes");
                    File.Exists(planesPath).ShouldBeFalse("a target gets no planes");
                    continue;
                }
                row.CatalogueVersion.ShouldBe(CataloguePlanes.Version);
                row.CatalogueSolved.ShouldNotBeNull();
                var bytes = File.ReadAllBytes(planesPath);
                bytes.Length.ShouldBe(CataloguePlanes.Channels * TileSize * TileSize * 2);
                var solvedPlane = (float)BitConverter.ToHalf(bytes, 0);
                solvedPlane.ShouldBe(row.CatalogueSolved == true ? 1f : 0f, "the solved channel says what the row says");
                if (row.CatalogueSolved == true)
                {
                    solvedDraws++;
                    var stars = Enumerable.Range(0, TileSize * TileSize).Select(i => (float)BitConverter.ToHalf(bytes, ((TileSize * TileSize) + i) * 2));
                    starred += stars.Any(static v => v > 0f) ? 1 : 0;
                }
            }
            solvedDraws.ShouldBe(4, "two cells of two draws, each on a master whose zero point was read");
            starred.ShouldBeGreaterThan(0, "the draws' stars a catalogue would list are in their planes");

            // One folder holds one rule, with --force as without it.
            (await Should.ThrowAsync<InvalidOperationException>(async () => await DatasetDegradationExporter.RunAsync(
                without with { OutDir = with.OutDir, Force = true }, logger: null, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("one folder holds one rule");
        }

        /// <summary>
        /// #2739: with <c>GiantsListedBySize</c> (and the catalogue and giants it needs) the session's relation is fitted and logged,
        /// every saturated star's and giant's row carries its <c>TopPx</c>, and every giant the catalogue lists has a <c>ListedV</c>
        /// within the jitter of the relation at its top; without the option the rows carry neither and the files are the export
        /// without it, byte for byte; it is refused without the catalogue or the giants.
        /// </summary>
        [Fact]
        public async Task GiantsListedBySizeAreListedAtTheRelationsVAndTheRowsCarryTheirTops()
        {
            var (bake, platesRoot, db) = await BuildCatalogueBakeAsync();
            var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "listed-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 7,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SyntheticBackground: true,
                GiantStars: new GiantStarDraw(1.0), Catalogue: true, CatalogueDb: db, SaturatedFraction: 1.0);
            var on = off with { OutDir = Path.Combine(_root, "listed-on"), GiantsListedBySize = true };
            var log = new RecordingLogger();
            (await DatasetDegradationExporter.RunAsync(off, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(on, log, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            ReadInjectionRows(off.OutDir).SelectMany(static i => i.Stars).ShouldAllBe(static s => s.TopPx == null && s.ListedV == null, "off, the rows are the rows they were");
            var line = log.Messages.FirstOrDefault(static m => m.Contains("giants listed by size", StringComparison.Ordinal)).ShouldNotBeNull();
            var match = System.Text.RegularExpressions.Regex.Match(line, @"V = (?<a>-?[0-9.]+) (?<sign>[-+]) (?<b>[0-9.]+) log10\(top\)");
            match.Success.ShouldBeTrue(line);
            var a = double.Parse(match.Groups["a"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var b = double.Parse(match.Groups["b"].Value, System.Globalization.CultureInfo.InvariantCulture) * (match.Groups["sign"].Value == "-" ? -1.0 : 1.0);
            b.ShouldBeLessThan(0.0);

            var stars = ReadInjectionRows(on.OutDir).SelectMany(static i => i.Stars).ToArray();
            var giants = stars.Where(static s => s.Giant).ToArray();
            giants.ShouldNotBeEmpty();
            giants.ShouldAllBe(static g => g.TopPx != null && g.TopPx >= 6.0 && g.TopPx <= 24.0, "a giant's top is the drawn one");
            var listed = giants.Where(static g => g.ListedV != null).ToArray();
            listed.ShouldNotBeEmpty("the catalogue lists most of the giants");
            foreach (var giant in listed)
            {
                giant.ListedV.ShouldNotBeNull().ShouldBe(a + (b * Math.Log10(giant.TopPx.ShouldNotBeNull())), (5 * CatalogueEntries.MagnitudeJitter) + 0.15);
            }
            stars.Where(static s => !s.Saturated).ShouldAllBe(static s => s.TopPx == null && s.ListedV == null, "only saturated stars and giants carry them");

            // Refused without the catalogue, and without the giants.
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                on with { OutDir = Path.Combine(_root, "listed-no-catalogue"), Catalogue = false, CatalogueDb = null }, logger: null, TestContext.Current.CancellationToken));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                on with { OutDir = Path.Combine(_root, "listed-no-giants"), GiantStars = null }, logger: null, TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// #2739: with <c>BurntCoreStar</c> every draw of a burnt-core cell holds one star beside the core (outside its disc, spiked at
        /// the reflector session's one angle, listed at the relation's V with its top on its row); the truth is the export without it,
        /// a cell without a core and every other star's row and tile are as before, and every option it needs is refused when missing.
        /// </summary>
        [Fact]
        public async Task EveryDrawOfABurntCoreCellHoldsOneSpikedListedStarBesideTheCoreAndNothingElseMoves()
        {
            var ct = TestContext.Current.CancellationToken;
            var db = await SharedCatalogDB.InitAsync(ct);
            var wcs = CatalogueFrameWcs();
            var scene = await CatalogueScene.FromSolutionAsync(wcs, W, H, db, ct);
            var onFrame = scene.Stars.Where(static s => s.X >= 20 && s.Y >= 20 && s.X < W - 20 && s.Y < H - 20).Select(static s => (s.X, s.Y)).ToArray();
            (float X, float Y)[] shared = [.. onFrame, onFrame[0]];
            var bake = BuildBakeWithHalves(sharedStars: shared, wcs: wcs, telescope: "SWQ8");
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake, sharedStars: shared);
            WriteNebulaPlate(platesRoot, cx: 192, cy: 160, sigma: 30.0, [2000.0, 870.0, 760.0]);
            var off = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "beside-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 3,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true, BurntCores: 0.5, GiantStars: new GiantStarDraw(1.0),
                SpikesByOptics: true, SpikeShare: (1.0, 1.0), Catalogue: true, CatalogueDb: db, GiantsListedBySize: true);
            var explicitOff = off with { OutDir = Path.Combine(_root, "beside-explicit-off"), BurntCoreStar = false };
            var on = off with { OutDir = Path.Combine(_root, "beside-on"), BurntCoreStar = true };
            var log = new RecordingLogger();
            (await DatasetDegradationExporter.RunAsync(off, logger: null, ct)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(explicitOff, logger: null, ct)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(on, log, ct)).Failed.ShouldBe(0);

            // Off is the export it was, in every file; the rows say nothing of it.
            var files = ExportFiles(off);
            ExportFiles(explicitOff).ShouldBe(files);
            foreach (var file in files)
            {
                File.ReadAllBytes(Path.Combine(explicitOff.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(off.OutDir, file)), file);
            }
            File.ReadAllText(Path.Combine(off.OutDir, DatasetDegradationExporter.InjectionManifestFileName)).ShouldNotContain("BesideBurnt", Case.Sensitive);
            ExportFiles(on).ShouldBe(files);

            var offRows = ReadInjectionRows(off.OutDir);
            var onRows = ReadInjectionRows(on.OutDir);
            onRows.Length.ShouldBe(offRows.Length);
            onRows.ShouldContain(static r => r.Burnt != null);
            var angles = new System.Collections.Generic.HashSet<double>();
            var held = 0;
            foreach (var row in onRows)
            {
                var before = offRows.Single(r => r.Tile == row.Tile);
                var besides = row.Stars.Where(static s => s.BesideBurnt).ToArray();
                // Every other star's row is the row it was.
                JsonSerializer.Serialize(row.Stars.Where(static s => !s.BesideBurnt), ManifestJson).ShouldBe(JsonSerializer.Serialize(before.Stars, ManifestJson), row.Tile);
                if (row.Burnt is not { } core)
                {
                    besides.ShouldBeEmpty($"{row.Tile}: a cell without a core holds none");
                    File.ReadAllBytes(Path.Combine(on.OutDir, row.Tile)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(off.OutDir, row.Tile)), row.Tile);
                    continue;
                }
                besides.Length.ShouldBeLessThanOrEqualTo(1, row.Tile);
                foreach (var star in besides)
                {
                    held++;
                    Math.Sqrt(((star.X - core.X) * (star.X - core.X)) + ((star.Y - core.Y) * (star.Y - core.Y))).ShouldBeGreaterThan(3.0 * core.SigmaMajorPx, row.Tile);
                    star.Saturated.ShouldBeTrue();
                    star.TopPx.ShouldNotBeNull();
                    star.ListedV.ShouldNotBeNull($"{row.Tile}: always listed");
                    var spikes = star.Spikes.ShouldNotBeNull($"{row.Tile}: a reflector's star is always spiked");
                    spikes.Lines.ShouldBe(StarSpikeDraw.Lines);
                    angles.Add(spikes.AngleDeg);
                }
            }
            held.ShouldBeGreaterThan(0);
            angles.Count.ShouldBe(1, "at the session's one angle");
            // The truth is the cell's background as before.
            foreach (var file in files.Where(static f => f.Contains("_clean", StringComparison.Ordinal)))
            {
                File.ReadAllBytes(Path.Combine(on.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(off.OutDir, file)), file);
            }
            log.Messages.ShouldContain(static m => m.Contains("a star beside the burnt core", StringComparison.Ordinal));

            // Refused without what it needs.
            foreach (var missing in new[]
            {
                on with { OutDir = Path.Combine(_root, "beside-no-burnt"), BurntCores = null },
                on with { OutDir = Path.Combine(_root, "beside-no-giants"), GiantStars = null, GiantsListedBySize = false },
                on with { OutDir = Path.Combine(_root, "beside-no-optics"), SpikesByOptics = false, SpikeShare = null },
                on with { OutDir = Path.Combine(_root, "beside-no-listing"), GiantsListedBySize = false },
            })
            {
                await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(missing, logger: null, ct));
            }
        }

        /// <summary>
        /// #2740: the read-only zero point mode says the zero point the export reads, with its tally, through Say, and writes
        /// no tile and no manifest.
        /// </summary>
        [Fact]
        public async Task ACatalogueExportReadOnlyModeSaysItsZeroPointAndWritesNoTile()
        {
            var (bake, platesRoot, db) = await BuildCatalogueBakeAsync();
            var said = new List<string>();
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "catalogue-zero-point"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 7,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SyntheticBackground: true,
                Catalogue: true, CatalogueDb: db, MeasureZeroPoint: true, Say: said.Add);
            DatasetDegradationExporter.CatalogueRefusal(options).ShouldBeNull();
            DatasetDegradationExporter.CatalogueRefusal(options with { Catalogue = false }).ShouldNotBeNull();
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var line = said.Where(static l => l.StartsWith("[zero-point] ", StringComparison.Ordinal)).ShouldHaveSingleItem();
            line.ShouldContain(SessionId);
            line.ShouldContain("zero point ");
            line.ShouldContain("read ");
            line.ShouldContain("saturated ");
            line.ShouldContain("frame max ");
            (Directory.Exists(options.OutDir) ? Directory.GetFiles(options.OutDir, "*", SearchOption.AllDirectories) : []).ShouldBeEmpty("a read writes no tile and no manifest");
        }

        /// <summary>
        /// R16's pinning test: a real pair's planes, exported as they are (<c>CatalogueAugment</c> off), are what the runner's
        /// catalogue feed draws for the same window of the same frame, as fp16, bit for bit. The exporter and the runner draw
        /// with one renderer from one scene read the one way, so a model meets at inference the planes it was trained on.
        /// </summary>
        [Fact]
        public async Task TheExportersPlanesForARealTileAreTheRunnersForTheSameWindow()
        {
            var (bake, platesRoot, db) = await BuildCatalogueBakeAsync();
            var options = RealPairOptions(bake, Path.Combine(_root, "catalogue-real"), platesRoot) with { Catalogue = true, CatalogueDb = db, CatalogueAugment = false };
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            // The scene as the app reads it for this master: its header's solution, through the same one call.
            var wcs = DatasetDegradationExporter.ReadMasterWcs(RetainedMasterStore.PathFor(bake, SessionId)).ShouldNotBeNull();
            var scene = await CatalogueScene.FromSolutionAsync(wcs, W, H, db, TestContext.Current.CancellationToken);
            scene.Solved.ShouldBeTrue();
            var feed = StarRemoverRunner.CatalogueFeed.Build(scene, TileSize, W, H, StarRemoverRunner.Views(1));
            var rows = ReadDegradationRows(options.OutDir);
            rows.Length.ShouldBeGreaterThan(0);
            foreach (var row in rows)
            {
                var fed = new float[CataloguePlanes.Channels * TileSize * TileSize];
                feed.Fill(row.CellX, row.CellY, fed);
                var expected = new byte[fed.Length * 2];
                for (var i = 0; i < fed.Length; i++)
                {
                    BitConverter.TryWriteBytes(expected.AsSpan(i * 2, 2), (Half)fed[i]).ShouldBeTrue();
                }
                var written = File.ReadAllBytes(Path.Combine(options.OutDir, DatasetDegradationExporter.CataloguePathFor(row.Tile)));
                written.ShouldBeTheSameBytesAs(expected, row.Tile);
                fed.Skip(TileSize * TileSize).Take(TileSize * TileSize).ShouldContain(static v => v > 0f, $"{row.Tile}: its catalogued stars are in the planes");
            }

            // With the entries dropped and jittered (the default), a real pair's planes are another realisation of the same scene.
            var augmented = options with { OutDir = Path.Combine(_root, "catalogue-real-augmented"), CatalogueAugment = true };
            (await DatasetDegradationExporter.RunAsync(augmented, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            rows.Any(row => !File.ReadAllBytes(Path.Combine(augmented.OutDir, DatasetDegradationExporter.CataloguePathFor(row.Tile)))
                .AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(options.OutDir, DatasetDegradationExporter.CataloguePathFor(row.Tile))))).ShouldBeTrue();
        }

        [Fact]
        public void TheCataloguePlanesAreRefusedOutsideStarsModeOrWithoutTheCatalogue()
        {
            var options = new DatasetDegradationExporter.Options("bake", "out", Mode: DatasetDegradationExporter.DegradationMode.Noise, Catalogue: true);
            DatasetDegradationExporter.CatalogueRefusal(options).ShouldNotBeNull().ShouldContain("--mode stars");
            DatasetDegradationExporter.CatalogueRefusal(options with { Mode = DatasetDegradationExporter.DegradationMode.Stars }).ShouldNotBeNull().ShouldContain("embedded catalogue");
            DatasetDegradationExporter.CatalogueRefusal(options with { Catalogue = false }).ShouldBeNull();
        }

        // #1658: the fixture's brightest master pixel at least 64 px inside the first cell (0, 0), a compact source the plate
        // lacks, which a nuclei list then names as the session's one nucleus. The fixture holds no galaxy; the exporter does
        // not judge what the list names, so any source the truth lacks stands for one.
        private string NucleusListFor(string bake, string name, string sessionId, out (int X, int Y) at)
        {
            RetainedMasterStore.TryRead(bake, SessionId, out var master, logger: null).ShouldBeTrue();
            var lum = GalaxyNuclei.Luminance(master);
            master.Release();
            var best = (X: -1, Y: -1);
            for (var y = 64; y < TileSize - 64; y++)
            {
                for (var x = 64; x < TileSize - 64; x++)
                {
                    if (best.X < 0 || lum[(y * W) + x] > lum[(best.Y * W) + best.X])
                    {
                        best = (x, y);
                    }
                }
            }
            at = best;
            var path = Path.Combine(_root, name);
            GalaxyNucleusList.Write(path, ["fixture"], [(sessionId, new GalaxyNuclei.Nucleus("NGC 1", best.X, best.Y, 500, 0.5))]);
            return path;
        }

        // The pixels of a CHW tile of three channels, each as its channel mean, and whether each lies within `reach` of (cx, cy).
        private static (float[] Mean, bool[] Near) TileMeanAndReach(string root, string tile, double cx, double cy, int reach)
        {
            var planes = ReadTileChannels(root, tile);
            var mean = new float[TileSize * TileSize];
            var near = new bool[mean.Length];
            for (var i = 0; i < mean.Length; i++)
            {
                mean[i] = (planes[0][i] + planes[1][i] + planes[2][i]) / 3f;
                var (x, y) = (i % TileSize, i / TileSize);
                near[i] = ((x - cx) * (x - cx)) + ((y - cy) * (y - cy)) < (double)reach * reach;
            }
            return (mean, near);
        }

        /// <summary>
        /// R10's composition of #2642 with #1658: a cell that holds a listed nucleus draws no burnt core, since on a galaxy the
        /// cell's brightest nebula is its inner disc and a core there would clip what the nucleus cell teaches (the composed
        /// proof export of 2026-12-07 put one 46 px from M83's nucleus). Every other cell's draws are the burnt-cores-only
        /// export's, core included.
        /// </summary>
        [Fact]
        public async Task ACellHoldingAListedNucleusDrawsNoBurntCoreAndEveryOtherCellIsAsBefore()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            WriteNebulaPlate(platesRoot, cx: 192, cy: 160, sigma: 30.0, [2000.0, 870.0, 760.0]);
            // Near the master's far corner: inside the 64 px margin of cell (128, 64), outside that of cell (0, 0), so one cell holds
            // it and the other does not and both branches of the exporter's choice run. The exporter does not judge what a list names.
            var at = (X: 360, Y: 300);
            var list = Path.Combine(_root, "nuclei-burnt.tsv");
            GalaxyNucleusList.Write(list, ["fixture"], [(SessionId, new GalaxyNuclei.Nucleus("NGC 1", at.X, at.Y, 500, 0.5))]);
            var burntOnly = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "burnt-only"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 1,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true, BurntCores: 1.0);
            var both = burntOnly with { OutDir = Path.Combine(_root, "burnt-and-nuclei"), KeepNucleiPath = list };
            foreach (var options in new[] { burntOnly, both })
            {
                (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }

            var nuclei = ImmutableArray.Create(new GalaxyNuclei.Nucleus("NGC 1", at.X, at.Y, 500, 0.5));
            var onlyRows = ReadInjectionRows(burntOnly.OutDir);
            var bothRows = ReadInjectionRows(both.OutDir);
            bothRows.Length.ShouldBe(onlyRows.Length);
            onlyRows.ShouldContain(static r => r.Burnt != null, "the fixture's nebula draws burnt cores at share 1");
            var held = 0;
            var asBefore = 0;
            foreach (var row in bothRows)
            {
                if (DatasetDegradationExporter.HoldsNucleus(nuclei, row.CellX, row.CellY, TileSize))
                {
                    held++;
                    row.Burnt.ShouldBeNull($"cell x{row.CellX} y{row.CellY} holds the listed nucleus");
                }
                else
                {
                    asBefore++;
                    var before = onlyRows.Single(r => r.Tile == row.Tile);
                    JsonSerializer.Serialize(row.Burnt, ManifestJson).ShouldBe(JsonSerializer.Serialize(before.Burnt, ManifestJson));
                }
            }
            bothRows.Where(r => DatasetDegradationExporter.HoldsNucleus(nuclei, r.CellX, r.CellY, TileSize)).Select(static r => (r.CellX, r.CellY)).Distinct().ShouldBe([(128, 64)], "the nucleus lies in the second cell only");
            held.ShouldBeGreaterThan(0);
            asBefore.ShouldBeGreaterThan(0, "the first cell does not hold it");
            bothRows.Where(static r => r.CellX == 0 && r.CellY == 0).ShouldContain(static r => r.Burnt != null, "the far cell keeps its burnt core as before");
        }

        /// <summary>
        /// R13's composition of #2642 with #1658's kept cores: a cell that holds a kept core draws no burnt core, since the core
        /// is the cell's brightest light and a burnt core at share 1 would centre on it and clip a galaxy core the truth keeps.
        /// Every cell without a kept core draws the burnt-cores-only export's burnt core.
        /// </summary>
        [Fact]
        public async Task ACellHoldingAKeptCoreDrawsNoBurntCoreAndEveryOtherCellIsAsBefore()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            WriteNebulaPlate(platesRoot, cx: 192, cy: 160, sigma: 30.0, [2000.0, 870.0, 760.0]);
            // The fixture has few cells and a kept core lands in a share of them: the first seed whose export holds a cell with
            // a kept core and a cell without one is the one compared.
            for (var seed = 1; seed <= 24; seed++)
            {
                var burntOnly = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, $"burnt-only-{seed}"),
                    Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: seed,
                    NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                    SyntheticBackground: true, NoiseAsRecorded: true, BurntCores: 1.0);
                var both = burntOnly with { OutDir = Path.Combine(_root, $"burnt-and-kept-{seed}"), KeptCores = true };
                (await DatasetDegradationExporter.RunAsync(both, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                var bothRows = ReadInjectionRows(both.OutDir);
                if (!bothRows.Any(static r => r.Core != null) || !bothRows.Any(static r => r.Core == null))
                {
                    continue;
                }
                (await DatasetDegradationExporter.RunAsync(burntOnly, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                var onlyRows = ReadInjectionRows(burntOnly.OutDir);
                bothRows.Length.ShouldBe(onlyRows.Length);
                onlyRows.ShouldContain(static r => r.Burnt != null, "the fixture's nebula draws burnt cores at share 1");
                foreach (var row in bothRows)
                {
                    if (row.Core != null)
                    {
                        row.Burnt.ShouldBeNull($"cell x{row.CellX} y{row.CellY} holds a kept core");
                    }
                    else
                    {
                        var before = onlyRows.Single(r => r.Tile == row.Tile);
                        JsonSerializer.Serialize(row.Burnt, ManifestJson).ShouldBe(JsonSerializer.Serialize(before.Burnt, ManifestJson));
                    }
                }
                bothRows.Where(static r => r.Core == null).ShouldContain(static r => r.Burnt != null, "a cell without a kept core keeps its burnt core");
                return;
            }
            Assert.Fail("no seed from 1 to 24 drew a cell with a kept core and a cell without one");
        }

        /// <summary>
        /// R14's synthetic galaxies with #2642's burnt cores and M45's reflection nebulae: a cell that holds a galaxy draws no
        /// burnt core and no reflection nebula (and so, at a giant share of 0, no giant), and its truth holds the galaxy; every
        /// cell without one is the export without galaxies, its rows and its clean and drawn tiles byte for byte, since the
        /// galaxy draws from a stream of its own.
        /// </summary>
        [Fact]
        public async Task ACellHoldingASyntheticGalaxyDrawsNoBurntCoreOrNebulaAndEveryOtherCellIsAsBefore()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            WriteNebulaPlate(platesRoot, cx: 192, cy: 160, sigma: 30.0, [2000.0, 870.0, 760.0]);
            // The fixture has few cells: the first seed whose export holds a cell with a galaxy and a cell without one is compared.
            for (var seed = 1; seed <= 24; seed++)
            {
                var plain = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, $"galaxy-off-{seed}"),
                    Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: seed,
                    NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                    SyntheticBackground: true, NoiseAsRecorded: true, BurntCores: 1.0, GiantStars: new GiantStarDraw(0.0), ReflectionNebulae: 1.0);
                var on = plain with { OutDir = Path.Combine(_root, $"galaxy-on-{seed}"), SyntheticGalaxies = 0.5 };
                (await DatasetDegradationExporter.RunAsync(on, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                var after = ReadInjectionRows(on.OutDir);
                if (!after.Any(static r => r.Galaxy != null) || !after.Any(static r => r.Galaxy == null))
                {
                    continue;
                }
                (await DatasetDegradationExporter.RunAsync(plain, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                var before = ReadInjectionRows(plain.OutDir);
                after.Length.ShouldBe(before.Length);
                before.ShouldContain(static r => r.Burnt != null, "the fixture's nebula draws burnt cores at share 1");
                before.ShouldContain(static r => r.Reflection != null, "and reflection nebulae at share 1");
                var (withGalaxy, asBefore) = (0, 0);
                foreach (var (b, a) in before.Zip(after))
                {
                    a.Tile.ShouldBe(b.Tile);
                    var clean = $"tiles/{DatasetTileExporter.Sanitize(a.SessionId)}/x{a.CellX}_y{a.CellY}_{DatasetDegradationExporter.FrameClean}.f16";
                    var cleanSame = File.ReadAllBytes(Path.Combine(on.OutDir, clean)).SequenceEqual(File.ReadAllBytes(Path.Combine(plain.OutDir, clean)));
                    if (a.Galaxy is { } galaxy)
                    {
                        withGalaxy++;
                        a.Burnt.ShouldBeNull($"{a.Tile} holds a galaxy");
                        a.Reflection.ShouldBeNull($"{a.Tile} holds a galaxy");
                        a.Stars.ShouldNotContain(static s => s.Giant, "at a share of 0 a giant stands only in a reflection nebula");
                        galaxy.Arms.ShouldBeGreaterThanOrEqualTo(2);
                        galaxy.Peak.Length.ShouldBe(3);
                        cleanSame.ShouldBeFalse($"{clean}: the galaxy is in the truth");
                    }
                    else
                    {
                        asBefore++;
                        JsonSerializer.Serialize(a, ManifestJson).ShouldBe(JsonSerializer.Serialize(b, ManifestJson), $"{a.Tile}: the row is the export's without galaxies");
                        cleanSame.ShouldBeTrue($"{clean}: the clean tile is the export's without galaxies");
                        File.ReadAllBytes(Path.Combine(on.OutDir, a.Tile)).SequenceEqual(File.ReadAllBytes(Path.Combine(plain.OutDir, a.Tile)))
                            .ShouldBeTrue($"{a.Tile}: the draw is the export's without galaxies");
                    }
                }
                withGalaxy.ShouldBeGreaterThan(0);
                asBefore.ShouldBeGreaterThan(0);
                return;
            }
            Assert.Fail("no seed from 1 to 24 drew a cell with a galaxy and a cell without one");
        }

        [Fact]
        public async Task SyntheticGalaxiesAreRefusedWithoutASyntheticBackgroundOrOutsideTheirShare()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var synthetic = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "galaxies-refused"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 1,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true);
            var ct = TestContext.Current.CancellationToken;
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { SyntheticBackground = false, SyntheticGalaxies = 0.5 }, logger: null, ct));
            await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { SyntheticGalaxies = 1.5 }, logger: null, ct));
            await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { SyntheticGalaxies = 0.0 }, logger: null, ct));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { GalaxyPeakMax = KeptCores.MaxPeakSigma }, logger: null, ct));
            await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { SyntheticGalaxies = 0.5, GalaxyPeakMax = SyntheticGalaxies.MinPeakSigma }, logger: null, ct));
        }

        /// <summary>
        /// #2207: <see cref="DatasetDegradationExporter.Options.GalaxyPeakMax"/> reaches the export. The same seed draws the same
        /// galaxy in every cell (place, size, shape, arms, knots), and its centre's sigma moves to the same place on the wider range.
        /// </summary>
        [Fact]
        public async Task TheBrightestGalaxyCentreReachesTheExportAndMovesOnlyTheCentre()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var ct = TestContext.Current.CancellationToken;
            var asBefore = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "galaxy-peak-default"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 3,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true, SyntheticGalaxies: 1.0);
            var raised = asBefore with { OutDir = Path.Combine(_root, "galaxy-peak-raised"), GalaxyPeakMax = KeptCores.MaxPeakSigma };
            (await DatasetDegradationExporter.RunAsync(asBefore, logger: null, ct)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(raised, logger: null, ct)).Failed.ShouldBe(0);
            var before = ReadInjectionRows(asBefore.OutDir);
            var after = ReadInjectionRows(raised.OutDir);
            after.Length.ShouldBe(before.Length);
            var galaxies = 0;
            foreach (var (b, a) in before.Zip(after))
            {
                a.Tile.ShouldBe(b.Tile);
                if (b.Galaxy is not { } g)
                {
                    a.Galaxy.ShouldBeNull($"{a.Tile}: a cell draws a galaxy or not as before");
                    continue;
                }
                galaxies++;
                var r = a.Galaxy.ShouldNotBeNull($"{a.Tile}: a cell draws a galaxy or not as before");
                (r.X, r.Y, r.DiameterPx, r.AxisRatio, r.AngleDeg, r.Arms, r.Knots).ShouldBe((g.X, g.Y, g.DiameterPx, g.AxisRatio, g.AngleDeg, g.Arms, g.Knots),
                    $"{a.Tile}: the same galaxy");
                var u = Math.Log(g.DrawnSigma / SyntheticGalaxies.MinPeakSigma) / Math.Log(SyntheticGalaxies.MaxPeakSigma / SyntheticGalaxies.MinPeakSigma);
                r.DrawnSigma.ShouldBe(SyntheticGalaxies.MinPeakSigma * Math.Pow(KeptCores.MaxPeakSigma / SyntheticGalaxies.MinPeakSigma, u),
                    1e-9 * r.DrawnSigma, $"{a.Tile}: the centre on the wider range");
            }
            galaxies.ShouldBeGreaterThan(0, "at a share of 1 every synthetic cell holds a galaxy");
        }

        [Fact]
        public async Task TheReflectionBlurIsRefusedWithoutReflectionNebulae()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var synthetic = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "reflection-psf-refused"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 1,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true);
            var ex = await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { ReflectionThroughPsf = true }, logger: null, TestContext.Current.CancellationToken));
            ex.Message.ShouldContain("ReflectionNebulae");
        }

        [Fact]
        public void AGiantKeepsOffASyntheticGalaxyToWhereItsTaperBegins()
        {
            var giants = new GiantStarDraw(0.5);
            var galaxy = new SyntheticGalaxies(1.0, 2.5, [], [], []).AddTo([new float[256 * 256]], 256, [1.0], new Random(4)).ShouldNotBeNull();
            var discs = DatasetDegradationExporter.GiantKeepOuts(giants, null, null, default, 0, 0, 256, galaxy);
            discs.ShouldHaveSingleItem().ShouldBe((galaxy.X, galaxy.Y, (SyntheticGalaxies.TaperFromScales * galaxy.DiscScalePx) + giants.MaxTopPx));
            DatasetDegradationExporter.GiantKeepOuts(giants, null, null, default, 0, 0, 256).ShouldBeEmpty();
        }

        /// <summary>
        /// M45's <c>ReflectionNebulae</c> with <c>GiantStars</c> at a share of 0: every draw of a cell with a nebula holds one
        /// giant, at the nebula's centre, and no giant stands anywhere else; the nebula is in the truth (the clean tile is not
        /// the plain export's); the draw's other stars keep their places and brightness, since the nebula and the giant draw
        /// from streams of their own; and a cell that holds a listed nucleus draws no nebula and so no giant.
        /// </summary>
        [Fact]
        public async Task AReflectionNebulaStandsItsGiantAtItsCentreInEveryDrawAndAvoidsANucleusCell()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var at = (X: 360, Y: 300);
            var list = Path.Combine(_root, "nuclei-reflection.tsv");
            GalaxyNucleusList.Write(list, ["fixture"], [(SessionId, new GalaxyNuclei.Nucleus("NGC 1", at.X, at.Y, 500, 0.5))]);
            var plain = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "reflection-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 1,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true, KeepNucleiPath: list);
            var on = plain with { OutDir = Path.Combine(_root, "reflection-on"), GiantStars = new GiantStarDraw(0.0), ReflectionNebulae = 1.0 };
            foreach (var options in new[] { plain, on })
            {
                (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }

            var nuclei = ImmutableArray.Create(new GalaxyNuclei.Nucleus("NGC 1", at.X, at.Y, 500, 0.5));
            var before = ReadInjectionRows(plain.OutDir);
            var after = ReadInjectionRows(on.OutDir);
            after.Length.ShouldBe(before.Length);
            var (withNebula, nucleusCells) = (0, 0);
            foreach (var (b, a) in before.Zip(after))
            {
                a.Tile.ShouldBe(b.Tile);
                var giants = a.Stars.Where(static s => s.Giant).ToArray();
                if (DatasetDegradationExporter.HoldsNucleus(nuclei, a.CellX, a.CellY, TileSize))
                {
                    nucleusCells++;
                    a.Reflection.ShouldBeNull($"cell x{a.CellX} y{a.CellY} holds the listed nucleus");
                    giants.ShouldBeEmpty("at a share of 0 a giant stands only in a reflection nebula");
                    continue;
                }
                withNebula++;
                var nebula = a.Reflection.ShouldNotBeNull($"{a.Tile}: a share of 1");
                nebula.Colour.Length.ShouldBe(3);
                nebula.LevelSigma.ShouldBeGreaterThan(0.0);
                giants.Length.ShouldBe(1, $"{a.Tile}: the nebula's star, in every draw");
                (giants[0].X, giants[0].Y).ShouldBe((nebula.X, nebula.Y), $"{a.Tile}: the giant stands at the nebula's centre");
                var others = a.Stars.Where(static s => !s.Giant).ToArray();
                others.Length.ShouldBe(b.Stars.Length);
                for (var i = 0; i < others.Length; i++)
                {
                    (others[i].X, others[i].Y).ShouldBe((b.Stars[i].X, b.Stars[i].Y), "the other stars keep their places");
                    others[i].Amplitude.ShouldBe(b.Stars[i].Amplitude, "and their brightness");
                }
                var clean = $"tiles/{DatasetTileExporter.Sanitize(a.SessionId)}/x{a.CellX}_y{a.CellY}_{DatasetDegradationExporter.FrameClean}.f16";
                File.ReadAllBytes(Path.Combine(on.OutDir, clean)).SequenceEqual(File.ReadAllBytes(Path.Combine(plain.OutDir, clean)))
                    .ShouldBeFalse($"{clean}: the nebula is in the truth");
            }
            withNebula.ShouldBeGreaterThan(0);
            nucleusCells.ShouldBeGreaterThan(0, "the nucleus cell's branch ran");
        }

        [Fact]
        public async Task CellsMadeAtOnceWriteTheExportTheOneAtATimeLoopWritesByteForByte()
        {
            // The branches a cell takes on the synthetic background (a listed nucleus, burnt cores, reflection nebulae and their
            // giants): the cells made four at a time write the same files, manifests included, as one at a time. (The faint stars
            // need a catalogue this fixture's plate is too small for; the probe exports of #2688 drew them.)
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var list = Path.Combine(_root, "nuclei-at-once.tsv");
            GalaxyNucleusList.Write(list, ["fixture"], [(SessionId, new GalaxyNuclei.Nucleus("NGC 1", 360, 300, 500, 0.5))]);
            var serial = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "cells-one-at-a-time"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 3,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true, KeepNucleiPath: list, BurntCores: 0.5,
                GiantStars: new GiantStarDraw(0.5), ReflectionNebulae: 0.5, CellsAtOnce: 1);
            var atOnce = serial with { OutDir = Path.Combine(_root, "cells-four-at-once"), CellsAtOnce = 4 };
            foreach (var options in new[] { serial, atOnce })
            {
                var errors = new ErrorLines();
                var result = await DatasetDegradationExporter.RunAsync(options, errors, TestContext.Current.CancellationToken);
                result.Failed.ShouldBe(0, string.Join("\n", errors.Lines));
                result.Sessions.ShouldNotBeEmpty();
                result.Sessions[0].Cells.ShouldBeGreaterThan(1, "more than one cell, or nothing ran at once");
            }

            static System.Collections.Generic.Dictionary<string, byte[]> Files(string root)
                => Directory.EnumerateFiles(root, "*", TianWen.Lib.IO.FileEnumeration.Options(recursive: true))
                    .ToDictionary(p => Path.GetRelativePath(root, p).Replace('\\', '/'), File.ReadAllBytes);
            var one = Files(serial.OutDir);
            var four = Files(atOnce.OutDir);
            four.Keys.Order(StringComparer.Ordinal).ShouldBe(one.Keys.Order(StringComparer.Ordinal));
            foreach (var (name, bytes) in one)
            {
                four[name].SequenceEqual(bytes).ShouldBeTrue($"{name} differs between one cell at a time and four at once");
            }
            one.Keys.ShouldContain(DatasetDegradationExporter.InjectionManifestFileName);
        }

        /// <summary>The errors an export logs, so a failed session says why in the assertion.</summary>
        private sealed class ErrorLines : Microsoft.Extensions.Logging.ILogger
        {
            public System.Collections.Generic.List<string> Lines { get; } = [];

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Error;

            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    Lines.Add($"{formatter(state, exception)} {exception}");
                }
            }
        }

        /// <summary>#2824: --max-field-swelling reads a night's drawn width from its field profile, so a night with none (or a Moffat
        /// asked for, which draws no field profile at all) is refused naming the session, the option and the fix; a night whose faint
        /// stars cannot be read is refused too, rather than passed unchecked.</summary>
        [Fact]
        public async Task AFieldSwellingBarOnANightThatCannotBeReadRefusesTheNight()
        {
            var bake = BuildBakeWithHalves();
            var ct = TestContext.Current.CancellationToken;
            var (noProfileRoot, _) = await BuildPlatesStoreAsync(bake, fieldProfile: false);
            var noProfile = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "swelling-no-profile"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: noProfileRoot,
                Profile: StarProfileFamily.Moffat, MaxFieldSwelling: 1.2);
            var errors = new ErrorLines();
            (await DatasetDegradationExporter.RunAsync(noProfile, errors, ct)).Failed.ShouldBe(1);
            var text = string.Join('\n', errors.Lines);
            text.ShouldContain(SessionId);
            text.ShouldContain("--max-field-swelling");
            text.ShouldContain("--profiles-only");

            // With a profile but no faint stars to read it against (the fixture's catalogue has none): refused as unreadable.
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var unreadable = noProfile with { OutDir = Path.Combine(_root, "swelling-unreadable"), PlatesRoot = platesRoot, Profile = StarProfileFamily.Field };
            var unreadableErrors = new ErrorLines();
            (await DatasetDegradationExporter.RunAsync(unreadable, unreadableErrors, ct)).Failed.ShouldBe(1);
            var unreadableText = string.Join('\n', unreadableErrors.Lines);
            unreadableText.ShouldContain(SessionId);
            unreadableText.ShouldContain("--max-field-swelling");
            unreadableText.ShouldContain("too few isolated faint stars");
        }

        [Fact]
        public async Task ReflectionNebulaeAreRefusedWithoutASyntheticBackgroundOrGiantsAndGiantsAtZeroWithoutThem()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var synthetic = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "reflection-refused"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0, Seed: 1,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true);
            var ct = TestContext.Current.CancellationToken;
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { GiantStars = new GiantStarDraw(0.0) }, logger: null, ct));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { ReflectionNebulae = 0.5 }, logger: null, ct));
            await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { SyntheticBackground = false, GiantStars = new GiantStarDraw(0.5), ReflectionNebulae = 0.5 }, logger: null, ct));
            await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await DatasetDegradationExporter.RunAsync(
                synthetic with { GiantStars = new GiantStarDraw(0.5), ReflectionNebulae = 1.5 }, logger: null, ct));
        }

        [Fact]
        public void GiantKeepOutsAreTheBurntCoreTheKeptCoreAndANucleusWithinTheMargin()
        {
            var giants = new GiantStarDraw(0.5);
            var top = giants.MaxTopPx;
            var burnt = new BurntCore(10, 20, 5, 3, 0, 1, 1, 1, 0, ImmutableArray<double>.Empty, ImmutableArray<double>.Empty, 0);
            var core = new KeptCore(30, 40, 2, 4, 0, 0, 1, 1, ImmutableArray<double>.Empty, false);
            // The cell is x 256, y 128, 256 px wide: the first nucleus lies inside, the second exactly on the 64 px margin
            // (kept), the third one pixel past it (dropped).
            var nuclei = ImmutableArray.Create(
                new GalaxyNuclei.Nucleus("A", 300, 200, 500, 0.5),
                new GalaxyNuclei.Nucleus("B", 256 - 64, 128 + 10, 500, 0.5),
                new GalaxyNuclei.Nucleus("C", 256 - 65, 128 + 10, 500, 0.5));

            var discs = DatasetDegradationExporter.GiantKeepOuts(giants, burnt, core, nuclei, 256, 128, 256);

            discs.Count.ShouldBe(4, "burnt, kept and the two nuclei inside the margin; the third is outside it");
            discs[0].ShouldBe((10.0, 20.0, (3.0 * 5) + top));
            discs[1].ShouldBe((30.0, 40.0, (3.0 * 4) + top));
            discs[2].ShouldBe((300.0 - 256, 200.0 - 128, DatasetDegradationExporter.NucleusCellMarginPx + top), "cell-relative centre, margin plus top round");
            discs[3].ShouldBe((-64.0, 10.0, DatasetDegradationExporter.NucleusCellMarginPx + top));

            DatasetDegradationExporter.GiantKeepOuts(giants, null, null, default, 256, 128, 256).ShouldBeEmpty();
            DatasetDegradationExporter.GiantKeepOuts(giants, null, null, ImmutableArray<GalaxyNuclei.Nucleus>.Empty, 256, 128, 256).ShouldBeEmpty();
        }

        [Fact]
        public void HoldsNucleusCountsACellAndItsMarginOnly()
        {
            var nuclei = ImmutableArray.Create(new GalaxyNuclei.Nucleus("NGC 1", 300, 300, 500, 0.5));
            DatasetDegradationExporter.HoldsNucleus(nuclei, 256, 256, 256).ShouldBeTrue("inside");
            DatasetDegradationExporter.HoldsNucleus(nuclei, 0, 0, 256).ShouldBeTrue("44 px past the cell's edge, inside the margin");
            DatasetDegradationExporter.HoldsNucleus(nuclei, 0, 0, 200).ShouldBeFalse("100 px past it, outside the 64 px margin");
            DatasetDegradationExporter.HoldsNucleus(ImmutableArray<GalaxyNuclei.Nucleus>.Empty, 256, 256, 256).ShouldBeFalse();
            DatasetDegradationExporter.HoldsNucleus(default, 256, 256, 256).ShouldBeFalse();
        }

        /// <summary>
        /// #1658: a listed nucleus is put into every synthetic cell that holds it, in the target as in the input, and nothing
        /// else moves: no injected star, no pixel past the largest radius a profile can have, and an export whose list names
        /// another session only is the plain export to the byte.
        /// </summary>
        [Fact]
        public async Task AListedNucleusStandsInASyntheticCellsTargetAndInputAndNothingElseMoves()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var list = NucleusListFor(bake, "nuclei.tsv", SessionId, out var at);
            var elsewhereList = NucleusListFor(bake, "nuclei-elsewhere.tsv", "Another/None/Target/2026-01-02|TestCam|Target|None", out _);
            var plain = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "nuclei-plain"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 1,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SyntheticBackground: true);
            var kept = plain with { OutDir = Path.Combine(_root, "nuclei-kept"), KeepNucleiPath = list };
            var elsewhere = plain with { OutDir = Path.Combine(_root, "nuclei-elsewhere"), KeepNucleiPath = elsewhereList };
            DatasetDegradationExporter.KeepNucleiRefusal(kept).ShouldBeNull();
            foreach (var options in new[] { plain, kept, elsewhere })
            {
                (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }

            var keptInjections = File.ReadAllText(Path.Combine(kept.OutDir, DatasetDegradationExporter.InjectionManifestFileName));
            keptInjections.ShouldBe(File.ReadAllText(Path.Combine(plain.OutDir, DatasetDegradationExporter.InjectionManifestFileName)), "no star moves");
            var tiles = Directory.GetFiles(plain.OutDir, "*.f16", SearchOption.AllDirectories);
            tiles.Length.ShouldBeGreaterThan(0);
            foreach (var tile in tiles)
            {
                File.ReadAllBytes(tile.Replace(plain.OutDir, elsewhere.OutDir))
                    .ShouldBeTheSameBytesAs(File.ReadAllBytes(tile), "a session the list does not name is the plain export's");
            }

            var holding = 0;
            foreach (var row in ReadDegradationRows(plain.OutDir))
            {
                var (cx, cy) = (at.X - row.CellX, at.Y - row.CellY);
                foreach (var tile in new[] { CleanTileOf(row), row.Tile })
                {
                    var (before, near) = TileMeanAndReach(plain.OutDir, tile, cx, cy, GalaxyNuclei.MaxRadiusPx);
                    var (after, _) = TileMeanAndReach(kept.OutDir, tile, cx, cy, GalaxyNuclei.MaxRadiusPx);
                    for (var i = 0; i < before.Length; i++)
                    {
                        if (!near[i])
                        {
                            after[i].ShouldBe(before[i], $"{tile} x{i % TileSize} y{i / TileSize}: past every profile's reach nothing moves");
                        }
                    }
                    if (cx is < 0 or >= TileSize || cy is < 0 or >= TileSize)
                    {
                        continue;
                    }
                    holding++;
                    var noise = MadOf(before);
                    var centre = (cy * TileSize) + cx;
                    (after[centre] - before[centre]).ShouldBeGreaterThan(10f * noise, $"{tile}: the nucleus stands in the cell, the target as the input");
                }
            }
            holding.ShouldBeGreaterThanOrEqualTo(2, "the first cell's clean tile and its draws hold the nucleus");
        }

        /// <summary>
        /// #1658: a listed nucleus is put back into a real pair's plate and its disc counted in the loss mask; the input, the
        /// master's own cell, does not move, nor does any target pixel past the largest radius a profile can have.
        /// </summary>
        [Fact]
        public async Task AListedNucleusIsPutBackIntoARealPairsPlateAndCounted()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var list = NucleusListFor(bake, "nuclei-real.tsv", SessionId, out var at);
            var plain = RealPairOptions(bake, Path.Combine(_root, "real-plain"), platesRoot);
            var kept = plain with { OutDir = Path.Combine(_root, "real-kept"), KeepNucleiPath = list };
            DatasetDegradationExporter.KeepNucleiRefusal(kept).ShouldBeNull();
            (await DatasetDegradationExporter.RunAsync(plain, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            (await DatasetDegradationExporter.RunAsync(kept, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var held = false;
            foreach (var row in ReadDegradationRows(plain.OutDir))
            {
                File.ReadAllBytes(Path.Combine(kept.OutDir, row.Tile))
                    .ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(plain.OutDir, row.Tile)), "the input is the master's own cell");
                var (cx, cy) = (at.X - row.CellX, at.Y - row.CellY);
                var (before, near) = TileMeanAndReach(plain.OutDir, CleanTileOf(row), cx, cy, GalaxyNuclei.MaxRadiusPx);
                var (after, _) = TileMeanAndReach(kept.OutDir, CleanTileOf(row), cx, cy, GalaxyNuclei.MaxRadiusPx);
                var (input, _) = TileMeanAndReach(plain.OutDir, row.Tile, cx, cy, GalaxyNuclei.MaxRadiusPx);
                var keepBefore = ReadKeepMask(plain.OutDir, row.Tile);
                var keepAfter = ReadKeepMask(kept.OutDir, row.Tile);
                for (var i = 0; i < before.Length; i++)
                {
                    if (!near[i])
                    {
                        after[i].ShouldBe(before[i], $"{row.Tile} x{i % TileSize} y{i / TileSize}: past every profile's reach the plate is as it was");
                        keepAfter[i].ShouldBe(keepBefore[i]);
                    }
                }
                if (cx is < 0 or >= TileSize || cy is < 0 or >= TileSize)
                {
                    continue;
                }
                held = true;
                var centre = (cy * TileSize) + cx;
                (input[centre] - before[centre]).ShouldBeGreaterThan(10f * MadOf(before), "the plate lacks the source the master holds");
                after[centre].ShouldBe(input[centre], 0.1f * (input[centre] - before[centre]), "the plate holds it again, near the master's own height");
                keepAfter[centre].ShouldBeTrue("the nucleus's disc counts in the loss");
            }
            held.ShouldBeTrue("the first cell holds the nucleus");
        }

        // A tile's pixel noise: the MAD of neighbouring pixels' differences along its rows, over root two, which the sky's
        // gradient does not reach.
        private static float MadOf(float[] tile)
        {
            var diffs = new float[TileSize * (TileSize - 1)];
            var n = 0;
            for (var y = 0; y < TileSize; y++)
            {
                for (var x = 1; x < TileSize; x++)
                {
                    diffs[n++] = Math.Abs(tile[(y * TileSize) + x] - tile[(y * TileSize) + x - 1]);
                }
            }
            Array.Sort(diffs);
            return Math.Max(1e-4f, 1.4826f * diffs[diffs.Length / 2] / MathF.Sqrt(2f));
        }

        /// <summary>
        /// Real pairs end to end (star-remover-training.md, "Real pairs"): nothing is drawn. A cell's one draw is the tile the
        /// bake itself cut from the master, its clean tile the one a drawn export takes from the plate, and beside the draw
        /// goes its loss mask: 1 inside the plate's subtracted footprint and outside the saturated star's reach, 0 everywhere
        /// else. The rows say so, the export records its mask rule, and no other rule's masks can be written beside them.
        /// </summary>
        [Fact]
        public async Task ARealPairIsTheMastersOwnCellAgainstThePlatesWithItsMaskAndNothingDrawn()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, sites) = await BuildPlatesStoreAsync(bake);
            var options = RealPairOptions(bake, Path.Combine(_root, "real"), platesRoot);
            DatasetDegradationExporter.RealPairsRefusal(options).ShouldBeNull();
            var result = await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(0);
            result.Sessions.Length.ShouldBe(1);

            // The same bake's master tiles as the noise mode writes them (the bytes P0 wrote), and the plate's as a drawn
            // export writes them.
            var masters = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "real-masters"), Draws: 1, CellsPerSession: 0,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration);
            var mastersRun = await DatasetDegradationExporter.RunAsync(masters, logger: null, TestContext.Current.CancellationToken);
            mastersRun.Failed.ShouldBe(0);
            mastersRun.WorstParity.ShouldBe(0.0);
            var drawn = options with { OutDir = Path.Combine(_root, "real-drawn"), RealPairs = false };
            (await DatasetDegradationExporter.RunAsync(drawn, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var rows = ReadDegradationRows(options.OutDir);
            var injections = ReadInjectionRows(options.OutDir);
            rows.Length.ShouldBe(2, "two cells, one draw each");
            injections.Length.ShouldBe(rows.Length);
            var saturated = sites[0];
            var asideInAll = 0;
            foreach (var row in rows)
            {
                row.Mode.ShouldBe(nameof(DatasetDegradationExporter.DegradationMode.Stars));
                row.Frame.ShouldBe(DatasetDegradationExporter.FrameForDraw(0), "a draw's frame name, so the trainer's --prepare reads the export as injected");
                row.Draw.ShouldBe(0);
                row.Placement.ShouldBe(DatasetDegradationExporter.RealPairsLabel);
                row.Profile.ShouldBe(DatasetDegradationExporter.RealPairsLabel);
                row.InjectedStars.ShouldBe(0);
                row.InjectedSaturated.ShouldBe(0);
                row.Stretch.ShouldBe("master");
                row.NoiseAnchor.ShouldBe("master-calibration");
                row.PlateNoiseRatio.ShouldBeNull("the input is the master, so its plane is the master's recorded noise as it is");
                var injection = injections.Single(i => i.Tile == row.Tile);
                injection.Stars.ShouldBeEmpty();
                injection.Placement.ShouldBe(DatasetDegradationExporter.RealPairsLabel);

                File.ReadAllBytes(Path.Combine(options.OutDir, row.Tile))
                    .ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(masters.OutDir, CleanTileOf(row))), "the input is the master's own tile");
                File.ReadAllBytes(Path.Combine(options.OutDir, CleanTileOf(row)))
                    .ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(drawn.OutDir, CleanTileOf(row))), "the target is the plate's tile");
                File.Exists(Path.Combine(options.OutDir, row.SigmaTile.ShouldNotBeNull())).ShouldBeTrue();
                File.Exists(Path.Combine(options.OutDir, DatasetDegradationExporter.SigmaPathFor(CleanTileOf(row)))).ShouldBeTrue();

                var keep = ReadKeepMask(options.OutDir, row.Tile);
                var counted = 0;
                var aside = 0;
                for (var y = 0; y < TileSize; y++)
                {
                    for (var x = 0; x < TileSize; x++)
                    {
                        var fx = x + row.CellX;
                        var fy = y + row.CellY;
                        var nearSaturated = ((fx - saturated.X) * (fx - saturated.X)) + ((fy - saturated.Y) * (fy - saturated.Y))
                            <= RealPairMask.SaturatedReachPx * RealPairMask.SaturatedReachPx;
                        var expected = InFootprint(sites, fx, fy) && !nearSaturated;
                        keep[(y * TileSize) + x].ShouldBe(expected, $"{row.Tile} x{x} y{y}");
                        counted += expected ? 1 : 0;
                        aside += InFootprint(sites, fx, fy) && nearSaturated ? 1 : 0;
                    }
                }
                output.WriteLine($"{row.Tile}: {counted} px counted, {aside} px of the footprint set aside round the saturated star");
                counted.ShouldBeGreaterThan(100, "the cell holds subtracted stars");
                asideInAll += aside;
            }
            asideInAll.ShouldBeGreaterThan(0, "the saturated star's footprint lies in a cell, so the check that it is set aside is not vacuous");

            // The masks are the export's own: its record names the rule, plate-masks writes no other rule beside them and
            // cannot write this one.
            var record = Path.Combine(options.OutDir, StarRemovalMasks.RuleFileName);
            (await File.ReadAllTextAsync(record, TestContext.Current.CancellationToken)).ShouldBe(nameof(StarRemovalMasks.Rule.RealStars));
            (await StarRemovalMasks.RefusalAsync(options.OutDir, StarRemovalMasks.Rule.PlateSources, TestContext.Current.CancellationToken))
                .ShouldNotBeNull().ShouldContain(nameof(StarRemovalMasks.Rule.RealStars));
            (await StarRemovalMasks.RefusalAsync(options.OutDir, StarRemovalMasks.Rule.DrawnStars, TestContext.Current.CancellationToken)).ShouldNotBeNull();
            await Should.ThrowAsync<ArgumentException>(
                async () => await StarRemovalMasks.RunAsync(options.OutDir, StarRemovalMasks.Rule.RealStars, progress: null, TestContext.Current.CancellationToken));

            // One folder holds one rule: drawn stars do not go into a folder of real pairs, nor real pairs into drawn stars',
            // with --force as without it; and the rows there stay as they were.
            foreach (var force in new[] { false, true })
            {
                (await Should.ThrowAsync<InvalidOperationException>(
                    async () => await DatasetDegradationExporter.RunAsync(drawn with { OutDir = options.OutDir, Force = force }, logger: null, TestContext.Current.CancellationToken)))
                    .Message.ShouldContain("is a real-pairs export's");
                (await Should.ThrowAsync<InvalidOperationException>(
                    async () => await DatasetDegradationExporter.RunAsync(options with { OutDir = drawn.OutDir, Force = force }, logger: null, TestContext.Current.CancellationToken)))
                    .Message.ShouldContain("already holds another export's rows");
            }
            ReadDegradationRows(options.OutDir).Length.ShouldBe(rows.Length);
            File.Exists(Path.Combine(drawn.OutDir, StarRemovalMasks.RuleFileName)).ShouldBeFalse("a refused export leaves no record in the other's folder");

            // The same export again skips its session, and the same options make the same bytes.
            var again = await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);
            again.Failed.ShouldBe(0);
            again.Sessions.ShouldBeEmpty("no session is exported again");
            var twin = options with { OutDir = Path.Combine(_root, "real-again") };
            (await DatasetDegradationExporter.RunAsync(twin, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            foreach (var row in rows)
            {
                foreach (var file in new[] { row.Tile, CleanTileOf(row), row.SigmaTile!, StarRemovalMasks.KeepPathFor(row.Tile) })
                {
                    File.ReadAllBytes(Path.Combine(twin.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(options.OutDir, file)));
                }
            }
        }

        /// <summary>
        /// A cell where the plate's builder subtracted nothing a real pair may count has no pixel for the loss, so it is not
        /// exported: here the only subtracted star lies in the first cell and outside the second.
        /// </summary>
        [Fact]
        public async Task ARealPairsCellWithNoCountedPixelIsLeftOut()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var platesDir = Path.Combine(platesRoot, "plates");
            var slug = DatasetTileExporter.Sanitize(SessionId);
            // One unsaturated star at (60, 30): inside the cell at the origin, left of and above the cell at (128, 64).
            (double X, double Y)[] only = [(60.0, 30.0)];
            await StarlessCatalogue.WriteAsync(StarlessCatalogue.PathFor(platesDir, slug),
                [new FittedStar(60f, 30f, 20f, 800f, 1f, 1000f, 5f, StarFitOutcome.Subtracted, false, false,
                    float.NaN, float.NaN, false, float.NaN, StarFitModel.Moffat, [800f, 640f, 480f])],
                TestContext.Current.CancellationToken);
            WriteSubtractedFootprint(platesDir, slug, only);

            var options = RealPairOptions(bake, Path.Combine(_root, "real-one-cell"), platesRoot);
            var result = await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(0);
            result.Sessions.Single().Cells.ShouldBe(1);

            var row = ReadDegradationRows(options.OutDir).ShouldHaveSingleItem();
            (row.CellX, row.CellY).ShouldBe((0, 0));
            ReadKeepMask(options.OutDir, row.Tile).Count(static k => k).ShouldBeGreaterThan(80, "a disc of 6 px");
            Directory.GetFiles(Path.Combine(options.OutDir, "tiles", slug)).Select(Path.GetFileName)
                .ShouldAllBe(name => name!.StartsWith("x0_y0_", StringComparison.Ordinal), "nothing of the cell left out is written");
        }

        /// <summary>
        /// A real pair has one draw and draws nothing, so more draws, another mode, a missing footprint and every option that
        /// shapes a drawn star, a background or the noise are refused by name before anything is silently ignored.
        /// </summary>
        [Fact]
        public async Task RealPairsRefuseWhatHasNothingToActOn()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = RealPairOptions(bake, Path.Combine(_root, "real-refused"), platesRoot);

            DatasetDegradationExporter.RealPairsRefusal(options with { RealPairs = false, Draws = 4, BrightMeasured = true }).ShouldBeNull("nothing is asked of a drawn export");
            DatasetDegradationExporter.RealPairsRefusal(options with { Draws = 2 }).ShouldNotBeNull().ShouldContain("one draw");
            DatasetDegradationExporter.RealPairsRefusal(options with { Mode = DatasetDegradationExporter.DegradationMode.Noise }).ShouldNotBeNull().ShouldContain("Stars-mode");
            (string Name, DatasetDegradationExporter.Options With)[] drawn =
            [
                (nameof(DatasetDegradationExporter.Options.SyntheticBackground), options with { SyntheticBackground = true }),
                (nameof(DatasetDegradationExporter.Options.BrightKnotsWide), options with { BrightKnotsWide = true }),
                (nameof(DatasetDegradationExporter.Options.NebulaKnots), options with { NebulaKnots = true }),
                (nameof(DatasetDegradationExporter.Options.Steering), options with { Steering = new SyntheticBackground.Steering(0.5, 2.0) }),
                (nameof(DatasetDegradationExporter.Options.SaturatedFraction), options with { SaturatedFraction = 1.0 }),
                (nameof(DatasetDegradationExporter.Options.PsfStorePath), options with { PsfStorePath = "psf-sessions.jsonl" }),
                (nameof(DatasetDegradationExporter.Options.NoiseScale), options with { NoiseScale = 2.0 }),
                (nameof(DatasetDegradationExporter.Options.Placement), options with { Placement = InjectionPlacement.AtSite }),
                (nameof(DatasetDegradationExporter.Options.Profile), options with { Profile = StarProfileFamily.Gaussian }),
                (nameof(DatasetDegradationExporter.Options.MeasureInjection), options with { MeasureInjection = true }),
                (nameof(DatasetDegradationExporter.Options.StarLobes), options with { StarLobes = true }),
                (nameof(DatasetDegradationExporter.Options.StarSubs), options with { StarSubs = true }),
                (nameof(DatasetDegradationExporter.Options.ChannelRelationSessions), options with { ChannelRelationSessions = [SessionId] }),
                (nameof(DatasetDegradationExporter.Options.StarShapesPath), options with { StarShapesPath = "shapes.jsonl" }),
                (nameof(DatasetDegradationExporter.Options.ChannelWingCut), options with { ChannelWingCut = 0.5 }),
                (nameof(DatasetDegradationExporter.Options.ClampWingRelations), options with { ClampWingRelations = true }),
                (nameof(DatasetDegradationExporter.Options.OuterHaloPath), options with { OuterHaloPath = "halo-profiles.json" }),
                (nameof(DatasetDegradationExporter.Options.ChromaticWidthRatio), options with { ChromaticWidthRatio = 1.2 }),
                (nameof(DatasetDegradationExporter.Options.SaturatedAtOwnShare), options with { SaturatedAtOwnShare = true }),
                (nameof(DatasetDegradationExporter.Options.SaturatedMeasured), options with { SaturatedMeasured = true }),
                (nameof(DatasetDegradationExporter.Options.BrightMeasured), options with { BrightMeasured = true }),
                (nameof(DatasetDegradationExporter.Options.SaturatedByLevel), options with { SaturatedByLevel = true }),
                (nameof(DatasetDegradationExporter.Options.HaloOverPlate), options with { HaloOverPlate = true }),
                (nameof(DatasetDegradationExporter.Options.StarBeta), options with { StarBeta = 3.0 }),
                (nameof(DatasetDegradationExporter.Options.StarBetaDraw), options with { StarBetaDraw = new StarBetaDraw(0.5, 2.0, 6.0, 1.0) }),
                (nameof(DatasetDegradationExporter.Options.StarWidthSpread), options with { StarWidthSpread = new StarWidthSpread(0.12, 1.4) }),
                (nameof(DatasetDegradationExporter.Options.MaxFieldSwelling), options with { MaxFieldSwelling = 1.1 }),
                (nameof(DatasetDegradationExporter.Options.StarBetaFromPhotos), options with { StarBetaFromPhotos = true }),
                (nameof(DatasetDegradationExporter.Options.ColoursFromBright), options with { ColoursFromBright = true }),
                (nameof(DatasetDegradationExporter.Options.GiantStars), options with { GiantStars = new GiantStarDraw(0.5) }),
                (nameof(DatasetDegradationExporter.Options.KeptCores), options with { KeptCores = true }),
                (nameof(DatasetDegradationExporter.Options.BurntCores), options with { BurntCores = 0.15 }),
                (nameof(DatasetDegradationExporter.Options.SyntheticGalaxies), options with { SyntheticGalaxies = 0.15 }),
                (nameof(DatasetDegradationExporter.Options.ReflectionThroughPsf), options with { ReflectionThroughPsf = true }),
                (nameof(DatasetDegradationExporter.Options.FaintStarFloor), options with { FaintStarFloor = 3.0 }),
                (nameof(DatasetDegradationExporter.Options.ChannelNoiseCorrelation), options with { ChannelNoiseCorrelation = true }),
                (nameof(DatasetDegradationExporter.Options.ChannelNoiseStructure), options with { ChannelNoiseStructure = true }),
                (nameof(DatasetDegradationExporter.Options.NoiseAsRecorded), options with { NoiseAsRecorded = true }),
                (nameof(DatasetDegradationExporter.Options.SpikesByOptics), options with { SpikesByOptics = true }),
                (nameof(DatasetDegradationExporter.Options.GiantsListedBySize), options with { GiantsListedBySize = true }),
                (nameof(DatasetDegradationExporter.Options.BurntCoreStar), options with { BurntCoreStar = true }),
                (nameof(DatasetDegradationExporter.Options.Shape), options with { Shape = DatasetDegradationExporter.NoiseShape.Warped }),
            ];
            foreach (var (name, with) in drawn)
            {
                DatasetDegradationExporter.RealPairsRefusal(with).ShouldNotBeNull(name).ShouldContain(name);
            }
            // The stretch and the black point are the pair's own domain, not something drawn.
            DatasetDegradationExporter.RealPairsRefusal(options with { StretchFromMaster = false, BlackPointSigma = 40 }).ShouldBeNull();

            (await Should.ThrowAsync<ArgumentException>(
                async () => await DatasetDegradationExporter.RunAsync(options with { Draws = 2 }, logger: null, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("one draw");
            Directory.Exists(options.OutDir).ShouldBeFalse("refused before anything is written");

            // Without the plate's subtracted footprint there is nothing a real pair may count: the session fails and says why.
            var platesDir = Path.Combine(platesRoot, "plates");
            var slug = DatasetTileExporter.Sanitize(SessionId);
            var footprintPath = StarlessMasks.SubtractedPathFor(platesDir, slug);
            var footprint = await File.ReadAllBytesAsync(footprintPath, TestContext.Current.CancellationToken);
            File.Delete(footprintPath);
            var result = await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(1);
            result.Sessions.ShouldBeEmpty();

            // That run wrote no row, but the folder is a real-pairs export's from its first moment: drawn stars are refused
            // there, with --force as without it, so no drawn row can come to stand under the real pairs' mask record; and
            // the real-pairs export itself runs there again once the plate has its footprint.
            File.Exists(Path.Combine(options.OutDir, DatasetDegradationExporter.DegradationManifestFileName)).ShouldBeFalse("the failed run left no row");
            (await File.ReadAllTextAsync(Path.Combine(options.OutDir, StarRemovalMasks.RuleFileName), TestContext.Current.CancellationToken))
                .ShouldBe(nameof(StarRemovalMasks.Rule.RealStars));
            foreach (var force in new[] { false, true })
            {
                (await Should.ThrowAsync<InvalidOperationException>(
                    async () => await DatasetDegradationExporter.RunAsync(options with { RealPairs = false, Force = force }, logger: null, TestContext.Current.CancellationToken)))
                    .Message.ShouldContain("is a real-pairs export's");
            }
            // A noise or blur export writes the same tile names and manifests, so the folder is refused to them as well.
            foreach (var mode in new[] { DatasetDegradationExporter.DegradationMode.Noise, DatasetDegradationExporter.DegradationMode.Blur })
            {
                (await Should.ThrowAsync<InvalidOperationException>(
                    async () => await DatasetDegradationExporter.RunAsync(options with { RealPairs = false, Mode = mode, Force = true }, logger: null, TestContext.Current.CancellationToken)))
                    .Message.ShouldContain("is a real-pairs export's");
            }
            File.Exists(Path.Combine(options.OutDir, DatasetDegradationExporter.DegradationManifestFileName)).ShouldBeFalse("the refused drawn export wrote no row");
            await File.WriteAllBytesAsync(footprintPath, footprint, TestContext.Current.CancellationToken);
            var retried = await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken);
            retried.Failed.ShouldBe(0);
            retried.Sessions.Length.ShouldBe(1);
        }

        /// <summary>
        /// A real pair draws no star, so it reads no PSF store: its one width is the plate's own field profile's. A bake
        /// without the store exports real pairs, the same bytes as with it, where a drawn export is refused.
        /// </summary>
        [Fact]
        public async Task RealPairsNeedNoPsfStore()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var with = RealPairOptions(bake, Path.Combine(_root, "real-with-psf"), platesRoot);
            (await DatasetDegradationExporter.RunAsync(with, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            File.Delete(Path.Combine(bake, "stats", DatasetPsfStore.FileName));
            var without = with with { OutDir = Path.Combine(_root, "real-without-psf") };
            var result = await DatasetDegradationExporter.RunAsync(without, logger: null, TestContext.Current.CancellationToken);
            result.Failed.ShouldBe(0);
            result.Sessions.Length.ShouldBe(1);
            var rows = ReadDegradationRows(without.OutDir);
            rows.Length.ShouldBe(2);
            foreach (var row in rows)
            {
                foreach (var file in new[] { row.Tile, CleanTileOf(row), row.SigmaTile!, StarRemovalMasks.KeepPathFor(row.Tile) })
                {
                    File.ReadAllBytes(Path.Combine(without.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(with.OutDir, file)));
                }
            }

            await Should.ThrowAsync<FileNotFoundException>(async () => await DatasetDegradationExporter.RunAsync(
                with with { OutDir = Path.Combine(_root, "drawn-without-psf"), RealPairs = false }, logger: null, TestContext.Current.CancellationToken));

            // A real-pairs run that cannot start (no plates store to open) leaves no record: its folder is nobody's yet,
            // and a drawn export may take it.
            var neverStarted = with with { OutDir = Path.Combine(_root, "real-never-started"), PlatesRoot = Path.Combine(_root, "no-such-store") };
            await Should.ThrowAsync<DirectoryNotFoundException>(
                async () => await DatasetDegradationExporter.RunAsync(neverStarted, logger: null, TestContext.Current.CancellationToken));
            File.Exists(Path.Combine(neverStarted.OutDir, StarRemovalMasks.RuleFileName)).ShouldBeFalse();
            DatasetDegradationExporter.RealPairsFolderRefusal(neverStarted.OutDir, realPairs: false, holdsRows: false).ShouldBeNull();
        }

        /// <summary>The fixture's sky as a plate FITS file, with a flat disc left in it where <paramref name="top"/> is given (a plate
        /// that kept a clipped star's core).</summary>
        private static void WriteSkyPlate(string path, (float X, float Y, float R)? top)
        {
            var planes = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                var p = new float[H, W];
                for (var y = 0; y < H; y++)
                {
                    for (var x = 0; x < W; x++)
                    {
                        p[y, x] = 900f + (c * 120f) + (140f * x / (W - 1)) + (60f * y / (H - 1));
                        if (top is { } t && ((x - t.X) * (x - t.X)) + ((y - t.Y) * (y - t.Y)) <= t.R * t.R)
                        {
                            p[y, x] = 60000f;
                        }
                    }
                }
                planes[c] = p;
            }
            var plate = new Image(planes, BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
            plate.WriteToFitsFile(path);
            plate.Release();
        }

        /// <summary>
        /// A starless-plates store for the halves bake, as <c>tianwen dataset starless-plates</c> lays one out, and the
        /// master's per-channel PSF in the bake's store. The plate is the fixture's sky without its stars; the catalogue
        /// holds thirteen subtracted Moffat stars spread over the frame, one of them saturated on the master's brightest
        /// pixel, each below the significance an elongation is measured at. Beside the plate, unless
        /// <paramref name="fieldProfile"/> is false, the builder's field profile: a Moffat of <see cref="FieldFwhm"/> at
        /// <see cref="FieldBeta"/>, deliberately not the PSF store's, and a short halo table.
        /// </summary>
        private async Task<(string Root, (double X, double Y)[] Sites)> BuildPlatesStoreAsync(
            string bake, PsfProfileFit.Result?[]? profiles = null, bool fieldProfile = true, (float X, float Y)[]? sharedStars = null,
            (float X, float Y, float R)? plateKeepsTop = null, string sessionId = SessionId)
        {
            var root = Path.Combine(_root, "plates-store");
            var platesDir = Path.Combine(root, "plates");
            Directory.CreateDirectory(platesDir);
            var slug = DatasetTileExporter.Sanitize(sessionId);
            WriteSkyPlate(Path.Combine(platesDir, slug + "_plate.fits"), plateKeepsTop);

            RetainedMasterStore.TryRead(bake, sessionId, out var master, logger: null).ShouldBeTrue();
            var red = master.GetChannelSpan(0);
            var brightest = 0;
            for (var i = 1; i < red.Length; i++)
            {
                if (red[i] > red[brightest])
                {
                    brightest = i;
                }
            }
            master.Release();
            var saturated = (X: (double)(brightest % W), Y: (double)(brightest / W));

            var rng = new Random(21);
            var sites = new System.Collections.Generic.List<(double X, double Y)>();
            var stars = ImmutableArray.CreateBuilder<FittedStar>();
            if (sharedStars is null)
            {
                sites.Add(saturated);
                // Saturated in red alone, as the master's brightest pixel is (each channel's stars are its own in this fixture):
                // green and blue carry the faint wing amplitude of a channel the star did not clip, so they take no clip.
                stars.Add(new FittedStar((float)saturated.X, (float)saturated.Y, 20f, 30000f, 1f, 1000f, 5f, StarFitOutcome.Subtracted, true, false,
                    float.NaN, float.NaN, false, float.NaN, StarFitModel.Moffat, [30000f, 5f, 5f]));
            }
            else
            {
                // The bright scene's catalogue: every star unsaturated, round and significant, on the master's own sites.
                foreach (var (sx, sy) in sharedStars)
                {
                    sites.Add((sx, sy));
                    stars.Add(new FittedStar(sx, sy, 200f, SharedStarAmplitude, 1f, 1000f, 5f, StarFitOutcome.Subtracted, false, false,
                        float.NaN, float.NaN, false, float.NaN, StarFitModel.Moffat, [SharedStarAmplitude, SharedStarAmplitude, SharedStarAmplitude]));
                }
            }
            while (sharedStars is null && sites.Count < 13)
            {
                // Two decimals, as the catalogue stores a position.
                var x = Math.Round(10 + (rng.NextDouble() * (W - 20)), 2);
                var y = Math.Round(10 + (rng.NextDouble() * (H - 20)), 2);
                if (sites.Any(s => ((s.X - x) * (s.X - x)) + ((s.Y - y) * (s.Y - y)) < 20.0 * 20.0))
                {
                    continue;
                }
                var amplitude = (float)(150 + (rng.NextDouble() * 1850));
                sites.Add((x, y));
                stars.Add(new FittedStar((float)x, (float)y, 20f, amplitude, 1f, 1000f, 5f, StarFitOutcome.Subtracted, false, false,
                    float.NaN, float.NaN, false, float.NaN, StarFitModel.Moffat, [amplitude, 0.8f * amplitude, 0.6f * amplitude]));
            }
            await StarlessCatalogue.WriteAsync(StarlessCatalogue.PathFor(platesDir, slug), stars.ToImmutable(), TestContext.Current.CancellationToken);
            WriteSubtractedFootprint(platesDir, slug, [.. sites]);
            if (fieldProfile)
            {
                var alpha = MoffatPsf.AlphaFor(FieldFwhm, FieldBeta);
                var channel = new FieldChannelProfile(alpha, FieldBeta, alpha, [.. Enumerable.Range(0, 24).Select(static b => (float)(0.01 * Math.Exp(-b / 8.0)))]);
                await StarlessFieldProfile.WriteAsync(StarlessFieldProfile.PathFor(platesDir, slug),
                    new StarlessFieldProfile([channel, channel, channel], channel), TestContext.Current.CancellationToken);
            }

            var profile = new PsfProfileFit.Result(PlateFwhm, 3.0, 0.01, 0.02, 10);
            Directory.CreateDirectory(Path.Combine(bake, "stats"));
            await DatasetPsfStore.AppendAsync(Path.Combine(bake, "stats", DatasetPsfStore.FileName),
                new DatasetPsfNoiseReport.SessionPsf(sessionId, "TestCam", [], [], [], 0.0, null, MasterProfiles: profiles ?? [profile, profile, profile]),
                TestContext.Current.CancellationToken);
            return (root, [.. sites]);
        }

        /// <summary>
        /// R15's context export at R15's numbers (a 1024 px window, 4 times down): beside every draw its context
        /// (<c>.ctx.f16</c>, the draw's three channels of 256 x 256) and its context plane (<c>.ctx.sigma.f16</c>, 256 x 256), the
        /// clean tile none; each draw's manifest row says the window and the downsampling and every other row says nothing of
        /// them. The fixture's cells lie on the 4 px grid, so each tile sits in context pixels 96 to 159, and there the context is
        /// the tile's own block mean, and the context plane the tile's plane's away from the tile's edge, where the tile's plane
        /// meets its edge and the window's does not.
        /// </summary>
        [Fact]
        public async Task AContextExportWritesEachDrawsContextAndPlaneAtTheirSizesAndTheTileIsInTheirMiddle()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "context"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 5,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SyntheticBackground: true,
                ContextPx: 1024, ContextDown: 4);
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var manifestLines = File.ReadAllLines(Path.Combine(options.OutDir, DatasetTileExporter.ManifestFileName)).Where(static l => l.Length > 0).ToArray();
            var manifest = manifestLines.Select(static l => JsonSerializer.Deserialize<DatasetTileExporter.TileManifestRow>(l, ManifestJson)!).ToArray();
            manifest.Length.ShouldBe(6, "two cells, a clean tile and two draws each");
            foreach (var (line, row) in manifestLines.Zip(manifest))
            {
                var ctxPath = Path.Combine(options.OutDir, DatasetDegradationExporter.ContextPathFor(row.Tile));
                if (row.Frame == DatasetDegradationExporter.FrameClean)
                {
                    row.ContextPx.ShouldBeNull();
                    row.ContextDown.ShouldBeNull();
                    line.ShouldNotContain("Context", Case.Sensitive, "a row with no context is the bytes it always was");
                    File.Exists(ctxPath).ShouldBeFalse("a target gets no context");
                    continue;
                }
                row.ContextPx.ShouldBe(1024);
                row.ContextDown.ShouldBe(4);
                (row.CellX % 4, row.CellY % 4).ShouldBe((0, 0), "the fixture's cells lie on the 4 px grid");
                new FileInfo(ctxPath).Length.ShouldBe(3L * 256 * 256 * 2);
                new FileInfo(Path.Combine(options.OutDir, DatasetDegradationExporter.ContextSigmaPathFor(row.Tile))).Length.ShouldBe(256L * 256 * 2);

                var tile = ReadTileChannels(options.OutDir, row.Tile);
                var context = ReadTileChannels(options.OutDir, DatasetDegradationExporter.ContextPathFor(row.Tile));
                var worst = 0.0;
                for (var c = 0; c < 3; c++)
                {
                    for (var i = 0; i < 64; i++)
                    {
                        for (var j = 0; j < 64; j++)
                        {
                            var mean = BlockMeanOf(tile[c], i, j);
                            worst = Math.Max(worst, Math.Abs(mean - context[c][((96 + i) * TileSize) + 96 + j]));
                        }
                    }
                }
                var sigma = ReadTile(options.OutDir, DatasetDegradationExporter.SigmaPathFor(row.Tile));
                var contextSigma = ReadTile(options.OutDir, DatasetDegradationExporter.ContextSigmaPathFor(row.Tile));
                var worstPlane = 0.0;
                for (var i = 5; i < 59; i++)
                {
                    for (var j = 5; j < 59; j++)
                    {
                        var mean = BlockMeanOf(sigma, i, j);
                        worstPlane = Math.Max(worstPlane, Math.Abs(mean - contextSigma[((96 + i) * TileSize) + 96 + j]) / mean);
                    }
                }
                output.WriteLine($"{row.Tile}: the context against the tile's block mean within {worst:E2}, the context plane against the tile plane's within {worstPlane:P3}");
                worst.ShouldBeLessThan(2e-3, "the context over the tile is the tile's block mean, to the fp16 both are stored in");
                worstPlane.ShouldBeLessThan(0.01, "the context plane over the tile's inside is the tile's plane's block mean");
            }
            // Each draw's context is its own (its stars and its noise), never one per cell.
            foreach (var cell in manifest.Where(static r => r.Frame != DatasetDegradationExporter.FrameClean).GroupBy(static r => (r.CellX, r.CellY)))
            {
                var contexts = cell.Select(r => File.ReadAllBytes(Path.Combine(options.OutDir, DatasetDegradationExporter.ContextPathFor(r.Tile)))).ToArray();
                contexts.Length.ShouldBe(2);
                contexts[0].AsSpan().SequenceEqual(contexts[1]).ShouldBeFalse($"cell {cell.Key}: two draws, two contexts");
            }

            // One folder holds one context rule, with --force as without it.
            (await Should.ThrowAsync<InvalidOperationException>(async () => await DatasetDegradationExporter.RunAsync(
                options with { ContextPx = null, ContextDown = null, Force = true }, logger: null, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("one folder holds one rule");
        }

        /// <summary>
        /// A tile and its context are one draw: at full resolution (a 512 px window, once down) the context IS the window, and the
        /// tile is its middle (context pixels 128 to 383) to the stored value, every channel of every draw.
        /// </summary>
        [Fact]
        public async Task ADrawsTileIsTheMiddleOfItsWindowToTheStoredValue()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "context-full"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 9,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, GiantStars: new GiantStarDraw(1.0), ContextPx: 512, ContextDown: 1);
            (await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);

            var rows = ReadDegradationRows(options.OutDir);
            rows.Length.ShouldBe(4);
            foreach (var row in rows)
            {
                var bytes = File.ReadAllBytes(Path.Combine(options.OutDir, DatasetDegradationExporter.ContextPathFor(row.Tile)));
                bytes.Length.ShouldBe(3 * 512 * 512 * 2);
                var tile = ReadTileChannels(options.OutDir, row.Tile);
                var differ = 0;
                for (var c = 0; c < 3; c++)
                {
                    for (var y = 0; y < TileSize; y++)
                    {
                        for (var x = 0; x < TileSize; x++)
                        {
                            var fromContext = (float)BitConverter.ToHalf(bytes, ((c * 512 * 512) + ((128 + y) * 512) + 128 + x) * 2);
                            if (fromContext != tile[c][(y * TileSize) + x])
                            {
                                differ++;
                            }
                        }
                    }
                }
                differ.ShouldBe(0, row.Tile);
            }
            // Every giant is recorded, the stars in the tile's coordinates as a tile drawn alone records them.
            foreach (var injection in ReadInjectionRows(options.OutDir))
            {
                injection.Stars.Count(static s => s.Giant).ShouldBeLessThanOrEqualTo(1);
                injection.Stars.Where(static s => !s.Giant).ShouldAllBe(s => s.X >= -DatasetDegradationExporter.InjectionMarginPx
                    && s.X < TileSize + DatasetDegradationExporter.InjectionMarginPx && s.Y >= -DatasetDegradationExporter.InjectionMarginPx
                    && s.Y < TileSize + DatasetDegradationExporter.InjectionMarginPx);
            }
        }

        /// <summary>
        /// The context path drawn over a window that is the tile itself (the tile's own size, once down, no margin) is the export
        /// without the option: every tile, plane, degradation row and injection row to the byte, on a background holding every
        /// source a synthetic cell draws (kept cores, galaxies, burnt cores, reflection nebulae, giants). The context is then the
        /// tile and its plane the tile's plane, and the manifest rows differ only in the two fields the draws gain.
        /// </summary>
        [Fact]
        public async Task AContextThatIsTheTileItselfDrawsTheExportWithoutIt()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            WriteNebulaPlate(platesRoot, cx: 192, cy: 160, sigma: 30.0, [2000.0, 870.0, 760.0]);
            var without = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "context-off"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 2, CellsPerSession: 0, Seed: 3,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SaturatedFraction: 1.0,
                SyntheticBackground: true, NoiseAsRecorded: true, KeptCores: true, BurntCores: 1.0, GiantStars: new GiantStarDraw(0.5),
                ReflectionNebulae: 1.0, SyntheticGalaxies: 0.5);
            var tiled = without with { OutDir = Path.Combine(_root, "context-tile"), ContextPx = TileSize, ContextDown = 1, ContextMarginPx = 0 };
            foreach (var run in new[] { without, tiled })
            {
                (await DatasetDegradationExporter.RunAsync(run, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
            }

            var files = Directory.GetFiles(without.OutDir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(without.OutDir, f)).Order(StringComparer.Ordinal).ToArray();
            var tiledFiles = Directory.GetFiles(tiled.OutDir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(tiled.OutDir, f)).Order(StringComparer.Ordinal).ToArray();
            tiledFiles.Where(static f => !f.Contains(".ctx.", StringComparison.Ordinal)).ShouldBe(files);
            tiledFiles.Count(static f => f.Contains(".ctx.", StringComparison.Ordinal)).ShouldBe(2 * ReadDegradationRows(without.OutDir).Length);
            var injections = ReadInjectionRows(without.OutDir);
            injections.ShouldContain(static r => r.Galaxy != null || r.Core != null || r.Burnt != null || r.Reflection != null,
                "the seed draws sources beside the stars, so their record is compared too");
            foreach (var file in files.Where(static f => !f.EndsWith(DatasetTileExporter.ManifestFileName, StringComparison.Ordinal)))
            {
                File.ReadAllBytes(Path.Combine(tiled.OutDir, file)).ShouldBeTheSameBytesAs(File.ReadAllBytes(Path.Combine(without.OutDir, file)), file);
            }
            var before = File.ReadAllLines(Path.Combine(without.OutDir, DatasetTileExporter.ManifestFileName));
            var after = File.ReadAllLines(Path.Combine(tiled.OutDir, DatasetTileExporter.ManifestFileName));
            after.Length.ShouldBe(before.Length);
            foreach (var (b, a) in before.Zip(after))
            {
                var row = JsonSerializer.Deserialize<DatasetTileExporter.TileManifestRow>(a, ManifestJson)!;
                if (row.Frame == DatasetDegradationExporter.FrameClean)
                {
                    a.ShouldBe(b);
                    continue;
                }
                row.ContextPx.ShouldBe(TileSize);
                row.ContextDown.ShouldBe(1);
                JsonSerializer.Serialize(row with { ContextPx = null, ContextDown = null }, ManifestJson)
                    .ShouldBe(JsonSerializer.Serialize(JsonSerializer.Deserialize<DatasetTileExporter.TileManifestRow>(b, ManifestJson)!, ManifestJson));

                var tile = ReadTileChannels(tiled.OutDir, row.Tile);
                var context = ReadTileChannels(tiled.OutDir, DatasetDegradationExporter.ContextPathFor(row.Tile));
                for (var c = 0; c < 3; c++)
                {
                    context[c].AsSpan().SequenceEqual(tile[c])
                        .ShouldBeTrue($"{row.Tile} channel {c}: a context of one pixel a block over the tile's own window is the tile");
                }
                ReadTile(tiled.OutDir, DatasetDegradationExporter.ContextSigmaPathFor(row.Tile)).AsSpan()
                    .SequenceEqual(ReadTile(tiled.OutDir, DatasetDegradationExporter.SigmaPathFor(row.Tile)))
                    .ShouldBeTrue($"{row.Tile}: and its plane the tile's");
            }
        }

        /// <summary>
        /// With R15's context every source a cell draws once lands where a tile drawn alone puts it, from the same numbers, in the
        /// tile's coordinates: the kept core, the galaxy, the reflection nebula and its giant, a plain giant, and the burnt core's
        /// own numbers; and the tile's own stars (the extra saturated star with them) and faint stars are the export without the
        /// option's, every field. What the window draws as a whole is another draw of the same statistics (the background's
        /// texture, its knots and the noise), so what reads the background at a source's place may differ: a kept core's, a
        /// galaxy's and a nebula's brightness under their ceilings, a giant's height over its ground, and the burnt core's centre,
        /// which stands on the brightest smoothed nebula (held here to the fixture's broad nebula, alone and with the context: on
        /// its flat top the texture moves the brightest pixel, by 6 and 14 px on seed 2).
        /// </summary>
        [Fact]
        [Trait("Category", "Heavy")] // 42 s on the development machine: three seeds' context exports at R15's 1,088 px draw
        public async Task AContextPlacesEverySourceACellDrawsOnceWhereATileDrawnAloneDoes()
            => await PlacedAsInATileAloneAsync("placed",
                (bake, platesRoot, seed) => new DatasetDegradationExporter.Options(bake, "", Mode: DatasetDegradationExporter.DegradationMode.Stars,
                    Draws: 2, CellsPerSession: 0, Seed: seed, NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration,
                    PlatesRoot: platesRoot, SaturatedFraction: 1.0, SyntheticBackground: true, NoiseAsRecorded: true, KeptCores: true,
                    BurntCores: 1.0, GiantStars: new GiantStarDraw(0.5), ReflectionNebulae: 1.0, SyntheticGalaxies: 0.5),
                ["burnt", "core", "galaxy", "giant", "reflection"]);

        /// <summary>
        /// #2699's bright stars under R15's context, placed as a tile drawn alone places them: the session's spikes on the tile's own
        /// saturated stars (every field of their rows), a giant with its chromatic aureole, pedestal and spikes (the same looks from
        /// the same numbers), and a reflection nebula lit from off its star (the same centre and the same place its light falls
        /// from), its wide colour with it. A giant on plain ground stands at the faintest of its tries, which reads the ground, so
        /// with the window's texture it can stand at another of the same tries; it stays on plain ground, off the fixture's nebula.
        /// </summary>
        [Fact]
        [Trait("Category", "Heavy")] // several seeds' context exports at R15's 1,088 px draw
        public async Task AContextPlacesR14sBrightStarsWhereATileDrawnAloneDoes()
            => await PlacedAsInATileAloneAsync("placed-r14",
                (bake, platesRoot, seed) => new DatasetDegradationExporter.Options(bake, "", Mode: DatasetDegradationExporter.DegradationMode.Stars,
                    Draws: 2, CellsPerSession: 0, Seed: seed, NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration,
                    PlatesRoot: platesRoot, SaturatedFraction: 1.0, SyntheticBackground: true, NoiseAsRecorded: true,
                    GiantStars: new GiantStarDraw(0.5) { OnFaintestBackground = true, Chromatic = true, Pedestal = true },
                    ReflectionNebulae: 0.5, ReflectionOffset: (0.5, 2.0), ReflectionWideColour: true, StarSpikes: true, StarSpikeAngleDeg: 30.0),
                ["giant", "giant-on-plain", "giant-spikes", "offset", "pedestal", "reflection", "spikes"]);

        /// <summary>
        /// #2739: the star beside a burnt core under R15's context is placed in the tile as a tile drawn alone places it: the same
        /// shape, clips, spikes and place, off the core, from its own streams.
        /// </summary>
        [Fact]
        [Trait("Category", "Heavy")] // context exports at R15's 1,088 px draw
        public async Task AContextPlacesTheStarBesideABurntCoreWhereATileDrawnAloneDoes()
        {
            var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
            await PlacedAsInATileAloneAsync("placed-beside",
                (bake, platesRoot, seed) => new DatasetDegradationExporter.Options(bake, "", Mode: DatasetDegradationExporter.DegradationMode.Stars,
                    Draws: 2, CellsPerSession: 0, Seed: seed, NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration,
                    PlatesRoot: platesRoot, SaturatedFraction: 1.0, SyntheticBackground: true, NoiseAsRecorded: true,
                    BurntCores: 1.0, GiantStars: new GiantStarDraw(0.5), SpikesByOptics: true, Catalogue: true, CatalogueDb: db,
                    GiantsListedBySize: true, BurntCoreStar: true),
                ["burnt", "beside"]);
        }

        /// <summary>
        /// The export of <paramref name="optionsFor"/>'s options for each seed from 1, with and without R15's context, compared row by
        /// row until the seeds compared hold every source in <paramref name="all"/> (the two tests above say what must agree).
        /// </summary>
        private async Task PlacedAsInATileAloneAsync(string name, Func<string, string, int, DatasetDegradationExporter.Options> optionsFor, string[] all)
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            WriteNebulaPlate(platesRoot, cx: 192, cy: 160, sigma: 30.0, [2000.0, 870.0, 760.0]);
            var covered = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            var compared = 0;
            for (var seed = 1; seed <= 40 && covered.Count < all.Length; seed++)
            {
                var plain = optionsFor(bake, platesRoot, seed) with { OutDir = Path.Combine(_root, $"{name}-plain-{seed}") };
                (await DatasetDegradationExporter.RunAsync(plain, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                var before = ReadInjectionRows(plain.OutDir);
                var holds = before.SelectMany(static r => new[]
                {
                    r.Core is null ? null : "core", r.Galaxy is null ? null : "galaxy", r.Reflection is null ? null : "reflection",
                    r.Reflection is { LightX: not null } ? "offset" : null,
                    r.Stars.Any(static s => s.Giant) ? "giant" : null, r.Burnt is null ? null : "burnt",
                    r.Reflection is null && r.Stars.Any(static s => s.Giant) ? "giant-on-plain" : null,
                    r.Stars.Any(static s => s.Giant && s.Spikes is not null) ? "giant-spikes" : null,
                    r.Stars.Any(static s => s.Giant && s.Pedestal is not null) ? "pedestal" : null,
                    r.Stars.Any(static s => !s.Giant && !s.BesideBurnt && s.Spikes is not null) ? "spikes" : null,
                    r.Stars.Any(static s => s.BesideBurnt) ? "beside" : null,
                }).OfType<string>().Where(all.Contains).ToHashSet(StringComparer.Ordinal);
                if (holds.IsSubsetOf(covered))
                {
                    continue;
                }

                var withContext = plain with { OutDir = Path.Combine(_root, $"{name}-context-{seed}"), ContextPx = 1024, ContextDown = 4 };
                (await DatasetDegradationExporter.RunAsync(withContext, logger: null, TestContext.Current.CancellationToken)).Failed.ShouldBe(0);
                var after = ReadInjectionRows(withContext.OutDir);
                after.Length.ShouldBe(before.Length);
                compared++;
                foreach (var (b, a) in before.Zip(after))
                {
                    var where = $"seed {seed}, {b.Tile}";
                    a.Tile.ShouldBe(b.Tile);
                    (a.Requested, a.Placed, a.SaturatedFallback, a.FaintCapped, a.RelationFrom)
                        .ShouldBe((b.Requested, b.Placed, b.SaturatedFallback, b.FaintCapped, b.RelationFrom), where);

                    // The tile's own stars and faint stars, their spikes with them: the export without the option's, every field.
                    // (A saturated star's measured top, #2739's TopPx, is read off the render, which the window changes: left out.)
                    string.Join('\n', a.Stars.Where(static s => !s.Giant && !s.BesideBurnt).Select(static s => RowJson(s with { TopPx = null })))
                        .ShouldBe(string.Join('\n', b.Stars.Where(static s => !s.Giant && !s.BesideBurnt).Select(static s => RowJson(s with { TopPx = null }))), where);

                    // #2739: the star beside a burnt core is placed in the tile as alone, off the core, with the same shape, clips and
                    // spikes from the same numbers (the window's texture can move its ground over the half-clip rule, so a draw that
                    // finds a place in one and not the other is not compared).
                    var (bs, asd) = (b.Stars.SingleOrDefault(static s => s.BesideBurnt), a.Stars.SingleOrDefault(static s => s.BesideBurnt));
                    if (bs is not null && asd is not null)
                    {
                        string.Join(',', asd.FwhmPx).ShouldBe(string.Join(',', bs.FwhmPx), where);
                        string.Join(',', asd.Beta).ShouldBe(string.Join(',', bs.Beta), where);
                        string.Join(',', asd.ClipLevel ?? []).ShouldBe(string.Join(',', bs.ClipLevel ?? []), where);
                        RowJson(asd.Spikes).ShouldBe(RowJson(bs.Spikes), where);
                        asd.TopPx.ShouldBe(bs.TopPx, where);
                        (asd.X, asd.Y).ShouldBe((bs.X, bs.Y), where);
                    }

                    // The giant: held in both or neither, with the same shape, clips and looks, at the same place unless it chose
                    // its ground (plain ground: the faintest of the same tries, which the window's texture can change).
                    var (bg, ag) = (b.Stars.SingleOrDefault(static s => s.Giant), a.Stars.SingleOrDefault(static s => s.Giant));
                    (ag is null).ShouldBe(bg is null, where);
                    if (bg is not null && ag is not null)
                    {
                        string.Join(',', ag.FwhmPx).ShouldBe(string.Join(',', bg.FwhmPx), where);
                        string.Join(',', ag.Beta).ShouldBe(string.Join(',', bg.Beta), where);
                        string.Join(',', ag.ClipLevel ?? []).ShouldBe(string.Join(',', bg.ClipLevel ?? []), where);
                        RowJson(ag.Spikes).ShouldBe(RowJson(bg.Spikes), where);
                        RowJson(ag.Pedestal).ShouldBe(RowJson(bg.Pedestal), where);
                        var onGround = plain.GiantStars is { OnFaintestBackground: true } && b.Reflection is null;
                        if (!onGround)
                        {
                            (ag.X, ag.Y).ShouldBe((bg.X, bg.Y), where);
                        }
                        else
                        {
                            var (nx, ny) = (192.0 - b.CellX, 160.0 - b.CellY);
                            output.WriteLine($"{where}: giant on plain ground at ({bg.X:F1}, {bg.Y:F1}) alone, ({ag.X:F1}, {ag.Y:F1}) with the context");
                            Math.Sqrt(((ag.X - nx) * (ag.X - nx)) + ((ag.Y - ny) * (ag.Y - ny)))
                                .ShouldBeGreaterThan(45.0, $"{where}: the giant on plain ground stands off the fixture's nebula, as alone");
                        }
                    }

                    (a.Core is null).ShouldBe(b.Core is null, where);
                    if (b.Core is { } bc && a.Core is { } ac)
                    {
                        (ac.X, ac.Y, ac.FwhmMinorPx, ac.FwhmMajorPx, ac.AngleDeg, ac.BulgeShare, ac.BulgeScale)
                            .ShouldBe((bc.X, bc.Y, bc.FwhmMinorPx, bc.FwhmMajorPx, bc.AngleDeg, bc.BulgeShare, bc.BulgeScale), where);
                        ac.DrawnSigma.ShouldBe(bc.DrawnSigma, where);
                    }
                    (a.Galaxy is null).ShouldBe(b.Galaxy is null, where);
                    if (b.Galaxy is { } bgx && a.Galaxy is { } agx)
                    {
                        (agx with { Peak = bgx.Peak, Capped = bgx.Capped }).ShouldBe(bgx, where);
                    }
                    // A reflection nebula: the same centre, and the same place its light falls from (R14's offset).
                    (a.Reflection is null).ShouldBe(b.Reflection is null, where);
                    if (b.Reflection is { } br && a.Reflection is { } ar)
                    {
                        (ar with { LevelSigma = br.LevelSigma, Colour = br.Colour }).ShouldBe(br, where);
                        string.Join(',', ar.Colour).ShouldBe(string.Join(',', br.Colour), where);
                    }
                    (a.Burnt is null).ShouldBe(b.Burnt is null, where);
                    if (b.Burnt is { } bb && a.Burnt is { } ab)
                    {
                        (ab.SigmaMajorPx, ab.SigmaMinorPx, ab.AngleDeg, ab.Over, ab.Lumps, ab.LaneDepth)
                            .ShouldBe((bb.SigmaMajorPx, bb.SigmaMinorPx, bb.AngleDeg, bb.Over, bb.Lumps, bb.LaneDepth), where);
                        // Both stand on the fixture's nebula (sigma 30 px at frame x 192 y 160), on its flat top, where the
                        // window's texture moves the brightest smoothed pixel by a few pixels.
                        var (nx, ny) = (192.0 - b.CellX, 160.0 - b.CellY);
                        output.WriteLine($"{where}: burnt core at ({bb.X}, {bb.Y}) alone, ({ab.X}, {ab.Y}) with the context, the nebula at ({nx}, {ny})");
                        Math.Sqrt(((bb.X - nx) * (bb.X - nx)) + ((bb.Y - ny) * (bb.Y - ny))).ShouldBeLessThan(30.0, where);
                        Math.Sqrt(((ab.X - nx) * (ab.X - nx)) + ((ab.Y - ny) * (ab.Y - ny)))
                            .ShouldBeLessThan(30.0, $"{where}: the burnt core stands on the tile's brightest smoothed nebula, as alone");
                    }
                }
                covered.UnionWith(holds);
                output.WriteLine($"seed {seed}: compared, holding {string.Join(", ", holds.Order(StringComparer.Ordinal))}");
            }
            string.Join(", ", covered.Order(StringComparer.Ordinal)).ShouldBe(string.Join(", ", all.Order(StringComparer.Ordinal)), "the seeds tried draw every source asked for");
            compared.ShouldBeGreaterThan(0);
        }

        private static string RowJson<T>(T row) => JsonSerializer.Serialize(row, ManifestJson);

        /// <summary>A context is drawn round a synthetic cell only, by a window and a downsampling given together that make one.</summary>
        [Fact]
        public async Task AContextIsRefusedWhereNoSyntheticCellDrawsItOrNoWindowIsMade()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var synthetic = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "context-refused"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SyntheticBackground: true);

            foreach (var (options, why) in new[]
            {
                (synthetic with { ContextPx = 1024 }, "give both"),
                (synthetic with { ContextDown = 4 }, "give both"),
                (synthetic with { SyntheticBackground = false, ContextPx = 1024, ContextDown = 4 }, "synthetic background"),
                (synthetic with { Mode = DatasetDegradationExporter.DegradationMode.Noise, ContextPx = 1024, ContextDown = 4 }, "synthetic background"),
                (synthetic with { ContextPx = 1024, ContextDown = 3 }, "whole number"),
                (synthetic with { ContextPx = 1024, ContextDown = 4, ContextMarginPx = -1 }, "0 or more"),
            })
            {
                DatasetDegradationExporter.ContextRefusal(options).ShouldNotBeNull().ShouldContain(why);
                (await Should.ThrowAsync<ArgumentException>(async () => await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)))
                    .Message.ShouldContain(why);
            }
            DatasetDegradationExporter.ContextRefusal(synthetic).ShouldBeNull();
            DatasetDegradationExporter.ContextRefusal(synthetic with { ContextPx = 1024, ContextDown = 4 }).ShouldBeNull();
            Directory.Exists(synthetic.OutDir).ShouldBeFalse("a refused export writes nothing");
        }

        /// <summary>A window that does not hold the bake's tile is refused up front, before the out folder is made.</summary>
        [Fact]
        public async Task AWindowThatDoesNotHoldTheBakesTileIsRefusedBeforeAnythingIsWritten()
        {
            var bake = BuildBakeWithHalves();
            var (platesRoot, _) = await BuildPlatesStoreAsync(bake);
            var options = new DatasetDegradationExporter.Options(bake, Path.Combine(_root, "context-small-window"),
                Mode: DatasetDegradationExporter.DegradationMode.Stars, Draws: 1, CellsPerSession: 0,
                NoiseAnchor: DatasetDegradationExporter.NoiseAnchorKind.MasterCalibration, PlatesRoot: platesRoot, SyntheticBackground: true,
                ContextPx: 128, ContextDown: 4);
            DatasetDegradationExporter.ContextRefusal(options).ShouldBeNull("the options alone make a window; it is the bake's tile that it does not hold");
            (await Should.ThrowAsync<DatasetDegradationExporter.ContextWindowRefusedException>(async () => await DatasetDegradationExporter.RunAsync(options, logger: null, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("holds the tile");
            Directory.Exists(options.OutDir).ShouldBeFalse("a refused export writes nothing");
        }

        /// <summary>The mean of the 4 x 4 block (<paramref name="i"/>, <paramref name="j"/>) of a 256 px plane.</summary>
        private static double BlockMeanOf(float[] plane, int i, int j)
        {
            var sum = 0.0;
            for (var a = 0; a < 4; a++)
            {
                for (var b = 0; b < 4; b++)
                {
                    sum += plane[(((4 * i) + a) * TileSize) + (4 * j) + b];
                }
            }
            return sum / 16.0;
        }

        /// <summary>The manifests' own number handling: a value nothing measured (a Stars row's adjacent-difference sigma) is
        /// written as NaN.</summary>
        private static readonly JsonSerializerOptions ManifestJson = new JsonSerializerOptions
        {
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        private static ImmutableArray<DatasetDegradationExporter.InjectionRow> ReadInjectionRows(string outDir)
            => [.. File.ReadAllLines(Path.Combine(outDir, DatasetDegradationExporter.InjectionManifestFileName))
                .Where(static l => l.Length > 0)
                .Select(static l => JsonSerializer.Deserialize<DatasetDegradationExporter.InjectionRow>(l, ManifestJson)!)];

        private static ImmutableArray<DatasetDegradationExporter.DegradationRow> ReadDegradationRows(string outDir)
        {
            var path = Path.Combine(outDir, DatasetDegradationExporter.DegradationManifestFileName);
            return [.. File.ReadAllLines(path)
                .Where(static l => l.Length > 0)
                .Select(static l => JsonSerializer.Deserialize<DatasetDegradationExporter.DegradationRow>(l, ManifestJson)!)];
        }

        /// <summary>The clean tile that pairs with a degraded row. Derived from the ROW's cell, never
        /// hardcoded: which cell a session contributes is a seeded sample, so a fixed name is a test
        /// that passes on the luck of the seed.</summary>
        private static string CleanTileOf(DatasetDegradationExporter.DegradationRow row)
            => $"tiles/{DatasetTileExporter.Sanitize(row.SessionId)}/x{row.CellX}_y{row.CellY}_{DatasetDegradationExporter.FrameClean}.f16";

        private static float[][] ReadTileChannels(string root, string relative)
        {
            var bytes = File.ReadAllBytes(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            var channels = new float[3][];
            for (var c = 0; c < 3; c++)
            {
                channels[c] = new float[TileSize * TileSize];
                for (var i = 0; i < channels[c].Length; i++)
                {
                    channels[c][i] = (float)BitConverter.ToHalf(bytes, ((c * TileSize * TileSize) + i) * 2);
                }
            }
            return channels;
        }

        private static float[] ReadTile(string root, string relative)
        {
            var bytes = File.ReadAllBytes(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            var values = new float[TileSize * TileSize];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = (float)BitConverter.ToHalf(bytes, i * 2);
            }
            return values;
        }

        /// <summary>
        /// H3's arm, and the reason it exists. A master already carries a blue/green width ratio near
        /// 1.32; adding ONE kernel to all three channels composes the same width into both and drives
        /// that ratio toward 1 as the blur grows, which is channel structure the archive does not show.
        /// Scaling the added width per channel holds it. This asserts the DIFFERENCE between the two
        /// arms rather than either one's absolute number, because that difference is the hypothesis.
        /// </summary>
        [Theory]
        [InlineData(1.0)]
        [InlineData(2.0)]
        [InlineData(4.0)]
        public void APerChannelDrawHoldsTheChannelWidthRatioWhereASharedKernelCollapsesIt(double extraFwhm)
        {
            // The archive's median per-channel master widths (blue, green), which the exporter composes
            // the drawn blur into in quadrature.
            const double OwnBlue = 2.47;
            const double OwnGreen = 1.80;
            var atRest = OwnBlue / OwnGreen;

            static double Compose(double own, double added) => Math.Sqrt((own * own) + (added * added));

            var shared = Compose(OwnBlue, extraFwhm) / Compose(OwnGreen, extraFwhm);

            var rng = new Random(7);
            var blue = DatasetDegradationExporter.PerChannelKernel(rng, 0, extraFwhm, 1.0, 0.0);
            var green = DatasetDegradationExporter.PerChannelKernel(rng, 1, extraFwhm, 1.0, 0.0);
            var perChannel = Compose(OwnBlue, blue.Fwhm) / Compose(OwnGreen, green.Fwhm);

            output.WriteLine($"added {extraFwhm:F1} px: at rest {atRest:F3}, shared kernel {shared:F3}, per-channel {perChannel:F3}");

            // The shared arm always loses ground, and the more blur the more it loses.
            shared.ShouldBeLessThan(atRest);
            // The per-channel arm stays close to the archive's own ratio, and beats the shared arm at
            // every blur in the sweep.
            perChannel.ShouldBeGreaterThan(shared);
            (perChannel / atRest).ShouldBe(1.0, 0.06);
        }

        /// <summary>
        /// Beta must land in the family the archive shows and the plan permits: never a Gaussian
        /// (the clamp's top), never lighter-winged than any measured master. The draw is log-normal
        /// about a fitted line, so an unclamped tail would reach both.
        /// </summary>
        [Fact]
        public void ThePerChannelBetaStaysInsideTheMeasuredFamily()
        {
            var rng = new Random(11);
            for (var i = 0; i < 400; i++)
            {
                for (var c = 0; c < 3; c++)
                {
                    var k = DatasetDegradationExporter.PerChannelKernel(rng, c, 0.5 + (rng.NextDouble() * 3.5), 1.0, 0.0);
                    k.Beta.ShouldBeGreaterThanOrEqualTo(1.5);
                    k.Beta.ShouldBeLessThanOrEqualTo(20.0);
                }
            }
        }
    }
}
