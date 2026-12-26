using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Sources;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// The classical starless plate builder (R0 of docs/plans/star-remover-training.md): every point source is found, a
/// pixel-integrated Moffat is fitted at each and subtracted where the fit says it is a star, and whatever the fit
/// could not take (a saturated core, a ring, a residual beyond the noise) is inpainted with the plate's own grain.
/// </summary>
/// <remarks>
/// <para><b>The fit is the star test.</b> A point source whose fit wants a width well beyond the field's stars, or
/// whose model explains under half its peak, is a knot of structure and is left in the plate; a nebula's knots are
/// what a remover must keep, and a plate that removed them would never show the net one to keep.</para>
/// <para><b>Brightest first, then once more with the neighbours gone.</b> Stars are fitted on a working copy in
/// order of significance, each subtracted before the next, so a faint star is fitted on what its brighter neighbours
/// left; one refinement pass then puts each star back and fits it again with every neighbour, brighter or fainter,
/// already subtracted, and the finder runs again on the residual for stars a brighter one hid.</para>
/// <para><b>Parallel by tiles that cannot touch, by construction (#2378).</b> Stars are grouped into tiles of twice
/// <see cref="MaxSubtractRadius"/> by where they were found, and the tiles run in four phases of a checkerboard. A
/// tile's work reads and writes the working planes on its GROUND alone (<see cref="TileGround"/>): the tile grown by
/// <see cref="MaxSubtractRadius"/> on each side, cut to the frame. Two tiles of one phase are a whole tile apart, so
/// their grounds share no pixel, and no tile of a phase reads what another writes, on any number of threads and for
/// every kind of star. The order inside a tile is the significance order.</para>
/// <para><b>Why the ground is a clip and not a promise.</b> The tile's size counts <see cref="MaxSubtractRadius"/>
/// from the STAR, but a tile's work reaches from wherever a fit is CENTRED (#2374). With the half pixel a centre is
/// rounded by: a fit's window reaches 129 px from its star (<see cref="MaxFitRadius"/> from a centre that may be
/// <see cref="MaxRecentre"/> away); the subtraction of a fit accepted on the frame 131 px (from a centre within the
/// drift allowance, 2 px); that of a star the edge or the absent canvas cut 161 px along the edge (held by
/// <see cref="HasLeftItsStar"/> alone, 32 px along it); a source fitted as two stars (<c>FitPair</c>) 131 px plus 2.5
/// of the image's FWHM; and a saturated star is worked from its plateau's centre, which the finder's peak can be a
/// plateau's radius from. So two stars of one phase, each close to a FACING tile edge, could meet by a few pixels, or
/// by tens, and where they did two threads wrote one pixel or one read what the other wrote. Every routine that reads
/// or writes the planes on a tile's behalf (the window, both subtractions, the plateau's centre and count, the
/// saturation test, the knot test's centre pixel, a giant's profile, the ring medians) now takes
/// the ground and loses what lies past it: a window or a subtraction that reached past its ground lacks those columns
/// or rows there. Where no work reached past its ground a plate is the same to the bit as before; the test fields'
/// plates were. What no tile writes (the sky map, its noise, the absent mask) is read freely.</para>
/// <para><b>Why a fit that ran away is still refused (#2352).</b> A fit that ends further than <see cref="MaxRecentre"/>
/// from its star is refused there and never followed (<see cref="RanAway"/>): it is not that star's fit. Before the
/// ground, one that was followed 364 px read what another tile of its phase was writing, and its row differed from
/// run to run; the ground would now hold such a window to its tile, but the fit would still be another star's.</para>
/// <para>Checked, not argued: a DEBUG build records every rectangle a routine asks for through Square or Bound, and what
/// it was cut to, with its ground (<see cref="TileAccessRecorder"/>), and a test asserts on a field of stars at facing
/// tile edges that every such request is cut to its ground. That every read and write goes through those two is the
/// code review's claim, not the test's.</para>
/// <para>Deterministic: the fill's noise comes from a counter-based hash of the seed, the channel and the pixel, and no
/// two tiles of a phase share a pixel, so the same image and seed give the same plate on any number of threads. A test builds the plate with each phase's tiles forward and reversed on one thread and compares
/// them to the bit, which checks that no tile of a phase depends on another of it; it checks the tile passes only.</para>
/// </remarks>
public static class ClassicalStarRemover
{
    internal const int MaxSubtractRadius = 128;

    // The outermost rings of a star's symmetric light, which its sky is read from.
    private const int SkyRings = 24;

    // The factor an unsaturated amplitude may stand over the brightest covered sample less the sky. Amplitude is the
    // continuous Moffat peak and the sample is a pixel MEAN, so a sharp star centred on a pixel corner has a brightest
    // pixel of only 60 percent of its peak (1.7 times); a diverged fit is 1e12 off, so 4 refuses it and never a star.
    internal const double OvershootMargin = 4.0;

    // A pixel that was under a star's light and lies between ones to be filled is no sky, though what is left on it is within the thresholds:
    // left out, the fill takes it for known sky and spreads it over the whole core. Three such pixels between the two stars over Pismis 24's
    // ridge, the brightest at twice its sky in red, put a red patch there. From the outside in, until nothing changes.
    internal static void CloseGaps(BitMatrix mask, int cx, int cy, int reach, Func<int, int, bool> isLit)
    {
        var (height, width) = (mask.GetLength(0), mask.GetLength(1));
        for (var (round, changed) = (0, true); changed && round < reach; round++)
        {
            changed = false;
            for (var y = Math.Max(0, cy - reach); y <= Math.Min(height - 1, cy + reach); y++)
            {
                for (var x = Math.Max(0, cx - reach); x <= Math.Min(width - 1, cx + reach); x++)
                {
                    if (!mask[y, x] && Neighbours(x, y) >= EnclosedBy && isLit(x, y))
                    {
                        mask[y, x] = changed = true;
                    }
                }
            }
        }

        int Neighbours(int x, int y)
        {
            var count = 0;
            for (var yy = Math.Max(0, y - 1); yy <= Math.Min(height - 1, y + 1); yy++)
            {
                for (var xx = Math.Max(0, x - 1); xx <= Math.Min(width - 1, x + 1); xx++)
                {
                    count += (xx != x || yy != y) && mask[yy, xx] ? 1 : 0;
                }
            }
            return count;
        }
    }

    // Whether a burnt-out star that still stands shows its own edge on a few sides: the photo burnt out (at the level and over) no further from it than its height
    // puts the end of its top. The Trapezium's four stand inside what Orion's nebula burnt out, which reaches 7 to 12 px from them where their own tops would end
    // at 3 to 5. What of it is theirs cannot be told, so they stay. Theta2 Orionis A stands at its edge, and has three sides free. Read within the box alone.
    internal static bool ShowsItsEdge(ReadOnlySpan<float> light, int width, in PixelRect box, double x, double y, double ownTop, double level)
    {
        var edges = 0;
        for (var k = 0; k < 8; k++)
        {
            var (sin, cos) = Math.SinCos(k * Math.PI / 4.0);
            for (var r = 1; r <= ownTop + EdgeSlackPx; r++)
            {
                var (px, py) = ((int)Math.Round(x + (r * cos)), (int)Math.Round(y + (r * sin)));
                if (box.Contains(px, py) && light[(py * width) + px] < level)
                {
                    edges++;
                    break;
                }
            }
        }
        return edges >= LeastEdges;
    }

    // The height a star that still stands is taken at, and whether the fit with the bent sky says so; null where no star shows. Over a plane of
    // sky it is a star from a quarter of what the catalogue says it brings. Found at more than the most it may bring, something else is in it: the
    // hump of a nebula, or the fall of a brighter star's light. Only then may the sky bend, as it takes a part of the star for itself where others
    // stand close about it. What it leaves of the star is its height, up to the most, and where it leaves none there is no star: taken at the most,
    // such a place became a black hole beside a dead pixel. (On five photos 533 of 3,494 such places are asked twice: 157 hold a star of less
    // light, 47 none, and the others are taken at the most.)
    internal static (bool IsBent, double Height)? StandingHeight(double plane, double bent, double star, double most)
    {
        var least = CatalogueWitness.ExplainedShare * star;
        return !(plane >= least) ? null
            : plane <= most ? (false, plane)
            : !(bent >= least) ? null
            : bent < most ? (true, bent)
            : (false, most);
    }

    // Whether an unsaturated fit's amplitude in any channel is not a number or above OvershootMargin times that channel's brightest
    // covered sample. Each channel against its own ceiling, with no sky taken off: a luminance sky taken off a colour channel's
    // ceiling left a channel whose brightest sample sat under the other channels' sky a threshold of 0, and refused nearly every star
    // of a field with unequal channel skies (#1873's review: 286 of 297 NoFit). The margin dwarfs any sky against a divergence of 1e12.
    // The height the star was fitted at is held to the brightest channel's ceiling as well (#2903). Off the photo no channel has a pixel to
    // say anything by, so each says 0: a fit that ran 132 px past a corner to a height of 8e7, on a photo whose brightest sample is 0.97,
    // passed. Nothing came off the plate for it, and the fill, which goes as far as a star of that height would reach, painted the corner over.
    internal static bool AmplitudeOvershoots(double fitted, ReadOnlySpan<double> amplitudes, ReadOnlySpan<float> fullScale)
    {
        var brightest = 0f;
        for (var c = 0; c < amplitudes.Length; c++)
        {
            if (!double.IsFinite(amplitudes[c]) || amplitudes[c] > OvershootMargin * fullScale[c])
            {
                return true;
            }
            brightest = Math.Max(brightest, fullScale[c]);
        }
        return !double.IsFinite(fitted) || fitted > OvershootMargin * brightest;
    }

    private const int MaxFitRadius = 96;
    internal const int TileSize = 2 * MaxSubtractRadius;

    /// <summary>
    /// How far from its star, on either axis, a fit may end and still be that star's. A fit's window reaches
    /// <see cref="MaxFitRadius"/> from its centre and a tile's work is held to <see cref="MaxSubtractRadius"/> beyond its
    /// tile (<see cref="TileGround"/>), so a window cut around a centre further off than their difference would reach
    /// past the ground and lose what lies there.
    /// </summary>
    internal const int MaxRecentre = MaxSubtractRadius - MaxFitRadius;

    /// <summary>
    /// The ground of the tile at column <paramref name="tx"/> and row <paramref name="ty"/> of a frame of
    /// <paramref name="width"/> by <paramref name="height"/>: the tile of <see cref="TileSize"/> grown by
    /// <see cref="MaxSubtractRadius"/> on each side and cut to the frame, which is all its work may read or write
    /// (#2378). The grounds of two tiles of one phase, two tiles apart, meet edge to edge and share no pixel.
    /// </summary>
    internal static PixelRect TileGround(int tx, int ty, int width, int height)
        => PixelRect.Intersect(
            new PixelRect(0, 0, width, height),
            PixelRect.FromLTRB(tx * TileSize - MaxSubtractRadius, ty * TileSize - MaxSubtractRadius,
                (tx + 1) * TileSize + MaxSubtractRadius, (ty + 1) * TileSize + MaxSubtractRadius));

