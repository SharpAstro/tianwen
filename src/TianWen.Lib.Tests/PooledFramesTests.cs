using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A stack reads each photo into planes of the pool and gives them back, so that the next one asks for no new memory. What comes of such a photo is to the bit what comes of one with planes of
/// its own, though a rented plane arrives full of its last user's numbers: here not-a-number, which any sample left unwritten would show.
/// </summary>
public sealed class PooledFramesTests
{
    // Nobody else rents planes of this size, so what the pool hands out here is what a test has put in.
    private const int Width = 346, Height = 290;
    private const float Offset = 100f, Noise = 20f;

    public static TheoryData<string> Masters => new() { "none", "bias", "dark", "bias and dark", "flat", "dark and flat", "a warmer dark", "all of them" };

    [Theory]
    [MemberData(nameof(Masters))]
    public void APooledLightIsCalibratedAsAnyOther(string which)
    {
        var calibrator = CalibratorOf(which);
        // The two greens stand apart, and a droplet of dew lies on it.
        var plane = Light();
        var expected = calibrator.Apply(Mosaic(Copy(plane)), out var apart, out var warmth);
        apart.ShouldBeGreaterThan(0f, "or its greens are not brought to one level here");
        float.IsNaN(expected.GetChannelArray(0)[60, 80]).ShouldBeTrue("or it shows no droplet");

        var light = Pooled(plane);
        var calibrated = calibrator.Apply(light, out var itsApart, out var itsWarmth);

        ShouldBeTheSame(calibrated.GetChannelArray(0), expected.GetChannelArray(0), which);
        (itsApart, itsWarmth).ShouldBe((apart, warmth));
        (calibrated.BitDepth, calibrated.MaxValue, calibrated.MinValue, calibrated.Pedestal, calibrated.SamplesAreUnitReferred, calibrated.ImageMeta)
            .ShouldBe((expected.BitDepth, expected.MaxValue, expected.MinValue, expected.Pedestal, expected.SamplesAreUnitReferred, expected.ImageMeta));
        calibrated.IsPooled.ShouldBeTrue("its owner gives its plane back");
        calibrated.ShouldNotBeSameAs(light);
        Should.Throw<ObjectDisposedException>(() => light.GetChannelArray(0), "the light is spent, and says so");

        calibrated.Release();
        Should.Throw<ObjectDisposedException>(() => calibrated.GetChannelArray(0));
    }

    /// <summary>All that the masters do to a row is done while it is at hand, and it comes to what each step makes of the whole picture, one after the other.</summary>
    [Theory]
    [MemberData(nameof(Masters))]
    public void InOneWayThroughALightIsWhatTheStepsMakeOfIt(string which)
    {
        var (calibrator, plane) = (CalibratorOf(which), Light());
        var expected = Mosaic(Copy(plane));
        if (calibrator.Bias is { } bias)
        {
            expected = expected.Subtract(bias);
        }
        if (calibrator.Dark is { } dark)
        {
            var before = expected;
            expected = before.Subtract(dark, calibrator.Pedestal);
            if (calibrator.Warmth is { } warmth)
            {
                var has = warmth.ReadOn(before).ShouldNotBeNull();
                for (var y = 0; y < Height; y++)
                {
                    warmth.SubtractRow(y, RowOf(before, y), RowOf(dark, y), calibrator.Pedestal, has, 1f, RowOf(expected, y));
                }
            }
        }
        if (calibrator.Flat is { } flat)
        {
            expected = expected.Divide(flat, calibrator.FlatEpsilon);
        }
        expected = SensorDroplets.Without(GreenBalance.Level(expected, GreenBalance.StepOf(expected).Step), calibrator.Covered);

        var calibrated = calibrator.Apply(Pooled(plane));

        ShouldBeTheSame(calibrated.GetChannelArray(0), expected.GetChannelArray(0), which);
        (calibrated.MaxValue, calibrated.MinValue, calibrated.Pedestal).ShouldBe((expected.MaxValue, expected.MinValue, expected.Pedestal));
        calibrated.Release();

        static Span<float> RowOf(Image image, int y) => MemoryMarshal.CreateSpan(ref image.GetChannelArray(0)[y, 0], Width);
    }

