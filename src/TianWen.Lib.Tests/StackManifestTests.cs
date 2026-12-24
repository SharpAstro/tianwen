using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// The manifest exists so two layers meant to be combined are built from identical inputs, so the
    /// things pinned here are the ones whose drift would make a screen combine meaningless rather than
    /// merely inconsistent.
    /// </summary>
    public class StackManifestTests
    {
        private static StackManifest Sample() => new(
            StackManifest.CurrentSchemaVersion,
            "10PTempel2_light_60s_-5C_g1600",
            "TianWen.Imaging.Stacking.Integrator",
            new DateTimeOffset(2026, 8, 25, 20, 45, 0, TimeSpan.Zero),
            "C:/temp/comet-stack/LIGHT/ref.fits",
            "AABBCC",
            SnrMin: 5f,
            MinStars: 2000,
            [
                new ManifestFrame("C:/temp/comet-stack/LIGHT/ref.fits", "AABBCC", FrameFate.Matched,
                    new DateTimeOffset(2026, 8, 16, 13, 49, 24, TimeSpan.Zero), ManifestFrame.From(Matrix3x2.Identity)),
                new ManifestFrame("C:/temp/comet-stack/LIGHT/a.fits", "DDEEFF", FrameFate.Matched,
                    new DateTimeOffset(2026, 8, 16, 10, 53, 18, TimeSpan.Zero),
                    ManifestFrame.From(new Matrix3x2(1f, -0.0002f, -0.0002f, 1f, -6.6532f, 25.654f)),
                    ManifestFrame.OffsetsFrom(
                        new ChannelShifts(new Vector2(0.2813f, 0.1502f), Vector2.Zero, new Vector2(-0.1491f, -0.0817f)),
                        new ChannelShifts(new Vector2(0.2241f, 0.1203f), Vector2.Zero, new Vector2(-0.0752f, -0.0409f)))),
                new ManifestFrame("C:/temp/comet-stack/LIGHT/b.fits", "112233", FrameFate.SkippedTooFewStars,
                    new DateTimeOffset(2026, 8, 16, 11, 0, 0, TimeSpan.Zero), null),
                new ManifestFrame("C:/temp/comet-stack/LIGHT/c.fits", "445566", FrameFate.SkippedQualityReject,
                    new DateTimeOffset(2026, 8, 16, 11, 1, 0, TimeSpan.Zero),
                    ManifestFrame.From(Matrix3x2.Identity)),
            ]);

        [Fact]
        public async Task ARoundTripPreservesEveryPinnedFact()
        {
            var path = Path.Combine(Path.GetTempPath(), $"tw-manifest-{Guid.NewGuid():N}.json");
            try
            {
                var original = Sample();
                await original.WriteAsync(path, TestContext.Current.CancellationToken);
                var read = await StackManifest.TryReadAsync(path, TestContext.Current.CancellationToken);

                read.ShouldNotBeNull();
                read.SchemaVersion.ShouldBe(StackManifest.CurrentSchemaVersion);
                read.ReferencePath.ShouldBe(original.ReferencePath);
                read.ReferenceDigest.ShouldBe(original.ReferenceDigest);
                read.SnrMin.ShouldBe(original.SnrMin);
                read.MinStars.ShouldBe(original.MinStars);
                read.Frames.Length.ShouldBe(4);

                // The transform must survive to float precision: it IS the reason artifact 3 exists,
                // and a rounded one silently offsets a whole layer.
                var a = read.Frames[1];
                a.Fate.ShouldBe(FrameFate.Matched);
                var m = a.AsMatrix();
                m.ShouldNotBeNull();
                m.Value.M31.ShouldBe(-6.6532f);
                m.Value.M32.ShouldBe(25.654f);
                m.Value.M12.ShouldBe(-0.0002f);
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        /// <summary>
        /// A frame's colour offsets (#1993) survive a round trip to float precision, mosaic and demosaiced reading both: the offsets a
        /// layer built from the manifest places its colours by, so a rounded one offsets red and blue a second time.
        /// </summary>
        [Fact]
        public async Task AFramesColourOffsetsRoundTrip()
        {
            var path = Path.Combine(Path.GetTempPath(), $"tw-manifest-{Guid.NewGuid():N}.json");
            try
            {
                await Sample().WriteAsync(path, TestContext.Current.CancellationToken);
                var read = await StackManifest.TryReadAsync(path, TestContext.Current.CancellationToken);

                var a = read!.Frames[1];
                a.ColourOffsets.ShouldNotBeNull();
                a.ColourOffsets.Length.ShouldBe(12);
                a.TryGetColourShifts(out var mosaic, out var demosaiced).ShouldBeTrue();
                mosaic.Red.ShouldBe(new Vector2(0.2813f, 0.1502f));
                mosaic.Green.ShouldBe(Vector2.Zero);
                mosaic.Blue.ShouldBe(new Vector2(-0.1491f, -0.0817f));
                demosaiced.ShouldNotBeNull();
                demosaiced.Value.Red.ShouldBe(new Vector2(0.2241f, 0.1203f));
                demosaiced.Value.Blue.ShouldBe(new Vector2(-0.0752f, -0.0409f));

                // A frame the run did not measure carries none, and a reading of the mosaic alone has no demosaiced half.
                read.Frames[0].ColourOffsets.ShouldBeNull();
                read.Frames[2].TryGetColourShifts(out _, out _).ShouldBeFalse();
                var mosaicOnly = new ManifestFrame("x", "d", FrameFate.Matched, DateTimeOffset.UnixEpoch, null,
                    ManifestFrame.OffsetsFrom(new ChannelShifts(new Vector2(0.1f, 0.2f), Vector2.Zero, new Vector2(-0.1f, 0f)), demosaiced: null));
                mosaicOnly.ColourOffsets!.Length.ShouldBe(6);
                mosaicOnly.TryGetColourShifts(out var only, out var noHalf).ShouldBeTrue();
                only.Red.ShouldBe(new Vector2(0.1f, 0.2f));
                noHalf.ShouldBeNull();

                // What the lens draws larger goes with them (#2916), each half's its own; where it draws nothing larger no key is written.
                a.ColourMagnification.ShouldBeNull();
                (mosaic.Larger, mosaic.About).ShouldBe((Vector3.Zero, Vector2.Zero));
                var (wide, left) = (
                    mosaic with { Larger = new Vector3(.00122f, 0f, -.00031f), About = new Vector2(1929f, 1092.5f) },
                    demosaiced.Value with { Larger = new Vector3(.00098f, 0f, 0f), About = new Vector2(1929f, 1092.5f) });
                var sized = a with { ColourOffsets = ManifestFrame.OffsetsFrom(wide, left), ColourMagnification = ManifestFrame.MagnificationFrom(wide, left) };
                await (read with { Frames = [sized] }).WriteAsync(path, TestContext.Current.CancellationToken);
                var again = (await StackManifest.TryReadAsync(path, TestContext.Current.CancellationToken)).ShouldNotBeNull().Frames.ShouldHaveSingleItem();
                again.TryGetColourShifts(out var wideAgain, out var leftAgain).ShouldBeTrue();
                wideAgain.ShouldBe(wide);
                leftAgain.ShouldBe(left);
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        /// <summary>
        /// A manifest written before colour alignment existed has no offsets key at all (a null is never written), and reads as
        /// carrying none on every frame, so a run measures those frames on its own plates as it always did.
        /// </summary>
        [Fact]
        public async Task AManifestWithoutOffsetsReadsAsHavingNone()
        {
            var path = Path.Combine(Path.GetTempPath(), $"tw-manifest-{Guid.NewGuid():N}.json");
            try
            {
                var old = Sample();
                var withoutOffsets = old with { Frames = [.. old.Frames.Select(f => f with { ColourOffsets = null })] };
                await withoutOffsets.WriteAsync(path, TestContext.Current.CancellationToken);
                (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldNotContain("ColourOffsets");

                var read = await StackManifest.TryReadAsync(path, TestContext.Current.CancellationToken);
                read.ShouldNotBeNull();
                read.Frames.Length.ShouldBe(4);
                foreach (var frame in read.Frames)
                {
                    frame.ColourOffsets.ShouldBeNull();
                    frame.TryGetColourShifts(out _, out _).ShouldBeFalse();
                }
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        /// <summary>
        /// A manifest written before the inspection fields (#1644: each frame's metrics, guiding, gate reasons and sky level, the run's gate lines)
        /// still reads, every one of them absent, and a manifest that records them reads them back, a value not read as NaN.
        /// </summary>
        [Fact]
        public async Task AManifestWrittenBeforeTheInspectionFieldsStillReadsAndOneWithThemRoundTrips()
        {
            var ct = TestContext.Current.CancellationToken;
            var path = Path.Combine(Path.GetTempPath(), $"tw-manifest-{Guid.NewGuid():N}.json");
            try
            {
                // What the manifest of the colour-alignment release wrote: no metrics, guiding, reasons, background or limits.
                await File.WriteAllTextAsync(path, """
                    {
                      "SchemaVersion": 1, "Slug": "g", "CreatedBy": "old", "CreatedUtc": "2026-08-25T20:45:00+00:00",
                      "ReferencePath": "C:/x/ref.fits", "ReferenceDigest": "AA", "SnrMin": 5, "MinStars": 100,
                      "Frames": [
                        { "Path": "C:/x/ref.fits", "DataDigest": "AA", "Fate": "Matched", "ExposureStartUtc": "2026-08-16T13:49:24+00:00", "StarTransform": [1,0,0,1,0,0] },
                        { "Path": "C:/x/b.fits", "DataDigest": "BB", "Fate": "SkippedQualityReject", "ExposureStartUtc": "2026-08-16T13:50:24+00:00" }
                      ]
                    }
                    """, ct);

                var old = await StackManifest.TryReadAsync(path, ct);

                old.ShouldNotBeNull();
                old.GateLimits.ShouldBeNull();
                old.Frames.Length.ShouldBe(2);
                foreach (var frame in old.Frames)
                {
                    (frame.Metrics, frame.Guiding, frame.RejectReasons).ShouldBe((null, null, null));
                    float.IsNaN(frame.Background).ShouldBeTrue("a sky level not recorded is unknown, never zero");
                }

                var recorded = Sample() with
                {
                    GateLimits = new ManifestGateLimits { HfdAbove = 2.5f, EllipticityAbove = 0.2f, StarsBelow = 40f, FloorTriggered = true },
                    Frames =
                    [
                        new ManifestFrame("C:/x/a.fits", "AA", FrameFate.SkippedHandReject, DateTimeOffset.UnixEpoch, null,
                            Metrics: new ManifestMetrics { Hfd = 2.1f, Fwhm = float.NaN, Ellipticity = 0.1f, Stars = 90 },
                            Guiding: new ManifestGuiding { RmsTotal = 0.4f, Peak = 1.2f, Samples = 33 },
                            RejectReasons: "HfdTooBroad, GuidingTooPoor", Background: 301f),
                    ],
                };
                await recorded.WriteAsync(path, ct);

                var read = await StackManifest.TryReadAsync(path, ct);

                var frameRead = read.ShouldNotBeNull().Frames.ShouldHaveSingleItem();
                frameRead.Fate.ShouldBe(FrameFate.SkippedHandReject);
                frameRead.Metrics.ShouldNotBeNull().Hfd.ShouldBe(2.1f);
                float.IsNaN(frameRead.Metrics.Fwhm).ShouldBeTrue();
                frameRead.Metrics.Stars.ShouldBe(90);
                frameRead.Guiding.ShouldNotBeNull().Peak.ShouldBe(1.2f);
                (frameRead.RejectReasons, frameRead.Background).ShouldBe(("HfdTooBroad, GuidingTooPoor", 301f));
                read.GateLimits.ShouldNotBeNull().ToLimits().ShouldBe(new FrameGateLimits(2.5f, 0.2f, 40f));
                read.GateLimits.FloorTriggered.ShouldBeTrue();
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        /// <summary>A frame that did not match carries no transform, and must not be silently handed
        /// an identity one: identity is a real answer (it is what the reference gets) and would stack
        /// an unregistered frame at the canvas origin.</summary>
        [Fact]
        public async Task AnUnmatchedFrameHasNoTransform()
        {
            var path = Path.Combine(Path.GetTempPath(), $"tw-manifest-{Guid.NewGuid():N}.json");
            try
            {
                await Sample().WriteAsync(path, TestContext.Current.CancellationToken);
                var read = await StackManifest.TryReadAsync(path, TestContext.Current.CancellationToken);

                var tooFew = read!.Frames[2];
                tooFew.Fate.ShouldBe(FrameFate.SkippedTooFewStars);
                tooFew.StarTransform.ShouldBeNull();
                tooFew.AsMatrix().ShouldBeNull();
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        /// <summary>Selection is by DIGEST and only matched frames are offered. A quality-rejected
        /// frame keeps its transform in the file (it was solved) but must never be selected, or the
        /// second layer includes a frame the first threw away and the two differ in depth and noise.</summary>
        [Fact]
        public void OnlyMatchedFramesAreSelectableAndTheyAreKeyedByDigest()
        {
            var byDigest = Sample().MatchedByDigest();

            byDigest.Count.ShouldBe(2);
            byDigest.ShouldContainKey("AABBCC");
            byDigest.ShouldContainKey("DDEEFF");
            byDigest.ShouldNotContainKey("112233");  // too few stars
            byDigest.ShouldNotContainKey("445566");  // quality reject, despite having a transform
        }

        /// <summary>Fates serialise as NAMES. This sidecar's justification is that a human reads it,
        /// and a bare 0 defeats that; it also makes the format reorder-proof, since renumbering
        /// FrameFate would otherwise change what every manifest already on disk means.</summary>
        [Fact]
        public async Task FatesAreWrittenAsNamesNotNumbers()
        {
            var path = Path.Combine(Path.GetTempPath(), $"tw-manifest-{Guid.NewGuid():N}.json");
            try
            {
                await Sample().WriteAsync(path, TestContext.Current.CancellationToken);
                var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

                json.ShouldContain("\"Matched\"");
                json.ShouldContain("\"SkippedTooFewStars\"");
                json.ShouldContain("\"SkippedQualityReject\"");
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        /// <summary>The digest is over the DATA section, so a HEADER edit must not change it. This is
        /// the 2026-08-25 SITEELEV amendment in miniature: it rewrote 525 headers and changed every
        /// mtime without touching a pixel, and an mtime or whole-file key would have invalidated the
        /// lot.</summary>
        [Fact]
        public void AHeaderEditDoesNotChangeTheDataDigest()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"tw-digest-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var a = Path.Combine(dir, "a.fits");
                var b = Path.Combine(dir, "b.fits");
                // Same 2 x 2 Int16 data unit; headers differ only in a SITEELEV card's value.
                File.WriteAllBytes(a, MinimalFits(siteElev: "120.0"));
                File.WriteAllBytes(b, MinimalFits(siteElev: " 74.0"));

                var da = StackManifest.DigestData(a);
                var db = StackManifest.DigestData(b);

                da.ShouldNotBeEmpty();
                da.ShouldBe(db);
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        /// <summary>Two frames whose PIXELS differ must digest differently, or the manifest would
        /// happily hand one frame's transform to another.</summary>
        [Fact]
        public void DifferentPixelsDigestDifferently()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"tw-digest-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var a = Path.Combine(dir, "a.fits");
                var b = Path.Combine(dir, "b.fits");
                File.WriteAllBytes(a, MinimalFits(siteElev: "120.0", firstPixel: 1));
                File.WriteAllBytes(b, MinimalFits(siteElev: "120.0", firstPixel: 2));

                StackManifest.DigestData(a).ShouldNotBe(StackManifest.DigestData(b));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        /// <summary>A 2 x 2 Int16 FITS: one 2880-byte header block plus one 2880-byte data block.</summary>
        private static byte[] MinimalFits(string siteElev, short firstPixel = 1)
        {
            static string Card(string key, string value) => (key.PadRight(8) + "= " + value.PadLeft(20)).PadRight(80);
            var header =
                Card("SIMPLE", "T") +
                Card("BITPIX", "16") +
                Card("NAXIS", "2") +
                Card("NAXIS1", "2") +
                Card("NAXIS2", "2") +
                Card("SITEELEV", siteElev) +
                "END".PadRight(80);
            var block = new byte[5760];
            System.Text.Encoding.ASCII.GetBytes(header.PadRight(2880), block);
            for (var i = header.Length; i < 2880; i++) block[i] = (byte)' ';
            System.Text.Encoding.ASCII.GetBytes(header, 0, header.Length, block, 0);
            // Big-endian Int16 samples: firstPixel then 2, 3, 4.
            short[] pixels = [firstPixel, 2, 3, 4];
            for (var i = 0; i < pixels.Length; i++)
            {
                block[2880 + i * 2] = (byte)(pixels[i] >> 8);
                block[2880 + i * 2 + 1] = (byte)(pixels[i] & 0xFF);
            }
            return block;
        }
    }
}
