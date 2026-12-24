using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>A star's glow in one colour at one distance from it.</summary>
/// <param name="Light">Its light there over the ground 200 to 260 px out, in units of the sky's noise.</param>
/// <param name="Kept">How much of that is left three times as far out.</param>
internal readonly record struct GlowReading(double Light, double Kept);

/// <summary>A bright spot looked at as a giant star.</summary>
/// <param name="X">The middle of its bright top, frame pixels.</param>
/// <param name="Y">The middle of its bright top.</param>
/// <param name="TopPx">The radius of that top.</param>
/// <param name="Glare">Its light <see cref="GiantStarFinder.GlarePx"/> px out, in units of the sky's noise, in the colour where that is most.</param>
/// <param name="Fall">How much of that is left at twice the distance: little beside a star, much in a nebula or a galaxy.</param>
/// <param name="Round">How even that light is round it: the darkest of eight directions' share of the middle value.</param>
/// <param name="Top">The light of its top, in units of the sky's noise.</param>
/// <param name="Skirt">How much of that is left three times the top's radius out: little beside a star, whose light falls off
/// right outside its burnt middle, much in a star cluster.</param>
/// <param name="Uneven">How uneven the ground round it is, in units of the sky's noise: half of what the middle two thirds of
/// sixteen directions span, 60 to 100 px out.</param>
/// <param name="Beside">How big the tops of other stars nearer than <see cref="GiantStarFinder.ApartPx"/> are, all together, as a share of its own.</param>
/// <param name="Inside">Whether the photo has data <see cref="GiantStarFinder.EdgePx"/> px out on every side of it, and enough sky
/// further than <see cref="GiantStarFinder.FarSkyPx"/> px.</param>
/// <param name="Glow">Its glow in every colour at every one of <see cref="GiantStarFinder.GlowsPx"/>, colour by colour; null where the
/// star is burnt there still, too weak to be read three times as far out, or lost in another star's glow. Empty until
/// <see cref="GiantStarFinder.BrightStars"/> has found the others.</param>
internal readonly record struct GiantCandidate(double X, double Y, double TopPx, double Glare, double Fall, double Round, double Top, double Skirt, double Uneven, double Beside, bool Inside,
    ImmutableArray<GlowReading?> Glow)
{
    /// <summary>Its light this far out, in units of the sky's noise, as it falls from one distance it was read at to the other.</summary>
    public double LightAt(double r) => Glare * Math.Pow(Math.Max(r / GiantStarFinder.GlarePx, 1), -Power);

    /// <summary>Its light at a place on the photo, in units of the sky's noise.</summary>
    public double LightAt(double x, double y) => LightAt(Distance(x - X, y - Y));

    /// <summary>How far out its light comes down to this many times the sky's noise, pixels.</summary>
    public double ReachOf(double light) => GiantStarFinder.GlarePx * Math.Pow(Math.Max(Glare / light, 1), 1 / Power);

    /// <summary>Whether its light at a place on the photo is more than <paramref name="least"/> times the sky's noise and stands out of the
    /// light <paramref name="star"/> has there.</summary>
    public bool StandsOutOf(GiantCandidate star, double x, double y, double least) => HeightOver(star, x, y, least) > 1;

    /// <summary>How many times as high its light at a place on the photo is as what stands out there: <paramref name="least"/> times the
    /// sky's noise, or a twentieth of the light <paramref name="star"/> has there.</summary>
    public double HeightOver(GiantCandidate star, double x, double y, double least)
    {
        const double ofStar = .05;
        return LightAt(x, y) / Math.Max(least, ofStar * star.LightAt(x, y));
    }

    /// <summary>
    /// This star as a giant beside it lets it be seen. The stars of a photo all fall off alike, but round one that stands in a giant's
    /// glow most of what is read far out is the giant's: it seems to fall five times as slowly, and to outshine the giant 90 px from
    /// itself where it ends after 35. Such a star falls as the giant does.
    /// </summary>
    public GiantCandidate InTheLightOf(GiantCandidate giant)
    {
        // What the giant has there, against what is read twice as far out round this star. A giant's light that far from it is up to six
        // times what it falls to by its first 24 px.
        const double much = .1;
        return Glare < giant.Glare && giant.LightAt(X, Y) > much * Glare * Fall ? this with { Fall = Math.Min(Fall, giant.Fall) } : this;
    }

    private static double Distance(double dx, double dy) => Math.Sqrt((dx * dx) + (dy * dy));

    // A nebula under a star makes its light seem to fall more slowly than any star's does.
    private double Power => -Math.Log2(Math.Clamp(Fall, .03, .17));
}

