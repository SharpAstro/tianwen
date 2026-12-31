using System;
using System.IO;
using System.Linq;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Tests;

/// <summary>
/// Shared synthetic data factory for the RGGB Bayer pipeline tests
/// (<see cref="StackingPipelineRgbBayerSyntheticTest"/> for the debayer
/// path; <see cref="StackingPipelineRgbBayerDrizzleTest"/> for drizzle).
/// Same 4 lights + 2 darks fixture for both -- the strategy is the only
/// variable. Keeping the helpers in one place avoids drift between the
/// "calibrate-debayer-warp-stack" and "calibrate-skip-debayer-drizzle"
/// branches of the pipeline using subtly different inputs and producing
/// hard-to-compare results.
/// </summary>
internal static class RgbBayerSyntheticFixture
{
    public const int FrameSize = 384;
    // 8 lights matches the mono synthetic test -- gives drizzle enough
    // coverage that ~25% R-cells and ~25% B-cells each see at least 1-2
    // drops across the dither pattern. 4 lights left big uncovered swaths
    // (>50% of the canvas had no R or B sample under sub-pixel dither),
    // which produced NaN-riddled drizzle masters that couldn't be
    // histogrammed for stretch stats.
    public const int LightCount = 8;
    public const int DarkCount = 2;
    public const int StarCount = 50;
    public const float DarkLevel = 80.0f;

    /// <summary>Pedestal a synthetic BIAS carries. Deliberately BELOW <see cref="DarkLevel"/>:
    /// a dark is bias plus thermal signal, so a bias that matched the dark would make the two
    /// indistinguishable and a test could not tell which one had been subtracted.</summary>
    public const float BiasLevel = 55.0f;

    /// <summary>How many synthetic bias frames <see cref="WriteSyntheticBiases"/> writes.</summary>
    public const int BiasCount = 3;

    /// <summary>Per-frame sub-pixel dither -- mirrors real-world capture
    /// (mount/atmosphere drift is never Bayer-aligned). Frame 0 sits at
    /// origin and becomes the registration reference. The high
    /// <c>exposureSeconds</c> in <see cref="WriteSyntheticLights"/> keeps
    /// star SNR high enough that debayer-interpolation centroid jitter
    /// stays inside the quad-match tolerance ladder.</summary>
    public static readonly (double DX, double DY)[] DitherOffsets =
    [
        ( 0.0,  0.0),
        ( 1.4,  0.6),
        (-1.1,  1.7),
        ( 2.0, -1.2),
        ( 0.7, -2.3),
        (-2.1, -0.5),
        ( 2.4,  1.9),
        (-0.9,  2.1),
    ];

    /// <summary>
    /// A night that really moved, for the lights' <c>offsetOf</c>: its frames lie over 17 x 13 px, so few of them show the sky in one place
    /// (<see cref="Calibration.BadPixelAccumulator.InOnePlace"/>), and evenly over the two pixels that the pattern repeats in, whichever of them the others are laid on, so a drizzle feeds its cells
    /// from all sides (<see cref="Stacking.DrizzleCoverage"/>). <see cref="DitherOffsets"/> lie within a few pixels, most of them in one place.
    /// </summary>
    public static (double DX, double DY) Moved(int frame)
        => (2 * ((frame * 5 % 9) - 4 + (frame * 0.7548776662466927 % 1)), 2 * ((frame * 3 % 7) - 3 + (frame * 0.5698402909980532 % 1)));

    /// <summary>Light frames that get an injected hot pixel. The rejector
    /// (when used; not by drizzle) should kill them on the strength of the
    /// other inliers at the same canvas position.</summary>
    public static readonly int[] HotPixelFrames = [1, 3, 5];

    public static void WriteSyntheticLights(string lightsDir) => WriteSyntheticLights(lightsDir, LightCount);

