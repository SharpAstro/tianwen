using TianWen.Lib.Imaging.Planetary;

namespace TianWen.Lib.Imaging;

public enum StretchMode
{
    None,
    Linked,
    Unlinked,
    Luma,

    /// <summary>
    /// Let the viewer pick between <see cref="Linked"/> and <see cref="Unlinked"/> from the frame and
    /// whether a colour calibration is active. A UI-level intent, NOT a shader mode: it is resolved to a
    /// concrete mode before <see cref="StretchUniforms"/> is built, so it never reaches the GLSL/CPU
    /// stretch (which only ever sees None/Linked/Unlinked/Luma). Deliberately LAST so the numeric values
    /// the shader reads for the real modes are unchanged. Resolution: <see cref="StretchModeExtensions.ResolveAuto"/>.
    /// </summary>
    Auto,

    /// <summary>
    /// The high-key planetary stretch (<see cref="Image.ComputePlanetaryStretchUniforms"/>): black at each channel's 0.5th percentile,
    /// white at the 99.9th on one common scale, a gamma of 0.75. The one <c>planetary stack</c>'s preview is rendered with, so a
    /// planet's master looks the same in the viewer as in its PNG. A UI intent like <see cref="Auto"/>: the producer resolves it to
    /// <see cref="Unlinked"/> uniforms from the frame's own percentiles, and it never reaches the shader.
    /// </summary>
    Planetary,

    /// <summary>
    /// <see cref="Unlinked"/>, and the three colours then mixed from hydrogen and oxygen (<see cref="Image.LayPalette"/>): a palette for a picture
    /// through a filter that passes the two lines, here <see cref="LinePalette.Foraxx"/>. The solver answers it with <see cref="Unlinked"/>
    /// uniforms that say which palette (<see cref="StretchUniforms.Palette"/>), so the value itself never reaches the shader. What takes the lines
    /// apart before the stretch, and makes them equally bright after it, whoever has the picture puts on those uniforms (<see cref="PaletteLook"/>).
    /// </summary>
    Foraxx,

    /// <summary>As <see cref="Foraxx"/>, in the palette <see cref="LinePalette.RedTeal"/>.</summary>
    RedTeal,

    /// <summary>As <see cref="Foraxx"/>, in the palette <see cref="LinePalette.OrangeAzure"/>.</summary>
    OrangeAzure,

    /// <summary>As <see cref="Foraxx"/>, in the palette <see cref="LinePalette.GoldBlue"/>.</summary>
    GoldBlue,
}