    /// <summary>A quotient is not of the depth the light was read in, also where nothing after the flat says so: a mono light has no greens to bring to one level.</summary>
    [Fact]
    public void APooledLightUnderAFlatAloneIsFloat()
    {
        var calibrator = CalibratorOf("flat") with { Covered = [] };
        var mono = Meta with { SensorType = SensorType.Monochrome };
        var plane = Light();
        var expected = calibrator.Apply(new Image([Copy(plane)], BitDepth.Int16, 65535f, 12f, 0f, mono));

        var calibrated = calibrator.Apply(Pooled(plane, mono));

        ShouldBeTheSame(calibrated.GetChannelArray(0), expected.GetChannelArray(0), "mono");
        (calibrated.BitDepth, calibrated.MaxValue, calibrated.MinValue).ShouldBe((BitDepth.Float32, expected.MaxValue, expected.MinValue));
        calibrated.IsPooled.ShouldBeTrue("its owner gives its plane back");
        calibrated.Release();
    }

    /// <summary>A tile strategy keeps each frame for the whole run and never releases it, so it gets no plane of the pool.</summary>
    [Theory]
    [MemberData(nameof(Masters))]
    public void WhatATakerKeepsIsNotThePools(string which)
    {
        if (which is "none")
        {
            // With no master the photo is not read into the pool at all.
            return;
        }
        var calibrator = CalibratorOf(which);
        var plane = Light();
        var expected = calibrator.Apply(Mosaic(Copy(plane)));

        var calibrated = calibrator.Apply(Pooled(plane), out LightSays _, keeps: true);

        calibrated.IsPooled.ShouldBeFalse();
        ShouldBeTheSame(calibrated.GetChannelArray(0), expected.GetChannelArray(0), which);
    }

    /// <summary>A light with planes of its own is left as it came, whatever is done to it: who gave it may still read it.</summary>
    [Theory]
    [MemberData(nameof(Masters))]
    public void ALightWithPlanesOfItsOwnIsLeftAsItCame(string which)
    {
        var plane = Light();
        var light = Mosaic(Copy(plane));

        var calibrated = CalibratorOf(which).Apply(light);

        calibrated.IsPooled.ShouldBeFalse();
        ShouldBeTheSame(light.GetChannelArray(0), plane, which);
    }

    /// <summary>Under another header a picture's planes and what is owed for them go together: one release, of the new one.</summary>
    [Fact]
    public void WhatIsHandedOverIsReleasedOnce()
    {
        var back = 0;
        var plane = Light();
        var image = new Image([new Channel(plane, default, 3f, 900f, 0) { Buffer = new ChannelBuffer(plane, _ => back++) }], BitDepth.Int16, 7f, Meta);

        var handed = image.HandOver(BitDepth.Float32, minValue: 0f);

        (handed.BitDepth, handed.MinValue, handed.MaxValue, handed.Pedestal).ShouldBe((BitDepth.Float32, 0f, 900f, 7f));
        handed.GetChannelArray(0).ShouldBeSameAs(plane);
        Should.Throw<ObjectDisposedException>(() => image.GetChannelArray(0));
        image.Release();
        back.ShouldBe(0, "it is the other's now");
        handed.Release();
        back.ShouldBe(1);
    }

    /// <summary>Hidden in the photo itself, the known defects read as in a copy without them; then every one of them is back, those without a number too.</summary>
    [Fact]
    public void HiddenDefectsReadAsInACopyAndComeBack()
    {
        var random = new Random(5);
        var plane = Light();
        var mask = new BitMatrix(Height, Width);
        for (var i = 0; i < 4000; i++)
        {
            // Alone and in heaps, at the edges too.
            var (y, x) = (random.Next(Height), random.Next(Width));
            mask[y, x] = true;
            mask[Math.Min(y + 2, Height - 1), x] = true;
            plane[y, x] = random.Next(5) switch { 0 => float.NaN, 1 => float.PositiveInfinity, _ => 30_000f * random.NextSingle() };
        }
        var frame = Mosaic(Copy(plane));
        var expected = BadPixelDetection.WithMaskedFromNeighbours(Mosaic(Copy(plane)), [mask]);

        using (var hidden = BadPixelDetection.Hide(frame, [mask]))
        {
            ShouldBeTheSame(hidden.Image.GetChannelArray(0), expected.GetChannelArray(0), "hidden");
            hidden.Image.ImageMeta.ShouldBe(frame.ImageMeta);
            hidden.Image.ShouldNotBeSameAs(frame, "what a picture remembers of its samples is of its own");
        }

        ShouldBeTheSame(frame.GetChannelArray(0), plane, "afterwards");
    }

    [Fact]
    public void WithNothingToHideThePhotoIsItself()
    {
        var frame = Mosaic(Light());

        using var none = BadPixelDetection.Hide(frame, mask: null);
        using var empty = BadPixelDetection.Hide(frame, [new BitMatrix(Height, Width)]);

        none.Image.ShouldBeSameAs(frame);
        empty.Image.ShouldBeSameAs(frame);
    }

