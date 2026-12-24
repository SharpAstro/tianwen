using System;
using System.Numerics;

namespace TianWen.Lib.Imaging;

/// <summary>
/// How far each colour sat from the reference colour in a frame's own pixels, as the stacker carries it from the measure pass
/// to the warp and the drizzle deposit (#1993): the colour's light lies at (reference + shift), so placing the colour ON the
/// reference means sampling it that far the other way. The same sign as <see cref="ChannelOffset"/>.
/// </summary>
/// <param name="Red">Red's shift from the reference, source px.</param>
/// <param name="Green">Green's shift from the reference, source px (zero when green is the reference).</param>
/// <param name="Blue">Blue's shift from the reference, source px.</param>
/// <param name="Larger">By what share the lens draws red, green and blue larger than the reference (0.0012 is 0.12 %, #2916), about
/// <paramref name="About"/>: with one the shifts above hold there, and a colour's shift at a place is <see cref="At"/>.</param>
/// <param name="About">The frame's middle, source px. Not asked where no colour is larger.</param>
/// <remarks>
/// <para><b>The shift is in SOURCE pixels and is taken out BEFORE the registration transform</b>, because dispersion is a
/// property of the optics and the frame's own axes, not of the sky: a field rotation or a flip in the transform turns the
/// registration but not the dispersion. So is what a lens draws larger. A colour plane is therefore warped by <see cref="Compose"/>, the
/// translation by minus its shift, made smaller again about the frame's middle, followed by the frame's transform, and a drizzle drop of
/// that colour lands where <see cref="OnCanvas"/> says, beside where the transform alone would put it.</para>
/// <para><c>default</c> is no shift: every colour is placed by the transform alone, which is what every caller that never
/// measured gets, bit for bit.</para>
/// </remarks>
public readonly record struct ChannelShifts(Vector2 Red, Vector2 Green, Vector2 Blue, Vector3 Larger = default, Vector2 About = default)
{
    /// <summary>No shift on any colour.</summary>
    public static ChannelShifts None => default;

    /// <summary>Whether no colour moves.</summary>
    public bool IsZero => Red == Vector2.Zero && Green == Vector2.Zero && Blue == Vector2.Zero && Larger == Vector3.Zero;

    /// <summary>The longest shift of any colour anywhere on the frame, px: in a corner, where the lens draws one larger, and the corners are as
    /// far from the middle as the frame's first pixel is.</summary>
    public float MaxLength => MathF.Max(Longest(0), MathF.Max(Longest(1), Longest(2)));

    private float Longest(int channel) => this[channel].Length() + (MathF.Abs(Larger[channel]) * About.Length());

    /// <summary>
    /// Whole source pixels a strip's source rectangle is widened by so every sample a shifted colour reads is inside it:
    /// the longest shift, rounded up. Zero when nothing moves.
    /// </summary>
    public int HaloPx => (int)MathF.Ceiling(MaxLength);

    /// <summary>One colour's shift, by <see cref="CfaChannel"/> index (0 red, 1 green, 2 blue).</summary>
    public Vector2 this[int channel] => channel switch
    {
        0 => Red,
        1 => Green,
        _ => Blue,
    };

    /// <summary>One colour's shift at a place of the frame, px.</summary>
    public Vector2 At(int channel, Vector2 place) => this[channel] + (Larger[channel] * (place - About));

    /// <summary>
    /// The shifts a measurement read, none when it did not read (<see cref="ChannelOffsetsResult.IsMeasured"/> false): a frame with too few stars
    /// aligns with zero offsets, never a guess. With them <paramref name="larger"/>, by what share the lens draws each colour larger, which is
    /// the whole run's (<see cref="ColourMagnification.OfRun"/>) and so holds for a frame that did not read, too.
    /// </summary>
    public static ChannelShifts From(ChannelOffsetsResult measured, Vector3 larger = default)
    {
        if (larger == Vector3.Zero)
        {
            return measured.IsMeasured ? new ChannelShifts(Read(measured.Red), Read(measured.Green), Read(measured.Blue)) : None;
        }
        // Read at the middle of its stars, and wanted at the frame's.
        var on = measured.IsMeasured ? measured.Middle - measured.StarsAt : Vector2.Zero;
        return new ChannelShifts(Read(measured.Red) + (larger.X * on), Read(measured.Green) + (larger.Y * on), Read(measured.Blue) + (larger.Z * on), larger, measured.Middle);

        static Vector2 Read(ChannelOffset offset) => offset.IsMeasured ? new Vector2((float)offset.Dx, (float)offset.Dy) : Vector2.Zero;
    }

    /// <summary>
    /// The transform that places <paramref name="channel"/> of a source frame on the reference colour:
    /// <paramref name="transform"/> with the channel's own source-space translation applied first, and made smaller about the frame's middle where
    /// the lens draws it larger. Unchanged when the channel does not move, so an unmeasured frame is warped by exactly the transform it always was.
    /// </summary>
    public Matrix3x2 Compose(int channel, Matrix3x2 transform)
    {
        var (shift, larger) = (this[channel], Larger[channel]);
        if (larger != 0f)
        {
            return Matrix3x2.CreateTranslation(-shift) * Matrix3x2.CreateScale(1f / (1f + larger), About) * transform;
        }
        return shift == Vector2.Zero ? transform : Matrix3x2.CreateTranslation(-shift) * transform;
    }

    /// <summary>
    /// Where a drop of <paramref name="channel"/> lands on the canvas, beside the place p where <paramref name="transform"/> alone puts it: at
    /// p + Delta - Less p. That is <see cref="Compose"/>'s place, put so that a colour that is no larger only has the one Delta, its shift taken out in
    /// source pixels and carried through the transform's linear part.
    /// </summary>
    public (Vector2 Delta, float Less) OnCanvas(int channel, Matrix3x2 transform)
    {
        var (shift, larger) = (Vector2.TransformNormal(-this[channel], transform), Larger[channel]);
        if (larger == 0f)
        {
            return (shift, 0f);
        }
        var less = larger / (1f + larger);
        return (((1f - less) * shift) + (less * Vector2.Transform(About, transform)), less);
    }
}
