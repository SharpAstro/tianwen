using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>What brings one frame's light to the contrast of its stack's others, in red, green and blue (<see cref="SharedContrast"/>).</summary>
/// <param name="Scale">What stands over the frame's own sky is multiplied by this, in units of the level that a stack's skies are put on.</param>
/// <param name="Counts">What a photosite of it counts in a mean, 1 on the stack's average: the more, the less its sky scatters at that contrast.</param>
internal readonly record struct FrameContrast(Vector3 Scale, Vector3 Counts);

/// <summary>
/// Brings the frames of a drizzle to one contrast, by the light of the stars they have in common, and says how much each counts.
/// </summary>
/// <remarks>
/// <para><b>Why not by the sky.</b> A frame's sky has to go onto the stack's level, and until 2027-01-01 a drizzle did that by one factor for sky and starlight: the level over the frame's own sky.
/// The sky of a night changes far more than what gets through it. Over the 31 lights of an Orion night it fell by 17 to 20 % while the stars and the nebula kept their brightness within 5 %, so the
/// last ones went in with a fifth more contrast than the first. Where every pixel is a mean of all frames nobody sees that. In a drizzle a cell is fed by those frames whose photosites
/// of its colour happen to land there, and its neighbour by others, so in the nebula's bright core the four cells of the mosaic's pattern stood 50 below and 78 above their
/// surroundings: a grid of dots. Added up again with one contrast they shrank to a quarter. The sky itself shows none of it: each frame's is on the level either way, and
/// <see cref="LocalSky"/> takes off what is left of a smooth nebula, but not in the blocks that are too steep to be read, which are the brightest ones.</para>
/// <para><b>So sky and starlight go in by a number each.</b> What stands over a frame's sky is multiplied by what makes its stars as bright as the other frames show them
/// (<see cref="Starlight"/>), colour by colour, for air lets less blue than red through where a field is low. And its sky is put on the level by an offset.</para>
/// <para><b>And each frame counts by how little it scatters then.</b> The one factor did that by the way: under a bright sky it was small, so that frame's stars said little in the mean, and it was as good as
/// the best weight. With one contrast and all frames alike, a stack of which one half was taken under three times the sky of the other would be an eighth noisier for it.</para>
/// </remarks>
internal static class SharedContrast
{
    /// <summary>The fewest stars that two frames have to have in common to be compared.</summary>
    internal const int LeastStars = 12;

    /// <summary>How far apart the same star may lie on the canvas in two frames, px. The frames are registered to a third of one.</summary>
    private const float SameStarPx = 1.5f;

    /// <summary>A star this many sigmas off what the others say is held there: one that varies, a neighbour, a cosmic ray.</summary>
    private const float HeldAt = 4f;

    /// <summary>A share that is off by more than this says less than nothing: the frame's sky is no worse a guess.</summary>
    private const double MostError = 0.05;

    /// <summary>
    /// How much of the light of its stars each frame shows, in red, green and blue, beside the frame with the most stars, which shows 1. Null for one that has too few of them in common with the
    /// others. A frame need not share its stars with that one: those of every frame that has its share are what the next is compared with, so it also reaches along a mosaic.
    /// </summary>
    /// <param name="frames">Each frame's stars and where it lies on the canvas, on which they stand still.</param>
    public static Vector3?[] Starlight(IReadOnlyList<(ImmutableArray<StarLight> Stars, LightPatches Place)> frames)
    {
        var shares = new Vector3?[frames.Count];
        var open = Enumerable.Range(0, frames.Count).Where(i => !frames[i].Stars.IsDefaultOrEmpty).ToList();
        if (open.Count == 0)
        {
            return shares;
        }

        var known = new KnownStars();
        // The first of those with the most, so it goes by the frames alone.
        var first = open.MaxBy(i => frames[i].Stars.Length);
        Take(first, Vector3.One);
        // Again as long as another one found its place among the stars: those it brought may be what a further one shares.
        for (var before = open.Count + 1; open.Count < before;)
        {
            before = open.Count;
            foreach (var i in open.ToArray())
            {
                if (known.ShareOf(frames[i].Stars, frames[i].Place) is { } share)
                {
                    Take(i, share);
                }
            }
        }
        return shares;

        void Take(int i, Vector3 share)
        {
            shares[i] = share;
            known.Add(frames[i].Stars, frames[i].Place, share);
            open.Remove(i);
        }
    }