    /// <summary>A drizzle gives back each photo it was given, once it has added it up and never before: the master is the same to the bit.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ADrizzleGivesEachPhotoBack(int atOnce)
    {
        const int Frames = 9;
        var ct = TestContext.Current.CancellationToken;
        var planes = Enumerable.Range(0, Frames).Select(seed => Light(seed)).ToList();
        RawBayerFrame Placed(int i, Image image) => new(image, Matrix3x2.CreateTranslation(20f + (3.3f * (i % 3)), 20f + (2.7f * (i / 3))));
        var own = Enumerable.Range(0, Frames).Select(i => Placed(i, Mosaic(planes[i]))).ToList();
        var job = DrizzleParallelBitIdentityTests.Job(own, StackingPipeline.BuildRejector(Frames), Width + 40, Height + 40) with { BadPixelMask = null, FramesAtOnce = atOnce };
        var expected = await new DrizzleStrategy().RunAsync(job, ct);

        var (given, back) = (new int[Frames], new int[Frames]);
        Task<RawBayerFrame> Lent(int i, CancellationToken token)
        {
            Interlocked.Increment(ref given[i]);
            var plane = Copy(planes[i]);
            return Task.FromResult(Placed(i, new Image([new Channel(plane, default, 0f, 65535f, 0)
            {
                Buffer = new ChannelBuffer(plane, returned =>
                {
                    Interlocked.Increment(ref back[i]);
                    // Somebody else's from here on.
                    Fill(returned, float.NaN);
                }),
            }], BitDepth.Int16, 0f, Meta)));
        }
        var lent = await new DrizzleStrategy().RunAsync(job with { RawBayerFrameAt = Lent }, ct);

        given.ShouldAllBe(static n => n == 2, "each once a pass");
        back.ShouldBe(given);
        for (var c = 0; c < 3; c++)
        {
            ShouldBeTheSame(lent.Master.GetChannelArray(c), expected.Master.GetChannelArray(c), $"colour {c}");
        }
    }

    /// <summary>
    /// The one step that demosaics a photo and lays it on the stack's canvas, for the stacker and for the training bake: it takes the photo, and what comes back lies in planes of the pool. To the bit it is what the
    /// steps make of it one by one in planes of their own.
    /// </summary>
    [Theory]
    [InlineData(DebayerAlgorithm.AHD, WarpInterpolation.Lanczos3Clamped)]
    [InlineData(DebayerAlgorithm.VNG, WarpInterpolation.Lanczos3Clamped)]
    [InlineData(DebayerAlgorithm.MHC, WarpInterpolation.Lanczos3)]
    [InlineData(DebayerAlgorithm.MHCHeld, WarpInterpolation.Lanczos3Rooted)]
    [InlineData(DebayerAlgorithm.BilinearMono, WarpInterpolation.Bilinear)]
    public async Task APhotoIsLaidOnTheCanvasInPlanesOfThePool(DebayerAlgorithm algorithm, WarpInterpolation interpolation)
    {
        var ct = TestContext.Current.CancellationToken;
        var (plane, mask) = WithDefects();
        // Turned a little and moved, so that a strip along each edge of the canvas shows nothing.
        var place = LightPatches.InOnePiece(Width, Height, Matrix3x2.CreateRotation(0.03f) * Matrix3x2.CreateTranslation(14.3f, 9.6f));
        var shifts = new ChannelShifts(new Vector2(0.4f, -0.2f), Vector2.Zero, new Vector2(-0.3f, 0.5f));
        var repaired = BadPixelDetection.WithMaskedFromNeighbours(Mosaic(Copy(plane)), [mask], keepStars: true);
        var expected = await (await repaired.DebayerAsync(algorithm, cancellationToken: ct)).WarpToReferenceGridAsync(place, Width + 30, Height + 22, interpolation, shifts, ct);
        DirtyPool(Height + 22, Width + 30);

        var light = Pooled(plane);
        var warped = await FrameRegistration.AdoptOntoCanvasAsync(light, place, algorithm, Width + 30, Height + 22, interpolation, shifts, [mask], ct);

        warped.ChannelCount.ShouldBe(expected.ChannelCount);
        for (var c = 0; c < expected.ChannelCount; c++)
        {
            ShouldBeTheSame(warped.GetChannelArray(c), expected.GetChannelArray(c), $"{algorithm}, colour {c}");
        }
        (warped.BitDepth, warped.MaxValue, warped.MinValue, warped.Pedestal, warped.ImageMeta).ShouldBe((expected.BitDepth, expected.MaxValue, expected.MinValue, expected.Pedestal, expected.ImageMeta));
        warped.IsPooled.ShouldBeTrue("its owner gives its planes back");
        Should.Throw<ObjectDisposedException>(() => light.GetChannelArray(0), "the photo is spent, and says so");
        warped.Release();
    }

