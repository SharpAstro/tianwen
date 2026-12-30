using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Who lies where in a mosaic, read off the lights' stars alone: which lights show the same panel, which panel is the middle one, and through which neighbour each of the others gets its place on it
/// (docs/plans/wcs-reprojection.md, "A mosaic is one stack").
/// </summary>
/// <remarks>
/// <para><b>Few matches.</b> A light is held against the panels found so far, first against the one it most likely shows, and joins one that it shares most of its picture with. Only the first light of a new
/// panel is held against all of them, and those are the matches that say which panels touch. So a thousand lights in twenty panels take little more than 1,190 matches, where each light against every
/// other one would take half a million.</para>
/// <para><b>What it finds is a shift, a turn and a scale</b>, which is right where two panels meet. The sky is round, so with a short lens the exact place of a panel comes from its plate solution.</para>
/// </remarks>
internal static class MosaicPanels
{
    /// <summary>One light of a mosaic, as far as its place is asked for.</summary>
    /// <param name="Stars">Its stars.</param>
    /// <param name="Name">What it says it shows. Only the order in which panels are tried goes by it: one mosaic may be filed under many names, and one name may stand for all of it.</param>
    internal readonly record struct Light(StarList Stars, string? Name = null);

    /// <summary>A light on the first one of its panel.</summary>
    /// <param name="Index">Which light.</param>
    /// <param name="ToPanel">From its pixels to those of the panel's first light.</param>
    /// <param name="InCommon">The share of its picture that the two have in common.</param>
    internal readonly record struct Placed(int Index, Matrix3x2 ToPanel, float InCommon);

    /// <summary>Lights that show about the same sky, and the panel's place.</summary>
    /// <param name="Lights">All of them, and the others lie on the first: that is the one that came first, or after <see cref="Layout.OnTheirBest"/> the best.</param>
    /// <param name="ToCentre">From the pixels of the panel's first light to those of the middle panel's; null where no panel that has a place touches it.</param>
    /// <param name="Through">The panel it has its place from: the middle one, or one that lies nearer to it. Its own number for the middle one, and -1 without a place.</param>
    /// <param name="Touching">The panels that share a part of its picture, and where the pixels of its first light lie on those of theirs.</param>
    internal sealed record Panel(ImmutableArray<Placed> Lights, Matrix3x2? ToCentre, int Through, ImmutableArray<(int Panel, Matrix3x2 Place)> Touching)
    {
        /// <summary>The light that the others lie on.</summary>
        public int First => Lights[0].Index;
    }

    /// <summary>A mosaic's panels.</summary>
    /// <param name="Panels">In the order in which they were found.</param>
    /// <param name="Centre">The number of the middle one; -1 where there are no panels at all.</param>
    /// <param name="TooFewStars">The lights that have too few stars to be placed.</param>
    /// <param name="StarsTwice">The lights that lie on no panel because they show their stars twice (<see cref="FrameRegistration.TwiceBy"/>).</param>
    /// <param name="Matches">How many times two lights' stars were held against each other.</param>
    internal sealed record Layout(ImmutableArray<Panel> Panels, int Centre, ImmutableArray<int> TooFewStars, ImmutableArray<int> StarsTwice, int Matches)
    {
        /// <summary>
        /// The same panels, each lying on the light with the highest <paramref name="score"/> instead of the one that came first, which a night often begins badly with: the others' places, and the
        /// neighbours', are read off its stars from here on.
        /// </summary>
        /// <param name="score">How good a light is, by its number.</param>
        /// <param name="width">The lights' width.</param>
        /// <param name="height">Their height.</param>
        public Layout OnTheirBest(Func<int, float> score, int width, int height)
        {
            // From the best light's pixels to those of the first, and back. A place that a registration found has an inverse.
            var best = Panels.Select(panel => panel.Lights.MaxBy(light => Matrix3x2.Invert(light.ToPanel, out _) ? score(light.Index) : float.NegativeInfinity)).ToArray();
            var back = Array.ConvertAll(best, static light => Matrix3x2.Invert(light.ToPanel, out var inverse) ? inverse : Matrix3x2.Identity);
            return this with { Panels = [.. Panels.Select(On)] };

            Panel On(Panel panel, int number)
            {
                var (mine, toFirst) = (best[number].Index, best[number].ToPanel);
                return new Panel(
                    [new Placed(mine, Matrix3x2.Identity, 1f), .. panel.Lights.Where(light => light.Index != mine).Select(light => Put(light.Index, light.ToPanel * back[number]))],
                    panel.ToCentre is { } toCentre ? toFirst * toCentre * back[Centre] : null,
                    panel.Through,
                    [.. panel.Touching.Select(other => (other.Panel, toFirst * other.Place * back[other.Panel]))]);
            }

            Placed Put(int index, Matrix3x2 place) => new(index, place, CanvasGeometry.ShareInCommon(place, width, height));
        }

