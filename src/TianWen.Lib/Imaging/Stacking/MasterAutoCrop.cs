using System;
using System.Linq;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Geometry;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>A step the rule applied: the rectangle before and after it.</summary>
public readonly record struct MasterAutoCropApplied(PixelRect Before, PixelRect After);

/// <summary>
/// What one auto-crop scan found: the rectangle, which of the two tiers answered, and whether the
/// walk refused an edge. All three are needed at the status bar, because a crop is a border that is
/// missing and the only other evidence is the file looking different.
/// </summary>
/// <param name="Rect">The area to keep, in full-frame pixels, after the rule was applied.</param>
/// <param name="FromCoverage">True when the master's own coverage plane answered (exact), false when
/// the edge-noise walk did (an estimate).</param>
/// <param name="Declined">True when at least one edge refused: its noise was still falling at the
/// bound, so that edge was left alone by the walk. Only meaningful for the walk.</param>
/// <param name="Trims">The walk's four verdicts, or null where it did not run (the coverage plane
/// answered, or the union was empty). A caller that wants to act on a REFUSAL needs to know WHICH
/// edge refused, which the aggregate <paramref name="Declined"/> cannot say: keeping a refused
/// edge is right for a viewer, and wrong where the crop feeds a background model.</param>
/// <param name="DeclinedTrim">What the rule's policy took off the declined edges (before and after),
/// or null when it took nothing.</param>
/// <param name="Margin">What the rule's margin took off every edge (before and after), or null when it
/// was zero or ignored.</param>
/// <param name="MarginIgnored">True when a margin was asked for and would have left nothing, so was ignored.</param>
/// <param name="DeclinedTrimKept">True when trimming the declined edges would have left nothing, so they were kept.</param>
public readonly record struct MasterAutoCropResult(
    PixelRect Rect,
    bool FromCoverage,
    bool Declined,
    CoverageEdgeTrims? Trims = null,
    MasterAutoCropApplied? DeclinedTrim = null,
    MasterAutoCropApplied? Margin = null,
    bool MarginIgnored = false,
    bool DeclinedTrimKept = false);

/// <summary>
/// What counts as a hole in a coverage plane: a block of <paramref name="BlockPx"/> px holding under
/// <paramref name="UnderFraction"/> of full weight, where that reaches the border.
/// </summary>
/// <param name="UnderFraction">The share of full coverage a block has to hold to be kept.</param>
/// <param name="BlockPx">The block side the plane is read over.</param>
public readonly record struct CoverageAbsence(double UnderFraction, int BlockPx)
{
    /// <summary>
    /// The stack's rule, half of full weight over 8 px blocks: fine enough that a corner wedge costs little more than itself,
    /// coarse enough (64 drizzle cells) that a cell's own 10 % scatter averages out.
    /// </summary>
    public static CoverageAbsence InsideTheOutline { get; } = new(UnderFraction: 0.5, BlockPx: 8);
}

/// <summary>
/// The crop rule: what a refused edge loses, and an optional margin. One rule per kind of consumer,
/// stated by the caller, never implied.
/// </summary>
/// <param name="Policy">What the walk's refused edges lose. <see cref="CoverageTrimPolicy.KeepEveryPixel"/>
/// is for a person looking (every pixel that exists); the producing policy with a
/// <see cref="CoverageTrimPolicy.DeclinedFraction"/> is for a model.</param>
/// <param name="Margin">Fraction of each axis inset from every edge after the scan, held to 0 to
/// <see cref="MaxMargin"/> by the rule itself. An inset that would leave 16 px or less on either axis is ignored.</param>
public sealed record MasterAutoCropRule(CoverageTrimPolicy Policy, double Margin = 0.0)
{
    /// <summary>The largest margin a rule holds: a quarter of each axis from every edge.</summary>
    public const double MaxMargin = 0.25;

    private readonly double _margin = HeldMargin(Margin);

    /// <summary>The margin that is applied: what was given, held to 0 to <see cref="MaxMargin"/> (a value that is not a
    /// number is none). The constructor, a <c>with</c> and <see cref="ForModel"/> all pass through here, so a caller
    /// prints it as it stands. It was held in <see cref="ForModel"/> alone, and a rule from the constructor said 0.9
    /// where 0.25 was applied.</summary>
    public double Margin
    {
        get => _margin;
        init => _margin = HeldMargin(value);
    }

    private static double HeldMargin(double margin) => double.IsNaN(margin) ? 0.0 : Math.Clamp(margin, 0.0, MaxMargin);