    /// <summary>The photo that the others are laid on is a canvas itself, and a mono camera's has nothing to demosaic: then the very photo comes back, still its owner's to give back.</summary>
    [Fact]
    public async Task APhotoWithNothingToDoComesBackAsItIs()
    {
        var plane = Light();
        var light = Pooled(plane, Meta with { SensorType = SensorType.Monochrome });

        var same = await FrameRegistration.AdoptOntoCanvasAsync(light, Matrix3x2.Identity, DebayerAlgorithm.AHD, Width, Height, WarpInterpolation.Lanczos3Clamped, ChannelShifts.None, knownBad: null,
            TestContext.Current.CancellationToken);

        same.ShouldBeSameAs(light);
        ShouldBeTheSame(same.GetChannelArray(0), plane, "the photo");
        same.IsReleased.ShouldBeFalse();
        same.Release();
    }

    /// <summary>A mono photo that has to be moved, or one of colours that has not: each time only what was made for it on the way has gone back, and what comes back is whole.</summary>
    [Theory]
    [InlineData(SensorType.Monochrome, 3.5f)]
    [InlineData(SensorType.RGGB, 0f)]
    public async Task OnlyWhatIsSpentHasGoneBack(SensorType sensor, float moved)
    {
        var ct = TestContext.Current.CancellationToken;
        var (plane, meta, to) = (Light(), Meta with { SensorType = sensor }, Matrix3x2.CreateTranslation(moved, 0f));
        var own = new Image([Copy(plane)], BitDepth.Int16, 65535f, 12f, 0f, meta);
        var expected = await (await own.DebayerAsync(DebayerAlgorithm.AHD, cancellationToken: ct)).WarpToReferenceGridAsync(to, Width, Height, ct);
        var light = Pooled(plane, meta);

        var laid = await FrameRegistration.AdoptOntoCanvasAsync(light, to, DebayerAlgorithm.AHD, Width, Height, WarpInterpolation.Lanczos3Clamped, ChannelShifts.None, knownBad: null, ct);

        light.IsReleased.ShouldBeTrue();
        (laid.IsPooled, laid.IsReleased).ShouldBe((true, false));
        for (var c = 0; c < expected.ChannelCount; c++)
        {
            ShouldBeTheSame(laid.GetChannelArray(c), expected.GetChannelArray(c), $"colour {c}");
        }
        laid.Release();
    }

    /// <summary>A photo's defects are repaired in its own plane, each from neighbours that have none, to what a repaired copy says; with none there it stays the very photo.</summary>
    [Fact]
    public void DefectsAreRepairedInThePhotoItselfAsInACopy()
    {
        var (plane, mask) = WithDefects();
        var expected = BadPixelDetection.WithMaskedFromNeighbours(Mosaic(Copy(plane)), [mask], keepStars: true);
        var light = Pooled(plane);

        var repaired = BadPixelDetection.AdoptWithMaskedFromNeighbours(light, [mask]);

        ShouldBeTheSame(repaired.GetChannelArray(0), expected.GetChannelArray(0), "repaired");
        repaired.ImageMeta.ShouldBe(expected.ImageMeta);
        light.IsReleased.ShouldBeTrue("what a picture remembers of its samples is of those it had");
        BadPixelDetection.AdoptWithMaskedFromNeighbours(repaired, [new BitMatrix(Height, Width)]).ShouldBeSameAs(repaired);
        repaired.Release();
    }

