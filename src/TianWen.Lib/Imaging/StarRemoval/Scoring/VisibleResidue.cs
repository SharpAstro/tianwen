using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Scoring;

/// <summary>The colour cast of a place where a star stood, against its surroundings.</summary>
public enum ResidueHue
{
    /// <summary>None that stands out.</summary>
    None = 0,

    Red = 1,
    Green = 2,
    Blue = 3,

    /// <summary>Red and blue are left, green is gone: what a remover leaves most often on bright nebula.</summary>
    Purple = 4,
}

/// <summary>What is still seen where a star stood.</summary>
/// <param name="SizePx">The width of the spot it was seen at, pixels.</param>
/// <param name="Brightness">How much brighter (or, negative, darker) it is than its surroundings, all colours together: about the natural
/// logarithm of the ratio on bright ground, in quarters of the noise on dark sky.</param>
/// <param name="BrightnessSpreads">That in spreads of the same reading at places without a star near it.</param>
/// <param name="Cast">How far its colours lie from their own mean, on the same scale.</param>
/// <param name="CastSpreads">That in the same spreads.</param>
/// <param name="Hue">The colour, where the cast by itself is seen.</param>
public readonly record struct SeenSpot(double SizePx, double Brightness, double BrightnessSpreads, double Cast, double CastSpreads, ResidueHue Hue)
{
    /// <summary>It is brighter or darker than its surroundings, not only another colour.</summary>
    public bool IsSeenByBrightness { get; init; }
}

/// <summary>What the star list says of a source of the photo.</summary>
public enum SourceKind
{
    /// <summary>Nothing for sure: it is fainter than the list goes there, lies beside something far brighter, or is a star the list may lack.</summary>
    Unsettled = 0,

    /// <summary>The listed stars at its place bring its light. It has to go.</summary>
    Star = 1,

    /// <summary>The list has every star as bright there, or the source lies on a galaxy, and it has next to none of its light: a galaxy, a knot of nebula, a cluster. It has
    /// to stay.</summary>
    NoStar = 2,
}

/// <summary>A source of the photo.</summary>
/// <param name="X">Its place, pixels.</param>
/// <param name="Y">Its place, pixels.</param>
/// <param name="Kind">What the star list says of it.</param>
/// <param name="Significance">Its height on the photo, in noises of the finder.</param>
/// <param name="Magnitude">What the photo's own brightness scale gives it.</param>
/// <param name="Share">The part of its light the listed stars bring.</param>
/// <param name="IsBurntOut">Its top is at the photo's ceiling.</param>
/// <param name="IsOnBrightGround">The ground under it is among the brightest tenth of the photo's.</param>
public readonly record struct PhotoSource(double X, double Y, SourceKind Kind, double Significance, double Magnitude, double Share, bool IsBurntOut, bool IsOnBrightGround);

/// <summary>What one starless picture did with the photo's sources, each array in the order of <see cref="VisibleResidue.Sources"/>.</summary>
/// <param name="Left">The part of a source's light that is left.</param>
/// <param name="Asked">Whether its place has to look like its surroundings: where a listed star stood, and where the picture took half of an
/// unsettled source's light or more (<see cref="TakenOutShare"/>), since what is left there is a leftover whatever it was. Never for what is no
/// star: that is lost, not left over.</param>
/// <param name="Seen">What is still seen there; null where nothing is, or nothing is asked.</param>
/// <param name="Chance">How often a clean picture would read the source seen: the share of the places without a source that pass the test the source gets,
/// a place counted once over every size it is tried at. 0 where nothing is asked. The sum over a group of sources is how many of it would be seen by
/// chance.</param>
public sealed record ResidueReading(ImmutableArray<double> Left, ImmutableArray<bool> Asked, ImmutableArray<SeenSpot?> Seen, ImmutableArray<double> Chance)
{
    /// <summary>A source that is no star and keeps less than this is lost.</summary>
    public const double LostShare = 0.2;

    /// <summary>And one that keeps this much is kept.</summary>
    public const double KeptShare = 0.8;

    /// <summary>An unsettled source that keeps less than this was taken out for a star.</summary>
    public const double TakenOutShare = 0.5;
}