        /// <summary>The panels that hang together, the middle one's first and then those that stand alone, each group beginning with the panel that most others touch.</summary>
        public ImmutableArray<ImmutableArray<int>> Groups()
        {
            var groups = ImmutableArray.CreateBuilder<ImmutableArray<int>>();
            var taken = new bool[Panels.Length];
            foreach (var start in Enumerable.Range(0, Panels.Length).OrderBy(panel => panel == Centre ? 0 : 1).ThenByDescending(panel => Panels[panel].Touching.Length))
            {
                if (taken[start])
                {
                    continue;
                }
                taken[start] = true;
                var group = new List<int> { start };
                // Outwards, step by step.
                for (var next = 0; next < group.Count; next++)
                {
                    foreach (var (other, _) in Panels[group[next]].Touching)
                    {
                        if (!taken[other])
                        {
                            taken[other] = true;
                            group.Add(other);
                        }
                    }
                }
                groups.Add([.. group]);
            }
            return groups.ToImmutable();
        }
    }

    // A light that shares this much of its picture with a panel's first one shows that panel. Neighbours in a mosaic share a tenth to a third, and what a night's dithering and a flip of the mount
    // leave in common is far more.
    private const float SamePanel = 0.6f;

    /// <summary>Finds the panels of <paramref name="lights"/>, which all have <paramref name="width"/> by <paramref name="height"/> pixels.</summary>
    public static async Task<Layout> FindAsync(IReadOnlyList<Light> lights, int width, int height, CancellationToken cancellationToken = default)
    {
        var found = new List<Found>();
        var tooFew = ImmutableArray.CreateBuilder<int>();
        var twice = ImmutableArray.CreateBuilder<int>();
        var matches = 0;
        try
        {
            var last = -1;
            // Where not one light shows its stars once, the optics draw them twice.
            var onceIsUsual = lights.Any(static light => FrameRegistration.TwiceBy(light.Stars) is null);
            var order = Enumerable.Range(0, lights.Count).ToList();
            for (var next = 0; next < order.Count; next++)
            {
                var i = order[next];
                cancellationToken.ThrowIfCancellationRequested();
                var (stars, name) = lights[i];
                if (stars.Count < FrameRegistration.MinStarsForMatch)
                {
                    tooFew.Add(i);
                    continue;
                }
                var metrics = FrameRegistration.MetricsFrom(stars);
                var tried = new Dictionary<int, Touch?>();
                var mine = -1;
                while (mine < 0 && NextToTry(found, tried, last, name, width, height) is >= 0 and var panel)
                {
                    matches++;
                    var attempt = await found[panel].Loop.RegisterAsync(stars, metrics, cancellationToken);
                    var touch = (attempt.Transform ?? attempt.FarOff) is { } place ? new Touch(place, attempt.InCommon) : (Touch?)null;
                    tried[panel] = touch;
                    if (touch is { InCommon: >= SamePanel } on)
                    {
                        found[panel].Lights.Add(new Placed(i, on.Place, on.InCommon));
                        mine = panel;
                    }
                }
                if (mine < 0 && onceIsUsual && FrameRegistration.TwiceBy(stars) is not null)
                {
                    // No panel begins with a light that shows its stars twice: with two images as bright as each other it would stay the only one of it. With a faint second image it lies on others of
                    // its panel that may come after it, so it is asked once more when all have been.
                    if (next < lights.Count)
                    {
                        order.Add(i);
                    }
                    else
                    {
                        twice.Add(i);
                    }
                    continue;
                }
                if (mine < 0)
                {
                    mine = found.Count;
                    var loop = await RegisterLoop.CreateAsync(stars, FrameRegistration.DefaultQuadStars, width, height, cancellationToken);
                    var start = new Found(loop, new SortedStarList(stars), name);
                    start.Lights.Add(new Placed(i, Matrix3x2.Identity, 1f));
                    found.Add(start);
                }
                // What a light touches its panel touches, as far as the first lights of both show it. The first light of a panel has been held against all the others there are.
                if (Matrix3x2.Invert(found[mine].Lights[^1].ToPanel, out var fromPanel))
                {
                    foreach (var (panel, touch) in tried)
                    {
                        if (panel != mine && touch is { } on && !found[mine].Touches.ContainsKey(panel))
                        {
                            Join(found, mine, panel, fromPanel * on.Place, width, height);
                        }
                    }
                }
                if (last >= 0)
                {
                    found[last].Next = mine;
                }
                last = mine;
            }
            return new Layout(Arrange(found, out var centre), centre, tooFew.ToImmutable(), twice.ToImmutable(), matches);
        }
        finally
        {
            foreach (var panel in found)
            {
                panel.Loop.Dispose();
                panel.Stars.Dispose();
            }
        }
    }