/// <summary>
/// Finds the giant stars of a photo: a bright top with light round it that is still many times the sky's noise well past the
/// star's own form, the same all the way round, and falls as fast as a star's. On a photo with a plate solution a catalogued star
/// must stand there too: a globular cluster far off looks much like a giant star, and a comet or a planet can.
/// </summary>
internal static class GiantStarFinder
{
    /// <summary>How far from the star its glare is read, pixels.</summary>
    public const int GlarePx = 12;

    /// <summary>Where the photo ends nearer to a giant than this, on any side, the giant is left to the remover.</summary>
    public const int EdgePx = 60;

    /// <summary>
    /// Where the photo shows hardly any sky further from a giant than this, on no side, the giant is left to the remover. Its glow and
    /// the ground under it are told apart by how they change with the distance, and the less of it there is the more is taken: cut to
    /// 300 px about a drawn giant up to .8 noises too much, at 240 px 1.1, and about one six times as bright 2.5 and 7.
    /// </summary>
    public const int FarSkyPx = 125;

    /// <summary>The most giants taken out of one photo, the strongest. It only bounds what a photo unlike any seen yet may cost, 10 to
    /// 35 s of processor time a giant: most photos have a few, two deep ones of the Pleiades some forty.</summary>
    public const int MostGiants = 120;

    private const int BlockPx = 16;

    // A star's top is all that is at least this share of its highest pixel.
    private const double Flat = .93;

    // What makes a bright spot a star, and a bright star a giant; measured, see docs/plans/star-remover-training.md, "Giant stars
    // by measurement".
    private const double MostFall = .35, LeastTop = 150, MostSkirt = .12, LeastBright = 10, LeastGlare = 40, LeastRound = .4;

    // Where a photo draws its stars wide, what is bright at GlarePx is still the star's own body, and that the remover knows how to
    // take: there the glare is asked for this many times as far out as a plain star of the photo comes down to half.
    private const double GlareHalves = 6;

    // How many times the ground's unevenness a giant's glare has to be. In a nebula as uneven as the star is bright nothing tells
    // the star's glow from the nebula's, and the measurement takes both: the remover does better there.
    private const double LeastOverUneven = 50;

    // How much of other stars' tops may stand right beside a giant, as a share of its own. A small companion is fitted and set aside
    // like any small star; one of an equal pair is burnt as wide, and would be left standing in the middle of what was taken.
    private const double MostBeside = .35;

    /// <summary>How far from a star its glow is read, and again three times as far out, pixels.</summary>
    public static readonly ImmutableArray<double> GlowsPx = [12, 18, 24, 32, 40];

    // The glow is the telescope's (and the haze's), so it falls off alike beside every star of a photo. A star that keeps this many
    // times what the others keep of theirs, and this many noises more, lights a nebula of its own, as Merope does: the measurement
    // would take the nebula with the star and leave a hole. Nearer than FarPx a star's own form counts too, so more is asked there,
    // but not on ground uneven by more than MostUneven noises, where a nebula is seen to stand: there what is more is the nebula's.
    private const double MostOfOthersNear = 1.7, MostOfOthersFar = 1.3, FarPx = 24, MostOverOthers = 6, MostUneven = 5;

    /// <summary>Two bright spots closer than this are one star found twice.</summary>
    public const int ApartPx = 2 * GlarePx;

    // How far from a giant its catalogue entry may stand. The catalogue's places are those of the year 2000, and the brightest
    // stars are often near ones that have moved since: Sirius by 35 arcsec, Alpha Centauri by 100.
    private const double EntryPx = 12, NearStarEntryArcsec = 120, NearStarMagnitude = 6;