    /// <summary>
    /// The same lights, <paramref name="count"/> of them. Past <see cref="DitherOffsets"/>'s eight the
    /// pattern repeats with a small per-lap shift, so a deep session keeps dithering instead of
    /// stacking every ninth frame on frame 0's exact grid.
    ///
    /// <para>Written for the drizzle side of the warp pass, when it took more than eight frames to be
    /// drizzled: whether a session drizzles is what decides whether it writes any warped scratch at all.</para>
    /// </summary>
    public static void WriteSyntheticLights(string lightsDir, int count) => WriteSyntheticLights(lightsDir, count, int.MaxValue);

    /// <summary>
    /// The same lights, with every frame from <paramref name="flipFrom"/> onward showing the sky
    /// turned half a turn: a MERIDIAN FLIP, where the tube swings over and the field lies the other
    /// way up while the sensor, and so the CFA phase, does not move. That is why the rotation is
    /// applied to the mono star field BEFORE the Bayer mosaic is laid over it -- rotating the mosaic
    /// instead would re-phase the CFA, which a flip does not do, and would exercise a bug rather than
    /// a night.
    /// </summary>
    /// <param name="offsetOf">Where the sky lies in a frame, by its number; null dithers as above.</param>
    /// <param name="onSensor">What the sensor adds of its own to every raw frame, whatever the sky does; null for nothing.</param>
    public static void WriteSyntheticLights(string lightsDir, int count, int flipFrom, Func<int, (double DX, double DY)>? offsetOf = null, Action<float[,]>? onSensor = null)
        => WriteLights(lightsDir, count, flipFrom, turnFrom: int.MaxValue, turnDegrees: 0, offsetOf, onSensor);

    /// <summary>
    /// The same lights, with every frame from <paramref name="turnFrom"/> onward showing the sky turned by
    /// <paramref name="turnDegrees"/> about the frame's centre: the slow field rotation of a mount that is a
    /// little off the pole, or a camera re-seated between frames. As with the flip, the mono star field is turned
    /// before the mosaic is laid over it, so the CFA phase stays.
    /// </summary>
    public static void WriteSyntheticLightsTurned(string lightsDir, int count, int turnFrom, double turnDegrees)
        => WriteLights(lightsDir, count, flipFrom: int.MaxValue, turnFrom, turnDegrees, offsetOf: null, onSensor: null);

    private static void WriteLights(string lightsDir, int count, int flipFrom, int turnFrom, double turnDegrees,
        Func<int, (double DX, double DY)>? offsetOf, Action<float[,]>? onSensor)
    {
        for (var i = 0; i < count; i++)
        {
            var lap = i / DitherOffsets.Length;
            var (dx, dy) = DitherOffsets[i % DitherOffsets.Length];
            dx += lap * 0.31;
            dy -= lap * 0.23;
            if (offsetOf is not null)
            {
                (dx, dy) = offsetOf(i);
            }
            var hotCount = HotPixelFrames.Contains(i) ? 1 : 0;
            // SyntheticStarFieldRenderer renders mono Gaussian stars; we
            // hand the buffer to BuildBayerMosaic to overlay an RGGB colour
            // signature so debayered R/G/B channels each have non-trivial
            // structure (drizzle also reads the per-Bayer-position gain
            // directly without an interpolation step).
            // High SNR (10s exposure) keeps star centroids stable across
            // debayer interpolation; without it bayer artifacts at star
            // edges drift centroids past qt=0.5 on 2 of 4 frames.
            var mono = SyntheticStarFieldRenderer.Render(
                width: FrameSize,
                height: FrameSize,
                defocusSteps: 0,
                offsetX: dx,
                offsetY: dy,
                exposureSeconds: 10.0,
                skyBackground: 100.0,
                readNoise: 5.0,
                starCount: StarCount,
                seed: 1337,           // fixed star field across all 4 frames
                hotPixelCount: hotCount,
                maxADU: 4096.0,
                noiseSeed: 1337 + i); // noise varies per frame

            if (i >= flipFrom)
            {
                mono = Rotate180(mono);
            }
            if (i >= turnFrom)
            {
                mono = Rotate(mono, turnDegrees);
            }
            var bayered = BuildBayerMosaic(mono, DarkLevel);
            onSensor?.Invoke(bayered);

            var meta = new ImageMeta
            {
                Instrument = "SynthBayer",
                // AddSeconds rather than a seconds field, so a count past 60 stays a legal time.
                ExposureStartTime = new DateTimeOffset(2026, 5, 18, 0, 0, 0, TimeSpan.Zero).AddSeconds(i),
                ExposureDuration = TimeSpan.FromSeconds(1),
                FrameType = FrameType.Light,
                PixelSizeX = 3.76f,
                PixelSizeY = 3.76f,
                FocalLength = 1000,
                BinX = 1,
                BinY = 1,
                CCDTemperature = -5f,
                SensorType = SensorType.RGGB,    // drives both debayer + drizzle paths
                ObjectName = "SynthRgb",
                TargetRA = double.NaN,           // these stars are no part of the sky; left out, it would say 0 h and 0 degrees
                TargetDec = double.NaN,
                Gain = 100,
                Offset = 25,
            };
            var img = new Image(
                data: [bayered],
                bitDepth: BitDepth.Int16,
                maxValue: 4096f,
                minValue: 0f,
                pedestal: 0f,
                imageMeta: meta);
            img.WriteToFitsFile(Path.Combine(lightsDir, $"light_{i:D2}.fits"));
        }
    }

