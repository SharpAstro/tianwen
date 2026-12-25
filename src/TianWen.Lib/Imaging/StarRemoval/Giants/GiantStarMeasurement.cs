using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Numerics.Tensors;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// Takes one giant star out of a photo by measurement alone. In linear light, per colour:
/// <code>photo = what stays (sky, nebula, small stars) + round light x (1 + rays) + a reflection + spider spikes</code>
/// Every part is read off the photo itself, in turns, each on what the others leave; the settings are the same for every photo.
/// The small stars round the giant are fitted with the photo's own star form and set aside, so their light is never taken for a
/// ray. What is not round about the star, runs along no ray and lies on no line is never taken for its light: a nebula beside it
/// stays. Of a star that has a nebula of its own, round about it, only what the photo's other giants have too is taken
/// (<see cref="SharedGlow"/>).
/// </summary>
internal sealed class GiantStarMeasurement
{
    /// <summary>The whole window: this many pixels either side of the giant.</summary>
    public const int WholeHalf = 560;

    /// <summary>The inner window, where the glare is read pixel by pixel.</summary>
    public const int InnerHalf = 205;

    // Each part is read this many times; the reflection is looked for in two of them.
    private const int Passes = 5;

    // The small stars are fitted out to here, and further out only beside the spikes.
    private const double NearPx = 200;

    private const int WholeSide = (2 * WholeHalf) + 1, InnerSide = (2 * InnerHalf) + 1;

    // Nearer the burnt middle than this nothing is measured, and the plate is always filled.
    private const double BesideBurntPx = 6;

    // This far from the burnt middle two giants of one photo look alike, and one with a nebula is held against them from a little nearer in:
    // what the nearest pixels are off by the glow is allowed to be.
    private const double AlikeBesideBurntPx = 8, HeldBesideBurntPx = 5;

    // The giant is looked for this near the whole window's middle.
    private const int CentreReachPx = 20;

    private readonly CancellationToken _cancellationToken;
    private readonly SharedGlow? _shared;
    private readonly TelescopeLight? _telescope;
    private readonly int _channels;
    private readonly GiantWindow _whole, _inner;

    // The inner window's corner on the whole one.
    private readonly int _offsetX, _offsetY;

    // The photo, no data as 0; where it is not read, for a colour has none (or just beside that) or another star's glow is there.
    private readonly float[][] _photo;
    private readonly bool[] _noData;
    private bool[] _unread;

    // The other bright stars, their light on the whole window and what that may be off by; how far they let the giant's be believed, on the inner one.
    private readonly OtherStars? _others;
    private float[][] _othersLight, _othersOff;
    private float[] _believed;

    private readonly double[] _sigma, _top;
    private readonly double _burntPx;
    private readonly bool[] _burnt, _otherBurnt;

    // The photo less the spikes, the small stars and the other bright stars' light.
    private float[][] _left;

    // On the whole window: the spikes, the small stars, and what each may be off by.
    private float[][] _spikes, _spikesDoubt, _stars, _starsDoubt;

    private readonly (double One, double Other)[] _spikeLines;
    private SpiderSpikes? _spider;
    private readonly StarForm? _form;
    private NearStar[]? _nearStars;

    // On the inner window: the giant's round light, that with its rays, the fine rays alone, the reflection, the ground, the noise.
    private float[][] _round, _glare, _fineRays, _reflectionLight, _ground, _noise;
    private readonly double[]?[] _nearGround;
    private readonly double[][] _farGround;
    // How much too bright the middle of the photo less the giant is, by the distance: GiantRays.Read, taken off again before the ground is read.
    private readonly double[][] _lift;
    // How much more or less light than the round one its sides hold, by direction and distance.
    private readonly float[][] _sides;
    private readonly Profile[] _profiles;
    private GiantReflection? _reflection;

    // For a giant with a nebula of its own: that and its light, taken apart.
    private NebulaUnderGlare? _apart;

    // Where the photo cannot be used: on the whole window, and the inner part of it.
    private bool[] _leftOut = [], _innerLeftOut = [];
    private Rings _rings = new([], null, 0);
    private double[] _ringDistance = [];

    /// <param name="photo">The whole window's planes, one per colour, 0 or no number where the photo has none.</param>
    /// <param name="others">The other bright stars: read for this giant's, their light would be taken for rays, brighter that way and as
    /// much too dark the others. Null for none.</param>
    /// <param name="shared">For a giant with a nebula of its own, what the photo's other giants have in common: that is its light, and
    /// what it holds more stays. Null for a giant without one, whose light is all that is round about it.</param>
    /// <param name="spider">The lines a stronger giant of the photo shows. Every star of a photo has the same spider before it, and a
    /// weaker one's lines are too faint far out to be found: they passed for small stars in a row and stayed on the plate.</param>
    /// <param name="cancellationToken">Ends the measurement.</param>
    /// <param name="telescope">What the photo's giants, measured before, have shown to be the telescope's light. Null where that is not known.</param>
    public GiantStarMeasurement(float[][] photo, OtherStars? others, SharedGlow? shared, (double One, double Other)[] spider, CancellationToken cancellationToken,
        TelescopeLight? telescope = null)
    {
        (_cancellationToken, _shared, _others, _telescope) = (cancellationToken, shared, others, telescope);
        _channels = photo.Length;
        _photo = Array.ConvertAll(photo, static plane => Array.ConvertAll(plane, static v => float.IsFinite(v) ? v : 0));
        _noData = NoData(_photo);
        _unread = Unread(others?.Doubt);
        var (x, y, burnt) = Centre(_photo);
        _burntPx = burnt;
        (_offsetX, _offsetY) = ((int)Math.Round(x) - InnerHalf, (int)Math.Round(y) - InnerHalf);
        _whole = new GiantWindow(WholeSide, x, y);
        _inner = new GiantWindow(InnerSide, x - _offsetX, y - _offsetY);
        _top = Array.ConvertAll(_photo, TopOf);
        (_burnt, _otherBurnt) = Burnt();
        _sigma = SkyNoise();
        _believed = Believed(others?.Doubt);

        _spikes = Planes(WholeSide);
        _spikesDoubt = Planes(WholeSide);
        _stars = Planes(WholeSide);
        _starsDoubt = Planes(WholeSide);
        (_othersLight, _othersOff) = (Planes(WholeSide), Planes(WholeSide));
        var overRound = OverItsRings();
        // A nebula may run in thin straight lines itself.
        _spikeLines = shared?.Spikes ?? SpiderSpikes.With(SpiderSpikes.Lines(overRound, _whole, _unread, _sigma), spider);
        if (_spikeLines.Length > 0)
        {
            _spider = new SpiderSpikes(_whole, _sigma, _spikeLines, _burntPx + BesideBurntPx);
            _spider.Fit(overRound, _unread, _unread, starsAreOut: false);
            (_spikes, _spikesDoubt) = _spider.Draw();
        }
        _left = LessSpikesAndStars();

        var bright = new bool[_unread.Length];
        for (var i = 0; i < bright.Length; i++)
        {
            bright[i] = _unread[i] || _burnt[i];
        }
        var flat = Minus(_left, CoarseGround(_left, _unread));
        _form = StarForm.Measure(flat, WholeSide, WholeSide, _sigma, bright, _top, _whole.Distance, out var starsUsed);
        FormStars = starsUsed;

        _round = Planes(InnerSide);
        _glare = Planes(InnerSide);
        _fineRays = Planes(InnerSide);
        _reflectionLight = Planes(InnerSide);
        _ground = Planes(InnerSide);
        _noise = Planes(InnerSide);
        (_nearGround, _farGround, _lift, _sides) = (new double[_channels][], new double[_channels][], new double[_channels][], new float[_channels][]);
        _profiles = new Profile[_channels];
    }

