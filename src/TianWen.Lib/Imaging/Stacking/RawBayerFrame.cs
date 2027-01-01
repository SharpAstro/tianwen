using System.Numerics;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// One raw CFA frame yielded by the drizzle producer in
/// <see cref="StackingPipeline"/>. The image is the calibrated 1-channel
/// Bayer plane (no debayer applied) -- the strategy is responsible for
/// dispatching pixel colour via
/// <see cref="SensorType.GetBayerPatternMatrix"/> on
/// <paramref name="RawCfa"/>'s <c>ImageMeta</c>. The transform is the
/// composed source-to-canvas affine (per-frame registration result × the
/// group's canvas shift), so the strategy applies it directly without
/// inversion. <paramref name="ColourShifts"/> says how far each photosite colour sat from green (source pixels,
/// #1993), and <see cref="DrizzleStrategy"/> deposits each colour's drops that far the other way.
/// </summary>
/// <remarks>
/// Distinct from the standard <see cref="IntegrationJob.WarpedFrameAt"/>
/// producer which yields debayered + warped 3-channel <see cref="Image"/>s.
/// Only <see cref="DrizzleStrategy"/> consumes <see cref="RawBayerFrame"/>;
/// other strategies should never see it (the
/// <see cref="IntegrationJob.RawBayerFrameAt"/> producer stays null when a
/// non-drizzle strategy runs).
/// </remarks>
public sealed record RawBayerFrame(
    Image RawCfa,
    Matrix3x2 TransformToCanvas,
    ChannelShifts ColourShifts = default)
{
    /// <summary>Where the frame lies on the canvas patch by patch, for one that lies bent, as in a mosaic; null where <see cref="TransformToCanvas"/> says it for all of it.</summary>
    internal LightPatches? Bent { get; init; }

    /// <summary>What brings the frame to the contrast of its stack's others, and what it counts there; null where that is not known, and then its sky says it (<see cref="SharedContrast"/>).</summary>
    internal FrameContrast? Contrast { get; init; }

    /// <summary>Where the frame lies on the canvas, bent or in one piece.</summary>
    internal LightPatches Place => Bent ?? LightPatches.InOnePiece(RawCfa.Width, RawCfa.Height, TransformToCanvas);
}
