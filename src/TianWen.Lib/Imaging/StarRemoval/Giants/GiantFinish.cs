using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// The last step of taking a giant out. Its light is subtracted by now, and what is left near it is put in order:
/// <list type="bullet">
/// <item>Lines that run past the star, not at it (an edge in the light's way draws them side by side and in colours), and what is
/// left of the reflection's edge, go: whatever is long and thin in some direction. Not where a nebula round the star is known: its wisps
/// are long and thin.</item>
/// <item>Detail is held to what the same photo shows elsewhere: a few hundredths of a light hundreds of times the sky are no
/// sky.</item>
/// <item>The middle, where nothing can be measured, gets the ground round it and the photo's own grain, copied from places
/// without a star.</item>
/// <item>A small star stays whole: it is put back as fitted, unless it does not stand out of the giant's glare.</item>
/// <item>Where a nebula round the star is known, what stands out of it and of the giant's light for sure stays as the photo has it: a bright
/// knot of the nebula is no star.</item>
/// </list>
/// </summary>
internal sealed class GiantFinish
{
    private readonly GiantWindow _window;
    private readonly double[] _sigma;
    private readonly double _fillPx;
    private readonly bool[] _leftOut, _usable, _burnt;
    private readonly float[] _believed;
    private readonly float[][] _giant, _noise;
    private readonly float[][]? _others;
    private readonly Ground? _ground;
    private readonly Dictionary<double, float[]> _weights = [];

    /// <summary>The nebula and the sky under a giant's light, where that was told from the light.</summary>
    /// <param name="Planes">A plane per colour of the inner window.</param>
    /// <param name="SeenFromPx">From here on the photo's own detail may show, held to the sky's.</param>
    public sealed record Ground(float[][] Planes, double SeenFromPx);

    /// <param name="window">The inner window.</param>
    /// <param name="sigma">The sky's noise, per colour.</param>
    /// <param name="fillPx">Nearer the star than this nothing can be measured.</param>
    /// <param name="leftOut">Where the small stars' fit is not good enough, or there is no data.</param>
    /// <param name="burnt">The burnt pixels.</param>
    /// <param name="giant">The giant's light, a plane per colour.</param>
    /// <param name="noise">What the photo less the giant is off by.</param>
    /// <param name="believed">How far what was read is the giant's: 1 wholly, 0 not at all, where another star's glow lies or no data.</param>
    /// <param name="others">The other bright stars' light, which stays, a plane per colour; null for none.</param>
    /// <param name="ground">What lies under the giant's light, where that is known; null to read it off what lies round the fill.</param>
    public GiantFinish(GiantWindow window, double[] sigma, double fillPx, bool[] leftOut, bool[] burnt, float[][] giant, float[][] noise, float[] believed,
        float[][]? others = null, Ground? ground = null)
    {
        (_window, _sigma, _fillPx, _leftOut, _burnt, _giant, _noise) = (window, sigma, fillPx, leftOut, burnt, giant, noise);
        (_believed, _others, _ground) = (believed, others, ground);
        _usable = new bool[leftOut.Length];
        var share = new float[leftOut.Length];
        for (var i = 0; i < _usable.Length; i++)
        {
            _usable[i] = !leftOut[i] && window.Distance[i] > (ground?.SeenFromPx ?? fillPx) - 1;
            share[i] = _usable[i] ? 1 : 0;
        }
        foreach (var blur in (double[])[2.5, 3, LinesGroundPx, 8, 9])
        {
            _weights[blur] = Floor(DigFill.Gaussian(share, window.Side, window.Side, blur));
        }
    }