    /// <summary>
    /// The bright stars of a photo, the strongest first: every one whose glow would be taken for a part of a giant beside it, the
    /// giants among them. One that is not burnt has no steep edge round its top on a photo that draws its stars wide; its glow
    /// reaches as far as any other's.
    /// </summary>
    /// <param name="planes">The photo's planes, one per colour; no data is 0 or no number.</param>
    /// <param name="width">The photo's width.</param>
    /// <param name="height">The photo's height.</param>
    public static List<GiantCandidate> BrightStars(float[][] planes, int width, int height)
    {
        var spots = Candidates(planes, width, height, LeastBright).FindAll(static spot => spot.Fall <= MostFall && spot.Top >= LeastTop);
        var stars = new List<GiantCandidate>();
        // Of two close together the one with a steep edge, which may be a giant, stands for both.
        foreach (var steep in (ReadOnlySpan<bool>)[true, false])
        {
            foreach (var spot in spots)
            {
                if (HasSteepEdge(spot) == steep
                    && stars.TrueForAll(other => Math.Max(Math.Abs(other.X - spot.X), Math.Abs(other.Y - spot.Y)) > ApartPx))
                {
                    stars.Add(spot);
                }
            }
        }
        stars.Sort(StrongestFirst);
        var sigma = Array.ConvertAll(planes, plane => SkyNoise(plane, width, height));
        var glows = new ImmutableArray<GlowReading?>[stars.Count];
        Parallel.For(0, glows.Length, k => glows[k] = GlowOf(planes, width, height, sigma, stars[k], stars));
        for (var k = 0; k < glows.Length; k++)
        {
            stars[k] = stars[k] with { Glow = glows[k] };
        }
        return stars;
    }

    // A star's glow, colour by colour, over ground so far out that a nebula round it is not in it, and only where no other star's
    // glow stands out.
    private static ImmutableArray<GlowReading?> GlowOf(float[][] planes, int width, int height, double[] sigma, GiantCandidate star, List<GiantCandidate> stars)
    {
        const double skyFromPx = 200, skyToPx = 260, burnt = .5, leastSeen = .25, leastOfOther = 2;
        const int skyApart = 4;
        var others = stars.FindAll(other => other != star
            && Math.Max(Math.Abs(other.X - star.X), Math.Abs(other.Y - star.Y)) < skyToPx + other.ReachOf(leastOfOther));
        var readings = ImmutableArray.CreateBuilder<GlowReading?>(planes.Length * GlowsPx.Length);
        for (var c = 0; c < planes.Length; c++)
        {
            var plane = planes[c];
            var sky = Light(skyFromPx, skyToPx, skyApart);
            var full = Middle(Ring(plane, width, height, star.X, star.Y, 0, 2)) - sky;
            foreach (var r in GlowsPx)
            {
                var (light, left) = (Light(r - 1, r + 1) - sky, Light((3 * r) - 1, (3 * r) + 1) - sky);
                // As weak as the weakest giant, so that none goes unread: a faint star can light a nebula as wide as itself many times over.
                readings.Add(light >= LeastGlare * sigma[c] && light <= burnt * full && double.IsFinite(left) ? new GlowReading(light / sigma[c], left / light) : null);
            }

            // The middle light of a ring's part that is this star's alone; none where that is less than a quarter of it.
            double Light(double from, double to, int step = 1)
            {
                var whole = Ring(plane, width, height, star.X, star.Y, from, to, step);
                var own = whole.FindAll(p => !others.Exists(other => other.StandsOutOf(star, star.X + p.Dx, star.Y + p.Dy, leastOfOther)));
                return own.Count > leastSeen * whole.Count ? Middle(own) : double.NaN;
            }
        }
        return readings.MoveToImmutable();
    }

    // A pixel's light, and how far across and down from the middle of its ring it stands.
    private readonly record struct RingPixel(double Light, double Dx, double Dy)
    {
        // The direction it stands in, as a share of a turn.
        public double Turn => (Math.Atan2(Dy, Dx) / (2 * Math.PI)) + .5;
    }

    private static double Middle(List<RingPixel> ring) => GiantMath.Median(ring.ConvertAll(static p => p.Light));