    /// <summary>
    /// What the coverage plane takes off. Null, which is every rule but <see cref="ForStack"/>: all that not every frame
    /// reached (<see cref="Image.CoverageCropRectangle"/>, which goes by the outline the master states where it states one).
    /// Given: holes alone, for a caller that states the outline itself and so needs no rim from the plane.
    /// </summary>
    /// <remarks>
    /// The two differ where the plane is a few percent short beside the rim. Measured on the SV605CC Tarantula of
    /// 2026-10-17: one 16 px block there held 0.927 of full weight (masked warm pixels cluster in that corner), the
    /// every-frame rule took it for rim, and since a rectangle can remove a block only as a stripe it cost 34 good columns.
    /// </remarks>
    public CoverageAbsence? Absence { get; init; }

    /// <summary>The stack's rule, beside the outline it knows: the coverage plane takes off holes alone, and there is no margin.</summary>
    public static MasterAutoCropRule ForStack { get; } =
        new(CoverageTrimPolicy.KeepEveryPixel) { Absence = CoverageAbsence.InsideTheOutline };

    /// <summary>The viewer's rule: a refused edge is left alone and there is no margin.</summary>
    public static MasterAutoCropRule ForViewing { get; } = new(CoverageTrimPolicy.KeepEveryPixel);

    /// <summary>The rule for a crop that feeds a model: the producing policy with its declined fraction
    /// clamped to 0 to 0.25 (0 keeps a refused edge, as the viewer does), and the margin, which the rule holds to
    /// its own range (<see cref="Margin"/>).</summary>
    public static MasterAutoCropRule ForModel(double declinedFraction, double margin = 0.0) =>
        new(declinedFraction > 0
            ? CoverageTrimPolicy.Default with { DeclinedFraction = Math.Clamp(declinedFraction, 0.0, 0.25) }
            : CoverageTrimPolicy.KeepEveryPixel, margin);
}

/// <summary>
/// Finds the area of a stacked master worth keeping, as ONE routine for the viewer, <c>image autocrop</c> and
/// <c>tianwen stack</c> (#2291). Runs off the render thread: reading a coverage sidecar decodes a second
/// full-frame FITS, and the walk measures four edge profiles.
/// </summary>
/// <remarks>
/// <para><b>The exact tier wins wherever it exists.</b> A TianWen drizzle master writes its
/// accumulated per-pixel weight to <c>&lt;master&gt;.rejection.fits</c>, which states the covered
/// area outright; everything else (another program's composite, an older sidecar that cannot say
/// which kind of map it is) gets the estimate. The same split as the mount limits' mechanical
/// tier: a fallback, never a cross-check.</para>
/// <para>Both tiers start from <see cref="Image.LargestCoveredRectangle()"/>, and the walk runs even
/// when that keeps the whole frame. A frame with no canvas ring can still carry the band: a stack
/// someone has already cropped to its zero-free rectangle is exactly that shape, and it is the file
/// most likely to be handed to a viewer. Skipping the walk there to save a second was the first
/// version, and it made the feature silently not apply to the case that needs it most. An ordinary
/// photograph answers "nothing to trim" on its own: vignetting LOWERS a corner's absolute noise
/// along with its signal, so the outermost band is never the noisiest part of the profile.</para>
/// <para><b>The stack states its outline</b>, the rectangle every frame's footprint reaches, which the registration knows
/// exactly and no file says. With it there is no rim to find: the plane only takes holes out of it
/// (<see cref="MasterAutoCropRule.ForStack"/>), and without a plane it stands as it is. The edge walk is for a master
/// nobody can say that of.</para>
/// <para><b>What the rule touches.</b> The policy applies to the walk's refused edges only; the coverage
/// plane's rectangle is exact, so it has none. The margin is the caller's explicit request and is applied
/// on either tier, as <c>image autocrop --margin</c> always did.</para>
/// </remarks>
public static class MasterAutoCrop
{
    private const int MinInsetSpan = 16;

    /// <summary>Scans <paramref name="image"/> (the master at <paramref name="filePath"/>, which names the
    /// sidecar) and applies <paramref name="rule"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="rule"/> states an <see cref="MasterAutoCropRule.Absence"/>: holes alone
    /// only make sense beside an outline, so such a rule goes to the overload that takes one.</exception>
    public static MasterAutoCropResult Scan(Image image, string? filePath, MasterAutoCropRule rule, ILogger? logger = null)
        => Scan(image, rule, filePath is { Length: > 0 } path ? Beside(path) : null, logger);

