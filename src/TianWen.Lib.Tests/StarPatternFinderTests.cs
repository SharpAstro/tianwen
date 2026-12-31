using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Where a frame lies is read off its stars alone (<see cref="StarPatternFinder"/>). Two things are tested apart: a frame of the sky is found wherever it lies, at any scale, turned and mirrored; and
/// stars that show no sky are never taken for some of it.
/// </summary>
/// <remarks>
/// The frames are drawn from the star catalogue with what a real one does to its stars: one in twelve is missing, the others are brighter or fainter than the catalogue says and a third of a pixel off,
/// and between them stand some that it does not have. What the solver makes of the answer on whole photos is for <see cref="RealFrameSolveTests"/> and <see cref="PlateSolverTests"/> to say.
/// </remarks>
public class StarPatternFinderTests(ITestOutputHelper output)
{
    /// <summary>A frame of the real sky.</summary>
    /// <param name="RaHours">Where its middle lies, in hours.</param>
    /// <param name="DecDeg">And in degrees.</param>
    /// <param name="WideDeg">How wide it is.</param>
    /// <param name="TurnDeg">How far the camera is turned, from north up.</param>
    /// <param name="Mirrored">Whether it shows the sky the wrong way round.</param>
    private sealed record Drawn(double RaHours, double DecDeg, double WideDeg, double TurnDeg, bool Mirrored)
    {
        public const int Width = 4144, Height = 2822;

        // What a minute through a small telescope still shows of the catalogue.
        private const float Faintest = 11.8f;

        public double ScaleArcsec => WideDeg * 3600.0 / Width;

        public Vector2 East => Turned(Mirrored ? 1.0 : -1.0, 0.0);

        public Vector2 North => Turned(0.0, -1.0);

        private Vector2 Turned(double x, double y)
        {
            var (sin, cos) = Math.SinCos(double.DegreesToRadians(TurnDeg));
            return new Vector2((float)((x * cos) - (y * sin)), (float)((x * sin) + (y * cos)));
        }

        /// <summary>Its stars in pixels, the brightest first, and how many stars of the catalogue lie in it.</summary>
        public (Vector2[] Stars, int InTheCatalogue) Stars(ICelestialObjectDB db, int seed)
        {
            var random = new Random(seed);
            var stars = new List<(float Magnitude, Vector2 Place)>();
            var inside = 0;
            var ((sinDec, cosDec), ra) = (Math.SinCos(double.DegreesToRadians(DecDeg)), RaHours * (Math.PI / 12.0));
            var perPixel = double.DegreesToRadians(ScaleArcsec / 3600.0);
            var nearest = Math.Cos(Math.Atan(0.5 * Math.Sqrt(((double)Width * Width) + ((double)Height * Height)) * perPixel));
            using var rented = ScratchMemory.Rent<Tycho2StarLite>(1 << 16);
            for (var at = 0; at < db.Tycho2StarCount; at += 1 << 16)
            {
                foreach (ref readonly var star in rented.AsSpan()[..db.CopyTycho2Stars(rented.AsSpan(), at)])
                {
                    if (!(star.VMag <= Faintest))
                    {
                        continue;
                    }
                    var ((sin, cos), (sinAside, cosAside)) = (Math.SinCos(double.DegreesToRadians(star.DecDeg)), Math.SinCos((star.RaHours * (Math.PI / 12.0)) - ra));
                    var ahead = (sinDec * sin) + (cosDec * cos * cosAside);
                    if (ahead < nearest)
                    {
                        continue;
                    }
                    var (east, north) = (cos * sinAside / ahead / perPixel, ((cosDec * sin) - (sinDec * cos * cosAside)) / ahead / perPixel);
                    var place = ((float)east * East) + ((float)north * North) + (new Vector2(Width, Height) / 2f);
                    if (!Holds(place))
                    {
                        continue;
                    }
                    inside++;
                    if (random.Next(12) != 0)
                    {
                        stars.Add((star.VMag + (0.4f * Gauss(random)), place + new Vector2(0.3f * Gauss(random), 0.3f * Gauss(random))));
                    }
                }
            }

            // What is no star of the catalogue: one in eight more, as bright as any, and the faint ones that a narrow frame shows and the catalogue does not have.
            for (var more = (stars.Count / 8) + 3; more > 0 && stars.Count > 0; more--)
            {
                stars.Add((stars[random.Next(stars.Count)].Magnitude, Anywhere(random)));
            }
            while (stars.Count < 300)
            {
                stars.Add((Faintest + (2.5f * MathF.Sqrt(random.NextSingle())), Anywhere(random)));
            }
            return ([.. stars.OrderBy(static star => star.Magnitude).Select(static star => star.Place)], inside);
        }