    // The pixels of a plane that have data, from one distance to another round a place.
    private static List<RingPixel> Ring(float[] plane, int width, int height, double cx, double cy, double from, double to, int step = 1)
    {
        var ring = new List<RingPixel>();
        for (var y = Math.Max(0, (int)(cy - to)); y <= Math.Min(height - 1, (int)(cy + to) + 1); y += step)
        {
            for (var x = Math.Max(0, (int)(cx - to)); x <= Math.Min(width - 1, (int)(cx + to) + 1); x += step)
            {
                var (dx, dy) = (x - cx, y - cy);
                var r = Math.Sqrt((dx * dx) + (dy * dy));
                if (r >= from && r < to && plane[(y * width) + x] is var v && float.IsFinite(v) && v != 0)
                {
                    ring.Add(new RingPixel(v, dx, dy));
                }
            }
        }
        return ring;
    }

    private static bool HasSteepEdge(GiantCandidate spot) => spot.Skirt <= MostSkirt;

    private static int StrongestFirst(GiantCandidate a, GiantCandidate b)
        => a.Glare != b.Glare ? b.Glare.CompareTo(a.Glare) : (a.Y, a.X).CompareTo((b.Y, b.X));

    /// <summary>
    /// How wide a photo draws its stars: how far from its middle one comes down to half, pixels. The middle value over the strongest
    /// of its plain stars, those that stand alone and are neither burnt nor near the noise; 0 where there are too few to say.
    /// </summary>
    /// <param name="planes">The photo's planes, one per colour; no data is 0 or no number.</param>
    /// <param name="width">The photo's width.</param>
    /// <param name="height">The photo's height.</param>
    public static double StarHalfPx(float[][] planes, int width, int height)
    {
        const double weakest = 60, strongest = 600;
        const int fewest = 5, enough = 300, farthestPx = 12;
        var sigma = Array.ConvertAll(planes, plane => SkyNoise(plane, width, height));
        var (across, down) = (width / BlockPx, height / BlockPx);
        if (across < 3 || down < 3 || Array.Exists(sigma, static s => !(s > 0)))
        {
            return 0;
        }

        // All colours together, in units of their noise.
        double LightAt(int i)
        {
            var sum = 0.0;
            for (var c = 0; c < planes.Length; c++)
            {
                sum += planes[c][i] / sigma[c];
            }
            return sum / Math.Sqrt(planes.Length);
        }
        ReadOnlySpan<int> ground = [BlockPx, -BlockPx, BlockPx * width, -BlockPx * width,
            (11 * width) + 11, (11 * width) - 11, (-11 * width) + 11, (-11 * width) - 11];
        Span<double> lights = stackalloc double[ground.Length];
        var (most, at) = HighestOfBlocks(planes, width, sigma, across, down);
        var plain = new List<(double Top, double Ground, int At)>();
        for (var row = 1; row < down - 1; row++)
        {
            for (var column = 1; column < across - 1; column++)
            {
                var k = (row * across) + column;
                var alone = true;
                for (var other = 0; other < 9; other++)
                {
                    var beside = k + (((other / 3) - 1) * across) + (other % 3) - 1;
                    alone &= beside == k || !(most[beside] >= most[k]);
                }
                if (!alone || !double.IsFinite(most[k]))
                {
                    continue;
                }
                for (var i = 0; i < ground.Length; i++)
                {
                    lights[i] = LightAt(at[k] + ground[i]);
                }
                var level = StatisticsHelper.MedianFast(lights);
                if (LightAt(at[k]) - level is >= weakest and <= strongest and var top)
                {
                    plain.Add((top, level, at[k]));
                }
            }
        }
        plain.Sort(static (a, b) => a.Top != b.Top ? b.Top.CompareTo(a.Top) : a.At.CompareTo(b.At));

        var halves = new List<double>();
        Span<double> sides = stackalloc double[4];
        foreach (var (top, level, i) in plain.GetRange(0, Math.Min(plain.Count, enough)))
        {
            var before = 1.0;
            for (var r = 1; r <= farthestPx; r++)
            {
                (sides[0], sides[1], sides[2], sides[3]) = (LightAt(i - r), LightAt(i + r), LightAt(i - (r * width)), LightAt(i + (r * width)));
                var now = (StatisticsHelper.MedianFast(sides) - level) / top;
                if (now < .5)
                {
                    halves.Add(r - 1 + ((before - .5) / (before - now)));
                    break;
                }
                before = now;
            }
        }
        return halves.Count < fewest ? 0 : GiantMath.Median(halves);
    }