    /// <summary>
    /// The contrast that each frame is brought to: by its starlight, and by its sky where that is not known. Nulls where hardly any is, for then nothing is better known than the sky, and the
    /// frames go in as they did.
    /// </summary>
    /// <param name="frames">Each frame's sky over its pedestal, the noise of one photosite of it, and its <see cref="Starlight"/>; null for a frame of which nothing was read.</param>
    public static FrameContrast?[] Of(IReadOnlyList<(Vector3 Sky, Vector3 Noise, Vector3? Starlight)?> frames)
    {
        var contrasts = new FrameContrast?[frames.Count];
        if (frames.Count(static frame => frame is { Starlight: not null }) < 2)
        {
            return contrasts;
        }

        var scales = new Vector3[frames.Count];
        var counts = new Vector3[frames.Count];
        for (var c = 0; c < 3; c++)
        {
            // What a frame that shows all of the starlight is multiplied by: the one whose sky is the middle one would come out as it did by its sky.
            var bySky = frames.OfType<(Vector3 Sky, Vector3 Noise, Vector3? Starlight)>()
                .Where(frame => frame is { Starlight: not null } && frame.Sky[c] > 0f).Select(frame => (double)(frame.Starlight.GetValueOrDefault()[c] / frame.Sky[c])).ToArray();
            if (bySky.Length == 0)
            {
                return contrasts;
            }
            var whole = StatisticsHelper.MedianFast(bySky);

            var (sum, read, noiseless) = (0.0, 0, false);
            for (var i = 0; i < frames.Count; i++)
            {
                if (frames[i] is not { } frame)
                {
                    continue;
                }
                if (frame.Starlight is null && !(frame.Sky[c] > 0f))
                {
                    return new FrameContrast?[frames.Count];
                }
                scales[i][c] = (float)(frame.Starlight is { } share ? whole / share[c] : 1 / frame.Sky[c]);
                var scatter = (double)frame.Noise[c] * scales[i][c];
                noiseless |= !(scatter > 0) || !double.IsFinite(scatter);
                counts[i][c] = (float)(1 / (scatter * scatter));
                (sum, read) = (sum + (1 / (scatter * scatter)), read + 1);
            }
            for (var i = 0; i < frames.Count; i++)
            {
                counts[i][c] = noiseless ? 1f : (float)(counts[i][c] * read / sum);
            }
        }

        for (var i = 0; i < frames.Count; i++)
        {
            contrasts[i] = frames[i] is null ? null : new FrameContrast(scales[i], counts[i]);
        }
        return contrasts;
    }

    /// <summary>The stars of the frames that have their share, at their places on the canvas and as bright as the first one shows them.</summary>
    private sealed class KnownStars
    {
        // Twice as wide as a star may be off, so it lies in its own square or in one beside it.
        private const float Square = 2f * SameStarPx;

        private readonly Dictionary<(int, int), List<StarLight>> _at = [];

        /// <summary>Takes a frame's stars in, those that are not known yet.</summary>
        public void Add(ImmutableArray<StarLight> stars, LightPatches place, Vector3 share)
        {
            foreach (var star in stars)
            {
                var at = OnCanvas(star, place);
                if (Nearest(at) is null)
                {
                    var square = SquareOf(at);
                    if (!_at.TryGetValue(square, out var there))
                    {
                        _at[square] = there = [];
                    }
                    there.Add(new StarLight(at, star.Light / share));
                }
            }
        }