/// <summary>
/// Both sides of a starless picture, by the star list of its plate-solved photo: which stars it still shows, as the eye sees them, and
/// how much it took of what is no star (#2245).
/// </summary>
/// <remarks>
/// <para><b>Why another measure.</b> <see cref="StarlessStarCheck"/> looks at the stars it finds on green, plane by plane, and asks whether
/// a place is flat; three purple spots in the ring nebula beside 30 Doradus passed every measure (2026-12-26): of the star's light 45 percent
/// was left in red, 28 in blue and nothing in green, so the mean of the colours, and green above all, looked clean. And no measure
/// asked what became of the sources that are no stars: of 708 on a photo of the Fornax cluster the shipped model erased 608.</para>
/// <para><b>What the eye sees.</b> Every colour is read on a scale that is linear at the noise and logarithmic over bright ground, so a spot counts
/// the same whatever stretch shows it. A spot is the mean of a disc less what the curved ground of the ring round it says there, at
/// three sizes: the star's own core, 2.5 times and 5 times that. It is seen where its brightness, or the cast of its colours, stands
/// <see cref="LeastSpreads"/> spreads over the same reading at places without a star within <see cref="NearPx"/>, and
/// <see cref="LeastContrast"/> off its surroundings. A star the photo shows clearly, over half of whose light is left, is also seen at the smallest size from
/// <see cref="HalfLeftSpreads"/> spreads, brighter than its surroundings. The curve through a ring on the flanks of a small bright cloud runs on upward, so a cloud with a flat top reads as
/// a hole in it; a spot therefore has to stand out from the ring's plain mean as well, the same way and by <see cref="LeastPlain"/>. A nebula full of structure has a
/// wide spread there, so its knots are not counted; and
/// <see cref="ResidueReading.Chance"/> says how often the test a source gets speaks up where nothing ever stood. Beside the photo's edge or pixels
/// without data a place is read only at the sizes whose ring has data all round, and where fewer of its frames reach by its own coarser grain.</para>
/// <para><b>Every place a source was taken from is asked about, listed or not.</b> A database of so many stars to the square degree ends early in a crowded
/// field (#2964), and what a remover leaves of a star it does not hold is a leftover all the same.</para>
/// </remarks>
public sealed class VisibleResidue
{
    /// <summary>A spot is seen from this many spreads of the ground's own variation.</summary>
    public const double LeastSpreads = 4.5;

    /// <summary>And from this contrast: 12 percent brighter, or a cast as strong, on bright ground.</summary>
    public const double LeastContrast = 0.12;

    /// <summary>And from this much off the plain mean of the ring round it, the same way.</summary>
    public const double LeastPlain = 0.5 * LeastContrast;

    /// <summary>How near the places without a star lie that a spot is compared with, pixels.</summary>
    public const double NearPx = 45.0;

    /// <summary>The sources asked about: this many noises of the finder and more.</summary>
    public const float LeastSignificance = 8f;

    // The sizes a spot is looked for at, in widths of a star's core; the largest only where so much of the star's own light would show there.
    private static readonly double[] Sizes = [1.0, 2.5, 5.0];
    private const double LeastOfAStar = 0.12, LeastOfAWing = 0.25;

    // A star the photo shows clearly, half of whose light is left, is seen from fewer spreads: a crowd's ground varies by its own stars.
    private const double HalfLeft = 0.5;

    /// <summary>The spreads a clearly shown star's spot is seen from, at the smallest size, where over half of its light is left.</summary>
    public const double HalfLeftSpreads = 2.5;

    // The scale's knee, in noises; and the photo's ceiling, as a share of its highest pixels.
    private const double KneeNoises = 4.0, CeilingShare = 0.6;

    // One place without a source to so many pixels, 127 within NearPx: with 29 of them (2026-12-26) a spot of 7.7 spreads read 13.9 in another draw of the places,
    // and of two draws' finds on one plate under half were the same.
    private const int PixelsToAnEmptyPlace = 50;

    private const int LeastNear = 12, EdgePx = 14;

    private readonly Image _photo;
    private readonly BitMatrix? _absent;
    private readonly int _colours, _width, _height;
    private readonly double[] _sky, _noise;

    private VisibleResidue(Image photo, BitMatrix? absent, double fwhm, ImmutableArray<PhotoSource> sources, double depth)
    {
        (_photo, _absent, _colours, _width, _height) = (photo, absent, Math.Min(3, photo.ChannelCount), photo.Width, photo.Height);
        (Fwhm, Sources, Depth) = (fwhm, sources, depth);
        (_sky, _noise) = (new double[_colours], new double[_colours]);
        for (var c = 0; c < _colours; c++)
        {
            (_sky[c], _noise[c]) = (SkyOf(photo.GetChannelSpan(c)), NoiseOf(photo.GetChannelSpan(c), _width));
        }
    }

    /// <summary>The photo's sources, brightest first.</summary>
    public ImmutableArray<PhotoSource> Sources { get; }

    /// <summary>The magnitude nineteen in twenty of the listed stars on the photo are brighter than.</summary>
    public double Depth { get; }

    /// <summary>The width of the photo's stars, pixels.</summary>
    public double Fwhm { get; }

    /// <summary>
    /// Reads the photo: its sources of <see cref="LeastSignificance"/> noises and more, and what <paramref name="listed"/> says of each. Null
    /// with the reason where the photo has no brightness scale to ask the list by.
    /// </summary>
    /// <param name="photo">The stacked photo, mono or three colours. It is read in place, so it must stay as it is while this is asked.</param>
    /// <param name="listed">The star list's stars at their places on it (<see cref="CatalogFrameStars"/>).</param>
    /// <param name="objects">What the deep sky catalogue has on it: what the list has no star for on a galaxy is a part of the galaxy. Null where nobody read it.</param>
    /// <param name="logger">Told the brightness scale.</param>
    /// <param name="cancellationToken">Ends the read.</param>
    public static async Task<(VisibleResidue? Residue, string? Why)> OpenAsync(
        Image photo, IReadOnlyList<FrameStar> listed, CatalogueScene? objects = null, ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        if (photo.ChannelCount == 2)
        {
            return (null, "a photo of two channels is neither mono nor colour");
        }
        var fwhm = MasterAlignment.MedianFwhm(await MasterAlignment.FindStarsAsync(photo, cancellationToken));
        return fwhm > 0
            ? await Task.Run(() => Judge(photo, listed, objects?.FarGalaxies ?? [], fwhm, logger, cancellationToken), cancellationToken)
            : (null, "no star is found on the photo, so nothing says how wide its stars are");
    }