    /// <summary>The giants among a photo's <see cref="BrightStars"/> that have no nebula of their own, the strongest first.</summary>
    /// <inheritdoc cref="GiantsByNebula"/>
    public static List<GiantCandidate> Giants(List<GiantCandidate> stars, double starHalfPx, CatalogueScene? catalogue)
        => GiantsByNebula(stars, starHalfPx, catalogue).Without;

    /// <summary>The giants among a photo's <see cref="BrightStars"/>, those that light a nebula of their own apart from the others, the
    /// strongest first, at most <see cref="MostGiants"/> in all.</summary>
    /// <param name="stars">The bright stars, the strongest first.</param>
    /// <param name="starHalfPx">The photo's <see cref="StarHalfPx"/>.</param>
    /// <param name="catalogue">What the catalogue says is on the photo; null or unsolved for a photo whose place on the sky is not
    /// known, where the shape alone decides.</param>
    public static (List<GiantCandidate> Without, List<GiantCandidate> With) GiantsByNebula(List<GiantCandidate> stars, double starHalfPx, CatalogueScene? catalogue)
    {
        var glarePx = Math.Max(GlarePx, GlareHalves * starHalfPx);
        var onEvenGround = stars.FindAll(static star => HasSteepEdge(star) && star.Glare >= LeastOverUneven * star.Uneven);
        var giants = onEvenGround.FindAll(star => star.LightAt(glarePx) >= LeastGlare && star.Round >= LeastRound && star.Beside <= MostBeside && star.Inside
            && (catalogue is not { Solved: true } || Catalogued(catalogue, star)));
        var without = giants.FindAll(star => !LightsANebula(star, onEvenGround));
        var with = giants.FindAll(star => !without.Contains(star));
        without = without.GetRange(0, Math.Min(without.Count, MostGiants));
        return (without, with.GetRange(0, Math.Min(with.Count, MostGiants - without.Count)));
    }

    // Whether a star keeps more of its light three times as far out than the telescope's glow does, in some colour and at some distance.
    // It takes four other stars to say so, and no one star's word is enough: one that stands in a hollow of a nebula has its light read
    // over ground brighter than its own, its glow seems to end early, and held against that every giant near it has too much.
    private static bool LightsANebula(GiantCandidate star, List<GiantCandidate> stars)
    {
        const int fewest = 4;
        for (var k = 0; k < star.Glow.Length; k++)
        {
            if (star.Glow[k] is not { } glow)
            {
                continue;
            }
            var others = new List<(double Kept, double Error)>();
            foreach (var other in stars)
            {
                if ((other.X, other.Y) != (star.X, star.Y) && other.Glow[k] is { } seen)
                {
                    // Any reading may be off by a noise.
                    others.Add((Math.Max(seen.Kept, 0) + (1 / seen.Light), 1 / seen.Light));
                }
            }
            others.Sort();
            var most = GlowsPx[k % GlowsPx.Length] < FarPx && star.Uneven <= MostUneven ? MostOfOthersNear : MostOfOthersFar;
            var more = others.Count >= fewest && KeepsMoreThan(TelescopeGlow(others));
            for (var i = 0; more && i < others.Count; i++)
            {
                more = KeepsMoreThan(TelescopeGlow([.. others[..i], .. others[(i + 1)..]]));
            }
            if (more)
            {
                return true;
            }

            bool KeepsMoreThan(double telescope) => glow.Kept > most * telescope && (glow.Kept - telescope) * glow.Light > MostOverOthers;
        }
        return false;
    }

    // What the telescope's glow keeps by what these stars keep, the least first: their low end, for a nebula only adds. Each has a say by
    // how well it can be read.
    private static double TelescopeGlow(List<(double Kept, double Error)> stars)
    {
        const double lowEnd = .15, alike = .05, atLeast = .0005;
        // Two stars of one photo agree to a twentieth at best, however bright they are.
        var differ = (alike * stars[stars.Count / 2].Kept) + atLeast;
        var (values, says) = (new double[stars.Count], new double[stars.Count]);
        for (var i = 0; i < values.Length; i++)
        {
            (values[i], says[i]) = (stars[i].Kept, 1 / ((stars[i].Error * stars[i].Error) + (differ * differ)));
        }
        return GiantMath.ByWeight(values, says, lowEnd);
    }