    /// <summary>That a light, or a panel's first one, shows a part of another panel's sky: from its pixels to those of that panel's first light.</summary>
    private readonly record struct Touch(Matrix3x2 Place, float InCommon);

    private sealed record Found(RegisterLoop Loop, SortedStarList Stars, string? Name)
    {
        public List<Placed> Lights { get; } = [];

        public Dictionary<int, Touch> Touches { get; } = [];

        /// <summary>The panel of the light that came after this one's latest: itself where a panel is finished before the next is begun, another where they take turns. -1 before there was one.</summary>
        public int Next { get; set; } = -1;
    }

    private static void Join(List<Found> found, int one, int other, Matrix3x2 place, int width, int height)
    {
        place = WithoutShear(found[one].Stars, found[other].Stars, place, width, height);
        var share = CanvasGeometry.ShareInCommon(place, width, height);
        if (share > 0f && Matrix3x2.Invert(place, out var back))
        {
            found[one].Touches[other] = new Touch(place, share);
            found[other].Touches[one] = new Touch(back, share);
        }
    }

    // Where two panels meet, a normal registration has a tenth to a third of their stars to go by, and leaves the shear in that the match of a few shapes had. That is nothing where they meet and some
    // pixels at the far edge. One camera took both, so the place is a shift, a turn and a scale, fitted to every star that meets.
    private static Matrix3x2 WithoutShear(SortedStarList stars, SortedStarList others, Matrix3x2 place, int width, int height)
    {
        var (sum, on) = (Vector2.Zero, 0);
        foreach (var star in stars)
        {
            var at = new Vector2(star.XCentroid, star.YCentroid);
            if (Vector2.Transform(at, place) is { X: >= 0f, Y: >= 0f } there && there.X < width && there.Y < height)
            {
                (sum, on) = (sum + at, on + 1);
            }
        }
        if (on == 0)
        {
            return place;
        }
        // The middle of what they have in common stays where it is.
        var middle = sum / on;
        var (along, across) = ((place.M11 + place.M22) / 2f, (place.M12 - place.M21) / 2f);
        var turned = new Matrix3x2(along, across, -across, along, 0f, 0f);
        turned.Translation = Vector2.Transform(middle, place) - Vector2.Transform(middle, turned);
        for (var round = 0; round < 3; round++)
        {
            turned = RegistrationRefiner.RefineRigid(stars, others, turned).Refined;
        }
        return turned;
    }