    private static (VisibleResidue? Residue, string? Why) Judge(
        Image photo, IReadOnlyList<FrameStar> listed, IReadOnlyList<GalaxyNuclei.Ellipse> galaxies, double fwhm, ILogger? logger, CancellationToken cancellationToken)
    {
        var (width, height) = (photo.Width, photo.Height);
        var lum = GalaxyNuclei.Luminance(photo);
        var absent = photo.AbsentPixels();
        var (found, skyMap) = PointSourceFinder.Find(lum, width, height, absent, fwhm, LeastSignificance);
        cancellationToken.ThrowIfCancellationRequested();
        using var rms = ScratchMemory.Rent<float>(lum.Length);
        using var ground = ScratchMemory.Rent<float>(lum.Length);
        skyMap.FillRms(rms.GetSpan());
        skyMap.FillBackground(ground.GetSpan());
        double Light(PointSource s) => s.Significance * (double)rms.GetSpan()[(s.PeakY * width) + s.PeakX];
        var ceiling = CeilingShare * Rank(lum, absent, width, 0.99995);
        var middle = Rank(ground.GetSpan(), absent, width, 0.5);
        var bright = Rank(ground.GetSpan(), absent, width, 0.9);
        if (CatalogueWitness.Read(listed, found, Light, fwhm, ceiling - middle, logger, galaxies) is not { } witness)
        {
            return (null, "too few of its lone stars have a listed one, so it has no brightness scale to ask the list by");
        }
        var said = witness.Judge(found, Light);
        var core = Probe.Of(Sizes[0], fwhm);
        var sources = ImmutableArray.CreateBuilder<PhotoSource>(found.Length);
        for (var i = 0; i < found.Length; i++)
        {
            var s = found[i];
            if (s.PeakX < EdgePx || s.PeakY < EdgePx || s.PeakX >= width - EdgePx || s.PeakY >= height - EdgePx
                || !core.IsWhole(absent, width, height, s.PeakX, s.PeakY))
            {
                continue;
            }
            var at = (s.PeakY * width) + s.PeakX;
            var burntOut = lum[at] >= ceiling;
            var kind = said[i].Word is CatalogueWord.Star ? SourceKind.Star : said[i].IsSurelyNoStar && !burntOut ? SourceKind.NoStar : SourceKind.Unsettled;
            sources.Add(new PhotoSource(s.X, s.Y, kind, s.Significance, witness.MagnitudeOf(Light(s)), said[i].Share, burntOut, ground.GetSpan()[at] >= bright));
        }
        var magnitudes = listed.Where(static s => float.IsFinite(s.Magnitude)).Select(static s => s.Magnitude).ToArray();
        return (new VisibleResidue(photo, absent, fwhm, sources.ToImmutable(),
            magnitudes.Length > 0 ? StatisticsHelper.PercentileFast(magnitudes, 0.95) : double.NaN), null);
    }

