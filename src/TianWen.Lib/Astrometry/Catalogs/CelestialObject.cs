using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace TianWen.Lib.Astrometry.Catalogs;

/// <summary>
/// Represents a single or collective object (e.g. a star cluster or a star within a cluster).
/// Coordinates are in J2000.
/// </summary>
/// <param name="Index">Encoded object index</param>
/// <param name="ObjectType">Object type (Star, HII region, ...)</param>
/// <param name="RA">RA in degrees, 0..24</param>
/// <param name="Dec">Dec in degrees, -90..90 (+ is north)</param>
/// <param name="Constellation">Main constellation this object resides in.</param>
/// <param name="V_Mag">Visual magnitude or V-mag (in UVB), NaN if not defined</param>
/// <param name="SurfaceBrightness">Surface brightness for galaxies in mag/arcsec^2, NaN if not defined</param>
/// <param name="CommonNames">A set of common names referring to this object</param>
[DebuggerDisplay($"{{{nameof(DebuggerDisplay)}(),nq}}")]
public readonly record struct CelestialObject(
    CatalogIndex Index,
    ObjectType ObjectType,
    double RA,
    double Dec,
    Constellation Constellation,
    Half V_Mag,
    Half SurfaceBrightness,
    Half BMinusV,
    IReadOnlySet<string> CommonNames
)
{
    /// <summary>
    /// Returns the preferred display name: the one people call the object by where that was decided
    /// (<see cref="NamesWithUsual"/>). Else it prefers IAU proper names over Bayer
    /// designations over Flamsteed numbers (so "Rigel" beats "bet Ori A" beats
    /// "19 Ori"); among names of equal priority the longer one wins so DSOs
    /// still get their descriptive form (e.g. "Eta Carinae Nebula" over "Keyhole").
    /// Falls back to the canonical catalog designation when there are no common names.
    /// </summary>
    public readonly string DisplayName => CommonNames switch
    {
        NamesWithUsual names => names.Usual,
        { Count: > 0 } names => names
            .OrderBy(NamePriority)
            .ThenByDescending(n => n.Length)
            .ThenBy(n => n)
            .First(),
        _ => Index.ToCanonical(),
    };

    /// <summary>
    /// Whether <see cref="DisplayName"/> is a name and not another number: "Vega", "Heart Nebula", "47 Tucanae" are, while SIMBAD lists
    /// "49 Leo", "LDN 1448-mm" and "Cr 121" among an object's names too.
    /// </summary>
    public readonly bool HasProperName => CommonNames is NamesWithUsual
        || (CommonNames.Count > 0 && DisplayName is var name && NamePriority(name) == 1 && !name.Any(char.IsAsciiDigit));

    /// <summary>
    /// Priority for a common name (lower = preferred). IAU proper names (capital
    /// leading letter) outrank Bayer greek-abbreviation designations, which outrank
    /// Flamsteed numbers, which outrank everything else.
    /// </summary>
    public static int NamePriority(string name)
    {
        if (name.Length == 0) return 100;
        if (char.IsAsciiDigit(name[0])) return 3;                         // Flamsteed
        if (char.IsAsciiLetterLower(name[0]) && name.Contains(' ')) return 2; // Bayer
        if (char.IsAsciiLetterUpper(name[0])) return 1;                   // IAU proper name
        return 50;
    }

    private readonly string DebuggerDisplay()
        => $"{Index.ToCanonical()} [{string.Join(",", CommonNames.OrderByDescending(p => p.Length))}] {Constellation.ToIAUAbbreviation()} {ObjectType.ToAbbreviation()} " +
           $"{CoordinateUtils.HoursToHMS(RA)}/{CoordinateUtils.DegreesToDMS(Dec)} v_mag={(Half.IsNaN(V_Mag) ? "n/a" : V_Mag.ToString("0.00"))}";
}