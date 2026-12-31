namespace TianWen.Lib.Imaging.ColorCalibration;

/// <summary>
/// What a colour calibration measured, in a form a UI can show without knowing which algorithm ran.
///
/// <para>The multipliers alone are not reportable. A white balance is only meaningful next to the
/// method that produced it and the reference it was measured against: a photometric fit over 104
/// stars against the average-spiral-galaxy SED and a sky-background grey-world guess are both
/// "R = 0.46", and they carry completely different authority. The same triple against a different
/// white reference is a different answer (Sa / Sb / Sc span 4 % in R and 6 % in B), so a number
/// shown on its own invites exactly the comparison it cannot support.</para>
///
/// <para>Descriptive, but for <see cref="White"/>. The multipliers that
/// render live on the document as the calibration triple; this is the provenance beside them.</para>
/// </summary>
/// <param name="Method">Short algorithm name, e.g. <c>SPCC</c> or <c>Sky background</c>.</param>
/// <param name="R">Red multiplier.</param>
/// <param name="G">Green multiplier. Always 1 by construction -- green is the reference channel.</param>
/// <param name="B">Blue multiplier.</param>
/// <param name="StarCount">
/// Stars that survived to the fit, or 0 for a method that uses no stars. This is the survivor count,
/// not the match count: it is the number the fit actually stood on.
/// </param>
/// <param name="WhiteReference">
/// The spectrum declared white, or <c>null</c> for a method that has no such notion (a grey-world /
/// sky-background estimate declares the SKY white, which is a different kind of claim).
/// </param>
public readonly record struct ColorCalibrationSummary(
    string Method,
    float R,
    float G,
    float B,
    int StarCount,
    string? WhiteReference)
{
    /// <summary>
    /// The white the triple holds, as a person chooses it, or null for a method that has no such notion. The one part of this that is read
    /// back: another white is other multipliers for the same stars (<see cref="Tycho2ColorCalibration.WithWhite"/>).
    /// </summary>
    public ColourWhite? White { get; init; }

    /// <summary>
    /// One line, sized for a tooltip: method, the full triple, and what backs it.
    /// <para>
    /// All three multipliers, not the R/B pair the old status line showed. G is always 1, but
    /// leaving it out means the reader has to know that to read the other two as ratios -- and the
    /// triple is what a PixInsight user has in front of them to compare against.
    /// </para>
    /// </summary>
    public string Describe()
    {
        var backing = (StarCount, WhiteReference) switch
        {
            ( > 0, { Length: > 0 } wr) => $" -- {StarCount} stars, {wr}",
            ( > 0, _) => $" -- {StarCount} stars",
            (_, { Length: > 0 } wr) => $" -- {wr}",
            _ => "",
        };

        return $"{Method} R={R:F3} G={G:F3} B={B:F3}{backing}";
    }

    /// <summary>
    /// The provenance alone, as short lines: the method with what it stood on, then the white reference
    /// when the method declares one. For a panel that already shows the multipliers on its own controls,
    /// where <see cref="Describe"/> would repeat them and run past the panel's edge.
    /// </summary>
    public System.Collections.Immutable.ImmutableArray<string> ProvenanceLines()
    {
        var method = StarCount > 0 ? $"{Method}, {StarCount} stars" : Method;
        return WhiteReference is { Length: > 0 } white ? [method, $"White: {white}"] : [method];
    }
}
