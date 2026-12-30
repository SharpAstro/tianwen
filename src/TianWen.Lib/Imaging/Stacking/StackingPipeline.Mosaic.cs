using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Grading;

namespace TianWen.Lib.Imaging.Stacking;

// A mosaic in one stack (StackingOptions.Mosaic; docs/plans/wcs-reprojection.md, "A mosaic is one stack"): where its lights lie, and what of the group's work is done panel by panel.
public sealed partial class StackingPipeline
{
    /// <summary>The lights of a layer that lie bent on a canvas of the sky.</summary>
    /// <param name="Window">The part of that canvas that the layer is combined in.</param>
    /// <param name="Places">Where each light lies in it.</param>
    /// <param name="Drizzled">Whether the layer is drizzled, as all the others of its mosaic are then.</param>
    private sealed record BentLights(PixelRect Window, ImmutableArray<LightPatches> Places, bool Drizzled);

    /// <summary>A layer that is combined and not written yet.</summary>
    /// <param name="Result">The master with its maps.</param>
    /// <param name="Strategy">What combined it.</param>
    /// <param name="CanvasShift">From the reference's pixels to its own.</param>
    /// <param name="Canvas">Where its pixels lie on the reference's.</param>
    /// <param name="Reached">The part of it that every light reaches.</param>
    /// <param name="BlankedPixels">How many pixels of all lights together went for a comet's body.</param>
    /// <param name="Fitted">How bright the body's model was on each light it was taken from, colour by colour.</param>
    private sealed record CombinedLayer(
        IntegrationResult Result, IntegrationStrategyKind Strategy, Matrix3x2 CanvasShift, PixelRect Canvas, PixelRect Reached, long BlankedPixels, float[][] Fitted);

    /// <summary>What a mosaic's panels are not combined by, each with the reason in words.</summary>
    internal static IReadOnlyDictionary<IntegrationStrategyKind, string> MosaicExclusions { get; } = new Dictionary<IntegrationStrategyKind, string>
    {
        [IntegrationStrategyKind.TilePipelined] = "it places each light in one flat piece, and a mosaic's lie bent on the sky",
        [IntegrationStrategyKind.TilePipelinedDrizzle] = "it places each light in one flat piece, and a mosaic's lie bent on the sky",
    };

    /// <summary>Where the lights of a mosaic lie.</summary>
    /// <param name="Panels">Its panels.</param>
    /// <param name="Middle">The number of the middle one, which the canvas lies flat about and whose brightness the others are brought to.</param>
    /// <param name="Canvas">The canvas's plate solution; null where no light has one, and the panels lie side by side as if the sky were flat.</param>
    /// <param name="Width">The canvas's width.</param>
    /// <param name="Height">Its height.</param>
    /// <param name="Lights">Each light of the group, in the order in which they were measured.</param>
    /// <param name="Name">What all the panels' names have in common; null where that is nothing.</param>
    private sealed record MosaicPlan(ImmutableArray<MosaicPanel> Panels, int Middle, WCS? Canvas, int Width, int Height, ImmutableArray<MosaicLight> Lights, string? Name);

    /// <summary>A panel of a mosaic.</summary>
    /// <param name="Best">The number of the light that the others were placed by.</param>
    /// <param name="Name">What that light says it shows.</param>
    /// <param name="Stars">Where the canvas has that light's stars, the brightest first.</param>
    private sealed record MosaicPanel(int Best, string Name, ImmutableArray<Vector2> Stars);

    /// <summary>A light of a mosaic: its panel (-1 without one) and its place on the canvas, or why it has none.</summary>
    private readonly record struct MosaicLight(int Panel, LightPatches? Place, FrameFate Fate);