    /// <param name="onSensor">What the sensor adds of its own to every dark; null for nothing.</param>
    /// <param name="seconds">How long each is exposed; as long as the lights by default.</param>
    public static void WriteSyntheticDarks(string darksDir, Action<float[,]>? onSensor = null, double seconds = 1.0)
    {
        // 2 noise-only frames at the same exposure / temperature / sensor
        // signature as the lights so MasterFrameBuilder produces a single
        // dark master that Calibrator.Apply uses on every light.
        for (var i = 0; i < DarkCount; i++)
        {
            var pixels = new float[FrameSize, FrameSize];
            var rng = new Random(7 + i);
            for (var y = 0; y < FrameSize; y++)
            {
                for (var x = 0; x < FrameSize; x++)
                {
                    pixels[y, x] = DarkLevel + (float)(rng.NextDouble() * 4.0); // 80..84 ADU
                }
            }
            onSensor?.Invoke(pixels);

            var meta = new ImageMeta
            {
                Instrument = "SynthBayer",
                ExposureStartTime = new DateTimeOffset(2026, 5, 17, 0, 0, i, TimeSpan.Zero),
                ExposureDuration = TimeSpan.FromSeconds(seconds),
                FrameType = FrameType.Dark,
                PixelSizeX = 3.76f,
                PixelSizeY = 3.76f,
                FocalLength = 1000,
                BinX = 1,
                BinY = 1,
                CCDTemperature = -5f,
                SensorType = SensorType.RGGB,
                ObjectName = "SynthRgb",
                Gain = 100,
                Offset = 25,
            };
            var img = new Image(
                data: [pixels],
                bitDepth: BitDepth.Int16,
                maxValue: 4096f,
                minValue: 0f,
                pedestal: 0f,
                imageMeta: meta);
            img.WriteToFitsFile(Path.Combine(darksDir, $"dark_{i:D2}.fits"));
        }
    }