    private static bool Catalogued(CatalogueScene catalogue, GiantCandidate spot)
    {
        var nearStarPx = Math.Max(EntryPx, NearStarEntryArcsec / catalogue.PixelScaleArcsec);
        foreach (var star in catalogue.Stars)
        {
            var (dx, dy) = (star.X - spot.X, star.Y - spot.Y);
            var reach = star.Magnitude <= NearStarMagnitude ? nearStarPx : EntryPx;
            if ((dx * dx) + (dy * dy) <= reach * reach)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Every bright spot that may be a star with a glare of at least <paramref name="leastGlare"/> times the sky's noise, the
    /// strongest first, with what tells a star from anything else.
    /// </summary>
    /// <param name="planes">The photo's planes, one per colour; no data is 0 or no number.</param>
    /// <param name="width">The photo's width.</param>
    /// <param name="height">The photo's height.</param>
    /// <param name="leastGlare">The glare asked for.</param>
    public static List<GiantCandidate> Candidates(float[][] planes, int width, int height, double leastGlare)
    {
        var sigma = Array.ConvertAll(planes, plane => SkyNoise(plane, width, height));
        var (across, down) = (width / BlockPx, height / BlockPx);
        var found = new List<GiantCandidate>();
        if (across < 3 || down < 3 || Array.Exists(sigma, static s => !(s > 0)))
        {
            return found;
        }

        var (most, at) = HighestOfBlocks(planes, width, sigma, across, down);
        var tried = new List<int>();
        var sky = GiantMath.Median([.. most.Where(double.IsFinite)]);
        for (var k = 0; k < most.Length; k++)
        {
            var highest = double.IsFinite(most[k]);
            var (px, py) = (at[k] % width, at[k] / width);
            for (var y = Math.Max(0, (k / across) - 1); y <= Math.Min(down - 1, (k / across) + 1) && highest; y++)
            {
                for (var x = Math.Max(0, (k % across) - 1); x <= Math.Min(across - 1, (k % across) + 1); x++)
                {
                    // One far enough off is another star, however close its block is. All of a burnt star is about as high, and a small
                    // star beside it may have the highest pixel of all: both are looked at, and BrightStars keeps the stronger. Of two
                    // alike that are not burnt the first stands for both.
                    var other = (y * across) + x;
                    highest &= most[other] < most[k] || (most[other] == most[k] && other >= k) || !double.IsFinite(most[other])
                        || Math.Max(Math.Abs((at[other] % width) - px), Math.Abs((at[other] / width) - py)) > ApartPx
                        || (most[k] - sky >= LeastTop && most[k] - sky >= Flat * (most[other] - sky));
                }
            }
            if (highest)
            {
                tried.Add(at[k]);
            }
        }
        var looked = new GiantCandidate?[tried.Count];
        Parallel.For(0, looked.Length, k => looked[k] = LookAt(planes, width, height, sigma, tried[k], leastGlare));
        foreach (var candidate in looked)
        {
            if (candidate is { } spot)
            {
                found.Add(spot);
            }
        }
        found.Sort(StrongestFirst);
        return found;
    }

    // The highest light of every block, all colours together in units of their noise, and where it stands.
    private static (double[] Most, int[] At) HighestOfBlocks(float[][] planes, int width, double[] sigma, int across, int down)
    {
        var (most, at) = (new double[across * down], new int[across * down]);
        Parallel.For(0, most.Length, k =>
        {
            most[k] = double.NegativeInfinity;
            for (var y = k / across * BlockPx; y < ((k / across) + 1) * BlockPx; y++)
            {
                for (var x = k % across * BlockPx; x < ((k % across) + 1) * BlockPx; x++)
                {
                    var sum = 0.0;
                    for (var c = 0; c < planes.Length; c++)
                    {
                        sum += planes[c][(y * width) + x] / sigma[c];
                    }
                    if (sum > most[k])
                    {
                        (most[k], at[k]) = (sum, (y * width) + x);
                    }
                }
            }
        });
        return (most, at);
    }

    private static GiantCandidate? LookAt(float[][] planes, int width, int height, double[] sigma, int peak, double leastGlare)
    {
        const int topReach = 40, topSide = (2 * topReach) + 1, groundFromPx = 60, groundToPx = 100;
        const int quarters = 8;
        var (px, py) = (peak % width, peak / width);
        double SumAt(int x, int y)
        {
            var sum = 0.0;
            foreach (var plane in planes)
            {
                sum += plane[(y * width) + x];
            }
            return sum;
        }

        // Its top: all that is about as high as its peak and joined to it. A star close by has a top of its own.
        var least = Flat * SumAt(px, py);
        var seen = new bool[topSide * topSide];
        var (count, cx, cy) = TopAt(px, py);

        // Nearly every bright spot is a small star or a knot in a nebula. With a few pixels of the ground round it that shows, at a
        // hundredth of the work; what may still be a bright star is looked at in full.
        const int apart = 5;
        const double less = .7, more = 1.5;
        var topPx = Math.Sqrt(count / Math.PI);
        var skirtPx = Math.Max(3 * topPx, 6);
        var worthIt = false;
        for (var c = 0; c < planes.Length && !worthIt; c++)
        {
            var level = Middle(Ring(planes[c], groundFromPx, groundToPx, apart));
            var (light, full) = (LightAt(planes[c], GlarePx) - level, TopLight(planes[c]) - level);
            worthIt = light >= less * leastGlare * sigma[c] && full >= less * LeastTop * sigma[c]
                && LightAt(planes[c], 2 * GlarePx) - level <= more * MostFall * light;
        }
        if (!worthIt)
        {
            return null;
        }

        // The tops of the stars beside it. A pixel as high right at its own top is no star's.
        const double ownPx = 3;
        var beside = 0;
        for (var y = Math.Max(0, (int)cy - ApartPx); y <= Math.Min(height - 1, (int)cy + ApartPx); y++)
        {
            for (var x = Math.Max(0, (int)cx - ApartPx); x <= Math.Min(width - 1, (int)cx + ApartPx); x++)
            {
                if (SumAt(x, y) >= least && TopAt(x, y) is (> 0 and var size, var ox, var oy)
                    && Math.Max(Math.Abs(ox - cx), Math.Abs(oy - cy)) <= ApartPx && Math.Sqrt(((ox - cx) * (ox - cx)) + ((oy - cy) * (oy - cy))) > topPx + ownPx)
                {
                    beside += size;
                }
            }
        }

        // Its light at two distances over the ground further out, in the colour that shows it best.
        var (best, fall, round, top, skirt) = (0.0, 1.0, 0.0, 0.0, 1.0);
        var (around, noise, inside) = (new List<RingPixel>(), 1.0, false);
        for (var c = 0; c < planes.Length; c++)
        {
            var ground = Ring(planes[c], groundFromPx, groundToPx);
            var near = Ring(planes[c], GlarePx - 1, GlarePx + 1);
            if (ground.Count < 100 || near.Count < 40)
            {
                return null;
            }
            var level = Middle(ground);
            var light = Middle(near) - level;
            if (light / sigma[c] <= best)
            {
                continue;
            }
            best = light / sigma[c];
            (around, noise, inside) = (ground, sigma[c], AllRound(Ring(planes[c], EdgePx - 2, EdgePx)) && ShowsFarSky(planes[c], width, height, cx, cy));
            fall = (LightAt(planes[c], 2 * GlarePx) - level) / light;
            var full = TopLight(planes[c]) - level;
            top = full / sigma[c];
            skirt = (LightAt(planes[c], skirtPx) - level) / full;
            round = double.PositiveInfinity;
            for (var q = 0; q < quarters; q++)
            {
                var part = near.FindAll(p => (int)(p.Turn * quarters) % quarters == q);
                round = Math.Min(round, part.Count == 0 ? 0 : (Middle(part) - level) / light);
            }
        }
        return best >= leastGlare ? new GiantCandidate(cx, cy, topPx, best, fall, round, top, skirt, Unevenness(around) / noise, (double)beside / count, inside, []) : null;

        // How many pixels joined to this one are about as high as the peak, and their middle; none for one that was counted.
        (int Size, double X, double Y) TopAt(int fromX, int fromY)
        {
            var (size, sumX, sumY) = (0, 0L, 0L);
            var open = new Stack<(int X, int Y)>();
            Reach(fromX, fromY);
            while (open.TryPop(out var at))
            {
                (size, sumX, sumY) = (size + 1, sumX + at.X, sumY + at.Y);
                for (var y = at.Y - 1; y <= at.Y + 1; y++)
                {
                    for (var x = at.X - 1; x <= at.X + 1; x++)
                    {
                        Reach(x, y);
                    }
                }
            }
            return (size, (double)sumX / size, (double)sumY / size);

            void Reach(int x, int y)
            {
                if (x < 0 || y < 0 || x >= width || y >= height || Math.Abs(x - px) > topReach || Math.Abs(y - py) > topReach)
                {
                    return;
                }
                ref var known = ref seen[((y - py + topReach) * topSide) + x - px + topReach];
                if (!known && SumAt(x, y) >= least)
                {
                    open.Push((x, y));
                }
                known = true;
            }
        }

        double LightAt(float[] plane, double r) => Middle(Ring(plane, r - 1, r + 1));

        double TopLight(float[] plane) => Middle(Ring(plane, 0, 2));

        List<RingPixel> Ring(float[] plane, double from, double to, int step = 1) => GiantStarFinder.Ring(plane, width, height, cx, cy, from, to, step);
    }

    // Whether a ring 2 px wide has data all the way round: at least half of it in each of sixteen directions.
    private static bool AllRound(List<RingPixel> ring)
    {
        const int directions = 16;
        Span<int> seen = stackalloc int[directions];
        foreach (var pixel in ring)
        {
            seen[(int)(pixel.Turn * directions) % directions]++;
        }
        const double half = 2 * Math.PI * (EdgePx - 1) * 2 / directions / 2;
        foreach (var count in seen)
        {
            if (count < half)
            {
                return false;
            }
        }
        return true;
    }

    // Whether the photo has data at a hundred places further out than FarSkyPx, 8 px apart: some 6,400 pixels, on whichever side.
    private static bool ShowsFarSky(float[] plane, int width, int height, double cx, double cy)
    {
        const int stepPx = 8, enough = 100;
        const int reachPx = GiantStarMeasurement.WholeHalf;
        var seen = 0;
        for (var y = Math.Max(0, (int)cy - reachPx); y < Math.Min(height, (int)cy + reachPx) && seen < enough; y += stepPx)
        {
            for (var x = Math.Max(0, (int)cx - reachPx); x < Math.Min(width, (int)cx + reachPx); x += stepPx)
            {
                var (dx, dy, light) = (x - cx, y - cy, plane[(y * width) + x]);
                seen += (dx * dx) + (dy * dy) > FarSkyPx * FarSkyPx && light != 0 && float.IsFinite(light) ? 1 : 0;
            }
        }
        return seen >= enough;
    }

    // Half of what the middle two thirds of a ring's directions span, by the middle light of each: stars are not in it.
    private static double Unevenness(List<RingPixel> ring)
    {
        const int directions = 16, needs = 12;
        const double from = .16, to = .84;
        var parts = new List<double>?[directions];
        foreach (var pixel in ring)
        {
            (parts[(int)(pixel.Turn * directions) % directions] ??= []).Add(pixel.Light);
        }
        var middles = new List<double>(directions);
        foreach (var part in parts)
        {
            if (part is { Count: >= needs })
            {
                middles.Add(GiantMath.Median(part));
            }
        }
        if (middles.Count < directions / 2)
        {
            return double.PositiveInfinity;
        }
        middles.Sort();
        double At(double share)
        {
            var at = share * (middles.Count - 1);
            var k = (int)at;
            return middles[k] + ((at - k) * (middles[k + 1] - middles[k]));
        }
        return (At(to) - At(from)) / 2;
    }

    // The sky's noise in one colour, from second differences along rows: neither a slope nor a wide nebula is in them.
    private static double SkyNoise(float[] plane, int width, int height)
    {
        const int asked = 1_000_000;
        var step = Math.Max(1, (int)((long)width * height / asked));
        var sizes = new List<float>(asked + width);
        for (var y = 0; y < height; y += step)
        {
            for (var x = 1; x < width - 1; x++)
            {
                var i = (y * width) + x;
                if (plane[i - 1] != 0 && plane[i] != 0 && plane[i + 1] != 0 && (plane[i - 1] - (2 * plane[i]) + plane[i + 1]) is var bend && float.IsFinite(bend))
                {
                    sizes.Add(Math.Abs(bend));
                }
            }
        }
        return sizes.Count == 0 ? double.NaN : GiantMath.MadToSigma * GiantMath.Median(sizes) / Math.Sqrt(6);
    }
}
