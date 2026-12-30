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
    /// their picture 89 in a hundred are placed by the first try and all of them by the third, at 20 % 55 and 97. Not from the start, since the fainter stars are the ones that
    /// differ from frame to frame: <see cref="DefaultQuadStars"/> has the night on which 500 of them placed nothing. Only a frame that was left out until then gets here.
    /// </remarks>
    internal static readonly ImmutableArray<int> MoreQuadStars = [300, 1000];

    /// <summary>The least share of its picture that a frame placed by a further try must have in common with the reference to be stacked with it.</summary>
    internal const float LeastInCommon = 1f / 3f;

    // Two stars are the same one where they lie this near to each other once the frame is placed: the finest fit leaves some tenths of a pixel.
    private const float MetWithinPx = 2f;

    // Of the stars that lie on both frames most meet where the frame is placed rightly: 64 in a hundred or more of each of 7,565 such made-up pairs, 57 to 98 of a real night's subs. Placed
    // wrongly, under 8 met in 30 of 31, and 2 in a hundred in the other. The limit lies low, since a warm sensor or a lens that bends the corners leaves fewer to meet.
    private const float LeastShareMet = 0.2f;
    private const int LeastStarsMet = 8;

    // One camera took both frames.
    private const float ScaleOffAtMost = 0.01f;

    // A match that is right at one end of the frame only meets more stars with each round of the fit.
    private const int MostRounds = 10;

    /// <summary>Whether a frame keeps about its size there. A match can come out as one that draws the whole frame together on a single star.</summary>
    internal static bool KeepsItsSize(Matrix3x2 place) => ScaleOf(place) is > 0.2f and < 5f;

    /// <summary>
    /// Whether a match of the first try is right as it is: enough stars meet once it is fitted, and to fit it again brings in no more to speak of. Of 8,358 made-up pairs that the first
    /// try placed 60 came out 12 to 210 px off, by the loosest tolerance of the shapes: by a handful of stars that no other star agreed with, or by those at one end of the frame.
    /// </summary>
    internal static bool IsBorneOut(SortedStarList light, SortedStarList reference, Matrix3x2 match, int width, int height)
    {
        var fit = RegistrationRefiner.RefineRigid(light, reference, match);
        var met = RegistrationRefiner.CountMet(light, reference, fit.Refined, MetWithinPx);
        var again = RegistrationRefiner.CountMet(light, reference, RegistrationRefiner.RefineRigid(light, reference, fit.Refined).Refined, MetWithinPx);
        // As long as a round brings in many more stars, what it started from was right at one end of the frame only.
        return 4 * met <= 5 * fit.MatchedCount && 4 * again <= 5 * met && EnoughMeet(light, reference, fit.Refined, met, new(width, height), new(width, height));
    }

    /// <summary>
    /// The place that a match of a further try leads to, or one of the first that is not borne out: fitted until no more stars meet, and null where they do not bear that out either. With more
    /// stars the shapes are more alike, so what was found is held against every star of the frame: the scale must be the camera's, and enough of them must meet one of the reference's.
    /// </summary>
    /// <param name="light">The frame's stars.</param>
    /// <param name="reference">The reference's.</param>
    /// <param name="match">The match, from the frame to the reference.</param>
    /// <param name="width">The width of both.</param>
    /// <param name="height">Their height.</param>
    internal static Matrix3x2? Confirm(SortedStarList light, SortedStarList reference, Matrix3x2 match, int width, int height)
    {
        var (place, met, _) = FitUntilNoMoreMeet(light, reference, match);
        return MathF.Abs(ScaleOf(place) - 1f) <= ScaleOffAtMost && EnoughMeet(light, reference, place, met, new(width, height), new(width, height)) ? place : null;
    }

    /// <summary>
    /// The same for two finished pictures, which need not be of one size or one scale (<see cref="MasterAlignment"/>): where <paramref name="match"/> leads once it is fitted to all of their stars,
    /// and how far apart those that meet are left. Null where the stars do not bear it out.
    /// </summary>
    internal static (Matrix3x2 Place, float RmsPx)? ConfirmPicture(SortedStarList picture, SortedStarList reference, Matrix3x2 match)
    {
        var (place, met, rmsPx) = FitUntilNoMoreMeet(picture, reference, match);
        if (!Matrix3x2.Invert(place, out var back))
        {
            return null;
        }
        // No scale is known that the match could be held against, and one that draws the whole picture together has every star of it meet the one it is drawn to. So they are counted the other way
        // round too.
        var metBack = RegistrationRefiner.CountMet(reference, picture, back, MetWithinPx / ScaleOf(place));
        return EnoughMeet(picture, reference, place, Math.Min(met, metBack), ReachOf(picture), ReachOf(reference)) ? (place, rmsPx) : null;
    }

    private static (Matrix3x2 Place, int Met, float RmsPx) FitUntilNoMoreMeet(SortedStarList light, SortedStarList reference, Matrix3x2 match)
    {
        var fit = RegistrationRefiner.RefineRigid(light, reference, match);
        var (place, rmsPx) = (fit.Refined, fit.RmsResidualPx);
        var met = RegistrationRefiner.CountMet(light, reference, place, MetWithinPx);
        for (var round = 1; round < MostRounds; round++)
        {
            var closer = RegistrationRefiner.RefineRigid(light, reference, place);
            var more = RegistrationRefiner.CountMet(light, reference, closer.Refined, MetWithinPx);
            if (more <= met)
            {
                break;
            }
            (place, met, rmsPx) = (closer.Refined, more, closer.RmsResidualPx);
        }
        return (place, met, rmsPx);
    }

    // Of the frame that has fewer stars where the two overlap: one of them may have been taken through haze.
    private static bool EnoughMeet(SortedStarList light, SortedStarList reference, Matrix3x2 place, int met, Vector2 lightSize, Vector2 referenceSize)
        => met >= LeastStarsMet && Matrix3x2.Invert(place, out var back)
            && met >= LeastShareMet * Math.Min(CountOn(light, place, referenceSize), CountOn(reference, back, lightSize));

    // How many of the stars lie on the other frame, by the way there.
    private static int CountOn(SortedStarList stars, Matrix3x2 toTheOther, Vector2 size)
    {
        var on = 0;
        foreach (var star in stars)
        {
            var at = Vector2.Transform(new Vector2(star.XCentroid, star.YCentroid), toTheOther);
            if (at.X >= 0f && at.Y >= 0f && at.X < size.X && at.Y < size.Y)
            {
                on++;
            }
        }
        return on;
    }

    // How far a picture's stars reach, for one whose size is not at hand.
    private static Vector2 ReachOf(SortedStarList stars)
    {
        var reach = Vector2.Zero;
        foreach (var star in stars)
        {
            reach = Vector2.Max(reach, new Vector2(star.XCentroid, star.YCentroid));
        }
        return reach + Vector2.One;
    }

    private static float ScaleOf(Matrix3x2 place) => MathF.Sqrt(MathF.Abs(place.GetDeterminant()));
}
