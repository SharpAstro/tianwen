using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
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
    /// <param name="East">Which way east lies in the frame, as a step of one pixel to the right and down.</param>
    /// <param name="North">And north.</param>
    /// <param name="Matched">How many of the catalogue's stars that should be in the frame are there, besides the pattern's own four.</param>
    /// <param name="Expected">How many should be.</param>
    /// <param name="Score">How unlikely that many are by chance: the natural logarithm of one in so many.</param>
    internal readonly record struct Found(double RaHours, double DecDeg, double ScaleArcsec, Vector2 East, Vector2 North, int Matched, int Expected, double Score)
    {
        /// <summary>Whether the frame shows the sky the wrong way round, its first row taken for the top one.</summary>
        public bool Mirrored => (East.Y * North.X) - (East.X * North.Y) > 0f;
    }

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

    /// <summary>The smallest patches that a part of the sky is cut into, in degrees.</summary>
    private const double SmallestInAPart = 0.03;

    /// <summary>The most patches that are kept of a part of the sky, some 240 MB of their stars: a circle of 25 degrees at the smallest, where the whole sky at its smallest has a million.</summary>
    private const int MostPatchesOfAPart = 2_500_000;

    /// <summary>A scale that a frame states is taken to be wrong by no more than these.</summary>
    private const float StatedLeast = 0.85f, StatedMost = 1.18f;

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
            var (toTheCorner, radiansPerPixel) = (ToTheCorner(width, height), (float)double.DegreesToRadians(stated));
            foreach (var part in (ReadOnlySpan<double>)[0.35, 0.5, 0.24, 0.7])
            {
                var size = part * stated * shortSide;
                if (!IsCutAt(size, PartFor(within, toTheCorner, radiansPerPixel, StatedMost, size)))
                {
                    continue;
                }
                using var asStated = new Frame(stars, width, height, stated, part * 0.8 * shortSide, part * LongestRuler * 1.25 * shortSide);
                if (Ask(sky, asStated, size, (StatedLeast, StatedMost), within, logger, cancellationToken) is { } answer)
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
        var started = Stopwatch.GetTimestamp();
        using var patches = new Patches(sky, sizeDegrees, PartFor(within, frame.ToTheCorner, frame.RadiansPerPixel, scales.Most, sizeDegrees));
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
        logger?.LogDebug("StarPatternFinder: {Patterns} patterns of the frame, those of the sky {Size:F2} deg long: {Asked} places asked about, the best has {Matched} of {Expected} stars (score {Score:F1}, {Needed:F1} needed), in {Ms:F0} ms",
            frame.Count, sizeDegrees, asked, best.Matched, best.Expected, best.Score, needed, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return best.Score > needed ? new Search(patches, frame, scales, within).Refined(best).ToFound(frame) : null;
    }

    private static float ToTheCorner(int width, int height) => 0.5f * MathF.Sqrt(((float)width * width) + ((float)height * height));

    // The circle of the sky that patterns of a size are looked for in; null where that is as good as all of it.
    private static (Vector3 Middle, float Angle)? PartFor((Vector3 Middle, float Angle)? within, float toTheCorner, float radiansPerPixel, float most, double sizeDegrees)
    {
        // A frame reaches as far from its middle as to its corner, and what is looked up may lie there.
        var reach = MathF.Atan(toTheCorner * radiansPerPixel * most) + (float)double.DegreesToRadians(2.0 * sizeDegrees);
        return within is { } part && part.Angle + reach < 1.2f ? (part.Middle, part.Angle + reach) : null;
    }

    /// <summary>Whether the sky, or a circle of it (a direction and an angle in radians), is cut into patches as small as this: what is kept of them has to stay small.</summary>
    internal static bool IsCutAt(double sizeDegrees, (Vector3 Middle, float Angle)? part)
        => part is null ? sizeDegrees >= SmallestOnTheWholeSky : sizeDegrees >= SmallestInAPart && PatchesKept(sizeDegrees, part) <= MostPatchesOfAPart;

    /// <summary>How many patches of the sky, or of a circle of it, are kept.</summary>
    internal static long PatchesKept(double sizeDegrees, (Vector3 Middle, float Angle)? part) => Layout.Of(sizeDegrees, part).Count;

    /// <summary>Which patches of the sky are kept: every band's run of them, from the column it begins at, of as many as go once round.</summary>
    private readonly record struct Layout(int[] FirstOfBand, int[] Round, int[] Left, double Height, int Lowest, int Highest, long Count)
    {
        public static Layout Of(double sizeDegrees, (Vector3 Middle, float Angle)? part)
        {
            var bands = Math.Max(2, (int)Math.Ceiling(180.0 / sizeDegrees));
            var height = 180.0 / bands;
            var (firstOfBand, round, left) = (new int[bands + 1], new int[bands], new int[bands]);
            var (lowest, highest, turn, aside) = (0, bands - 1, 0.0, 0.5);
            if (part is { } circle)
            {
                (turn, var dec) = Patches.TurnAndDeclination(circle.Middle);
                var degrees = double.RadiansToDegrees(circle.Angle);
                (lowest, highest) = (Patches.BandAt(dec - degrees, height, bands), Patches.BandAt(dec + degrees, height, bands));
                // Farther to either side than the circle, by what a patch in it looks about itself for stars.
                aside = Patches.Aside(dec, degrees + (2.5 * sizeDegrees));
            }
            var count = 0L;
            for (var band = 0; band < bands; band++)
            {
                (round[band], var kept) = (1, 0);
                if (band >= lowest && band <= highest)
                {
                    // By the band's wider edge, so that no patch is wider than the size.
                    var nearestToTheEquator = Math.Max(0.0, Math.Min(Math.Abs((band * height) - 90.0), Math.Abs(((band + 1) * height) - 90.0)));
                    kept = round[band] = Math.Max(1, (int)Math.Ceiling(360.0 * Math.Cos(double.DegreesToRadians(nearestToTheEquator)) / sizeDegrees));
                    var (from, to) = ((int)Math.Floor((turn - aside) * round[band]), (int)Math.Floor((turn + aside) * round[band]));
                    if (aside < 0.5 && to - from + 1 < round[band])
                    {
                        (left[band], kept) = ((from + round[band]) % round[band], to - from + 1);
                    }
                }
                count += kept;
                // A count past what an array takes is only ever counted, never rented.
                firstOfBand[band + 1] = (int)Math.Min(count, int.MaxValue);
            }
            return new Layout(firstOfBand, round, left, height, lowest, highest, count);
        }
    }

    /// <summary>A place that a pattern of the sky and one of the frame gave: which directions of the sky are the frame's right, down and forward, and how many of the stars there are in it.</summary>
    private readonly record struct Candidate(double Score, int Matched, int Expected, Vector3 Right, Vector3 Down, Vector3 Forward, float Scale, int Patch)
    {
        // The patch only breaks a tie, so that the order in which the threads are done does not.
        public bool IsBetterThan(in Candidate other) => Score > other.Score || (Score == other.Score && Score > 0 && Patch < other.Patch);

        public Found ToFound(Frame frame)
        {
            var (ra, dec) = (Math.Atan2(Forward.Y, Forward.X), Math.Asin(Math.Clamp((double)Forward.Z, -1.0, 1.0)));
            var ((sinRa, cosRa), (sinDec, cosDec)) = (Math.SinCos(ra), Math.SinCos(dec));
            var east = new Vector3((float)-sinRa, (float)cosRa, 0f);
            var north = new Vector3((float)(-sinDec * cosRa), (float)(-sinDec * sinRa), (float)cosDec);
            var hours = ra * (12.0 / Math.PI);
            return new Found(hours < 0 ? hours + 24.0 : hours, double.RadiansToDegrees(dec), double.RadiansToDegrees(Scale * (double)frame.RadiansPerPixel) * 3600.0,
                new Vector2(Vector3.Dot(east, Right), Vector3.Dot(east, Down)), new Vector2(Vector3.Dot(north, Right), Vector3.Dot(north, Down)), Matched, Expected, Score);
        }
    }

    /// <summary>The frame's side: its stars from its middle, the table of their patterns, and which star lies near a place.</summary>
    private sealed class Frame : IDisposable
    {
        private readonly Vector2[] _stars;
        private readonly int _width, _height;

        // The table: where each cell's entries begin, the entries cell by cell, which are numbers of patterns, and the patterns.
        private readonly ScratchMemory<int> _first = ScratchMemory.Rent<int>((Steps * Steps * Steps * Steps) + 1);
        private readonly ScratchMemory<int> _entries;
        private readonly Pattern[] _patterns;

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
            _entries = Entered();
        }

        public void Dispose()
        {
            ((IDisposable)_first).Dispose();
            ((IDisposable)_entries).Dispose();
        }

        /// <summary>The scale that it is taken to have.</summary>
        public float RadiansPerPixel { get; }

        /// <summary>How many patterns it has.</summary>
        public int Count => _patterns.Length;

        /// <summary>How many of its stars are asked whether they are some of the catalogue's, when so many of those should be in it. The catalogue has the brightest of the sky, so they are among the
        /// frame's brightest too, and the fewer are asked the less is there by chance.</summary>
        public int AskedFor(int expected) => Math.Min(_stars.Length, (3 * expected) + 12);

        /// <summary>How many of so many stars there are on a square pixel.</summary>
        public float DensityOf(int stars) => stars / ((float)_width * _height);

        /// <summary>From its middle to its corner, in pixels.</summary>
        public float ToTheCorner => StarPatternFinder.ToTheCorner(_width, _height);

        /// <summary>The patterns by their cells, for as long as one walk lasts.</summary>
        public readonly ref struct Table(ReadOnlySpan<int> first, ReadOnlySpan<int> entries, ReadOnlySpan<Pattern> patterns)
        {
            private readonly ReadOnlySpan<int> _first = first;
            private readonly ReadOnlySpan<int> _entries = entries;
            private readonly ReadOnlySpan<Pattern> _patterns = patterns;

            /// <summary>The numbers of the patterns that may be the like of one with these numbers.</summary>
            public ReadOnlySpan<int> Near(Vector4 numbers)
            {
                var cell = CellOf(Step(numbers.X), Step(numbers.Y + 0.5f), Step(numbers.Z), Step(numbers.W + 0.5f));
                var first = _first[cell];
                return _entries[first.._first[cell + 1]];
            }

            public ref readonly Pattern this[int number] => ref _patterns[number];
        }

        public Table Patterns => new(_first.AsSpan(), _entries.AsSpan(), _patterns);

        public Vector2 Star(int number) => _stars[number];

        public bool Holds(Vector2 place) => MathF.Abs(place.X) * 2f < _width && MathF.Abs(place.Y) * 2f < _height;

        /// <summary>The nearest of its <paramref name="brightest"/> stars to a place, if one lies within <paramref name="distance"/> pixels of it, which is no more than a square.</summary>
        public bool HasStarAt(Vector2 place, float distance, int brightest, out Vector2 nearest)
        {
            var (x, y) = (place.X + (_width / 2f), place.Y + (_height / 2f));
            var (left, right) = (Math.Max(0, (int)((x - distance) / _square)), Math.Min(_across - 1, (int)((x + distance) / _square)));
            var (top, bottom) = (Math.Max(0, (int)((y - distance) / _square)), Math.Min(_down - 1, (int)((y + distance) / _square)));
            var (closest, found) = (distance * distance, false);
            nearest = default;
            for (var row = top; row <= bottom; row++)
            {
                for (var i = _firstInSquare[(row * _across) + left]; i < _firstInSquare[(row * _across) + right + 1]; i++)
                {
                    if (_inSquare[i] < brightest && Vector2.DistanceSquared(_stars[_inSquare[i]], place) is var off && off <= closest)
                    {
                        (closest, nearest, found) = (off, _stars[_inSquare[i]], true);
                    }
                }
            }
            return found;
        }

        /// <summary>The most a star may be off to be looked for, by the size of a square.</summary>
        public float Farthest => _square;

        /// <summary>The direction of a place in the frame, right, down and forward, at so many times the scale it is taken to have.</summary>
        public Vector3 DirectionOf(Vector2 place, float scale) => Vector3.Normalize(new Vector3(place * (RadiansPerPixel * scale), 1f));

        private int SquareOf(Vector2 star)
            => (Math.Clamp((int)((star.Y + (_height / 2f)) / _square), 0, _down - 1) * _across) + Math.Clamp((int)((star.X + (_width / 2f)) / _square), 0, _across - 1);

        private Pattern[] PatternsOf(double shortest, double longest)
        {
            var count = Math.Min(_stars.Length, PatternStars);
            var directions = new Vector3[count];
            for (var i = 0; i < count; i++)
            {
                directions[i] = DirectionOf(_stars[i], 1f);
            }
            var patterns = new List<Pattern>();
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
                        }
                    }
                }
            }
            return [.. patterns];
        }

        // Every pattern is entered in each cell that one of the sky's may fall into that is its like: two or three of them. So what is looked up is looked for in one cell, and that is done many million times.
        private ScratchMemory<int> Entered()
        {
            var first = _first.AsSpan();
            first.Clear();
            foreach (ref readonly var pattern in _patterns.AsSpan())
            {
                foreach (var cell in new CellsOf(pattern))
                {
                    first[cell + 1]++;
                }
            }
            for (var i = 1; i < first.Length; i++)
            {
                first[i] += first[i - 1];
            }
            using var places = ScratchMemory.Rent<int>(first.Length);
            var next = places.AsSpan();
            first.CopyTo(next);
            var entered = ScratchMemory.Rent<int>(first[^1]);
            var entries = entered.AsSpan();
            for (var i = 0; i < _patterns.Length; i++)
            {
                foreach (var cell in new CellsOf(_patterns[i]))
                {
                    entries[next[cell]++] = i;
                }
            }
            return entered;
        }

        /// <summary>The cells that a pattern's like may fall into.</summary>
        private ref struct CellsOf(in Pattern pattern)
        {
            private readonly (int X, int Y, int Z, int W) _low = (Step(pattern.Numbers.X - pattern.Off), Step(pattern.Numbers.Y + 0.5f - pattern.Off), Step(pattern.Numbers.Z - pattern.Off),
                Step(pattern.Numbers.W + 0.5f - pattern.Off));

            private readonly (int X, int Y, int Z, int W) _high = (Step(pattern.Numbers.X + pattern.Off), Step(pattern.Numbers.Y + 0.5f + pattern.Off), Step(pattern.Numbers.Z + pattern.Off),
                Step(pattern.Numbers.W + 0.5f + pattern.Off));

            private (int X, int Y, int Z, int W) _at;
            private bool _begun;

            public readonly CellsOf GetEnumerator() => this;

            public readonly int Current => CellOf(_at.X, _at.Y, _at.Z, _at.W);

            public bool MoveNext()
            {
                if (!_begun)
                {
                    (_begun, _at) = (true, _low);
                    return true;
                }
                if (_at.W < _high.W)
                {
                    _at.W++;
                    return true;
                }
                _at.W = _low.W;
                if (_at.Z < _high.Z)
                {
                    _at.Z++;
                    return true;
                }
                _at.Z = _low.Z;
                if (_at.Y < _high.Y)
                {
                    _at.Y++;
                    return true;
                }
                _at.Y = _low.Y;
                return ++_at.X <= _high.X;
            }
        }

        private static int CellOf(int x, int y, int z, int w) => (((((x * Steps) + y) * Steps) + z) * Steps) + w;

        /// <summary>The cell of a number that runs from 0 to 1.</summary>
        private static int Step(float number) => Math.Clamp((int)(number * Steps), 0, Steps - 1);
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
            var middle = Vector3.Normalize(from + to);
            // The two directions are as long as each other to seven digits only, and on a short way that tilts it: by 4 arc seconds on one of a tenth of a degree, which is many pixels of a long telescope.
            var along = Vector3.Normalize(way - (Vector3.Dot(way, middle) * middle));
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

    /// <summary>The catalogue's stars, read once a search and sorted into narrow strips of declination, so that every band of patches finds its own.</summary>
    private sealed class Sky : IDisposable
    {
        private const int Strips = 720, PartsOfTheCatalogue = 32;
        private readonly ScratchMemory<float> _turn, _dec, _magnitude;
        private readonly int[] _firstOfStrip = new int[Strips + 1];

        public Sky(ICelestialObjectDB db)
        {
            var count = db.Tycho2StarCount;
            var part = (count + PartsOfTheCatalogue - 1) / PartsOfTheCatalogue;
            (_turn, _dec, _magnitude) = (ScratchMemory.Rent<float>(count), ScratchMemory.Rent<float>(count), ScratchMemory.Rent<float>(count));
            var read = new ScratchMemory<Tycho2StarLite>?[PartsOfTheCatalogue];
            var places = new int[PartsOfTheCatalogue, Strips];
            try
            {
                Parallel.For(0, PartsOfTheCatalogue, number =>
                {
                    var stars = ScratchMemory.Rent<Tycho2StarLite>(Math.Clamp(count - (number * part), 0, part));
                    read[number] = stars;
                    var span = stars.AsSpan();
                    span[db.CopyTycho2Stars(span, number * part)..].Fill(new Tycho2StarLite(0f, 0f, float.NaN, 0f, 0, 0));
                    foreach (ref readonly var star in span)
                    {
                        places[number, StripAt(star.DecDeg)]++;
                    }
                });
                // Where each part's stars of each strip go.
                var next = 0;
                for (var strip = 0; strip < Strips; strip++)
                {
                    _firstOfStrip[strip] = next;
                    for (var number = 0; number < PartsOfTheCatalogue; number++)
                    {
                        (places[number, strip], next) = (next, next + places[number, strip]);
                    }
                }
                _firstOfStrip[Strips] = next;
                Parallel.For(0, PartsOfTheCatalogue, number =>
                {
                    var turn = _turn.AsSpan();
                    var dec = _dec.AsSpan();
                    var magnitude = _magnitude.AsSpan();
                    foreach (ref readonly var star in read[number] is { } stars ? stars.AsSpan() : [])
                    {
                        var place = places[number, StripAt(star.DecDeg)]++;
                        (turn[place], dec[place], magnitude[place]) = (star.RaHours / 24f, star.DecDeg, star.VMag);
                    }
                });
            }
            finally
            {
                foreach (IDisposable? stars in read)
                {
                    stars?.Dispose();
                }
            }
        }

        /// <summary>Right ascensions as parts of the whole turn, declinations in degrees, and magnitudes, which are NaN where nobody knows how bright a star is.</summary>
        public (Memory<float> Turn, Memory<float> DecDeg, Memory<float> Magnitude) Stars => (_turn.AsMemory(), _dec.AsMemory(), _magnitude.AsMemory());

        /// <summary>The stars from one declination to another, with some on either side.</summary>
        public Range Between(double lowest, double highest) => _firstOfStrip[StripAt(lowest)].._firstOfStrip[StripAt(highest) + 1];

        private static int StripAt(double decDeg) => Math.Clamp((int)((decDeg + 90.0) * (Strips / 180.0)), 0, Strips - 1);

        public void Dispose()
        {
            ((IDisposable)_turn).Dispose();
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
        private readonly int[] _firstOfBand, _round, _left;
        private readonly ScratchMemory<Vector3> _stars;
        private readonly ScratchMemory<float> _magnitudes;

        /// <param name="sky">The catalogue's stars.</param>
        /// <param name="sizeDegrees">How large a patch is.</param>
        /// <param name="part">The part of the sky that is wanted, a circle; null for all of it.</param>
        public Patches(Sky sky, double sizeDegrees, (Vector3 Middle, float Angle)? part)
        {
            Size = (float)double.DegreesToRadians(sizeDegrees);
            var layout = Layout.Of(sizeDegrees, part);
            (_firstOfBand, _round, _left, _height) = (layout.FirstOfBand, layout.Round, layout.Left, layout.Height);
            Bands = _round.Length;
            if (part is { } circle)
            {
                _part = (circle.Middle, MathF.Cos(circle.Angle));
            }
            var count = _firstOfBand[Bands];
            (_stars, _magnitudes) = (ScratchMemory.Rent<Vector3>(count * StarsOfEach), ScratchMemory.Rent<float>(count * StarsOfEach));
            Parallel.For(layout.Lowest, layout.Highest + 1, band => Keep(sky, band));
        }

        // The brightest stars of a band's patches.
        private void Keep(Sky sky, int band)
        {
            var (firstPatch, inBand) = (_firstOfBand[band], _firstOfBand[band + 1] - _firstOfBand[band]);
            var kept = _magnitudes.AsSpan().Slice(firstPatch * StarsOfEach, inBand * StarsOfEach);
            var stars = _stars.AsSpan().Slice(firstPatch * StarsOfEach, inBand * StarsOfEach);
            using var rented = ScratchMemory.Rent<int>(kept.Length);
            var numbers = rented.AsSpan();
            // A place no star took stays infinitely faint, and nothing else is ever read of it.
            kept.Fill(float.PositiveInfinity);

            var inStrips = sky.Between((band * _height) - 90.0, ((band + 1) * _height) - 90.0);
            var turns = sky.Stars.Turn.Span[inStrips];
            var decs = sky.Stars.DecDeg.Span[inStrips];
            var magnitudes = sky.Stars.Magnitude.Span[inStrips];
            for (var i = 0; i < magnitudes.Length; i++)
            {
                var bright = magnitudes[i];
                if (float.IsNaN(bright) || BandAt(decs[i]) != band)
                {
                    continue;
                }
                var round = _round[band];
                var number = Math.Min((int)(turns[i] * round), round - 1) - _left[band];
                number += number < 0 ? round : 0;
                if (number >= inBand)
                {
                    continue;
                }
                var first = number * StarsOfEach;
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
                    stars[place] = DirectionOf(turns[numbers[place]], decs[numbers[place]]);
                }
            }
        }

        public static Vector3 DirectionOf(double turn, double decDeg)
        {
            var ((sinDec, cosDec), (sinRa, cosRa)) = (Math.SinCos(double.DegreesToRadians(decDeg)), Math.SinCos(turn * (2.0 * Math.PI)));
            return new Vector3((float)(cosDec * cosRa), (float)(cosDec * sinRa), (float)sinDec);
        }

        /// <summary>The size of a patch, in radians.</summary>
        public float Size { get; }

        public int Bands { get; }

        public (int First, int End) OfBand(int band) => (_firstOfBand[band], _firstOfBand[band + 1]);

        /// <summary>The middle of a patch, as a part of the whole turn and a declination in degrees.</summary>
        public (double Turn, double DecDeg) MiddleOf(int band, int patch) => ((ColumnOf(band, patch) + 0.5) / _round[band], ((band + 0.5) * _height) - 90.0);

        // Which of the patches that go once round a band this one of those kept is.
        private int ColumnOf(int band, int patch) => (_left[band] + patch - _firstOfBand[band]) % _round[band];

        /// <summary>A patch's four edges.</summary>
        public Edges EdgesOf(int band, int patch)
        {
            var (inBand, number) = (_round[band], ColumnOf(band, patch));
            var ((sinFrom, cosFrom), (sinTo, cosTo)) = (Math.SinCos(2.0 * Math.PI * number / inBand), Math.SinCos(2.0 * Math.PI * (number + 1) / inBand));
            return new Edges(band == 0 ? -2f : (float)Math.Sin(double.DegreesToRadians((band * _height) - 90.0)), band == Bands - 1 ? 2f : (float)Math.Sin(double.DegreesToRadians(((band + 1) * _height) - 90.0)),
                new Vector2((float)cosFrom, (float)sinFrom), new Vector2((float)cosTo, (float)sinTo), inBand);
        }

        /// <param name="Lowest">The sine of the lowest declination.</param>
        /// <param name="Highest">And of the highest.</param>
        /// <param name="From">Which way the first right ascension lies from the pole.</param>
        /// <param name="To">And the last.</param>
        /// <param name="InBand">How many patches go once round.</param>
        public readonly record struct Edges(float Lowest, float Highest, Vector2 From, Vector2 To, int InBand)
        {
            /// <summary>Whether a direction, of any length, lies between them.</summary>
            public bool Hold(Vector3 direction)
            {
                var height = direction.Z / direction.Length();
                var (past, before) = ((From.X * direction.Y) - (From.Y * direction.X) >= 0f, (direction.X * To.Y) - (direction.Y * To.X) > 0f);
                // Two patches are half a turn each, where being before the one edge is being past the other; one is all of it.
                return height >= Lowest && height < Highest && (InBand == 1 || (past && (before || InBand == 2)));
            }
        }

        /// <summary>Whether a patch's middle lies in the part of the sky that is wanted.</summary>
        public bool Covers(Vector3 middle) => _part is not { } part || Vector3.Dot(middle, part.Middle) >= part.Cosine;

        public static (double Turn, double DecDeg) TurnAndDeclination(Vector3 direction)
        {
            var turn = Math.Atan2(direction.Y, direction.X) / (2.0 * Math.PI);
            return (turn < 0 ? turn + 1.0 : turn, double.RadiansToDegrees(Math.Asin(Math.Clamp((double)direction.Z, -1.0, 1.0))));
        }

        private int BandAt(double decDeg) => BandAt(decDeg, _height, Bands);

        public static int BandAt(double decDeg, double height, int bands) => Math.Clamp((int)((decDeg + 90.0) / height), 0, bands - 1);

        /// <summary>How far a circle reaches to either side of its middle, as a part of the whole turn: all round where a pole lies in it.</summary>
        public static double Aside(double decDeg, double degrees)
            => Math.Abs(decDeg) + degrees >= 89.9 ? 0.5 : Math.Asin(Math.Min(1.0, Math.Sin(double.DegreesToRadians(degrees)) / Math.Cos(double.DegreesToRadians(decDeg)))) / (2.0 * Math.PI);

        /// <summary>The kept stars of a run of patches, and their magnitudes: infinite where a patch has fewer.</summary>
        public (ReadOnlyMemory<Vector3> Stars, ReadOnlyMemory<float> Magnitudes) Kept => (_stars.AsMemory(), _magnitudes.AsMemory());

        public void Dispose()
        {
            ((IDisposable)_stars).Dispose();
            ((IDisposable)_magnitudes).Dispose();
        }

        /// <summary>The bands that a circle reaches, and how far it reaches to either side, as a part of the whole turn.</summary>
        public (int From, int To, double Aside) Reach(double decDeg, double degrees)
            => (BandAt(decDeg - degrees), BandAt(decDeg + degrees), Aside(decDeg, degrees));

        /// <summary>The kept patches that a circle about a direction may reach, as runs of their numbers. Returns how many runs there are; <paramref name="runs"/> has room for two of each band.</summary>
        public int Around(Vector3 middle, float angle, Span<(int First, int End)> runs)
        {
            var (turn, dec) = TurnAndDeclination(middle);
            return Around(turn, Reach(dec, double.RadiansToDegrees(angle)), runs);
        }

        public int Around(double turn, (int From, int To, double Aside) reach, Span<(int First, int End)> runs)
        {
            var (from, to, aside) = reach;
            var count = 0;
            for (var band = from; band <= to && count + 2 <= runs.Length; band++)
            {
                var (first, kept, round) = (_firstOfBand[band], _firstOfBand[band + 1] - _firstOfBand[band], _round[band]);
                if (kept == 0)
                {
                    continue;
                }
                var (left, right) = ((int)Math.Floor((turn - aside) * round), (int)Math.Floor((turn + aside) * round));
                var length = right - left + 1;
                if (length >= round)
                {
                    runs[count++] = (first, first + kept);
                    continue;
                }
                // Where the run begins among the kept ones, which may be past their end; it may come round to their beginning.
                var start = (((left - _left[band]) % round) + round) % round;
                if (start + length > round)
                {
                    runs[count++] = (first, first + Math.Min(start + length - round, kept));
                }
                if (start < kept)
                {
                    runs[count++] = (first + start, first + Math.Min(start + length, kept));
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
        private readonly List<Vector2> _places = [];

        // The shortest and the longest ruler, as squares of the way straight from star to star.
        private readonly float _shortest = 4f * MathF.Pow(MathF.Sin(patches.Size / 2f), 2f), _longest = 4f * MathF.Pow(MathF.Sin(LongestRuler * patches.Size / 2f), 2f);

        /// <summary>The best place so far.</summary>
        public Candidate Best { get; private set; }

        /// <summary>How many places were asked about.</summary>
        public long Asked { get; private set; }

        public void Walk(int band)
        {
            var table = frame.Patterns;
            var (first, end) = patches.OfBand(band);
            var reach = patches.Size * (0.72f + (LongestRuler / 2f));
            var (_, dec) = patches.MiddleOf(band, first);
            var neighbours = patches.Reach(dec, double.RadiansToDegrees(reach));
            for (var patch = first; patch < end; patch++)
            {
                var (turn, _) = patches.MiddleOf(band, patch);
                var middle = Patches.DirectionOf(turn, dec);
                if (!patches.Covers(middle))
                {
                    continue;
                }
                var count = Brightest(middle, MathF.Cos(reach), patches.Around(turn, neighbours, _runs));
                var edges = patches.EdgesOf(band, patch);
                for (var a = 0; a < count; a++)
                {
                    for (var b = a + 1; b < count; b++)
                    {
                        // Each ruler once, by the patch that its middle lies in.
                        var chord = (_bright[b] - _bright[a]).LengthSquared();
                        if (chord >= _shortest && chord <= _longest && edges.Hold(_bright[a] + _bright[b]))
                        {
                            Patterns(table, Ruler.Between(_bright[a], _bright[b]), a, b, count, patch);
                        }
                    }
                }
            }
        }

        // The brightest stars about a patch, as far off as a ruler whose middle lies in it can reach.
        private int Brightest(Vector3 middle, float nearest, int runs)
        {
            var count = 0;
            var stars = patches.Kept.Stars.Span;
            var magnitudes = patches.Kept.Magnitudes.Span;
            foreach (var (first, end) in _runs.AsSpan(0, runs))
            {
                for (var patch = first; patch < end; patch++)
                {
                    // A patch's stars are sorted: after one that is too faint, or none, there is nothing.
                    for (var i = patch * Patches.StarsOfEach; i < (patch + 1) * Patches.StarsOfEach && magnitudes[i] is var magnitude && magnitude < (count < _bright.Length ? float.MaxValue : _magnitudes[count - 1]); i++)
                    {
                        if (Vector3.Dot(stars[i], middle) < nearest)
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
            }
            return count;
        }

        // Every two stars in the ruler's circle, looked up as they are and the other way round.
        private void Patterns(in Frame.Table table, in Ruler ruler, int from, int to, int count, int patch)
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
                    LookUp(table, ruler, numbers, turned, mirrored: false, patch);
                    LookUp(table, ruler, numbers * new Vector4(1f, -1f, 1f, -1f), turned, mirrored: true, patch);
                }
            }
        }

        private void LookUp(in Frame.Table table, in Ruler ruler, Vector4 numbers, bool turned, bool mirrored, int patch)
        {
            foreach (var number in table.Near(numbers))
            {
                ref readonly var pattern = ref table[number];
                if (Vector4.LessThanOrEqualAll(Vector4.Abs(pattern.Numbers - numbers), new Vector4(pattern.Off)))
                {
                    AskAbout(ruler, pattern, turned, mirrored, patch);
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
            PlacesIn(right, down, forward, perPixel);
            var asked = frame.AskedFor(_places.Count);
            var (matched, expected, byChance, density) = (0, 0, 0.0, frame.DensityOf(asked));
            foreach (var place in _places)
            {
                // The farther from the ruler, the more its own two stars' places turn and stretch.
                var distance = MathF.Min(frame.Farthest, 2.5f + (0.006f * Vector2.Distance(place, about)));
                expected++;
                byChance += Math.Min(1.0, MathF.PI * distance * distance * density);
                matched += frame.HasStarAt(place, distance, asked, out _) ? 1 : 0;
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
            var candidate = new Candidate((others * Math.Log(others / byChance)) - (others - byChance), others, expected - 4, right, down, forward, scale, patch);
            Best = candidate.IsBetterThan(Best) ? candidate : Best;
        }

        // Where the catalogue's kept stars would be in a frame that lies so.
        private void PlacesIn(Vector3 right, Vector3 down, Vector3 forward, float perPixel)
        {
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
        }

        /// <summary>A place as all of its stars say it, and not the two of its ruler: shift, turn and scale once more by least squares, over the stars that are there.</summary>
        public Candidate Refined(Candidate candidate)
        {
            var (right, down, forward, perPixel) = (candidate.Right, candidate.Down, candidate.Forward, frame.RadiansPerPixel * candidate.Scale);
            foreach (var (atTheMiddle, perPixelOut) in (ReadOnlySpan<(float, float)>)[(3f, 0.006f), (2.5f, 0.003f), (2.5f, 0.002f)])
            {
                PlacesIn(right, down, forward, perPixel);
                var (from, to) = (new List<Vector2>(_places.Count), new List<Vector2>(_places.Count));
                foreach (var place in _places)
                {
                    if (frame.HasStarAt(place, MathF.Min(frame.Farthest, atTheMiddle + (perPixelOut * place.Length())), frame.AskedFor(_places.Count), out var star))
                    {
                        from.Add(place);
                        to.Add(star);
                    }
                }
                if (from.Count < 4 || Matrix3x2.FitSimilarityTransform(CollectionsMarshal.AsSpan(from), CollectionsMarshal.AsSpan(to)) is not { } fit
                    || !Matrix3x2.Invert(fit, out var back))
                {
                    break;
                }

                // Where the frame's middle and two steps from it lie on the plane as it was.
                var (oldRight, oldDown, oldForward, was) = (right, down, forward, perPixel);
                Vector3 At(float x, float y) => Vector2.Transform(new Vector2(x, y), back) is var place ? oldForward + (((place.X * oldRight) + (place.Y * oldDown)) * was) : default;
                var step = frame.ToTheCorner / 2f;
                forward = Vector3.Normalize(At(0f, 0f));
                right = At(step, 0f) - At(-step, 0f);
                right = Vector3.Normalize(right - (Vector3.Dot(right, forward) * forward));
                down = At(0f, step) - At(0f, -step);
                down = Vector3.Normalize(down - (Vector3.Dot(down, forward) * forward) - (Vector3.Dot(down, right) * right));
                perPixel /= MathF.Sqrt(MathF.Abs(fit.GetDeterminant()));
            }
            return candidate with { Right = right, Down = down, Forward = forward, Scale = perPixel / frame.RadiansPerPixel };
        }
    }
}
