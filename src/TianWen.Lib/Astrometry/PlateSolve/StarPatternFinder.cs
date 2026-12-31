using System;
using System.Buffers;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.Lib.Astrometry.PlateSolve;

/// <summary>
/// Finds where on the whole sky a frame lies, how large it is drawn and which way round, from its stars alone: for a frame that states no place, a wrong one, no scale or a wrong one.
/// </summary>
/// <remarks>
/// <para><b>Four stars are a pattern.</b> The two farthest apart are its ruler, and where the other two lie along it and beside it are four numbers that no shift, turn or change of scale alters.
/// The patterns of the frame's brightest stars are kept in a table; then the sky is walked patch by patch, the patterns of each patch's brightest stars are made and looked up in it. One that is
/// there says where the frame would lie, and the other stars of that place say whether it does.</para>
/// <para><b>It answers a place and a scale, never a solution.</b> The solve runs from them as from a header's, and its acceptance gate has the last word, so a wrong answer here costs a failed
/// solve and never a wrong one.</para>
/// <para><b>The sky's patterns are made as they are needed and never kept.</b> There are some millions of them, a frame has some ten thousand, so it is the frame's that are put into the table. All
/// of a level's patches are walked before the best place is taken, so the same stars always give the same answer, however many threads there are.</para>
/// </remarks>
internal static class StarPatternFinder
{
    /// <param name="RaHours">Right ascension of the frame's middle, in hours.</param>
    /// <param name="DecDeg">Its declination, in degrees.</param>
    /// <param name="ScaleArcsec">Arc seconds per pixel.</param>
    /// <param name="Mirrored">Whether the frame shows the sky the wrong way round, its first row taken for the top one.</param>
    /// <param name="Matched">How many of the catalogue's stars that should be in the frame are there, besides the pattern's own four.</param>
    /// <param name="Expected">How many should be.</param>
    /// <param name="Score">How unlikely that many are by chance: the natural logarithm of one in so many.</param>
    internal readonly record struct Found(double RaHours, double DecDeg, double ScaleArcsec, bool Mirrored, int Matched, int Expected, double Score);

    /// <summary>So many of the frame's brightest stars make its patterns.</summary>
    private const int PatternStars = 60;

    /// <summary>And so many are asked whether a place is right.</summary>
    private const int CensusStars = 300;

    /// <summary>Fewer stars than these say nothing: four are the pattern, and as many again have to agree.</summary>
    internal const int FewestStars = 8;

    /// <summary>So many of the brightest stars about a patch of the sky make its patterns: a third as dense on the sky as the frame's, for a star that is bright in one may be missing or fainter in the other.</summary>
    private const int BrightestAboutAPatch = 14;

    /// <summary>A ruler is as long as a patch is wide, or up to this many times longer.</summary>
    private const float LongestRuler = 1.5f;

    /// <summary>How far each of the four numbers may be off, in rulers, before the stars' own places: what the lens and the tangent plane bend a pattern.</summary>
    private const float Bend = 0.004f;

    /// <summary>How far off a star's place may be in the frame, in pixels.</summary>
    private const float OffInPixels = 0.7f;

    /// <summary>The table's cells along each of the four numbers.</summary>
    private const int Steps = 25;

    /// <summary>A frame whose long side is this wide or narrower, in degrees, is as good as flat: across its patterns the tangent plane stretches by less than half a percent.</summary>
    private const double FlatTo = 11.0;

    /// <summary>The smallest patches the whole sky is cut into, in degrees: the catalogue has two or three stars in each.</summary>
    private const double SmallestOnTheWholeSky = 0.2;

    /// <summary>
    /// The place whose stars are the frame's, or null where none stands out.
    /// </summary>
    /// <param name="detected">The frame's stars in pixels, the brightest first.</param>
    /// <param name="width">The frame's width in pixels.</param>
    /// <param name="height">Its height.</param>
    /// <param name="db">The star catalogue.</param>
    /// <param name="scaleArcsec">Arc seconds per pixel as the frame states them, asked first; null where it does not.</param>
    /// <param name="near">Where the frame's middle is looked for first, by a direction and an angle in radians; null where nobody knows. The fewer places are asked about, the fewer stars settle it.</param>
    /// <param name="nowhereElse">Whether it is looked for there only, and not over the whole sky after that.</param>
    /// <param name="logger">Told what was asked and what came of it.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    internal static Found? TryFind(
        ReadOnlySpan<Vector2> detected, int width, int height, ICelestialObjectDB db, double? scaleArcsec = null, (Vector3 Middle, float Angle)? near = null, bool nowhereElse = false,
        ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        if (detected.Length < FewestStars || width <= 0 || height <= 0 || db.Tycho2StarCount == 0)
        {
            return null;
        }