    /// <summary>What <paramref name="starless"/>, a picture of this photo without its stars and on its scale, still shows and what it took.</summary>
    /// <exception cref="InvalidDataException">It is not of the photo's size.</exception>
    public ResidueReading Read(Image starless, CancellationToken cancellationToken = default)
    {
        if (starless.Width != _width || starless.Height != _height || Math.Min(3, starless.ChannelCount) != _colours)
        {
            throw new InvalidDataException($"The picture is {starless.Width}x{starless.Height} with {starless.ChannelCount} channels, the photo {_width}x{_height} with {_photo.ChannelCount}.");
        }
        var places = Sources.Select(static s => (s.X, s.Y)).ToArray();
        var core = Probe.Of(Sizes[0], Fwhm);

        // A source's own height over its ground, on the photo's linear scale in units of the knee, and the part of it that is left.
        var (peak, left, asked, on) = (new double[places.Length][], new double[places.Length], new bool[places.Length], new double[places.Length]);
        Over(places.Length, cancellationToken, i =>
        {
            var (x, y) = At(places[i]);
            peak[i] = Array.ConvertAll(core.Read(_photo, x, y, Linear), v => v / core.ShareOfAPeak);
            left[i] = peak[i].Average() is var had and > 0 ? core.Read(starless, x, y, Linear).Average() / core.ShareOfAPeak / had : double.NaN;
            asked[i] = Sources[i].Kind is SourceKind.Star || (Sources[i].Kind is SourceKind.Unsettled && left[i] < ResidueReading.TakenOutShare);
            on[i] = core.Read(_photo, x, y, Scaled).Average();
        });

        var seen = new SeenSpot?[places.Length];
        // The sizes each source is tried at, a bit to a size; and, where the lower limit is open to it, the light it had.
        var (tried, halfOpen) = (new int[places.Length], new double?[places.Length]);
        // How often the test speaks up is asked of one set of places for every size, those clear of a source and whole at the largest, so that
        // a place counts once however many sizes a source is tried at.
        var clean = EmptyPlaces(places, Probe.Of(Sizes[^1], Fwhm));
        var (passes, mayBeHalf, light) = (new int[clean.Count], new bool[clean.Count], new double[clean.Count]);
        using var read = new ScaledPicture(starless, this, cancellationToken);
        for (var z = 0; z < Sizes.Length; z++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var probe = z == 0 ? core : Probe.Of(Sizes[z], Fwhm);
            var empty = EmptyPlaces(places, probe);
            var spots = new Spot[empty.Count];
            Over(empty.Count, cancellationToken, i => spots[i] = probe.At(read, empty[i].X, empty[i].Y));
            var near = new CatalogueWitness.CellList(empty.Count, i => (empty[i].X, empty[i].Y));
            var all = Spread.Of(spots);
            var size = z;
            Over(places.Length, cancellationToken, i =>
            {
                var (x, y) = At(places[i]);
                if (!asked[i] || !probe.IsWhole(_absent, _width, _height, x, y))
                {
                    return;
                }
                var spot = probe.At(read, x, y);
                var spread = Spread.Near(spots, near, places[i], all).AtGrain(spot.Grain);
                var ground = probe.GroundAt(starless, x, y, Linear);
                var would = 0.0;
                for (var c = 0; c < ground.Length; c++)
                {
                    would = Math.Max(would, Math.Asinh(ground[c] + (peak[i][c] * probe.ShareOfAPeak)) - Math.Asinh(ground[c]));
                }
                if (would <= (size == 0 ? LeastOfAStar : LeastOfAWing))
                {
                    return;
                }
                tried[i] |= 1 << size;
                var (brightness, spreads, cast) = (spot.Brightness - spread.Middle, (spot.Brightness - spread.Middle) / spread.Brightness, spot.Cast / spread.Cast);
                var clear = size == 0 && on[i] > Math.Max(3.0 * spread.Brightness, 2.0 * LeastContrast);
                if (clear)
                {
                    halfOpen[i] = peak[i].Average();
                }
                var byBrightness = SeenByBrightness(spot, spread, LeastSpreads) || (clear && left[i] > HalfLeft && brightness > 0.0 && SeenByBrightness(spot, spread, HalfLeftSpreads));
                var byColour = SeenByColour(spot, spread);
                if (!byBrightness && !byColour)
                {
                    return;
                }
                var strength = Math.Max(byBrightness ? Math.Abs(spreads) : 0.0, byColour ? cast : 0.0);
                if (seen[i] is { } before && Math.Max(before.IsSeenByBrightness ? Math.Abs(before.BrightnessSpreads) : 0.0, before.Hue is ResidueHue.None ? 0.0 : before.CastSpreads) >= strength)
                {
                    return;
                }
                seen[i] = new SeenSpot(2.0 * probe.CorePx, brightness, spreads, spot.Cast, cast, byColour ? spot.Hue : ResidueHue.None) { IsSeenByBrightness = byBrightness };
            });
            Over(clean.Count, cancellationToken, k =>
            {
                var (x, y) = clean[k];
                var spot = probe.At(read, x, y);
                var spread = Spread.Near(spots, near, (x, y), all).AtGrain(spot.Grain);
                if (SeenByBrightness(spot, spread, LeastSpreads) || SeenByColour(spot, spread))
                {
                    passes[k] |= 1 << size;
                }
                if (size == 0)
                {
                    mayBeHalf[k] = spot.Brightness > spread.Middle && SeenByBrightness(spot, spread, HalfLeftSpreads);
                    light[k] = probe.Read(starless, x, y, Linear).Average() / probe.ShareOfAPeak;
                }
            });
        }

        var chances = new CleanPlaces([.. Enumerable.Range(0, clean.Count).Select(k => new CleanPlace(passes[k], mayBeHalf[k], light[k]))]);
        var chance = Enumerable.Range(0, places.Length).Select(i => asked[i] ? chances.Chance(tried[i], halfOpen[i]) : 0.0);
        return new ResidueReading([.. left], [.. asked], [.. seen], [.. chance]);
    }

    // The test of a spot's brightness, and of its colour: the one a source gets, and a place without a source.
    private static bool SeenByBrightness(in Spot spot, in Spread spread, double leastSpreads)
    {
        var brightness = spot.Brightness - spread.Middle;
        return Math.Abs(brightness) > Math.Max(LeastContrast, leastSpreads * spread.Brightness) && spot.IsPlainToSee(brightness);
    }

    private static bool SeenByColour(in Spot spot, in Spread spread)
        => spot.Cast > Math.Max(LeastContrast, LeastSpreads * spread.Cast) && spot.PlainCast > LeastPlain;

    /// <summary>What the test says of a place without a source: the sizes it passes at, a bit to a size; whether it passes the lower limit of
    /// <see cref="HalfLeftSpreads"/> at the smallest; and the light the picture has there over its ground.</summary>
    internal readonly record struct CleanPlace(int Passes, bool MayBeHalf, double Light);

    /// <summary>How often the places without a source pass the test a source gets.</summary>
    internal sealed class CleanPlaces(ImmutableArray<CleanPlace> places)
    {
        private readonly Dictionary<int, (int Passing, double[] Lights)> _bySizes = [];