    /// <summary>
    /// <see cref="Scan(Image, string?, MasterAutoCropRule, ILogger?)"/> for a caller whose coverage plane may be no file it can name: a
    /// project's crop step, whose input can be made in memory and hands its plane on (<see cref="Workbench.OperationInput.ReadMap"/>).
    /// </summary>
    /// <param name="image">The master.</param>
    /// <param name="rule">What is done with what the scan finds.</param>
    /// <param name="readCoverage">Gives the plane, or null where there is none; null for a master that has none. The scan releases it.</param>
    /// <param name="logger">Told which tier answered.</param>
    /// <exception cref="ArgumentException"><paramref name="rule"/> states an <see cref="MasterAutoCropRule.Absence"/>.</exception>
    public static MasterAutoCropResult Scan(Image image, MasterAutoCropRule rule, Func<Image?>? readCoverage, ILogger? logger = null)
    {
        RequireNoAbsence(rule);
        var union = image.LargestCoveredRectangle();
        if (union.Width <= 0 || union.Height <= 0)
        {
            // Nothing is covered, so there is nothing to inset: a margin that was asked for is reported as
            // ignored, as it is when the inset would leave 16 px or less, and not passed over in silence.
            return new MasterAutoCropResult(union, FromCoverage: false, Declined: false) { MarginIgnored = rule.Margin > 0 };
        }

        if (readCoverage is not null)
        {
            try
            {
                if (TryCoverageRect(image, readCoverage, rule, out var exact) && exact.Width > 0 && exact.Height > 0)
                {
                    logger?.LogDebug("Auto-crop from the coverage plane: {W}x{H} at ({X},{Y})",
                        exact.Width, exact.Height, exact.X, exact.Y);
                    return WithMargin(image, new MasterAutoCropResult(exact, FromCoverage: true, Declined: false), rule);
                }
            }
            catch (Exception ex)
            {
                // A sidecar that cannot be read is not a reason to refuse the crop: fall through to the
                // walk, which needs nothing but the pixels already in hand.
                logger?.LogDebug(ex, "The master's coverage plane could not be used");
            }
        }

        var trims = CoverageEdgeWalk.Measure(image, union);
        logger?.LogDebug(
            "Auto-crop edge walk: left {L} top {T} right {R} bottom {B} (declined: {Declined})",
            trims.Left.Depth, trims.Top.Depth, trims.Right.Depth, trims.Bottom.Depth, trims.AnyDeclined);

        // The walk's verdicts are applied as a person looking would want them (KeepEveryPixel: a refused
        // edge is left alone), then once more under the rule's policy, so the result can say what the
        // policy took off a declined edge. The stacker and the CLI share CoverageTrimPolicy.Default.
        var viewed = trims.Apply(union, CoverageTrimPolicy.KeepEveryPixel);
        var result = new MasterAutoCropResult(viewed, FromCoverage: false, trims.AnyDeclined, trims);
        if (trims.AnyDeclined && rule.Policy.DeclinedFraction > 0 && viewed.Width > 0 && viewed.Height > 0)
        {
            var held = trims.Apply(viewed, rule.Policy);
            result = held != viewed
                ? result with { Rect = held, DeclinedTrim = new MasterAutoCropApplied(viewed, held) }
                : result with { DeclinedTrimKept = true };
        }

        return WithMargin(image, result, rule);
    }

    /// <summary>
    /// The scan of a caller that knows <paramref name="outline"/>, the rectangle every frame's footprint reaches, and holds
    /// the coverage plane in memory: <c>tianwen stack</c>. The plane only ever takes something off the outline, which stands
    /// as it is where there is no plane, where the plane is not on the image's grid, and where nothing would be left of it.
    /// </summary>
    /// <remarks>
    /// The outline is where every frame's OUTLINE reaches, not where its pixels did: a photosite the bad-pixel mask drops
    /// from every frame leaves a hole the outlines cannot see. Measured on the SV605CC Tarantula of 2026-10-17: the dark
    /// mask flagged the sensor's warm corner whole, the subs moved only +-9 px all night, and the outline kept a 22 px wedge
    /// with 197 pixels no frame reached.
    /// </remarks>
    public static MasterAutoCropResult Scan(Image image, PixelRect outline, Image? coverage, MasterAutoCropRule rule, ILogger? logger = null)
    {
        if (outline.IsEmpty)
        {
            return new MasterAutoCropResult(outline, FromCoverage: false, Declined: false) { MarginIgnored = rule.Margin > 0 };
        }

        var kept = outline;
        var fromCoverage = false;
        if (coverage is not null && coverage.Width == image.Width && coverage.Height == image.Height
            && CoveredRect(image, coverage, rule) is { IsEmpty: false } covered
            && PixelRect.Intersect(outline, covered) is { IsEmpty: false } clipped)
        {
            fromCoverage = true;
            kept = clipped;
            if (clipped != outline)
            {
                logger?.LogInformation("  [autocrop] {Outline} clipped to {Clipped} where the coverage plane shows absence", outline, clipped);
            }
        }

        return WithMargin(image, new MasterAutoCropResult(kept, fromCoverage, Declined: false), rule);
    }