    /// <summary>The giant's place on the whole window.</summary>
    public (double X, double Y) Place => (_whole.X, _whole.Y);

    /// <summary>The radius of the giant's burnt middle, pixels.</summary>
    public double BurntPx => _burntPx;

    /// <summary>Nearer the giant than this nothing could be measured, and the plate is filled.</summary>
    public double FillPx { get; private set; }

    /// <summary>The sky's noise, per colour.</summary>
    public ReadOnlySpan<double> Sigma => _sigma;

    /// <summary>The reflection found; null for none.</summary>
    public GiantReflection? Reflection => _reflection;

    /// <summary>The directions of the spider's arms, degrees from right over down; empty for none.</summary>
    public double[] SpikeDirections => _spider?.Directions ?? [];

    /// <summary>The lines its spikes were read along, its own and those it was given; empty for none.</summary>
    internal (double One, double Other)[] SpikeLines => _spikeLines;

    /// <summary>How many of the photo's stars its star form was read off.</summary>
    public int FormStars { get; }

    /// <summary>The small stars fitted near the giant.</summary>
    public IReadOnlyList<NearStar> NearStars => _nearStars ?? [];

    /// <summary>The spots in the giant's glare that were looked at as small stars, as last read.</summary>
    public ImmutableArray<WeighedSpot> Spots { get; private set; } = [];

    /// <summary>The sides of its glow as last read, for what the giants of its photo have in common; null for a giant with a nebula of its own.</summary>
    /// <param name="x0">Where the whole window's corner lies on the photo.</param>
    /// <param name="y0">Where the whole window's corner lies on the photo.</param>
    public GiantSides? Sides(int x0, int y0)
    {
        if (_shared is not null)
        {
            return null;
        }
        var round = new double[_channels][];
        for (var c = 0; c < round.Length; c++)
        {
            round[c] = new double[GiantRays.Steps];
            for (var step = 0; step < round[c].Length; step++)
            {
                round[c][step] = _profiles[c].At(GiantRays.DistanceOf(step)) / _sigma[c];
            }
        }
        return new GiantSides(x0 + _whole.X, y0 + _whole.Y, round, Array.ConvertAll(_sides, GiantSides.Of));
    }

    /// <summary>
    /// The giant's glow as last read, for what the giants of its photo have in common. Its reflection goes with it: every bright star of the
    /// photo has one, and in a weak giant's light it is not told apart.
    /// </summary>
    /// <param name="x0">Where the whole window's corner lies on the photo.</param>
    /// <param name="y0">Where the whole window's corner lies on the photo.</param>
    public GiantGlow Glow(int x0, int y0)
    {
        var rays = new GiantRays(_inner);
        var seen = rays.Seen(_innerLeftOut);
        // How bright the reflection is on each ring about the star.
        var reflected = Array.ConvertAll(_reflectionLight, light => GiantMath.FillGaps(_rings.Medians(light)));
        double Reflected(int c, double r) => GiantMath.Read(_ringDistance, reflected[c], r);
        var round = new double[_channels][];
        for (var c = 0; c < round.Length; c++)
        {
            round[c] = new double[SharedGlow.Distances];
            for (var step = 0; step < round[c].Length; step++)
            {
                var r = GiantRays.DistanceOf(step);
                round[c][step] = _profiles[c].At(r) + Reflected(c, r);
            }
        }
        var along = ParallelPlanes(c =>
        {
            var light = Inner(_left[c]);
            for (var i = 0; i < light.Length; i++)
            {
                light[i] = (float)((light[i] - _ground[c][i]) / Math.Max(_round[c][i] + Reflected(c, _inner.Distance[i]), .2 * _sigma[c]));
            }
            var (read, known) = GiantRays.Along(rays.Unroll(light), seen);
            for (var i = 0; i < read.Length; i++)
            {
                read[i] = known[i] ? read[i] - 1 : float.NaN;
            }
            return read;
        });
        return new GiantGlow(x0 + _whole.X, y0 + _whole.Y, _burntPx + AlikeBesideBurntPx, _sigma, round, along, _spikeLines);
    }

    /// <summary>The light and the nebula of a giant with a nebula of its own, as last taken apart; null for any other.</summary>
    internal NebulaUnderGlare? Apart => _apart;

    /// <summary>With a nebula of its own, per colour: its own rays as a share of its light 40 px out, and how high the nebula's wisps are that
    /// are as fine, in noises (<see cref="GiantRays.ReadAmongWisps"/>).</summary>
    internal (double Share, double Wisps)[] OwnRays { get; private set; } = [];

    /// <summary>The parts as last read, for looking at: on the inner window unless said otherwise.</summary>
    internal (float[][] Round, float[][] Glare, float[][] Reflection, float[][] Ground, float[][] Noise, float[][] SpikesWhole, float[][] StarsWhole, bool[] LeftOutWhole) Parts
        => (_round, _glare, _reflectionLight, _ground, _noise, _spikes, _stars, _leftOut);

    /// <summary>The other bright stars' light as last read, on the whole window.</summary>
    internal float[][] OthersWhole => _othersLight;

