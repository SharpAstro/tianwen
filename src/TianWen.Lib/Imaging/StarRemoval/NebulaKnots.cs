using System;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// Tells a knot of a nebula from a star that the catalogue lacks, where the catalogue does not go deep enough to say so itself
/// (<see cref="CatalogueFinding.IsSurelyNoStar"/>, #2933). By their own form both are stars. Two things tell them apart: how bright the nebula is that a source
/// lies on, and whether it stands over its surroundings on every side (<see cref="SourceSides.OverTheHighest"/>).
/// </summary>
/// <remarks>
/// Measured on the Tarantula and the Lagoon against Gaia DR3, which goes two magnitudes deeper than the star database and has every catalogued star of the two.
/// Of the sources that the database has no light for, and could not have, 97 in 100 are stars on plain sky, three in five where the nebula has 15 to 25 times
/// the plain sky's noise, and one in four over that. The limit here is where a source is as likely the one as the other. Fitted to one of the two photos it puts
/// a star over a knot in 85 and 91 of 100 pairs on the other. Colour, texture, width, and how high a source is told no more than these two.
/// </remarks>
internal static class NebulaKnots
{
    /// <summary>The nebula, in noises of the plain sky, from which on a source is asked at all, and how fast what it has to show then rises: from 43 noises on it
    /// is more than a star has.</summary>
    internal const double FromGround = 16.0, SidePerE = 1.0;

    /// <summary>How far each way from a source the darkest sky is looked for that its nebula is measured from. Against the photo's darkest, moonlight made a bright
    /// nebula of nearly all of a photo of the Helix: on nine of the 201 stored photos the darkest sky of most places is over 15 noises by its gradient alone.</summary>
    internal const int ReachPx = 130;

    /// <summary>Whether a source that the catalogue has no star for is a knot of the nebula it lies on.</summary>
    /// <param name="ground">How bright that nebula is over the darkest sky within <see cref="ReachPx"/>, in noises of the plain sky.</param>
    /// <param name="overTheHighest"><see cref="SourceSides.OverTheHighest"/>; a source that it cannot be said of is no knot.</param>
    internal static bool IsKnot(double ground, double overTheHighest) => ground >= FromGround && overTheHighest < SidePerE * Math.Log(ground / FromGround);
}