    // Defects alone and in heaps, at the edges too, some of them without a number, and small stars, on some of which a defect lies.
    private static (float[,] Plane, BitMatrix Mask) WithDefects()
    {
        var random = new Random(5);
        var plane = Light();
        var mask = new BitMatrix(Height, Width);
        for (var i = 0; i < 300; i++)
        {
            var (y, x) = (random.Next(2, Height - 2), random.Next(2, Width - 2));
            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    plane[y + dy, x + dx] += 9_000f * MathF.Exp(-0.5f * ((dy * dy) + (dx * dx)));
                }
            }
            mask[y, x] = i % 3 == 0;
        }
        for (var i = 0; i < 2000; i++)
        {
            var (y, x) = (random.Next(Height), random.Next(Width));
            mask[y, x] = true;
            mask[Math.Min(y + 2, Height - 1), x] = true;
            plane[y, x] = random.Next(5) == 0 ? float.NaN : 30_000f * random.NextSingle();
        }
        return (plane, mask);
    }

    private static void DirtyPool(int height, int width)
    {
        for (var i = 0; i < 4; i++)
        {
            var dirty = new float[height, width];
            Fill(dirty, 1e9f);
            Array2DPool<float>.Return(dirty);
        }
    }

    private static readonly ImageMeta Meta = new() { SensorType = SensorType.RGGB, BinX = 1, BinY = 1 };

    private static Image Mosaic(float[,] plane) => new([plane], BitDepth.Int16, 65535f, 12f, 0f, Meta);

    /// <summary>The same in a plane of the pool, which has more of them to give, all full of not-a-number.</summary>
    internal static Image Pooled(float[,] plane, ImageMeta? meta = null)
    {
        for (var i = 0; i < 4; i++)
        {
            var dirty = new float[Height, Width];
            Fill(dirty, float.NaN);
            Array2DPool<float>.Return(dirty);
        }
        var rented = Array2DPool<float>.Rent(Height, Width);
        Array.Copy(plane, rented, plane.Length);
        var light = Image.OfRented([rented], BitDepth.Int16, 65535f, 12f, 0f, meta ?? Meta);
        light.IsPooled.ShouldBeTrue();
        return light;
    }

    internal static Calibrator CalibratorOf(string which)
    {
        var random = new Random(3);
        var (bias, dark, flat) = (new float[Height, Width], new float[Height, Width], new float[Height, Width]);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                bias[y, x] = Offset + random.NextSingle();
                // Every eighth photosite is warm, some of them hot.
                dark[y, x] = Offset + (6f * random.NextSingle()) + (random.Next(8) == 0 ? MathF.Exp(7f * random.NextSingle()) : 0f);
                flat[y, x] = random.Next(500) == 0 ? 0f : 0.8f + (0.4f * random.NextSingle());
            }
        }
        static Image Master(float[,] plane) => new([plane], BitDepth.Float32, 65535f, 0f, 0f, Meta);
        var (hasBias, hasDark, hasFlat) = (which is "bias" or "bias and dark" or "all of them", which is not ("none" or "bias" or "flat"), which is "flat" or "dark and flat" or "all of them");
        var its = hasDark ? Master(dark) : null;
        return new Calibrator(Bias: hasBias ? Master(bias) : null, Dark: its, Flat: hasFlat ? Master(flat) : null, Pedestal: 5f)
        {
            Warmth = which is "a warmer dark" or "all of them" ? DarkWarmth.Of(its.ShouldNotBeNull(), isMosaic: true).ShouldNotBeNull() : null,
            Covered = [new SensorPlace(80.0, 60.0, 12.0)],
        };
    }

    // A sky with noise whose second green stands 60 over the first, and a droplet that takes six tenths of the light.
    internal static float[,] Light(int seed = 11)
    {
        var random = new Random(seed);
        var plane = new float[Height, Width];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var light = 2000f + (Noise * MathF.Sqrt(-2f * MathF.Log(1f - random.NextSingle())) * MathF.Cos(MathF.Tau * random.NextSingle())) + (y % 2 == 1 && x % 2 == 0 ? 60f : 0f);
                var dew = ((x - 80) * (x - 80)) + ((y - 60) * (y - 60)) <= 100 ? 0.4f : 1f;
                plane[y, x] = MathF.Round(Offset + (dew * light));
            }
        }
        return plane;
    }

    private static float[,] Copy(float[,] plane)
    {
        var copy = new float[plane.GetLength(0), plane.GetLength(1)];
        Array.Copy(plane, copy, plane.Length);
        return copy;
    }

    private static void Fill(float[,] plane, float value)
    {
        for (var y = 0; y < plane.GetLength(0); y++)
        {
            for (var x = 0; x < plane.GetLength(1); x++)
            {
                plane[y, x] = value;
            }
        }
    }

    private static void ShouldBeTheSame(float[,] actual, float[,] expected, string what)
    {
        (actual.GetLength(0), actual.GetLength(1)).ShouldBe((expected.GetLength(0), expected.GetLength(1)));
        for (var y = 0; y < expected.GetLength(0); y++)
        {
            for (var x = 0; x < expected.GetLength(1); x++)
            {
                if (BitConverter.SingleToInt32Bits(actual[y, x]) != BitConverter.SingleToInt32Bits(expected[y, x]))
                {
                    throw new ShouldAssertException($"{what}: ({x}, {y}) is {actual[y, x]:R} and should be {expected[y, x]:R}");
                }
            }
        }
    }
}