        /// <summary>
        /// The share of the places that pass at any of the sizes <paramref name="tried"/>, each counted once. Where the lower limit is open to the
        /// source, which had the light <paramref name="had"/>, a place also passes by it when what it reads is over half of that.
        /// </summary>
        public double Chance(int tried, double? had)
        {
            if (places.Length == 0)
            {
                return 0.0;
            }
            if (!_bySizes.TryGetValue(tried, out var at))
            {
                var rest = places.Where(p => (p.Passes & tried) == 0 && (tried & 1) != 0 && p.MayBeHalf).Select(static p => p.Light).Order().ToArray();
                _bySizes[tried] = at = (places.Count(p => (p.Passes & tried) != 0), rest);
            }
            var more = 0;
            if (had is > 0.0 and var light)
            {
                var found = Array.BinarySearch(at.Lights, HalfLeft * light);
                var over = found < 0 ? ~found : found;
                while (over < at.Lights.Length && at.Lights[over] <= HalfLeft * light)
                {
                    over++;
                }
                more = at.Lights.Length - over;
            }
            return (double)(at.Passing + more) / places.Length;
        }
    }

    // The scale a spot is read on: the light over the sky, in units of the knee, linear below it and logarithmic above.
    private double Scaled(float value, int channel) => Math.Asinh(Linear(value, channel));

    private double Linear(float value, int channel) => (value - _sky[channel]) / (KneeNoises * _noise[channel]);

    private (int X, int Y) At((double X, double Y) place) => (Math.Clamp((int)Math.Round(place.X), 0, _width - 1), Math.Clamp((int)Math.Round(place.Y), 0, _height - 1));

    // Places on a grid with no source at them, each near enough to one to be compared with it; at most so many, drawn at random.
    private List<(int X, int Y)> EmptyPlaces((double X, double Y)[] sources, Probe probe)
    {
        var step = Math.Max(4, (int)Math.Round(1.5 * probe.CorePx));
        var (columns, rows) = ((_width - (step / 2) + step - 1) / step, (_height - (step / 2) + step - 1) / step);
        var (taken, wanted) = (new bool[columns * rows], new bool[columns * rows]);
        foreach (var (x, y) in sources)
        {
            Mark(taken, x, y, (1.2 * Fwhm) + probe.CorePx);
            Mark(wanted, x, y, NearPx);
        }
        var places = new List<(int X, int Y)>();
        for (var i = 0; i < taken.Length; i++)
        {
            var (x, y) = ((step / 2) + (i % columns * step), (step / 2) + (i / columns * step));
            if (wanted[i] && !taken[i] && probe.IsWhole(_absent, _width, _height, x, y))
            {
                places.Add((x, y));
            }
        }
        var most = Math.Max(1, _width * _height / PixelsToAnEmptyPlace);
        if (places.Count > most)
        {
            var random = new Random(1);
            for (var i = 0; i < most; i++)
            {
                var j = random.Next(i, places.Count);
                (places[i], places[j]) = (places[j], places[i]);
            }
            places.RemoveRange(most, places.Count - most);
        }
        return places;

        void Mark(bool[] grid, double x, double y, double radius)
        {
            var (first, last) = (Column(x - radius), Column(x + radius));
            for (var row = Math.Max(0, Column(y - radius)); row <= Math.Min(rows - 1, Column(y + radius) + 1); row++)
            {
                for (var column = Math.Max(0, first); column <= Math.Min(columns - 1, last + 1); column++)
                {
                    var (dx, dy) = ((step / 2) + (column * step) - x, (step / 2) + (row * step) - y);
                    grid[(row * columns) + column] |= (dx * dx) + (dy * dy) <= radius * radius;
                }
            }
        }

        int Column(double at) => (int)Math.Floor((at - (step / 2)) / step);
    }

