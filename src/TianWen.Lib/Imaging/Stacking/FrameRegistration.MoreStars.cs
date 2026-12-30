using System;
using System.Collections.Immutable;
using System.Numerics;

namespace TianWen.Lib.Imaging.Stacking;

public static partial class FrameRegistration
{
    /// <summary>
    /// How many of the brightest stars form the shapes of a second and a third try, for a frame that <see cref="DefaultQuadStars"/> of them did not place.
    /// </summary>
    /// <remarks>
    /// A shape is known again only where all four of its stars are among the brightest of both frames. Where two frames share a fifth of their sky, few of the hundred brightest
    /// are the same ones. Measured on 11,200 made-up pairs (a quarter of the faint stars missed by one of the two, a tenth false): of frames with 1,200 stars that share 30 % of
    /// their picture 86 in a hundred are placed by the first try and all of them by the third, at 20 % 55 and 98. Not from the start, since the fainter stars are the ones that
    /// differ from frame to frame: <see cref="DefaultQuadStars"/> has the night on which 500 of them placed nothing. Only a frame that was left out until then gets here.
    /// </remarks>
    internal static readonly ImmutableArray<int> MoreQuadStars = [300, 1000];

    /// <summary>The least share of its picture that a frame placed by a further try must have in common with the reference to be stacked with it.</summary>
    internal const float LeastInCommon = 1f / 3f;

    // Two stars are the same one where they lie this near to each other once the frame is placed: the finest fit leaves some tenths of a pixel.
    private const float MetWithinPx = 2f;

    // A right placement meets most of the stars both frames have in common; a wrong one met four at most in 11,200 pairs, and as many as chance gives in a dense field.
    private const int LeastStarsMet = 8;
    private const double TimesChance = 3.0;

    // One camera took both frames.
    private const float ScaleOffAtMost = 0.01f;

    // A match that is right at one end of the frame only meets more stars with each round of the fit.
    private const int MostRounds = 10;

    /// <summary>Whether a frame keeps about its size there. A match can come out as one that draws the whole frame together on a single star.</summary>
    internal static bool KeepsItsSize(Matrix3x2 place) => ScaleOf(place) is > 0.2f and < 5f;

    /// <summary>
    /// The place that a match of a further try leads to, fitted until no more stars meet, or null where the stars do not bear it out. With more stars the shapes are more alike, so
    /// what was found is held against every star of the frame: the scale must be the camera's, and more of them must meet one of the reference's than chance could bring about.
    /// </summary>
    /// <param name="light">The frame's stars.</param>
    /// <param name="reference">The reference's.</param>
    /// <param name="match">The match, from the frame to the reference.</param>
    /// <param name="width">The width of both.</param>
    /// <param name="height">Their height.</param>
    internal static Matrix3x2? Confirm(SortedStarList light, SortedStarList reference, Matrix3x2 match, int width, int height)
    {
        var place = RegistrationRefiner.RefineRigid(light, reference, match).Refined;
        var met = RegistrationRefiner.CountMet(light, reference, place, MetWithinPx);
        for (var round = 1; round < MostRounds; round++)
        {
            var closer = RegistrationRefiner.RefineRigid(light, reference, place).Refined;
            var more = RegistrationRefiner.CountMet(light, reference, closer, MetWithinPx);
            if (more <= met)
            {
                break;
            }
            (place, met) = (closer, more);
        }
        if (MathF.Abs(ScaleOf(place) - 1f) > ScaleOffAtMost)
        {
            return null;
        }

        var onTheReference = 0;
        foreach (var star in light)
        {
            var at = Vector2.Transform(new Vector2(star.XCentroid, star.YCentroid), place);
            if (at.X >= 0f && at.Y >= 0f && at.X < width && at.Y < height)
            {
                onTheReference++;
            }
        }
        var chanceOfOne = 1.0 - Math.Exp(-reference.Count * Math.PI * MetWithinPx * MetWithinPx / ((double)width * height));
        return met >= Math.Max(LeastStarsMet, TimesChance * chanceOfOne * onTheReference) ? place : null;
    }

    private static float ScaleOf(Matrix3x2 place) => MathF.Sqrt(MathF.Abs(place.GetDeterminant()));
}