    // A plane under a Gaussian, what cannot be used left out of it.
    private float[] Smooth(float[] plane, double blur)
    {
        var used = new float[plane.Length];
        for (var i = 0; i < used.Length; i++)
        {
            used[i] = _usable[i] ? plane[i] : 0;
        }
        var result = DigFill.Gaussian(used, _window.Side, _window.Side, blur);
        var weight = _weights[blur];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] /= weight[i];
        }
        return result;
    }

    // The same, every pixel counting for as much as it is sure. Next to a star's burnt middle the photo less its light is off by a dozen
    // noises. Counted like the others, those pixels drew a dark crescent 6 noises deep a few pixels further out, where the light is weak and
    // what the photo shows is believed.
    private float[] SmoothSurest(int c, float[] plane, double blur)
    {
        var (used, sure) = (new float[plane.Length], new float[plane.Length]);
        for (var i = 0; i < used.Length; i++)
        {
            if (_usable[i])
            {
                var wrong = LightWrong * Math.Max(_giant[c][i], 0);
                sure[i] = (float)(_sigma[c] * _sigma[c] / ((_noise[c][i] * _noise[c][i]) + (wrong * wrong)));
                used[i] = sure[i] * plane[i];
            }
        }
        // Beside a strong giant every pixel weighs a ten thousandth and less, so only where there is none at all is the answer nothing.
        var (result, weight) = (DigFill.Gaussian(used, _window.Side, _window.Side, blur), DigFill.Gaussian(sure, _window.Side, _window.Side, blur));
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = weight[i] > 0 ? result[i] / weight[i] : 0;
        }
        return result;
    }

    private static float[] Floor(float[] weight) => Array.ConvertAll(weight, static w => Math.Max(w, 1e-3f));

    // The share of itself the giant's light is off by.
    private const double LightWrong = .035;

    /// <summary>The plate: the inner window without the giant, a plane per colour.</summary>
    /// <param name="photo">The photo less the giant, the small stars in it.</param>
    /// <param name="rest">The same less the small stars as fitted.</param>
    /// <param name="stars">The small stars, their places on this window; null where none could be fitted.</param>
    /// <param name="fit">What draws them.</param>
    /// <param name="check">What tells which are surely stars.</param>
    /// <param name="grain">The photo's own grain for the pixels up to <see cref="GrainReachPx"/> past the fill, 0 elsewhere.</param>
    /// <param name="top">The photo's highest value at the giant, per colour: nothing on the plate is above it.</param>
    public float[][] Plate(float[][] photo, float[][] rest, NearStar[]? stars, NearStarFit? fit, NearStarCheck? check, float[][] grain, double[] top)
    {
        var (sure, glare) = stars is { Length: > 0 } && check is not null ? check.Judge(stars, rest, _giant, _noise) : ([], []);
        var (plate, asSeen) = PutTogether(photo, rest, stars, sure, glare, fit, grain, top);
        if (_ground is { } ground)
        {
            // The check asks whether a small star is one. What the photo surely shows over the plate is there, star or not, and stays as fitted:
            // where it goes on behind the giant's burnt middle, nothing else says how. Of the three stars that fit the knot next to Merope the
            // check doubted two on one night and none on the next, and the knot ended there in an arc round Merope.
            var shown = SurelyShown(plate, photo, asSeen, ground);
            var doubted = false;
            for (var k = 0; stars is not null && k < sure.Length; k++)
            {
                if (!sure[k] && shown.IsMoreAt(stars[k], _window.Side))
                {
                    (sure[k], doubted) = (true, true);
                }
            }
            if (doubted)
            {
                (plate, asSeen) = PutTogether(photo, rest, stars, sure, glare, fit, grain, top);
                shown = SurelyShown(plate, photo, asSeen, ground);
            }
            Take(shown, plate, ground, top);
        }
        return plate;
    }

    // The plate with these small stars on it; and those of them that went back as the photo has them.
    private (float[][] Plate, List<NearStar> AsSeen) PutTogether(float[][] photo, float[][] rest, NearStar[]? stars, bool[] sure, double[] glare, NearStarFit? fit,
        float[][] grain, double[] top)
    {
        var channels = _sigma.Length;
        var kept = Array.ConvertAll(_sigma, _ => new float[_usable.Length]);
        rest = Array.ConvertAll(rest, static plane => plane.AsSpan().ToArray());
        var asSeen = new List<NearStar>();
        if (stars is not null && fit is not null && sure.Length > 0)
        {
            const double thousandsOfNoise = 150;
            var (asFitted, doubtful) = (new List<NearStar>(), new List<NearStar>());
            for (var k = 0; k < stars.Length; k++)
            {
                (sure[k] ? stars[k].IsBurnt && glare[k] >= thousandsOfNoise ? asSeen : asFitted : doubtful).Add(stars[k]);
            }
            kept = fit.Draw([.. asFitted]);
            // One that may be a piece of a line goes back in before the lines are looked for.
            var back = fit.Draw([.. doubtful]);
            for (var c = 0; c < channels; c++)
            {
                Add(rest[c], back[c]);
            }
            foreach (var star in asSeen)
            {
                PutBackAsSeen(star, photo, fit.Draw([star]), kept);
            }
        }
        for (var c = 0; _others is not null && c < channels; c++)
        {
            Add(kept[c], _others[c]);
        }
        if (_ground is null)
        {
            var lines = Lines(rest);
            Parallel.For(0, channels, c =>
            {
                for (var i = 0; i < rest[c].Length; i++)
                {
                    rest[c][i] -= lines[c][i];
                }
            });
        }
        var plate = new float[channels][];
        Parallel.For(0, channels, c => plate[c] = OneColour(c, photo[c], rest[c], kept[c], grain[c], top[c]));
        return (plate, asSeen);
    }

    // What the photo less the giant has over the plate, a plane per colour; by how many times what it can be off by, in the clearest colour; and what
    // of it is surely there, down to its rim.
    private sealed record Shown(float[][] More, float[] Clear, bool[] ItsOwn)
    {
        public bool IsMoreAt(NearStar star, int side)
        {
            var (x, y) = ((int)Math.Round(star.X), (int)Math.Round(star.Y));
            return x >= 0 && y >= 0 && x < side && y < side && ItsOwn[(y * side) + x] && Array.TrueForAll(More, plane => plane[(y * side) + x] > 0);
        }
    }

    // Over a known ground the plate has that, the small stars as fitted, and beside them the photo's detail held to the sky's. A bright knot of
    // the nebula is neither: the one to three stars that fit it are up to three times too bright in its middle and have nothing of its rim,
    // and they are others on the next night (IC 349, 26 px from Merope and as bright there as Merope's own light). So where the photo less
    // the giant differs from the plate by several times what the giant's light can be off by, the photo is right, in all colours alike. Read
    // on two nights beside eight giants of the Pleiades, all that differed by three times and more stood there on both.
    private Shown SurelyShown(float[][] plate, float[][] photo, List<NearStar> asSeen, Ground ground)
    {
        const double blur = 1, surely = 5, asSeenPx = 9;
        var side = _window.Side;
        var more = Array.ConvertAll(plate, _ => new float[_usable.Length]);
        var clear = new float[_usable.Length];
        for (var c = 0; c < plate.Length; c++)
        {
            for (var i = 0; i < clear.Length; i++)
            {
                more[c][i] = Shows(i) ? photo[c][i] - plate[c][i] : 0;
            }
            var smooth = DigFill.Gaussian(more[c], side, side, blur);
            for (var i = 0; i < clear.Length; i++)
            {
                var wrong = LightWrong * Math.Max(_giant[c][i], 0);
                clear[i] = Math.Max(clear[i], (float)(Math.Abs(smooth[i]) / Math.Sqrt((_noise[c][i] * _noise[c][i]) + (wrong * wrong))));
            }
        }
        // What hangs together with a sure place is its own, down to its rim.
        return new Shown(more, clear, GiantFilters.Spread(Array.ConvertAll(clear, static v => v > surely), Array.ConvertAll(clear, static v => v > HangsOnTo), side, side));

        // Not in the burnt middle, nor where another star's glow lies or no data. A burnt star was put back as seen already, its rim made
        // the same all the way round.
        bool Shows(int i)
            => _window.Distance[i] > ground.SeenFromPx && !_burnt[i] && _believed[i] > 0
                && !asSeen.Exists(star => Math.Pow((i % side) - star.X, 2) + Math.Pow((i / side) - star.Y, 2) < asSeenPx * asSeenPx);
    }

    // This many times what the photo can be off by, a rim still hangs together with what it is the rim of.
    private const double HangsOnTo = 2.5;

    // That much of the photo on the plate. It ends softly on all sides, or one pixel between two such places stays as it was, and a knot that goes on
    // behind the star's burnt middle is cut off there with an edge.
    private void Take(Shown shown, float[][] plate, Ground ground, double[] top)
    {
        const double hangsOnFrom = 1, rimPx = 2, beginsOverPx = 9;
        var near = DigFill.Gaussian(Array.ConvertAll(shown.ItsOwn, static own => own ? 1f : 0f), _window.Side, _window.Side, rimPx);
        for (var i = 0; i < near.Length; i++)
        {
            var share = GiantFilters.Step(hangsOnFrom, HangsOnTo, shown.Clear[i]) * Math.Min(2 * near[i], 1)
                * GiantFilters.Step(ground.SeenFromPx, ground.SeenFromPx + beginsOverPx, _window.Distance[i]);
            for (var c = 0; share > 0 && c < plate.Length; c++)
            {
                plate[c][i] = (float)Math.Min(plate[c][i] + (shown.More[c][i] * share), top[c]);
            }
        }
    }

    private static void Add(float[] plane, float[] more)
    {
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] += more[i];
        }
    }

    // A burnt star closest in is thousands of times the noise, and its form is not known that well: its middle goes back as the photo
    // has it, over the level just round it, its rim the same all the way round. Its light further out goes back as fitted, or the
    // remover would be shown a star cut off 6 px out.
    private void PutBackAsSeen(NearStar star, float[][] photo, float[][] fitted, float[][] kept)
    {
        const double groundFromPx = 5.5, groundToPx = 9, starPx = 7, rimFromPx = 2, rimToPx = 6, alikePx = .6, seenToPx = 4, fittedFromPx = 6;
        var side = _window.Side;
        var (ground, near) = (new List<int>(), new List<(int At, double R)>());
        double DistanceTo(int i)
        {
            var (dx, dy) = ((i % side) - star.X, (i / side) - star.Y);
            return Math.Sqrt((dx * dx) + (dy * dy));
        }
        for (var y = Math.Max(0, (int)(star.Y - groundToPx)); y <= Math.Min(side - 1, (int)(star.Y + groundToPx) + 1); y++)
        {
            for (var x = Math.Max(0, (int)(star.X - groundToPx)); x <= Math.Min(side - 1, (int)(star.X + groundToPx) + 1); x++)
            {
                var i = (y * side) + x;
                var r = DistanceTo(i);
                if (r > groundFromPx && r < groundToPx && !_burnt[i])
                {
                    ground.Add(i);
                }
                if (r < starPx)
                {
                    near.Add((i, r));
                }
            }
        }
        double[][] columns = [new double[ground.Count], new double[ground.Count], new double[ground.Count]];
        for (var k = 0; k < ground.Count; k++)
        {
            (columns[0][k], columns[1][k], columns[2][k]) = (1, (ground[k] % side) - star.X, (ground[k] / side) - star.Y);
        }
        var evenly = new double[ground.Count];
        Array.Fill(evenly, 1);
        for (var c = 0; c < photo.Length; c++)
        {
            var values = ground.ConvertAll(i => (double)photo[c][i] - fitted[c][i]).ToArray();
            if (GiantMath.SolveRobust(columns, values, evenly, rounds: 5) is not ({ } level, _))
            {
                Add(kept[c], fitted[c]);
                continue;
            }
            var over = near.ConvertAll(p => photo[c][p.At] - level[0] - (level[1] * ((p.At % side) - star.X)) - (level[2] * ((p.At / side) - star.Y)));
            for (var k = 0; k < near.Count; k++)
            {
                var (at, r) = near[k];
                var own = over[k];
                if (r is > rimFromPx and < rimToPx && !_burnt[at])
                {
                    var alike = new List<double>();
                    for (var j = 0; j < near.Count; j++)
                    {
                        if (Math.Abs(near[j].R - r) < alikePx)
                        {
                            alike.Add(over[j]);
                        }
                    }
                    own = GiantMath.Median(alike);
                }
                kept[c][at] += (float)(Math.Max(own, 0) * (1 - GiantFilters.Step(seenToPx, fittedFromPx, r)));
            }
            for (var i = 0; i < fitted[c].Length; i++)
            {
                if (fitted[c][i] != 0)
                {
                    kept[c][i] += (float)(fitted[c][i] * GiantFilters.Step(seenToPx, fittedFromPx, DistanceTo(i)));
                }
            }
        }
    }

    private const double LinesGroundPx = 7;

    // What is long and thin in some direction: at every pixel, the direction in which the middle value along a short line stands
    // out the most. Done twice, the second time on what the first left.
    private float[][] Lines(float[][] rest)
    {
        const double fromPx = 12, toPx = 130, fadePx = 30, glareFrom = 5;
        const int half = 7, directions = 18, fewest = 5;
        const double least = .9, mostOfGiant = .3;
        var side = _window.Side;
        var channels = rest.Length;
        var share = Array.ConvertAll(_usable, static u => u ? 1f : 0f);
        var pixels = new List<int>();
        for (var i = 0; i < _usable.Length; i++)
        {
            if (_window.Distance[i] is > (float)fromPx and < (float)toPx)
            {
                for (var c = 0; c < channels; c++)
                {
                    if (_giant[c][i] / _sigma[c] > glareFrom)
                    {
                        pixels.Add(i);
                        break;
                    }
                }
            }
        }
        var lines = Array.ConvertAll(rest, _ => new float[_usable.Length]);
        for (var round = 0; round < 2; round++)
        {
            var clear = new float[channels][];
            Parallel.For(0, channels, c =>
            {
                var left = new float[_usable.Length];
                for (var i = 0; i < left.Length; i++)
                {
                    left[i] = rest[c][i] - lines[c][i];
                }
                var ground = Smooth(left, LinesGroundPx);
                for (var i = 0; i < left.Length; i++)
                {
                    left[i] = _usable[i] ? (left[i] - ground[i]) / _noise[c][i] : 0;
                }
                clear[c] = left;
            });
            var found = Array.ConvertAll(rest, _ => new float[_usable.Length]);
            Parallel.For(0, pixels.Count, n =>
            {
                var at = pixels[n];
                var (x, y) = (at % side, at / side);
                var towards = Math.Atan2(y - _window.Y, x - _window.X);
                Span<float> values = stackalloc float[channels * ((2 * half) + 1)];
                Span<double> best = stackalloc double[channels];
                Span<double> own = stackalloc double[channels];
                var most = -1.0;
                for (var a = 0; a < directions; a++)
                {
                    var (sin, cos) = Math.SinCos(towards + ((a - (directions / 2)) * Math.PI / directions));
                    var count = 0;
                    for (var t = -half; t <= half; t++)
                    {
                        var (px, py) = (x + (t * cos), y + (t * sin));
                        if (px < 0 || py < 0 || px > side - 1 || py > side - 1 || !(GiantFilters.Between(share, side, side, px, py) > .7))
                        {
                            continue;
                        }
                        for (var c = 0; c < channels; c++)
                        {
                            values[(c * ((2 * half) + 1)) + count] = (float)GiantFilters.Between(clear[c], side, side, px, py);
                        }
                        count++;
                    }
                    var sum = 0.0;
                    for (var c = 0; c < channels; c++)
                    {
                        own[c] = count >= fewest ? StatisticsHelper.MedianFast(values.Slice(c * ((2 * half) + 1), count)) : 0;
                        sum += Math.Abs(own[c]);
                    }
                    if (sum > most)
                    {
                        most = sum;
                        own.CopyTo(best);
                    }
                }
                var fade = 1 - GiantFilters.Step(toPx - fadePx, toPx, _window.Distance[at]);
                for (var c = 0; c < channels; c++)
                {
                    var limit = mostOfGiant * Math.Max(_giant[c][at], 0);
                    var height = Math.Sign(best[c]) * Math.Max(Math.Abs(best[c]) - least, 0) * _noise[c][at] * fade;
                    found[c][at] = (float)Math.Clamp(height, -limit, limit);
                }
            });
            Parallel.For(0, channels, c =>
            {
                var ground = Smooth(found[c], LinesGroundPx);
                for (var i = 0; i < ground.Length; i++)
                {
                    if (found[c][i] != 0)
                    {
                        lines[c][i] += found[c][i] - ground[i];
                    }
                }
            });
        }
        return lines;
    }

    /// <summary>How far past the fill the photo's own grain is asked for.</summary>
    public const double GrainReachPx = 10;

    // One colour put together: the ground in the middle, the photo's detail held to the sky's near it, the small stars on top.
    private float[] OneColour(int c, float[] photo, float[] rest, float[] kept, float[] grain, double top)
    {
        const int degree = 2;
        const double scalePx = 40, lowBlur = 2.5, wideBlur = 9, leastSeen = .02, starDoubt = .3;
        var side = _window.Side;
        var (sigma, distance) = (_sigma[c], _window.Distance);

        // The ground the middle gets: what is known to lie there, or a surface through what lies just outside it.
        double X(int i) => ((i % side) - _window.X) / scalePx;
        double Y(int i) => ((i / side) - _window.Y) / scalePx;
        double[] surface = [];
        if (_ground is null)
        {
            var ring = new List<int>();
            for (var i = 0; i < _usable.Length; i++)
            {
                if (_usable[i] && distance[i] > _fillPx + 1 && distance[i] < _fillPx + 45)
                {
                    ring.Add(i);
                }
            }
            surface = SurfaceOver(ring, X, Y, degree, i => rest[i], i => 1 / _noise[c][i]) ?? new double[GiantMath.SurfaceTerms(degree)];
        }
        // The surface was read this far out and says nothing further on; the ground that is known goes over into the photo's own by itself.
        var (pastFrom, pastTo) = _ground is null ? (_fillPx + 30, _fillPx + 46) : (NebulaUnderGlare.HandsOverFromPx, NebulaUnderGlare.HandsOverToPx);
        // How near the photo's own detail shows.
        var (seenFrom, readFrom) = _ground is { SeenFromPx: var from } ? (from, from) : (_fillPx, _fillPx - 1);

        // What the photo shows, in three widths: its grain, its small detail, and what is wider. Where the ground is known, what it shows
        // over that: smoothed along with it a steep nebula came out too low (120 noises high and 30 px wide, by 5 just past the fill).
        var known = _ground?.Planes[c];
        if (known is not null)
        {
            rest = rest.AsSpan().ToArray();
            for (var i = 0; i < rest.Length; i++)
            {
                rest[i] -= known[i];
            }
        }
        var low = known is null ? Smooth(rest, lowBlur) : SmoothSurest(c, rest, lowBlur);
        var wide = known is null ? Smooth(rest, wideBlur) : SmoothSurest(c, rest, wideBlur);
        var fine = new float[rest.Length];
        var middle = new float[rest.Length];
        for (var i = 0; i < fine.Length; i++)
        {
            (fine[i], middle[i]) = (rest[i] - low[i], low[i] - wide[i]);
        }
        HoldToTheSky(c, fine, blur: 3, most: 3.2, from: 4, to: 14);
        var asRead = known is null ? null : middle.AsSpan().ToArray();
        HoldToTheSky(c, middle, blur: 8, most: 3, from: 12, to: 40);
        var glare = DigFill.Gaussian(_giant[c], side, side, 4);

        var result = new float[rest.Length];
        for (var i = 0; i < result.Length; i++)
        {
            // All of it is over the known ground, where there is one, until it is put together.
            var under = known is null ? 0 : known[i];
            var ground = known is null ? GiantMath.SurfaceAt(surface, X(i), Y(i), degree) : 0;
            // Where the ground and the photo's wide light differ by no more than the giant's own error, the ground is believed.
            var off = wide[i] - ground;
            var doubt = LightWrong * Math.Max(glare[i], 0);
            var past = GiantFilters.Step(pastFrom, pastTo, distance[i]);
            var believe = Math.Max(off * off / ((off * off) + (doubt * doubt) + 1e-30), past);
            // Behind another star's glow there may be no wide light to be seen.
            var seesWide = _weights[wideBlur][i] > leastSeen;
            var broad = seesWide ? ground + (off * believe) : ground;
            var value = broad;
            if (distance[i] > readFrom)
            {
                var asSeen = photo[i] - kept[i] - under;
                if (!_leftOut[i])
                {
                    value += middle[i] + fine[i];
                }
                else if (distance[i] >= _fillPx + 8)
                {
                    // A star's own pixels as the photo has them, but next to the giant never darker than what is round them, less its noise
                    // and a share of the star's own light: one thousands of noises high is not fitted to a few of them, and held to that it
                    // got a rim of coloured dots, every pixel where the fit is too high lifted up to the fit.
                    value = asSeen;
                    if (asRead is not null && seesWide)
                    {
                        // Round them the known ground is believed over the photo's own wide light, and its small detail is held to the sky's. What the
                        // two take off or add there goes on into here, the more of it the more there was to read beside them. Else the mask of a small
                        // star stands on the plate as a disc, as high as the photo is over the ground.
                        value -= (off * (1 - believe) * Math.Min(2 * _weights[wideBlur][i], 1)) + ((asRead[i] - middle[i]) * Math.Min(2 * _weights[lowBlur][i], 1));
                    }
                    value += (Math.Max(value, broad - (2.5 * sigma) - (starDoubt * Math.Max(kept[i], 0))) - value) * GiantFilters.Step(4, 14, _giant[c][i] / sigma) * (seesWide ? 1 : 1 - past);
                }
                // Where another star's glow lies the photo stays as it is: what is round that is too far off to say how dark it may be, and a nebula
                // darker there than here got a flat patch with an edge (Maia, beside 21 Tauri). Towards such a place all of the above is done less
                // and less, or an edge stands where it begins; and it is seen no worse next to the fill than elsewhere: cut off there, a small star
                // lost its nearer half (28 px from a giant in the Pleiades).
                value += (1 - _believed[i]) * (asSeen - value);
            }
            var seen = GiantFilters.Step(seenFrom, _fillPx + 8, distance[i]);
            value = (ground * (1 - seen)) + (value * seen) + (grain[i] * Math.Sqrt(Math.Max(1 - (seen * seen), 0))) + kept[i];
            result[i] = (float)Math.Min(value + under, top);
        }
        return result;
    }

    /// <summary>A surface through the pixels, robust. Null where they do not settle one.</summary>
    internal static double[]? SurfaceOver(List<int> pixels, Func<int, double> x, Func<int, double> y, int degree, Func<int, double> value, Func<int, double> inverseError)
    {
        var columns = new double[GiantMath.SurfaceTerms(degree)][];
        for (var k = 0; k < columns.Length; k++)
        {
            columns[k] = new double[pixels.Count];
        }
        var (values, errors) = (new double[pixels.Count], new double[pixels.Count]);
        Span<double> terms = stackalloc double[columns.Length];
        for (var n = 0; n < pixels.Count; n++)
        {
            GiantMath.Surface(x(pixels[n]), y(pixels[n]), degree, terms);
            for (var k = 0; k < columns.Length; k++)
            {
                columns[k][n] = terms[k];
            }
            (values[n], errors[n]) = (value(pixels[n]), inverseError(pixels[n]));
        }
        return GiantMath.SolveRobust(columns, values, errors)?.Unknowns;
    }

    // Detail next to the giant as strong as the photo's detail is away from it, no stronger.
    private void HoldToTheSky(int c, float[] detail, double blur, double most, double from, double to)
    {
        var square = new float[detail.Length];
        for (var i = 0; i < square.Length; i++)
        {
            square[i] = detail[i] * detail[i];
        }
        var strength = Smooth(square, blur);
        var away = new List<float>();
        for (var i = 0; i < strength.Length; i++)
        {
            if (_usable[i] && _window.Distance[i] is > 120 and < 200)
            {
                away.Add(strength[i]);
            }
        }
        if (away.Count == 0)
        {
            return;
        }
        var typical = GiantMath.Median(away);
        var limit = most * Math.Sqrt(typical);
        for (var i = 0; i < detail.Length; i++)
        {
            var held = Math.Clamp(detail[i] * Math.Min(1, Math.Sqrt(typical / Math.Max(strength[i], 1e-30))), -limit, limit);
            detail[i] += (float)((held - detail[i]) * GiantFilters.Step(from, to, _giant[c][i] / _sigma[c]));
        }
    }

    /// <summary>
    /// The photo's own grain for the middle: each pixel's from the nearest place round the giant where the same pixel, moved
    /// there, has no star, no burnt spot and nothing that stands out.
    /// </summary>
    /// <param name="clean">The photo less the giant and the small stars, a plane per colour, on the whole window.</param>
    /// <param name="doubtful">Where that is not to be used.</param>
    /// <param name="whole">The whole window.</param>
    /// <param name="offset">The inner window's corner on it, along x and y alike.</param>
    public float[][] Grain(float[][] clean, bool[] doubtful, GiantWindow whole, (int X, int Y) offset)
    {
        const int beyondPx = 160;
        const double blur = 3, leastSeen = .6, standsOut = 4.5;
        var side = _window.Side;
        var (x0, y0) = (Math.Max(0, offset.X - beyondPx), Math.Max(0, offset.Y - beyondPx));
        var width = Math.Min(whole.Side, offset.X + side + beyondPx) - x0;
        var height = Math.Min(whole.Side, offset.Y + side + beyondPx) - y0;
        var good = new bool[width * height];
        for (var i = 0; i < good.Length; i++)
        {
            good[i] = !doubtful[((y0 + (i / width)) * whole.Side) + x0 + (i % width)];
        }
        var seen = DigFill.Gaussian(Array.ConvertAll(good, static g => g ? 1f : 0f), width, height, blur);
        var weight = Floor(seen);
        var fine = new float[clean.Length][];
        var stands = new bool[clean.Length][];
        Parallel.For(0, clean.Length, c =>
        {
            var own = new float[good.Length];
            for (var i = 0; i < own.Length; i++)
            {
                own[i] = good[i] ? clean[c][((y0 + (i / width)) * whole.Side) + x0 + (i % width)] : 0;
            }
            var ground = DigFill.Gaussian(own, width, height, blur);
            var sizes = new List<float>();
            for (var i = 0; i < own.Length; i++)
            {
                own[i] -= ground[i] / weight[i];
                if (good[i])
                {
                    sizes.Add(Math.Abs(own[i]));
                }
            }
            var most = sizes.Count == 0 ? 0 : standsOut * GiantMath.MadToSigma * GiantMath.Median(sizes);
            (fine[c], stands[c]) = (own, Array.ConvertAll(own, v => Math.Abs(v) > most));
        });
        var bad = new bool[good.Length];
        for (var i = 0; i < bad.Length; i++)
        {
            bad[i] = Array.Exists(stands, plane => plane[i]);
        }
        bad = GiantFilters.Grow(bad, width, height, 2);
        for (var i = 0; i < bad.Length; i++)
        {
            bad[i] |= !good[i] || seen[i] < leastSeen;
        }

        var middle = new List<int>();
        for (var i = 0; i < _window.Distance.Length; i++)
        {
            if (_window.Distance[i] < _fillPx + GrainReachPx)
            {
                middle.Add(i);
            }
        }
        // Where each place's pixels lie for the middle's; the places with the fewest bad pixels first.
        var places = new List<(int Bad, int Order, int Shift)>();
        foreach (var r in (int[])[90, 110, 130, 150, 175, 200, 230, 260])
        {
            for (var t = 0; t < 24; t++)
            {
                var (sin, cos) = Math.SinCos(t * Math.PI / 12);
                var (dx, dy) = (offset.X - x0 + (int)Math.Round(r * cos), offset.Y - y0 + (int)Math.Round(r * sin));
                var count = 0;
                var inside = true;
                foreach (var i in middle)
                {
                    var (x, y) = ((i % side) + dx, (i / side) + dy);
                    inside &= x >= 0 && y >= 0 && x < width && y < height;
                    if (!inside)
                    {
                        break;
                    }
                    count += bad[(y * width) + x] ? 1 : 0;
                }
                if (inside)
                {
                    places.Add((count, places.Count, (dy * width) + dx));
                }
            }
        }
        places.Sort();
        var grain = Array.ConvertAll(clean, _ => new float[_window.Distance.Length]);
        foreach (var i in middle)
        {
            foreach (var (_, _, shift) in places)
            {
                var from = ((i / side) * width) + (i % side) + shift;
                if (!bad[from])
                {
                    for (var c = 0; c < grain.Length; c++)
                    {
                        grain[c][i] = fine[c][from];
                    }
                    break;
                }
            }
        }
        return grain;
    }
}
