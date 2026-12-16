using System.ComponentModel;

namespace TianWen.Lib.Imaging;

public enum DebayerAlgorithm
{
    None,
    BilinearMono,
    [Description("Variable number of gradients")]
    VNG,
    [Description("Adaptive homogeneity-directed demosaicing")]
    AHD,
    // Appended last so the existing numeric values stay stable for any serialized profile state.
    [Description("Malvar-He-Cutler gradient-corrected linear")]
    MHC,

    /// <summary>
    /// Let the viewer pick from the frame itself. A UI-level intent, NOT a GPU mode: it is resolved to
    /// a concrete algorithm before the viewer's <c>GpuDebayerMode</c> is asked,
    /// so it never reaches the shader (which only ever sees None/BilinearMono/MHC/VNG). Deliberately
    /// LAST, like <see cref="StretchMode.Auto"/> and for the same reason: the numeric values already
    /// written into serialized viewer state stay put.
    /// Resolution: <see cref="DebayerAlgorithmExtensions.ResolveAuto"/>.
    /// </summary>
    Auto,

    /// <summary>
    /// <see cref="MHC"/> with every filled-in value kept between the lowest and highest of the photosites of its colour beside it (#2787).
    /// MHC's correction overshoots next to a small bright star and draws a checkerboard of dark pixels round it, 12 percent of the
    /// star's peak deep on a real frame; held, 0.3 percent, with less grain in red and blue and, over many stars, their light within 3 percent.
    /// ONE small star in ONE frame still takes a tint from the photosite it lands on, about as much as VNG gives it and more than MHC does.
    /// For still frames: a planetary stream and its master keep <see cref="MHC"/>, whose sharpness at a limb this was not measured on.
    /// After <see cref="Auto"/> so the numbers already written stay put.
    /// </summary>
    [Description("Malvar-He-Cutler, held between its neighbours")]
    MHCHeld,
}