    /// <summary>The lights of a panel that are combined in one stack: all of them, or those of one night and camera setting (<see cref="PartsOf"/>).</summary>
    /// <param name="Panel">The number of the panel.</param>
    /// <param name="Name">What the log calls them.</param>
    /// <param name="Lights">The lights.</param>
    /// <param name="Places">Where each of them lies on the canvas.</param>
    /// <param name="Window">The part of the canvas that they reach.</param>
    private sealed record MosaicPart(int Panel, string Name, List<MatchedLight> Lights, LightPatches[] Places, PixelRect Window);

    // From so many lights on, those of one night and camera setting are combined by themselves where a mosaic is demosaiced: the clip of so many finds a trail in one of them.
    // Where it is drizzled they are as many as a drizzle needs.
    private const int LeastOfASet = 30;

    // How many lights of panels that hang together are tried until one has a plate solution. One serves for all of them.
    private const int MostSolves = 3;

    // Panels that touch none of the others are taken while the canvas stays within so many times what all the panels cover. Two targets in one folder would make a canvas of the sky between them.
    private const double MostOfTheCanvas = 6.0;

    /// <summary>
    /// Finds the panels of a mosaic from the stars that the measure pass found, and where each light lies on one canvas of the sky.
    /// </summary>
    /// <param name="lights">The group's lights with their stars.</param>
    /// <param name="isLeftOut">Whether a person left a light out, so that no panel is placed by it.</param>
    /// <param name="calibration">What each light goes through before a plate solution is looked for on it.</param>
    /// <param name="width">The lights' width.</param>
    /// <param name="height">Their height.</param>
    /// <param name="ct">Ends it.</param>
    /// <returns>The plan; or null and why there is none.</returns>
    private async Task<(MosaicPlan? Plan, string WhyNot)> PlanMosaicAsync(
        IReadOnlyList<(FrameInfo Frame, FrameMetrics Metrics, float Score, StarList Stars)> lights, Func<FrameInfo, bool> isLeftOut, GroupCalibration calibration, int width, int height, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var layout = (await MosaicPanels.FindAsync([.. lights.Select(static light => new MosaicPanels.Light(light.Stars, light.Frame.Meta.ObjectName))], width, height, ct))
            .OnTheirBest(light => isLeftOut(lights[light].Frame) ? float.NegativeInfinity : lights[light].Score, width, height);
        if (layout.Centre < 0)
        {
            return (null, "no light has enough stars to be placed in the mosaic");
        }
        var panels = layout.Panels;
        var groups = layout.Groups();
        logger.LogInformation("  [mosaic] {Lights} lights show {Panels} panels, found by {Matches} matches in {ElapsedMs} ms; {TooFew} have too few stars", lights.Count, panels.Length, layout.Matches,
            (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, layout.TooFewStars.Length);
        foreach (var light in layout.StarsTwice)
        {
            logger.LogInformation("  [mosaic] {File} is left out: it shows its stars twice, the telescope moved while it was exposed", Path.GetFileName(lights[light].Frame.Path));
        }
        for (var p = 0; p < panels.Length; p++)
        {
            logger.LogInformation("  [mosaic] panel {Panel}{Middle}: {Count} lights of {Name}, placed by {Best}; it touches {Touching}", p + 1, p == layout.Centre ? " (the middle one)" : "",
                panels[p].Lights.Length, NameOf(lights[panels[p].First].Frame), Path.GetFileName(lights[panels[p].First].Frame.Path),
                panels[p].Touching.IsEmpty ? "no other" : string.Join(", ", panels[p].Touching.Select(static other => other.Panel + 1)));
        }

        var laid = new MosaicLight[lights.Count];
        Array.Fill(laid, new MosaicLight(-1, null, FrameFate.SkippedNoQuadFit));
        foreach (var light in layout.TooFewStars)
        {
            laid[light] = new MosaicLight(-1, null, FrameFate.SkippedTooFewStars);
        }
        foreach (var light in layout.StarsTwice)
        {
            laid[light] = new MosaicLight(-1, null, FrameFate.SkippedStarsTwice);
        }
        (WCS? Solution, int Width, int Height) canvas;
        var best = panels.Select(panel => new SortedStarList(lights[panel.First].Stars)).ToArray();
        try
        {
            // One plate solution for all the panels that hang together: the sky is a sphere and one lens drew them all, so the others follow from the stars that neighbours share.
            var solutions = new WCS?[panels.Length];
            foreach (var group in groups)
            {
                foreach (var panel in group.Take(MostSolves))
                {
                    if (await SolveLightAsync(lights[panels[panel].First].Frame, calibration, ct) is not { } solution)
                    {
                        continue;
                    }
                    var placed = MosaicSky.OfPanels([.. panels.Select((each, p) => (best[p], each.Touching))], new Dictionary<int, WCS> { [panel] = solution });
                    foreach (var member in group)
                    {
                        solutions[member] = placed[member];
                    }
                    break;
                }
            }

            if (solutions[layout.Centre] is { } middle)
            {
                if (LayOnTheSky(lights, panels, groups, middle, best, solutions, laid, width, height, ct) is not { } sky)
                {
                    return (null, "a light of the mosaic lies so far from its middle panel that no picture holds both");
                }
                canvas = sky;
            }
            else
            {
                logger.LogWarning("  [mosaic] none of the lights that were tried has a plate solution, so the panels are laid side by side as if the sky were flat: with a short lens the far ones lie some "
                    + "pixels off{Why}", catalogDb is null ? " (there is no star catalogue here to solve them with)" : "");
                canvas = LayFlat(panels, layout.Centre, laid, width, height);
            }
        }
        finally
        {
            foreach (var stars in best)
            {
                stars.Dispose();
            }
        }

        // A panel none of whose lights has a place is none.
        var numbers = laid.Where(static light => light.Place is not null).Select(static light => light.Panel).Distinct().Order().ToArray();
        for (var i = 0; i < laid.Length; i++)
        {
            laid[i] = laid[i] with { Panel = Array.IndexOf(numbers, laid[i].Panel) };
        }
        var name = LightGroupKey.InCommon(lights.Select(static light => light.Frame.Meta.ObjectName));
        return (new MosaicPlan([.. numbers.Select(PanelOf)], Array.IndexOf(numbers, layout.Centre), canvas.Solution, canvas.Width, canvas.Height, [.. laid], name), "");

        MosaicPanel PanelOf(int number)
        {
            var first = panels[number].First;
            // The best light has a place unless its panel has none, so this one is there.
            var place = laid[first].Place ?? throw new InvalidOperationException($"panel {number + 1} of the mosaic has a place and its best light has none");
            return new MosaicPanel(first, NameOf(lights[first].Frame), [.. lights[first].Stars.OrderByDescending(static star => star.Flux).Select(OnCanvas)]);

            Vector2 OnCanvas(ImagedStar star)
                => Vector2.Transform(new Vector2(star.XCentroid, star.YCentroid),
                    place.Of(Math.Clamp((int)MathF.Round(star.XCentroid), 0, width - 1), Math.Clamp((int)MathF.Round(star.YCentroid), 0, height - 1)).ToCanvas);
        }

        static string NameOf(FrameInfo frame) => frame.Meta.ObjectName is { Length: > 0 } said ? said : "an object without a name";
    }

    // Every light by its own plate solution, which the stars say that it shares with its panel's best light, on a canvas that is flat about the middle panel.
    private (WCS? Solution, int Width, int Height)? LayOnTheSky(
        IReadOnlyList<(FrameInfo Frame, FrameMetrics Metrics, float Score, StarList Stars)> lights, ImmutableArray<MosaicPanels.Panel> panels, ImmutableArray<ImmutableArray<int>> groups, WCS middle,
        SortedStarList[] best, WCS?[] solutions, MosaicLight[] laid, int width, int height, CancellationToken ct)
    {
        var places = new (MosaicSky.Found Found, int Panel)?[lights.Count];
        var ofPanels = panels.SelectMany(static (panel, number) => panel.Lights.Select(light => (Light: light, Panel: number))).ToArray();
        ParallelFor.Run(ofPanels.Length, i =>
        {
            ct.ThrowIfCancellationRequested();
            var (light, panel) = ofPanels[i];
            if (solutions[panel] is not { } solution)
            {
                return;
            }
            using var stars = new SortedStarList(lights[light.Index].Stars);
            var found = light.Index == panels[panel].First ? new MosaicSky.Found(solution, stars.Count, 0f)
                : MosaicSky.Solve(stars, [(new MosaicSky.Known(best[panel], solution), light.ToPanel)], showsTheSame: true);
            if (found is { } own)
            {
                places[light.Index] = (own, panel);
            }
        });
        var off = places.OfType<(MosaicSky.Found Found, int Panel)>().Select(static place => place.Found.OffPx).Order().ToArray();
        logger.LogInformation("  [mosaic] each light lies where its own stars say; the middle star of a light lies {Middle:0.00} px off, of the worst light {Worst:0.00} px", off[off.Length / 2], off[^1]);

        // The middle panel's group first. What touches none of it is taken as long as the canvas is not mostly sky that nobody took.
        var taken = new HashSet<int>();
        (WCS Solution, int Width, int Height)? canvas = null;
        foreach (var group in groups)
        {
            var with = taken.Concat(group).ToHashSet();
            var wanted = MosaicSky.Canvas(middle, places.OfType<(MosaicSky.Found Found, int Panel)>().Where(place => with.Contains(place.Panel)).Select(static place => place.Found.Solution), width, height);
            var covered = with.Count * (double)width * height;
            if (group.All(panel => solutions[panel] is null))
            {
                logger.LogWarning("  [mosaic] {Panels} touch none of the others and have no plate solution, so nothing says where they lie: they are left out", Named(group));
            }
            else if (wanted is { } fits && (taken.Count == 0 || fits.Width * (double)fits.Height <= MostOfTheCanvas * covered))
            {
                (taken, canvas) = (with, fits);
            }
            else if (taken.Count == 0)
            {
                return null;
            }
            else
            {
                logger.LogWarning("  [mosaic] {Panels} lie so far from the others that the picture would be mostly empty: they are left out. Stack them by themselves", Named(group));
            }
        }
        if (canvas is not { } laidOut)
        {
            return null;
        }
        for (var i = 0; i < places.Length; i++)
        {
            if (places[i] is { } place && taken.Contains(place.Panel) && MosaicSky.On(laidOut.Solution, place.Found.Solution, width, height) is { } patches)
            {
                laid[i] = new MosaicLight(place.Panel, patches, FrameFate.Matched);
            }
        }
        return (laidOut.Solution, laidOut.Width, laidOut.Height);

        string Named(ImmutableArray<int> group) => group.Length == 1 ? $"the lights of panel {group[0] + 1}" : $"the lights of panels {string.Join(", ", group.Order().Select(static panel => panel + 1))}";
    }

    // The panels as the matches between them have them, on the pixels of the middle one: right where two of them meet, and with a short lens some pixels off at the far edges.
    private (WCS? Solution, int Width, int Height) LayFlat(ImmutableArray<MosaicPanels.Panel> panels, int centre, MosaicLight[] laid, int width, int height)
    {
        var flat = panels.SelectMany(static (panel, number) => panel.ToCentre is { } toCentre ? panel.Lights.Select(light => (light.Index, Panel: number, Place: light.ToPanel * toCentre)) : []).ToArray();
        var (shift, _, _, canvasWidth, canvasHeight) = CanvasGeometry.ComputeUnionCanvas([.. flat.Select(static light => light.Place)], width, height);
        foreach (var (light, panel, place) in flat)
        {
            laid[light] = new MosaicLight(panel, LightPatches.InOnePiece(width, height, place * shift), FrameFate.Matched);
        }
        if (panels.Any(static panel => panel.ToCentre is null))
        {
            logger.LogWarning("  [mosaic] {Panels} touch none of the others, and without a plate solution nothing says where they lie: they are left out",
                string.Join(", ", panels.Select(static (panel, number) => (panel, number)).Where(static each => each.panel.ToCentre is null).Select(static each => $"panel {each.number + 1}")));
        }
        return (null, canvasWidth, canvasHeight);
    }

    /// <summary>The plate solution of one light; null where there is no catalogue, no hint where it points, or no match.</summary>
    private async Task<WCS?> SolveLightAsync(FrameInfo light, GroupCalibration calibration, CancellationToken ct)
    {
        if (catalogDb is not { } db || !Image.TryReadFitsFile(light.Path, out var raw, out var hint))
        {
            return null;
        }
        if (hint is null)
        {
            logger.LogInformation("  [mosaic] {Light} does not say where it points, so no plate solution is looked for", Path.GetFileName(light.Path));
            return null;
        }
        var start = Stopwatch.GetTimestamp();
        // The caller starts it with the run, so it has usually landed by now.
        await db.InitDBAsync(waitForTycho2BulkLoad: true, cancellationToken: ct);
        var dim = raw.GetImageDim();
        var solved = await new CatalogPlateSolver(db, logger).SolveImageAsync(calibration.For(light).Apply(raw), imageDim: dim, searchOrigin: hint, cancellationToken: ct);
        logger.LogInformation("  [mosaic] {Light}: {Said} in {ElapsedMs} ms", Path.GetFileName(light.Path),
            solved.Solution is { } wcs ? $"its middle lies at RA={wcs.CenterRA:F4}h Dec={wcs.CenterDec:F4}°, by {solved.MatchedStars} stars" : "no plate solution",
            (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        return solved.Solution;
    }

    /// <summary>The number of the panel that each light of a mosaic shows, by its path; a light with too few stars has none.</summary>
    private static async Task<Dictionary<string, int>> PanelsOfAsync(IReadOnlyList<(FrameInfo Frame, FrameMetrics Metrics, float Score, StarList Stars)> lights, CancellationToken ct)
    {
        var (width, height) = lights.Count == 0 ? (0, 0) : (lights[0].Frame.Width, lights[0].Frame.Height);
        var layout = await MosaicPanels.FindAsync([.. lights.Select(static light => new MosaicPanels.Light(light.Stars, light.Frame.Meta.ObjectName))], width, height, ct);
        return layout.Panels.SelectMany(static (panel, number) => panel.Lights.Select(light => (light.Index, Panel: number)))
            .ToDictionary(light => lights[light.Index].Frame.Path, static light => light.Panel, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The viewer's grades of a mosaic's lights, as the cloud judge is to read them: how patchy a sky is it holds against lights of the same object, and where one name stands for several panels, each
    /// of them is an object of its own.
    /// </summary>
    private static ImmutableDictionary<string, LightGrade> GradedByPanel(ImmutableDictionary<string, LightGrade> grades, IReadOnlyDictionary<string, int> panelOf)
    {
        var shared = grades.Where(grade => panelOf.ContainsKey(grade.Key)).GroupBy(static grade => grade.Value.Key.ObjectKey)
            .Where(group => group.Select(grade => panelOf[grade.Key]).Distinct().Count() > 1).Select(static group => group.Key).ToHashSet(StringComparer.Ordinal);
        return shared.Count == 0 ? grades
            : grades.SetItems(grades.Where(grade => shared.Contains(grade.Value.Key.ObjectKey) && panelOf.ContainsKey(grade.Key))
                .Select(grade => KeyValuePair.Create(grade.Key, grade.Value with { Key = grade.Value.Key with { ObjectKey = $"{grade.Value.Key.ObjectKey} PANEL {panelOf[grade.Key] + 1}" } })));
    }

    /// <summary>Judges a mosaic's lights (<see cref="JudgeAsync"/>) and leaves out each panel that keeps fewer than two of them.</summary>
    private async Task<Judged> JudgePanelsAsync(string slug, List<FrameInfo> lightList, List<MatchedLight> lights, MosaicPlan plan,
        List<(FrameInfo Frame, FrameFate Fate, Matrix3x2? Star)> manifestFates, Dictionary<string, (FrameMetrics Metrics, FrameRejectReason Reasons)> frameExtras,
        ImmutableDictionary<string, LightGrade>? cloudGrades, CancellationToken ct)
    {
        var judged = await JudgeAsync(slug, lightList, lights, mosaic: true, manifest: null, manifestFates, frameExtras, cloudGrades, ct);
        var left = judged.Kept.ToLookup(static light => light.Panel);
        var kept = new List<MatchedLight>(judged.Kept.Count);
        foreach (var (panel, count) in lights.CountBy(static light => light.Panel).OrderBy(static panel => panel.Key))
        {
            var own = left[panel].ToList();
            if (own.Count >= 2)
            {
                logger.LogInformation("  [mosaic] panel {Panel} ({Name}): {Kept} of its {Count} lights are stacked", panel + 1, plan.Panels[panel].Name, own.Count, count);
                kept.AddRange(own);
                continue;
            }
            logger.LogWarning("  [mosaic] panel {Panel} ({Name}) is left out: a stack needs two lights, and it has {Kept}", panel + 1, plan.Panels[panel].Name, own.Count);
            foreach (var light in own)
            {
                var fate = manifestFates.FindIndex(each => ReferenceEquals(each.Frame, light.Light));
                manifestFates[fate] = manifestFates[fate] with { Fate = FrameFate.SkippedAloneInItsPanel };
            }
        }
        return judged with { Kept = kept };
    }

    private static MosaicPart PartOf(MosaicPlan plan, int panel, List<MatchedLight> lights, string? whose)
    {
        LightPatches[] places = [.. lights.Select(static light => light.Place).OfType<LightPatches>()];
        return new MosaicPart(panel, $"panel {panel + 1} ({plan.Panels[panel].Name}{(whose is null ? "" : $": {whose}")})", lights, places,
            PixelRect.Intersect(new PixelRect(0, 0, plan.Width, plan.Height), places.Select(static place => place.Reach).Aggregate(PixelRect.Union)));
    }

    /// <summary>A panel's lights, those of each night and camera setting by themselves where they are <paramref name="least"/> or more (<see cref="PartsByTheirSets"/>).</summary>
    /// <remarks>
    /// A stack scales each light by its own sky, which is as bright as the Moon, the exposure and the gain make it. So in one stack of two nights a star comes out between what the two say of it, and
    /// where one of them was framed a little differently the picture changes its brightness along a line. As stacks of their own they are brought to one brightness by their stars, each counts by how
    /// sure it is, and each fades out towards its edge (<see cref="MosaicJoin"/>).
    /// </remarks>
    private static MosaicPart[] PartsOf(MosaicPlan plan, MosaicPart panel, int least)
    {
        var numbers = PartsByTheirSets([.. panel.Lights.Select(static light => (LightGrading.NightOf(light.Light.Meta), CameraSetting.Of(light.Light)))], least);
        return numbers.Distinct().Count() == 1 ? [panel]
            : [.. panel.Lights.Select((light, i) => (Light: light, Part: numbers[i])).GroupBy(static each => each.Part, static each => each.Light).OrderBy(static part => part.Key)
                .Select(part => PartOf(plan, panel.Panel, [.. part], StackCalibration.NameOf([.. part.Select(static light => light.Light)])))];
    }

    /// <summary>
    /// The part of its panel that each light is combined in, by the set that it is of: each set of <paramref name="least"/> lights or more is a part of its own, the largest one first. The others stay
    /// together, or go with the largest set where they are fewer than that. All are one part where no set is large enough.
    /// </summary>
    internal static int[] PartsByTheirSets<TSet>(IReadOnlyList<TSet> setOf, int least) where TSet : notnull
    {
        var sizes = setOf.CountBy(static set => set).OrderByDescending(static set => set.Value).ToArray();
        if (sizes.Length == 0 || sizes[0].Value < least)
        {
            return new int[setOf.Count];
        }
        var others = sizes.Where(set => set.Value < least).Sum(static set => set.Value) >= least ? sizes.Length : 0;
        var partOf = sizes.Select((set, i) => (set.Key, Part: set.Value >= least ? i : others)).ToDictionary(static set => set.Key, static set => set.Part);
        return [.. setOf.Select(set => partOf[set])];
    }

    /// <summary>What a camera was set to for a light, as far as it changes how bright its sky and how many its stars come out.</summary>
    private readonly record struct CameraSetting(TimeSpan Exposure, short Gain, int Offset, string? ReadoutMode)
    {
        public static CameraSetting Of(FrameInfo light) => new(light.Meta.ExposureDuration, light.Meta.Gain, light.Meta.Offset, light.Meta.ReadoutMode);
    }

    /// <summary>
    /// For each of <paramref name="lights"/> the number of those that it is judged beside: they show the same panel and were exposed alike. A light of half the exposure shows fewer stars than the
    /// others of its panel, and is none the worse for it.
    /// </summary>
    private static int[] JudgedBeside(IEnumerable<(FrameInfo Light, int Panel)> lights)
    {
        var numbers = new Dictionary<(int, CameraSetting), int>();
        return [.. lights.Select(light =>
        {
            var beside = (light.Panel, CameraSetting.Of(light.Light));
            return numbers.TryGetValue(beside, out var number) ? number : numbers[beside] = numbers.Count;
        })];
    }

    /// <summary>
    /// What a mosaic is combined in: its panels, those of several nights or camera settings in parts (<see cref="PartsOf"/>) as long as there is memory for that many stacks. Refuses one that does not
    /// even fit with its panels undivided.
    /// </summary>
    /// <param name="plan">The mosaic.</param>
    /// <param name="panels">Its panels, each undivided.</param>
    /// <param name="least">From how many lights on a night and camera setting are a part of their own.</param>
    /// <param name="channels">How many colours a part's stack has.</param>
    /// <param name="inOnePlace">
    /// Given where the stack has chosen by itself to drizzle the mosaic: the greatest share of a part's lights that show the sky in one place. A panel one of whose parts cannot be drizzled by itself
    /// (<see cref="DrizzleStrategy.MostInOnePlace"/>) stays one stack, for that part would refuse the whole mosaic.
    /// </param>
    private MosaicPart[] PartsThatFit(MosaicPlan plan, MosaicPart[] panels, int least, int channels, Func<MosaicPart, float>? inOnePlace)
    {
        MosaicPart[] divided = [.. panels.SelectMany(Divided)];
        if (divided.Length > panels.Length)
        {
            if (Fits(divided, out _, out _))
            {
                var ofSeveral = divided.CountBy(static part => part.Panel).Where(static panel => panel.Value > 1).ToArray();
                logger.LogInformation("  [mosaic] {Count} of {Panels} panels are of several nights or camera settings: they are combined in {Parts} parts, which their stars bring to one brightness",
                    ofSeveral.Length, panels.Length, ofSeveral.Sum(static panel => panel.Value));
                return divided;
            }
            logger.LogWarning("  [mosaic] some panels are of several nights or camera settings, and there is not the memory to combine those by themselves: each panel is one stack, in which their stars differ a little");
        }
        if (!Fits(panels, out var needed, out var free))
        {
            throw new IntegrationRefusedException(FormattableString.Invariant(
                $"This mosaic is a picture of {plan.Width} by {plan.Height} pixels, and joining its panels takes {needed / 1e9:0.0} GB of memory, of which {free / 1e9:0.0} GB are free here. ")
                + "Stack fewer panels at once, or stack it on a computer with more memory.");
        }
        return panels;

        MosaicPart[] Divided(MosaicPart panel)
        {
            var parts = PartsOf(plan, panel, least);
            if (parts.Length == 1 || inOnePlace is null || parts.FirstOrDefault(part => inOnePlace(part) > DrizzleStrategy.MostInOnePlace) is not { } unmoved)
            {
                return parts;
            }
            logger.LogInformation("  [mosaic] the lights of {Part} were not moved enough from one to the next to be drizzled by themselves, so their panel is one stack, in which the stars of its nights and camera settings differ a little",
                unmoved.Name);
            return [panel];
        }

        // The parts' own stacks lie in memory until they are joined, and so does the canvas with its maps: a master, its counts and its errors in three colours, and two maps of one plane.
        bool Fits(MosaicPart[] parts, out long needed, out long free)
        {
            var perPixel = ((3L * channels) + 2) * sizeof(float);
            needed = (((long)plan.Width * plan.Height) + parts.Sum(static part => (long)part.Window.Width * part.Window.Height)) * perPixel;
            free = MemoryBudget.Current.FreeBytes;
            if (needed > free)
            {
                // That was so at the last collection. What was let go since, the lights just measured among it, counts as used until the next, and the frames kept for reuse go in the one after it.
                for (var twice = 0; twice < 2; twice++)
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                }
                free = MemoryBudget.Current.FreeBytes;
            }
            return needed <= free;
        }
    }

    // The photosites that any of the masks has; null where there is no mask.
    private static BitMatrix[]? UnionOf(IReadOnlyList<BitMatrix[]> masks, int width, int height)
    {
        if (masks.Count <= 1)
        {
            return masks.Count == 0 ? null : masks[0];
        }
        var union = new BitMatrix(height, width);
        foreach (var mask in masks)
        {
            BadPixelAccumulator.UnionInto(union, mask[0], width, height);
        }
        return [union];
    }

    /// <summary>How far from its middle a star's light is counted, px: far enough for the panel with the widest stars.</summary>
    private static float StarRadiusOf(IEnumerable<IReadOnlyList<MatchedLight>> panels) => 2.5f * panels.Max(static lights =>
    {
        var widths = lights.Select(static light => light.Metrics.MedianFwhm).Where(static width => width > 0f && float.IsFinite(width)).Order().ToArray();
        return widths.Length == 0 ? 3f : widths[widths.Length / 2];
    });

    // What the join did to each part, so that one that comes out wrong can be looked up.
    private void SayHowTheyWereJoined(IReadOnlyList<MosaicPart> parts, ImmutableArray<ImmutableArray<MosaicJoin.Fitting>> fittings)
    {
        for (var p = 0; p < parts.Count; p++)
        {
            logger.LogInformation("  [mosaic] {Part}: its colours times {Scales}, and {Heights} added, in the corners {Corners} of the sky more; it then stands off its neighbours by {Off}", parts[p].Name,
                string.Join(" / ", fittings[p].Select(static each => each.Scale.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture))),
                // Rounded first: a hair below nought would come out as "-+0.0%".
                string.Join(" / ", fittings[p].Select(static each => (Math.Round(each.Height, 5) + 0.0).ToString("+0.00000;-0.00000", System.Globalization.CultureInfo.InvariantCulture))),
                string.Join(" / ", fittings[p].Select(static each => (Math.Round(each.Corners, 3) + 0.0).ToString("+0.0%;-0.0%", System.Globalization.CultureInfo.InvariantCulture))),
                double.IsNaN(fittings[p][0].StillOff) ? "nothing that was measured, for it meets none"
                    : string.Join(" / ", fittings[p].Select(static each => each.StillOff.ToString("0.00%", System.Globalization.CultureInfo.InvariantCulture))) + " at most in nine of ten places");
        }
    }
}