        using var sky = new Sky(db);
        var stars = detected[..Math.Min(detected.Length, CensusStars)].ToArray();
        return (near is null ? null : TryFind(stars, width, height, sky, scaleArcsec, near, logger, cancellationToken))
            ?? (near is not null && nowhereElse ? null : TryFind(stars, width, height, sky, scaleArcsec, within: null, logger, cancellationToken));
    }

    private static Found? TryFind(
        Vector2[] stars, int width, int height, Sky sky, double? scaleArcsec, (Vector3 Middle, float Angle)? within, ILogger? logger, CancellationToken cancellationToken)
    {
        var (longSide, shortSide) = (Math.Max(width, height), Math.Min(width, height));

        // As the frame says it is, give or take what a focal length is wrong by.
        if (scaleArcsec / 3600.0 is { } stated and > 0 && stated * longSide < 90.0)
        {
            foreach (var part in (ReadOnlySpan<double>)[0.35, 0.5, 0.24, 0.7])
            {
                if (part * stated * shortSide < (within is null ? SmallestOnTheWholeSky : 0.03))
                {
                    continue;
                }
                using var asStated = new Frame(stars, width, height, stated, part * 0.8 * shortSide, part * LongestRuler * 1.25 * shortSide);
                if (Ask(sky, asStated, part * stated * shortSide, (0.85f, 1.18f), within, logger, cancellationToken) is { } answer)
                {
                    return answer;
                }
            }
        }

        // At any scale: the rulers from a sixth of the frame's short side to most of it, against rulers on the sky of one size after the other. The large ones first, for there are few of them.
        using var flat = new Frame(stars, width, height, 5.0 / longSide, 0.17 * shortSide, 0.75 * shortSide);
        return AskFlat(3.2, 1.5) ?? AskWide() ?? AskFlat(1.14, SmallestOnTheWholeSky);

        Found? AskFlat(double from, double to)
        {
            for (var size = from; size > to; size /= 1.41)
            {
                if (Ask(sky, flat, size, (0.08f, (float)(FlatTo / 5.0)), within, logger, cancellationToken) is { } answer)
                {
                    return answer;
                }
            }
            return null;
        }

        // A wide frame's patterns are bent by the plane that it is drawn on, by as much as it is wide.
        Found? AskWide()
        {
            for (var field = 13.5; field < 60.0; field *= 1.4)
            {
                var scale = field / longSide;
                using var wide = new Frame(stars, width, height, scale, 0.2 * shortSide, 0.7 * shortSide);
                if (Ask(sky, wide, 0.33 * scale * shortSide, (0.8f, 1.25f), within, logger, cancellationToken) is { } answer)
                {
                    return answer;
                }
            }
            return null;
        }
    }

    // One size of patterns, over the whole sky or as much of it as is allowed.
    private static Found? Ask(Sky sky, Frame frame, double sizeDegrees, (float Least, float Most) scales, (Vector3 Middle, float Angle)? within, ILogger? logger, CancellationToken cancellationToken)
    {
        // A frame reaches as far from its middle as to its corner, and what is looked up may lie there.
        var reach = MathF.Atan(frame.ToTheCorner * frame.RadiansPerPixel * scales.Most) + (float)double.DegreesToRadians(2.0 * sizeDegrees);
        using var patches = new Patches(sky, sizeDegrees, within is { } part && part.Angle + reach < 1.2f ? (part.Middle, part.Angle + reach) : null);
        var (best, asked, gate) = (default(Candidate), 0L, new Lock());
        Parallel.For(0, patches.Bands, new ParallelOptions { CancellationToken = cancellationToken }, () => new Search(patches, frame, scales, within),
            (band, _, search) =>
            {
                search.Walk(band);
                return search;
            },
            search =>
            {
                // Once a thread and a level, by threads of the pool alone.
                lock (gate)
                {
                    asked += search.Asked;
                    best = search.Best.IsBetterThan(best) ? search.Best : best;
                }
            });
        // Out of so many places asked about, one has to stand out by as much as that, and by a good deal more.
        var needed = Math.Log(asked + 1) + 9.0;
        logger?.LogDebug("StarPatternFinder: {Patterns} patterns of the frame, those of the sky {Size:F2} deg long: {Asked} places asked about, the best has {Matched} of {Expected} stars (score {Score:F1}, {Needed:F1} needed)",
            frame.Count, sizeDegrees, asked, best.Matched, best.Expected, best.Score, needed);
        return best.Score > needed ? best.ToFound(frame) : null;
    }

    /// <summary>A place that a pattern of the sky and one of the frame gave: which directions of the sky are the frame's right, down and forward, and how many of the stars there are in it.</summary>
    private readonly record struct Candidate(double Score, int Matched, int Expected, Vector3 Right, Vector3 Down, Vector3 Forward, float Scale, bool Mirrored, int Patch)
    {
        // The patch only breaks a tie, so that the order in which the threads are done does not.
        public bool IsBetterThan(in Candidate other) => Score > other.Score || (Score == other.Score && Score > 0 && Patch < other.Patch);

        public Found ToFound(Frame frame)
        {
            var ra = Math.Atan2(Forward.Y, Forward.X) * (12.0 / Math.PI);
            return new Found(ra < 0 ? ra + 24.0 : ra, double.RadiansToDegrees(Math.Asin(Math.Clamp((double)Forward.Z, -1.0, 1.0))), double.RadiansToDegrees(Scale * (double)frame.RadiansPerPixel) * 3600.0, Mirrored,
                Matched, Expected, Score);
        }
    }

    /// <summary>The frame's side: its stars from its middle, the table of their patterns, and which star lies near a place.</summary>
    private sealed class Frame : IDisposable
    {
        private readonly Vector2[] _stars;
        private readonly int _width, _height;

        // The table: where each cell's patterns begin, and the patterns cell by cell.
        private readonly ScratchMemory<int> _first = ScratchMemory.Rent<int>((Steps * Steps * Steps * Steps) + 1);
        private readonly ScratchMemory<Pattern> _patterns;

        // The stars by squares of the frame.
        private readonly int _square, _across, _down;
        private readonly int[] _firstInSquare;
        private readonly int[] _inSquare;

        /// <summary>Two of the frame's stars as a ruler, and where two others lie along it (0 to 1) and beside it.</summary>
        /// <param name="Off">How far each of the numbers may be off.</param>
        public readonly record struct Pattern(Vector4 Numbers, float Ruler, float Off, byte From, byte To);

        /// <param name="stars">Its stars in pixels, the brightest first.</param>
        /// <param name="width">Its width in pixels.</param>
        /// <param name="height">Its height.</param>
        /// <param name="degreesPerPixel">The scale it is taken to have.</param>
        /// <param name="shortest">The shortest ruler, in pixels.</param>
        /// <param name="longest">The longest.</param>
        public Frame(Vector2[] stars, int width, int height, double degreesPerPixel, double shortest, double longest)
        {
            (_width, _height) = (width, height);
            RadiansPerPixel = (float)double.DegreesToRadians(degreesPerPixel);
            var middle = new Vector2(width, height) / 2f;
            _stars = Array.ConvertAll(stars, star => star - middle);

            _square = Math.Max(8, Math.Max(width, height) / 48);
            (_across, _down) = ((width / _square) + 1, (height / _square) + 1);
            (_firstInSquare, _inSquare) = (new int[(_across * _down) + 1], new int[_stars.Length]);
            foreach (var star in _stars)
            {
                _firstInSquare[SquareOf(star) + 1]++;
            }
            for (var i = 1; i < _firstInSquare.Length; i++)
            {
                _firstInSquare[i] += _firstInSquare[i - 1];
            }
            var next = _firstInSquare.AsSpan().ToArray();
            for (var i = 0; i < _stars.Length; i++)
            {
                _inSquare[next[SquareOf(_stars[i])]++] = i;
            }

            _patterns = PatternsOf(shortest, longest);
        }

        public void Dispose()
        {
            ((IDisposable)_first).Dispose();
            ((IDisposable)_patterns).Dispose();
        }

        /// <summary>The scale that it is taken to have.</summary>
        public float RadiansPerPixel { get; }

        /// <summary>How many patterns it has.</summary>
        public int Count { get; private set; }

        /// <summary>How many of its stars are asked whether they are some of the catalogue's, when so many of those should be in it. The catalogue has the brightest of the sky, so they are among the
        /// frame's brightest too, and the fewer are asked the less is there by chance.</summary>
        public int AskedFor(int expected) => Math.Min(_stars.Length, (3 * expected) + 12);

        /// <summary>How many of so many stars there are on a square pixel.</summary>
        public float DensityOf(int stars) => stars / ((float)_width * _height);

        /// <summary>From its middle to its corner, in pixels.</summary>
        public float ToTheCorner => 0.5f * MathF.Sqrt(((float)_width * _width) + ((float)_height * _height));

        /// <summary>The table: where the patterns of each cell begin, and the patterns cell by cell.</summary>
        public (ReadOnlyMemory<int> First, ReadOnlyMemory<Pattern> Patterns) Table => (_first.AsMemory(), _patterns.AsMemory());

        public Vector2 Star(int number) => _stars[number];

        public bool Holds(Vector2 place) => MathF.Abs(place.X) * 2f < _width && MathF.Abs(place.Y) * 2f < _height;

        /// <summary>Whether one of its <paramref name="brightest"/> stars lies within <paramref name="distance"/> pixels of a place, which is no more than a square.</summary>
        public bool HasStarAt(Vector2 place, float distance, int brightest)
        {
            var (x, y) = (place.X + (_width / 2f), place.Y + (_height / 2f));
            var (left, right) = (Math.Max(0, (int)((x - distance) / _square)), Math.Min(_across - 1, (int)((x + distance) / _square)));
            var (top, bottom) = (Math.Max(0, (int)((y - distance) / _square)), Math.Min(_down - 1, (int)((y + distance) / _square)));
            for (var row = top; row <= bottom; row++)
            {
                for (var i = _firstInSquare[(row * _across) + left]; i < _firstInSquare[(row * _across) + right + 1]; i++)
                {
                    if (_inSquare[i] < brightest && Vector2.DistanceSquared(_stars[_inSquare[i]], place) <= distance * distance)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>The most a star may be off to be looked for, by the size of a square.</summary>
        public float Farthest => _square;

        /// <summary>The direction of a place in the frame, right, down and forward, at so many times the scale it is taken to have.</summary>
        public Vector3 DirectionOf(Vector2 place, float scale) => Vector3.Normalize(new Vector3(place * (RadiansPerPixel * scale), 1f));

        private int SquareOf(Vector2 star)
            => (Math.Clamp((int)((star.Y + (_height / 2f)) / _square), 0, _down - 1) * _across) + Math.Clamp((int)((star.X + (_width / 2f)) / _square), 0, _across - 1);

        private ScratchMemory<Pattern> PatternsOf(double shortest, double longest)
        {
            var count = Math.Min(_stars.Length, PatternStars);
            var directions = new Vector3[count];
            for (var i = 0; i < count; i++)
            {
                directions[i] = DirectionOf(_stars[i], 1f);
            }
            var (patterns, cells) = (new System.Collections.Generic.List<Pattern>(), new System.Collections.Generic.List<int>());
            Span<Vector2> inside = stackalloc Vector2[count];
            for (var a = 0; a < count; a++)
            {
                for (var b = a + 1; b < count; b++)
                {
                    var pixels = Vector2.Distance(_stars[a], _stars[b]);
                    if (pixels < shortest || pixels > longest || Ruler.Between(directions[a], directions[b]) is not { Length: > 0 } ruler)
                    {
                        continue;
                    }
                    var off = Bend + (OffInPixels / pixels);
                    var n = 0;
                    for (var c = 0; c < count; c++)
                    {
                        if (c != a && c != b && ruler.TryPlace(directions[c], out var place))
                        {
                            inside[n++] = place;
                        }
                    }
                    for (var c = 0; c < n; c++)
                    {
                        for (var d = c + 1; d < n; d++)
                        {
                            var (numbers, turned) = InOrder(inside[c], inside[d]);
                            patterns.Add(new Pattern(numbers, ruler.Length, off, (byte)(turned ? b : a), (byte)(turned ? a : b)));
                            cells.Add(CellOf(numbers));
                        }
                    }
                }
            }
            Count = patterns.Count;
            var first = _first.AsSpan();
            first.Clear();
            foreach (var cell in cells)
            {
                first[cell + 1]++;
            }
            for (var i = 1; i < first.Length; i++)
            {
                first[i] += first[i - 1];
            }
            using var places = ScratchMemory.Rent<int>(first.Length);
            var next = places.AsSpan();
            first.CopyTo(next);
            var table = ScratchMemory.Rent<Pattern>(patterns.Count);
            var sorted = table.AsSpan();
            for (var i = 0; i < patterns.Count; i++)
            {
                sorted[next[cells[i]]++] = patterns[i];
            }
            return table;
        }

        private static int CellOf(Vector4 numbers) => (((((Step(numbers.X) * Steps) + Step(numbers.Y + 0.5f)) * Steps) + Step(numbers.Z)) * Steps) + Step(numbers.W + 0.5f);

        /// <summary>The cell of a number that runs from 0 to 1.</summary>
        public static int Step(float number) => Math.Clamp((int)(number * Steps), 0, Steps - 1);
    }

    /// <summary>
    /// The four numbers of a pattern in the one order they are kept in: the ruler is laid so that the two others lie nearer to its beginning together, and the one nearer to it comes first. Whether the ruler
    /// was turned round for that comes with them.
    /// </summary>
    private static (Vector4 Numbers, bool Turned) InOrder(Vector2 one, Vector2 other)
    {
        var turned = one.X + other.X > 1f;
        if (turned)
        {
            (one, other) = (new Vector2(1f - one.X, -one.Y), new Vector2(1f - other.X, -other.Y));
        }
        return (one.X <= other.X ? new Vector4(one, other.X, other.Y) : new Vector4(other, one.X, one.Y), turned);
    }

    /// <summary>Two directions as a ruler: the one midway between them, that from the first to the second, that beside them, and how far apart they are on the plane that touches the sphere midway.</summary>
    private readonly record struct Ruler(Vector3 Middle, Vector3 Along, Vector3 Beside, float Length)
    {
        public static Ruler Between(Vector3 from, Vector3 to)
        {
            var way = to - from;
            var chord = way.Length();
            if (!(chord > 0f) || chord > 1.2f)
            {
                return default;
            }
            var (middle, along) = (Vector3.Normalize(from + to), way / chord);
            return new Ruler(middle, along, Vector3.Cross(middle, along), chord / MathF.Sqrt(1f - (chord * chord / 4f)));
        }

        /// <summary>Where a direction lies, along the ruler (0 where it begins, 1 where it ends) and beside it, if it lies in the circle that the ruler is the diameter of.</summary>
        public bool TryPlace(Vector3 direction, out Vector2 place)
        {
            var forward = Vector3.Dot(direction, Middle) * Length;
            var (along, beside) = (Vector3.Dot(direction, Along) / forward, Vector3.Dot(direction, Beside) / forward);
            place = new Vector2(along + 0.5f, beside);
            return forward > 0f && (along * along) + (beside * beside) < 0.25f;
        }
    }

    /// <summary>The catalogue's stars, read once a search.</summary>
    private sealed class Sky : IDisposable
    {
        private const int Part = 8192;
        private readonly ScratchMemory<float> _ra, _dec, _magnitude;

        public Sky(ICelestialObjectDB db)
        {
            Count = db.Tycho2StarCount;
            (_ra, _dec, _magnitude) = (ScratchMemory.Rent<float>(Count), ScratchMemory.Rent<float>(Count), ScratchMemory.Rent<float>(Count));
            Parallel.For(0, (Count + Part - 1) / Part, part =>
            {
                var (first, stars) = (part * Part, ArrayPool<Tycho2StarLite>.Shared.Rent(Part));
                var there = db.CopyTycho2Stars(stars.AsSpan(0, Math.Min(Part, Count - first)), first);
                var ra = _ra.AsSpan()[first..];
                var dec = _dec.AsSpan()[first..];
                var magnitude = _magnitude.AsSpan()[first..];
                for (var i = 0; i < Math.Min(Part, Count - first); i++)
                {
                    // Of a star without a magnitude nobody knows how bright it is in a frame.
                    (ra[i], dec[i], magnitude[i]) = i < there ? (stars[i].RaHours, stars[i].DecDeg, stars[i].VMag) : (0f, 0f, float.NaN);
                }
                ArrayPool<Tycho2StarLite>.Shared.Return(stars);
            });
        }

        public int Count { get; }

        /// <summary>Right ascensions in hours, declinations in degrees, and magnitudes, which may be NaN.</summary>
        public (Memory<float> RaHours, Memory<float> DecDeg, Memory<float> Magnitude) Stars => (_ra.AsMemory(), _dec.AsMemory(), _magnitude.AsMemory());

        public void Dispose()
        {
            ((IDisposable)_ra).Dispose();
            ((IDisposable)_dec).Dispose();
            ((IDisposable)_magnitude).Dispose();
        }
    }

    /// <summary>The sky in patches of one size, in bands of declination, and the brightest stars of each: as many of a patch in the Milky Way as of one beside it.</summary>
    private sealed class Patches : IDisposable
    {
        /// <summary>So many stars of each patch are kept.</summary>
        public const int StarsOfEach = 6;

        private readonly double _height;
        private readonly (Vector3 Middle, float Cosine)? _part;
        private readonly int[] _firstOfBand;
        private readonly ScratchMemory<Vector3> _stars;
        private readonly ScratchMemory<float> _magnitudes;

        /// <param name="sky">The catalogue's stars.</param>
        /// <param name="sizeDegrees">How large a patch is.</param>
        /// <param name="part">The part of the sky that is wanted, a circle; null for all of it.</param>
        public Patches(Sky sky, double sizeDegrees, (Vector3 Middle, float Angle)? part)
        {
            Size = (float)double.DegreesToRadians(sizeDegrees);
            Bands = Math.Max(2, (int)Math.Ceiling(180.0 / sizeDegrees));
            _height = 180.0 / Bands;
            _firstOfBand = new int[Bands + 1];
            var (lowest, highest) = (0, Bands - 1);
            if (part is { } circle)
            {
                _part = (circle.Middle, MathF.Cos(circle.Angle));
                var (_, dec) = TurnAndDeclination(circle.Middle);
                (lowest, highest) = (BandAt(dec - double.RadiansToDegrees(circle.Angle)), BandAt(dec + double.RadiansToDegrees(circle.Angle)));
            }
            for (var band = 0; band < Bands; band++)
            {
                if (band < lowest || band > highest)
                {
                    _firstOfBand[band + 1] = _firstOfBand[band];
                    continue;
                }
                // By the band's wider edge, so that no patch is wider than the size.
                var nearestToTheEquator = Math.Max(0.0, Math.Min(Math.Abs((band * _height) - 90.0), Math.Abs(((band + 1) * _height) - 90.0)));
                _firstOfBand[band + 1] = _firstOfBand[band] + Math.Max(1, (int)Math.Ceiling(360.0 * Math.Cos(double.DegreesToRadians(nearestToTheEquator)) / sizeDegrees));
            }
            var count = _firstOfBand[Bands];
            (_stars, _magnitudes) = (ScratchMemory.Rent<Vector3>(count * StarsOfEach), ScratchMemory.Rent<float>(count * StarsOfEach));
            using var rented = ScratchMemory.Rent<int>(count * StarsOfEach);
            var stars = _stars.AsSpan();
            var kept = _magnitudes.AsSpan();
            var numbers = rented.AsSpan();
            // A place no star took stays infinitely faint, and nothing else is ever read of it.
            kept.Fill(float.PositiveInfinity);

            var (raHours, decDeg, magnitude) = sky.Stars;
            var ras = raHours.Span;
            var decs = decDeg.Span;
            var magnitudes = magnitude.Span;
            for (var i = 0; i < magnitudes.Length; i++)
            {
                var bright = magnitudes[i];
                if (float.IsNaN(bright))
                {
                    continue;
                }
                var patch = PatchAt(ras[i] / 24.0, decs[i]);
                if (patch < 0)
                {
                    continue;
                }
                var first = patch * StarsOfEach;
                var place = first + StarsOfEach - 1;
                if (bright >= kept[place])
                {
                    continue;
                }
                for (; place > first && bright < kept[place - 1]; place--)
                {
                    (kept[place], numbers[place]) = (kept[place - 1], numbers[place - 1]);
                }
                (kept[place], numbers[place]) = (bright, i);
            }
            for (var place = 0; place < stars.Length; place++)
            {
                if (float.IsFinite(kept[place]))
                {
                    var ((sinDec, cosDec), (sinRa, cosRa)) = (Math.SinCos(double.DegreesToRadians(decs[numbers[place]])), Math.SinCos(ras[numbers[place]] * (Math.PI / 12.0)));
                    stars[place] = new Vector3((float)(cosDec * cosRa), (float)(cosDec * sinRa), (float)sinDec);
                }
            }
        }

        /// <summary>The size of a patch, in radians.</summary>
        public float Size { get; }

        public int Bands { get; }

        public (int First, int End) OfBand(int band) => (_firstOfBand[band], _firstOfBand[band + 1]);

        /// <summary>The middle of a patch.</summary>
        public Vector3 MiddleOf(int band, int patch)
        {
            var ((sinDec, cosDec), (sinRa, cosRa)) = (Math.SinCos(double.DegreesToRadians(((band + 0.5) * _height) - 90.0)),
                Math.SinCos((patch - _firstOfBand[band] + 0.5) / (_firstOfBand[band + 1] - _firstOfBand[band]) * (2.0 * Math.PI)));
            return new Vector3((float)(cosDec * cosRa), (float)(cosDec * sinRa), (float)sinDec);
        }

        /// <summary>Whether a patch's middle lies in the part of the sky that is wanted.</summary>
        public bool Covers(Vector3 middle) => _part is not { } part || Vector3.Dot(middle, part.Middle) >= part.Cosine;

        /// <summary>The patch that a direction lies in, or -1 where there is none, outside the part that is wanted.</summary>
        public int PatchAt(Vector3 direction)
        {
            var (turn, dec) = TurnAndDeclination(direction);
            return PatchAt(turn, dec);
        }

        private static (double Turn, double DecDeg) TurnAndDeclination(Vector3 direction)
        {
            var turn = Math.Atan2(direction.Y, direction.X) / (2.0 * Math.PI);
            return (turn < 0 ? turn + 1.0 : turn, double.RadiansToDegrees(Math.Asin(Math.Clamp((double)direction.Z, -1.0, 1.0))));
        }

        // Right ascension as a part of the whole turn.
        private int PatchAt(double turn, double decDeg)
        {
            var band = BandAt(decDeg);
            var inBand = _firstOfBand[band + 1] - _firstOfBand[band];
            return inBand == 0 ? -1 : _firstOfBand[band] + Math.Clamp((int)(turn * inBand), 0, inBand - 1);
        }

        private int BandAt(double decDeg) => Math.Clamp((int)((decDeg + 90.0) / _height), 0, Bands - 1);

        /// <summary>The kept stars of a run of patches, and their magnitudes: infinite where a patch has fewer.</summary>
        public (ReadOnlyMemory<Vector3> Stars, ReadOnlyMemory<float> Magnitudes) Kept => (_stars.AsMemory(), _magnitudes.AsMemory());

        public void Dispose()
        {
            ((IDisposable)_stars).Dispose();
            ((IDisposable)_magnitudes).Dispose();
        }

        /// <summary>The patches that a circle about a direction may reach, as runs of their numbers. Returns how many runs there are; <paramref name="runs"/> has room for two of each band.</summary>
        public int Around(Vector3 middle, float angle, Span<(int First, int End)> runs)
        {
            var (turn, dec) = TurnAndDeclination(middle);
            var degrees = double.RadiansToDegrees(angle);
            var (from, to) = (BandAt(dec - degrees), BandAt(dec + degrees));
            // How far the circle reaches to either side; all round where a pole lies in it.
            var aside = Math.Abs(dec) + degrees >= 89.9 ? 0.5 : Math.Asin(Math.Min(1.0, Math.Sin(angle) / Math.Cos(double.DegreesToRadians(dec)))) / (2.0 * Math.PI);
            var count = 0;
            for (var band = from; band <= to && count + 2 <= runs.Length; band++)
            {
                var (first, inBand) = (_firstOfBand[band], _firstOfBand[band + 1] - _firstOfBand[band]);
                if (inBand == 0)
                {
                    continue;
                }
                var (left, right) = ((int)Math.Floor((turn - aside) * inBand), (int)Math.Floor((turn + aside) * inBand));
                if (right - left + 1 >= inBand)
                {
                    runs[count++] = (first, first + inBand);
                }
                else if (left < 0)
                {
                    runs[count++] = (first, first + right + 1);
                    runs[count++] = (first + left + inBand, first + inBand);
                }
                else if (right >= inBand)
                {
                    runs[count++] = (first, first + right - inBand + 1);
                    runs[count++] = (first + left, first + inBand);
                }
                else
                {
                    runs[count++] = (first + left, first + right + 1);
                }
            }
            return count;
        }
    }

    /// <summary>One thread's walk over the patches of the sky.</summary>
    private sealed class Search(Patches patches, Frame frame, (float Least, float Most) scales, (Vector3 Middle, float Angle)? within)
    {
        private readonly Vector3[] _bright = new Vector3[BrightestAboutAPatch];
        private readonly float[] _magnitudes = new float[BrightestAboutAPatch];
        private readonly Vector2[] _inside = new Vector2[BrightestAboutAPatch];
        private readonly (int, int)[] _runs = new (int, int)[2 * (patches.Bands + 1)];
        private readonly System.Collections.Generic.List<Vector2> _places = [];
        private readonly float _shortest = 2f * MathF.Tan(patches.Size / 2f), _longest = 2f * MathF.Tan(LongestRuler * patches.Size / 2f);

        /// <summary>The best place so far.</summary>
        public Candidate Best { get; private set; }

        /// <summary>How many places were asked about.</summary>
        public long Asked { get; private set; }

        public void Walk(int band)
        {
            var (first, end) = patches.OfBand(band);
            for (var patch = first; patch < end; patch++)
            {
                var middle = patches.MiddleOf(band, patch);
                var count = patches.Covers(middle) ? Brightest(middle) : 0;
                for (var a = 0; a < count; a++)
                {
                    for (var b = a + 1; b < count; b++)
                    {
                        // Each ruler once, by the patch that its middle lies in.
                        if (Ruler.Between(_bright[a], _bright[b]) is { } ruler && ruler.Length >= _shortest && ruler.Length <= _longest && patches.PatchAt(ruler.Middle) == patch)
                        {
                            Patterns(ruler, a, b, count, patch);
                        }
                    }
                }
            }
        }

        // The brightest stars about a patch, as far off as a ruler whose middle lies in it can reach.
        private int Brightest(Vector3 middle)
        {
            var reach = patches.Size * (0.72f + (LongestRuler / 2f));
            var (nearest, count) = (MathF.Cos(reach), 0);
            var stars = patches.Kept.Stars.Span;
            var magnitudes = patches.Kept.Magnitudes.Span;
            foreach (var (first, end) in _runs.AsSpan(0, patches.Around(middle, reach, _runs)))
            {
                for (var i = first * Patches.StarsOfEach; i < end * Patches.StarsOfEach; i++)
                {
                    var magnitude = magnitudes[i];
                    if (!float.IsFinite(magnitude) || (count == _bright.Length && magnitude >= _magnitudes[count - 1]) || Vector3.Dot(stars[i], middle) < nearest)
                    {
                        continue;
                    }
                    var place = count < _bright.Length ? count++ : count - 1;
                    for (; place > 0 && magnitude < _magnitudes[place - 1]; place--)
                    {
                        (_magnitudes[place], _bright[place]) = (_magnitudes[place - 1], _bright[place - 1]);
                    }
                    (_magnitudes[place], _bright[place]) = (magnitude, stars[i]);
                }
            }
            return count;
        }

        // Every two stars in the ruler's circle, looked up as they are and the other way round.
        private void Patterns(in Ruler ruler, int from, int to, int count, int patch)
        {
            var n = 0;
            for (var c = 0; c < count; c++)
            {
                if (c != from && c != to && ruler.TryPlace(_bright[c], out var place))
                {
                    _inside[n++] = place;
                }
            }
            for (var c = 0; c < n; c++)
            {
                for (var d = c + 1; d < n; d++)
                {
                    var (numbers, turned) = InOrder(_inside[c], _inside[d]);
                    LookUp(ruler, numbers, turned, mirrored: false, patch);
                    LookUp(ruler, numbers * new Vector4(1f, -1f, 1f, -1f), turned, mirrored: true, patch);
                }
            }
        }

        private void LookUp(in Ruler ruler, Vector4 numbers, bool turned, bool mirrored, int patch)
        {
            // As far as the shortest of the frame's rulers may be off.
            const float Widest = 0.012f;
            var (low, high) = (numbers - new Vector4(Widest), numbers + new Vector4(Widest));
            var first = frame.Table.First.Span;
            var patterns = frame.Table.Patterns.Span;
            for (var x = Frame.Step(low.X); x <= Frame.Step(high.X); x++)
            {
                for (var y = Frame.Step(low.Y + 0.5f); y <= Frame.Step(high.Y + 0.5f); y++)
                {
                    for (var z = Frame.Step(low.Z); z <= Frame.Step(high.Z); z++)
                    {
                        for (var w = Frame.Step(low.W + 0.5f); w <= Frame.Step(high.W + 0.5f); w++)
                        {
                            var cell = (((((x * Steps) + y) * Steps) + z) * Steps) + w;
                            foreach (ref readonly var pattern in patterns[first[cell]..first[cell + 1]])
                            {
                                var off = Vector4.Abs(pattern.Numbers - numbers);
                                if (Vector4.LessThanOrEqualAll(off, new Vector4(pattern.Off)))
                                {
                                    AskAbout(ruler, pattern, turned, mirrored, patch);
                                }
                            }
                        }
                    }
                }
            }
        }

        // The frame laid on the sky by the two rulers: are the other stars that should be in it there?
        private void AskAbout(in Ruler ruler, in Frame.Pattern pattern, bool turned, bool mirrored, int patch)
        {
            var scale = ruler.Length / pattern.Ruler;
            if (scale < scales.Least || scale > scales.Most)
            {
                return;
            }
            Asked++;

            // At the scale that this would be, the frame's ruler anew: on a wide frame its middle is another then.
            var own = Ruler.Between(frame.DirectionOf(frame.Star(pattern.From), scale), frame.DirectionOf(frame.Star(pattern.To), scale));
            var (along, beside) = turned ? (-ruler.Along, -ruler.Beside) : (ruler.Along, ruler.Beside);
            beside = mirrored ? -beside : beside;
            // The frame's right, down and forward as directions of the sky.
            var right = (own.Middle.X * ruler.Middle) + (own.Along.X * along) + (own.Beside.X * beside);
            var down = (own.Middle.Y * ruler.Middle) + (own.Along.Y * along) + (own.Beside.Y * beside);
            var forward = (own.Middle.Z * ruler.Middle) + (own.Along.Z * along) + (own.Beside.Z * beside);
            if (within is { } allowed && Vector3.Dot(forward, allowed.Middle) < MathF.Cos(MathF.Min(MathF.PI, allowed.Angle)))
            {
                return;
            }

            var perPixel = frame.RadiansPerPixel * scale;
            var about = (frame.Star(pattern.From) + frame.Star(pattern.To)) / 2f;
            _places.Clear();
            var stars = patches.Kept.Stars.Span;
            var magnitudes = patches.Kept.Magnitudes.Span;
            foreach (var (first, end) in _runs.AsSpan(0, patches.Around(forward, MathF.Atan(frame.ToTheCorner * perPixel), _runs)))
            {
                for (var i = first * Patches.StarsOfEach; i < end * Patches.StarsOfEach; i++)
                {
                    if (float.IsFinite(magnitudes[i]) && Vector3.Dot(stars[i], forward) is var ahead and > 0f)
                    {
                        var place = new Vector2(Vector3.Dot(stars[i], right), Vector3.Dot(stars[i], down)) / (ahead * perPixel);
                        if (frame.Holds(place))
                        {
                            _places.Add(place);
                        }
                    }
                }
            }
            var asked = frame.AskedFor(_places.Count);
            var (matched, expected, byChance, density) = (0, 0, 0.0, frame.DensityOf(asked));
            foreach (var place in _places)
            {
                // The farther from the ruler, the more its own two stars' places turn and stretch.
                var distance = MathF.Min(frame.Farthest, 2.5f + (0.006f * Vector2.Distance(place, about)));
                expected++;
                byChance += Math.Min(1.0, MathF.PI * distance * distance * density);
                matched += frame.HasStarAt(place, distance, asked) ? 1 : 0;
                // The pattern's own four are there by themselves.
                if (expected >= 18 && matched <= 5)
                {
                    return;
                }
            }
            var others = matched - 4;
            if (others <= byChance)
            {
                return;
            }
            var candidate = new Candidate((others * Math.Log(others / byChance)) - (others - byChance), others, expected - 4, right, down, forward, scale, mirrored, patch);
            Best = candidate.IsBetterThan(Best) ? candidate : Best;
        }
    }
}
