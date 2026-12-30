namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// What a light said of itself as it was calibrated: how much of its dark's warmth it has (<see cref="DarkWarmth"/>), and how far its two greens stand apart (<see cref="GreenBalance"/>).
/// </summary>
/// <remarks>
/// By the same masters a light says the same every time, and asking takes more than twice as long as all that is done to its pixels. So a stack, which calibrates each light three times, to measure it and in
/// each pass of a drizzle, keeps what it said the first time (<see cref="Calibrator.Apply(Image, out LightSays, LightSays?, bool)"/>).
/// </remarks>
/// <param name="By">What calibrated it.</param>
/// <param name="Warmth">What it has of the dark's warmth; null where it does not say so, or nobody asked.</param>
/// <param name="GreenStep">How far the greens of the odd rows stand over those of the even ones; 0 where they are on one level.</param>
/// <param name="GreensApart">The same without a sign, in a pixel's noise.</param>
internal sealed record LightSays(Calibrator By, DarkWarmth.Reading? Warmth, float GreenStep, float GreensApart)
{
    /// <summary>The part of the dark's warmth that it has, by the warmest photosites that say so; NaN where nothing was asked.</summary>
    public float OfTheWarm => Warmth?.OfTheWarm ?? float.NaN;

    /// <summary>Whether <paramref name="calibrator"/> has the same masters and does the same with them. What lay on the sensor is asked of the light every time.</summary>
    public bool HoldsFor(Calibrator calibrator) => calibrator == (By with { Covered = calibrator.Covered, Provenance = calibrator.Provenance });
}