    /// <summary>
    /// What of a bright star's own light is the star's, by what the photo's others have for its height. Its own is what is the same all round it, and so
    /// is a nebula that it lights. A star that stands far over the others near its top lights one: it has the others' light in the place of its own, and
    /// from the ring named on what is left is its nebula. Never more than its own: where most of a photo's bright stars stand on nebula, the others' light is
    /// partly that, and took a disc of 103 px in radius out of the Orion Nebula, by up to 105 noises of 277 (2026-12-25).
    /// </summary>
    internal static (float[][] Light, int NebulaFromPx) HeldToTheOthers(float[][] own, double[] heights, double topRadius, double sigma, float[][] starlight)
    {
        var channels = own.Length;
        // Its burnt top and the ring beside it stay as they were measured: they are filled anyway, and the others' tops are as wide as they are high.
        var top = (int)Math.Ceiling(topRadius) + 3;
        var held = Math.Max(LitFromPx, top + 1);
        // How far its light in a ring stands over so many times the others', all colours together.
        double Over(int b, double times)
        {
            var sum = 0.0;
            for (var c = 0; c < channels; c++)
            {
                sum += (b < own[c].Length ? own[c][b] : 0f) - (times * heights[c] * starlight[c][b]);
            }
            return sum / channels;
        }
        var over = 0.0;
        for (var b = held; b < Math.Max(LitToPx, held + LeastRings); b++)
        {
            over = Math.Max(over, Over(b, LitTimes));
        }
        if (over <= LitSigma * sigma)
        {
            return (own, 0);
        }
        // One star's light is off the others' by up to a half. Nearer in, what is left is as much that as the nebula: a white ring stood in the middle
        // of NGC 2023. So its place is filled out to where that is an eighth of the nebula at most, or a noise.
        var from = top + 1;
        while (from < LitToPx && Over(from, 1.0 + NebulaOutshines) < 0 && Over(from, 0.0) - Over(from, 1.0) > 2.0 * sigma)
        {
            from++;
        }
        var reach = MaxSubtractRadius;
        while (reach > held && Enumerable.Range(0, channels).All(c => heights[c] * starlight[c][reach - 1] < 0.1 * sigma))
        {
            reach--;
        }
        var light = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            light[c] = new float[reach];
            for (var b = 0; b < reach; b++)
            {
                var others = (float)(heights[c] * starlight[c][b]);
                // Its own ends where it is lost in the noise, and from there it has no more than it had last.
                light[c][b] = own[c].Length == 0 ? others : b <= top && b < own[c].Length ? own[c][b] : Math.Min(others, Math.Max(own[c][Math.Min(b, own[c].Length - 1)], 0f));
            }
        }
        return (light, from);
    }

    /// <summary>A refit calls a star that the catalogue has there a knot of nebula, or narrower than a star. The fit before it had taken the star, and stands.</summary>
    internal static bool IsStarCalledStructure(in CatalogueFinding said, StarFitOutcome refit)
        => said.Word is CatalogueWord.Star && refit is StarFitOutcome.Knot or StarFitOutcome.TooNarrow;

    /// <summary>
    /// Whether a fit centred at (<paramref name="x"/>, <paramref name="y"/>) has left the star it was started on at
    /// (<paramref name="starX"/>, <paramref name="starY"/>): further on either axis than <see cref="MaxRecentre"/> and
    /// than the star's own <paramref name="drift"/> allowance (a saturated star's is its plateau's radius, which can be
    /// the larger). A centre that is not a number has left it too.
    /// </summary>
    internal static bool RanAway(double x, double y, double starX, double starY, double drift)
    {
        var allowed = Math.Max(drift, MaxRecentre);
        return !(Math.Abs(x - starX) <= allowed && Math.Abs(y - starY) <= allowed);
    }

    /// <summary>
    /// Whether a fit centred at (<paramref name="x"/>, <paramref name="y"/>) has left the star it was started on, on a
    /// frame of <paramref name="width"/> by <paramref name="height"/> of which <paramref name="covered"/> names the
    /// covered pixels. On the covered frame that is <see cref="RanAway"/> of the centre. Off it, an UNSATURATED star's
    /// centre is judged where it stands on the cover (<see cref="NearestCovered"/>, #2374): a star the edge cut has its
    /// centre straight out from its peak, and only a fit that went ALONG the edge has left it.
    /// </summary>
    /// <remarks>
    /// <para>A SATURATED star is held on the centre itself, off the frame as on it. Its plateau is in view, so its
    /// centre is by its peak and not at a depth; with half a plane of wing to go by, a fit trades depth against
    /// amplitude, and the amplitude ceiling that would catch that is for unsaturated stars alone. Past the bound it
    /// gets its profile, as it does on the frame.</para>
    /// <para>For an unsaturated star the rule sets NO DEPTH. A centre past the frame's edge is brought straight into
    /// the frame first and the cover is looked for within <see cref="MaxSubtractRadius"/> of THAT point, so beyond an
    /// edge with no absent canvas a centre stands on the edge however far out it is. It stands nowhere, and has left,
    /// only where more absent canvas than that lies between it and the cover. What holds the depth comes after this
    /// rule, and is reach: a window is cut <see cref="MaxFitRadius"/> at most about a centre, so more than that outside
    /// the cover a second fit that is wanted has no pixel to read and the source ends with no fit, as it did before
    /// #2374, and a channel's fit has none and gives no amplitude; a subtraction more than
    /// <see cref="MaxSubtractRadius"/> outside writes nothing.</para>
    /// <para>A static of its own so that a test can place a centre: on a field, only a star straight out from the edge
    /// is easily made, and that reaches one answer of this rule.</para>
    /// </remarks>
    internal static bool HasLeftItsStar(double x, double y, double starX, double starY, double drift, bool saturated,
        int width, int height, Func<int, int, bool> covered)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            return true;
        }
        var px = Math.Round(x);
        var py = Math.Round(y);
        if (saturated || (px >= 0 && px < width && py >= 0 && py < height && covered((int)px, (int)py)))
        {
            return RanAway(x, y, starX, starY, drift);
        }
        return NearestCovered(x, y, width, height, covered, MaxSubtractRadius) is not { } stands
            || RanAway(stands.X, stands.Y, starX, starY, drift);
    }

    /// <summary>
    /// The covered pixel nearest to (<paramref name="x"/>, <paramref name="y"/>): the point itself, to the pixel, when it
    /// is on the frame and covered; else the nearest covered pixel of the frame within <paramref name="reach"/> pixels
    /// of the point BROUGHT INTO THE FRAME (a point past the frame's edge is taken straight in first, however far out
    /// it is); and null when there is none that near, or the point is not a number.
    /// </summary>
    /// <remarks>
    /// What <see cref="RanAway"/> is asked about a centre OFF the covered frame (<see cref="HasLeftItsStar"/>, #2374). A
    /// star the edge or the absent canvas cut has its true centre straight out from where the finder took its peak: on a
    /// test field a fit finds one 40 px outside the cover within 4 px. Such a fit has not left its star, and what it
    /// reads and writes on the frame lies beside the star however deep the centre is, and is less the deeper it is
    /// (<see cref="HasLeftItsStar"/> says where it ends). A fit that ran ALONG the edge has left, and the
    /// covered pixel nearest its centre is as far from the star as it ran. Asked about the centre itself, the rule
    /// refused the first past 32 px of depth together with the second.
    /// <para>
    /// "Nearest" is taken ring by ring of whole pixels about the point brought into the frame, and within the first
    /// ring that holds a covered pixel the one nearest the point as given. That is near enough for a bound of 32 px.
    /// </para>
    /// </remarks>
    internal static (int X, int Y)? NearestCovered(double x, double y, int width, int height, Func<int, int, bool> covered, int reach)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            return null;
        }
        var cx = (int)Math.Clamp(Math.Round(x), 0, width - 1);
        var cy = (int)Math.Clamp(Math.Round(y), 0, height - 1);
        if (covered(cx, cy))
        {
            return (cx, cy);
        }
        for (var d = 1; d <= reach; d++)
        {
            (int X, int Y)? best = null;
            var bestDistance = double.PositiveInfinity;
            for (var py = Math.Max(0, cy - d); py <= Math.Min(height - 1, cy + d); py++)
            {
                // The ring's top and bottom rows are whole rows; every row between holds its two ends only.
                var step = py == cy - d || py == cy + d ? 1 : 2 * d;
                for (var px = cx - d; px <= cx + d; px += step)
                {
                    if (px < 0 || px >= width || !covered(px, py))
                    {
                        continue;
                    }
                    var distance = (px - x) * (px - x) + (py - y) * (py - y);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = (px, py);
                    }
                }
            }
            if (best is not null)
            {
                return best;
            }
        }
        return null;
    }
    private const int RefinementPasses = 2;
    private const int HoleSweepRounds = 3;
    private const float RemnantSigma = 50f;
    private const float RemnantCleanSigma = 10f;
    private const double GiantPlateauRadius = 3.0;

    // From this height on, in noises, a burnt-out star is taken out by its own light and no longer by the field's form (#2915). That form is one for
    // every star and colour and right to about a ten-thousandth of a star's height: a fifth of a noise here, more than a whole one at the brightest.
    // On nine photos (2026-12-25) it left 15 percent of the 676 stars from here up in a place more than a noise too dark in some colour and their own
    // light none; too bright 13 and 3. Below, neither leaves one too dark, and on bright nebula their own light leaves a little too much.
    private const double OwnLightSigma = 2000.0;

    // How wide a ring of sky round such a star its slope is read in, px.
    private const double SlopeRingPx = 28.0;

    // A bright star has up to so many times the light round it that the photo's others have for their height, and so many noises more. What has more
    // lights up a nebula as round as its own light: then it goes by the others' light, and the nebula stays. Of some 300 stars of four photos
    // (2026-12-25) each stood 0.73 noises or more over twice the others' light or 0.43 at most. Over it were the stars of M43, NGC 1973, NGC 1975,
    // NGC 2023, IC 431 and IC 435, a few more on bright nebula, and some beside a much brighter star.
    private const double LitTimes = 2.0;
    private const double LitSigma = 0.6;

    // Where a star is held against the others, px from its middle: past its burnt top, and as far as a photo's brightest stars have light.
    private const int LitFromPx = 11;
    private const int LitToPx = 28;

    // From where a nebula is so many times as bright as its star's light it stands as it is in the photo, and so many px of that are its rim.
    private const double NebulaOutshines = 4.0;
    private const double NebulaRimPx = 4.0;

    // Down to which share of its height a burnt-out star's top is its top, how wide the rings past it are that its middle is told by, px, and by how few
    // pairs of pixels it is not.
    private const double TopShare = 0.9;
    private const double MiddleRingsPx = 5.0;
    private const int LeastPairs = 12;

    // From which share of the height at which the photo's stars burn out a top is held against the catalogue (StandsWhereStarsBurnOut), and on how many of
    // eight sides a burnt-out star that still stands has to show its own edge, so many px at most past where its height puts it (ShowsItsEdge).
    private const double CutOffShare = 0.9, EdgeSlackPx = 2.0;
    private const int LeastEdges = 3;

    // What share of its height over the finder's sky a source has to have of its own, over what is just round it, to be taken for a star that the catalogue lacks.
    private const double LeastOwnShare = 0.5;

    // Up to how high a source is, in the finder's noises, that it is asked whether it is a star at all where the catalogue has no light (LeaveTheKnots). Of 777 on
    // seven photos that are 5 to 20 high where the catalogue would have a star Gaia has one for none, and for one of the eight that are higher: a star of BP - RP
    // 4 to 6 has a hundredth to a tenth of its light in the catalogue's blue. As high as that a source's own form tells a galaxy from a star.
    // On a galaxy the knots are higher and narrow too (24 noises on M83), and next to none of them is a star.
    private const double MostNoisesAsked = 20.0, MostNoisesAskedInAGalaxy = 60.0;

    // The height of a star that no form was fitted to is read in so many rings past its top, and a wide one is held against the others in so many at least.
    private const int HeightRings = 5;
    private const int LeastRings = 8;

    // Where the light of a star's spikes comes to so many noises its place is filled, and no longer only taken out: they are known to a quarter or so.
    private const double SpikeFillSigma = 2.0;

    // What lies nearer to a star than this is its own top.
    private const double OwnTopPx = 3.0;

    // It takes so many of them to say how much light a star has; with fewer, none goes by its own (but the giants).
    private const int LeastForStarlight = 5;

    // Where that the catalogue has no star proves nothing: this many of a giant's radii (its plateau and rim) from its centre, and this
    // near where the photo ends.
    private const double GiantFlankRadii = 4.0, EndReachPx = FrameEdges.ReachPx;

    // There a small source that it has no star for has to stand over its own row of the photo, by this many of that row's noises (FrameEdges). At three places
    // along the edges of the Lagoon and of Omega Centauri 153 of the 160 finds that Gaia has no star for do not, and 12 of the 16 it has one for. From 30 px
    // on it would be the stars that go: 54 of 140, and one of the 13 others. There it is asked beside a step in the frame count only. Beside those of Vela's
    // luminance photo 175 of 228 false finds fall by it, and 44 of 148 stars, which would not have been found elsewhere either: there the finder asks for five.
    private const double LeastOverItsRow = 4.0;

    // How many times as bright a star is as what it leaves behind of itself, at least.
    private const double LeftoverOf = 2.0;
    private const double HaloSkySigma = 5.0;
    private const double FullScaleFraction = 0.95;
    private const double ProfileFlagSigma = 10.0;
    private const int MaxResidualPasses = 4;
    private const double PixelFlagSigma = 5.0;
    private const int FlatRings = 8;
    private const double ProfileClampSigma = 2.0;
    private const double FlatDrop = 0.25;
    private const double FindPassStop = 0.1;
    private const double CompressedCoreFraction = 0.8;
    internal const float HoleSigma = 3f;

    // The hole sweep's second trigger, a dug core (#2449). The hole test reads a core's MEAN over a disc of max(1.5, FWHM)
    // px, so one pixel the subtraction dug never trips it: at an FWHM of 3.8 px the disc holds about 45 pixels, and one
    // pixel 5 sigma under the sky moves the mean's z by under 1. Measured on the store's Tarantula master (ASI585MC,
    // FWHM 3.8 px): a core pixel (within 1.4 px) 5 sigma under the sky round it on 13.8 percent of the 10 to 30 sigma
    // and 33.1 percent of the 30 to 100 sigma subtracted stars whose core was not inpainted, against 3.5 percent at
    // random star-free spots. The fit over-takes the peak pixel of an undersampled star and leaves one dark pixel, the
    // black pit a 1:1 crop shows, which a model trained on the plate learns to dig at every faint star. So a core pixel
    // within DugCoreSearch px of the fit's centre that sits more than DugPixelSigma of the pixel-to-pixel noise (the
    // annulus's neighbour differences; DugCore says why not the sweep's rms) under the annulus sky, where the subtraction
    // took more than DugPixelSigma of that noise, has the disc of DugCoreRadius px about the centre refilled, as a hole
    // is. The disc holds every pixel within DugCoreSearch of a centre a rounding away from it.
    internal const double DugPixelSigma = 4.0;
    internal const double DugCoreSearch = 1.5;
    internal const double DugCoreRadius = 2.0;
    // The fewest neighbour pairs an annulus may read its pixel-to-pixel noise from (DugCore); an annulus holds some 250.
    private const int MinNoisePairs = 32;

    private const double SkyAnnulusMax = 40.0;

    // A catalogued star that still stands is looked for where it is so many times as high as the pixels' own noise and so many field widths from
    // any star taken out, in a window of so many, at most so far from its catalogued place: further off, the fit has found the nebula's
    // own peak.
    private const double StandingNoise = 3.0, StandingApartFwhm = 0.5, StandingWindowFwhm = 1.5, StandingShiftPx = 0.6;

    // The widest a group of catalogued stars is, in the field's widths. On the Tarantula photo of 2025-11-01 the shipped model, which knows no
    // catalogue, keeps the light of 12 of the 241 sources up to it that are mostly their stars', and of 4 of the 23 wider ones.
    private const double MaxGroupWidth = 3.0;

    // A pixel is filled with those about it where the star's light on it was so many times the noise and so many of its eight neighbours are.
    private const double EnclosedSigma = 10.0;
    private const int EnclosedBy = 5;
    private const float DefaultBeta = 3f;
    private const float DefaultFwhm = 2.5f;
    private static readonly double[] WidthGrid = { 0.7, 0.85, 1.0, 1.2, 1.4, 2.0 };
    /// <summary>The order a phase's tiles are visited in (a seam for tests; production is forward).</summary>
    internal enum TileOrder
    {
        Forward,
        Reversed,
    }

    private const float MaxSeedBeta = 6f;
    private const double SizingBeta = 4.0;
    private static readonly float[] BandEdges = { 5f, 10f, 20f, 50f, 100f, float.PositiveInfinity };

    // The grain drawn where a colour lies has a seed of its own, past those of the fill's rounds.
    private const int SeedWhereItLies = 200;

    /// <summary>
    /// Builds the starless plate of <paramref name="image"/>: a linear master, one channel (mono) or three
    /// (demosaiced colour). A one-channel colour mosaic is refused; demosaic it first. Where red or blue lies apart from green
    /// (<see cref="StarlessPlateOptions.ColourGapPx"/>), a star is taken out of each colour where that colour lies (<see cref="ColoursOnGreen"/>).
    /// </summary>
    public static Task<StarlessPlate> BuildAsync(
        Image image, StarlessPlateOptions? options = null, ILogger? logger = null, CancellationToken cancellationToken = default)
        => BuildAsync(image, stars: null, options, logger, cancellationToken);

    /// <summary>
    /// <see cref="BuildAsync(Image, StarlessPlateOptions, ILogger, CancellationToken)"/> of a plate-solved photo, with the star
    /// catalogue asked about every point source (<see cref="CatalogueWitness"/>): a small bright nebula the catalogue has no star for stays,
    /// and a catalogued star on a nebula goes.
    /// </summary>
    /// <param name="stars">The catalogue's stars placed on <paramref name="image"/> (<see cref="CoreCatalogue.ReadAsync"/>); null or none to
    /// judge every source by its form alone.</param>
    public static Task<StarlessPlate> BuildAsync(
        Image image, IReadOnlyList<FrameStar>? stars, StarlessPlateOptions? options, ILogger? logger = null, CancellationToken cancellationToken = default)
        => BuildWithoutGiantStepAsync(image, scene: null, stars, options, logger, cancellationToken);

    /// <summary>
    /// <see cref="BuildAsync(Image, IReadOnlyList{FrameStar}, StarlessPlateOptions, ILogger, CancellationToken)"/> with what the catalogue says is on
    /// <paramref name="image"/>: the plate without the giant step (<c>dataset starless-plates --no-giant-step</c>), which still has to know the globular
    /// clusters (<see cref="CatalogueScene.Globulars"/>), since what stands in one are stars and no knots (#2933).
    /// </summary>
    internal static Task<StarlessPlate> BuildWithoutGiantStepAsync(
        Image image, CatalogueScene? scene, IReadOnlyList<FrameStar>? stars, StarlessPlateOptions? options, ILogger? logger = null,
        CancellationToken cancellationToken = default)
        => EachColourWhereItLiesAsync(image, options, logger, laid => BuildAsync(laid, options, logger, tileThreads: -1, recorder: null, fillDugCores: true,
            retestDugCores: false, TileOrder.Forward, cancellationToken, stars, globulars: scene?.Globulars, galaxies: scene?.FarGalaxies), cancellationToken);

    /// <summary>
    /// The plate of a photo whose giant stars are taken out by measurement first (<see cref="GiantStarRemoval"/>), and everything else by this
    /// builder (#2910). A giant's glare, rays, spikes and reflection are its own, and the builder, which has one form for every star of a photo,
    /// left a crater with a bright rim where Antares was. The plate's masks and its stars hold a giant as they do any other star. The plate of a photo
    /// without one is that of <see cref="BuildAsync(Image, IReadOnlyList{FrameStar}, StarlessPlateOptions, ILogger, CancellationToken)"/>.
    /// </summary>
    /// <param name="scene">What the catalogue says is on <paramref name="image"/> (<see cref="CatalogueScene.FromSolutionAsync"/>), by which a
    /// giant is told from a comet or a globular cluster, and the light of a globular cluster from a nebula's (<see cref="CatalogueScene.Globulars"/>);
    /// null or unsolved to go by the form alone.</param>
    public static Task<StarlessPlate> BuildAfterGiantsAsync(
        Image image, CatalogueScene? scene, IReadOnlyList<FrameStar>? stars, StarlessPlateOptions? options = null, ILogger? logger = null,
        CancellationToken cancellationToken = default)
        => EachColourWhereItLiesAsync(image, options, logger, laid => AfterGiantsAsync(laid, scene, logger, (without, giants) => BuildAsync(without, options, logger,
            tileThreads: -1, recorder: null, fillDugCores: true, retestDugCores: false, TileOrder.Forward, cancellationToken, stars, giants, scene?.Globulars), cancellationToken), cancellationToken);

    /// <summary>
    /// The profile <see cref="BuildAfterGiantsAsync"/> subtracts the stars of <paramref name="image"/> with, measured without building the plate.
    /// </summary>
    public static Task<StarlessFieldProfile> MeasureFieldProfileAfterGiantsAsync(
        Image image, CatalogueScene? scene, StarlessPlateOptions? options = null, ILogger? logger = null, CancellationToken cancellationToken = default)
        => OnGreenAsync(image, options, logger, laid => AfterGiantsAsync(laid, scene, logger,
            (without, giants) => MeasureFieldProfileAsync(without, options, giants, logger, cancellationToken), cancellationToken), back: null, cancellationToken);

    private static Task<StarlessPlate> EachColourWhereItLiesAsync(
        Image image, StarlessPlateOptions? options, ILogger? logger, Func<Image, Task<StarlessPlate>> build, CancellationToken cancellationToken)
        => OnGreenAsync(image, options, logger, build,
            (colours, plate) => colours.Back(plate, (options ?? StarlessPlateOptions.Default).Seed + SeedWhereItLies, cancellationToken), cancellationToken);

    // Works on the photo with its red and blue laid on its green, and hands over what came of it for the photo itself; on the photo as it is where they lie
    // there already.
    private static async Task<T> OnGreenAsync<T>(
        Image image, StarlessPlateOptions? options, ILogger? logger, Func<Image, Task<T>> work, Func<ColoursOnGreen, T, T>? back, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (await ColoursOnGreen.LayAsync(image, (options ?? StarlessPlateOptions.Default).ColourGapPx, cancellationToken) is not { } colours)
        {
            return await work(image);
        }
        logger?.LogInformation("ClassicalStarRemover: {Colours}: a star is taken out of each colour where it lies.", colours.Describe());
        var done = await work(colours.Laid);
        return back is null ? done : await Task.Run(() => back(colours, done), cancellationToken);
    }

    /// <summary>The photo as it came, and the giants that are out of the one the plate is built from.</summary>
    internal sealed record GiantsTaken(Image From, ImmutableArray<RemovedGiant> Giants);

    // Works on the photo without its giants, which is nobody's after that; on the photo itself where there is none.
    private static async Task<T> AfterGiantsAsync<T>(Image image, CatalogueScene? scene, ILogger? logger, Func<Image, GiantsTaken?, Task<T>> work, CancellationToken cancellationToken)
    {
        var (without, giants) = await Task.Run(() => GiantStarRemoval.Apply(image, scene, progress: null, cancellationToken), cancellationToken);
        if (giants.IsEmpty)
        {
            return await work(image, null);
        }
        foreach (var giant in giants)
        {
            logger?.LogInformation("ClassicalStarRemover: a giant star taken out by measurement {Giant}", giant.Describe());
        }
        try
        {
            return await work(without, new GiantsTaken(image, giants));
        }
        finally
        {
            without.Release();
        }
    }

    /// <summary>
    /// <see cref="BuildAsync(Image, StarlessPlateOptions, ILogger, CancellationToken)"/> with the tiles of a phase fitted
    /// on at most <paramref name="tileThreads"/> threads at once (-1: as many as the pool runs), and every rectangle the
    /// build reads or writes recorded into <paramref name="recorder"/> in a DEBUG build: what the tests of #2378 drive.
    /// <paramref name="fillDugCores"/> false leaves out the hole sweep's dug-core trigger (#2449), so a test can show the
    /// pixel it fills and what it leaves alone; every plate is built with it.
    /// </summary>
    internal static Task<StarlessPlate> BuildAsync(
        Image image, StarlessPlateOptions? options, ILogger? logger, int tileThreads, TileAccessRecorder? recorder,
        bool fillDugCores, CancellationToken cancellationToken)
        => BuildAsync(image, options, logger, tileThreads, recorder, fillDugCores, retestDugCores: false, cancellationToken);

    /// <summary>
    /// The same, with <paramref name="retestDugCores"/> true testing a star for a dug pixel in every round of the hole
    /// sweep, also once it was refilled for one, so a test can show the redraws the sweep's guard prevents; no plate is
    /// built that way.
    /// </summary>
    internal static Task<StarlessPlate> BuildAsync(
        Image image, StarlessPlateOptions? options, ILogger? logger, int tileThreads, TileAccessRecorder? recorder,
        bool fillDugCores, bool retestDugCores, CancellationToken cancellationToken)
        => BuildAsync(image, options, logger, tileThreads, recorder, fillDugCores, retestDugCores, TileOrder.Forward, cancellationToken);

    /// <summary>
    /// The same, with the tiles of each phase visited in <paramref name="tileOrder"/>: a test runs them reversed on one
    /// thread to show deterministically that no tile of a phase depends on another of it.
    /// </summary>
    internal static async Task<StarlessPlate> BuildAsync(
        Image image, StarlessPlateOptions? options, ILogger? logger, int tileThreads, TileAccessRecorder? recorder,
        bool fillDugCores, bool retestDugCores, TileOrder tileOrder, CancellationToken cancellationToken, IReadOnlyList<FrameStar>? stars = null,
        GiantsTaken? giants = null, IReadOnlyList<GalaxyNuclei.Ellipse>? globulars = null, IReadOnlyList<GalaxyNuclei.Ellipse>? galaxies = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        options ??= StarlessPlateOptions.Default;
        var (channels, _, _) = image.Shape;
        if (channels == 1 && image.ImageMeta.SensorType is SensorType.RGGB)
        {
            throw new ArgumentException("A colour mosaic must be demosaiced before its starless plate is built.", nameof(image));
        }
        if (channels is not (1 or 3))
        {
            throw new ArgumentException($"A starless plate is built from one or three channels, not {channels}.", nameof(image));
        }

        var sw = Stopwatch.StartNew();
        var builder = await CreateBuilderAsync(image, options, giants, logger, cancellationToken);
        builder.TileThreads = tileThreads;
        builder.TileOrder = tileOrder;
        builder.Recorder = recorder;
        builder.FillDugCores = fillDugCores;
        builder.RetestDugCores = retestDugCores;
        builder.CatalogueStars = stars;
        builder.Globulars = globulars ?? [];
        builder.Galaxies = galaxies ?? [];
        return await Task.Run(() => builder.Run(sw), cancellationToken);
    }

    /// <summary>
    /// The field profile <see cref="BuildAsync(Image, StarlessPlateOptions, ILogger, CancellationToken)"/> would subtract
    /// every star of <paramref name="image"/> with, measured as it measures it (the same calibration on the same found
    /// stars, so the same numbers) without fitting a star: what a plate store built before profiles were kept is given
    /// one with.
    /// </summary>
    public static Task<StarlessFieldProfile> MeasureFieldProfileAsync(
        Image image, StarlessPlateOptions? options = null, ILogger? logger = null, CancellationToken cancellationToken = default)
        => OnGreenAsync(image, options, logger, laid => MeasureFieldProfileAsync(laid, options, giants: null, logger, cancellationToken), back: null, cancellationToken);

    private static async Task<StarlessFieldProfile> MeasureFieldProfileAsync(
        Image image, StarlessPlateOptions? options, GiantsTaken? giants, ILogger? logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        var builder = await CreateBuilderAsync(image, options ?? StarlessPlateOptions.Default, giants, logger, cancellationToken);
        return await Task.Run(builder.MeasureFieldProfile, cancellationToken);
    }

    private static async Task<Builder> CreateBuilderAsync(Image image, StarlessPlateOptions options, GiantsTaken? giants, ILogger? logger, CancellationToken cancellationToken)
    {
        var channels = image.Shape.ChannelCount;
        var fwhm = new float[channels + 1];
        var beta = new float[channels + 1];
        for (var c = 0; c < channels; c++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (fwhm[c], beta[c]) = await MeasurePsfAsync(image, c, logger, cancellationToken);
        }
        fwhm[channels] = (float)fwhm.Take(channels).Average();
        beta[channels] = (float)beta.Take(channels).Average();
        // The stacked profile only seeds beta: it reads the grid's ceiling (24.95, a Gaussian) on half the store's
        // masters, and a seed that light would size every calibration window to the core alone.
        var seedBeta = Math.Min(beta[channels], MaxSeedBeta);
        var lumPsf = new MoffatPsf(MoffatPsf.AlphaFor(fwhm[channels], seedBeta), seedBeta);
        return new Builder(image, options, lumPsf, fwhm, beta, logger, cancellationToken) { Taken = giants };
    }

    private static async Task<(float Fwhm, float Beta)> MeasurePsfAsync(Image image, int channel, ILogger? logger, CancellationToken ct)
    {
        var stars = await image.FindStarsAsync(channel, snrMin: 20f, maxStars: 500, cancellationToken: ct);
        if (PsfProfileFit.Measure(image, channel, stars) is { } fit && fit.Fwhm > 0 && double.IsFinite(fit.MoffatBeta))
        {
            return ((float)fit.Fwhm, (float)fit.MoffatBeta);
        }
        var widths = stars.Select(static s => s.StarFWHM).Where(static f => f > 0f).OrderBy(static f => f).ToArray();
        var fwhm = widths.Length > 0 ? widths[widths.Length / 2] : DefaultFwhm;
        logger?.LogWarning(
            "ClassicalStarRemover: channel {Channel}: no stacked profile from {Stars} stars; FWHM {Fwhm:F2} px from their median, beta {Beta} assumed.",
            channel, stars.Count, fwhm, DefaultBeta);
        return (fwhm, DefaultBeta);
    }

    // When a source is looked at. Read: a bright burnt-out star's own light and its height are read and nothing is taken out, and nothing is said of any other
    // source (ReadStarlight). First: with the stars after it still standing, and it is looked at again. Again: with all the others out. At all three a bright
    // burnt-out star goes by its own light. Later: what a later pass finds, which is as often some of a star before.
    private enum Look { Read, First, Again, Later }

    // Counts a pixel, by colour. Past reach it is held at what it comes to there: a nebula does not go on sloping for ever.
    private sealed record SkySlope(double[] X, double[] Y, double Reach)
    {
        public float At(int channel, double dx, double dy, double distance)
            => (float)(((X[channel] * dx) + (Y[channel] * dy)) * (distance <= Reach ? 1.0 : Reach / distance));
    }

    /// <summary>A fitted star's model, enough to put it back and take it out again.</summary>
    private struct Fit
    {
        public double X, Y, Width, Amplitude, Sky, SkyX, SkyY;
        public int WindowX, WindowY, FitRadius, SubtractRadius;
        public double[] ChannelAmplitudes;
        public double Plateau, Beta, Significance, PlateauRadius;
        public float[][]? Profile;
        // The levels a profile was measured against, and how far below them a subtraction may take a pixel.
        public double[]? ProfileFloor;
        public double ProfileMargin;
        // The sky's slope that those levels were read without, which the floor has to carry: the plate still has it. Null for none.
        public SkySlope? ProfileSlope;
        // A blend's second star (FitPair), at the primary's width and beta.
        public double CompanionX, CompanionY;
        public double[]? CompanionAmplitudes;
        public bool Saturated;
        // The catalogue's own star, taken where it still stood: what its model leaves is what it lies on, not residual to fill.
        public bool FromCatalogue;
        // How high its wings say a burnt-out star is in each colour, where it goes by its own light and not by the form they were fitted with. HeightsHold:
        // the form holds that light, so that it can be drawn by them.
        public double[]? Heights;
        public bool HeightsHold;
        public Look Look;
        // From where on the nebula that it lights stands, px; nearer in its place is filled. 0 for none.
        public int NebulaFromPx;
        // How wide the light was fitted, in field widths, where that is wider than a star, whatever became of the fit; 0 for a star.
        public double StructureWidth;
        public StarFitOutcome Outcome;
        // The ground of the tile it was fitted in (#2378): its model is taken out and put back there and nowhere else,
        // so a put-back outside the tile passes (DropDuplicates) restores exactly what the subtraction took.
        public PixelRect Ground;
    }

    private sealed class Builder(
        Image image, StarlessPlateOptions options, MoffatPsf lumPsf, float[] fwhm, float[] beta,
        ILogger? logger, CancellationToken ct)
    {
        private readonly int _channels = image.Shape.ChannelCount;
        private readonly int _width = image.Shape.Width;
        private readonly int _height = image.Shape.Height;
        private readonly BitMatrix? _absent = image.AbsentPixels();
        // The ground of the work outside the tile passes (calibration, the masks, the report): the whole frame.
        private readonly PixelRect _frame = new PixelRect(0, 0, image.Shape.Width, image.Shape.Height);
        // The tile pass and its phase that is running, for the recorder; -1 outside the passes. Written only between the
        // passes' parallel loops.
        private int _pass = -1;
        private int _phase = -1;
        private int _passes;

        /// <summary>At most this many tiles of a phase at once; -1 for as many as the pool runs.</summary>
        public int TileThreads { get; set; } = -1;

        /// <summary>The order the tiles of a phase are visited in; reversed only in a test.</summary>
        public TileOrder TileOrder { get; set; } = TileOrder.Forward;

        /// <summary>Where a DEBUG build records every rectangle of the working planes it reads or writes; null for none.</summary>
        public TileAccessRecorder? Recorder { get; set; }

        /// <summary>Whether the hole sweep refills a dug core (#2449); false only in a test that shows what it does.</summary>
        public bool FillDugCores { get; set; } = true;

        /// <summary>
        /// Whether the hole sweep tests a star for a dug pixel again once it refilled it for one; true only in a test
        /// that shows the redraws the guard prevents.
        /// </summary>
        public bool RetestDugCores { get; set; }

        /// <summary>The star catalogue's stars placed on the photo; null where it is not solved or none was asked.</summary>
        public IReadOnlyList<FrameStar>? CatalogueStars { get; set; }

        /// <summary>The catalogued globular clusters on the photo; empty where none is known.</summary>
        public IReadOnlyList<GalaxyNuclei.Ellipse> Globulars { get; set; } = [];

        // The galaxies on the photo, on which what the catalogue has no star for is a part of the galaxy (CatalogueScene.FarGalaxies).
        public IReadOnlyList<GalaxyNuclei.Ellipse> Galaxies { get; set; } = [];

        /// <summary>The giants that are out of the photo already, and the photo with them; null where there was none.</summary>
        public GiantsTaken? Taken { get; init; }

        private ImmutableArray<RemovedGiant> Giants => Taken?.Giants ?? [];

        // The cover as HasLeftItsStar is handed it, made at its first use and kept: the rule is asked for every fit of
        // every star, on every tile's thread. Two threads that make it at once make two that answer alike, and either
        // may stand.
        private Func<int, int, bool>? _covered;
        private float[][] _work = Array.Empty<float[]>();
        private float[] _lum = Array.Empty<float>();
        private float[] _rms = Array.Empty<float>();
        private float[] _sky = Array.Empty<float>();
        private double _fieldScale = 1.0;
        private double _lumAlpha = lumPsf.Alpha;
        private double _beta = lumPsf.Beta;
        private RadialCorrection? _correction;
        private double[] _channelAlpha = Array.Empty<double>();
        private double[] _channelBeta = Array.Empty<double>();
        private RadialCorrection?[] _channelCorrection = Array.Empty<RadialCorrection?>();
        private float[][] _channelRms = Array.Empty<float[]>();
        // The luminance's noise for the hole tests: the sky map's spread capped by the pixels' own differences
        // (PointSourceFinder.CapByDifferenceNoise). Only a test of a core against the plate round it reads it: a dip is
        // what it asks about, which a nebula's texture never is; the flags against the smooth sky keep the map's spread,
        // which shields that texture from being taken for residual.
        private float[] _holeNoise = Array.Empty<float>();
        // The master's background texture (its sky map's spread and _holeNoise), which FittedStar.Texture reads at each
        // star and the speckle measure classes every site and null position by.
        private TextureField _texture;
        private float[] _fullScale = Array.Empty<float>();
        // How high over the photo's sky a star burns out, at the least; 0 before it is read and where the photo does not say. Never over the
        // sky map at the star: under a giant the map holds the giant itself, and a flat top 45 px in radius had no height at all over it.
        private double _burntHeight;
        private float _photoSky;
        // Whether too few stars burn out here to say how high that is, so that the catalogue is asked of every flat top.
        private bool _catalogueSaysWhatBurnsOut;
        private float[][] _original = Array.Empty<float[]>();
        private float[][]? _ceiling;

        // The field's PSF at a star's relative width: the luminance's, and each channel's at its measured FWHM ratio.
        private MoffatPsf LumPsf(double width, double beta = 0) => new MoffatPsf(_lumAlpha * width, beta > 0 ? beta : _beta);

        // Each colour channel has its own PSF, calibrated on its own plane: a refractor's red is often much wider than its
        // green (the SMC master's red star was a broad low disc beside a sharp green one), and red derived from the
        // luminance by one FWHM ratio was over-subtracted into a hole.
        private MoffatPsf ChannelPsf(int channel, double width, double beta = 0)
            => _channels == 1 ? LumPsf(width, beta)
                : _channelAlpha.Length == _channels ? new MoffatPsf(_channelAlpha[channel] * width, _channelBeta[channel])
                : new MoffatPsf(_lumAlpha * width * fwhm[channel] / fwhm[_channels], beta > 0 ? beta : _beta);

        private RadialCorrection? ChannelCorrection(int channel)
            => _channels == 1 ? _correction : _channelCorrection.Length == _channels ? _channelCorrection[channel] : _correction;

        private double ModelChannel(int channel, MoffatPsf psf, int x, int y, double cx, double cy)
            => ChannelCorrection(channel) is { } t ? t.Model(psf, x, y, cx, cy) : psf.PixelMean(x, y, cx, cy);

        // A star's FWHM over the field's: what the knot test reads, so a bright star whose wings want a lower beta is
        // judged by its core, not by how far a fixed-beta model had to widen to follow them.
        private double FwhmRatio(double width, double beta) => LumPsf(width, beta).Fwhm / LumPsf(1.0).Fwhm;

        private double BetaOf(in LinearResult r) => double.IsFinite(r.Beta) && r.Beta > 0 ? r.Beta : _beta;

        // The square of half-width r about (cx, cy) that a routine reads or writes, cut to its ground (#2378): the pixels
        // it may touch. Every read and write of the working planes made on a star's behalf goes through here or Bound.
        private PixelRect Square(in PixelRect ground, int cx, int cy, int r, bool write, [CallerMemberName] string site = "")
            => Bound(ground, PixelRect.FromLTRB(cx - r, cy - r, cx + r + 1, cy + r + 1), write, site);

        private PixelRect Bound(in PixelRect ground, PixelRect reach, bool write, [CallerMemberName] string site = "")
        {
            var touched = PixelRect.Intersect(ground, reach);
            Record(site, ground, reach, touched, write);
            return touched;
        }

        // What a DEBUG build records of it (TileAccessRecorder): the reach cut to the frame alone, which is what it asked
        // for, beside what the ground let it touch. Compiled out of Release, arguments and all.
        [Conditional("DEBUG")]
        private void Record(string site, in PixelRect ground, PixelRect reach, PixelRect touched, bool write)
            => Recorder?.Add(new TileAccess(site, _pass, _phase, ground, PixelRect.Intersect(_frame, reach), touched, write));

        // A star's model at a pixel, peak 1: the Moffat with the field's residual table added once it exists.
        private double Model(MoffatPsf psf, int x, int y, double cx, double cy)
            => _correction is { } c ? c.Model(psf, x, y, cx, cy) : psf.PixelMean(x, y, cx, cy);

        // A fit window reaches where the star falls to the noise, sized as if beta were at most 4 and never under 4
        // FWHM: a window sized from a light-winged beta holds the core alone, and the wings that would correct beta
        // are never seen.
        private double WindowRadius(double amplitude, double sigma, double width = 1.0)
        {
            var fwhmPx = LumPsf(width).Fwhm;
            var sizing = Math.Min(_beta, SizingBeta);
            var psf = new MoffatPsf(MoffatPsf.AlphaFor(fwhmPx, sizing), sizing);
            return Math.Max(psf.RadiusAtLevel(amplitude, sigma), 4.0 * fwhmPx);
        }

        // A star's own beta is kept only where it describes a star: physical, and with an FWHM a star of this field can
        // have. On an undersampled star a free beta trades a tiny core against heavy wings (252 bright stars of the
        // Centaurus A master came out "too narrow" that way); the field's beta then decides.
        private LinearResult? AcceptedBetaFit(LinearResult? fit)
            => fit is { Beta: > 1.2 and < 20.0 } r && FwhmRatio(r.Width, r.Beta) is var ratio
                && ratio >= options.MinWidthScale && ratio <= options.MaxWidthScale
                ? r
                : null;

        public StarlessPlate Run(Stopwatch sw)
        {
            var found = Calibrate();
            _photoSky = SkyFloor();
            var tops = TopsOf(found);
            _burntHeight = BurntHeight(found, tops);
            // What the star catalogue says of each source, in the order of the sources; nothing without one.
            var witness = CatalogueStars?.Where(s => !Giants.Any(g => g.Filled(s.X, s.Y))).ToArray() is { Length: > 0 } catalogued ? CatalogueWitness.Read(catalogued, found, Light, lumPsf.Fwhm, _burntHeight > 0 ? BurntOutLevel.LevelFraction * _burntHeight : double.PositiveInfinity, logger, Galaxies) : null;
            CatalogueFinding[] Ask(PointSource[] asked) => witness?.Judge(Array.ConvertAll(asked, AtItsMiddle), Light) ?? new CatalogueFinding[asked.Length];
            var said = Ask(found).ToList();
            // On a photo of few burnt-out stars the flat tops that height was read off are nebulae and soft stars. It still is no higher than
            // where stars burn out, but a nebula may reach half of it. So it is read again without the sources the catalogue has whole, and
            // says how high stars burn out only near the photo's highest top, which nothing passes. The Tarantula photo of 2025-11-01 has one
            // burnt-out star; the next four were soft ones with a catalogued star too bright, at a fortieth of its height.
            _catalogueSaysWhatBurnsOut = witness is not null
                && BurntHeight(found, tops, i => !said[i].IsNotBurntOut) < BurntOutLevel.LevelFraction * tops.Select(static t => t.Height).FirstOrDefault();
            var fits = new Fit[found.Length];
            var firstCrowded = Crowding(found);
            var giants = FindGiants(found, said);
            for (var i = 0; i < found.Length; i++)
            {
                said[i] = WhereItCounts(found[i], said[i], giants);
            }
            _starlight = ReadStarlight(found.Length, i => InsideGiant(found[i], giants) ? default
                : FitAndSubtract(found[i], null, firstCrowded[i], said[i], TileGroundAt(found[i].X, found[i].Y), Look.Read));
            TakeSpikesOut();
            RunTiled(found.Length, i => (found[i].X, found[i].Y), (i, ground) => fits[i] = InsideGiant(found[i], giants)
                ? new Fit { X = found[i].X, Y = found[i].Y, Width = 1.0, Outcome = StarFitOutcome.Merged, ChannelAmplitudes = new double[_channels], Significance = found[i].Significance, Ground = ground }
                : FitAndSubtract(found[i], null, firstCrowded[i], said[i], ground, Look.First));
            // Each that went by its own light is looked at again now that all the others are out, for the light of a neighbour that still stood was read with it:
            // beside a pair of the Running Chicken's stood a hole. And once more what then still seems to have a nebula, which may be what such a neighbour left:
            // a pair of Orion's stayed in its plate as the nebula of the star beside it. A burnt-out star beside a brighter one is looked at again too, for how
            // high it is was read in that one's light.
            for (var time = 0; time < 2; time++)
            {
                RunTiled(found.Length, i => (found[i].X, found[i].Y), (i, ground) =>
                {
                    if (time == 0 ? fits[i].Profile is not null || (fits[i] is { Outcome: StarFitOutcome.Subtracted, Saturated: true } && IsBesideABrighterOne(fits[i].X, fits[i].Y, fits[i].Amplitude))
                        : fits[i].NebulaFromPx > 0)
                    {
                        var before = fits[i];
                        AddModel(before, +1);
                        fits[i] = FitAndSubtract(found[i], null, firstCrowded[i], said[i], ground, Look.Again);
                        if (fits[i].Outcome != StarFitOutcome.Subtracted)
                        {
                            AddModel(before, -1);
                            fits[i] = before;
                        }
                    }
                });
            }
            _brightPlaces = [.. fits.Where(static f => f.Profile is not null).Select(f => (f.X, f.Y, f.NebulaFromPx > 0 ? f.NebulaFromPx : FillReach(f, Math.Max(_rms[CentreIndex(f)], 1e-12))))];
            ct.ThrowIfCancellationRequested();

            var sources = found.ToList();
            var fitList = fits.ToList();
            var secondFrom = sources.Count;
            // The matched filter merges a pair closer than about 1.5 FWHM into one peak; the fainter one shows on the
            // residual once the brighter is out. And in a crowded field the filtered plane's noise is the faint stars
            // themselves (eta Car's Milky Way: 132 against a pixel noise of 92, the filter buying nothing), so each
            // residual's floor is lower and shows stars the last one hid: found again until a pass adds under
            // FindPassStop of what the one before it added.
            var previousAdded = found.Length;
            for (var pass = 0; options.SecondPass && pass < MaxResidualPasses; pass++)
            {
                var (residualFound, _) = PointSourceFinder.Find(_lum, _width, _height, _absent, lumPsf.Fwhm, options.DetectionSigma);
                var known = sources.ToArray();
                var seen = new PointGrid(known, lumPsf.Fwhm);
                var fresh = residualFound.Where(r => !seen.AnyWithin(r.X, r.Y, lumPsf.Fwhm)).ToArray();
                var freshFits = new Fit[fresh.Length];
                var freshCrowded = Crowding(fresh, known);
                var freshSaid = Ask(fresh);
                for (var i = 0; i < fresh.Length; i++)
                {
                    freshSaid[i] = WhereItCounts(fresh[i], freshSaid[i], giants);
                }
                RunTiled(fresh.Length, i => (fresh[i].X, fresh[i].Y), (i, ground) => freshFits[i] = InsideGiant(fresh[i], giants) || IsLeftOfASpike(fresh[i], freshSaid[i])
                    ? new Fit { X = fresh[i].X, Y = fresh[i].Y, Width = 1.0, Outcome = StarFitOutcome.Merged, ChannelAmplitudes = new double[_channels], Significance = fresh[i].Significance, Ground = ground }
                    : FitAndSubtract(fresh[i], null, freshCrowded[i], freshSaid[i], ground));
                sources.AddRange(fresh);
                said.AddRange(freshSaid);
                fitList.AddRange(freshFits);
                logger?.LogDebug("ClassicalStarRemover: residual pass {Pass}: {Fresh} new sources.", pass + 1, fresh.Length);
                ct.ThrowIfCancellationRequested();
                if (fresh.Length < FindPassStop * previousAdded)
                {
                    break;
                }
                previousAdded = fresh.Length;
            }
            ct.ThrowIfCancellationRequested();

            // Then the catalogue's stars that still stand: no pass found a peak for them, or its fit went to the nebula they lie on.
            if (witness is not null)
            {
                var standing = witness.StillStanding(fitList.ConvertAll(static f => f.Outcome is StarFitOutcome.Subtracted or StarFitOutcome.Merged ? (f.X, f.Y) : ((double, double)?)null),
                        [.. fitList.Where(static f => f.Outcome == StarFitOutcome.Subtracted && f.CompanionAmplitudes is not null).Select(static f => (f.CompanionX, f.CompanionY))],
                        StandingApartFwhm * lumPsf.Fwhm, _width, _height, (x, y) => _rms[y * _width + x], (x, y) => StandingNoise * _holeNoise[y * _width + x])
                    .Where(h => !IsAbsent(h.Source.PeakX, h.Source.PeakY) && !InsideGiant(h.Source, giants)).ToArray();
                var standingFits = new Fit[standing.Length];
                RunTiled(standing.Length, i => (standing[i].Source.X, standing[i].Source.Y),
                    (i, ground) => standingFits[i] = FitAndSubtract(standing[i].Source, null, crowded: false, standing[i].Finding, ground));
                sources.AddRange(standing.Select(static h => h.Source));
                said.AddRange(standing.Select(static h => h.Finding));
                fitList.AddRange(standingFits);
                logger?.LogInformation("ClassicalStarRemover: {Count} catalogued stars still stood, {Taken} of them taken.",
                    standing.Length, standingFits.Count(static f => f.Outcome == StarFitOutcome.Subtracted));
                ct.ThrowIfCancellationRequested();
            }

            // Refinement over everything found, twice: each star back in, fitted again with every neighbour (brighter
            // or fainter, first pass or second) already out, and its crowding judged on the complete list, so the
            // brighter of a pair the filter merged learns of its companion here.
            var all = sources.ToArray();
            DropDuplicates(all, fitList);
            if (witness is not null)
            {
                LeaveTheKnots(all, fitList, said, secondFrom);
            }
            var crowded = Crowding(all);
            for (var pass = 0; pass < RefinementPasses; pass++)
            {
                RunTiled(all.Length, i => (all[i].X, all[i].Y), (i, ground) =>
                {
                    if (fitList[i].Outcome == StarFitOutcome.Subtracted && fitList[i].Profile is null)
                    {
                        // Its ground is this tile's: a source is tiled by where it was found, in every pass.
                        var before = fitList[i];
                        AddModel(before, +1);
                        var refit = FitAndSubtract(all[i], before, crowded[i], said[i], ground);
                        if (refit.Outcome == StarFitOutcome.NoFit || IsStarCalledStructure(said[i], refit.Outcome))
                        {
                            // A refit that failed is no evidence against the fit it was to improve: that one goes back
                            // (the Orion master's 700-sigma star at the frame's edge was left whole by its refinement).
                            // Nor is one that calls a star of the catalogue structure: three on M33's luminance, of 21 to 30
                            // noises, stood whole again after it (2026-12-25).
                            AddModel(before, -1);
                            refit = before;
                        }
                        fitList[i] = refit;
                    }
                    else if (fitList[i].Outcome == StarFitOutcome.NoFit)
                    {
                        // Given up beside a brighter star, which is out now: tried again.
                        fitList[i] = FitAndSubtract(all[i], null, crowded[i], said[i], ground);
                    }
                });
                ct.ThrowIfCancellationRequested();
            }

            MergeCoreFragments(all, fitList);
            var nebulae = witness is null && !fitList.Exists(static f => f.NebulaFromPx > 0) ? (BitMatrix?)null : NebulaeKept(fitList, said, secondFrom, witness is not null);
            var inpainted = BuildInpaintMask(fitList, nebulae);
            var subtracted = BuildSubtractedMask(fitList);
            var correlation = FillHoles(inpainted);
            RefreshLuminance();
            var dugCores = SweepHoles(fitList, inpainted, nebulae);
            CleanRemnants(subtracted, inpainted, nebulae);
            HoleFill.TakeIslandsOut(_work, _width, _height, inpainted, _absent, lumPsf.Fwhm, Ceiling(), ct);
            RefreshLuminance();
            MarkGiants(subtracted, inpainted);

            var stars = Describe(sources, fitList, secondFrom, inpainted, said);
            var statistics = Measure(stars, inpainted, subtracted, correlation, dugCores, sw);
            var plate = BuildPlate();
            logger?.LogInformation(
                "ClassicalStarRemover: {W}x{H}x{C}: {Found} point sources, {Subtracted} subtracted, {Knots} left as structure, inpaint {Inpaint:P2}, field width scale {Scale:F3}, {Ms} ms.",
                _width, _height, _channels, stars.Length, stars.Count(static s => s.Outcome == StarFitOutcome.Subtracted),
                stars.Count(static s => s.Outcome is StarFitOutcome.Knot or StarFitOutcome.TooNarrow), statistics.InpaintFraction,
                _fieldScale, sw.ElapsedMilliseconds);
            return new StarlessPlate(plate, subtracted, inpainted, stars, statistics, FieldProfile(), Giants.Length);
        }

        public StarlessFieldProfile MeasureFieldProfile()
        {
            Calibrate();
            return FieldProfile();
        }

        // The profile every star is subtracted with, per channel and for the luminance (StarlessFieldProfile).
        private StarlessFieldProfile FieldProfile()
        {
            static FieldChannelProfile Of(double alpha, double beta, RadialCorrection? table)
                => new FieldChannelProfile(alpha, beta, table?.ReferenceAlpha ?? alpha, table?.Table ?? ImmutableArray<float>.Empty);
            return new StarlessFieldProfile(
                [.. Enumerable.Range(0, _channels).Select(c => Of(_channelAlpha[c], _channelBeta[c], _channelCorrection[c]))],
                Of(_lumAlpha, _beta, _correction));
        }

        // Everything before the first star is fitted: the working planes, the luminance, the found sources, the sky and its
        // texture, the field's PSF and residual table, per channel and for the luminance.
        private PointSource[] Calibrate()
        {
            var n = _width * _height;
            _work = new float[_channels][];
            for (var c = 0; c < _channels; c++)
            {
                _work[c] = image.GetChannelSpan(c).ToArray();
            }
            _original = new float[_channels][];
            for (var c = 0; c < _channels; c++)
            {
                _original[c] = image.GetChannelSpan(c).ToArray();
            }
            _fullScale = new float[_channels];
            for (var c = 0; c < _channels; c++)
            {
                // With its giants: they are what shows where the photo burns out, and without them the brightest star left would pass for burnt out.
                var top = float.NegativeInfinity;
                var plane = (Taken?.From ?? image).GetChannelSpan(c);
                for (var i = 0; i < n; i++)
                {
                    if (plane[i] > top && !IsAbsent(i % _width, i / _width))
                    {
                        top = plane[i];
                    }
                }
                _fullScale[c] = top;
            }
            _lum = _channels == 1 ? _work[0] : new float[n];
            if (_channels > 1)
            {
                for (var i = 0; i < n; i++)
                {
                    _lum[i] = (_work[0][i] + _work[1][i] + _work[2][i]) / 3f;
                }
            }

            var (found, skyMap) = PointSourceFinder.Find(_lum, _width, _height, _absent, lumPsf.Fwhm, options.DetectionSigma);
            _texture = TextureField.FromSkyMap(skyMap, _lum, _width, _height, _absent, lumPsf.Fwhm);
            _rms = _texture.Spread;
            _holeNoise = _texture.Noise;
            _sky = new float[n];
            skyMap.FillBackground(_sky);
            ct.ThrowIfCancellationRequested();

            (_lumAlpha, _beta) = CalibratePlane(found, _lum, lumPsf);
            _fieldScale = _lumAlpha / lumPsf.Alpha;
            _correction = BuildRadialCorrection(found, _lum, LumPsf(1.0));
            CalibrateChannels(found);
            logger?.LogDebug("ClassicalStarRemover: radial correction from {Stars} stars, reach {Reach:F1} px.", _correction?.Stars ?? 0, _correction?.Reach ?? 0);
            return found;
        }

        // Four checkerboard phases of tiles; within a tile, the given order (the significance order). The body is handed the
        // tile's ground, and the work it does for a star reads and writes the planes there and nowhere else (#2378).
        private PixelRect TileGroundAt(float x, float y)
            => TileGround(Math.Clamp((int)(x / TileSize), 0, (_width - 1) / TileSize), Math.Clamp((int)(y / TileSize), 0, (_height - 1) / TileSize), _width, _height);

        private void RunTiled(int count, Func<int, (float X, float Y)> position, Action<int, PixelRect> body)
        {
            _pass = _passes++;
            var tilesX = (_width + TileSize - 1) / TileSize;
            var tilesY = (_height + TileSize - 1) / TileSize;
            var members = new List<int>[tilesX * tilesY];
            for (var i = 0; i < count; i++)
            {
                var (x, y) = position(i);
                var tx = Math.Clamp((int)(x / TileSize), 0, tilesX - 1);
                var ty = Math.Clamp((int)(y / TileSize), 0, tilesY - 1);
                (members[ty * tilesX + tx] ??= new List<int>()).Add(i);
            }
            for (var phase = 0; phase < 4; phase++)
            {
                ct.ThrowIfCancellationRequested();
                _phase = phase;
                var tiles = new List<int>();
                for (var ty = phase >> 1; ty < tilesY; ty += 2)
                {
                    for (var tx = phase & 1; tx < tilesX; tx += 2)
                    {
                        if (members[ty * tilesX + tx] is not null)
                        {
                            tiles.Add(ty * tilesX + tx);
                        }
                    }
                }
                if (TileOrder == TileOrder.Reversed)
                {
                    tiles.Reverse();
                }
                ParallelFor.Run(tiles.Count, TileThreads, t =>
                {
                    if (members[tiles[t]] is { } list)
                    {
                        var ground = TileGround(tiles[t] % tilesX, tiles[t] / tilesX, _width, _height);
                        foreach (var i in list)
                        {
                            body(i, ground);
                        }
                    }
                });
            }
            _pass = _phase = -1;
        }

        // The field's PSF in the model the builder subtracts with: the medians over bright, unsaturated, isolated stars of
        // a width and a beta fitted together, before anything is subtracted. The stacked profile only seeds it: measured
        // on pixel samples with alpha tied to its half-maximum crossing, it read beta 4.0 off a field rendered at 3.0, and
        // a beta that wrong leaves every bright star a ring.
        private (double Alpha, double Beta) CalibratePlane(PointSource[] found, float[] plane, MoffatPsf seed)
        {
            var isolation = 3.0 * lumPsf.Fwhm;
            var grid = new PointGrid(found, isolation);
            var picks = new List<PointSource>();
            for (var k = 0; k < found.Length && picks.Count < 300; k++)
            {
                var s = found[k];
                if (s.Significance is >= 30f and <= 1000f && !IsSaturated(s, out _, _frame) && !grid.AnyWithin(s.X, s.Y, isolation, except: k))
                {
                    picks.Add(s);
                }
            }
            if (picks.Count < 10)
            {
                return (seed.Alpha, seed.Beta);
            }
            var scales = new double[picks.Count];
            var betas = new double[picks.Count];
            ParallelFor.Run(picks.Count, i =>
            {
                var s = picks[i];
                var window = CutWindow(s, 1.5 * WindowRadius(s.Peak, Math.Max(_rms[s.PeakY * _width + s.PeakX], 1e-12)), double.PositiveInfinity, _frame, plane: plane);
                // Nothing is subtracted yet, so a window wide enough to see the wings also holds its neighbours' light:
                // pixels within 2 FWHM of any other source take no part (with them a field rendered at beta 3.0 read 3.31).
                if (window is { } cw)
                {
                    var self = Array.IndexOf(found, s);
                    for (var p = 0; p < cw.Weights.Length; p++)
                    {
                        if (cw.Weights[p] > 0 && grid.AnyWithin(cw.Xs[p], cw.Ys[p], 2.0 * lumPsf.Fwhm, except: self))
                        {
                            cw.Weights[p] = 0;
                        }
                    }
                }
                var fitted = window is { } w ? FitNonlinear(w, seed.Alpha, seed.Beta, s.X, s.Y, fitBeta: true) : null;
                (scales[i], betas[i]) = fitted is { } r ? (r.Width, r.Beta) : (double.NaN, double.NaN);
            });
            var good = Enumerable.Range(0, picks.Count)
                .Where(i => double.IsFinite(scales[i]) && scales[i] is > 0.3 and < 3.0 && betas[i] is > 1.0 and < 25.0)
                .ToArray();
            if (good.Length < 10)
            {
                return (seed.Alpha, seed.Beta);
            }
            var scale = good.Select(i => scales[i]).OrderBy(static v => v).ElementAt(good.Length / 2);
            var beta = good.Select(i => betas[i]).OrderBy(static v => v).ElementAt(good.Length / 2);
            logger?.LogDebug("ClassicalStarRemover: field PSF from {Stars} stars: width scale {Scale:F3}, beta {Beta:F2} (seed {Seed:F2}).",
                good.Length, scale, beta, seed.Beta);
            return (seed.Alpha * scale, beta);
        }

        // The field's residual table: bright, unsaturated, isolated stars fitted at the field's Moffat (their own centre and
        // width), each pixel's departure from it over the star's amplitude, against a sky read beyond the table's reach so
        // a halo the fit's sky would absorb is counted; pixels near any other source take no part.
        private RadialCorrection? BuildRadialCorrection(PointSource[] found, float[] plane, MoffatPsf field)
        {
            var fwhmPx = field.Fwhm;
            var reach = Math.Min(40.0, 10.0 * fwhmPx);
            var isolation = 3.0 * fwhmPx;
            var grid = new PointGrid(found, isolation);
            var picks = new List<int>();
            for (var k = 0; k < found.Length && picks.Count < 400; k++)
            {
                var s = found[k];
                if (s.Significance is >= 50f and <= 3000f && !IsSaturated(s, out _, _frame) && !grid.AnyWithin(s.X, s.Y, isolation, except: k))
                {
                    picks.Add(k);
                }
            }
            var perStar = new List<(float Distance, float Residual)>?[picks.Count];
            ParallelFor.Run(picks.Count, i =>
            {
                var k = picks[i];
                var s = found[k];
                if (CutWindow(s, reach + 8.0, double.PositiveInfinity, _frame, plane: plane) is not { } window)
                {
                    return;
                }
                for (var p = 0; p < window.Weights.Length; p++)
                {
                    if (window.Weights[p] > 0 && grid.AnyWithin(window.Xs[p], window.Ys[p], 2.0 * fwhmPx, except: k))
                    {
                        window.Weights[p] = 0;
                    }
                }
                if (FitNonlinear(window, field.Alpha, field.Beta, s.X, s.Y, fitBeta: false) is not { Amplitude: > 0 } fit
                    || fit.Width is < 0.7 or > 1.4)
                {
                    return;
                }
                var skyValues = new List<double>();
                for (var p = 0; p < window.Weights.Length; p++)
                {
                    var d = Math.Sqrt((window.Xs[p] - fit.X) * (window.Xs[p] - fit.X) + (window.Ys[p] - fit.Y) * (window.Ys[p] - fit.Y));
                    if (window.Weights[p] > 0 && d >= reach && d <= reach + 8.0)
                    {
                        skyValues.Add(window.Values[p]);
                    }
                }
                if (skyValues.Count < 30)
                {
                    return;
                }
                var sky = StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(skyValues), skyValues.Count / 2);
                var psf = field.Scaled(fit.Width);
                var samples = new List<(float, float)>();
                for (var p = 0; p < window.Weights.Length; p++)
                {
                    var d = Math.Sqrt((window.Xs[p] - fit.X) * (window.Xs[p] - fit.X) + (window.Ys[p] - fit.Y) * (window.Ys[p] - fit.Y));
                    if (window.Weights[p] > 0 && d < reach)
                    {
                        var model = psf.PixelMean(window.Xs[p], window.Ys[p], fit.X, fit.Y);
                        samples.Add(((float)(d / fit.Width), (float)((window.Values[p] - sky - fit.Amplitude * model) / fit.Amplitude)));
                    }
                }
                perStar[i] = samples;
            });
            var pooled = new List<(float Distance, float Residual)>();
            var stars = 0;
            foreach (var list in perStar)
            {
                if (list is { Count: > 0 })
                {
                    pooled.AddRange(list);
                    stars++;
                }
            }
            return RadialCorrection.Build(pooled, reach, field.Alpha, stars);
        }

        // What the catalogue has no star for stays where it would have one, or on a galaxy (CatalogueFinding.IsSurelyNoStar), and where it does not go deep enough to say so, if it
        // is rather a knot of the nebula it lies on (NebulaKnots, #2933). All of them go back in first and are asked before any goes out again: a ridge had been
        // taken out as a row of stars, and each of them passes for one once the others are out. What a brighter star left of itself is not asked, nor where the
        // catalogue has a tenth of the light: R136, the cluster in the Tarantula's middle, stands ten times as high as the nebula round it, and the catalogue has
        // some of its stars and not the light of all. Nor in a globular cluster, too crowded for any catalogue: of the core of Omega Centauri two stars in three
        // stayed. Nor is one of more than MostNoisesAsked. One that no form fitted would be tried once more in the refinement, so it is asked too.
        private void LeaveTheKnots(PointSource[] sources, List<Fit> fits, List<CatalogueFinding> said, int secondFrom)
        {
            double noise = PlainNoise();
            var on = new Dictionary<int, double>();
            for (var i = 0; i < fits.Count; i++)
            {
                if (!said[i].IsWithoutLight || sources[i].Significance > (said[i].IsInGalaxy ? MostNoisesAskedInAGalaxy : MostNoisesAsked) || fits[i] is not { Saturated: false, Profile: null, Outcome: StarFitOutcome.Subtracted or StarFitOutcome.NoFit }
                    || (i >= secondFrom && IsLeftOfAStar(fits[i], fits)) || Globulars.Any(g => GalaxyNuclei.Inside(g, sources[i].X, sources[i].Y)))
                {
                    continue;
                }
                var ground = (_sky[(sources[i].PeakY * _width) + sources[i].PeakX] - DarkestNear(sources[i].PeakX, sources[i].PeakY)) / noise;
                if (said[i].IsSurelyNoStar || ground >= NebulaKnots.FromGround)
                {
                    on[i] = ground;
                }
            }
            var asked = on.Keys.Order().ToArray();
            if (asked.Length == 0)
            {
                return;
            }
            var stays = new bool[asked.Length];
            (float X, float Y) At(int k) => (sources[asked[k]].X, sources[asked[k]].Y);
            void Move(int k, int sign)
            {
                if (fits[asked[k]] is { Outcome: StarFitOutcome.Subtracted } f)
                {
                    AddModel(f, sign);
                }
            }
            RunTiled(asked.Length, At, (k, _) => Move(k, +1));
            RunTiled(asked.Length, At, (k, ground) =>
            {
                var f = fits[asked[k]];
                var (x, y) = f.Outcome == StarFitOutcome.Subtracted ? (f.X, f.Y) : At(k);
                stays[k] = said[asked[k]].IsSurelyNoStar || NebulaKnots.IsKnot(on[asked[k]], SidesOf(x, y, ground).OverTheHighest);
            });
            RunTiled(asked.Length, At, (k, _) =>
            {
                if (!stays[k])
                {
                    Move(k, -1);
                }
            });
            for (var k = 0; k < asked.Length; k++)
            {
                if (stays[k])
                {
                    // Left as structure a star wide, which the clean-up keeps its hands off (NebulaeKept).
                    var f = fits[asked[k]];
                    (f.Outcome, f.StructureWidth) = (StarFitOutcome.Knot, Math.Max(1.0, f.StructureWidth));
                    fits[asked[k]] = f;
                }
            }
            logger?.LogInformation("ClassicalStarRemover: {Sure} small sources stay that the catalogue would have a star for, and {Knots} of {Count} others on bright nebula as knots of it.",
                asked.Count(i => said[i].IsSurelyNoStar), stays.Where((stay, k) => stay && !said[asked[k]].IsSurelyNoStar).Count(), asked.Count(i => !said[i].IsSurelyNoStar));
        }

        // A source within half a pixel of an earlier one is that source found twice (a pass boundary, a plateau): merged,
        // its model put back if it had been subtracted, so no star is taken out twice.
        private void DropDuplicates(PointSource[] sources, List<Fit> fits)
        {
            var grid = new PointGrid(sources, 2.0);
            for (var i = 0; i < sources.Length; i++)
            {
                var earlier = false;
                grid.ForEachWithin(sources[i].X, sources[i].Y, 0.5, j => earlier |= j < i && fits[j].Outcome != StarFitOutcome.Merged);
                // The catalogue's own star stands apart from every star taken: what was found at its place is the nebula it lies on.
                if (!earlier || fits[i].FromCatalogue)
                {
                    continue;
                }
                var f = fits[i];
                if (f.Outcome == StarFitOutcome.Subtracted)
                {
                    AddModel(f, +1);
                }
                f.Outcome = StarFitOutcome.Merged;
                fits[i] = f;
            }
        }

        private void CalibrateChannels(PointSource[] found)
        {
            _channelAlpha = new double[_channels];
            _channelBeta = new double[_channels];
            _channelCorrection = new RadialCorrection?[_channels];
            if (_channels == 1)
            {
                _channelAlpha[0] = _lumAlpha;
                _channelBeta[0] = _beta;
                _channelCorrection[0] = _correction;
                return;
            }
            for (var c = 0; c < _channels; c++)
            {
                var seed = new MoffatPsf(_lumAlpha * fwhm[c] / fwhm[_channels], _beta);
                (_channelAlpha[c], _channelBeta[c]) = CalibratePlane(found, _work[c], seed);
                var field = new MoffatPsf(_channelAlpha[c], _channelBeta[c]);
                _channelCorrection[c] = BuildRadialCorrection(found, _work[c], field);
                logger?.LogDebug("ClassicalStarRemover: channel {Channel}: FWHM {Fwhm:F2} px, beta {Beta:F2}, table from {Stars} stars.",
                    c, field.Fwhm, field.Beta, _channelCorrection[c]?.Stars ?? 0);
            }
        }

        // How far from its peak a source's flat top is looked for.
        private int PlateauReach => Math.Max(2, (int)Math.Ceiling(lumPsf.Fwhm));

        private double PlateauOf(in PixelRect box)
        {
            var peak = double.NegativeInfinity;
            for (var y = box.Top; y < box.Bottom; y++)
            {
                for (var x = box.Left; x < box.Right; x++)
                {
                    // Not Math.Max: one NaN of the absent canvas beside a star at the frame's edge made its plateau NaN,
                    // its saturation cut NaN and its every window empty, and a 700-sigma star of the Orion master was left.
                    var v = _lum[y * _width + x];
                    if (v > peak)
                    {
                        peak = v;
                    }
                }
            }
            return peak;
        }

        private bool IsSaturated(PointSource s, out double plateau, in PixelRect ground)
        {
            var box = Square(ground, s.PeakX, s.PeakY, PlateauReach, write: false);
            var peak = PlateauOf(box);
            plateau = peak;
            if (s.Significance < 50f)
            {
                return false;
            }
            var sky = _sky[s.PeakY * _width + s.PeakX];
            var near = peak - 0.02 * (peak - sky);
            var count = 0;
            for (var y = box.Top; y < box.Bottom; y++)
            {
                for (var x = box.Left; x < box.Right; x++)
                {
                    if (_lum[y * _width + x] >= near)
                    {
                        count++;
                    }
                }
            }
            return count >= 5 || NearFullScale(box);
        }

        // A core within FullScaleFraction of its channel's brightest pixel is at the master's clip level whatever its
        // shape: a clipped star stacked over sub-pixel shifts has a rounded top, no flat one (9 Sgr in the Lagoon master,
        // 0.98 against a full scale of 0.99, was fitted unsaturated at 1.61 times the field's width and left as a knot).
        // The box is IsSaturated's, already cut to the star's ground.
        private bool NearFullScale(in PixelRect box)
        {
            for (var c = 0; c < _channels; c++)
            {
                var plane = _work[c];
                var level = FullScaleFraction * _fullScale[c];
                if (!(level > 0))
                {
                    continue;
                }
                for (var y = box.Top; y < box.Bottom; y++)
                {
                    for (var x = box.Left; x < box.Right; x++)
                    {
                        if (plane[y * _width + x] >= level)
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        // The sources bright enough to be asked for their tops, by their place in found, and the giants that were taken out before (-1), each with
        // its top's height over the photo's sky: the highest first.
        private (int Index, double Height)[] TopsOf(PointSource[] found) =>
            [.. Enumerable.Range(0, found.Length).Where(i => found[i].Significance >= 50f)
                .Select(i => (Index: i, Height: PlateauOf(Square(_frame, found[i].PeakX, found[i].PeakY, PlateauReach, write: false)) - _photoSky))
                .Concat(Giants.Select(g => (Index: -1, Height: TopsOf(g).Average() - _photoSky)))
                .OrderByDescending(static t => t.Height)];

        // The light of a giant's burnt middle in each colour, sky and all.
        private double[] TopsOf(RemovedGiant giant) => Taken is not { From: var photo } ? []
            : [.. Enumerable.Range(0, _channels).Select(c => InjectionPopulation.CoreMax(photo.GetChannelSpan(c), _width, _height, giant.X, giant.Y, Math.Max(giant.BurntPx, 1.0)))];

        // How high over the photo's sky a star burns out (0 where it does not say): the BurntOutLevel.LevelRank-th
        // highest of the sources flagged as burnt out, the rule the drawn stars are held to (#1241). Read from the highest down,
        // so only a few are asked.
        private double BurntHeight(PointSource[] found, (int Index, double Height)[] tops, Func<int, bool>? counts = null)
        {
            var flagged = 0;
            foreach (var (index, height) in tops)
            {
                if ((index < 0 || (counts?.Invoke(index) != false && LooksBurnt(found[index], _frame, out _, out _))) && ++flagged == BurntOutLevel.LevelRank)
                {
                    return height;
                }
            }
            return 0.0;
        }

        // A source flagged as a burnt-out star by its form: a flat top, or a core lower than its own wings say.
        private bool LooksBurnt(PointSource s, in PixelRect ground, out double plateau, out bool flat)
        {
            flat = IsSaturated(s, out plateau, ground);
            if (flat)
            {
                return true;
            }
            var index = s.PeakY * _width + s.PeakX;
            return s.Significance >= options.BetaFitSigma && CoreIsCompressed(s, Math.Max(_rms[index], 1e-12), _sky[index], plateau, ground);
        }

        // The light just past a star's own on the eight sides of a place, a star as wide as the finder has it.
        private SourceSides SidesOf(double x, double y, in PixelRect ground)
            => SourceSides.At(_lum, _width, _absent, Square(ground, (int)Math.Round(x), (int)Math.Round(y), SourceSides.Reach(lumPsf.Fwhm), write: false), x, y, lumPsf.Fwhm);

        // How much of its height a source has of its own, over the middle one of its eight sides: the finder weighs it against the sky of a block of the photo.
        // Beside a step in a stack's frame count that sky is far too dark, and every peak of the noise on the bright side was a star: 893 of them in 8 px along the
        // edge of an Orion photo, where 8 px elsewhere hold 9 (#2936). 96 to 100 in 100 of those have less than half of their height of their own, and of the
        // catalogued stars of 5 to 12 noises one in a hundred at most.
        private double OwnShare(PointSource s, double x, double y, in PixelRect ground)
        {
            var sides = SidesOf(x, y, ground);
            return sides.Own / Math.Max(sides.Top - _sky[(s.PeakY * _width) + s.PeakX], 1e-12);
        }

        // Whether a place stands as high as the photo's burnt-out stars do. Where the catalogue then has a good deal more light than the photo shows, a star's top was
        // cut off there. Its form alone does not say so on the brightest nebula: the noise that a source is weighed in is that nebula's own structure, and under 50 of
        // it no source is asked for a flat top; and stacked, a burnt-out top varies by a few percent. Theta2 Orionis A and B, at 18 and 47 of those noises, and
        // Herschel 36 beside the Lagoon's Hourglass, at 32, stood in the truth plates for it, and a star at 49 left a ring (#2934).
        private bool StandsWhereStarsBurnOut(PointSource s, in PixelRect ground, out double top)
        {
            top = PlateauOf(Square(ground, s.PeakX, s.PeakY, 1, write: false));
            return _burntHeight > 0 && !_catalogueSaysWhatBurnsOut && top - _photoSky >= CutOffShare * _burntHeight;
        }

        // Where the catalogue is asked about a source: the middle of a flat top, whose brightest pixel may lie anywhere on it (9 px from
        // Alnitak's own middle), and the star is looked for within a few pixels.
        private PointSource AtItsMiddle(PointSource s) =>
            IsSaturated(s, out var plateau, _frame) && PlateauCentre(s, plateau, _sky[s.PeakY * _width + s.PeakX], _frame) is var middle
                ? s with { X = (float)middle.X, Y = (float)middle.Y }
                : s;

        // A source's light over its sky, on the finder's own scale.
        private double Light(PointSource s) => s.Significance * (double)_rms[s.PeakY * _width + s.PeakX];

        // A top this far under the height at which the photo's stars burn out is no burnt-out star's, and where the photo does not say how
        // high that is, neither is one the catalogue has whole. Nor is one that is not even flat, where the catalogue has no light: a core
        // lower than its own wings say is a galaxy's as well. M105 and NGC 3384 were gone from the plate of the Leo photo of 2022-03-26 for it,
        // halo and all, and of the 195 spots the plates of 2026-10-12 took as burnt out with next to no light in the catalogue, 3 are flat. The
        // source may still be a star, a soft one or a close pair, so it is only asked for its width (FreeWidthFit) before it is taken for one.
        private bool IsNoBurntTop(double top, bool flat, CatalogueFinding catalogue) =>
            top - _photoSky < BurntOutLevel.LevelFraction * _burntHeight
            || (!flat && catalogue.IsWithoutLight)
            || (_catalogueSaysWhatBurnsOut && catalogue.IsNotBurntOut);

        // A flat-topped source fitted as an unsaturated one is: its core in the window and its width free, the field's beta.
        // Null where no fit holds, and then nothing is said about its width.
        private LinearResult? FreeWidthFit(PointSource s, double x, double y, double height, double sigma, in PixelRect ground)
        {
            var radius = WindowRadius(height, sigma);
            LinearResult? result = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (CutWindow(s, radius, double.PositiveInfinity, ground, x, y) is not { } window
                    || FitNonlinear(window, _lumAlpha, _beta, x, y, fitBeta: false, corr: _correction) is not { } r || !(r.Amplitude > 0))
                {
                    return result;
                }
                result = r;
                var wanted = WindowRadius(r.Amplitude, sigma, r.Width);
                if (wanted <= radius * 1.3 || radius >= MaxFitRadius)
                {
                    break;
                }
                radius = wanted;
            }
            return result;
        }

        // A source with another within 2.5 FWHM: subtracted at the field's width, so it cannot widen to take its neighbour.
        private bool[] Crowding(PointSource[] sources, PointSource[]? others = null)
        {
            var radius = 2.5 * lumPsf.Fwhm;
            var own = new PointGrid(sources, radius);
            var theirs = others is { Length: > 0 } o ? new PointGrid(o, radius) : null;
            var crowded = new bool[sources.Length];
            for (var k = 0; k < sources.Length; k++)
            {
                crowded[k] = own.AnyWithin(sources[k].X, sources[k].Y, radius, except: k)
                    || theirs is { } t && t.AnyWithin(sources[k].X, sources[k].Y, radius);
            }
            return crowded;
        }

        // Everything it reads and writes of the working planes is on its tile's ground (#2378), which the fit keeps.
        private Fit FitAndSubtract(PointSource s, Fit? previous, bool crowded, CatalogueFinding catalogue, in PixelRect ground, Look look = Look.Later)
        {
            var fit = new Fit { X = s.X, Y = s.Y, Width = 1.0, Outcome = StarFitOutcome.NoFit, ChannelAmplitudes = new double[_channels], Significance = s.Significance, Ground = ground, Look = look };
            var index = s.PeakY * _width + s.PeakX;
            var sigma = Math.Max(_rms[index], 1e-12);
            var sky = _sky[index];
            if (catalogue.IsStanding)
            {
                return TakeStanding(s, fit, catalogue, sigma, ground);
            }
            if (catalogue.IsNoiseOfItsRow)
            {
                fit.StructureWidth = 1.0;
                return fit;
            }
            fit.Saturated = LooksBurnt(s, ground, out var plateau, out var flat);
            fit.Plateau = plateau;
            if (!fit.Saturated && catalogue.Word is not CatalogueWord.NoStar && catalogue.Share >= CatalogueWitness.BurntOutShare && StandsWhereStarsBurnOut(s, ground, out _))
            {
                // On the flank of a burnt-out star and not at its place: that star still stands, and is taken where the catalogue has it (TakeStanding).
                if (catalogue.Word is CatalogueWord.Silent)
                {
                    return fit;
                }
                fit.Saturated = true;
            }
            // The widest a star may be here. Where the catalogue goes deeper than this source is bright and has no star for it, it is
            // held to a star's own width: catalogues lack a few stars, and those are as narrow as the others.
            var maxWidth = catalogue.Word is CatalogueWord.NoStar ? options.MaxWidthScaleWithoutStar : options.MaxWidthScale;
            // A small bright nebula has a flat top too, and as a burnt-out star it is fitted at the field's width, never asked for its
            // own, taken whole and filled: the Ghost Head beside the Tarantula was gone from its plate, at a fifth of the height its
            // photo's stars burn out at, as were 71 of the 176 catalogued nebulae the plates of 2026-10-12 had lost (measured
            // 2026-12-23). So such a top that is wider than a star is judged as any other source is.
            if (fit.Saturated && IsNoBurntTop(plateau, flat, catalogue)
                && PlateauCentre(s, plateau, sky, ground) is var top
                && FreeWidthFit(s, top.X, top.Y, plateau - sky, sigma, ground) is { } free && FwhmRatio(free.Width, BetaOf(free)) > maxWidth)
            {
                fit.Saturated = false;
            }
            if (look == Look.Read && !fit.Saturated)
            {
                return fit;
            }

            // A saturated star's centre is its plateau's: on a flat top the finder's maximum lands wherever ties fall in
            // raster order, 4.9 px from Antares' centre and 9 px from Alnitak's, and a fit that found the true centre was
            // given up as having wandered. Its drift allowance is the plateau's radius.
            var (refX, refY, drift, extent) = fit.Saturated ? PlateauCentre(s, plateau, sky, ground) : (s.X, s.Y, 2.0, 0.0);
            var coreRadius = Math.Max(Math.Max(drift - 1.0, 1.0), extent);
            if (fit.Saturated && previous is null && drift - 1.0 >= GiantPlateauRadius)
            {
                return SubtractProfile(fit, refX, refY, coreRadius, QuietSigma(refX, refY, sigma));
            }
            var startX = previous?.X ?? refX;
            var startY = previous?.Y ?? refY;
            var amplitude = previous?.Amplitude ?? (fit.Saturated ? 4.0 * (plateau - sky) : Math.Max(s.Peak, sigma));
            var radius = WindowRadius(amplitude, sigma);
            if (fit.Saturated)
            {
                radius = Math.Max(radius, 4.0 * lumPsf.Fwhm + 3.0 * Math.Sqrt(CountPlateau(s, plateau, sky, ground) / Math.PI));
            }
            var saturationCut = fit.Saturated ? sky + 0.7 * (plateau - sky) : double.PositiveInfinity;

            LinearResult? result = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (CutWindow(s, radius, saturationCut, ground, startX, startY) is not { } window)
                {
                    return fit;
                }
                // A saturated star is fitted at the field's width: with its core excluded only the wings are left, and
                // far from the centre a Moffat is a power law in r, so width and amplitude trade freely (a free width
                // ran to 0.03 of the field's with an amplitude of 5e9). It has the field's PSF; only its centre and
                // amplitude are read from the wings.
                // From BetaFitSigma up a star's own beta is fitted too: a bright star's wings (halo, scatter, its
                // spikes) are wider than the field's mean profile, and at a fixed beta the fit can only follow them by
                // widening the core, which called an 11,833-sigma star a knot at 1.72 times the field's width.
                result = fit.Saturated
                    ? FitNonlinear(window, _lumAlpha, _beta, startX, startY, fitBeta: false, fitWidth: false, corr: _correction)
                    : s.Significance >= options.BetaFitSigma && _correction is null
                        ? AcceptedBetaFit(FitNonlinear(window, _lumAlpha, _beta, startX, startY, fitBeta: true))
                            ?? FitNonlinear(window, _lumAlpha, _beta, startX, startY, fitBeta: false)
                        : s.Significance >= options.NonlinearFitSigma
                            ? FitNonlinear(window, _lumAlpha, _beta, startX, startY, fitBeta: false, corr: _correction)
                            : FitOnGrid(window, _lumAlpha, _beta, startX, startY, out _, _correction);
                if (result is not { } r || !(r.Amplitude > 0))
                {
                    // A big star's light is mostly halo no field Moffat describes, and the wing fit's sky takes it.
                    return fit.Saturated && previous is null ? SubtractProfile(fit, refX, refY, coreRadius, QuietSigma(refX, refY, sigma)) : fit;
                }
                if (HasLeftItsStar(r.X, r.Y, refX, refY, drift, fit.Saturated))
                {
                    // A fit this far from its star is not that star's. It is refused here and never followed: the next
                    // window would be cut where it ran to, about another star (#2352: on a 919-star field two sources on
                    // saturated stars' rims ran 328 and 364 px on their first fit, and before every tile's work was held
                    // to its ground, #2378, their second fits read what a tile beside was writing and the refused row
                    // that came of it differed from run to run). None of its numbers is taken: the row says where the
                    // star was found and that it has no fit.
                    // NO TEST REACHES THE SATURATED ARM of the line below (#2374). No saturated star's first fit left
                    // its star on any field of ClassicalStarRemoverTests, nor on three real masters of 148,008 sources
                    // (two ringed composites and a ringless drizzle), counted with this branch made to count and go
                    // on. The count was taken at the rule a saturated star is held by now, its centre itself: that
                    // was every star's rule when it was taken (#2363), before #2374 gave an unsaturated star another,
                    // and what it answers for a saturated one is pinned off this path, by HasLeftItsStar's own rows.
                    // Where one did, the answer would be the profile that the drift test below gives after a
                    // second fit; what this arm saves is that second fit's window.
                    return fit.Saturated && previous is null ? SubtractProfile(fit, refX, refY, coreRadius, QuietSigma(refX, refY, sigma)) : fit;
                }
                var wanted = WindowRadius(r.Amplitude, sigma, r.Width);
                if (wanted <= radius * 1.3 || radius >= MaxFitRadius)
                {
                    break;
                }
                radius = wanted;
                startX = r.X;
                startY = r.Y;
            }
            if (result is not { } final)
            {
                return fit;
            }

            fit.X = final.X;
            fit.Y = final.Y;
            fit.Width = final.Width;
            fit.Beta = BetaOf(final);
            fit.Amplitude = final.Amplitude;
            fit.Sky = final.Sky;
            fit.SkyX = final.SkyX;
            fit.SkyY = final.SkyY;
            fit.WindowX = final.WindowX;
            fit.WindowY = final.WindowY;
            fit.FitRadius = final.Radius;
            var ratio = FwhmRatio(final.Width, fit.Beta);
            // Kept whatever becomes of the fit, also where it slid off the place it was asked about: it is of a light wider than a star.
            if (ratio > maxWidth)
            {
                fit.StructureWidth = ratio;
            }

            if ((Math.Abs(final.X - refX) > drift || Math.Abs(final.Y - refY) > drift) && !OffCanvas(final.X, final.Y))
            {
                // A saturated star's wing fit pulled off its plateau by a bright neighbour: its symmetric profile is blind
                // to one neighbour (the second-lowest of eight sectors), where the fit was not (a 6,383-sigma star of the
                // Horsehead master, 10 px from an 820-sigma one, was left whole).
                return fit.Saturated && previous is null ? SubtractProfile(fit, refX, refY, coreRadius, QuietSigma(refX, refY, sigma)) : fit;
            }
            var isBright = fit.Saturated && look != Look.Later && final.Amplitude >= OwnLightSigma * sigma && (look == Look.Read || _starlight is not null);
            if (look == Look.Read && !isBright)
            {
                return fit;
            }
            // A wing fit whose sky is far from the level just past its window has light the field's Moffat cannot
            // hold: a halo it took by lowering its sky and raising its peak (the Horsehead master's 4,933-sigma star,
            // its sky 1,100 below that level at 2e6 for a 65,000 plateau, left a blob and four over-subtracted lobes).
            // The ring, not the background map at the star: a bright star raises the map under itself, and against
            // it an Orion star with no halo at all read as having one. Or it has a nebula, which the photo's other stars tell (HeldToTheOthers).
            var hasMore = fit.Saturated
                && Math.Abs(final.SkyAt((int)Math.Round(final.X), (int)Math.Round(final.Y)) - AnnulusMedian(final.X, final.Y, final.Radius, final.Radius + 6.0, ground)) > HaloSkySigma * sigma;
            if (isBright || hasMore)
            {
                fit.Heights = HeightsOf(s, final, fit.Beta, saturationCut, ground);
                fit.HeightsHold = !hasMore;
                if (hasMore || fit.Heights is not null)
                {
                    return SubtractProfile(fit, refX, refY, coreRadius, QuietSigma(refX, refY, sigma));
                }
            }
            if (look == Look.Read)
            {
                return fit;
            }
            if (ratio > maxWidth)
            {
                // Before a wide source is left as structure: a pair the matched filter merged into one peak is two stars
                // at the field's width (the two brightest "knots" of the Centaurus A master, 672 and 402 sigma at 1.63
                // and 1.61 times the field's width, are doubles 3 px apart).
                if (!fit.Saturated && catalogue.Word is not CatalogueWord.NoStar && s.Significance >= options.NonlinearFitSigma && FitPair(s, final, sigma, ground) is { } pair)
                {
                    return pair;
                }
                // More of them than two, by the catalogue: all of the light goes at the width it has. Star by star they left a third of it
                // standing. A star on a nebula stays with it here, and is taken at its own place once the photo has been searched (TakeStanding).
                if (!fit.Saturated && IsGroup(catalogue, ratio))
                {
                    return TakeFitted(s, fit, final, share: 1.0, saturationCut, sigma, ground);
                }
                fit.Outcome = StarFitOutcome.Knot;
                return fit;
            }
            // Narrower than a star is a hot pixel, unless the catalogue has a star there of about its light and the fit holds that light: on an
            // undersampled photo a small star is hardly more than a pixel. What a pair leaves where its second star was is narrow too, and holds
            // next to nothing.
            if (ratio < options.MinWidthScale
                && !(catalogue.IsOnlyStars && catalogue.IsNotBurntOut && !fit.Saturated && HoldsItsLight(s, final.Amplitude, ratio)))
            {
                fit.Outcome = StarFitOutcome.TooNarrow;
                return fit;
            }
            if (!fit.Saturated)
            {
                if (catalogue.Word is not CatalogueWord.Star && OwnShare(s, final.X, final.Y, ground) < LeastOwnShare)
                {
                    // Given up, not judged: in a crowd its neighbours' light is round it still, and with them out it is asked once more.
                    (fit.Outcome, fit.StructureWidth) = (StarFitOutcome.NoFit, 1.0);
                    return fit;
                }
                var px = (int)Math.Round(final.X);
                var py = (int)Math.Round(final.Y);
                if (!Square(ground, px, py, 0, write: false).IsEmpty)
                {
                    var observed = _lum[py * _width + px] - final.SkyAt(px, py);
                    var modelled = final.Amplitude * Model(LumPsf(final.Width, fit.Beta), px, py, final.X, final.Y);
                    if (observed > 0 && modelled < options.MinPeakExplained * observed)
                    {
                        fit.Outcome = StarFitOutcome.Knot;
                        return fit;
                    }
                }
            }

            // A crowded star is classified at its free width but subtracted at the field's: a free width lets the
            // brighter of a close pair widen and take part of its companion (1.30 times the field's and 86 percent of
            // the amplitude, on a pair 1.33 FWHM apart, before this).
            if (crowded && CutWindow(s, final.Radius, saturationCut, ground, final.X, final.Y) is { } crowdedWindow)
            {
                var fixedWidth = s.Significance >= options.NonlinearFitSigma || fit.Saturated
                    ? FitNonlinear(crowdedWindow, _lumAlpha, _beta, final.X, final.Y, fitBeta: false, fitWidth: false, corr: _correction)
                    : SolveLinear(crowdedWindow, LumPsf(1.0), final.X, final.Y, _correction);
                if (fixedWidth is { } fw && fw.Amplitude > 0 && (Math.Abs(fw.X - refX) <= drift && Math.Abs(fw.Y - refY) <= drift || OffCanvas(fw.X, fw.Y)))
                {
                    final = fw with { Width = 1.0, Beta = _beta };
                    fit.X = final.X;
                    fit.Y = final.Y;
                    fit.Width = 1.0;
                    fit.Beta = _beta;
                    fit.Amplitude = final.Amplitude;
                    fit.Sky = final.Sky;
                    fit.SkyX = final.SkyX;
                    fit.SkyY = final.SkyY;
                    fit.WindowX = final.WindowX;
                    fit.WindowY = final.WindowY;
                }
            }
            return TakeFitted(s, fit, final, share: 1.0, saturationCut, sigma, ground);
        }

        // Whether a fit holds a fair part of the light its source was found by. The finder's filter is as wide as a star, so a star of another
        // width, in stars, shows in it at 2w^2 / (1 + w^2) of its height. Of the 576 small stars of the wide Carina photo of 2025-01-14, 561
        // held half or more; what a pair leaves holds a tenth or less.
        private bool HoldsItsLight(PointSource s, double amplitude, double width)
            => amplitude * 2.0 * width * width / (1.0 + width * width) >= CatalogueWitness.ExplainedShare * Light(s);

        // Stars too close together to part. Of a light wider than MaxGroupWidth they would have shown as peaks of their own, so what else is
        // there stays, whatever stars lie on it.
        private static bool IsGroup(CatalogueFinding catalogue, double width) => catalogue.IsOnlyStars && width <= MaxGroupWidth;

        // A catalogued star that still stands. Its place and its form are known, so only its height is fitted, over a sky no wider than the star
        // (StandingHeight). The place is fitted only where the solution does not give it: on a nebula the fit slides uphill
        // (the star in Pismis 24's knot by 0.4 px, which left a grey dot of it). One that is burnt out shows its height in its wings alone, and its top is filled.
        private Fit TakeStanding(PointSource s, Fit fit, CatalogueFinding star, double sigma, in PixelRect ground)
        {
            var psf = LumPsf(1.0);
            // The model's height for a peak pixel's: over what the model puts in that pixel, for a star a quarter pixel off its middle each
            // way, the middle of what they are.
            var perPeak = 1.0 / Model(psf, 0, 0, 0.25, 0.25);
            var (reach, saturationCut) = (StandingWindowFwhm * psf.Fwhm, double.PositiveInfinity);
            var sky = _sky[(s.PeakY * _width) + s.PeakX];
            if (StandsWhereStarsBurnOut(s, ground, out var top) && star.StarPeak >= CatalogueWitness.BurntOutShare * (top - sky))
            {
                var ownTop = psf.RadiusAtLevel(perPeak * star.StarPeak, top - sky);
                var box = Square(ground, s.PeakX, s.PeakY, (int)Math.Ceiling(ownTop + EdgeSlackPx) + 1, write: false);
                if (!ShowsItsEdge(_lum, _width, box, s.X, s.Y, ownTop, sky + (TopShare * (top - sky))))
                {
                    return fit;
                }
                (fit.Saturated, fit.Plateau) = (true, top);
                (reach, saturationCut) = ((4.0 * psf.Fwhm) + (3.0 * ownTop), sky + (0.7 * (top - sky)));
            }
            if (CutWindow(s, reach, saturationCut, ground, s.X, s.Y, narrow: true) is not { } window)
            {
                return fit;
            }
            var (x, y) = !star.IsExact && FitNonlinear(window, _lumAlpha, _beta, s.X, s.Y, fitBeta: false, fitWidth: false, corr: _correction) is { } moved
                && (moved.X - s.X) * (moved.X - s.X) + (moved.Y - s.Y) * (moved.Y - s.Y) <= StandingShiftPx * StandingShiftPx
                ? (moved.X, moved.Y) : ((double)s.X, (double)s.Y);
            var most = perPeak * star.MostPeak;
            var plane = SolveLinear(window, psf, x, y, _correction);
            var bent = plane.Amplitude > most ? SolveLinear(window, psf, x, y, _correction, bent: true) : plane;
            if (StandingHeight(plane.Amplitude, bent.Amplitude, perPeak * star.StarPeak, most) is not { } found)
            {
                return fit;
            }
            var (isBent, height) = found;
            var final = isBent ? bent : plane;
            var share = height / final.Amplitude;
            final = final with { X = x, Y = y, Width = 1.0, Amplitude = height };
            (fit.X, fit.Y, fit.Beta, fit.Amplitude, fit.FitRadius, fit.FromCatalogue) = (x, y, _beta, final.Amplitude, final.Radius, true);
            (fit.Sky, fit.SkyX, fit.SkyY, fit.WindowX, fit.WindowY) = (final.Sky, final.SkyX, final.SkyY, final.WindowX, final.WindowY);
            return TakeFitted(s, fit, final, share, saturationCut, sigma, ground, isBent);
        }

        // How high a star stands in one colour, by that colour's form of the field fitted where the star's own fit lies; 0 where there is nothing to fit.
        private double HeightIn(int channel, PointSource s, in LinearResult final, double beta, double saturationCut, in PixelRect ground, bool bent = false)
            => CutWindow(s, final.Radius, saturationCut, ground, final.X, final.Y, _work[channel], narrow: true) is { } window
                ? SolveLinear(window, ChannelPsf(channel, final.Width, beta), final.X, final.Y, ChannelCorrection(channel), bent: bent).Amplitude
                : 0.0;

        // The same in every colour; null where one has none.
        private double[]? HeightsOf(PointSource s, in LinearResult final, double beta, double saturationCut, in PixelRect ground)
        {
            var heights = new double[_channels];
            for (var c = 0; c < _channels; c++)
            {
                heights[c] = _channels == 1 ? final.Amplitude : HeightIn(c, s, final, beta, saturationCut, ground);
                if (!double.IsFinite(heights[c]) || !(heights[c] > 0))
                {
                    return null;
                }
            }
            return heights;
        }

        // Takes a fitted star out of every channel: its height in each from the very window it was fitted in, times the share of the fit it is.
        // Cut again as a new one it was 2 px wider, 4 for a star in a crowd: five pixels from a bright pair over a ridge the colours came out at
        // less than half of the star, and the rest of it stayed.
        private Fit TakeFitted(PointSource s, Fit fit, LinearResult final, double share, double saturationCut, double sigma, in PixelRect ground, bool bent = false)
        {
            fit.SubtractRadius = (int)Math.Clamp(
                Math.Ceiling(Math.Max(LumPsf(final.Width, fit.Beta).RadiusAtLevel(final.Amplitude, 0.1 * sigma),
                    _correction is { } table ? table.Reach * final.Width : 0.0)),
                final.Radius, MaxSubtractRadius);
            if (_channels == 1)
            {
                fit.ChannelAmplitudes[0] = final.Amplitude;
            }
            else
            {
                for (var c = 0; c < _channels; c++)
                {
                    fit.ChannelAmplitudes[c] = share * HeightIn(c, s, final, fit.Beta, saturationCut, ground, bent);
                }
            }
            // A diverged fit is refused before it is subtracted (#1867): an unsaturated star cannot peak far above its channel's
            // brightest covered sample, so an amplitude past OvershootMargin times that (or not a number) is a fit that ran away
            // (one at 1e12 on a frame's edge once dominated the injector's pool, and subtracting it would have written a huge
            // hole into the plate). It is left as NoFit, which no reader takes for a star. A fit centred outside the frame with a sane
            // amplitude is still subtracted, saturated or not: on a ringless master that is a real star the frame's edge cut, and
            // leaving it would put half a star on the starless plate. Its row's LocalSigma is NaN, and that is the marker the next
            // reader sees: the injector refuses a NaN-sigma row from its pool (InjectionPopulation.Diverged).
            if (!fit.Saturated && Overshoots(fit))
            {
                fit.Outcome = StarFitOutcome.NoFit;
                return fit;
            }
            fit.Outcome = StarFitOutcome.Subtracted;
            AddModel(fit, -1);
            return fit;
        }

        private bool Overshoots(Fit fit) => AmplitudeOvershoots(fit.Amplitude, fit.ChannelAmplitudes, _fullScale);

        // A core fainter than its own wings predict is saturated, hard or soft: the wings alone (below half the peak)
        // fitted at the field's PSF, their predicted peak against the observed one. The flat-top test needs five pixels
        // within 2 percent of the peak, which an undersampled star never has: an 11,833-sigma star at 2.3 px FWHM, its
        // fitted peak past the master's full scale, was fitted as a star 1.72 times too wide and left as a knot.
        private bool CoreIsCompressed(PointSource s, double sigma, double sky, double peak, in PixelRect ground)
        {
            var above = peak - sky;
            if (!(above > 0))
            {
                return false;
            }
            var radius = LumPsf(1.0).RadiusAtLevel(above, sigma);
            if (CutWindow(s, radius, sky + 0.5 * above, ground) is not { } wings
                || FitNonlinear(wings, _lumAlpha, _beta, s.X, s.Y, fitBeta: false, fitWidth: false, corr: _correction) is not { } w
                || !(w.Amplitude > 0))
            {
                return false;
            }
            var predicted = w.Amplitude * Model(LumPsf(1.0), s.PeakX, s.PeakY, w.X, w.Y) + w.SkyAt(s.PeakX, s.PeakY) - sky;
            return above < CompressedCoreFraction * predicted;
        }

        // A bright star's core has more than one local maximum (a saturated plateau's rim, a real PSF's lumps), and the
        // finder's one-FWHM merge leaves the outer ones: 252 on the Centaurus A master, every one 1.7 to 2.9 px from a star
        // of over 10,000 sigma. A non-star peak within 1.5 FWHM of a subtracted star ten times its significance (plus the
        // core, where that star is saturated) is part of it; counted as a source of its own it would fill the bright
        // band with false "too narrow" ones.
        private void MergeCoreFragments(PointSource[] sources, List<Fit> fits)
        {
            var reach = Math.Max(2.0, 1.5 * lumPsf.Fwhm);
            var grid = new PointGrid(sources, 8.0);
            for (var k = 0; k < sources.Length; k++)
            {
                var f = fits[k];
                if (f.Outcome != StarFitOutcome.Subtracted)
                {
                    continue;
                }
                var radius = reach;
                if (f.Saturated)
                {
                    var cx = (int)Math.Clamp(Math.Round(f.X), 0, _width - 1);
                    var cy = (int)Math.Clamp(Math.Round(f.Y), 0, _height - 1);
                    var sigma = Math.Max(_rms[cy * _width + cx], 1e-12);
                    radius += CoreRadius(f, sigma);
                }
                var star = sources[k];
                grid.ForEachWithin(f.X, f.Y, radius, j =>
                {
                    if (j != k && fits[j].Outcome != StarFitOutcome.Subtracted && sources[j].Significance * 10f <= star.Significance)
                    {
                        var merged = fits[j];
                        merged.Outcome = StarFitOutcome.Merged;
                        fits[j] = merged;
                    }
                });
            }
        }

        // The centroid of the plateau connected to the star's brightest pixel (pixels within 2 percent of the plateau's
        // height above sky), a drift allowance of its equal-area radius plus one, and its extent (its farthest pixel from
        // the centroid, which a giant's core fill must reach: an elongated plateau filled as its equal-area disc left
        // its ends as a bright rim in the Horsehead master); the found centre, 2 px and 0 when there is no plateau.
        private (double X, double Y, double Drift, double Extent) PlateauCentre(PointSource s, double plateau, double sky, in PixelRect ground)
        {
            var near = plateau - 0.02 * (plateau - sky);
            var seedX = s.PeakX;
            var seedY = s.PeakY;
            var best = double.NegativeInfinity;
            var look = Math.Max(2, (int)Math.Ceiling(2.0 * lumPsf.Fwhm));
            var lookBox = Square(ground, s.PeakX, s.PeakY, look, write: false);
            for (var y = lookBox.Top; y < lookBox.Bottom; y++)
            {
                for (var x = lookBox.Left; x < lookBox.Right; x++)
                {
                    if (_lum[y * _width + x] > best)
                    {
                        best = _lum[y * _width + x];
                        seedX = x;
                        seedY = y;
                    }
                }
            }
            if (!(best >= near))
            {
                return (s.X, s.Y, 2.0, 0.0);
            }
            var (cx, cy, count, extent) = Together(seedX, seedY, near, ground);
            return count < 3 ? (s.X, s.Y, 2.0, 0.0) : (cx, cy, Math.Max(2.0, Math.Sqrt(count / Math.PI) + 1.0), extent);
        }

        // The pixels at or over a level that hang together with a seed: their middle, how many they are, and how far from there the farthest one ends.
        private (double X, double Y, int Count, double Extent) Together(int seedX, int seedY, double level, in PixelRect ground)
        {
            const int Reach = 64;
            // The flood stays within reach of its seed and on the ground.
            var flood = Square(ground, seedX, seedY, Reach, write: false);
            var seen = new HashSet<long>();
            var stack = new Stack<(int X, int Y)>();
            stack.Push((seedX, seedY));
            seen.Add((long)seedY * _width + seedX);
            double sumX = 0, sumY = 0;
            var count = 0;
            while (stack.Count > 0)
            {
                var (x, y) = stack.Pop();
                sumX += x;
                sumY += y;
                count++;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var nx = x + dx;
                        var ny = y + dy;
                        if (!flood.Contains(nx, ny))
                        {
                            continue;
                        }
                        if (_lum[ny * _width + nx] >= level && seen.Add((long)ny * _width + nx))
                        {
                            stack.Push((nx, ny));
                        }
                    }
                }
            }
            var cx = sumX / count;
            var cy = sumY / count;
            var extent = 0.0;
            foreach (var key in seen)
            {
                var px = key % _width;
                var py = key / _width;
                extent = Math.Max(extent, Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy)) + 0.5);
            }
            return (cx, cy, count, extent);
        }

        // The middle of a burnt-out star, which its own light is read about, and how far from there its burnt top reaches, at least so far as is known. The middle
        // is the place near that of its top which the light round the top is most alike on opposite sides of. The pixels of the top's own height say neither: on the
        // Running Chicken photo of 2026-02-20 burnt-out tops vary by 6 percent, and what was within 2 percent of one was three pixels in a row, 1.8 px from the
        // star's middle. Its own light then was the dark side's, and a white blob stayed on the other. Of the brightest the radius came out at half of what it
        // is, and the rest of the top was found again as stars.
        private (double X, double Y, double TopRadius) MiddleOf(double x, double y, double top, double topRadius, in PixelRect ground)
        {
            var (seedX, seedY) = ((int)Math.Round(x), (int)Math.Round(y));
            if (!Square(ground, seedX, seedY, 0, write: false).IsEmpty)
            {
                var i = (seedY * _width) + seedX;
                var level = _sky[i] + (TopShare * (top - _sky[i]));
                if (_lum[i] >= level && Together(seedX, seedY, level, ground) is { Count: >= 3 } whole)
                {
                    (x, y, topRadius) = (whole.X, whole.Y, Math.Max(topRadius, whole.Extent));
                }
            }
            var from = topRadius + 1.0;
            var to = from + MiddleRingsPx;
            const double Most = 2.0;
            // The middle over the pixels of how far each is from the one opposite: a neighbour is on one side only, and is outvoted.
            var unlike = new List<float>();
            double Unlike(double cx, double cy, in PixelRect box)
            {
                unlike.Clear();
                for (var py = (int)Math.Ceiling(cy); py <= cy + to; py++)
                {
                    for (var px = (int)Math.Floor(cx - to); px <= cx + to; px++)
                    {
                        var d = Math.Sqrt(((px - cx) * (px - cx)) + ((py - cy) * (py - cy)));
                        if (d >= from && d < to && box.Contains(px, py) && Between((2.0 * cx) - px, (2.0 * cy) - py, box) is var opposite && float.IsFinite(opposite)
                            && _lum[(py * _width) + px] is var here && float.IsFinite(here))
                        {
                            unlike.Add(Math.Abs(here - opposite));
                        }
                    }
                }
                return unlike.Count < LeastPairs ? double.PositiveInfinity : StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(unlike), unlike.Count / 2);
            }
            var rings = Square(ground, (int)Math.Round(x), (int)Math.Round(y), (int)Math.Ceiling(to + Most) + 1, write: false);
            var best = (X: x, Y: y, Unlike: Unlike(x, y, rings));
            for (var step = 1.0; step >= 0.125; step /= 2.0)
            {
                for (var moved = true; moved;)
                {
                    moved = false;
                    var (fromX, fromY) = (best.X, best.Y);
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            var (cx, cy) = (fromX + (dx * step), fromY + (dy * step));
                            if ((dx != 0 || dy != 0) && ((cx - x) * (cx - x)) + ((cy - y) * (cy - y)) <= Most * Most && Unlike(cx, cy, rings) is var u && u < best.Unlike)
                            {
                                best = (cx, cy, u);
                                moved = true;
                            }
                        }
                    }
                }
            }
            return (best.X, best.Y, topRadius);
        }

        // The luminance between four pixels; NaN where one of them is not in the box.
        private float Between(double x, double y, in PixelRect box)
        {
            var (x0, y0) = ((int)Math.Floor(x), (int)Math.Floor(y));
            if (!box.Contains(x0, y0) || !box.Contains(x0 + 1, y0 + 1))
            {
                return float.NaN;
            }
            var (tx, ty) = (x - x0, y - y0);
            var i = (y0 * _width) + x0;
            return (float)(((1.0 - ty) * (((1.0 - tx) * _lum[i]) + (tx * _lum[i + 1]))) + (ty * (((1.0 - tx) * _lum[i + _width]) + (tx * _lum[i + _width + 1]))));
        }

        // The radius a saturated star's core is filled out to: its plateau where its own profile was subtracted, else
        // where its Moffat passes the plateau's height.
        private double CoreRadius(in Fit f, double sigma)
            => f.Profile is not null ? f.PlateauRadius : LumPsf(f.Width, f.Beta).RadiusAtLevel(f.Amplitude, Math.Max(f.Plateau - f.Sky, sigma));

        // Where a star falls below a level, in the luminance (channel -1) or one channel: its own profile, or its Moffat.
        private double ReachAt(in Fit f, double level, int channel = -1)
        {
            if (f.Profile is { } profile)
            {
                var bins = profile[0].Length;
                for (var b = 0; b < bins; b++)
                {
                    var value = 0.0;
                    if (channel < 0)
                    {
                        foreach (var p in profile)
                        {
                            value += p[b];
                        }
                        value /= profile.Length;
                    }
                    else
                    {
                        value = profile[channel][b];
                    }
                    if (b > f.PlateauRadius && value < level)
                    {
                        return b;
                    }
                }
                return bins;
            }
            return channel < 0
                ? LumPsf(f.Width, f.Beta).RadiusAtLevel(f.Amplitude, level)
                : ChannelPsf(channel, f.Width, f.Beta).RadiusAtLevel(Math.Abs(f.ChannelAmplitudes[channel]), level);
        }

        // A bright saturated star's own light, ring by ring and per channel about its plateau's centre. Empirical, so it holds whatever halo the star has;
        // the medians it is read by ignore the neighbours and the thin spikes. The plateau is filled.
        private float[][] OwnProfile(double cx, double cy, double plateauRadius, double sigma, in PixelRect ground, out double[] level, SkySlope? slope = null)
            => MonotoneProfile(SymmetricLight(cx, cy, ground, slope).Light, (int)Math.Ceiling(plateauRadius) + 3, MaxSubtractRadius - SkyRings, sigma, out level);

        // What is the same all round a place, ring by ring, out to MaxSubtractRadius, and the level of its outermost rings, in each colour.
        private (float[][] Light, double[] FarSky) SymmetricLight(double cx, double cy, in PixelRect ground, SkySlope? slope)
        {
            const int Sectors = 8;
            var reachMax = MaxSubtractRadius;
            var bins = new List<float>?[_channels, reachMax, Sectors];
            var box = Square(ground, (int)Math.Round(cx), (int)Math.Round(cy), reachMax, write: false);
            for (var y = box.Top; y < box.Bottom; y++)
            {
                for (var x = box.Left; x < box.Right; x++)
                {
                    var dx = x - cx;
                    var dy = y - cy;
                    var d = Math.Sqrt(dx * dx + dy * dy);
                    var b = (int)d;
                    if (b >= reachMax || IsAbsent(x, y))
                    {
                        continue;
                    }
                    var sector = (int)((Math.Atan2(dy, dx) + Math.PI) / (2.0 * Math.PI) * Sectors) % Sectors;
                    for (var c = 0; c < _channels; c++)
                    {
                        var v = _work[c][y * _width + x];
                        if (float.IsFinite(v))
                        {
                            (bins[c, b, sector] ??= new List<float>()).Add(slope is null ? v : v - slope.At(c, dx, dy, d));
                        }
                    }
                }
            }
            static float MedianOf(List<float> list)
            {
                return StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(list), list.Count / 2);
            }
            // The star's SYMMETRIC light: per ring, the second-lowest of eight sector medians. A star's halo, a filter's
            // reflection ring, a bloom are the same all round; a nebula, a neighbour, a spike are not, and the second-lowest
            // sector is blind to them (a spike lights four sectors, one bright patch one).
            var symmetric = new float[_channels][];
            var sectorValues = new List<float>(Sectors);
            for (var c = 0; c < _channels; c++)
            {
                symmetric[c] = new float[reachMax];
                for (var b = 0; b < reachMax; b++)
                {
                    sectorValues.Clear();
                    for (var k = 0; k < Sectors; k++)
                    {
                        if (bins[c, b, k] is { Count: > 0 } list)
                        {
                            sectorValues.Add(MedianOf(list));
                        }
                    }
                    // The second-lowest (NaN for none, the one for one).
                    symmetric[c][b] = StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(sectorValues), 1);
                }
            }
            // The sky is the symmetric profile's own level in its outermost rings.
            var farSky = new double[_channels];
            for (var c = 0; c < _channels; c++)
            {
                var tail = new List<float>();
                for (var b = reachMax - SkyRings; b < reachMax; b++)
                {
                    if (float.IsFinite(symmetric[c][b]))
                    {
                        tail.Add(symmetric[c][b]);
                    }
                }
                farSky[c] = tail.Count > 0 ? MedianOf(tail) : 0.0;
            }
            return (symmetric, farSky);
        }

        // A star's own light only falls with radius, so its profile is the running minimum of the symmetric one over
        // five rings' median, and it ends where that stops falling (judged nine rings smoothed, so the noise cannot end it): the first ring past the plateau over whose last FlatRings rings it dropped less
        // than FlatDrop sigma. It is measured against the level it flattens to (the median of the next FlatRings rings),
        // not a far sky: a giant inside a bright nebula (eta Carinae, at 600 and at 24 mm; 9 Sgr in the Lagoon) is
        // surrounded by nebula brighter than any sky 100 px out, and a profile down to that sky took the nebula into the
        // stars plate and left a dark disc.
        private float[][] MonotoneProfile(float[][] symmetric, int minimum, int limit, double sigma, out double[] floor)
        {
            var bins = symmetric[0].Length;
            var smooth = new double[_channels][];
            var medians = new double[_channels][];
            var lum = new double[bins];
            var counts = new int[bins];
            for (var c = 0; c < _channels; c++)
            {
                var median = new double[bins];
                var window = new List<float>(5);
                for (var b = 0; b < bins; b++)
                {
                    window.Clear();
                    for (var k = Math.Max(0, b - 2); k <= Math.Min(bins - 1, b + 2); k++)
                    {
                        if (float.IsFinite(symmetric[c][k]))
                        {
                            window.Add(symmetric[c][k]);
                        }
                    }
                    median[b] = window.Count > 0 ? StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(window), window.Count / 2) : double.NaN;
                }
                medians[c] = median;
                smooth[c] = new double[bins];
                for (var b = 0; b < bins; b++)
                {
                    // Inside the plateau a mean would carry the saturated level outward; only beyond it is the profile smoothed.
                    if (b <= minimum)
                    {
                        smooth[c][b] = median[b];
                        continue;
                    }
                    double sum = 0;
                    var n = 0;
                    for (var k = Math.Max(minimum, b - 4); k <= Math.Min(bins - 1, b + 4); k++)
                    {
                        if (double.IsFinite(median[k]))
                        {
                            sum += median[k];
                            n++;
                        }
                    }
                    smooth[c][b] = n > 0 ? sum / n : double.NaN;
                }
                for (var b = 0; b < bins; b++)
                {
                    if (double.IsFinite(smooth[c][b]))
                    {
                        lum[b] += smooth[c][b];
                        counts[b]++;
                    }
                }
            }
            for (var b = 0; b < bins; b++)
            {
                lum[b] = counts[b] > 0 ? lum[b] / counts[b] : double.NaN;
            }
            static double[] RunningMinimum(double[] values)
            {
                var m = new double[values.Length];
                var low = double.PositiveInfinity;
                for (var b = 0; b < values.Length; b++)
                {
                    if (double.IsFinite(values[b]) && values[b] < low)
                    {
                        low = values[b];
                    }
                    m[b] = low;
                }
                return m;
            }
            var lumMin = RunningMinimum(lum);
            var end = limit;
            for (var b = minimum + FlatRings; b < limit; b++)
            {
                if (double.IsFinite(lumMin[b]) && double.IsFinite(lumMin[b - FlatRings]) && lumMin[b - FlatRings] - lumMin[b] < FlatDrop * sigma)
                {
                    end = b;
                    break;
                }
            }
            var reach = Math.Max(minimum, Math.Min(end + 4, limit));
            floor = new double[_channels];
            var profile = new float[_channels][];
            var taperFrom = 0.8 * reach;
            for (var c = 0; c < _channels; c++)
            {
                var tail = new List<double>();
                for (var b = end; b < Math.Min(bins, end + FlatRings); b++)
                {
                    if (double.IsFinite(smooth[c][b]))
                    {
                        tail.Add(smooth[c][b]);
                    }
                }
                floor[c] = tail.Count > 0 ? StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(tail), tail.Count / 2) : 0.0;
                // The minimum of the medians, never of the smoothed values: a mean over a steep halo sits above it (the
                // halo is convex), and subtracted it dug a disc 0.7 sigma deep round the Horsehead master's brightest star.
                // A minimum of noisy values errs low, which leaves light rather than taking it.
                var channelMin = RunningMinimum(medians[c]);
                // No halo falls slower than the inverse square of its radius (a stellar aureole's far wing; a Moffat's
                // falls as r^-2beta), so past the plateau the profile is bounded by r^-2 from its value just outside it.
                // A nebula that falls away from its star more slowly is not the star's: eta Carinae's Keyhole, at 600 mm,
                // went into the stars plate under a profile that only had to fall.
                var anchor = minimum < bins && double.IsFinite(channelMin[minimum]) ? Math.Max(0.0, channelMin[minimum] - floor[c]) : double.PositiveInfinity;
                profile[c] = new float[reach];
                for (var b = 0; b < reach; b++)
                {
                    var taper = b < taperFrom ? 1.0 : Math.Max(0.0, (reach - b) / (reach - taperFrom));
                    // The plateau and the ring beside it keep the measured values, unsmoothed: they are filled anyway, and
                    // the amplitude is read off the first.
                    var value = b <= minimum && float.IsFinite(symmetric[c][b]) ? symmetric[c][b] : channelMin[b];
                    var excess = double.IsFinite(value) ? Math.Max(0.0, value - floor[c]) : 0.0;
                    if (b > minimum)
                    {
                        excess = Math.Min(excess, anchor * ((double)minimum / b) * ((double)minimum / b));
                    }
                    profile[c][b] = (float)(excess * taper);
                }
            }
            return profile;
        }

        // The light a star has round it in each colour, ring by ring, for a height of one, by the photo's bright burnt-out stars; null where they are too few.
        // A star's own light is what is the same all round it, and so is a nebula that it lights: NGC 2023 and IC 435 were gone from the
        // Horsehead photo's plate, and a third of M43 from Orion's (2026-12-24, #2915). What tells the two apart is how much light the others have.
        private float[][]? _starlight;

        // The photo's bright burnt-out stars as they are before anything is taken out.
        private BrightStar[] _brightest = [];

        private bool IsBesideABrighterOne(double x, double y, double height)
            => Array.Exists(_brightest, b => b.Height > height && Math.Sqrt(((b.X - x) * (b.X - x)) + ((b.Y - y) * (b.Y - y))) is > OwnTopPx and < LitToPx);

        // The places of the stars taken by their own light in which what they leave is filled, known once each has been looked at a second time.
        private (double X, double Y, double Radius)[] _brightPlaces = [];

        // Read before anything is taken out. The middle over the stars, each counting for as much as it is high: far out only the highest have
        // light over the noise.
        private float[][]? ReadStarlight(int count, Func<int, Fit> read)
        {
            var found = new Fit[count];
            ParallelFor.Run(count, TileThreads, i => found[i] = read(i));
            ct.ThrowIfCancellationRequested();
            var stars = new List<(float[][] Light, double[] Heights)>();
            foreach (ref readonly var f in found.AsSpan())
            {
                if (f is { Profile: { } light, Heights: { } heights })
                {
                    stars.Add((light, heights));
                }
            }
            if (stars.Count < LeastForStarlight)
            {
                return null;
            }
            var starlight = new float[_channels][];
            var values = new float[stars.Count];
            var weights = new float[stars.Count];
            Span<float> beside = stackalloc float[5];
            for (var c = 0; c < _channels; c++)
            {
                var said = new float[MaxSubtractRadius];
                for (var b = 0; b < MaxSubtractRadius; b++)
                {
                    for (var i = 0; i < stars.Count; i++)
                    {
                        var (light, heights) = stars[i];
                        values[i] = b < light[c].Length && float.IsFinite(light[c][b]) ? (float)(light[c][b] / heights[c]) : 0f;
                        weights[i] = (float)heights[c];
                    }
                    said[b] = StatisticsHelper.WeightedMedian(values, weights);
                }
                // Light only falls with the distance. The middle of five rings, or the highest of the noise further out stood in for the light.
                starlight[c] = new float[MaxSubtractRadius];
                var further = 0f;
                for (var b = MaxSubtractRadius - 1; b >= 0; b--)
                {
                    var rings = said.AsSpan(Math.Max(0, b - 2), Math.Min(5, MaxSubtractRadius - Math.Max(0, b - 2)));
                    rings.CopyTo(beside);
                    further = Math.Max(further, StatisticsHelper.NthSmallest(beside[..rings.Length], rings.Length / 2));
                    starlight[c][b] = further;
                }
            }
            var brightest = new List<BrightStar>();
            foreach (ref readonly var f in found.AsSpan())
            {
                if (f.Profile is { } own && (f.Heights ?? HeightsByTheOthers(own, f.PlateauRadius, starlight)) is { } heights)
                {
                    brightest.Add(new BrightStar(f.X, f.Y, heights, heights.Average(), Math.Max(_rms[CentreIndex(f)], 1e-12)));
                }
            }
            _brightest = [.. brightest];
            return starlight;
        }

        // The spikes that the photo's bright stars have in common come out before any star is fitted, and then those that one of them has of its own. Left to the
        // passes they were found as rows of small stars, or not found, and the ends of them stood in the plate.
        private void TakeSpikesOut()
        {
            var places = new BitMatrix(_height, _width);
            var shared = SharedSpikes.Read(_work, _width, _height, _absent, _brightest, ct, logger);
            if (shared is not null)
            {
                foreach (var star in _brightest)
                {
                    TakeOut(star, shared.ReachPx, (c, dx, dy) => star.Heights[c] * shared.At(c, dx, dy), places);
                }
                _spikePlaces = places;
                RefreshLuminance();
                logger?.LogInformation("ClassicalStarRemover: the spikes of {Stars} bright stars point to {Degrees} degrees and reach {Reach} px.",
                    _brightest.Length, string.Join(", ", shared.Degrees.Select(static d => d.ToString("F0", CultureInfo.InvariantCulture))), shared.ReachPx);
            }
            var own = new EdgeSpikes?[_brightest.Length];
            ParallelFor.Run(own.Length, i => own[i] = EdgeSpikes.Read(_work, _width, _height, _absent, _brightest[i], shared?.Degrees ?? []));
            ct.ThrowIfCancellationRequested();
            var those = new List<string>();
            for (var i = 0; i < own.Length; i++)
            {
                if (own[i] is { } spikes)
                {
                    TakeOut(_brightest[i], spikes.ReachPx, spikes.At, places);
                    those.Add(FormattableString.Invariant($"({_brightest[i].X:F0}, {_brightest[i].Y:F0})"));
                }
            }
            if (those.Count > 0)
            {
                _spikePlaces = places;
                RefreshLuminance();
                logger?.LogInformation("ClassicalStarRemover: {Count} of {Stars} bright stars have spikes of their own along the sensor's sides: {Places}.",
                    those.Count, _brightest.Length, string.Join(", ", those));
            }
        }

        private void TakeOut(in BrightStar star, int reachPx, Func<int, double, double, double> lightAt, BitMatrix places)
        {
            var (cx, cy) = ((int)Math.Round(star.X), (int)Math.Round(star.Y));
            for (var y = Math.Max(0, cy - reachPx); y <= Math.Min(_height - 1, cy + reachPx); y++)
            {
                for (var x = Math.Max(0, cx - reachPx); x <= Math.Min(_width - 1, cx + reachPx); x++)
                {
                    if (IsAbsent(x, y))
                    {
                        continue;
                    }
                    var sum = 0.0;
                    for (var c = 0; c < _channels; c++)
                    {
                        var light = lightAt(c, x - star.X, y - star.Y);
                        _work[c][(y * _width) + x] -= (float)light;
                        sum += light;
                    }
                    if (sum / _channels >= SpikeFillSigma * star.Noise)
                    {
                        places[y, x] = true;
                    }
                }
            }
        }

        // Where they are bright enough to be filled.
        private BitMatrix? _spikePlaces;

        // What is found there once the spikes and every star seen beside them are out is what a spike left, unless the catalogue has a star there.
        private bool IsLeftOfASpike(PointSource found, in CatalogueFinding said) => said.Word is not CatalogueWord.Star && _spikePlaces is { } places && places[found.PeakY, found.PeakX];

        // How high a star is whose wings no form was fitted to: by the light it has just past its burnt top and what the photo's others have there for their
        // height. Null where that says nothing.
        private double[]? HeightsByTheOthers(float[][] own, double topRadius, float[][] starlight)
        {
            var from = (int)Math.Ceiling(topRadius) + 3;
            var heights = new double[_channels];
            Span<double> said = stackalloc double[HeightRings];
            for (var c = 0; c < _channels; c++)
            {
                var n = 0;
                for (var b = from; b < Math.Min(from + HeightRings, own[c].Length); b++)
                {
                    if (starlight[c][b] > 0)
                    {
                        said[n++] = own[c][b] / starlight[c][b];
                    }
                }
                heights[c] = n > 0 ? StatisticsHelper.NthSmallest(said[..n], n / 2) : 0.0;
                if (!(heights[c] > 0))
                {
                    return null;
                }
            }
            return heights;
        }

        // The sky's slope across a star in each colour: a plane through the medians of 64 patches of a ring round it, from where its light ends. A symmetric
        // light is read off the lower sides of a star, which on a nebula's flank are the downhill ones: it takes a cone of the nebula along, half a
        // noise deep on a slope of 0.1 a pixel (four photos, 2026-12-24). The plane that the star's own fit stands on will not do: it leans with the star's
        // spikes and neighbours, and with it off the own light took 0.3 to 0.5 noises of flat sky along, out to 24 px.
        private SkySlope? SlopeAround(double cx, double cy, double from, in PixelRect ground)
        {
            const int Sectors = 16;
            const int Rings = 4;
            const int LeastPixels = 8;
            var to = from + SlopeRingPx;
            var patches = new List<float>?[_channels, Sectors * Rings];
            var middles = new (double X, double Y, int N)[Sectors * Rings];
            var box = Square(ground, (int)Math.Round(cx), (int)Math.Round(cy), (int)Math.Ceiling(to), write: false);
            for (var y = box.Top; y < box.Bottom; y++)
            {
                for (var x = box.Left; x < box.Right; x++)
                {
                    var dx = x - cx;
                    var dy = y - cy;
                    var d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < from || d >= to || IsAbsent(x, y))
                    {
                        continue;
                    }
                    var sector = (int)((Math.Atan2(dy, dx) + Math.PI) / (2.0 * Math.PI) * Sectors) % Sectors;
                    var patch = (sector * Rings) + (int)((d - from) / SlopeRingPx * Rings);
                    var (sumX, sumY, n) = middles[patch];
                    middles[patch] = (sumX + dx, sumY + dy, n + 1);
                    for (var c = 0; c < _channels; c++)
                    {
                        var v = _work[c][y * _width + x];
                        if (float.IsFinite(v))
                        {
                            (patches[c, patch] ??= new List<float>()).Add(v);
                        }
                    }
                }
            }
            var (slopeX, slopeY) = (new double[_channels], new double[_channels]);
            var points = new List<(double X, double Y, double Value)>(Sectors * Rings);
            for (var c = 0; c < _channels; c++)
            {
                points.Clear();
                for (var i = 0; i < middles.Length; i++)
                {
                    if (patches[c, i] is { Count: >= LeastPixels } list)
                    {
                        points.Add((middles[i].X / middles[i].N, middles[i].Y / middles[i].N, StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(list), list.Count / 2)));
                    }
                }
                // A star at the photo's edge has sky on one side only, and a plane through that leans on its noise.
                if (points.Count < 3 * middles.Length / 4)
                {
                    return null;
                }
                (slopeX[c], slopeY[c]) = PlaneThrough(points);
            }
            return new SkySlope(slopeX, slopeY, to);
        }

        // The slopes of the least-squares plane through points, without the ones that stand off it by more than two and a half times their usual distance (a
        // neighbour, a knot).
        private static (double X, double Y) PlaneThrough(List<(double X, double Y, double Value)> points)
        {
            const int Rounds = 4;
            var (a, b, level) = (0.0, 0.0, 0.0);
            var bar = double.PositiveInfinity;
            var off = new double[points.Count];
            for (var round = 0; round < Rounds; round++)
            {
                double n = 0, sx = 0, sy = 0, sv = 0, sxx = 0, syy = 0, sxy = 0, sxv = 0, syv = 0;
                foreach (var (x, y, v) in points)
                {
                    if (round == 0 || Math.Abs(v - (a * x) - (b * y) - level) <= bar)
                    {
                        (n, sx, sy, sv) = (n + 1, sx + x, sy + y, sv + v);
                        (sxx, syy, sxy, sxv, syv) = (sxx + (x * x), syy + (y * y), sxy + (x * y), sxv + (x * v), syv + (y * v));
                    }
                }
                var (cxx, cyy, cxy, cxv, cyv) = (sxx - (sx * sx / n), syy - (sy * sy / n), sxy - (sx * sy / n), sxv - (sx * sv / n), syv - (sy * sv / n));
                var determinant = (cxx * cyy) - (cxy * cxy);
                if (!(n >= 3) || !(determinant > 0))
                {
                    break;
                }
                a = ((cxv * cyy) - (cyv * cxy)) / determinant;
                b = ((cyv * cxx) - (cxv * cxy)) / determinant;
                level = (sv - (a * sx) - (b * sy)) / n;
                for (var i = 0; i < off.Length; i++)
                {
                    off[i] = Math.Abs(points[i].Value - (a * points[i].X) - (b * points[i].Y) - level);
                }
                bar = 2.5 * 1.4826 * StatisticsHelper.NthSmallest(off.AsSpan(), off.Length / 2);
            }
            return (a, b);
        }

        // A bright saturated star taken out by its own light (OwnProfile) about its plateau's centre. A filter's reflection beside it is not looked for: a
        // giant's is out with the giant (GiantStarRemoval), and what was found round the next largest was nebula. 42 and 45 Orionis lost 5 to 9 noises of
        // NGC 1977 for it, and 9 Sagittarii a disc 70 px in radius out of the Lagoon's brightest part (2026-12-25, #2915).
        // Read and subtracted on the fit's ground (#2378): a giant is worked about its plateau's centre, which can
        // stand a plateau's radius from where the finder put it, so its profile's rings are what reach furthest past a tile.
        private Fit SubtractProfile(Fit fit, double cx, double cy, double plateauRadius, double sigma)
        {
            // Found once a bright star is out, in its place, and of no star's form: what that star left there, or a double's second star in the nebula that
            // the first lights. Its own light is the first one's, or that nebula: it drew rings beside the Running Chicken's brightest star, and on Orion's
            // photo dug a nebula out. Its place is filled with the first one's.
            if (fit.Look == Look.Later && Array.Exists(_brightPlaces, p => ((p.X - cx) * (p.X - cx)) + ((p.Y - cy) * (p.Y - cy)) < p.Radius * p.Radius))
            {
                fit.Outcome = StarFitOutcome.Merged;
                return fit;
            }
            (cx, cy, plateauRadius) = MiddleOf(cx, cy, fit.Plateau, plateauRadius, fit.Ground);
            var profile = OwnProfile(cx, cy, plateauRadius, sigma, fit.Ground, out var farSky);
            // Read once more without the slope of the sky it stands on, now that it is known where its light ends.
            var slope = SlopeAround(cx, cy, Math.Clamp(profile[0].Length, 12.0, MaxSubtractRadius - SlopeRingPx), fit.Ground);
            if (slope is not null)
            {
                profile = OwnProfile(cx, cy, plateauRadius, sigma, fit.Ground, out farSky, slope);
            }
            if (fit.Look == Look.Read)
            {
                // Whole. A star's own profile ends where its light is lost in the noise, 20 px out for most, and the middle over the stars is not lost there:
                // with the others' light ending so, the Running Chicken's brightest star was over four times it 27 px out, and was taken for a nebula's.
                var (light, far) = SymmetricLight(cx, cy, fit.Ground, slope);
                fit.Profile = [.. light.Select((rings, c) => Array.ConvertAll(rings[..(MaxSubtractRadius - SkyRings)], v => (float)(v - far[c])))];
                (fit.X, fit.Y, fit.PlateauRadius) = (cx, cy, plateauRadius);
                return fit;
            }
            // Whole at the first look, so that it goes back exactly for the second.
            fit.ProfileMargin = fit.Look == Look.First ? double.PositiveInfinity : ProfileClampSigma * sigma;
            if (_starlight is { } starlight && (fit.Heights ?? HeightsByTheOthers(profile, plateauRadius, starlight)) is { } heights)
            {
                (profile, fit.NebulaFromPx) = HeldToTheOthers(profile, heights, plateauRadius, sigma, starlight);
                if (fit.NebulaFromPx > 0)
                {
                    // The others' light holds none of this star's own, to dig a notch between its spikes (AddProfileAt).
                    fit.ProfileMargin = double.PositiveInfinity;
                    // Beside a brighter star it is that one's light that is over, and no nebula to keep.
                    if (IsBesideABrighterOne(cx, cy, heights.Average()))
                    {
                        fit.NebulaFromPx = 0;
                    }
                    else if (fit.Heights is null)
                    {
                        // Its row says how high the star is, and the held light's middle is its burnt top. Its wings were fitted to no form, so the form
                        // does not hold that light (HeightsHold).
                        (fit.Heights, fit.HeightsHold) = (heights, false);
                    }
                }
            }
            fit.ProfileFloor = farSky;
            fit.ProfileSlope = slope;
            var reach = profile[0].Length;
            var x0 = (int)Math.Round(cx);
            var y0 = (int)Math.Round(cy);
            var peak = 0.0;
            for (var c = 0; c < _channels; c++)
            {
                fit.ChannelAmplitudes[c] = profile[c].Length > 0 ? profile[c][0] : 0.0;
                peak += fit.ChannelAmplitudes[c] / _channels;
            }
            fit.Profile = profile;
            fit.PlateauRadius = plateauRadius;
            fit.X = cx;
            fit.Y = cy;
            fit.Width = 1.0;
            fit.Beta = _beta;
            fit.Amplitude = peak;
            fit.Sky = farSky.Average();
            (fit.SkyX, fit.SkyY) = slope is null ? (0.0, 0.0) : (slope.X.Average(), slope.Y.Average());
            fit.WindowX = x0;
            fit.WindowY = y0;
            fit.FitRadius = reach;
            fit.SubtractRadius = reach;
            fit.Outcome = StarFitOutcome.Subtracted;
            AddModel(fit, -1);
            return fit;
        }

        // The sky noise where a giant's light no longer reaches: the background map's rms in a ring 100 to 128 px out
        // (its own cells near the star hold the star, and half a sigma of that inflated rms was more than Alnitak's whole
        // reflection ring). The given sigma when the ring holds nothing.
        private double QuietSigma(double cx, double cy, double fallback)
        {
            var values = new List<float>();
            var x0 = (int)Math.Round(cx);
            var y0 = (int)Math.Round(cy);
            for (var y = Math.Max(0, y0 - 128); y <= Math.Min(_height - 1, y0 + 128); y += 4)
            {
                for (var x = Math.Max(0, x0 - 128); x <= Math.Min(_width - 1, x0 + 128); x += 4)
                {
                    var d2 = (x - cx) * (x - cx) + (y - cy) * (y - cy);
                    if (d2 >= 100.0 * 100.0 && d2 <= 128.0 * 128.0 && !IsAbsent(x, y) && _rms[y * _width + x] > 0)
                    {
                        values.Add(_rms[y * _width + x]);
                    }
                }
            }
            if (values.Count == 0)
            {
                return fallback;
            }
            return Math.Min(fallback, StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(values), values.Count / 2));
        }

        // The giants (saturated with a plateau of GiantPlateauRadius or more), brightest first, each with its plateau's
        // centre and radius: a giant's plateau and rim hold several local maxima, and a fainter one fitted as a star of its
        // own put a huge Moffat on top of the giant's profile (the Horsehead's, found three times).
        private List<(double X, double Y, double Radius, int SeedX, int SeedY)> FindGiants(PointSource[] found, List<CatalogueFinding> said)
        {
            var giants = new List<(double X, double Y, double Radius, int SeedX, int SeedY)>();
            for (var i = 0; i < found.Length; i++)
            {
                var s = found[i];
                if (s.Significance < 50f || !IsSaturated(s, out var plateau, _frame) || giants.Any(g => (g.X - s.X) * (g.X - s.X) + (g.Y - s.Y) * (g.Y - s.Y) <= g.Radius * g.Radius))
                {
                    continue;
                }
                var (cx, cy, drift, _) = PlateauCentre(s, plateau, _sky[s.PeakY * _width + s.PeakX], _frame);
                if (drift - 1.0 >= GiantPlateauRadius && !IsNoBurntTop(plateau, flat: true, said[i]))
                {
                    giants.Add((cx, cy, drift - 1.0 + 2.0 * lumPsf.Fwhm, s.PeakX, s.PeakY));
                }
            }
            return giants;
        }

        // Inside a giant's plateau and rim, and not the giant's own detection (the brightest there, which FindGiants met
        // first and centred on).
        private static bool InsideGiant(PointSource s, List<(double X, double Y, double Radius, int SeedX, int SeedY)> giants)
        {
            foreach (var g in giants)
            {
                var d2 = (g.X - s.X) * (g.X - s.X) + (g.Y - s.Y) * (g.Y - s.Y);
                if (d2 <= g.Radius * g.Radius)
                {
                    return !(s.PeakX == g.SeedX && s.PeakY == g.SeedY);
                }
            }
            return false;
        }

        // What the catalogue says of a source, without its "no star" where that proves nothing: there the source is judged by its form.
        // On a giant's flank, its lumps and the roots of its spikes are sources of their own. The witness knows a star's flank as far as a common
        // star's reaches, and Lambda Centauri's plateau alone is wider: what lay 12 to 25 px from its centre stayed as nebulae, and with it a
        // part of its glow and a spike. And near where the photo ends, a star may have its centre past the end, or its image is cut. There, and beside
        // a step in the frame count, its row says whether the source is anything at all, on a photo without a catalogue as well. It is read before the fits, which
        // touch only their own tile's ground.
        private CatalogueFinding WhereItCounts(PointSource s, CatalogueFinding finding, List<(double X, double Y, double Radius, int SeedX, int SeedY)> giants)
        {
            if (finding.Word is CatalogueWord.Star)
            {
                return finding;
            }
            if (s.Significance <= MostNoisesAsked && FrameEdges.NoisesOverItsRow(_lum, _width, _height, _absent, s.PeakX, s.PeakY, lumPsf.Fwhm) < LeastOverItsRow)
            {
                finding = finding with { IsNoiseOfItsRow = true };
            }
            return finding.Word is CatalogueWord.NoStar
                && (IsNearTheEnd(s) || giants.Exists(g => (g.X - s.X) * (g.X - s.X) + (g.Y - s.Y) * (g.Y - s.Y) <= GiantFlankRadii * GiantFlankRadii * g.Radius * g.Radius))
                    ? finding with { Word = CatalogueWord.Silent }
                    : finding;
        }

        // Whether the photo ends, or its data does, within EndReachPx of a source in any of eight directions.
        private bool IsNearTheEnd(PointSource s)
        {
            for (var k = 0; k < 8; k++)
            {
                var (sin, cos) = Math.SinCos(k * Math.PI / 4.0);
                var (x, y) = ((int)Math.Round(s.X + EndReachPx * cos), (int)Math.Round(s.Y + EndReachPx * sin));
                if (x < 0 || y < 0 || x >= _width || y >= _height || IsAbsent(x, y))
                {
                    return true;
                }
            }
            return false;
        }

        private int CountPlateau(PointSource s, double plateau, double sky, in PixelRect ground)
        {
            var near = plateau - 0.02 * (plateau - sky);
            var count = 0;
            var box = Square(ground, s.PeakX, s.PeakY, MaxFitRadius / 2, write: false);
            for (var y = box.Top; y < box.Bottom; y++)
            {
                for (var x = box.Left; x < box.Right; x++)
                {
                    if (_lum[y * _width + x] >= near)
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        // Adds (sign +1) or subtracts (sign -1) a star's model from every channel, and keeps the luminance the channels' mean;
        // on the fit's ground alone (#2378), so a put-back restores exactly what the subtraction took.
        private void AddModel(in Fit fit, int sign)
        {
            if (fit.Profile is { } profile)
            {
                AddProfileAt(fit.X, fit.Y, profile, sign, fit.Ground, fit.ProfileFloor, fit.ProfileMargin, fit.ProfileSlope);
                return;
            }
            if (fit.CompanionAmplitudes is { } companionAmplitudes)
            {
                var companion = fit;
                companion.X = fit.CompanionX;
                companion.Y = fit.CompanionY;
                companion.ChannelAmplitudes = companionAmplitudes;
                companion.CompanionAmplitudes = null;
                AddModel(companion, sign);
            }
            var r = fit.SubtractRadius;
            var cx = (int)Math.Round(fit.X);
            var cy = (int)Math.Round(fit.Y);
            var box = Square(fit.Ground, cx, cy, r, write: true);
            var (y0, y1, x0, x1) = (box.Top, box.Bottom - 1, box.Left, box.Right - 1);
            var r2 = (r + 0.5) * (r + 0.5);
            for (var c = 0; c < _channels; c++)
            {
                var a = fit.ChannelAmplitudes[c];
                if (a == 0)
                {
                    continue;
                }
                var psf = ChannelPsf(c, fit.Width, fit.Beta);
                var plane = _work[c];
                for (var y = y0; y <= y1; y++)
                {
                    for (var x = x0; x <= x1; x++)
                    {
                        var dx = x - cx;
                        var dy = y - cy;
                        if (dx * dx + dy * dy > r2 || IsAbsent(x, y))
                        {
                            continue;
                        }
                        plane[y * _width + x] += (float)(sign * a * ModelChannel(c, psf, x, y, fit.X, fit.Y));
                    }
                }
            }
            if (_channels > 1)
            {
                for (var y = y0; y <= y1; y++)
                {
                    for (var x = x0; x <= x1; x++)
                    {
                        var i = y * _width + x;
                        _lum[i] = (_work[0][i] + _work[1][i] + _work[2][i]) / 3f;
                    }
                }
            }
        }

        private bool IsAbsent(int x, int y) => _absent is { } a && a[y, x];

        // Whether a fit of this plate, centred at (x, y), has left the star it was started on: the rule and its reasons
        // are ClassicalStarRemover.HasLeftItsStar's, asked here about this frame and its cover.
        private bool HasLeftItsStar(double x, double y, double starX, double starY, double drift, bool saturated)
            => ClassicalStarRemover.HasLeftItsStar(x, y, starX, starY, drift, saturated, _width, _height,
                _covered ??= (cx, cy) => !IsAbsent(cx, cy));

        // A centre past the frame's edge or on its absent canvas: where a star cut by the edge has its true centre (the
        // Orion master's 700-sigma star, its peak in the last present column, fitted 3 px beyond it and given up as
        // having wandered), and where no neighbour can have pulled a fit.
        private bool OffCanvas(double x, double y)
        {
            var px = (int)Math.Round(x);
            var py = (int)Math.Round(y);
            return px < 0 || py < 0 || px >= _width || py >= _height || IsAbsent(px, py);
        }

        // A profile star's model: each channel's ring medians, linear between ring centres.
        // A subtraction with a floor takes from each pixel at most what stands above that floor less the margin: a giant's
        // symmetric light (the second-lowest of eight sectors) still holds some of its spikes' light, and between eighteen
        // spikes of the Antares-field giant it dug notches 4 to 20 sigma deep where there was no star light left to take.
        // A put-back adds the whole model; only DropDuplicates and the second look at a bright star put a profile star back.
        private void AddProfileAt(double fx, double fy, float[][] profile, int sign, in PixelRect ground, double[]? floor = null, double margin = 0.0, SkySlope? slope = null)
        {
            var reach = profile[0].Length;
            var box = Square(ground, (int)Math.Round(fx), (int)Math.Round(fy), reach, write: true);
            for (var y = box.Top; y < box.Bottom; y++)
            {
                for (var x = box.Left; x < box.Right; x++)
                {
                    var d = Math.Sqrt((x - fx) * (x - fx) + (y - fy) * (y - fy));
                    if (d >= reach || IsAbsent(x, y))
                    {
                        continue;
                    }
                    var position = d - 0.5;
                    var i0 = Math.Clamp((int)Math.Floor(position), 0, reach - 1);
                    var i1 = Math.Min(i0 + 1, reach - 1);
                    var t = Math.Clamp(position - i0, 0.0, 1.0);
                    var i = y * _width + x;
                    for (var c = 0; c < _channels; c++)
                    {
                        var model = (1 - t) * profile[c][i0] + t * profile[c][i1];
                        if (sign < 0 && floor is { } f)
                        {
                            // The floor slopes as the sky does: held level, it left the light of a star's downhill side standing.
                            var level = f[c] + (slope?.At(c, x - fx, y - fy, d) ?? 0f);
                            model = Math.Min(model, Math.Max(0.0, _work[c][i] - (level - margin)));
                        }
                        _work[c][i] += (float)(sign * model);
                    }
                    if (_channels > 1)
                    {
                        _lum[i] = (_work[0][i] + _work[1][i] + _work[2][i]) / 3f;
                    }
                }
            }
        }

        // The fill's ceiling (HoleFill): the image the plate was made from, but never below the local sky (its background map
        // at the fill's scale). A star only adds light, so a fill above what was observed is no estimate; but a stack's own
        // undershoot at a bright core is not an observation of the sky either: an interpolation kernel ringing at a near-step
        // edge, or a black-cored star, its saturated subs over-corrected. As a ceiling it held the fill down at the defect:
        // on the Leo Triplet master 439 of the 450 dark filled pixels at its bright stars sat on it, 4 to 11 sigma under
        // their own sky (and 8 above the frame's darkest, so a frame-wide floor could not see them). The rim round the
        // Trapezium, which pulled a fill a hundred sigma above the dark gaps and is what the ceiling is for, stays capped:
        // at most the local sky, not the rim.
        private float[][] Ceiling()
        {
            if (_ceiling is { } built)
            {
                return built;
            }
            var ceiling = new float[_channels][];
            var n = _width * _height;
            for (var c = 0; c < _channels; c++)
            {
                var map = BackgroundMap.Estimate(_original[c], _width, _height, _absent, new BackgroundMapOptions(BlockSize: PointSourceFinder.SkyBlockFor(lumPsf.Fwhm)));
                var background = new float[n];
                map.FillBackground(background);
                float[] plane = [.. _original[c]];
                for (var i = 0; i < n; i++)
                {
                    if (float.IsFinite(background[i]) && plane[i] < background[i])
                    {
                        plane[i] = background[i];
                    }
                }
                ceiling[c] = plane;
            }
            _ceiling = ceiling;
            return ceiling;
        }

        private void RefreshLuminance()
        {
            if (_channels == 1)
            {
                return;
            }
            for (var i = 0; i < _lum.Length; i++)
            {
                _lum[i] = (_work[0][i] + _work[1][i] + _work[2][i]) / 3f;
            }
        }

        private float[][] ChannelRms()
        {
            var rms = new float[_channels][];
            for (var c = 0; c < _channels; c++)
            {
                var map = BackgroundMap.Estimate(_work[c], _width, _height, _absent, new BackgroundMapOptions(BlockSize: PointSourceFinder.SkyBlockFor(lumPsf.Fwhm)));
                rms[c] = new float[_width * _height];
                map.FillRms(rms[c]);
                // The hole tests' noise (the sweep, the reported depth): a dug core on a nebula sat 5 sigma of the pixels'
                // own noise under the plate round it and read as 3 against the map's spread, so it was left.
                PointSourceFinder.CapByDifferenceNoise(rms[c], _work[c], _width, _height, _absent, PointSourceFinder.SkyBlockFor(lumPsf.Fwhm));
            }
            return rms;
        }

        // The goal's guarantee: no star leaves a hole in any channel. After the fill, every subtracted star's core is read
        // per channel against the plate's own sky in an annulus beyond it; where it sits more than HoleSigma below, the
        // fill disc grows ring by ring until the plate is back at its sky, and is filled again from beyond that. The first
        // fill alone could not promise it: a pixel the mask missed at a star's centre, over-subtracted, was a known pixel to
        // the fill and dragged the whole disc down with it. A core whose mean passes but where the subtraction dug one
        // pixel (DugCore, #2449) has its DugCoreRadius disc filled in the same round. Returns how many stars were refilled
        // for a dug pixel alone.
        // On a nebula left standing (nebulae) a core above the sky beyond it is the nebula, no glow a star left: with a star taken off a small
        // nebula, the whole nebula was filled as that star's remnant. And the disc of a star beside one ends at it.
        private int SweepHoles(List<Fit> fits, BitMatrix inpainted, BitMatrix? nebulae)
        {
            bool OnNebula(in Fit f) => nebulae is { } kept && (int)Math.Round(f.X) is var x && (int)Math.Round(f.Y) is var y
                && x >= 0 && x < _width && y >= 0 && y < _height && kept[y, x];
            // Each index is written by its own iteration only.
            var dugAlone = new bool[fits.Count];
            // One noise for every round, read before the first. Read again each round it counted the round before's refills,
            // which are smoother than the grain they replace, so it fell round every refill and the next round's test there
            // was stricter and its refill wider: on eta Carinae a bright star's refill grew 12, 18 and 40 px over three
            // rounds as the noise read at its centre fell from 0.0029 to 0.0009 (#2203, 2026-12-19). Leaving the filled
            // pixels out of the measure instead read a nebula's noise from the darker sky beside it where fills are dense,
            // and filled more.
            // Kept in _channelRms: the report (ChannelHoleDepth, HoleNullRate) judges the cores against this same noise, so
            // what it counts is what the sweep could see.
            var rms = _channelRms = ChannelRms();
            for (var round = 0; round < HoleSweepRounds; round++)
            {
                ct.ThrowIfCancellationRequested();
                var discs = new System.Collections.Concurrent.ConcurrentBag<(int X, int Y, double R, double Core)>();
                var dug = new System.Collections.Concurrent.ConcurrentBag<(int X, int Y)>();
                ParallelFor.Run(fits.Count, k =>
                {
                    var f = fits[k];
                    if (f.Outcome != StarFitOutcome.Subtracted)
                    {
                        return;
                    }
                    var grow = 0.0;
                    var dugCore = false;
                    var testGlow = !OnNebula(f);
                    for (var c = 0; c < _channels; c++)
                    {
                        var (hole, dugHere) = CoreBelowItsSky(f, c, rms[c], testDug: RetestDugCores || !dugAlone[k], testGlow);
                        if (hole is { } r && r > grow)
                        {
                            grow = r;
                        }
                        dugCore |= dugHere;
                    }
                    if (grow > 0)
                    {
                        discs.Add(((int)Math.Round(f.X), (int)Math.Round(f.Y), grow, HoleCore(f, LumPsf(f.Width, f.Beta))));
                    }
                    else if (dugCore)
                    {
                        // A hole's disc, about the same centre, is never under 3 px and holds this one already.
                        dug.Add(((int)Math.Round(f.X), (int)Math.Round(f.Y)));
                        dugAlone[k] = true;
                    }
                });
                if (discs.IsEmpty && dug.IsEmpty)
                {
                    break;
                }
                var added = new BitMatrix(_height, _width);
                foreach (var (x, y, r, core) in discs)
                {
                    StampDisc(added, x, y, r + 1.0, nebulae, core + 1.0);
                }
                foreach (var (x, y) in dug)
                {
                    StampDisc(added, x, y, DugCoreRadius);
                }
                for (var y = 0; y < _height; y++)
                {
                    for (var x = 0; x < _width; x++)
                    {
                        if (added[y, x])
                        {
                            inpainted[y, x] = true;
                        }
                    }
                }
                HoleFill.Fill(_work, _width, _height, added, _absent, lumPsf.Fwhm, options.Seed + round + 1, Ceiling(), ct);
                RefreshLuminance();
                logger?.LogDebug("ClassicalStarRemover: hole sweep {Round}: {Holes} cores below their sky, {Dug} dug cores, refilled.", round + 1, discs.Count, dug.Count);
            }
            return dugAlone.Count(static d => d);
        }

        // The last safety net, which no fit's centre can miss: the finder run on the finished plate, and every point source
        // of RemnantCleanSigma or more inside a subtracted star's footprint taken as that star's remnant and refilled out
        // to where it falls to the noise. A bright star found as several pieces, its brightest fitted 9 px off its centre
        // and the others called a knot and given up, left a bright blob the per-star sweep (which reads each star's own
        // core) never looked at. A compact source away from every star (a knot) is not touched, nor one on a small nebula the
        // catalogue had left standing. Two rounds.
        private void CleanRemnants(BitMatrix subtracted, BitMatrix inpainted, BitMatrix? nebulae)
        {
            for (var round = 0; round < 2; round++)
            {
                ct.ThrowIfCancellationRequested();
                var (left, sky) = PointSourceFinder.Find(_lum, _width, _height, _absent, lumPsf.Fwhm, RemnantCleanSigma);
                var added = new BitMatrix(_height, _width);
                var any = false;
                foreach (var l in left)
                {
                    if (!subtracted[l.PeakY, l.PeakX] || (nebulae is { } kept && kept[l.PeakY, l.PeakX]))
                    {
                        continue;
                    }
                    var sigma = Math.Max(sky.RmsAt(l.PeakX, l.PeakY), 1e-12);
                    var radius = Math.Max(2.0 * lumPsf.Fwhm, LumPsf(1.0).RadiusAtLevel(l.Peak, sigma)) + 1.0;
                    StampDisc(added, (int)Math.Round(l.X), (int)Math.Round(l.Y), Math.Min(radius, 40.0), nebulae);
                    any = true;
                }
                if (!any)
                {
                    return;
                }
                for (var y = 0; y < _height; y++)
                {
                    for (var x = 0; x < _width; x++)
                    {
                        if (added[y, x])
                        {
                            inpainted[y, x] = true;
                        }
                    }
                }
                HoleFill.Fill(_work, _width, _height, added, _absent, lumPsf.Fwhm, options.Seed + 100 + round, Ceiling(), ct);
                RefreshLuminance();
            }
        }

        // Where a star's sky annulus starts: past where its light falls to the level asked about, at most SkyAnnulusMax px out,
        // and never inside what it must clear. A giant's plateau can pass the cap on its own (eta Carinae at 288 mm, 67 px),
        // where a clamp whose floor passed its ceiling threw and failed the master. Below the cap it IS that clamp.
        private static double SkyAnnulus(double reach, double clear) => Math.Max(clear, Math.Min(reach, SkyAnnulusMax));

        // The sweep's two tests of a subtracted star's core in one channel, both against that channel's median in an annulus
        // beyond the star and in the per-pixel noise at its centre: a hole (HoleRadius) and a dug pixel (DugCore). No hole
        // and no dug pixel where that noise or that sky is unknown. A star already refilled for a dug pixel alone is not
        // tested for one again (testDug false): the fill's own grain can sit under the gate, and redrawing the same disc
        // every round would only reroll it. testGlow: whether a bright star's core above its sky counts as its remnant (HoleRadius).
        private (double? HoleRadius, bool Dug) CoreBelowItsSky(in Fit f, int channel, float[] rms, bool testDug = true, bool testGlow = true)
        {
            var cx = (int)Math.Clamp(Math.Round(f.X), 0, _width - 1);
            var cy = (int)Math.Clamp(Math.Round(f.Y), 0, _height - 1);
            var sigma = rms[cy * _width + cx];
            if (!(sigma > 0))
            {
                return (null, false);
            }
            var psf = ChannelPsf(channel, f.Width, f.Beta);
            var core = HoleCore(f, psf);
            var annulus = SkyAnnulus(ReachAt(f, sigma, channel) + 2.0, core + 2.0);
            var plane = _work[channel];
            var sky = AnnulusMedianPlane(plane, f.X, f.Y, annulus, annulus + 6.0, _frame);
            if (!double.IsFinite(sky))
            {
                return (null, false);
            }
            return (HoleRadius(f, plane, core, annulus, sky, sigma, testGlow), FillDugCores && testDug && DugCore(f, channel, sky, annulus));
        }

        // How far out a subtracted star's core is read for a hole: its width, and a burnt-out one's plateau.
        private double HoleCore(in Fit f, MoffatPsf psf)
        {
            var core = Math.Max(1.5, psf.Fwhm);
            return f.Saturated
                ? Math.Max(core, CoreRadius(f, _rms[Math.Clamp((int)Math.Round(f.Y), 0, _height - 1) * _width + Math.Clamp((int)Math.Round(f.X), 0, _width - 1)]))
                : core;
        }

        // Whether the subtraction dug a core pixel (#2449): a pixel within DugCoreSearch px of the fit's centre that sits
        // more than DugPixelSigma of the pixel-to-pixel noise under the annulus sky, where the subtraction took more than
        // DugPixelSigma of it. What the subtraction took is the input less the plate, every model subtracted at that pixel
        // (and where the first fill or an earlier round already replaced it, the input less that fill). A dark pixel the
        // input itself holds, where no model took light, is not one the fit dug and is left alone. The hole test cannot see
        // this: one pixel barely moves the mean over a core.
        // The noise is the annulus's own neighbour differences (NeighbourDifferenceNoise), not the sweep's per-pixel rms.
        // That rms counts the master's correlated noise, and where a crowd or a bright nebula raises it, 2.3 to 7.3 times
        // the neighbour differences at the deepest pits the first version of this trigger left on the Tarantula master: a
        // single dug pixel read against it fell under 4 where the pixel-to-pixel noise put it at 5 and more.
        private bool DugCore(in Fit f, int channel, double sky, double annulus)
        {
            var plate = _work[channel];
            var input = _original[channel];
            var x0 = (int)Math.Round(f.X);
            var y0 = (int)Math.Round(f.Y);
            var r = (int)Math.Ceiling(DugCoreSearch);
            var (top, bottom) = (Math.Max(0, y0 - r), Math.Min(_height - 1, y0 + r));
            var (left, right) = (Math.Max(0, x0 - r), Math.Min(_width - 1, x0 + r));
            // A precheck that skips little: the minimum of the roughly 7 pixels in the search disc is under the annulus
            // MEDIAN almost every time, so the noise below is measured for nearly every subtracted star, channel and round.
            // It only spares a core whose every pixel is at or over its sky.
            var lowest = double.PositiveInfinity;
            for (var y = top; y <= bottom; y++)
            {
                for (var x = left; x <= right; x++)
                {
                    if (InDugCoreSearch(f, x, y))
                    {
                        lowest = Math.Min(lowest, plate[y * _width + x]);
                    }
                }
            }
            if (!(lowest < sky))
            {
                return false;
            }
            var noise = NeighbourDifferenceNoise(plate, f.X, f.Y, annulus, annulus + 6.0);
            if (!(noise > 0))
            {
                return false;
            }
            var depth = DugPixelSigma * noise;
            for (var y = top; y <= bottom; y++)
            {
                for (var x = left; x <= right; x++)
                {
                    var i = y * _width + x;
                    if (InDugCoreSearch(f, x, y) && plate[i] < sky - depth && input[i] - plate[i] > depth)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private bool InDugCoreSearch(in Fit f, int x, int y)
            => (x - f.X) * (x - f.X) + (y - f.Y) * (y - f.Y) <= DugCoreSearch * DugCoreSearch && !IsAbsent(x, y);

        // The pixel-to-pixel noise of a plane over an annulus: 1.4826 times the median magnitude of the differences between
        // horizontal neighbours both inside it, over root 2, the noise #2449 read its pits in. NaN with fewer than
        // MinNoisePairs pairs.
        private double NeighbourDifferenceNoise(float[] plane, double cx, double cy, double inner, double outer)
        {
            var r = (int)Math.Ceiling(outer);
            var x0 = (int)Math.Round(cx);
            var y0 = (int)Math.Round(cy);
            var (top, bottom) = (Math.Max(0, y0 - r), Math.Min(_height - 1, y0 + r));
            var (left, right) = (Math.Max(0, x0 - r), Math.Min(_width - 2, x0 + r - 1));
            using var buffer = ArrayPoolHelper.Rent<float>((2 * r + 1) * (2 * r + 1));
            var diffs = buffer.AsSpan(0, buffer.Length);
            var n = 0;
            bool Inside(int x, int y)
            {
                var d2 = (x - cx) * (x - cx) + (y - cy) * (y - cy);
                return d2 >= inner * inner && d2 <= outer * outer && !IsAbsent(x, y) && float.IsFinite(plane[y * _width + x]);
            }
            for (var y = top; y <= bottom; y++)
            {
                for (var x = left; x <= right; x++)
                {
                    if (Inside(x, y) && Inside(x + 1, y))
                    {
                        diffs[n++] = Math.Abs(plane[y * _width + x + 1] - plane[y * _width + x]);
                    }
                }
            }
            if (n < MinNoisePairs)
            {
                return double.NaN;
            }
            return 1.4826 * StatisticsHelper.NthSmallest(diffs[..n], n / 2) / Math.Sqrt(2.0);
        }

        // When a subtracted star's core in one channel sits more than HoleSigma (sigma over root n) below that channel's
        // median in an annulus beyond the star (sky): the radius out to which the plate is still below its sky (rings
        // averaging under -0.5 sigma). Null when there is no hole.
        private double? HoleRadius(in Fit f, float[] plane, double core, double annulus, double sky, double sigma, bool testGlow)
        {
            var z = RingMean(plane, f.X, f.Y, 0.0, core, sky, sigma, out var n) * Math.Sqrt(n);
            // A core above its sky is a remnant (the glow disc a bright star's halo left); refilled like a hole on stars
            // bright enough to leave one, where on a faint star a positive core is as likely the structure under it.
            var remnant = testGlow && z > HoleSigma && f.Significance >= RemnantSigma;
            if (n == 0 || (z >= -HoleSigma && !remnant))
            {
                return null;
            }
            var radius = core;
            for (var ring = Math.Ceiling(core); ring < annulus; ring += 1.0)
            {
                radius = ring + 1.0;
                var ringMean = RingMean(plane, f.X, f.Y, ring, ring + 1.0, sky, sigma, out var m);
                if (m == 0 || (remnant ? ringMean <= 0.5 : ringMean >= -0.5))
                {
                    radius = ring;
                    break;
                }
            }
            return radius;
        }

        // The mean of (plane - sky) / sigma over pixels inner <= d < outer from the centre (inner 0 includes the centre).
        private double RingMean(float[] plane, double cx, double cy, double inner, double outer, double sky, double sigma, out int count)
        {
            double sum = 0;
            count = 0;
            var r = (int)Math.Ceiling(outer);
            var x0 = (int)Math.Round(cx);
            var y0 = (int)Math.Round(cy);
            for (var y = Math.Max(0, y0 - r); y <= Math.Min(_height - 1, y0 + r); y++)
            {
                for (var x = Math.Max(0, x0 - r); x <= Math.Min(_width - 1, x0 + r); x++)
                {
                    var d2 = (x - cx) * (x - cx) + (y - cy) * (y - cy);
                    if (d2 >= inner * inner && d2 < outer * outer && !IsAbsent(x, y) && float.IsFinite(plane[y * _width + x]))
                    {
                        sum += (plane[y * _width + x] - sky) / sigma;
                        count++;
                    }
                }
            }
            return count > 0 ? sum / count : 0.0;
        }

        // The worst channel's core, filled or not, in sigma over root n against its own annulus sky: the sweep's own test
        // (its core per channel, a saturated star's plateau), against the noise the sweep read before its rounds (_channelRms), so
        // the report counts what the sweep could see.
        private double ChannelHoleDepth(in Fit f, double holeRadius)
        {
            var cx = (int)Math.Clamp(Math.Round(f.X), 0, _width - 1);
            var cy = (int)Math.Clamp(Math.Round(f.Y), 0, _height - 1);
            var worst = double.PositiveInfinity;
            for (var c = 0; c < _channels; c++)
            {
                var sigma = _channelRms[c][cy * _width + cx];
                if (!(sigma > 0))
                {
                    continue;
                }
                var psf = ChannelPsf(c, f.Width, f.Beta);
                var core = Math.Max(Math.Max(1.5, psf.Fwhm), f.Saturated ? holeRadius : 0.0);
                var annulus = SkyAnnulus(ReachAt(f, sigma, c) + 2.0, core + 2.0);
                var sky = AnnulusMedianPlane(_work[c], f.X, f.Y, annulus, annulus + 6.0, _frame);
                if (!double.IsFinite(sky))
                {
                    continue;
                }
                var mean = RingMean(_work[c], f.X, f.Y, 0.0, core, sky, sigma, out var n);
                if (n > 0)
                {
                    worst = Math.Min(worst, mean * Math.Sqrt(n));
                }
            }
            return double.IsFinite(worst) ? worst : double.NaN;
        }

        /// <summary>A square window of a plane about a star: its pixels, their weights and their coordinates.</summary>
        private sealed record Window(int CentreX, int CentreY, int Radius, int[] Xs, int[] Ys, double[] Values, double[] Weights);

        // Cut to the ground (#2378): a window that reaches past it lacks those rows and columns, as one at the frame's edge does. A narrow one is
        // as wide as it is asked for, any other holds sky enough about the star to say how high that is.
        private Window? CutWindow(PointSource s, double radius, double saturationCut, in PixelRect ground, double? atX = null, double? atY = null, float[]? plane = null, bool narrow = false)
        {
            plane ??= _lum;
            var r = narrow ? (int)Math.Ceiling(radius) : (int)Math.Clamp(Math.Ceiling(radius) + 2, Math.Ceiling(2.5 * lumPsf.Fwhm), MaxFitRadius);
            var cx = (int)Math.Round(atX ?? s.X);
            var cy = (int)Math.Round(atY ?? s.Y);
            // The window's rows and columns are known before a pixel is read, so its four arrays are made at their size.
            // Grown as lists and then copied, they cost three times that for every window of every star (#2345).
            var box = Square(ground, cx, cy, r, write: false);
            var (top, bottom) = (box.Top, box.Bottom - 1);
            var (left, right) = (box.Left, box.Right - 1);
            var count = box.Width * box.Height;
            var xs = new int[count];
            var ys = new int[count];
            var vs = new double[count];
            var ws = new double[count];
            var weighted = 0;
            var k = 0;
            for (var y = top; y <= bottom; y++)
            {
                for (var x = left; x <= right; x++)
                {
                    var i = y * _width + x;
                    var v = plane[i];
                    // Saturation is judged on the luminance even when a channel is being solved.
                    var usable = float.IsFinite(v) && !IsAbsent(x, y) && _lum[i] < saturationCut;
                    xs[k] = x;
                    ys[k] = y;
                    vs[k] = usable ? v : 0.0;
                    ws[k] = usable ? 1.0 : 0.0;
                    weighted += usable ? 1 : 0;
                    k++;
                }
            }
            return weighted >= 12 ? new Window(cx, cy, r, xs, ys, vs, ws) : null;
        }

        /// <summary>Point sources bucketed by position, for "is anything within r of here".</summary>
        private sealed class PointGrid
        {
            private readonly Dictionary<long, List<int>> _cells = new Dictionary<long, List<int>>();
            private readonly IReadOnlyList<PointSource> _points;
            private readonly double _cell;

            public PointGrid(IReadOnlyList<PointSource> points, double cell)
            {
                _points = points;
                _cell = Math.Max(1.0, cell);
                for (var i = 0; i < points.Count; i++)
                {
                    var key = Key((int)Math.Floor(points[i].X / _cell), (int)Math.Floor(points[i].Y / _cell));
                    if (!_cells.TryGetValue(key, out var list))
                    {
                        list = new List<int>();
                        _cells[key] = list;
                    }
                    list.Add(i);
                }
            }

            private static long Key(int cx, int cy) => ((long)cy << 32) ^ (uint)cx;

            public void ForEachWithin(double x, double y, double radius, Action<int> visit)
            {
                var reach = (int)Math.Ceiling(radius / _cell);
                var cx = (int)Math.Floor(x / _cell);
                var cy = (int)Math.Floor(y / _cell);
                var r2 = radius * radius;
                for (var gy = cy - reach; gy <= cy + reach; gy++)
                {
                    for (var gx = cx - reach; gx <= cx + reach; gx++)
                    {
                        if (!_cells.TryGetValue(Key(gx, gy), out var list))
                        {
                            continue;
                        }
                        foreach (var i in list)
                        {
                            var dx = _points[i].X - x;
                            var dy = _points[i].Y - y;
                            if (dx * dx + dy * dy <= r2)
                            {
                                visit(i);
                            }
                        }
                    }
                }
            }

            public bool AnyWithin(double x, double y, double radius, int except = -1)
            {
                var reach = (int)Math.Ceiling(radius / _cell);
                var cx = (int)Math.Floor(x / _cell);
                var cy = (int)Math.Floor(y / _cell);
                var r2 = radius * radius;
                for (var gy = cy - reach; gy <= cy + reach; gy++)
                {
                    for (var gx = cx - reach; gx <= cx + reach; gx++)
                    {
                        if (!_cells.TryGetValue(Key(gx, gy), out var list))
                        {
                            continue;
                        }
                        foreach (var i in list)
                        {
                            if (i == except)
                            {
                                continue;
                            }
                            var dx = _points[i].X - x;
                            var dy = _points[i].Y - y;
                            if (dx * dx + dy * dy < r2)
                            {
                                return true;
                            }
                        }
                    }
                }
                return false;
            }
        }

        /// <summary>A star model over a window: the PSF times an amplitude on a plane of sky.</summary>
        private readonly record struct LinearResult(
            double X, double Y, double Width, double Amplitude, double Sky, double SkyX, double SkyY,
            int WindowX, int WindowY, int Radius, double Cost, double Beta = double.NaN)
        {
            public double SkyAt(int x, int y) => Sky + SkyX * (x - WindowX) + SkyY * (y - WindowY);
        }

        // Centre and width (and with fitBeta, beta) by Levenberg-Marquardt, with amplitude and sky solved linearly inside
        // each evaluation. Width and beta are fitted as logarithms, so neither can go negative.
        private static LinearResult? FitNonlinear(Window w, double alpha, double beta, double x0, double y0, bool fitBeta, bool fitWidth = true, RadialCorrection? corr = null)
        {
            var n = w.Values.Length;
            MoffatPsf Psf(ReadOnlySpan<double> p) => new MoffatPsf(fitWidth ? alpha * Math.Exp(p[2]) : alpha, fitBeta ? Math.Exp(p[3]) : beta);
            void Residuals(ReadOnlySpan<double> p, Span<double> dst)
            {
                var r = SolveLinear(w, Psf(p), p[0], p[1], corr, dst);
                if (!double.IsFinite(r.Cost))
                {
                    dst.Fill(1e6);
                }
            }
            double[] initial = fitBeta ? new[] { x0, y0, 0.0, Math.Log(beta) } : fitWidth ? new[] { x0, y0, 0.0 } : new[] { x0, y0 };
            double[] step = fitBeta ? new[] { 0.02, 0.02, 0.01, 0.02 } : fitWidth ? new[] { 0.02, 0.02, 0.01 } : new[] { 0.02, 0.02 };
            var fitted = LevenbergMarquardt.Fit(initial, n, Residuals, step, maxIterations: 40, relativeTolerance: 1e-7);
            var p = fitted.Parameters;
            if (!p.All(double.IsFinite))
            {
                return null;
            }
            var psf = Psf(p);
            var final = SolveLinear(w, psf, p[0], p[1], corr);
            return final with { Width = fitWidth ? Math.Exp(p[2]) : 1.0, Beta = psf.Beta };
        }

        // Below the non-linear threshold: the found centre, and the best of a coarse grid of widths. A wide width wins
        // only when it is decisively better, so noise cannot call a faint star a knot.
        private static LinearResult? FitOnGrid(Window w, double alpha, double beta, double x0, double y0, out double gain, RadialCorrection? corr = null)
        {
            LinearResult? best = null;
            LinearResult? typical = null;
            foreach (var scale in WidthGrid)
            {
                var r = SolveLinear(w, new MoffatPsf(alpha * scale, beta), x0, y0, corr) with { Width = scale };
                if (scale == 1.0)
                {
                    typical = r;
                }
                if (best is not { } b || r.Cost < b.Cost)
                {
                    best = r;
                }
            }
            gain = typical is { } t && best is { } bb ? t.Cost - bb.Cost : 0.0;
            // A width under the knot gate is taken as fitted. One at or past it calls the source structure, so it must
            // beat the best star-like width decisively (Cost is half the weighted sum of squares in the plane's units,
            // compared in the window's own noise), or noise would call a faint star a knot.
            if (best is { Width: >= 1.4 } wide)
            {
                LinearResult? starLike = null;
                foreach (var scale in WidthGrid)
                {
                    if (scale >= 1.4)
                    {
                        continue;
                    }
                    var r = SolveLinear(w, new MoffatPsf(alpha * scale, beta), x0, y0, corr) with { Width = scale };
                    if (starLike is not { } sl || r.Cost < sl.Cost)
                    {
                        starLike = r;
                    }
                }
                if (starLike is { } star)
                {
                    var noise2 = Math.Max(star.Cost * 2.0 / Math.Max(1, w.Weights.Count(static v => v > 0)), 1e-30);
                    if ((star.Cost - wide.Cost) * 2.0 / noise2 < 25.0)
                    {
                        return star;
                    }
                }
            }
            return best;
        }

        /// <summary>Two stars of one PSF on a plane of sky.</summary>
        private readonly record struct PairResult(double A1, double A2, double Sky, double SkyX, double SkyY, double Cost);

        // A blend the matched filter merged: two stars at the field's PSF, started either side of the blob's centroid
        // along its long axis (two equal points 2d apart have second moments sigma^2 + d^2 and sigma^2), their centres by
        // Levenberg-Marquardt with both amplitudes and the sky solved linearly. Taken only where both are real stars at
        // a sane separation and the pair explains the window decisively better than one star at the field's width and no
        // worse than the wide fit that called the source a knot; the pair is then subtracted, its fainter star as the
        // fit's companion. Null otherwise, and the source stays a knot.
        private Fit? FitPair(PointSource s, LinearResult wide, double sigma, in PixelRect ground)
        {
            var fwhmPx = LumPsf(1.0).Fwhm;
            var radius = Math.Max(wide.Radius, 4.0 * fwhmPx);
            if (CutWindow(s, radius, double.PositiveInfinity, ground, wide.X, wide.Y) is not { } window
                || FitNonlinear(window, _lumAlpha, _beta, wide.X, wide.Y, fitBeta: false, fitWidth: false, corr: _correction) is not { } single)
            {
                return null;
            }
            var near = 2.0 * fwhmPx;
            double sw = 0, sx = 0, sy = 0;
            for (var i = 0; i < window.Values.Length; i++)
            {
                var dx = window.Xs[i] - wide.X;
                var dy = window.Ys[i] - wide.Y;
                if (window.Weights[i] <= 0 || dx * dx + dy * dy > near * near)
                {
                    continue;
                }
                var v = Math.Max(0.0, window.Values[i] - single.SkyAt(window.Xs[i], window.Ys[i]));
                sw += v;
                sx += v * window.Xs[i];
                sy += v * window.Ys[i];
            }
            if (!(sw > 0))
            {
                return null;
            }
            var mx = sx / sw;
            var my = sy / sw;
            double cxx = 0, cyy = 0, cxy = 0;
            for (var i = 0; i < window.Values.Length; i++)
            {
                var dx = window.Xs[i] - wide.X;
                var dy = window.Ys[i] - wide.Y;
                if (window.Weights[i] <= 0 || dx * dx + dy * dy > near * near)
                {
                    continue;
                }
                var v = Math.Max(0.0, window.Values[i] - single.SkyAt(window.Xs[i], window.Ys[i]));
                cxx += v * (window.Xs[i] - mx) * (window.Xs[i] - mx);
                cyy += v * (window.Ys[i] - my) * (window.Ys[i] - my);
                cxy += v * (window.Xs[i] - mx) * (window.Ys[i] - my);
            }
            cxx /= sw;
            cyy /= sw;
            cxy /= sw;
            // The two eigenvalues differ by twice this; that difference is d^2 for a pair 2d apart.
            var spread = Math.Sqrt(0.25 * (cxx - cyy) * (cxx - cyy) + cxy * cxy);
            var d = Math.Sqrt(2.0 * spread);
            if (d < 0.25 * fwhmPx)
            {
                return null;
            }
            var angle = 0.5 * Math.Atan2(2.0 * cxy, cxx - cyy);
            var ux = Math.Cos(angle);
            var uy = Math.Sin(angle);
            var psf = LumPsf(1.0);
            void Residuals(ReadOnlySpan<double> p, Span<double> dst)
            {
                var r = SolvePair(window, psf, p[0], p[1], p[2], p[3], _correction, dst);
                if (!double.IsFinite(r.Cost))
                {
                    dst.Fill(1e6);
                }
            }
            var fitted = LevenbergMarquardt.Fit(
                new[] { mx + d * ux, my + d * uy, mx - d * ux, my - d * uy }, window.Values.Length, Residuals,
                new[] { 0.02, 0.02, 0.02, 0.02 }, maxIterations: 40, relativeTolerance: 1e-7);
            var q = fitted.Parameters;
            if (!q.All(double.IsFinite))
            {
                return null;
            }
            var pair = SolvePair(window, psf, q[0], q[1], q[2], q[3], _correction);
            var separation = Math.Sqrt((q[0] - q[2]) * (q[0] - q[2]) + (q[1] - q[3]) * (q[1] - q[3]));
            var used = Math.Max(1, window.Weights.Count(static v => v > 0));
            var noise2 = Math.Max(pair.Cost * 2.0 / used, 1e-30);
            if (!(pair.A1 > 3.0 * sigma && pair.A2 > 3.0 * sigma)
                || separation < 0.5 * fwhmPx || separation > 3.0 * fwhmPx
                || Math.Abs(q[0] - wide.X) > 2.5 * fwhmPx || Math.Abs(q[1] - wide.Y) > 2.5 * fwhmPx
                || Math.Abs(q[2] - wide.X) > 2.5 * fwhmPx || Math.Abs(q[3] - wide.Y) > 2.5 * fwhmPx
                || (single.Cost - pair.Cost) * 2.0 / noise2 < 25.0
                || pair.Cost > wide.Cost)
            {
                return null;
            }
            var (px, py, cx2, cy2) = pair.A1 >= pair.A2 ? (q[0], q[1], q[2], q[3]) : (q[2], q[3], q[0], q[1]);
            var fit = new Fit
            {
                X = px,
                Y = py,
                Width = 1.0,
                Beta = _beta,
                Amplitude = Math.Max(pair.A1, pair.A2),
                Sky = pair.Sky,
                SkyX = pair.SkyX,
                SkyY = pair.SkyY,
                WindowX = window.CentreX,
                WindowY = window.CentreY,
                FitRadius = window.Radius,
                Significance = s.Significance,
                Plateau = double.NaN,
                CompanionX = cx2,
                CompanionY = cy2,
                ChannelAmplitudes = new double[_channels],
                CompanionAmplitudes = new double[_channels],
                Ground = ground,
            };
            fit.SubtractRadius = (int)Math.Clamp(
                Math.Ceiling(Math.Max(psf.RadiusAtLevel(fit.Amplitude, 0.1 * sigma), _correction is { } table ? table.Reach : 0.0)),
                window.Radius, MaxSubtractRadius);
            for (var c = 0; c < _channels; c++)
            {
                if (CutWindow(s, window.Radius, double.PositiveInfinity, ground, px, py, _work[c], narrow: true) is { } cw)
                {
                    var r = SolvePair(cw, ChannelPsf(c, 1.0), px, py, cx2, cy2, ChannelCorrection(c));
                    fit.ChannelAmplitudes[c] = double.IsFinite(r.A1) ? r.A1 : 0.0;
                    fit.CompanionAmplitudes[c] = double.IsFinite(r.A2) ? r.A2 : 0.0;
                }
            }
            // The pair passes the same overshoot guard as a single fit (#1867): either star past OvershootMargin times its channel's
            // ceiling is a pair that ran away, not two stars, and the source stays a knot.
            if (AmplitudeOvershoots(fit.Amplitude, fit.ChannelAmplitudes, _fullScale) || AmplitudeOvershoots(fit.Amplitude, fit.CompanionAmplitudes, _fullScale))
            {
                return null;
            }
            fit.Outcome = StarFitOutcome.Subtracted;
            AddModel(fit, -1);
            return fit;
        }

        // Both amplitudes, the sky level and its slope by weighted least squares for two fixed centres of one PSF;
        // writes the weighted residuals into destination when given. NaN amplitudes when the system is singular.
        private static PairResult SolvePair(Window w, MoffatPsf psf, double x1, double y1, double x2, double y2, RadialCorrection? corr, Span<double> destination = default)
        {
            const int M = 5;
            Span<double> ata = stackalloc double[M * M];
            Span<double> atb = stackalloc double[M];
            Span<double> row = stackalloc double[M];
            ata.Clear();
            atb.Clear();
            var n = w.Values.Length;
            // A solve is one evaluation of a fit and a fit evaluates some hundreds of times a star, so rows made per solve
            // were most of what the remover allocated (#2345). The rented rows are NOT cleared: b1 and b2 are written before
            // they are read, and both only where the pixel's weight is above zero.
            using var rows = ArrayPoolHelper.Rent<double>(2 * n);
            var b1 = rows.AsSpan(0, n);
            var b2 = rows.AsSpan(n, n);
            for (var i = 0; i < n; i++)
            {
                if (w.Weights[i] <= 0)
                {
                    continue;
                }
                b1[i] = corr is null ? psf.PixelMean(w.Xs[i], w.Ys[i], x1, y1) : corr.Model(psf, w.Xs[i], w.Ys[i], x1, y1);
                b2[i] = corr is null ? psf.PixelMean(w.Xs[i], w.Ys[i], x2, y2) : corr.Model(psf, w.Xs[i], w.Ys[i], x2, y2);
                row[0] = b1[i];
                row[1] = b2[i];
                row[2] = 1.0;
                row[3] = w.Xs[i] - w.CentreX;
                row[4] = w.Ys[i] - w.CentreY;
                for (var a = 0; a < M; a++)
                {
                    atb[a] += row[a] * w.Values[i];
                    for (var b = 0; b < M; b++)
                    {
                        ata[a * M + b] += row[a] * row[b];
                    }
                }
            }
            Span<double> sol = stackalloc double[M];
            if (!Solve(ata, atb, sol, M))
            {
                return new PairResult(double.NaN, double.NaN, double.NaN, 0, 0, double.NaN);
            }
            var cost = 0.0;
            for (var i = 0; i < n; i++)
            {
                var resid = 0.0;
                if (w.Weights[i] > 0)
                {
                    resid = w.Values[i] - (sol[0] * b1[i] + sol[1] * b2[i] + sol[2] + sol[3] * (w.Xs[i] - w.CentreX) + sol[4] * (w.Ys[i] - w.CentreY));
                    cost += resid * resid;
                }
                if (!destination.IsEmpty)
                {
                    destination[i] = resid;
                }
            }
            return new PairResult(sol[0], sol[1], sol[2], sol[3], sol[4], 0.5 * cost);
        }

        // Solves amplitude, sky level and sky slope by weighted least squares for a fixed PSF and centre; writes the
        // weighted residuals into destination when given. A bent sky has the three terms of second order as well.
        private static LinearResult SolveLinear(Window w, MoffatPsf psf, double x0, double y0, RadialCorrection? corr = null, Span<double> destination = default, bool bent = false)
        {
            var terms = bent ? 7 : 4;
            Span<double> ata = stackalloc double[terms * terms];
            Span<double> atb = stackalloc double[terms];
            ata.Clear();
            atb.Clear();
            var n = w.Values.Length;
            // Rented, not cleared (see SolvePair, #2345): basis[i] is written before it is read, only where the weight is above zero.
            using var rows = ArrayPoolHelper.Rent<double>(n);
            var basis = rows.AsSpan();
            Span<double> row = stackalloc double[terms];
            for (var i = 0; i < n; i++)
            {
                if (w.Weights[i] <= 0)
                {
                    continue;
                }
                var p = corr is null ? psf.PixelMean(w.Xs[i], w.Ys[i], x0, y0) : corr.Model(psf, w.Xs[i], w.Ys[i], x0, y0);
                basis[i] = p;
                row[0] = p;
                row[1] = 1.0;
                row[2] = w.Xs[i] - w.CentreX;
                row[3] = w.Ys[i] - w.CentreY;
                if (bent)
                {
                    (row[4], row[5], row[6]) = (row[2] * row[2], row[2] * row[3], row[3] * row[3]);
                }
                for (var a = 0; a < terms; a++)
                {
                    atb[a] += row[a] * w.Values[i];
                    for (var b = 0; b < terms; b++)
                    {
                        ata[a * terms + b] += row[a] * row[b];
                    }
                }
            }
            Span<double> sol = stackalloc double[terms];
            if (!Solve(ata, atb, sol, terms))
            {
                // A window too small or too flat for a slope: amplitude and level alone.
                Span<double> ata2 = stackalloc double[] { ata[0], ata[1], ata[terms], ata[terms + 1] };
                Span<double> atb2 = stackalloc double[] { atb[0], atb[1] };
                Span<double> sol2 = stackalloc double[2];
                if (!Solve(ata2, atb2, sol2, 2))
                {
                    return new LinearResult(x0, y0, 1.0, double.NaN, double.NaN, 0, 0, w.CentreX, w.CentreY, w.Radius, double.NaN);
                }
                sol[0] = sol2[0];
                sol[1] = sol2[1];
                sol[2..].Clear();
            }
            var cost = 0.0;
            for (var i = 0; i < n; i++)
            {
                var resid = 0.0;
                if (w.Weights[i] > 0)
                {
                    var (dx, dy) = (w.Xs[i] - w.CentreX, w.Ys[i] - w.CentreY);
                    var model = sol[0] * basis[i] + sol[1] + sol[2] * dx + sol[3] * dy;
                    if (bent)
                    {
                        model += sol[4] * dx * dx + sol[5] * dx * dy + sol[6] * dy * dy;
                    }
                    resid = w.Values[i] - model;
                    cost += resid * resid;
                }
                if (!destination.IsEmpty)
                {
                    destination[i] = resid;
                }
            }
            return new LinearResult(x0, y0, 1.0, sol[0], sol[1], sol[2], sol[3], w.CentreX, w.CentreY, w.Radius, 0.5 * cost);
        }

        // Gaussian elimination with partial pivoting on an m x m system; false when singular.
        private static bool Solve(Span<double> a, Span<double> b, Span<double> x, int m)
        {
            Span<double> mat = stackalloc double[m * m];
            Span<double> rhs = stackalloc double[m];
            a[..(m * m)].CopyTo(mat);
            b[..m].CopyTo(rhs);
            var scale = 0.0;
            for (var i = 0; i < m; i++)
            {
                scale = Math.Max(scale, Math.Abs(mat[i * m + i]));
            }
            for (var col = 0; col < m; col++)
            {
                var pivot = col;
                for (var r = col + 1; r < m; r++)
                {
                    if (Math.Abs(mat[r * m + col]) > Math.Abs(mat[pivot * m + col]))
                    {
                        pivot = r;
                    }
                }
                if (!(Math.Abs(mat[pivot * m + col]) > 1e-12 * Math.Max(scale, 1e-300)))
                {
                    return false;
                }
                if (pivot != col)
                {
                    for (var k = 0; k < m; k++)
                    {
                        (mat[col * m + k], mat[pivot * m + k]) = (mat[pivot * m + k], mat[col * m + k]);
                    }
                    (rhs[col], rhs[pivot]) = (rhs[pivot], rhs[col]);
                }
                for (var r = col + 1; r < m; r++)
                {
                    var f = mat[r * m + col] / mat[col * m + col];
                    for (var k = col; k < m; k++)
                    {
                        mat[r * m + k] -= f * mat[col * m + k];
                    }
                    rhs[r] -= f * rhs[col];
                }
            }
            for (var r = m - 1; r >= 0; r--)
            {
                var sum = rhs[r];
                for (var k = r + 1; k < m; k++)
                {
                    sum -= mat[r * m + k] * x[k];
                }
                x[r] = sum / mat[r * m + r];
            }
            return true;
        }

        private BitMatrix BuildSubtractedMask(List<Fit> fits)
        {
            var mask = new BitMatrix(_height, _width);
            foreach (var f in fits)
            {
                if (f.Outcome != StarFitOutcome.Subtracted)
                {
                    continue;
                }
                var cx = (int)Math.Round(f.X);
                var cy = (int)Math.Round(f.Y);
                var sigma = Math.Max(_rms[Math.Clamp(cy, 0, _height - 1) * _width + Math.Clamp(cx, 0, _width - 1)], 1e-12);
                var r = (int)Math.Ceiling(ReachAt(f, 0.1 * sigma));
                StampDisc(mask, cx, cy, Math.Min(r, f.SubtractRadius));
                if (f.CompanionAmplitudes is not null)
                {
                    StampDisc(mask, (int)Math.Round(f.CompanionX), (int)Math.Round(f.CompanionY), Math.Min(r, f.SubtractRadius));
                }
            }
            AddSpikePlaces(mask);
            return mask;
        }

        private void AddSpikePlaces(BitMatrix mask)
        {
            if (_spikePlaces is not { } places)
            {
                return;
            }
            for (var y = 0; y < _height; y++)
            {
                var into = mask.RowWords(y);
                var from = places.RowWords(y);
                for (var w = 0; w < into.Length; w++)
                {
                    into[w] |= from[w];
                }
            }
        }

        // Of what is spared only the pixels within core of the centre are stamped.
        private void StampDisc(BitMatrix mask, int cx, int cy, double radius, BitMatrix? spared = null, double core = -1.0)
        {
            var r = (int)Math.Ceiling(radius);
            var r2 = radius * radius;
            for (var y = Math.Max(0, cy - r); y <= Math.Min(_height - 1, cy + r); y++)
            {
                for (var x = Math.Max(0, cx - r); x <= Math.Min(_width - 1, cx + r); x++)
                {
                    var dx = x - cx;
                    var dy = y - cy;
                    if (dx * dx + dy * dy <= r2 && !IsAbsent(x, y) && !(spared is { } kept && kept[y, x] && Math.Sqrt(dx * dx + dy * dy) > core))
                    {
                        mask[y, x] = true;
                    }
                }
            }
        }

        // The small nebulae left standing: where a source too wide for a star was left as structure, unless the catalogue cannot say of it or has
        // stars enough there for all of its light, or where the fit of one it has no star for slid off, each out to the light's own width about
        // where the fit came to. What stands there is no star's leftover, though a star beside it or in it was taken: a small double nebula by
        // the Tarantula lost half of itself to the clean-up after its neighbour, and the Ghost Head a lobe after its own star. And of a nebula that a bright
        // star lights (#2915, no catalogue needed) the star's filled place and its rim, where it is brightest: NGC 2023 was filled as what its star left.
        // No further out, where the fill of the next star may have to go: 42 Orionis kept a hole beside it.
        private BitMatrix NebulaeKept(List<Fit> fits, List<CatalogueFinding> said, int secondFrom, bool catalogued)
        {
            var kept = new BitMatrix(_height, _width);
            for (var i = 0; i < fits.Count; i++)
            {
                var f = fits[i];
                if (f.NebulaFromPx > 0)
                {
                    StampDisc(kept, (int)Math.Round(f.X), (int)Math.Round(f.Y), f.NebulaFromPx + NebulaRimPx);
                }
                if (catalogued && f.StructureWidth > 0 && (f.Outcome == StarFitOutcome.Knot ? said[i].Word is not CatalogueWord.Silent && !IsGroup(said[i], f.StructureWidth) : f.Outcome == StarFitOutcome.NoFit && said[i].Word is CatalogueWord.NoStar)
                    && !(i >= secondFrom && IsLeftOfAStar(f, fits)))
                {
                    StampDisc(kept, (int)Math.Round(f.X), (int)Math.Round(f.Y), Math.Min(f.StructureWidth * lumPsf.Fwhm, SkyAnnulusMax));
                }
            }
            return kept;
        }

        // What only shows once a star is taken out, where the fill looks after that star, no wider than the star's own disc and at most half as
        // bright: the star's form left it, and no nebula did. It is the arc of a star's coma, or the red that a lens throws out of focus beside
        // the rest (three times as wide as the green, and up to 6 px off, on the 24 mm photo of the Carina Nebula of 2025-01-14). Kept from the
        // fill such smudges stood beside the bright stars of every photo (measured 2026-12-24). A glow wider than the star's disc stays kept.
        private bool IsLeftOfAStar(in Fit found, List<Fit> fits)
        {
            var width = found.StructureWidth * lumPsf.Fwhm;
            foreach (ref readonly var star in CollectionsMarshal.AsSpan(fits))
            {
                if (star.Outcome != StarFitOutcome.Subtracted || star.FromCatalogue || star.Significance < LeftoverOf * found.Significance)
                {
                    continue;
                }
                var (dx, dy) = (star.X - found.X, star.Y - found.Y);
                if (dx * dx + dy * dy > MaxSubtractRadius * MaxSubtractRadius)
                {
                    continue;
                }
                var reach = FillReach(star, Math.Max(_rms[CentreIndex(star)], 1e-12));
                if (dx * dx + dy * dy <= reach * reach && width <= 2.0 * reach)
                {
                    return true;
                }
            }
            return false;
        }

        // The pixel under a fit's centre, or the photo's nearest to it.
        private int CentreIndex(in Fit f) => (int)Math.Clamp(Math.Round(f.Y), 0, _height - 1) * _width + (int)Math.Clamp(Math.Round(f.X), 0, _width - 1);

        // How far from a star the fill looks for what its subtraction left. A profile star's model is its own light, so only its residual where
        // it dominates is a failure worth filling, judged against the plate around that: flagged out to its full reach against the far sky its
        // profile was measured from, the M42 nebula under an Orion star was filled as a disc 110 px across.
        private double FillReach(in Fit f, double sigma)
        {
            var psf = LumPsf(f.Width, f.Beta);
            // A star that goes by its own light only for being bright is looked after as far out as by the form: its spikes stood from 8 px on (#2915).
            var reach = f is { HeightsHold: true, Heights: { } heights }
                ? Math.Max(psf.RadiusAtLevel(heights.Average(), sigma), f.PlateauRadius + 1.5 * psf.Fwhm)
                : f.Profile is not null
                    ? Math.Max(ReachAt(f, ProfileFlagSigma * sigma), f.PlateauRadius + 1.5 * psf.Fwhm)
                    : Math.Max(ReachAt(f, sigma), 1.5 * psf.Fwhm);
            return f.CompanionAmplitudes is null
                ? reach
                : reach + Math.Sqrt((f.CompanionX - f.X) * (f.CompanionX - f.X) + (f.CompanionY - f.Y) * (f.CompanionY - f.Y));
        }

        // Per subtracted star: the smoothed residual beyond the threshold inside where its model passes one sigma, and
        // for a saturated star the core where its wing model passes the plateau; grown by a pixel.
        private BitMatrix BuildInpaintMask(List<Fit> fits, BitMatrix? nebulae)
        {
            var n = _width * _height;
            var above = new float[n];
            for (var i = 0; i < n; i++)
            {
                above[i] = _rms[i] > 0 ? (_lum[i] - _sky[i]) / _rms[i] : 0f;
            }
            var smoothed = BoxMean3(above);
            var smoothNoise = PointSourceFinder.RobustSigma(smoothed, _absent, _width);
            var threshold = options.InpaintSigma * (float.IsFinite(smoothNoise) && smoothNoise > 0 ? smoothNoise : 1f / 3f);

            var mask = new BitMatrix(_height, _width);
            foreach (var f in fits)
            {
                if (f.Outcome != StarFitOutcome.Subtracted)
                {
                    continue;
                }
                var cx = (int)Math.Round(f.X);
                var cy = (int)Math.Round(f.Y);
                var centre = CentreIndex(f);
                var sigma = Math.Max(_rms[centre], 1e-12);
                var psf = LumPsf(f.Width, f.Beta);
                var profileStar = f.Profile is not null;
                var reach = FillReach(f, sigma);
                var around = profileStar ? AnnulusMedian(f.X, f.Y, reach, reach + 4.0, _frame) : double.NaN;
                // A nebula that the star lights is no misfit of the star's: its place is filled as far as its light counts beside the nebula (NebulaFromPx).
                var r = f.FromCatalogue || f.NebulaFromPx > 0 ? -1 : (int)Math.Ceiling(reach);
                for (var y = Math.Max(0, cy - r); y <= Math.Min(_height - 1, cy + r); y++)
                {
                    for (var x = Math.Max(0, cx - r); x <= Math.Min(_width - 1, cx + r); x++)
                    {
                        var dx = x - cx;
                        var dy = y - cy;
                        if (dx * dx + dy * dy > reach * reach || IsAbsent(x, y))
                        {
                            continue;
                        }
                        // Against the star's own sky, not the map's: a star on a nebula is judged against the nebula
                        // under it. Both skies are smooth over three pixels, so the smoothed residual shifts by their
                        // difference.
                        var i = y * _width + x;
                        var ownSky = (profileStar ? around : f.Sky) + f.SkyX * (x - f.WindowX) + f.SkyY * (y - f.WindowY);
                        var shift = _rms[i] > 0 ? (_sky[i] - ownSky) / _rms[i] : 0.0;
                        var ownSmoothed = _rms[i] > 0 ? smoothed[i] + shift : 0.0;
                        // And pixel by pixel: a bright star's core misfit alternates sign from pixel to pixel, which the
                        // three-pixel mean averages away (eta Car's 132-sigma star left +-3,000 ADU, nine sigma, unflagged).
                        var ownPixel = _rms[i] > 0 ? above[i] + shift : 0.0;
                        if (Math.Abs(ownSmoothed) > threshold || Math.Abs(ownPixel) > PixelFlagSigma)
                        {
                            // On a nebula left standing, light past the star's own there is the nebula's, not a misfit of the star's.
                            if (nebulae is { } kept && kept[y, x] && !profileStar && ownPixel * _rms[i] > f.Amplitude * Model(psf, x, y, f.X, f.Y))
                            {
                                continue;
                            }
                            mask[y, x] = true;
                        }
                    }
                }
                if (f.Saturated)
                {
                    var core = CoreRadius(f, sigma);
                    // A pixel past that ring: a star is brighter on some sides, and a white arc stood at the edge of the fill in NGC 2023.
                    StampDisc(mask, cx, cy, Math.Max(core + 2.0, f.NebulaFromPx + 1.0));
                }
                else if (CoreBelowSky(f, psf, Math.Max(_holeNoise[centre], 1e-12)) is { } holeRadius)
                {
                    // The goal's one forbidden artefact: a core left below the plate's own sky around it. Filled from
                    // around instead of left as subtracted.
                    StampDisc(mask, cx, cy, holeRadius + 1.0);
                }
            }
            AddSpikePlaces(mask);
            mask.DilateSquare(1);
            foreach (var f in fits)
            {
                if (f.Outcome != StarFitOutcome.Subtracted || f.FromCatalogue || f.Profile is not null)
                {
                    continue;
                }
                var psf = LumPsf(f.Width, f.Beta);
                var (cx, cy) = ((int)Math.Clamp(Math.Round(f.X), 0, _width - 1), (int)Math.Clamp(Math.Round(f.Y), 0, _height - 1));
                var lit = EnclosedSigma * Math.Max(_holeNoise[cy * _width + cx], 1e-12);
                CloseGaps(mask, cx, cy, (int)Math.Ceiling(psf.RadiusAtLevel(f.Amplitude, lit)),
                    (x, y) => f.Amplitude * Model(psf, x, y, f.X, f.Y) >= lit);
            }
            if (_absent is { } absent)
            {
                for (var y = 0; y < _height; y++)
                {
                    for (var x = 0; x < _width; x++)
                    {
                        if (absent[y, x])
                        {
                            mask[y, x] = false;
                        }
                    }
                }
            }
            return mask;
        }

        private float[] BoxMean3(float[] src)
        {
            var dst = new float[src.Length];
            for (var y = 0; y < _height; y++)
            {
                for (var x = 0; x < _width; x++)
                {
                    double sum = 0;
                    var count = 0;
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        var yy = y + dy;
                        if (yy < 0 || yy >= _height)
                        {
                            continue;
                        }
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            var xx = x + dx;
                            if (xx < 0 || xx >= _width)
                            {
                                continue;
                            }
                            sum += src[yy * _width + xx];
                            count++;
                        }
                    }
                    dst[y * _width + x] = (float)(sum / count);
                }
            }
            return dst;
        }

        // The one fill (HoleFill): push-pull, then the plate's grain.
        private ImmutableArray<float> FillHoles(BitMatrix holes)
            => HoleFill.Fill(_work, _width, _height, holes, _absent, lumPsf.Fwhm, options.Seed, Ceiling(), ct);

        // Where the giants' light was taken out, as BuildSubtractedMask has it of the stars, and their filled middles. Those are a guess and
        // no truth: a training pair counts what was subtracted (RealPairMask), and the 30 px it leaves out round a burnt-out star are fewer
        // than some giants have filled.
        private void MarkGiants(BitMatrix subtracted, BitMatrix inpainted)
        {
            if (Taken is not { From: var photo })
            {
                return;
            }
            var taken = new double[_width];
            for (var y = 0; y < _height; y++)
            {
                Array.Clear(taken);
                for (var c = 0; c < _channels; c++)
                {
                    var with = photo.GetChannelSpan(c).Slice(y * _width, _width);
                    var without = image.GetChannelSpan(c).Slice(y * _width, _width);
                    for (var x = 0; x < _width; x++)
                    {
                        taken[x] += (with[x] - without[x]) / (double)_channels;
                    }
                }
                for (var x = 0; x < _width; x++)
                {
                    if (Math.Abs(taken[x]) > 0.1 * _rms[y * _width + x] && !IsAbsent(x, y))
                    {
                        subtracted[y, x] = true;
                    }
                }
            }
            foreach (var giant in Giants)
            {
                for (var y = Math.Max(0, (int)(giant.Y - giant.FilledPx)); y <= Math.Min(_height - 1, giant.Y + giant.FilledPx); y++)
                {
                    for (var x = Math.Max(0, (int)(giant.X - giant.FilledPx)); x <= Math.Min(_width - 1, giant.X + giant.FilledPx); x++)
                    {
                        if (giant.Filled(x, y) && !IsAbsent(x, y))
                        {
                            (inpainted[y, x], subtracted[y, x]) = (true, false);
                        }
                    }
                }
            }
        }

        // A giant that was taken out before is a burnt-out star like the others in the list, with its burnt middle over the plate as its light.
        private FittedStar Describe(RemovedGiant giant)
        {
            var at = (int)Math.Clamp(Math.Round(giant.Y), 0, _height - 1) * _width + (int)Math.Clamp(Math.Round(giant.X), 0, _width - 1);
            var tops = TopsOf(giant);
            var skies = Enumerable.Range(0, _channels).Select(c => AnnulusMedianPlane(_work[c], giant.X, giant.Y, giant.FilledPx + 1.0, giant.FilledPx + 7.0, _frame)).ToArray();
            var (light, sigma, sky) = (tops.Zip(skies, static (top, sky) => top - sky).ToArray(), Math.Max(_rms[at], 1e-12), skies.Average());
            var fit = new Fit { X = giant.X, Y = giant.Y, Width = 1.0, Beta = _beta, Amplitude = light.Average(), Sky = sky, ChannelAmplitudes = light, Saturated = true, Outcome = StarFitOutcome.Subtracted };
            var isCatalogued = CatalogueStars?.Any(s => giant.Filled(s.X, s.Y)) == true;
            return new FittedStar(
                (float)giant.X, (float)giant.Y, (float)(fit.Amplitude / sigma), (float)fit.Amplitude, 1f, (float)sky, (float)sigma,
                StarFitOutcome.Subtracted, Saturated: true, Inpainted: true, float.NaN, float.NaN, SecondPass: false, (float)ChannelHoleDepth(fit, giant.FilledPx),
                StarFitModel.Profile, [.. light.Select(static a => (float)a)], _holeNoise[at] > 0 ? (_sky[at] - _photoSky) / _holeNoise[at] : float.NaN,
                _texture.At(at % _width, at / _width), isCatalogued ? CatalogueWord.Star : CatalogueWord.Silent, isCatalogued ? 1f : 0f);
        }

        private ImmutableArray<FittedStar> Describe(List<PointSource> sources, List<Fit> fits, int secondFrom, BitMatrix inpainted, List<CatalogueFinding> said)
        {
            var stars = ImmutableArray.CreateBuilder<FittedStar>(sources.Count + Giants.Length);
            var skyFloor = _photoSky;
            for (var k = 0; k < sources.Count; k++)
            {
                var s = sources[k];
                var f = fits[k];
                var cx = (int)Math.Round(f.X);
                var cy = (int)Math.Round(f.Y);
                var inside = cx >= 0 && cx < _width && cy >= 0 && cy < _height;
                var sigma = inside ? _rms[cy * _width + cx] : float.NaN;
                var noise = inside ? _holeNoise[cy * _width + cx] : float.NaN;
                var skyAbove = noise > 0 ? (_sky[cy * _width + cx] - skyFloor) / noise : float.NaN;
                var texture = inside ? _texture.At(cx, cy) : float.NaN;
                var psf = LumPsf(f.Width, f.Beta);
                var touched = false;
                var residual = float.NaN;
                var bias = float.NaN;
                var holeDepth = float.NaN;
                if (f.Outcome == StarFitOutcome.Subtracted && inside && sigma > 0)
                {
                    // The residual and bias read the subtraction where nothing was filled (one FWHM); the hole depth reads
                    // what the plate shows where the star was, filled or not, over its whole core. Both against the
                    // plate's own sky in an annulus beyond the star: the sky the star's fit found absorbs whatever halo
                    // the model lacks, and against it almost any core read as a hole (the first ten-master run).
                    var radius = Math.Max(1.0, psf.Fwhm);
                    var holeRadius = f.Saturated ? Math.Max(radius, CoreRadius(f, sigma)) : radius;
                    var annulus = SkyAnnulus(ReachAt(f, sigma) + 2.0, Math.Max(holeRadius + 2.0, 3.0 * psf.Fwhm));
                    var plateSky = AnnulusMedian(f.X, f.Y, annulus, annulus + 6.0, _frame);
                    var r = (int)Math.Ceiling(holeRadius);
                    double sum = 0, sum2 = 0, holeSum = 0;
                    int count = 0, holeCount = 0;
                    for (var y = Math.Max(0, cy - r); y <= Math.Min(_height - 1, cy + r); y++)
                    {
                        for (var x = Math.Max(0, cx - r); x <= Math.Min(_width - 1, cx + r); x++)
                        {
                            var dx = x - f.X;
                            var dy = y - f.Y;
                            var d2 = dx * dx + dy * dy;
                            if (d2 > holeRadius * holeRadius || IsAbsent(x, y))
                            {
                                continue;
                            }
                            var v = (_lum[y * _width + x] - plateSky) / sigma;
                            holeSum += v;
                            holeCount++;
                            if (d2 > radius * radius)
                            {
                                continue;
                            }
                            if (inpainted[y, x])
                            {
                                touched = true;
                                continue;
                            }
                            sum += v;
                            sum2 += v * v;
                            count++;
                        }
                    }
                    if (!touched && count > 0)
                    {
                        residual = (float)Math.Sqrt(sum2 / count);
                        bias = (float)(sum / Math.Sqrt(count));
                    }
                    if (holeCount > 0)
                    {
                        holeDepth = (float)ChannelHoleDepth(f, holeRadius);
                    }
                }
                var model = f.Outcome != StarFitOutcome.Subtracted ? StarFitModel.None
                    : f.NebulaFromPx > 0 ? StarFitModel.OthersLight
                    : f.Profile is not null && f.HeightsHold && f.Heights is not null ? StarFitModel.OwnLight
                    : f.Profile is not null ? StarFitModel.Profile
                    : f.CompanionAmplitudes is not null ? StarFitModel.Pair
                    : StarFitModel.Moffat;
                // A star taken out by light and not by a form is as high as its wings were fitted, not as its burnt top: what the training's injector draws it by.
                var heights = model is StarFitModel.OwnLight or StarFitModel.OthersLight ? f.Heights : null;
                var amplitudes = model == StarFitModel.None
                    ? ImmutableArray<float>.Empty
                    : (heights ?? f.ChannelAmplitudes).Select(static a => (float)a).ToImmutableArray();
                stars.Add(new FittedStar(
                    (float)f.X, (float)f.Y, s.Significance, (float)(heights?.Average() ?? f.Amplitude), (float)FwhmRatio(f.Width, f.Beta), (float)f.Sky, sigma,
                    f.Outcome, f.Saturated, touched || (f.Outcome == StarFitOutcome.Subtracted && inside && inpainted[cy, cx]),
                    residual, bias, k >= secondFrom, holeDepth, model, amplitudes, skyAbove, texture, said[k].Word, (float)said[k].Share));
            }
            stars.AddRange(Giants.Select(Describe));
            return stars.MoveToImmutable();
        }

        // The frame's darkest sky, what FittedStar.SkyAbove is read from: the luminance sky map's 5th percentile over the
        // covered pixels, every fourth pixel each way (the map is smooth over a block far wider than that).
        private float SkyFloor()
        {
            var values = new List<float>((_width / 4 + 1) * (_height / 4 + 1));
            for (var y = 0; y < _height; y += 4)
            {
                for (var x = 0; x < _width; x += 4)
                {
                    var v = _sky[y * _width + x];
                    if (!IsAbsent(x, y) && float.IsFinite(v))
                    {
                        values.Add(v);
                    }
                }
            }
            return values.Count > 0 ? StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(values), values.Count / 20) : float.NaN;
        }

        // The darkest sky near a place, its 5th percentile as the photo's (SkyFloor): a nebula ends there, and a gradient has hardly begun.
        private float DarkestNear(int x, int y)
        {
            const int Step = 8;
            var values = new List<float>();
            var box = Square(_frame, x, y, NebulaKnots.ReachPx, write: false);
            for (var py = box.Top; py < box.Bottom; py += Step)
            {
                for (var px = box.Left; px < box.Right; px += Step)
                {
                    if (!IsAbsent(px, py))
                    {
                        values.Add(_sky[(py * _width) + px]);
                    }
                }
            }
            return values.Count > 0 ? StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(values), values.Count / 20) : float.NaN;
        }

        // The noise of the photo's plain sky: the pixels' own, its 10th percentile over the covered ones, every fourth each way.
        private float PlainNoise()
        {
            var values = new List<float>((_width / 4 + 1) * (_height / 4 + 1));
            for (var y = 0; y < _height; y += 4)
            {
                for (var x = 0; x < _width; x += 4)
                {
                    if (!IsAbsent(x, y) && _holeNoise[y * _width + x] is > 0 and var v)
                    {
                        values.Add(v);
                    }
                }
            }
            return values.Count > 0 ? StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(values), values.Count / 10) : float.NaN;
        }

        // The core radius when a subtracted star's core, on the working plate, sits more than HoleSigma (in sigma over
        // root n) below the plate's median in an annulus beyond the star; null when it does not.
        private double? CoreBelowSky(in Fit f, MoffatPsf psf, double sigma)
        {
            var radius = Math.Max(1.5, psf.Fwhm);
            var annulus = SkyAnnulus(psf.RadiusAtLevel(f.Amplitude, sigma) + 2.0, radius + 2.0);
            var sky = AnnulusMedian(f.X, f.Y, annulus, annulus + 6.0, _frame);
            if (!double.IsFinite(sky))
            {
                return null;
            }
            double sum = 0;
            var n = 0;
            var r = (int)Math.Ceiling(radius);
            var cx = (int)Math.Round(f.X);
            var cy = (int)Math.Round(f.Y);
            for (var y = Math.Max(0, cy - r); y <= Math.Min(_height - 1, cy + r); y++)
            {
                for (var x = Math.Max(0, cx - r); x <= Math.Min(_width - 1, cx + r); x++)
                {
                    if ((x - f.X) * (x - f.X) + (y - f.Y) * (y - f.Y) <= radius * radius && !IsAbsent(x, y))
                    {
                        sum += (_lum[y * _width + x] - sky) / sigma;
                        n++;
                    }
                }
            }
            return n > 0 && sum / Math.Sqrt(n) < -HoleSigma ? radius : null;
        }

        // The plate's median over an annulus on the ground, absent pixels left out; NaN where nothing is present.
        private double AnnulusMedian(double cx, double cy, double inner, double outer, in PixelRect ground)
            => AnnulusMedianPlane(_lum, cx, cy, inner, outer, ground);

        private double AnnulusMedianPlane(float[] plane, double cx, double cy, double inner, double outer, in PixelRect ground)
        {
            var values = new List<float>();
            var box = Square(ground, (int)Math.Round(cx), (int)Math.Round(cy), (int)Math.Ceiling(outer), write: false);
            for (var y = box.Top; y < box.Bottom; y++)
            {
                for (var x = box.Left; x < box.Right; x++)
                {
                    var d2 = (x - cx) * (x - cx) + (y - cy) * (y - cy);
                    if (d2 >= inner * inner && d2 <= outer * outer && !IsAbsent(x, y) && float.IsFinite(plane[y * _width + x]))
                    {
                        values.Add(plane[y * _width + x]);
                    }
                }
            }
            if (values.Count == 0)
            {
                return double.NaN;
            }
            return StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(values), values.Count / 2);
        }

        // The hole test's false-alarm rate on this plate: the same core aperture and annulus at random places no star
        // touched, the fraction reading below -HoleSigma. A master's noise is correlated, so sigma over root n
        // understates a mean's scatter; holes count only as an excess over this.
        private float HoleNullRate(BitMatrix subtracted, BitMatrix inpainted)
        {
            var rng = new Random(options.Seed);
            var radius = Math.Max(1.5, LumPsf(1.0).Fwhm);
            var annulus = 3.0 * LumPsf(1.0).Fwhm;
            var margin = (int)Math.Ceiling(annulus + 7.0);
            if (_width <= 2 * margin || _height <= 2 * margin)
            {
                return float.NaN;
            }
            int tried = 0, below = 0;
            for (var attempt = 0; attempt < 20000 && tried < 2000; attempt++)
            {
                var cx = rng.Next(margin, _width - margin);
                var cy = rng.Next(margin, _height - margin);
                if (subtracted[cy, cx] || inpainted[cy, cx] || IsAbsent(cx, cy))
                {
                    continue;
                }
                var worst = double.PositiveInfinity;
                for (var c = 0; c < _channels && !double.IsNaN(worst); c++)
                {
                    var sky = AnnulusMedianPlane(_work[c], cx, cy, annulus, annulus + 6.0, _frame);
                    var sigma = _channelRms[c][cy * _width + cx];
                    if (!double.IsFinite(sky) || !(sigma > 0))
                    {
                        worst = double.NaN;
                        break;
                    }
                    var mean = RingMean(_work[c], cx, cy, 0.0, radius, sky, sigma, out var n);
                    worst = n > 0 ? Math.Min(worst, mean * Math.Sqrt(n)) : double.NaN;
                }
                if (!double.IsFinite(worst))
                {
                    continue;
                }
                tried++;
                if (worst < -HoleSigma)
                {
                    below++;
                }
            }
            return tried > 0 ? (float)below / tried : float.NaN;
        }

        private StarlessPlateStatistics Measure(ImmutableArray<FittedStar> stars, BitMatrix inpainted, BitMatrix subtracted, ImmutableArray<float> correlation, int dugCores, Stopwatch sw)
        {
            var (leftovers, _) = PointSourceFinder.Find(_lum, _width, _height, _absent, lumPsf.Fwhm, options.LeftoverSigma);
            var bands = ImmutableArray.CreateBuilder<StarlessBand>(BandEdges.Length - 1);
            for (var b = 0; b < BandEdges.Length - 1; b++)
            {
                var lo = BandEdges[b];
                var hi = BandEdges[b + 1];
                var inBand = stars.Where(s => !s.SecondPass && s.Outcome != StarFitOutcome.Merged && s.Significance >= lo && s.Significance < hi).ToArray();
                var clean = inBand.Where(static s => s.Outcome == StarFitOutcome.Subtracted && float.IsFinite(s.CoreResidual)).ToArray();
                bands.Add(new StarlessBand(
                    lo, hi, inBand.Length,
                    inBand.Count(static s => s.Outcome == StarFitOutcome.Subtracted),
                    inBand.Count(static s => s.Outcome is StarFitOutcome.Knot or StarFitOutcome.TooNarrow),
                    inBand.Count(static s => s.Outcome == StarFitOutcome.Subtracted && s.Inpainted),
                    inBand.Count(static s => s.HoleDepth < -HoleSigma),
                    leftovers.Count(l => l.Significance >= lo && l.Significance < hi),
                    leftovers.Count(l => l.Significance >= lo && l.Significance < hi && !subtracted[l.PeakY, l.PeakX]),
                    Median(clean.Select(static s => s.CoreResidual)),
                    Median(clean.Select(static s => s.CoreBias))));
            }

            var present = _width * _height - (_absent is { } a ? a.PopCount() : 0);
            var halfDiagonal = 0.5 * Math.Sqrt((double)_width * _width + (double)_height * _height);
            float Faint(Func<double, bool> where) => Median(stars
                .Where(s => s.Outcome == StarFitOutcome.Subtracted && float.IsFinite(s.CoreResidual) && s.Significance is >= 5f and < 20f)
                .Where(s => where(Math.Sqrt(Math.Pow(s.X - 0.5 * (_width - 1), 2) + Math.Pow(s.Y - 0.5 * (_height - 1), 2)) / halfDiagonal))
                .Select(static s => s.CoreResidual));

            var fwhmOut = ImmutableArray.Create(fwhm);
            var betaOut = ImmutableArray.Create(beta);
            var speckles = StarlessSpeckles.Measure(_lum, _width, _height, _absent,
                [.. stars.Where(static s => s.Outcome == StarFitOutcome.Subtracted).Select(static s => (s.X, s.Y, s.Significance))],
                [.. stars.Select(static s => (s.X, s.Y))], options.Seed, _texture);
            return new StarlessPlateStatistics(
                bands.MoveToImmutable(),
                present > 0 ? (float)inpainted.PopCount() / present : 0f,
                leftovers.Count(l => l.Significance < BandEdges[0]),
                Faint(static r => r < 1.0 / 3.0),
                Faint(static r => r > 2.0 / 3.0),
                fwhmOut, betaOut, (float)_fieldScale, (float)_beta, HoleNullRate(subtracted, inpainted), correlation, sw.Elapsed.TotalSeconds,
                speckles, dugCores);
        }

        private static float Median(IEnumerable<float> values)
        {
            var arr = values.Where(float.IsFinite).OrderBy(static v => v).ToArray();
            return arr.Length == 0 ? float.NaN : arr[arr.Length / 2];
        }

        private Image BuildPlate()
        {
            var planes = Image.CreateChannelData(_channels, _height, _width);
            var min = float.PositiveInfinity;
            var max = float.NegativeInfinity;
            for (var c = 0; c < _channels; c++)
            {
                var src = _work[c];
                for (var y = 0; y < _height; y++)
                {
                    for (var x = 0; x < _width; x++)
                    {
                        var v = src[y * _width + x];
                        planes[c][y, x] = v;
                        if (float.IsFinite(v))
                        {
                            min = Math.Min(min, v);
                            max = Math.Max(max, v);
                        }
                    }
                }
            }
            if (min > max)
            {
                min = max = 0f;
            }
            return new Image(planes, BitDepth.Float32, max, min, image.Pedestal, image.ImageMeta);
        }
    }
}