    // The panel that a light is held against next, -1 when it has been held against all. Where it touches one, its place among the others follows from theirs, so the panel it shares most with is
    // known without a match. Otherwise it is first the only one of its own name, then the one that came next the last time, then the one that the light before it showed, then the one that got a
    // light last.
    private static int NextToTry(List<Found> found, Dictionary<int, Touch?> tried, int last, string? name, int width, int height)
    {
        var (best, most) = (-1, 0f);
        foreach (var (panel, touch) in tried)
        {
            if (touch is not { } on)
            {
                continue;
            }
            foreach (var (other, there) in found[panel].Touches)
            {
                if (!tried.ContainsKey(other) && CanvasGeometry.ShareInCommon(on.Place * there.Place, width, height) is var share && share > most)
                {
                    (best, most) = (other, share);
                }
            }
        }
        if (best >= 0)
        {
            return best;
        }
        var (latest, ofItsName, sameName) = (-1, -1, 0);
        for (var p = 0; p < found.Count; p++)
        {
            if (name is { Length: > 0 } && string.Equals(found[p].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                (ofItsName, sameName) = (p, sameName + 1);
            }
            if (!tried.ContainsKey(p))
            {
                latest = latest < 0 || found[p].Lights[^1].Index > found[latest].Lights[^1].Index ? p : latest;
            }
        }
        foreach (var guess in (ReadOnlySpan<int>)[sameName == 1 ? ofItsName : -1, last >= 0 ? found[last].Next : -1, last])
        {
            if (guess >= 0 && !tried.ContainsKey(guess))
            {
                return guess;
            }
        }
        return latest;
    }

    // The middle one is the panel from which the others are reached in the fewest steps, all of them that can be; among equals the one that shares most with its neighbours. Then each of the others
    // is placed on it, or on the neighbour one step nearer to it that it shares most with.
    private static ImmutableArray<Panel> Arrange(List<Found> found, out int centre)
    {
        centre = -1;
        var nearest = (Lights: int.MinValue, Steps: int.MaxValue, Shared: float.MinValue);
        for (var p = 0; p < found.Count; p++)
        {
            var steps = StepsFrom(found, p);
            var score = (Lights: 0, Steps: 0, Shared: 0f);
            for (var q = 0; q < found.Count; q++)
            {
                if (steps[q] >= 0)
                {
                    score = (score.Lights + found[q].Lights.Count, score.Steps + steps[q], score.Shared + (found[p].Touches.TryGetValue(q, out var touch) ? touch.InCommon : 0f));
                }
            }
            if (score.Lights > nearest.Lights || (score.Lights == nearest.Lights && (score.Steps < nearest.Steps || (score.Steps == nearest.Steps && score.Shared > nearest.Shared))))
            {
                (centre, nearest) = (p, score);
            }
        }
        if (centre < 0)
        {
            return [];
        }

        var far = StepsFrom(found, centre);
        var toCentre = new Matrix3x2?[found.Count];
        var through = new int[found.Count];
        Array.Fill(through, -1);
        (toCentre[centre], through[centre]) = (Matrix3x2.Identity, centre);
        for (var step = 1; step < found.Count; step++)
        {
            for (var p = 0; p < found.Count; p++)
            {
                if (far[p] != step)
                {
                    continue;
                }
                var (best, on) = (-1, default(Touch));
                foreach (var (other, touch) in found[p].Touches)
                {
                    if (far[other] == step - 1 && (best < 0 || touch.InCommon > on.InCommon))
                    {
                        (best, on) = (other, touch);
                    }
                }
                if (best >= 0 && toCentre[best] is { } there)
                {
                    (toCentre[p], through[p]) = (on.Place * there, best);
                }
            }
        }

        var panels = ImmutableArray.CreateBuilder<Panel>(found.Count);
        for (var p = 0; p < found.Count; p++)
        {
            panels.Add(new Panel([.. found[p].Lights], toCentre[p], through[p], [.. found[p].Touches.OrderBy(static touch => touch.Key).Select(static touch => (touch.Key, touch.Value.Place))]));
        }
        return panels.MoveToImmutable();
    }

    // How many panels lie between each one and this, itself 0 away and its neighbours 1; -1 where no way leads there.
    private static int[] StepsFrom(List<Found> found, int from)
    {
        var steps = new int[found.Count];
        Array.Fill(steps, -1);
        steps[from] = 0;
        var next = new Queue<int>([from]);
        while (next.TryDequeue(out var panel))
        {
            foreach (var other in found[panel].Touches.Keys)
            {
                if (steps[other] < 0)
                {
                    steps[other] = steps[panel] + 1;
                    next.Enqueue(other);
                }
            }
        }
        return steps;
    }
}