    /// <summary>What <paramref name="rule"/> keeps of a coverage plane.</summary>
    private static PixelRect CoveredRect(Image image, Image coverage, MasterAutoCropRule rule)
        => rule.Absence is { } absence
            ? image.LargestCoveredRectangle(coverage, absence.UnderFraction, absence.BlockPx)
            : image.CoverageCropRectangle(coverage);

    /// <summary>
    /// The exact tier on its own: the rectangle the coverage sidecar beside <paramref name="masterPath"/> states for
    /// <paramref name="image"/>. False when the master has no sidecar that says which pixels every frame covered;
    /// true with an empty rectangle when it has one and nothing is covered. One routine for <see cref="Scan"/>
    /// and for the callers that want the covered area and no edge walk (the dataset's sky patch and its gradient
    /// fit), so the plane is read, thresholded and released the same way everywhere.
    /// </summary>
    public static bool TryCoverageRect(Image image, string masterPath, out PixelRect rect)
        => TryCoverageRect(image, Beside(masterPath), MasterAutoCropRule.ForViewing, out rect);

    // The coverage plane beside a master's file, read when it is asked for.
    private static Func<Image?> Beside(string masterPath)
        => () => IntegrationFitsWriter.TryReadCoverageMap(masterPath, out var coverage) ? coverage : null;

    private static void RequireNoAbsence(MasterAutoCropRule rule)
    {
        if (rule.Absence is not null)
        {
            throw new ArgumentException("A rule that takes holes alone from the coverage plane needs the outline it is beside: use the overload that takes one.", nameof(rule));
        }
    }

    private static bool TryCoverageRect(Image image, Func<Image?> readCoverage, MasterAutoCropRule rule, out PixelRect rect)
    {
        rect = PixelRect.Empty;
        if (readCoverage() is not { } coverage)
        {
            return false;
        }

        try
        {
            rect = CoveredRect(image, coverage, rule);
            return true;
        }
        finally
        {
            coverage.Release();
        }
    }

    /// <summary>Describes each refused edge the rule's policy took off, for a caller that prints it; empty
    /// when it took nothing.</summary>
    public static string DescribeDeclined(MasterAutoCropResult scan, MasterAutoCropRule rule)
    {
        if (scan is not { Trims: { } trims, DeclinedTrim: { } applied })
        {
            return "";
        }

        var rect = applied.Before;
        var policy = rule.Policy;
        return string.Join(", ", new[]
        {
            policy.Describe("left", trims.Left, policy.DepthFor(trims.Left, rect.Width)),
            policy.Describe("top", trims.Top, policy.DepthFor(trims.Top, rect.Height)),
            policy.Describe("right", trims.Right, policy.DepthFor(trims.Right, rect.Width)),
            policy.Describe("bottom", trims.Bottom, policy.DepthFor(trims.Bottom, rect.Height)),
        }.Where(e => e is not null));
    }

    private static MasterAutoCropResult WithMargin(Image image, MasterAutoCropResult scan, MasterAutoCropRule rule)
    {
        var margin = rule.Margin;
        if (margin <= 0)
        {
            return scan;
        }

        var rect = scan.Rect;
        var ix = (int)Math.Round(image.Width * margin);
        var iy = (int)Math.Round(image.Height * margin);
        var inset = new PixelRect(rect.X + ix, rect.Y + iy, rect.Width - 2 * ix, rect.Height - 2 * iy);
        return inset.Width > MinInsetSpan && inset.Height > MinInsetSpan
            ? scan with { Rect = inset, Margin = new MasterAutoCropApplied(rect, inset) }
            : scan with { MarginIgnored = true };
    }
}
