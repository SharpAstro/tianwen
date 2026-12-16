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
    /// star's peak deep on a real frame; held, 0.3 percent, with less grain in red and blue. The light of the stars above 200 sigma on
    /// that IMX533 frame is kept within 3 percent as an AVERAGE over the places a star falls on the mosaic, as a dithered stack sees it;
    /// the synthetic 1.7 px test star's mean over places has green about 6 percent high, and small drizzled stars read 0.92 to 1.02.
    /// One star on one still is not: a small star (about 1.7 px wide) takes a colour cast that depends on its place on the mosaic,
    /// strongest when it is centred on a red or a blue photosite (the light of the channel under it high, the opposite one low), so on
    /// a still the choice trades the dark ring for that cast.
    /// For still frames: a planetary stream and its master keep <see cref="MHC"/>, whose sharpness at a limb this was not measured on.
    /// After <see cref="Auto"/> so the numbers already written stay put.
    /// </summary>
    [Description("Malvar-He-Cutler, held between its neighbours")]
    MHCHeld,
}
