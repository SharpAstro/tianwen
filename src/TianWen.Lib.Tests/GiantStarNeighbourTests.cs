using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.StarRemoval.Giants;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A bright star near a giant stays on the plate. Where its glow began to stand out of the giant's a line ran round it: up to there the giant's rays
/// were taken and behind it not, and the neighbour's own light was taken in front of it and stayed behind. On two wide photos of the Pleiades the edge
/// was 6 to 30 noises high in places, and a small star on it lost half of itself (#2913).
/// </summary>
public class GiantStarNeighbourTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(.2, .2, 110, 45, 3)]
    [InlineData(.12, .05, 80, -40, 6)]
    [InlineData(0, .1, 60, 30, 6)]
    public void NoEdgeStandsWhereAnotherStarsGlowBegins(double lobes, double share, double dx, double dy, double strength)
    {
        // By `lobes` the giant's light is brighter one way than the other, as a real one's is.
        var scene = GiantStarScene.Draw(size: 560, channels: 1, spikes: false, reflection: false, stars: 150, nebula: 0, seed: 71, beside: (dx, dy, share, true), strength: strength, lobes: lobes);
        var line = LineRound(scene, dx, dy);
        // Small stars with their middle just behind that line, where a star was not looked for.
        const double high = 30, wide = 3.2, behind = 1.5;
        var inOrder = line.Where(at => FromTheGiant(scene, at.X, at.Y) is > 40 and < 150).OrderBy(at => FromTheGiant(scene, at.X, at.Y)).ToArray();
        (int X, int Y, int Dx, int Dy)[] small = [inOrder[0], inOrder[inOrder.Length / 6], inOrder[inOrder.Length / 3]];
        foreach (var at in small)
        {
            scene.Add(at.X + (behind * at.Dx), at.Y + (behind * at.Dy), 12, static r => high * GiantStarScene.Noise * Math.Exp(-r * r / wide));
        }

        var left = LeftOf(scene);

        var (step, atX, atY) = HardestEdge(scene, dx, dy, left, but: [.. small.Select(static at => ((double)at.X, (double)at.Y)), .. scene.Stars.Where(static star => star.Peak > 20).Select(static star => (star.X, star.Y))]);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"the hardest edge round it is {step:0.0} noises high, at {atX:0}, {atY:0}, {FromTheGiant(scene, atX, atY):0} px from the giant and {Math.Sqrt(Math.Pow(atX - scene.X - dx, 2) + Math.Pow(atY - scene.Y - dy, 2)):0} from the star"));
        Math.Abs(step).ShouldBeLessThan(1.5, "it was 4 to 28 noises in places");
        foreach (var at in small)
        {
            var (near, far) = (Side(-1), Side(2));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"a small star {FromTheGiant(scene, at.X, at.Y):0} px from the giant: {near:+0.0;-0.0} noises on its near side and {far:+0.0;-0.0} on its far one"));
            near.ShouldBe(0, 3.5);
            far.ShouldBe(near, 1);

            // What is left over or gone of one side of it, three pixels long and five wide, on the whole.
            double Side(int from) => Enumerable.Range(0, 15).Average(k =>
            {
                var (along, across) = (from + (k / 5), (k % 5) - 2);
                return left(at.X + (along * at.Dx) + (across * at.Dy), at.Y + (along * at.Dy) + (across * at.Dx));
            });
        }
    }

    // What of the giant is left on the plate, or gone with it, in noises. The catalogue does not know the other star, as it does not know a far globular
    // cluster, so that one stays.
    private Func<int, int, double> LeftOf(GiantStarScene scene)
    {
        var catalogue = new CatalogueScene(true, 2.0, [new FrameStar((float)scene.X, (float)scene.Y, 1.1f)], [], []);
        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue, progress: null, TestContext.Current.CancellationToken);
        output.WriteLine(giants.ShouldHaveSingleItem().Describe());
        return (x, y) => (plate[0, y, x] - scene.Truth[0][y, x]) / GiantStarScene.Noise;
    }

    // A star so far out along a spike and so far beside it, with its glow on the spike.
    [Theory]
    // 60 noises of it on a spike of 200. Read for the spike's, 184 too much came off.
    [InlineData(80, 14, .02, 3, 71)]
    // It hides the spike's middle and leaves its faint side to be seen, which said 80 too little.
    [InlineData(90, 18, .05, 6, 71)]
    // It hides 100 px of the spike, and once they could be read they passed for small stars: 300 too much came off.
    [InlineData(140, 14, .1, 6, 71)]
    // The spike's line, read off the 50 px this side of it, had a bend and lay 2.5 px beside the spike further out: 66 stayed there.
    [InlineData(140, 14, .1, 6, 9)]
    // Too little of the two arms is seen to match them. Without the opposite one's light as it is, 158 too much came off.
    [InlineData(75, 20, .1, 4, 21)]
    // Read with the other star's light still in it, the spike came off 40 too strong.
    [InlineData(60, 14, .1, 3, 71)]
    public void ASpikeThatRunsPastAnotherStarComesOffToo(double along, double beside, double share, double strength, int seed)
    {
        var (sin, cos) = Math.SinCos(.31);
        var scene = GiantStarScene.Draw(size: 560, channels: 1, spikes: true, reflection: false, stars: 600, nebula: 0, seed,
            beside: ((along * cos) - (beside * sin), (along * sin) + (beside * cos), share, true), strength: strength, lobes: .1);

        var left = LeftOf(scene);

        var (worst, noises, at) = (0.0, 0.0, 0);
        for (var from = 30; from < 230; from += 6)
        {
            // Six pixels of the spike, three wide.
            double On(Func<int, int, double> of) => Enumerable.Range(0, 18).Average(k =>
            {
                var (u, w) = (from + (k / 3), (k % 3) - 1);
                return of((int)Math.Round(scene.X + (u * cos) - (w * sin)), (int)Math.Round(scene.Y + (u * sin) + (w * cos)));
            });
            var (off, light) = (On(left), On((x, y) => (scene.Photo[0][y, x] - scene.Truth[0][y, x]) / GiantStarScene.Noise));
            // Against what may stay there: where nothing of a spike is seen for a stretch its light is known to a tenth, and where it is weak to five noises.
            var times = off / Math.Max(5, .1 * light);
            (worst, noises, at) = Math.Abs(times) > Math.Abs(worst) ? (times, off, from) : (worst, noises, at);
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"at the most {noises:+0.0;-0.0} noises stand on the spike, {at} px out, {Math.Abs(worst):0.00} times what may"));
        Math.Abs(worst).ShouldBeLessThan(1);
    }

    [Fact]
    public void SmallStarsInAnotherStarsGlowStayAsTheyAre()
    {
        // The field has stars enough to say what a small one looks like, so those near the giant are read one by one.
        const double dx = 60, dy = 30;
        var scene = GiantStarScene.Draw(size: 560, channels: 1, spikes: false, reflection: false, stars: 600, nebula: 0, seed: 71, beside: (dx, dy, .02, true), strength: 3, lobes: .1);
        for (var k = 0; k < 5; k++)
        {
            var (sin, cos) = Math.SinCos((k * 2 * Math.PI / 5) + .5);
            var far = 10 + (3 * k);
            scene.Add(scene.X + dx + (far * cos), scene.Y + dy + (far * sin), 12, static r => 60 * GiantStarScene.Noise * Math.Exp(-r * r / 3.2));
        }

        var left = LeftOf(scene);

        var worst = 0.0;
        for (var y = -24; y <= 24; y++)
        {
            for (var x = -24; x <= 24; x++)
            {
                if ((x * x) + (y * y) is > 64 and < 576)
                {
                    worst = Math.Max(worst, Math.Abs(left((int)Math.Round(scene.X + dx) + x, (int)Math.Round(scene.Y + dy) + y)));
                }
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"8 to 24 px from the other star no pixel is more than {worst:0.0} noises off"));
        worst.ShouldBeLessThan(15, "read with the other star's light in them they came out three times too bright, and the plate up to 52 noises off");
    }

    // How far from the middle a drawn star's glow comes to, in noises.
    private static double Glow(double r, double falls = 2.6) => 4000 * Math.Pow(12 / Math.Max(r, 6), falls);

    private const int Side = 401;

    private static GiantCandidate StarAt(double x, double y, double glare) => new(x, y, 4, glare, .165, 1, 9000, 0, 0, 0, true, []);

    private static double From(int i, double x, double y) => Math.Sqrt(Math.Pow((i % Side) - x, 2) + Math.Pow((i / Side) - y, 2));

    // A star, 700 noises 12 px out and 95 px from the giant, one a tenth as bright 64 px from that one, and what a window holds of them.
    private static readonly GiantCandidate Giant = StarAt(200, 200, 7000), Star = StarAt(290, 230, 700), Weak = StarAt(330, 180, 70);

    private static double Of(int i, GiantCandidate star) => star.Glare / 4000 * Glow(From(i, star.X, star.Y));

    private static float[] OnAWindow(Func<int, double> light) => [.. Enumerable.Range(0, Side * Side).Select(i => (float)light(i))];

    [Fact]
    public void AnotherStarsLightIsWhatAllSidesOfItHold()
    {
        // The giant's light is taken a little wrong: towards it, an eighth of the way round the star, 40 noises are left of it, and 6 everywhere. They are
        // none of the star's.
        var towards = Math.Atan2(Giant.Y - Star.Y, Giant.X - Star.X);
        var light = OnAWindow(i => 6 + Of(i, Star) + Of(i, Weak) + (Math.Abs(Math.IEEERemainder(Math.Atan2((i / Side) - Star.Y, (i % Side) - Star.X) - towards, 2 * Math.PI)) < .39 ? 40 : 0));

        var (read, _, doubt) = new OtherStars([Weak, Star], Giant, Side).Read([light], usable: static _ => true, giant: static (_, i) => (float)Of(i, Giant), [1]);

        var (most, at) = (0.0, 0);
        var (seen, hidden) = (0, 0);
        for (var i = 0; i < light.Length; i++)
        {
            var own = Of(i, Star) + Of(i, Weak);
            // In noises over 4, and near a star, where its light falls by a fifth from one pixel to the next, in twentieths of it.
            if (Math.Min(From(i, Star.X, Star.Y), From(i, Weak.X, Weak.Y)) > 12 && Math.Abs(read[0][i] - own) / Math.Max(4, .05 * own) is var off && off > most)
            {
                (most, at) = (off, i);
            }
            // By what is known of the two before they are read, the giant's light is hidden wherever theirs is a twentieth of it.
            if (own > .05 * Of(i, Giant))
            {
                (seen, hidden) = (seen + (doubt[i] > 1 ? 0 : 1), hidden + (doubt[i] > 1 ? 1 : 0));
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"furthest off their light at {at % Side}, {at / Side}: {read[0][at]:0.0} noises for {Of(at, Star) + Of(at, Weak):0.0}"));
        output.WriteLine($"of {seen + hidden} pixels where their light was in the way {hidden} still are");
        most.ShouldBeLessThan(1);
        hidden.ShouldBeInRange(1, seen);
    }

    [Theory]
    // A star is read 200 px far, over the level behind. This one still has 2.7 noises there, and as much was missing of it all the way in and behind.
    [InlineData(4000, 2.6, .5)]
    // This one's light falls more slowly than is known of it, so what is said of it there is a fifth too little.
    [InlineData(3000, 2.35, 1.2)]
    public void AnotherStarsLightGoesOnPastWhereItIsRead(double glare, double falls, double limit)
    {
        var strong = StarAt(Star.X, Star.Y, glare);
        var light = OnAWindow(i => glare / 4000 * Glow(From(i, strong.X, strong.Y), falls));

        var (read, _, doubt) = new OtherStars([strong], Giant, Side).Read([light], usable: static _ => true, giant: static (_, i) => (float)Of(i, Giant), [1]);

        var (most, left, hidden) = (0.0, 0, 0);
        for (var i = 0; i < light.Length; i++)
        {
            // Next to its middle it falls too fast to be drawn that exactly.
            if (From(i, strong.X, strong.Y) is var r && r > 12)
            {
                most = r > 60 ? Math.Max(most, Math.Abs(light[i] - read[0][i])) : most;
                // Where more of it is left than may be missed, half a noise or a twentieth of the giant's light, that is not believed.
                var more = light[i] - read[0][i] > Math.Max(.5, .05 * Of(i, Giant));
                (left, hidden) = (left + (more ? 1 : 0), hidden + (more && doubt[i] > 1 ? 1 : 0));
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"from 60 px on at most {most:0.00} noises of it are left; more than may be missed on {left} pixels, and {hidden} of them are hidden"));
        most.ShouldBeLessThan(limit);
        hidden.ShouldBe(left);
    }

    [Fact]
    public void AnotherStarsLightOnlyFalls()
    {
        // A ring 3 noises high is round it, 57 to 65 px out, where its own light is 1.7 and less.
        var star = StarAt(Star.X, Star.Y, 100);
        var light = OnAWindow(i => Of(i, star) + (From(i, star.X, star.Y) is > 57 and < 65 ? 3 : 0));

        var (read, _, _) = new OtherStars([star], Giant, Side).Read([light], usable: static _ => true, giant: static (_, i) => (float)Of(i, Giant), [1]);

        var (rise, off) = (0.0, 0.0);
        for (var x = (int)star.X + 13; x < Side; x++)
        {
            var i = ((int)star.Y * Side) + x;
            (rise, off) = (Math.Max(rise, read[0][i] - read[0][i - 1]), Math.Max(off, Math.Abs(read[0][i] - Of(i, star)) / Math.Max(1, .05 * Of(i, star))));
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"from one pixel to the next further out it rises by {rise:0.00} noises at the most, and is {off:0.00} off"));
        rise.ShouldBeLessThan(.01);
        off.ShouldBeLessThan(1);
    }

    [Fact]
    public void AStarOfWhichTooLittleIsSeenIsNotReadAndHidesWhatItDid()
    {
        // It stands right in a corner of the photo.
        var light = OnAWindow(i => Of(i, Star));
        var others = new OtherStars([Star], Giant, Side);

        var (read, _, doubt) = others.Read([light], usable: static i => i % Side <= Star.X && i / Side <= Star.Y, giant: static (_, i) => (float)Of(i, Giant), [1]);

        read[0].ShouldAllBe(static left => left == 0);
        // All of its light is in the giant's, as before anything was read.
        doubt.Zip(others.Doubt, static (now, before) => Math.Abs(now - before) / Math.Max(before, 1)).Max().ShouldBeLessThan(.01f);
        others.Doubt.Max().ShouldBeGreaterThan(100);
    }

    [Fact]
    public void ARayGoesOnBehindAnotherStar()
    {
        // The giant's light is up to a tenth more or less in one direction than in the next. Another star hides it 22 px about itself, and just outside of that
        // as much of that star is left in it as the rays are.
        double Ray(int i) => .07 * Math.Cos((9 * Math.Atan2((i / Side) - Giant.Y, (i % Side) - Giant.X)) + .4);
        double Left(int i) => Math.Pow(22 / From(i, 270, 230), 2.4);
        var (relative, hidden) = (OnAWindow(i => 1 + Ray(i) + (.05 * Math.Min(Left(i), 1))), Enumerable.Range(0, Side * Side).Select(i => Left(i) > 1).ToArray());
        var reader = new GiantRays(new GiantWindow(Side, Giant.X, Giant.Y));
        var open = reader.Seen(hidden);

        var (rays, _, _, _) = reader.Read(reader.Unroll(relative), open, open, reader.Unroll(OnAWindow(i => OtherStars.Believed((float)Left(i)))), static r => 3000 * Math.Pow(12 / r, 2.4), noise: 1);

        var (inside, beside) = (0.0, 0.0);
        for (var i = 0; i < rays.Length; i++)
        {
            var off = Math.Abs(rays[i] - Ray(i));
            (inside, beside) = From(i, 270, 230) switch { < 22 => (Math.Max(inside, off), beside), < 26 => (inside, Math.Max(beside, off)), _ => (inside, beside) };
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"behind the star {inside:0.000} off at the most, just beside it {beside:0.000}"));
        inside.ShouldBeLessThan(.03);
        beside.ShouldBeLessThan(.03);
    }

    private static double FromTheGiant(GiantStarScene scene, double x, double y) => Math.Sqrt(Math.Pow(x - scene.X, 2) + Math.Pow(y - scene.Y, 2));

    // The pixels up to where the other star's glow stands out of the sky and of the giant's own light, each with the way across that line.
    private static List<(int X, int Y, int Dx, int Dy)> LineRound(GiantStarScene scene, double dx, double dy)
    {
        var stars = GiantStarFinder.BrightStars([scene.PhotoImage.GetChannelSpan(0).ToArray()], scene.Size, scene.Size);
        GiantCandidate At(double x, double y) => stars.Find(star => Math.Abs(star.X - x) < 3 && Math.Abs(star.Y - y) < 3);
        var giant = At(scene.X, scene.Y);
        var other = At(scene.X + dx, scene.Y + dy).InTheLightOf(giant);
        bool Hides(int x, int y) => other.StandsOutOf(giant, x, y, .5);
        var line = new List<(int X, int Y, int Dx, int Dy)>();
        for (var y = 3; y < scene.Size - 3; y++)
        {
            for (var x = 3; x < scene.Size - 3; x++)
            {
                foreach (var (ox, oy) in (ReadOnlySpan<(int, int)>)[(1, 0), (-1, 0), (0, 1), (0, -1)])
                {
                    if (!Hides(x, y) && Hides(x + ox, y + oy) && Hides(x + (2 * ox), y + (2 * oy)))
                    {
                        line.Add((x, y, ox, oy));
                    }
                }
            }
        }
        return line;
    }

    // The hardest edge round a star in what is left over, in noises, and where it is: what the two pixels further out hold less what the two further in do, on
    // the whole of nine pixels along the edge, in 72 directions. Not in the giant's filled middle, further out than its light is read, or at a small star.
    private static (double Step, double X, double Y) HardestEdge(GiantStarScene scene, double dx, double dy, Func<int, int, double> left, (double X, double Y)[] but)
    {
        var hardest = (Step: 0.0, X: 0.0, Y: 0.0);
        for (var turn = 0; turn < 72; turn++)
        {
            var (sin, cos) = Math.SinCos(turn * Math.PI / 36);
            (double X, double Y) At(double far, double along) => (scene.X + dx + (far * cos) - (along * sin), scene.Y + dy + (far * sin) + (along * cos));
            double On(double far) => Enumerable.Range(-4, 9).Average(along => At(far, along) is var (x, y) ? left((int)Math.Round(x), (int)Math.Round(y)) : 0);
            for (var far = 12; far < 110; far++)
            {
                var (x, y) = At(far + .5, 0);
                if (FromTheGiant(scene, x, y) is > 40 and < 185 && !Array.Exists(but, star => Math.Abs(star.X - x) < 12 && Math.Abs(star.Y - y) < 12)
                    && .5 * (On(far + 1) + On(far + 2) - On(far) - On(far - 1)) is var step && Math.Abs(step) > Math.Abs(hardest.Step))
                {
                    hardest = (step, x, y);
                }
            }
        }
        return hardest;
    }
}