        public static bool Holds(Vector2 place) => place is { X: >= 0f and < Width, Y: >= 0f and < Height };

        public static Vector2 Anywhere(Random random) => new(random.NextSingle() * Width, random.NextSingle() * Height);

        public static float Gauss(Random random) => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble()));
    }

    // Places that differ in how many stars there are and in what a way round the sky trips over: the first hour, both poles, the Milky Way and the emptiest sky beside it.
    [Theory]
    [InlineData(6.54, 4.95, 1.0, 71, false)]
    [InlineData(13.0, 27.5, 1.7, 200, true)]
    [InlineData(10.70, -59.9, 2.6, 187, true)]
    [InlineData(2.5, 89.7, 3.2, 40, false)]
    [InlineData(5.59, -5.4, 4.1, 12, false)]
    [InlineData(23.999, 12.0, 5.2, 90, true)]
    [InlineData(15.0, -89.0, 8.0, 311, false)]
    [InlineData(12.5, 12.4, 12.0, 133, true)]
    [InlineData(18.0, -24.0, 26.0, 268, false)]
    [InlineData(21.0, 45.0, 45.0, 5, true)]
    public async Task AFrameIsFoundByItsStarsAlone(double raHours, double decDeg, double wideDeg, double turnDeg, bool mirrored)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var frame = new Drawn(raHours, decDeg, wideDeg, turnDeg, mirrored);
        var (stars, inside) = frame.Stars(db, seed: 5);

        var found = StarPatternFinder.TryFind(stars, Drawn.Width, Drawn.Height, db, cancellationToken: TestContext.Current.CancellationToken);

        output.WriteLine($"{inside} stars of the catalogue in it: {found}");
        ShouldBe(found, frame);
    }

    /// <summary>A place is believed for how many of the stars that a frame there would show are in it. So all of them are asked for, also where the first hour or a pole goes through the frame.</summary>
    /// <remarks>The nearer to a pole the smaller are the patches whose brightest stars are kept, so that the frames across one are held to another next to it.</remarks>
    [Theory]
    [InlineData(6.0, 0.0, new[] { 0.0, 0.05, 23.95 }, new[] { 12.0, -40.0, 40.0 })]
    [InlineData(9.0, 88.0, new[] { 2.5, 15.0 }, new[] { 89.5, -89.5 })]
    public async Task AcrossTheFirstHourOrAPoleAFrameIsAskedForAsManyStarsAsBesideIt(double raHoursBeside, double decDegBeside, double[] raHoursAcross, double[] decDegAcross)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var expected = new List<int>();
        foreach (var (raHours, decDeg) in raHoursAcross.Zip(decDegAcross).Prepend((raHoursBeside, decDegBeside)))
        {
            var frame = new Drawn(raHours, decDeg, 5.0, 90, Mirrored: false);
            var found = StarPatternFinder.TryFind(frame.Stars(db, seed: 5).Stars, Drawn.Width, Drawn.Height, db, frame.ScaleArcsec, cancellationToken: TestContext.Current.CancellationToken);

            output.WriteLine($"{raHours} h {decDeg} degrees: {found}");
            ShouldBe(found, frame);
            expected.Add(found.ShouldNotBeNull().Expected);
        }
        expected.Min().ShouldBeGreaterThan((int)(0.85 * expected[0]), string.Join(", ", expected));
    }

    /// <summary>
    /// A long telescope's photo shows ten stars of the catalogue among some hundred that are fainter. Where its header says where it points and at what scale, those ten say how it lies: the ones of the
    /// Triangulum Galaxy that a remote telescope took had no solution, for the solver wanted ten pairs that agree.
    /// </summary>
    /// <remarks>
    /// Its place is held to two pixels as every other's is, which here are an arc second. The directions of two stars a tenth of a degree apart are as long as each other to seven digits, and the frame
    /// was laid eleven pixels beside its stars for that.
    /// </remarks>
    [Fact]
    public async Task TenStarsAreEnoughWhereTheFrameSaysWhereItPoints()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        for (var seed = 0; seed < 6; seed++)
        {
            var frame = new Drawn(1.5649, 30.657, 0.68, 180, Mirrored: false);
            var (stars, inside) = frame.Stars(db, seed);
            inside.ShouldBeInRange(9, 11, "premise: a frame of about ten stars of the catalogue");

            // A quarter of a frame off, as a mount points.
            var found = StarPatternFinder.TryFind(stars, Drawn.Width, Drawn.Height, db, frame.ScaleArcsec * 1.01, (Towards(1.555, 30.75), 0.2f), cancellationToken: TestContext.Current.CancellationToken);

            output.WriteLine($"{inside} stars of the catalogue in it: {found}");
            ShouldBe(found, frame);
        }
    }

    /// <summary>A search near a hint keeps the patches of the sky about it alone, on both sides of the first hour and about a pole as anywhere.</summary>
    [Theory]
    [InlineData(0.0005, 30.657, 1.0)]
    [InlineData(23.9995, 30.657, 1.0)]
    [InlineData(3.0, 89.5, 3.2)]
    public async Task ANarrowFrameIsFoundNearAHintAcrossTheFirstHourAndAtAPole(double raHours, double decDeg, double wideDeg)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var frame = new Drawn(raHours, decDeg, wideDeg, 180, Mirrored: false);
        var (stars, inside) = frame.Stars(db, seed: 1);
        var near = (Towards((raHours + 0.002) % 24.0, decDeg + 0.1), 0.2f);

        var found = StarPatternFinder.TryFind(stars, Drawn.Width, Drawn.Height, db, frame.ScaleArcsec, near, nowhereElse: true, cancellationToken: TestContext.Current.CancellationToken);

        output.WriteLine($"{inside} stars of the catalogue in it: {found}");
        ShouldBe(found, frame);
    }

    /// <summary>What is kept of the sky stays small: of a circle the patches about it, not all round its declinations, and small patches only of as little of the sky as that leaves room for.</summary>
    [Fact]
    public void TheSkyIsNeverCutSmallerThanWhatItKeepsAllows()
    {
        var near = (Towards(6.0, 20.0), (float)double.DegreesToRadians(13.0));
        var wide = (Towards(6.0, 20.0), (float)double.DegreesToRadians(68.0));

        // A circle of 13 degrees has 531 square degrees, so 590,000 patches; all round its 26 degrees of declination there are ten million.
        StarPatternFinder.PatchesKept(0.03, near).ShouldBeLessThan(1_000_000L);
        StarPatternFinder.IsCutAt(0.03, near).ShouldBeTrue();
        StarPatternFinder.IsCutAt(0.03, wide).ShouldBeFalse();
        StarPatternFinder.IsCutAt(0.2, wide).ShouldBeTrue();
        StarPatternFinder.IsCutAt(0.19, part: null).ShouldBeFalse();
        StarPatternFinder.IsCutAt(0.2, part: null).ShouldBeTrue();
    }

    /// <summary>What the header says is asked first and is not believed: a frame is found at another scale too, and elsewhere, unless its place is said to be certain.</summary>
    [Fact]
    public async Task WhatTheHeaderSaysIsNotBelieved()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var frame = new Drawn(5.59, -5.4, 4.1, 12, Mirrored: false);
        var (stars, _) = frame.Stars(db, seed: 5);
        var elsewhere = (Towards(8.0, 20.0), (float)double.DegreesToRadians(12.0));

        ShouldBe(Find(frame.ScaleArcsec * 2.0, near: null, nowhereElse: false), frame);
        ShouldBe(Find(frame.ScaleArcsec, elsewhere, nowhereElse: false), frame);
        ShouldBe(Find(frame.ScaleArcsec * 0.5, elsewhere, nowhereElse: false), frame);
        Find(frame.ScaleArcsec, elsewhere, nowhereElse: true).ShouldBeNull("the frame's middle lies 43 degrees from where it is said to be");
        ShouldBe(Find(scale: null, (Towards(5.7, -8.0), (float)double.DegreesToRadians(5.0)), nowhereElse: true), frame);

        StarPatternFinder.Found? Find(double? scale, (Vector3, float)? near, bool nowhereElse)
            => StarPatternFinder.TryFind(stars, Drawn.Width, Drawn.Height, db, scale, near, nowhereElse, cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>A wrong place would cost no more than a failed solve, but a place is only given where the stars leave no doubt.</summary>
    [Theory]
    [InlineData("strewn", 60, null)]
    [InlineData("strewn", 300, 3.6)]
    [InlineData("in clumps", 300, null)]
    [InlineData("in rows", 300, null)]
    public async Task StarsThatShowNoSkyAreNotTakenForSome(string how, int count, double? scaleArcsec)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var random = new Random(3);
        var clumps = Enumerable.Range(0, 6).Select(_ => Drawn.Anywhere(random)).ToArray();
        var stars = Enumerable.Range(0, count).Select(i => how switch
        {
            "in clumps" when i % 3 != 0 => clumps[i % clumps.Length] + new Vector2(150f * Drawn.Gauss(random), 150f * Drawn.Gauss(random)),
            "in rows" => new Vector2(100f + (200f * (i % 20)), 100f + (170f * (i / 20))),
            _ => Drawn.Anywhere(random),
        }).Where(Drawn.Holds).ToArray();

        StarPatternFinder.TryFind(stars, Drawn.Width, Drawn.Height, db, scaleArcsec, cancellationToken: TestContext.Current.CancellationToken).ShouldBeNull();
    }

    /// <summary>The sky is walked by many threads, in memory that starts with whatever was in it: neither may change an answer, to the last digit.</summary>
    [Fact]
    public async Task TheSameStarsAlwaysGiveTheSameAnswer()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        foreach (var frame in (Drawn[])[new(13.0, 27.5, 1.7, 200, Mirrored: true), new(18.0, -24.0, 26.0, 268, Mirrored: false)])
        {
            var (stars, _) = frame.Stars(db, seed: 5);
            var first = Find().ShouldNotBeNull();
            Find().ShouldBe(first);
            using (ScratchMemory.HoldStartsAsNaN())
            {
                Find().ShouldBe(first);
            }

            StarPatternFinder.Found? Find() => StarPatternFinder.TryFind(stars, Drawn.Width, Drawn.Height, db, cancellationToken: TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TooFewStarsOrNoCatalogueAreAskedNothing()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var (stars, _) = new Drawn(5.59, -5.4, 4.1, 12, Mirrored: false).Stars(db, seed: 5);
        var log = new RecordingLogger(new XunitLogger(output));

        StarPatternFinder.TryFind(stars.AsSpan(0, StarPatternFinder.FewestStars - 1), Drawn.Width, Drawn.Height, db, logger: log, cancellationToken: TestContext.Current.CancellationToken).ShouldBeNull();
        StarPatternFinder.TryFind(stars, Drawn.Width, Drawn.Height, new FakeCelestialObjectDB(), logger: log, cancellationToken: TestContext.Current.CancellationToken).ShouldBeNull();
        log.Messages.ShouldBeEmpty("it says a line for every size of patterns that it asks the sky about");

        StarPatternFinder.TryFind(stars.AsSpan(0, 40), Drawn.Width, Drawn.Height, db, logger: log, cancellationToken: TestContext.Current.CancellationToken).ShouldNotBeNull();
        log.Messages.ShouldNotBeEmpty();
    }

    /// <summary>A search ends with its caller, as the steps of a polar alignment do that ran out of time.</summary>
    [Fact]
    public async Task ACancelledSearchThrows()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var (stars, _) = new Drawn(5.59, -5.4, 4.1, 12, Mirrored: false).Stars(db, seed: 5);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Should.Throw<OperationCanceledException>(() => StarPatternFinder.TryFind(stars, Drawn.Width, Drawn.Height, db, cancellationToken: cancelled.Token));
    }

    private static Vector3 Towards(double raHours, double decDeg)
    {
        var ((sinDec, cosDec), (sinRa, cosRa)) = (Math.SinCos(double.DegreesToRadians(decDeg)), Math.SinCos(raHours * (Math.PI / 12.0)));
        return new Vector3((float)(cosDec * cosRa), (float)(cosDec * sinRa), (float)sinDec);
    }

    private static void ShouldBe(StarPatternFinder.Found? found, Drawn frame)
    {
        var lies = found.ShouldNotBeNull($"{frame}");
        (CoordinateUtils.AngularSeparationDeg(lies.RaHours, lies.DecDeg, frame.RaHours, frame.DecDeg) * 3600.0 / frame.ScaleArcsec).ShouldBeLessThan(2.0, $"{frame}: its middle, in pixels off");
        (lies.ScaleArcsec / frame.ScaleArcsec).ShouldBe(1.0, 0.001, $"{frame}: its scale");
        lies.Mirrored.ShouldBe(frame.Mirrored, $"{frame}");
        // What two pixels in the middle turn north by, next to a pole.
        Vector2.Distance(lies.North, frame.North).ShouldBeLessThan(0.006f, $"{frame}: where north lies");
        Vector2.Distance(lies.East, frame.East).ShouldBeLessThan(0.006f, $"{frame}: where east lies");
    }
}