        /// <summary>How much of the light of its stars a frame shows; null where it has too few of the known ones, or they do not say it well enough.</summary>
        public Vector3? ShareOf(ImmutableArray<StarLight> stars, LightPatches place)
        {
            var (here, known) = (new List<Vector3>(stars.Length), new List<Vector3>(stars.Length));
            foreach (var star in stars)
            {
                if (Nearest(OnCanvas(star, place)) is { } same)
                {
                    here.Add(star.Light);
                    known.Add(same.Light);
                }
            }
            if (here.Count < LeastStars)
            {
                return null;
            }

            // All colours together first: where one says little by itself, its share is theirs.
            if (Ratio([.. here.Select(static light => light.X + light.Y + light.Z)], [.. known.Select(static light => light.X + light.Y + light.Z)]) is not { } white)
            {
                return null;
            }
            var share = Vector3.Zero;
            for (var c = 0; c < 3; c++)
            {
                share[c] = (float)(Ratio([.. here.Select(light => light[c])], [.. known.Select(light => light[c])]) ?? white);
            }
            return share;
        }

        /// <summary>
        /// One light over the other. The sums are divided, not star by star: a narrow star's red and blue scatter with its place between the photosites, and a mean of such ratios leans. And so a
        /// star counts by its light: with all alike the faint ones' noise left 31 lights of an Orion night 1.1, 0.8 and 1.7 % off a smooth course in red, green and blue, by their light 0.5, 0.5 and
        /// 0.9, and by its square, where a few bright ones rule, 0.8, 0.6 and 1.1. Each star is held to what the others say, on both sides alike. Null where they do not say it to
        /// <see cref="MostError"/>.
        /// </summary>
        private static double? Ratio(double[] here, double[] known)
        {
            var (all, sum) = (0.0, 0.0);
            for (var i = 0; i < here.Length; i++)
            {
                (all, sum) = (all + here[i], sum + known[i]);
            }
            if (!(all > 0) || !(sum > 0))
            {
                return null;
            }

            // How far each star lies off the ratio, in units of its own brightness; those far out are brought back to the edge of the others.
            var ratio = all / sum;
            var (off, scratch) = (new double[here.Length], new double[here.Length]);
            for (var round = 0; round < 3; round++)
            {
                for (var i = 0; i < off.Length; i++)
                {
                    off[i] = known[i] > 0 ? (here[i] / known[i]) - ratio : 0;
                }
                off.CopyTo(scratch, 0);
                var (middle, mad) = StatisticsHelper.MedianAndMad(scratch.AsSpan());
                var most = HeldAt * StatisticsHelper.MAD_TO_SD * mad;
                all = 0;
                for (var i = 0; i < off.Length; i++)
                {
                    off[i] = Math.Clamp(off[i], middle - most, middle + most);
                    all += (ratio + off[i]) * known[i];
                }
                ratio = all / sum;
            }

            var squares = 0.0;
            for (var i = 0; i < off.Length; i++)
            {
                squares += off[i] * known[i] * (off[i] * known[i]);
            }
            return ratio > 0 && Math.Sqrt(squares) / sum <= MostError * ratio ? ratio : null;
        }

        private StarLight? Nearest(Vector2 at)
        {
            var (column, row) = SquareOf(at);
            StarLight? nearest = null;
            var least = SameStarPx * SameStarPx;
            for (var y = row - 1; y <= row + 1; y++)
            {
                for (var x = column - 1; x <= column + 1; x++)
                {
                    foreach (var star in _at.TryGetValue((x, y), out var there) ? there : [])
                    {
                        var away = Vector2.DistanceSquared(star.At, at);
                        if (away <= least)
                        {
                            (nearest, least) = (star, away);
                        }
                    }
                }
            }
            return nearest;
        }

        private static Vector2 OnCanvas(StarLight star, LightPatches place) => Vector2.Transform(star.At, place.Of((int)star.At.X, (int)star.At.Y).ToCanvas);

        private static (int, int) SquareOf(Vector2 at) => ((int)MathF.Floor(at.X / Square), (int)MathF.Floor(at.Y / Square));
    }
}