    private static void Over(int count, CancellationToken cancellationToken, Action<int> body)
        => Parallel.For(0, count, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) }, body);

    // The value a share of the plane's pixels lies under, off every eleventh one that has data.
    private static double Rank(ReadOnlySpan<float> plane, BitMatrix? absent, int width, double share)
    {
        var values = new List<float>((plane.Length / 11) + 1);
        for (var i = 0; i < plane.Length; i += 11)
        {
            if (float.IsFinite(plane[i]) && !(absent is { } mask && mask[i / width, i % width]))
            {
                values.Add(plane[i]);
            }
        }
        return values.Count > 0 ? StatisticsHelper.PercentileFast(values.ToArray(), share) : double.PositiveInfinity;
    }

    // The level of the dark sky: a fifth of the pixels lie under it.
    private static double SkyOf(ReadOnlySpan<float> plane)
    {
        var values = new List<float>((plane.Length / 7) + 1);
        for (var i = 0; i < plane.Length; i += 7)
        {
            if (float.IsFinite(plane[i]) && plane[i] != 0f)
            {
                values.Add(plane[i]);
            }
        }
        return values.Count > 0 ? StatisticsHelper.PercentileFast(values.ToArray(), 0.2) : 0.0;
    }

    // The noise of a plane, off the steps between neighbours in every second row.
    private static double NoiseOf(ReadOnlySpan<float> plane, int width)
    {
        var steps = new List<float>((plane.Length / 4) + 1);
        for (var row = 0; row + width <= plane.Length; row += 2 * width)
        {
            for (var x = 0; x + 1 < width; x += 2)
            {
                var step = MathF.Abs(plane[row + x + 1] - plane[row + x]);
                if (float.IsFinite(step) && step != 0f)
                {
                    steps.Add(step);
                }
            }
        }
        return steps.Count > 0 ? Math.Max(1.4826 * StatisticsHelper.MedianFast(steps.ToArray()) / Math.Sqrt(2.0), 1e-12) : 1e-12;
    }

    // What a probe says of one place: how much brighter it is than its surroundings, by how much each colour differs from that, and the grain round it. Plain is its
    // brightness over the ring's mean, and PlainCast how much of its cast it has against the ring's mean colour.
    private readonly record struct Spot(double Brightness, double Cast, ResidueHue Hue, double Grain, double Plain, double PlainCast)
    {
        public bool IsPlainToSee(double brightness) => Math.Sign(brightness) * Plain > LeastPlain;

        public static Spot Of(double[] colours, double[] plain, double grain)
        {
            var (brightness, overTheRing) = (colours.Average(), plain.Average());
            if (colours.Length < 3)
            {
                return new Spot(brightness, 0.0, ResidueHue.None, grain, overTheRing, 0.0);
            }
            var (r, g, b) = (colours[0] - brightness, colours[1] - brightness, colours[2] - brightness);
            var cast = Math.Sqrt((r * r) + (g * g) + (b * b));
            var plainCast = cast > 0.0 ? ((r * (plain[0] - overTheRing)) + (g * (plain[1] - overTheRing)) + (b * (plain[2] - overTheRing))) / cast : 0.0;
            var hue = g < Math.Min(r, b) && Math.Min(r, b) - g > 0.3 * (Math.Max(r, b) - g) ? ResidueHue.Purple
                : r >= g && r >= b ? ResidueHue.Red
                : g >= b ? ResidueHue.Green
                : ResidueHue.Blue;
            return new Spot(brightness, cast, hue, grain, overTheRing, plainCast);
        }
    }

    // How much the ground itself varies, by the places without a star: near one place, never under half of what it does over the photo. Grain is those places' own.
    private readonly record struct Spread(double Middle, double Brightness, double Cast, double Grain)
    {
        // What the middle of three colours' own noise reads, against the spread it stands for.
        private const double CastScale = 1.2;

        // One place's grain is read off some eighty steps, so it counts from this much over its neighbours'.
        private const double LeastRougher = 1.2;

        public static Spread Of(Spot[] spots)
        {
            if (spots.Length == 0)
            {
                return new Spread(0.0, double.PositiveInfinity, double.PositiveInfinity, 0.0);
            }
            var (_, mad) = StatisticsHelper.MedianAndMad(Array.ConvertAll(spots, static s => s.Brightness));
            return new Spread(0.0, Math.Max(1.4826 * mad, 1e-9), Math.Max(CastScale * StatisticsHelper.MedianFast(Array.ConvertAll(spots, static s => s.Cast)), 1e-9), GrainOf(spots));
        }

        public static Spread Near(Spot[] spots, CatalogueWitness.CellList places, (double X, double Y) at, Spread all)
        {
            var near = places.Within(at.X, at.Y, NearPx).Select(i => spots[i]).ToArray();
            if (near.Length < LeastNear)
            {
                return new Spread(0.0, 2.0 * all.Brightness, 2.0 * all.Cast, all.Grain);
            }
            var (middle, mad) = StatisticsHelper.MedianAndMad(Array.ConvertAll(near, static s => s.Brightness));
            return new Spread(middle, Math.Max(1.4826 * mad, 0.5 * all.Brightness),
                Math.Max(CastScale * StatisticsHelper.MedianFast(Array.ConvertAll(near, static s => s.Cast)), 0.5 * all.Cast), GrainOf(near));
        }

        /// <summary>The same where the picture has this grain. A place in the photo's last rows, which fewer of its frames reach, varies more than those a little further in.</summary>
        public Spread AtGrain(double grain)
            => grain > LeastRougher * Grain && Grain > 0.0 ? this with { Brightness = Brightness * grain / Grain, Cast = Cast * grain / Grain } : this;

        private static double GrainOf(Spot[] spots) => StatisticsHelper.MedianFast(Array.ConvertAll(spots, static s => s.Grain));
    }

    // A picture on the scale that a spot is read on: every pixel as it is and as the middle one of its three by three, and the step to its right hand neighbour, of the
    // colours' mean. Worked out once: a ring has hundreds of pixels, and there are hundreds of thousands of rings to a photo.
    private sealed class ScaledPicture : IDisposable
    {
        private readonly ScratchMemory<float> _planes;
        private readonly int _pixels;

        public ScaledPicture(Image picture, VisibleResidue photo, CancellationToken cancellationToken)
        {
            (Colours, Width, _pixels) = (photo._colours, picture.Width, picture.Width * picture.Height);
            _planes = ScratchMemory.Rent<float>(((2 * Colours) + 1) * _pixels);
            var (width, height) = (picture.Width, picture.Height);
            Over(height, cancellationToken, y =>
            {
                Span<float> nine = stackalloc float[9];
                for (var c = 0; c < Colours; c++)
                {
                    var plane = picture.GetChannelSpan(c);
                    var light = Row(c, y);
                    var middle = Row(Colours + c, y);
                    for (var x = 0; x < width; x++)
                    {
                        light[x] = (float)photo.Scaled(Probe.ValueAt(plane, width, height, x, y), c);
                        middle[x] = (float)photo.Scaled(Probe.MiddleOfNine(plane, width, height, x, y, nine), c);
                    }
                }
                var steps = Row(2 * Colours, y);
                for (var x = 0; x + 1 < width; x++)
                {
                    var step = 0f;
                    for (var c = 0; c < Colours; c++)
                    {
                        step += Row(c, y)[x + 1] - Row(c, y)[x];
                    }
                    steps[x] = MathF.Abs(step) / Colours;
                }
                steps[width - 1] = 0f;
            });
        }

        public int Colours { get; }

        public int Width { get; }

        public ReadOnlySpan<float> Light(int colour) => Plane(colour);

        public ReadOnlySpan<float> Middle(int colour) => Plane(Colours + colour);

        public ReadOnlySpan<float> Steps => Plane(2 * Colours);

        public void Dispose() => ((IDisposable)_planes).Dispose();

        private Span<float> Plane(int at) => _planes.GetSpan().Slice(at * _pixels, _pixels);

        private Span<float> Row(int plane, int y) => _planes.GetSpan().Slice((plane * _pixels) + (y * Width), Width);
    }

    // One size of spot: the pixels of its disc, and of the ring round it with the weights that say what a second order surface through them
    // has at the disc. A ring pixel is read as the middle one of its three by three, so a single hot one says nothing.
    private sealed class Probe
    {
        private readonly (int X, int Y)[] _core, _ring;
        private readonly double[] _weights;
        private readonly int _reach;

        private Probe(double corePx, (int X, int Y)[] core, (int X, int Y)[] ring, double[] weights, int reach, double share)
            => (CorePx, _core, _ring, _weights, _reach, ShareOfAPeak) = (corePx, core, ring, weights, reach, share);

        /// <summary>The disc's radius.</summary>
        public double CorePx { get; }

        /// <summary>What it reads of a star of height 1.</summary>
        public double ShareOfAPeak { get; }

        public static Probe Of(double size, double fwhm)
        {
            var core = Math.Max(1.0, 0.5 * fwhm * size);
            var (inner, outer) = ((1.6 * core) + 1.5, (2.6 * core) + 2.5);
            var reach = (int)Math.Ceiling(outer);
            var (disc, ring) = (new List<(int X, int Y)>(), new List<(int X, int Y)>());
            for (var y = -reach; y <= reach; y++)
            {
                for (var x = -reach; x <= reach; x++)
                {
                    var d = Math.Sqrt((x * x) + (y * y));
                    if (d <= core)
                    {
                        disc.Add((x, y));
                    }
                    else if (d >= inner && d <= outer)
                    {
                        ring.Add((x, y));
                    }
                }
            }
            // The surface's value at the disc is a weighted sum of the ring's pixels: the least squares solution's own.
            var normal = new double[6, 7];
            Span<double> terms = stackalloc double[6];
            foreach (var (x, y) in ring)
            {
                Terms(x / outer, y / outer, terms);
                for (var i = 0; i < 6; i++)
                {
                    for (var j = 0; j < 6; j++)
                    {
                        normal[i, j] += terms[i] * terms[j];
                    }
                }
            }
            foreach (var (x, y) in disc)
            {
                Terms(x / outer, y / outer, terms);
                for (var i = 0; i < 6; i++)
                {
                    normal[i, 6] += terms[i] / disc.Count;
                }
            }
            var solved = Solve(normal);
            var weights = new double[ring.Count];
            for (var k = 0; k < weights.Length; k++)
            {
                Terms(ring[k].X / outer, ring[k].Y / outer, terms);
                for (var i = 0; i < 6; i++)
                {
                    weights[k] += terms[i] * solved[i];
                }
            }
            double Star((int X, int Y) at) => Math.Pow(1.0 + (((at.X * at.X) + (at.Y * at.Y)) / (fwhm * fwhm) * 4.0 * (Math.Pow(2.0, 1.0 / 2.5) - 1.0)), -2.5);
            return new Probe(core, [.. disc], [.. ring], weights, reach, disc.Average(Star) - ring.Select((at, k) => weights[k] * Star(at)).Sum());
        }

        private static void Terms(double x, double y, Span<double> terms)
            => (terms[0], terms[1], terms[2], terms[3], terms[4], terms[5]) = (1.0, x, y, x * x, x * y, y * y);

        private static double[] Solve(double[,] m)
        {
            for (var i = 0; i < 6; i++)
            {
                var pivot = i;
                for (var r = i + 1; r < 6; r++)
                {
                    pivot = Math.Abs(m[r, i]) > Math.Abs(m[pivot, i]) ? r : pivot;
                }
                for (var c = 0; c < 7; c++)
                {
                    (m[i, c], m[pivot, c]) = (m[pivot, c], m[i, c]);
                }
                for (var r = 0; r < 6; r++)
                {
                    if (r != i)
                    {
                        var factor = m[r, i] / m[i, i];
                        for (var c = i; c < 7; c++)
                        {
                            m[r, c] -= factor * m[i, c];
                        }
                    }
                }
            }
            var x = new double[6];
            for (var i = 0; i < 6; i++)
            {
                x[i] = m[i, 6] / m[i, i];
            }
            return x;
        }

        /// <summary>Whether every pixel it reads there has data on the photo.</summary>
        public bool IsWhole(BitMatrix? absent, int width, int height, int x, int y)
        {
            if (x < _reach + 1 || y < _reach + 1 || x >= width - _reach - 1 || y >= height - _reach - 1)
            {
                return false;
            }
            if (absent is { } mask)
            {
                foreach (var (dx, dy) in _ring)
                {
                    if (mask[y + dy, x + dx])
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        /// <summary>The disc's mean over its ground, per colour.</summary>
        public double[] Read(Image image, int x, int y, Func<float, int, double> scale)
        {
            var result = GroundAt(image, x, y, scale);
            for (var c = 0; c < result.Length; c++)
            {
                var plane = image.GetChannelSpan(c);
                var sum = 0.0;
                foreach (var (dx, dy) in _core)
                {
                    sum += scale(ValueAt(plane, image.Width, image.Height, x + dx, y + dy), c);
                }
                result[c] = (sum / _core.Length) - result[c];
            }
            return result;
        }

        /// <summary>What it says of a place whose ring lies on the picture.</summary>
        public Spot At(ScaledPicture picture, int x, int y)
        {
            var at = (y * picture.Width) + x;
            var (colours, plain) = (new double[picture.Colours], new double[picture.Colours]);
            for (var c = 0; c < colours.Length; c++)
            {
                var light = picture.Light(c);
                var middle = picture.Middle(c);
                var (sum, ground, ring) = (0.0, 0.0, 0.0);
                foreach (var (dx, dy) in _core)
                {
                    sum += light[at + (dy * picture.Width) + dx];
                }
                for (var k = 0; k < _ring.Length; k++)
                {
                    var value = middle[at + (_ring[k].Y * picture.Width) + _ring[k].X];
                    (ground, ring) = (ground + (_weights[k] * value), ring + value);
                }
                (colours[c], plain[c]) = ((sum / _core.Length) - ground, (sum / _core.Length) - (ring / _ring.Length));
            }
            // The grain of the ring: the middle step between its neighbouring pixels, of the colours' mean that the brightness is read on.
            var steps = picture.Steps;
            Span<float> here = _ring.Length <= 2048 ? stackalloc float[_ring.Length] : new float[_ring.Length];
            for (var k = 0; k < here.Length; k++)
            {
                here[k] = steps[at + (_ring[k].Y * picture.Width) + _ring[k].X];
            }
            return Spot.Of(colours, plain, StatisticsHelper.MedianFast(here));
        }

        /// <summary>What the ring says the ground at the disc is, per colour.</summary>
        public double[] GroundAt(Image image, int x, int y, Func<float, int, double> scale)
        {
            var result = new double[Math.Min(3, image.ChannelCount)];
            Span<float> nine = stackalloc float[9];
            for (var c = 0; c < result.Length; c++)
            {
                var plane = image.GetChannelSpan(c);
                for (var k = 0; k < _ring.Length; k++)
                {
                    result[c] += _weights[k] * scale(MiddleOfNine(plane, image.Width, image.Height, x + _ring[k].X, y + _ring[k].Y, nine), c);
                }
            }
            return result;
        }

        public static float ValueAt(ReadOnlySpan<float> plane, int width, int height, int x, int y)
            => plane[(Math.Clamp(y, 0, height - 1) * width) + Math.Clamp(x, 0, width - 1)] is var v && float.IsFinite(v) ? v : 0f;

        // Nineteen exchanges put the middle one of nine in its place.
        public static float MiddleOfNine(ReadOnlySpan<float> plane, int width, int height, int x, int y, Span<float> nine)
        {
            var n = 0;
            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    nine[n++] = ValueAt(plane, width, height, x + dx, y + dy);
                }
            }
            Order(nine, 1, 2);
            Order(nine, 4, 5);
            Order(nine, 7, 8);
            Order(nine, 0, 1);
            Order(nine, 3, 4);
            Order(nine, 6, 7);
            Order(nine, 1, 2);
            Order(nine, 4, 5);
            Order(nine, 7, 8);
            Order(nine, 0, 3);
            Order(nine, 5, 8);
            Order(nine, 4, 7);
            Order(nine, 3, 6);
            Order(nine, 1, 4);
            Order(nine, 2, 5);
            Order(nine, 4, 7);
            Order(nine, 4, 2);
            Order(nine, 6, 4);
            Order(nine, 4, 2);
            return nine[4];

            static void Order(Span<float> values, int low, int high)
            {
                if (values[low] > values[high])
                {
                    (values[low], values[high]) = (values[high], values[low]);
                }
            }
        }
    }
}