    /// <summary>
    /// Noise-only ZERO-exposure frames sharing the lights' sensor signature, gain and offset, so
    /// MasterFrameBuilder yields one bias master the light group can match.
    /// <para>Written for the no-dark case: with a dark present the bias is deliberately not passed
    /// to the calibrator (the dark already contains it), so a bias only has work to do when no dark
    /// matches -- which is the situation any set whose exposure was never darked is permanently
    /// in.</para>
    /// </summary>
    public static void WriteSyntheticBiases(string biasDir)
    {
        for (var i = 0; i < BiasCount; i++)
        {
            var pixels = new float[FrameSize, FrameSize];
            var rng = new Random(31 + i);
            for (var y = 0; y < FrameSize; y++)
            {
                for (var x = 0; x < FrameSize; x++)
                {
                    pixels[y, x] = BiasLevel + (float)(rng.NextDouble() * 3.0);
                }
            }

            var meta = new ImageMeta
            {
                Instrument = "SynthBayer",
                ExposureStartTime = new DateTimeOffset(2026, 5, 17, 0, 1, i, TimeSpan.Zero),
                ExposureDuration = TimeSpan.Zero,
                FrameType = FrameType.Bias,
                PixelSizeX = 3.76f,
                PixelSizeY = 3.76f,
                FocalLength = 1000,
                BinX = 1,
                BinY = 1,
                CCDTemperature = -5f,
                SensorType = SensorType.RGGB,
                ObjectName = "SynthRgb",
                Gain = 100,
                Offset = 25,
            };
            var img = new Image(
                data: [pixels],
                bitDepth: BitDepth.Int16,
                maxValue: 4096f,
                minValue: 0f,
                pedestal: 0f,
                imageMeta: meta);
            img.WriteToFitsFile(Path.Combine(biasDir, $"bias_{i:D2}.fits"));
        }
    }

    /// <summary>The frame's own content turned half a turn, which is what a meridian flip does to
    /// the sky while leaving the sensor where it is.</summary>
    public static float[,] Rotate180(float[,] src)
    {
        var h = src.GetLength(0);
        var w = src.GetLength(1);
        var dst = new float[h, w];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                dst[y, x] = src[h - 1 - y, w - 1 - x];
            }
        }
        return dst;
    }

    /// <summary>The frame's content turned by <paramref name="degrees"/> about its centre, bilinearly; a
    /// position from outside takes the nearest edge pixel, so the frame keeps its sky to the corners.</summary>
    private static float[,] Rotate(float[,] src, double degrees)
    {
        var h = src.GetLength(0);
        var w = src.GetLength(1);
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180.0);
        var cx = (w - 1) / 2.0;
        var cy = (h - 1) / 2.0;
        var dst = new float[h, w];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var sx = Math.Clamp(cx + cos * (x - cx) + sin * (y - cy), 0, w - 1);
                var sy = Math.Clamp(cy - sin * (x - cx) + cos * (y - cy), 0, h - 1);
                var x0 = Math.Min((int)sx, w - 2);
                var y0 = Math.Min((int)sy, h - 2);
                var fx = (float)(sx - x0);
                var fy = (float)(sy - y0);
                dst[y, x] = (src[y0, x0] * (1 - fx) + src[y0, x0 + 1] * fx) * (1 - fy)
                    + (src[y0 + 1, x0] * (1 - fx) + src[y0 + 1, x0 + 1] * fx) * fy;
            }
        }
        return dst;
    }

    /// <summary>
    /// Overlays an RGGB colour signature on a mono star field + dark
    /// pedestal, returning the raw Bayer plane the camera would have
    /// produced. Star flux carries through; the per-Bayer-position
    /// multiplier (R=1.0, G=0.7, B=0.4) gives the debayer (or drizzle)
    /// something non-uniform to interpolate / project so all three master
    /// channels end up with distinct signal levels.
    /// </summary>
    public static float[,] BuildBayerMosaic(float[,] mono, float darkPedestal)
    {
        var h = mono.GetLength(0);
        var w = mono.GetLength(1);
        var dst = new float[h, w];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                // RGGB pattern with offset (0, 0):
                //   even row + even col -> R
                //   even row + odd col  -> G
                //   odd  row + even col -> G
                //   odd  row + odd col  -> B
                var isEvenRow = (y & 1) == 0;
                var isEvenCol = (x & 1) == 0;
                float gain = (isEvenRow, isEvenCol) switch
                {
                    (true,  true)  => 1.0f, // R
                    (true,  false) => 0.7f, // G (row 0)
                    (false, true)  => 0.7f, // G (row 1)
                    (false, false) => 0.4f, // B
                };
                dst[y, x] = darkPedestal + mono[y, x] * gain;
            }
        }
        return dst;
    }
}