/// <summary>
/// The ONE resolver of <see cref="StretchMode.Auto"/>. It lives beside the enum rather than in the viewer
/// because a headless producer needs the same answer: the Explorer thumbnail (<see cref="ThumbnailRenderer"/>)
/// must show what the viewer will show when the file is opened, and a second copy of a three-line rule is
/// exactly how two renderings of one frame start to disagree.
/// </summary>
public static class StretchModeExtensions
{
    extension(StretchMode mode)
    {
        /// <summary>
        /// Resolves <see cref="StretchMode.Auto"/> to a concrete mode; returns any other mode unchanged.
        /// Colour + a calibration to show -&gt; Linked (the WB survives as colour); colour without one -&gt;
        /// Unlinked (each channel's background neutralised, no cast asserted); mono -&gt; Linked (the two
        /// coincide). Called by the producers before a <see cref="StretchUniforms"/> is built, so Auto
        /// never reaches the shader.
        /// </summary>
        /// <param name="colourIsNotPhotometric">
        /// True when the frame's colour is not a measurement of the sky, which makes it Unlinked whatever
        /// the calibration says. Two things say so, and the second is the one that reaches real files.
        /// <list type="bullet">
        /// <item>The balance is a GUESS from the sky, and the light came through a LINE-SELECTIVE filter: a nebula fills such a
        /// frame, and its sky says nothing about white. A balance measured from the STARS is a measurement through that filter too
        /// (<c>docs/plans/narrowband-colour.md</c>, ADR-14): until 2026-12-31 it was taken for a fit of nothing.</item>
        /// <item>The frame is RANK-DEFICIENT: an HOO composite puts OIII in both green and blue, so three
        /// gains are being fitted to two independent measurements. This is the case an HOO master from
        /// another tool actually hits, because such a file often carries no filter, instrument or sensor
        /// header for the first test to read.</item>
        /// </list>
        /// <para><b>Only vetoes when a calibration is what would otherwise make it Linked</b>, because
        /// a bogus white balance is the entire reason the veto exists and with none active there is no
        /// fit to preserve. It used to fire unconditionally, which cost the case it was written about:
        /// an HOO composite carrying no calibration, already colour-balanced by the tool that made it,
        /// opened Unlinked and had three curves fitted to the noise between channels that were already
        /// in agreement -- discarding the very colour the file came with.</para>
        /// </param>
        /// <param name="channelsAlreadyAgree">
        /// True when this frame's per-channel backgrounds are ALREADY level, which makes it Linked even
        /// with no calibration to show. <b>Measured, never declared</b>: it used to be a provenance flag
        /// set only by our own enhance path, so a frame flattened in ANY other tool carried nothing and
        /// got the opposite answer -- which is every Astro Pixel Processor, Siril or GraXpert master a
        /// user opens. The measurement costs nothing: the per-channel medians are computed at document
        /// open because the stretch needs them to render the first frame at all.
        /// <para><b>Unlinked exists to neutralise a background that has not been neutralised.</b> Once
        /// a corrector has done it, three per-channel curves are being fitted to three nearly
        /// identical inputs, so what separates them is no longer the sky but the noise: measured on an
        /// enhanced 10P drizzle master, the channel medians landed within 0.15 percent of each other
        /// while the MADs still spanned 1.7x, and the frame rendered as a flat crimson wash. Linked
        /// applies ONE curve, which is the honest answer for a frame whose channels have already been
        /// brought into agreement -- and it is what the user reached for by hand before this rule
        /// existed.</para>
        /// <para>The threshold is 0.15 percent of the median, which is not a free parameter: it is the
        /// separation measured on an enhanced 10P drizzle master whose channels had been brought into
        /// agreement, and an Astro Pixel Processor HOO composite sits at 0.1 percent. A frame that has
        /// NOT been levelled is nowhere near it -- an uncalibrated OSC sky is percents apart, which is
        /// what a white balance of 1.44 / 1.00 / 1.23 is describing.</para>
        /// </param>
        /// <param name="colours">
        /// What the person chose (<see cref="ImageMeta.Colours"/>, or the host's own option), which wins over what the frame suggests:
        /// every colour by itself, or a palette for two lines. <see cref="PictureColours.Measured"/> is what the frame's own answer comes to
        /// wherever there is a balance to show, and where there is none it cannot be had.
        /// </param>
        public StretchMode ResolveAuto(bool isColour, bool calibrationActive,
            bool colourIsNotPhotometric = false, bool channelsAlreadyAgree = false, PictureColours colours = PictureColours.Auto)
            => mode is not StretchMode.Auto ? mode
                : !isColour ? StretchMode.Linked
                : colours.Palette is { } palette ? palette.Mode
                : colours is PictureColours.Separate ? StretchMode.Unlinked
                : colourIsNotPhotometric && calibrationActive ? StretchMode.Unlinked
                : calibrationActive || channelsAlreadyAgree ? StretchMode.Linked
                : StretchMode.Unlinked;
    }

    extension(StretchMode)
    {
        /// <summary>
        /// The ONE rule for which stretch a frame opens in when it is not pre-stretched: <see cref="StretchMode.Planetary"/> for a
        /// planet's frame (its <c>OBJECT</c> names a planet or the Moon: a planetary stack's master, a SharpCap FITS frame), else
        /// <paramref name="otherwise"/>. The viewer and the Explorer thumbnail both ask it, so a master shows the same in both. A
        /// deep-sky auto-stretch lifts a planet's sky to a quarter: a 1,500-frame stack's sky, its noise 3e-5, came up thirty
        /// thousand times as grain with the disk blown white (reported 2026-10-02).
        /// </summary>
        public static StretchMode ForFrame(ImageMeta meta, StretchMode otherwise)
        {
            if (PlanetaryCaptureName.Named(meta.ObjectName) is not null)
            {
                return StretchMode.Planetary;
            }
            return otherwise;
        }
    }
}