    private float[][] Planes(int side)
    {
        var planes = new float[_channels][];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = new float[side * side];
        }
        return planes;
    }

    private static bool[] NoData(float[][] photo)
    {
        var none = new bool[photo[0].Length];
        foreach (var plane in photo)
        {
            for (var i = 0; i < none.Length; i++)
            {
                none[i] |= plane[i] == 0;
            }
        }
        return GiantFilters.Grow(none, WholeSide, WholeSide, 3);
    }

    // The middle of the burnt top, all colours together, and its radius.
    private static (double X, double Y, double BurntPx) Centre(float[][] photo)
    {
        const int reach = CentreReachPx;
        const double flat = .93;
        double Sum(int x, int y)
        {
            var sum = 0.0;
            foreach (var plane in photo)
            {
                sum += plane[(y * WholeSide) + x];
            }
            return sum;
        }
        var most = 0.0;
        for (var y = WholeHalf - reach; y <= WholeHalf + reach; y++)
        {
            for (var x = WholeHalf - reach; x <= WholeHalf + reach; x++)
            {
                most = Math.Max(most, Sum(x, y));
            }
        }
        var (count, sumX, sumY) = (0, 0L, 0L);
        for (var y = WholeHalf - reach; y <= WholeHalf + reach; y++)
        {
            for (var x = WholeHalf - reach; x <= WholeHalf + reach; x++)
            {
                if (Sum(x, y) >= flat * most)
                {
                    (count, sumX, sumY) = (count + 1, sumX + x, sumY + y);
                }
            }
        }
        return ((double)sumX / count, (double)sumY / count, Math.Sqrt(count / Math.PI));
    }

    private double TopOf(float[] plane)
    {
        const int reach = 15;
        var top = 0f;
        for (var y = _offsetY + InnerHalf - reach; y <= _offsetY + InnerHalf + reach; y++)
        {
            top = Math.Max(top, TensorPrimitives.Max(plane.AsSpan((y * WholeSide) + _offsetX + InnerHalf - reach, (2 * reach) + 1)));
        }
        return top;
    }

    // What is burnt, and which of it is no part of the giant: another star's burnt middle.
    private (bool[] Burnt, bool[] Others) Burnt()
    {
        const double share = .7, ownPx = 6;
        var (burnt, seeds) = (new bool[_unread.Length], new bool[_unread.Length]);
        for (var i = 0; i < burnt.Length; i++)
        {
            for (var c = 0; c < _channels && !burnt[i]; c++)
            {
                burnt[i] = _photo[c][i] > share * _top[c];
            }
            seeds[i] = burnt[i] && _whole.Distance[i] < ownPx;
        }
        var own = GiantFilters.Spread(seeds, burnt, WholeSide, WholeSide);
        var others = new bool[burnt.Length];
        for (var i = 0; i < others.Length; i++)
        {
            others[i] = burnt[i] && !own[i];
        }
        return (burnt, others);
    }

    // The noise of the sky well away from the giant; nearer, where a photo cut close about it has none out there.
    private double[] SkyNoise()
    {
        const double toPx = 540;
        const int enough = 5000;
        return Array.ConvertAll(_photo, plane =>
        {
            var detail = GiantFilters.HighPass(plane, WholeSide, WholeSide, 13);
            var sky = new List<float>();
            foreach (var fromPx in (ReadOnlySpan<double>)[300, 200, 130, 80])
            {
                sky.Clear();
                for (var i = 0; i < detail.Length; i++)
                {
                    if (!_unread[i] && _whole.Distance[i] > fromPx && _whole.Distance[i] < toPx)
                    {
                        sky.Add(detail[i]);
                    }
                }
                if (sky.Count >= enough)
                {
                    break;
                }
            }
            return GiantMath.Scatter(sky.ToArray());
        });
    }

    // The photo less the middle value of every ring about the giant.
    private float[][] OverItsRings()
    {
        var rings = new Rings(_whole.Distance, _unread, (int)(WholeHalf * 1.41), lastHoldsTheRest: true);
        return Array.ConvertAll(_photo, plane =>
        {
            var medians = GiantMath.FillGaps(rings.Medians(plane));
            var result = new float[plane.Length];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = (float)(plane[i] - medians[Math.Min((int)_whole.Distance[i], medians.Length - 1)]);
            }
            return result;
        });
    }

    private float[][] LessSpikesAndStars()
    {
        var left = new float[_channels][];
        Parallel.For(0, _channels, c =>
        {
            var plane = new float[_photo[c].Length];
            for (var i = 0; i < plane.Length; i++)
            {
                plane[i] = _photo[c][i] - _spikes[c][i] - _stars[c][i] - _othersLight[c][i];
            }
            left[c] = plane;
        });
        return left;
    }

    private static float[][] Minus(float[][] planes, float[][] less)
    {
        var result = new float[planes.Length][];
        for (var c = 0; c < result.Length; c++)
        {
            result[c] = new float[planes[c].Length];
            for (var i = 0; i < result[c].Length; i++)
            {
                result[c][i] = planes[c][i] - less[c][i];
            }
        }
        return result;
    }

    // The ground, coarse: the middle value of cells, straight between them.
    private static float[][] CoarseGround(float[][] planes, bool[] leftOut)
    {
        const int cellPx = 16, needs = 40;
        const int across = WholeSide / cellPx;
        var result = new float[planes.Length][];
        Parallel.For(0, planes.Length, c =>
        {
            var cells = new float[across * across];
            var known = new List<float>();
            var values = new float[cellPx * cellPx];
            for (var k = 0; k < cells.Length; k++)
            {
                var count = 0;
                for (var n = 0; n < values.Length; n++)
                {
                    var i = (((k / across * cellPx) + (n / cellPx)) * WholeSide) + (k % across * cellPx) + (n % cellPx);
                    if (!leftOut[i])
                    {
                        values[count++] = planes[c][i];
                    }
                }
                cells[k] = count > needs ? StatisticsHelper.MedianFast(values.AsSpan(0, count)) : float.NaN;
                if (count > needs)
                {
                    known.Add(cells[k]);
                }
            }
            var typical = known.Count > 0 ? (float)GiantMath.Median(known) : 0;
            cells = Array.ConvertAll(cells, v => float.IsFinite(v) ? v : typical);
            var plane = new float[planes[c].Length];
            for (var i = 0; i < plane.Length; i++)
            {
                plane[i] = (float)GiantFilters.Between(cells, across, across,
                    ((i % WholeSide) + .5) / cellPx - .5, ((i / WholeSide) + .5) / cellPx - .5);
            }
            result[c] = plane;
        });
        return result;
    }

    // The inner window's part of a plane of the whole one.
    private T[] Inner<T>(T[] whole)
    {
        var inner = new T[InnerSide * InnerSide];
        for (var y = 0; y < InnerSide; y++)
        {
            whole.AsSpan(((y + _offsetY) * WholeSide) + _offsetX, InnerSide).CopyTo(inner.AsSpan(y * InnerSide));
        }
        return inner;
    }

    private int ToWhole(int inner) => (((inner / InnerSide) + _offsetY) * WholeSide) + (inner % InnerSide) + _offsetX;

    /// <summary>
    /// The plate: the whole window without the giant, a plane per colour, exact zeros where the photo has no data in that colour. Null for
    /// a giant with a nebula of its own where the photo shows too little of the two to tell them apart.
    /// </summary>
    public float[][]? Plate()
    {
        for (var pass = 0; pass < Passes; pass++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            Mask();
            // How uneven a nebula may be is read once the small stars are out, and again when all is settled. Read before, they passed for
            // it, and the middle came out 5 to 10 noises too dark.
            if (_shared is not { } shared)
            {
                ReadRoundLight();
            }
            else if (!ReadSharedLight(shared, lookForTimes: pass is 1 or Passes - 1))
            {
                return null;
            }
            ReadNoiseAndGround();
            if (pass == Passes - 1)
            {
                break;
            }
            ReadReflection(look: pass is 1 or 2);
            ReadSpikes();
            ReadOtherStars();
            ReadNearStars(rounds: pass == 0 ? 3 : 1);
        }
        return Finish();
    }

    // Where a star or no data is: before any star is fitted what stands out, afterwards where the fit is not good enough.
    private void Mask()
    {
        const double outerPx = 190, outerWidePx = 150;
        const double hitAt = 4, wideAt = 2, wrongAt = 1.7;
        var (hit, wide) = (new bool[_unread.Length], new bool[_unread.Length]);
        foreach (var (plane, c) in Each(_left))
        {
            var detail = GiantFilters.HighPass(plane, WholeSide, WholeSide, 13);
            for (var i = 0; i < detail.Length; i++)
            {
                var clear = detail[i] / Math.Max(_sigma[c], _spikesDoubt[c][i]);
                hit[i] |= clear > hitAt && _whole.Distance[i] >= outerPx;
                wide[i] |= clear > wideAt && _whole.Distance[i] > outerWidePx;
            }
        }
        var mask = GiantFilters.Spread(hit, wide, WholeSide, WholeSide);
        if (_nearStars is null)
        {
            foreach (var (plane, c) in Each(_left))
            {
                var spots = GlareSpots.Find(Inner(plane), _inner, _sigma[c], _spider is null ? null : Inner(_spikesDoubt[c]));
                for (var i = 0; i < spots.Length; i++)
                {
                    mask[ToWhole(i)] |= spots[i];
                }
            }
        }
        // Among wisps a spot's rim is left out with it: read with the rest it was taken for the star's light, and with that much more light
        // there the spot itself stood out too little. A bright knot of the nebula next to Merope stayed on one night and was gone on the next.
        mask = GiantFilters.Grow(mask, WholeSide, WholeSide, _nearStars is null && _shared is not null ? 3 : 2);
        var burnt = _nearStars is null ? null : GiantFilters.Grow(_burnt, WholeSide, WholeSide, 1);
        for (var i = 0; i < mask.Length; i++)
        {
            if (burnt is not null && _whole.Distance[i] < NearPx)
            {
                mask[i] = burnt[i];
                for (var c = 0; c < _channels; c++)
                {
                    mask[i] |= _starsDoubt[c][i] > wrongAt * Math.Max(_sigma[c], _spikesDoubt[c][i]);
                }
            }
            mask[i] |= _unread[i];
        }
        (_leftOut, _innerLeftOut) = (mask, Inner(mask));
        _rings = new Rings(_inner.Distance, _innerLeftOut, (int)NearPx);
        _ringDistance = GiantMath.FillGaps(_rings.Means(_inner.Distance));
    }

    private static IEnumerable<(float[] Plane, int Channel)> Each(float[][] planes)
    {
        for (var c = 0; c < planes.Length; c++)
        {
            yield return (planes[c], c);
        }
    }

    // The round light by the distance.
    private abstract class Profile
    {
        public abstract double At(double r);

        // The same as it is far out, where it may follow a law of its own.
        public abstract double FarAt(double r);
    }

    // Ring by ring near the star, by its law far out.
    private sealed class ReadProfile(double[] logDistance, double[] logLight, HaloLaw law, double ringsToPx) : Profile
    {
        // The rings give way to the law over a third of the distance they are read to.
        private const double LawFrom = 4 / 3.0;

        public override double FarAt(double r) => law.At(r);

        public override double At(double r)
        {
            var far = GiantFilters.Step(ringsToPx, LawFrom * ringsToPx, r);
            return (far < 1 ? (1 - far) * Math.Exp(GiantMath.Read(logDistance, logLight, Math.Log(Math.Max(r, 1)))) : 0) + (far * law.At(r));
        }
    }

    // What the photo's other giants have, this strong.
    private sealed class SharedProfile(SharedGlow shared, int channel, double strength) : Profile
    {
        public override double At(double r) => strength * shared.RoundAt(channel, r);

        public override double FarAt(double r) => At(r);
    }

    // How far out the round light is read ring by ring: 45 px, and on for as long as it is strong. The law is the better reading of a
    // weak light, for it leaves a nebula round the star in the photo. A strong one it misses by more than that nebula has: a
    // reflection centred on the star has an edge, and stayed behind as a pale disc. Read while there were 25 noises of it, a pale ring
    // of half a noise stayed 60 px round Alnitak, where the glow is 20 noises high.
    private double RingsTo((HaloLaw Law, double[] Ground)[] laws)
    {
        const double leastPx = 45, mostPx = 100, strong = 15;
        var to = leastPx;
        while (to < mostPx)
        {
            var light = 0.0;
            for (var c = 0; c < _channels; c++)
            {
                light += laws[c].Law.At(to + 1) / _sigma[c];
            }
            if (light <= strong * _channels)
            {
                break;
            }
            to++;
        }
        return to;
    }

    // The light of a star with a nebula of its own: what the photo's other giants have, taken apart from the nebula it lies on. False where
    // too little of the photo can be used for that.
    private bool ReadSharedLight(SharedGlow shared, bool lookForTimes)
    {
        const double blurPx = 8, leastSeen = .05, mostOfAStar = 3, leastGlow = .2;
        var light = ParallelPlanes(c => Inner(_left[c]));
        // A small star as bright as this may be off by more than the noise where it was taken out.
        var known = new bool[_innerLeftOut.Length];
        for (var i = 0; i < known.Length; i++)
        {
            known[i] = !_innerLeftOut[i];
            for (var c = 0; c < _channels; c++)
            {
                known[i] &= _stars[c][ToWhole(i)] < mostOfAStar * _sigma[c];
            }
        }
        _apart = NebulaUnderGlare.Read(light, known, shared, _inner, _sigma, _burntPx + HeldBesideBurntPx, lookForTimes ? null : _apart?.Times ?? (1, 0),
            _cancellationToken);
        if (_apart is not { } apart)
        {
            return false;
        }
        var halo = new RoundLight(_whole, _leftOut);
        var rays = new GiantRays(_inner);
        var (seen, open) = (rays.Seen(_innerLeftOut), rays.Seen(Inner(_unread)));
        var readFromPx = Math.Max(_burntPx + AlikeBesideBurntPx, apart.FromPx);
        var eighths = Eighths(_inner, known, readFromPx, _rings.Count);
        var ownRays = new (double Share, double Wisps)[_channels];
        Parallel.For(0, _channels, c =>
        {
            var profile = new SharedProfile(shared, c, apart.Strength[c].Strength);
            var (glow, glare, rest, share) = (new float[known.Length], apart.Light[c].AsSpan().ToArray(), new float[known.Length], new float[known.Length]);
            for (var i = 0; i < glow.Length; i++)
            {
                glow[i] = (float)profile.At(_inner.Distance[i]);
                (rest[i], share[i]) = known[i] && _inner.Distance[i] > readFromPx ? (light[c][i] - glare[i], 1) : (0, 0);
            }

            // What it stands on: the nebula as it was told from the light, and further out, where the light is weak, as the photo has it.
            double[] surface;
            using (var without = ScratchMemory.Rent<float>(_left[c].Length))
            {
                var plane = without.AsSpan();
                for (var i = 0; i < plane.Length; i++)
                {
                    plane[i] = _left[c][i] - (float)profile.At(_whole.Distance[i]);
                }
                surface = halo.FitGround(plane, _sigma[c]);
            }
            var (smooth, weight) = (DigFill.Gaussian(rest, InnerSide, InnerSide, blurPx), DigFill.Gaussian(share, InnerSide, InnerSide, blurPx));
            var ground = new float[known.Length];
            for (var i = 0; i < ground.Length; i++)
            {
                var far = weight[i] > leastSeen ? smooth[i] / weight[i] : FarGround(surface, _inner, i);
                var past = GiantFilters.Step(NebulaUnderGlare.HandsOverFromPx, NebulaUnderGlare.HandsOverToPx, _inner.Distance[i]);
                ground[i] = (float)((apart.Nebula[c][i] * (1 - past)) + (far * past));
            }

            // Its own rings and rays, where they are not quite the others'.
            var own = new float[known.Length];
            for (var i = 0; i < own.Length; i++)
            {
                own[i] = (float)(1 + ((light[c][i] - glare[i] - ground[i]) / Math.Max(glow[i], leastGlow * _sigma[c])));
            }
            var rings = OwnRings(own, eighths);
            for (var i = 0; i < own.Length; i++)
            {
                var ring = GiantMath.Read(_ringDistance, rings, _inner.Distance[i]);
                own[i] -= (float)ring;
                glare[i] += (float)(glow[i] * ring);
            }
            (var fine, ownRays[c].Share, ownRays[c].Wisps) = rays.ReadAmongWisps(rays.Unroll(own), seen, open,
                r => Math.Max(profile.At(r), leastGlow * _sigma[c]), _sigma[c], readFromPx);
            for (var i = 0; i < glare.Length; i++)
            {
                glare[i] = Math.Max(glare[i] + (Math.Max(glow[i], (float)(leastGlow * _sigma[c])) * fine[i]), 0);
            }
            (_profiles[c], _farGround[c], _ground[c], _round[c], _glare[c], _lift[c]) = (profile, surface, ground, glow, glare, new double[GiantRays.Steps]);
        });
        OwnRays = ownRays;
        return true;
    }

    /// <summary>The pixels of each eighth of the circle, ring by ring.</summary>
    /// <param name="window">The window about the star.</param>
    /// <param name="known">Where the photo can be used.</param>
    /// <param name="fromPx">Nearer the star than this nothing is read.</param>
    /// <param name="rings">How many rings.</param>
    internal static Rings[] Eighths(GiantWindow window, bool[] known, double fromPx, int rings)
    {
        const int eighths = 8;
        var each = new Rings[eighths];
        Parallel.For(0, eighths, n =>
        {
            var leftOut = new bool[known.Length];
            for (var i = 0; i < leftOut.Length; i++)
            {
                var (dx, dy) = ((i % window.Side) - window.X, (i / window.Side) - window.Y);
                leftOut[i] = !known[i] || window.Distance[i] <= fromPx || (int)((Math.Atan2(dy, dx) + Math.PI) / (2 * Math.PI) * eighths) % eighths != n;
            }
            each[n] = new Rings(window.Distance, leftOut, rings);
        });
        return each;
    }

    /// <summary>
    /// Faint rings of the star's own, a few thousandths of its light a dozen pixels apart, that the other giants do not have (Electra).
    /// They run all the way round it: read in each eighth of the circle, and taken as far as the eighths agree. A wisp of nebula is in one
    /// or two of them.
    /// </summary>
    /// <param name="share">The light by the glow, 1 where it is no more and no less.</param>
    /// <param name="eighths">The pixels of each eighth of the circle (<see cref="Eighths"/>).</param>
    /// <returns>By the distance, as a share of the glow.</returns>
    internal static double[] OwnRings(float[] share, Rings[] eighths)
    {
        const double widerPx = 4;
        var each = Array.ConvertAll(eighths, eighth =>
        {
            var line = eighth.Medians(share);
            var wide = GiantFilters.Smooth(GiantMath.FillGaps(line.AsSpan().ToArray()), widerPx, LineEdge.Nearest);
            for (var k = 0; k < line.Length; k++)
            {
                line[k] -= wide[k];
            }
            return line;
        });
        var (rings, doubt) = (new double[eighths[0].Count], new double[eighths[0].Count]);
        for (var k = 0; k < rings.Length; k++)
        {
            var (count, sum, squares) = (0, 0.0, 0.0);
            foreach (var line in each)
            {
                if (double.IsFinite(line[k]))
                {
                    (count, sum, squares) = (count + 1, sum + line[k], squares + (line[k] * line[k]));
                }
            }
            if (2 * count >= each.Length)
            {
                rings[k] = sum / count;
                doubt[k] = Math.Max(squares - (sum * rings[k]), 0) / (count - 1) / count;
            }
        }
        doubt = GiantFilters.Smooth(doubt, widerPx, LineEdge.Nearest);
        for (var k = 0; k < rings.Length; k++)
        {
            var sure = rings[k] * rings[k];
            rings[k] *= sure / (sure + doubt[k] + 1e-30);
        }
        return rings;
    }

    private void ReadRoundLight()
    {
        // How fast the light falls near the star is taken out before the rings are smoothed, and put back.
        const double fall = 2.5;
        const double nearFromPx = 70, nearToPx = 130;
        const double smoothFromPx = 18, smoothToPx = 35;
        var halo = new RoundLight(_whole, _leftOut);
        var rays = new GiantRays(_inner);
        var (seen, open, believed) = (rays.Seen(_innerLeftOut), rays.Seen(Inner(_unread)), rays.Unroll(_believed));
        var laws = halo.Fit(ParallelPlanes(c =>
        {
            var plane = _left[c].AsSpan().ToArray();
            for (var i = 0; i < _inner.Distance.Length; i++)
            {
                plane[ToWhole(i)] -= _reflectionLight[c][i] + (_round[c][i] * _fineRays[c][i]);
            }
            return plane;
        }), _sigma);
        var ringsToPx = RingsTo(laws);
        Parallel.For(0, _channels, c =>
        {
            var (law, surface) = laws[c];
            var ground = new float[_inner.Distance.Length];
            var light = new float[_inner.Distance.Length];
            for (var i = 0; i < ground.Length; i++)
            {
                var far = FarGround(surface, _inner, i);
                var near = _nearGround[c] is { } own ? own[i] : far;
                var share = _nearGround[c] is null ? 0 : 1 - GiantFilters.Step(nearFromPx, nearToPx, _inner.Distance[i]);
                ground[i] = (float)((near * share) + (far * (1 - share)));
                light[i] = _left[c][ToWhole(i)] - _reflectionLight[c][i] - ground[i];
            }

            var rings = GiantMath.FillGaps(_rings.Medians(light));
            for (var k = 0; k < rings.Length; k++)
            {
                rings[k] = Math.Log(Math.Max(rings[k], .05 * _sigma[c])) + (fall * Math.Log(Math.Max(_ringDistance[k], 1)));
            }
            var (sharp, smooth) = (GiantFilters.Smooth(rings, .7, LineEdge.Nearest), GiantFilters.Smooth(rings, 2, LineEdge.Nearest));
            for (var k = 0; k < rings.Length; k++)
            {
                rings[k] = sharp[k] + ((smooth[k] - sharp[k]) * GiantFilters.Step(smoothFromPx, smoothToPx, _ringDistance[k]))
                    - (fall * Math.Log(Math.Max(_ringDistance[k], 1)));
            }
            var profile = new ReadProfile(Array.ConvertAll(_ringDistance, Math.Log), rings, law, ringsToPx);

            var round = new float[light.Length];
            for (var i = 0; i < round.Length; i++)
            {
                round[i] = (float)profile.At(_inner.Distance[i]);
                light[i] /= (float)Math.Max(round[i], .2 * _sigma[c]);
            }
            var (whole, fine, lift, sides) = rays.Read(rays.Unroll(light), seen, open, believed, r => Math.Max(profile.At(r), .2 * _sigma[c]), _sigma[c], _telescope?.Sides?[c]);
            var glare = new float[light.Length];
            for (var i = 0; i < glare.Length; i++)
            {
                glare[i] = round[i] * Math.Max(1 + whole[i], 0);
            }
            (_profiles[c], _farGround[c], _ground[c], _round[c], _fineRays[c], _glare[c], _lift[c], _sides[c]) = (profile, surface, ground, round, fine, glare, lift, sides);
        });
    }

    // How uneven the photo less the giant is, by the distance; and the ground just under the giant, through what is left.
    private void ReadNoiseAndGround()
    {
        const double groundFromPx = 55, groundToPx = 150, scalePx = 80;
        const int degree = 3;
        var ring = new List<int>();
        for (var i = 0; i < _innerLeftOut.Length; i++)
        {
            if (!_innerLeftOut[i] && _inner.Distance[i] > groundFromPx && _inner.Distance[i] < groundToPx)
            {
                ring.Add(i);
            }
        }
        double X(int i) => ((i % InnerSide) - _inner.X) / scalePx;
        double Y(int i) => ((i / InnerSide) - _inner.Y) / scalePx;
        Parallel.For(0, _channels, c =>
        {
            var rest = new float[_inner.Distance.Length];
            for (var i = 0; i < rest.Length; i++)
            {
                rest[i] = _left[c][ToWhole(i)] - _glare[c][i] - _reflectionLight[c][i];
            }
            var scatter = GiantFilters.Smooth(GiantMath.FillGaps(_rings.Scatters(GiantFilters.HighPass(rest, InnerSide, InnerSide, 11))), 2, LineEdge.Nearest);
            scatter = Array.ConvertAll(scatter, v => Math.Max(v, _sigma[c]));
            _noise[c] = Array.ConvertAll(_inner.Distance, r => (float)GiantMath.Read(_ringDistance, scatter, r));
            if (_shared is null
                && GiantFinish.SurfaceOver(ring, X, Y, degree, i => rest[i] - GiantRays.LiftAt(_lift[c], _inner.Distance[i]), i => 1 / _noise[c][i]) is { } surface)
            {
                var ground = new double[rest.Length];
                for (var i = 0; i < ground.Length; i++)
                {
                    ground[i] = GiantMath.SurfaceAt(surface, X(i), Y(i), degree);
                }
                _nearGround[c] = ground;
            }
        });
    }

    private void ReadReflection(bool look)
    {
        if (_shared is not null)
        {
            // The edge of a nebula's knot would pass for one.
            return;
        }
        // The photo less the ground, the round light and the fine rays: the reflection, and what of the rays changes slowly.
        float[][] Rest(Func<int, double, double> roundAt) => ParallelPlanes(c =>
        {
            var plane = new float[_inner.Distance.Length];
            for (var i = 0; i < plane.Length; i++)
            {
                plane[i] = (float)(_left[c][ToWhole(i)] - _ground[c][i] - (roundAt(c, _inner.Distance[i]) * (1 + _fineRays[c][i])));
            }
            return plane;
        });
        if (look)
        {
            // Over a round light without edges: read ring by ring it takes a nearly centred circle's edge for its own.
            var smooth = Array.ConvertAll(_profiles, WithoutEdges);
            _reflection = GiantReflection.Find(Rest((c, r) => smooth[c](r)), _noise, _inner, _innerLeftOut, _sigma);
        }
        if (_reflection is { } reflection)
        {
            var rest = Rest((c, r) => _profiles[c].At(r));
            _reflectionLight = ParallelPlanes(c => reflection.Light(rest[c], _noise[c], _inner, _innerLeftOut));
        }
        else
        {
            _reflectionLight = Planes(InnerSide);
        }
    }

    private float[][] ParallelPlanes(Func<int, float[]> read)
    {
        var planes = new float[_channels][];
        Parallel.For(0, _channels, c => planes[c] = read(c));
        return planes;
    }

    // The round light as one smooth curve of the distance.
    private static Func<double, double> WithoutEdges(Profile profile)
    {
        const int fromPx = 17, toPx = 170, degree = 5;
        const double scalePx = 50;
        var (values, evenly) = (new double[toPx - fromPx], new double[toPx - fromPx]);
        var columns = new double[degree + 1][];
        for (var k = 0; k <= degree; k++)
        {
            columns[k] = new double[values.Length];
        }
        for (var i = 0; i < values.Length; i++)
        {
            (values[i], evenly[i]) = (Math.Log(Math.Max(profile.At(fromPx + i), 1e-12)), 1);
            for (var k = 0; k <= degree; k++)
            {
                columns[k][i] = Math.Pow(Math.Log((fromPx + i) / scalePx), k);
            }
        }
        if (GiantMath.SolveRobust(columns, values, evenly) is not ({ } curve, _))
        {
            return profile.At;
        }
        return r =>
        {
            if (r is < fromPx or >= toPx)
            {
                return profile.At(r);
            }
            var (x, sum) = (Math.Log(r / scalePx), 0.0);
            for (var k = degree; k >= 0; k--)
            {
                sum = (sum * x) + curve[k];
            }
            return Math.Exp(sum);
        };
    }

    private void ReadSpikes()
    {
        if (_spider is null)
        {
            return;
        }
        _spider.Fit(LessTheGiant(_stars, _othersLight, ground: false), _leftOut, _unread, starsAreOut: _nearStars is not null);
        (_spikes, _spikesDoubt) = _spider.Draw();
    }

    // The wide surface that is the ground away from the giant, at a pixel of a window.
    private static double FarGround(double[] surface, GiantWindow window, int i)
        => GiantMath.SurfaceAt(surface, ((i % window.Side) - window.X) / RoundLight.GroundScalePx,
            ((i / window.Side) - window.Y) / RoundLight.GroundScalePx, RoundLight.GroundDegree);

    // The photo less these planes and the giant's light, and less the ground where asked.
    private float[][] LessTheGiant(float[][] less, float[][] andLess, bool ground) => ParallelPlanes(c =>
    {
        var plane = new float[_photo[c].Length];
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = (float)(_photo[c][i] - (less[c][i] + andLess[c][i]) - _profiles[c].FarAt(_whole.Distance[i]) - (ground ? FarGround(_farGround[c], _whole, i) : 0));
        }
        for (var i = 0; i < _inner.Distance.Length; i++)
        {
            var at = ToWhole(i);
            plane[at] = _photo[c][at] - (less[c][at] + andLess[c][at]) - _glare[c][i] - _reflectionLight[c][i] - (ground ? _ground[c][i] : 0);
        }
        return plane;
    });

    // The other bright stars' light, set aside like the small stars'; and with it known, where it still hides the giant's.
    private void ReadOtherStars()
    {
        if (_others is not { Any: true } others)
        {
            return;
        }
        (_othersLight, _othersOff, var doubt) = others.Read(LessTheGiant(_spikes, _stars, ground: true),
            usable: i => !_noData[i] && !_burnt[i] && _whole.Distance[i] > _burntPx + AlikeBesideBurntPx,
            giant: (c, i) => (float)_profiles[c].At(_whole.Distance[i]), _sigma);
        (_unread, _believed) = (Unread(doubt), Believed(doubt));
    }

    // Where the giant's light cannot be read: no data, or too much of another star in it.
    private bool[] Unread(float[]? doubt)
    {
        var result = _noData.AsSpan().ToArray();
        for (var i = 0; doubt is not null && i < result.Length; i++)
        {
            result[i] |= doubt[i] > 1;
        }
        return result;
    }

    // How far that light is believed where it is read, on the inner window.
    private float[] Believed(float[]? doubt)
    {
        var result = new float[_inner.Distance.Length];
        for (var i = 0; i < result.Length; i++)
        {
            var at = ToWhole(i);
            result[i] = _noData[at] ? 0 : doubt is null ? 1 : OtherStars.Believed(doubt[at]);
        }
        return result;
    }

    private void ReadNearStars(int rounds)
    {
        const double beyondPx = 3, spikesToPx = 550, threshold = 5.5, groundFromPx = 60, mostOff = 5;
        if (_form is null)
        {
            _left = LessSpikesAndStars();
            return;
        }
        var light = LessTheGiant(_spikes, _othersLight, ground: true);
        var withoutStars = Minus(light, _stars);
        var hidden = _unread.AsSpan().ToArray();
        for (var i = 0; i < hidden.Length; i++)
        {
            for (var c = 0; c < _channels; c++)
            {
                hidden[i] |= _starsDoubt[c][i] > _sigma[c];
            }
        }
        var ground = CoarseGround(withoutStars, hidden);
        var noise = ParallelPlanes(c =>
        {
            var plane = Array.ConvertAll(_spikesDoubt[c], v => (float)Math.Max(v, _sigma[c]));
            for (var i = 0; i < _inner.Distance.Length; i++)
            {
                plane[ToWhole(i)] = Math.Max(plane[ToWhole(i)], _noise[c][i]);
            }
            return plane;
        });
        var (usable, burnt) = (new bool[_unread.Length], new bool[_unread.Length]);
        for (var i = 0; i < usable.Length; i++)
        {
            var r = _whole.Distance[i];
            var zone = r < NearPx + beyondPx && r > _burntPx + 5;
            // One under another star's glow is looked for too, where that is known well enough: the giant's light is not read there, but beside it, where
            // half of such a star may lie.
            var known = !_noData[i];
            for (var c = 0; c < _channels; c++)
            {
                zone |= _spider is not null && _spikesDoubt[c][i] > 0 && r < spikesToPx;
                known &= _othersOff[c][i] < mostOff * _sigma[c];
                light[c][i] -= r < groundFromPx ? 0 : ground[c][i];
            }
            (usable[i], burnt[i]) = (zone && known && !_burnt[i], zone && known && _otherBurnt[i]);
        }
        var fit = new NearStarFit(_form, WholeSide, _cancellationToken);
        var stars = fit.Search(light, noise, usable, _nearStars, burnt, rounds, threshold);

        // What is no star but a piece of the giant's glare goes back to the giant, or the two would feed on each other.
        var (sure, glare) = Check(_form).Judge(OnInner(stars), Array.ConvertAll(Minus(light, fit.Draw(stars)), Inner), GiantLight(), InnerNoise());
        var (kept, spots) = (new List<NearStar>(), ImmutableArray.CreateBuilder<WeighedSpot>());
        for (var k = 0; k < stars.Length; k++)
        {
            var isStar = sure[k] && !IsPieceOfASpike(stars[k]);
            if (glare[k] > NearStarCheck.GlareFrom)
            {
                var (dx, dy, share) = (stars[k].X - _whole.X, stars[k].Y - _whole.Y, ShareOfTheGiant(stars[k]));
                isStar &= _telescope?.Spots?.Has(dx, dy, share) != true;
                spots.Add(new WeighedSpot(dx, dy, share, isStar));
            }
            if (isStar)
            {
                kept.Add(stars[k]);
            }
        }
        Spots = spots.ToImmutable();
        _nearStars = [.. kept];
        (_stars, _starsDoubt) = (fit.Draw(_nearStars), fit.DrawDoubt(_nearStars));
        _left = LessSpikesAndStars();
    }

    // How high a small star stands, as a share of the giant's round light at its place, all colours together.
    private double ShareOfTheGiant(NearStar star)
    {
        var r = Math.Sqrt(((star.X - _whole.X) * (star.X - _whole.X)) + ((star.Y - _whole.Y) * (star.Y - _whole.Y)));
        var (own, giant) = (0.0, 0.0);
        for (var c = 0; c < _channels; c++)
        {
            (own, giant) = (own + (star.Light[c] / _sigma[c]), giant + (_profiles[c].At(r) / _sigma[c]));
        }
        return own / Math.Max(giant, 1e-3);
    }

    // Close to the giant a piece of a spike has a star's form. A star on a spike makes that arm brighter than the spider's other
    // arms are at the same distance; a piece of one does not.
    private bool IsPieceOfASpike(NearStar star)
    {
        const double besidePx = 3, leastShare = .5;
        if (star.IsBurnt || SpikeDirections is not { Length: > 1 } arms)
        {
            return false;
        }
        var (dx, dy) = (star.X - _whole.X, star.Y - _whole.Y);
        var r = Math.Sqrt((dx * dx) + (dy * dy));
        double own = double.NaN;
        var others = new List<double>();
        foreach (var arm in arms)
        {
            var (sin, cos) = Math.SinCos(double.DegreesToRadians(arm));
            if ((dx * cos) + (dy * sin) > 0 && Math.Abs((dy * cos) - (dx * sin)) < besidePx)
            {
                own = BrightestAcross(sin, cos, r);
            }
            else if (BrightestAcross(sin, cos, r) is var other && double.IsFinite(other))
            {
                others.Add(other);
            }
        }
        if (!double.IsFinite(own) || others.Count == 0)
        {
            return false;
        }
        var light = 0.0;
        for (var c = 0; c < _channels; c++)
        {
            light += star.Light[c] / _sigma[c];
        }
        return own - GiantMath.Median(others) < leastShare * light;

        // The photo's brightest place across an arm at this distance, all colours together; not a number off the photo.
        double BrightestAcross(double sin, double cos, double along)
        {
            const double acrossPx = 2.5, stepPx = .5;
            var most = double.NaN;
            for (var across = -acrossPx; across <= acrossPx; across += stepPx)
            {
                var (x, y) = (_whole.X + (along * cos) - (across * sin), _whole.Y + (along * sin) + (across * cos));
                if (!(x >= 0 && y >= 0 && x <= WholeSide - 1 && y <= WholeSide - 1) || _unread[((int)Math.Round(y) * WholeSide) + (int)Math.Round(x)])
                {
                    continue;
                }
                var sum = 0.0;
                for (var c = 0; c < _channels; c++)
                {
                    sum += GiantFilters.Between(_photo[c], WholeSide, WholeSide, x, y) / _sigma[c];
                }
                most = double.IsNaN(most) ? sum : Math.Max(most, sum);
            }
            return most;
        }
    }

    // Where the photo says that the light taken from its other giants is more off than usual, so much more can pass for a star: a piece of
    // Maia's glare did, 14 px from it on a photo where that is twice.
    private NearStarCheck Check(StarForm form)
        => new(form, _inner, _sigma, Inner(_burnt), NearStarCheck.GiantWrong * Math.Max(_apart?.Times.Off ?? 1, 1), amongWisps: _apart is not null);

    private NearStar[] OnInner(NearStar[] stars)
        => Array.ConvertAll(stars, star => star with { X = star.X - _offsetX, Y = star.Y - _offsetY });

    // All of the giant's light on the inner window.
    private float[][] GiantLight() => ParallelPlanes(c =>
    {
        var plane = Inner(_spikes[c]);
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] += _glare[c][i] + _reflectionLight[c][i];
        }
        return plane;
    });

    // The noise on the inner window, that of the spikes with it.
    private float[][] InnerNoise() => ParallelPlanes(c =>
    {
        var plane = Inner(_spikesDoubt[c]);
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = Math.Max(plane[i], _noise[c][i]);
        }
        return plane;
    });

    private float[][] Finish()
    {
        const double starDoubt = .4, mostFillPx = 45, tooUneven = 4;
        const int readToPx = 90;

        // What still runs along the spikes.
        var rest = ParallelPlanes(c =>
        {
            var plane = Inner(_left[c]);
            for (var i = 0; i < plane.Length; i++)
            {
                plane[i] -= _glare[c][i] + _reflectionLight[c][i];
            }
            return plane;
        });
        var plate = _left;
        if (_spider is not null)
        {
            rest = Minus(rest, _spider.Leftover(rest, _innerLeftOut, Array.ConvertAll(_spikes, Inner), _inner));
            var outside = _leftOut.AsSpan().ToArray();
            for (var i = 0; i < _inner.Distance.Length; i++)
            {
                outside[ToWhole(i)] = true;
            }
            var lines = _spider.Leftover(_left, outside, _spikes, _whole);
            for (var i = 0; i < _inner.Distance.Length; i++)
            {
                foreach (var plane in lines)
                {
                    plane[ToWhole(i)] = 0;
                }
            }
            plate = Minus(plate, lines);
        }

        // The middle that cannot be measured: as far out as the photo less the giant is several times as uneven as the sky.
        var uneven = Array.ConvertAll(_noise, _rings.Medians);
        var last = 0;
        for (var k = 0; k < readToPx; k++)
        {
            for (var c = 0; c < _channels; c++)
            {
                last = uneven[c][k] / _sigma[c] > tooUneven ? k + 1 : last;
            }
        }
        FillPx = Math.Max(Math.Min(mostFillPx, Math.Max(last, _burntPx + BesideBurntPx)), _apart?.FromPx ?? 0);

        // Without any star, for the grain; where that is not to be trusted.
        var clean = Array.ConvertAll(plate, static plane => plane.AsSpan().ToArray());
        var doubtful = GiantFilters.Grow(_burnt, WholeSide, WholeSide, 5);
        for (var c = 0; c < _channels; c++)
        {
            for (var i = 0; i < _inner.Distance.Length; i++)
            {
                clean[c][ToWhole(i)] = rest[c][i];
            }
            for (var i = 0; i < doubtful.Length; i++)
            {
                doubtful[i] |= _starsDoubt[c][i] > starDoubt * _sigma[c];
            }
        }
        for (var i = 0; i < doubtful.Length; i++)
        {
            doubtful[i] |= _leftOut[i] || _unread[i];
        }

        // What was set aside goes back into the plate.
        float Stays(int c, int i) => _stars[c][i] + _othersLight[c][i];
        var withStars = ParallelPlanes(c =>
        {
            var plane = new float[_inner.Distance.Length];
            for (var i = 0; i < plane.Length; i++)
            {
                plane[i] = Stays(c, ToWhole(i)) + rest[c][i];
            }
            return plane;
        });
        var finish = new GiantFinish(_inner, _sigma, FillPx, _innerLeftOut, Inner(_burnt), GiantLight(), InnerNoise(),
            _believed, Array.ConvertAll(_othersLight, Inner), _apart is null ? null : new GiantFinish.Ground(_ground, Math.Max(_burntPx + BesideBurntPx, _apart.FromPx)));
        var middle = finish.Plate(withStars, rest, _nearStars is null ? null : OnInner(_nearStars),
            _form is null ? null : new NearStarFit(_form, InnerSide, _cancellationToken), _form is null ? null : Check(_form),
            finish.Grain(clean, doubtful, _whole, (_offsetX, _offsetY)), _top);

        const double fadeFromPx = 500, fadeToPx = 558;
        return ParallelPlanes(c =>
        {
            var plane = new float[plate[c].Length];
            for (var i = 0; i < plane.Length; i++)
            {
                var r = _whole.Distance[i];
                plane[i] = (float)(plate[c][i] + Stays(c, i) - (_profiles[c].FarAt(r) * (1 - GiantFilters.Step(fadeFromPx, fadeToPx, r))));
            }
            for (var i = 0; i < middle[c].Length; i++)
            {
                plane[ToWhole(i)] = middle[c][i];
            }
            // A star only adds light, so past its filled middle no pixel comes out brighter than the photo has it. A pixel without
            // data stays without, each colour by itself, as their borders lie a few pixels apart: glow taken off a zero makes it
            // look like dark sky, and one such row sets the black point of whoever reads the plate next.
            for (var i = 0; i < plane.Length; i++)
            {
                var photo = _photo[c][i];
                plane[i] = photo == 0 ? 0 : _whole.Distance[i] > FillPx ? Math.Min(plane[i], photo) : plane[i];
            }
            return plane;
        });
    }
}
