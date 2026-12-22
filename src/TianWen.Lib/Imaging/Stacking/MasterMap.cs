namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// A map a stacked master keeps beside it and a later step reads (<see cref="IntegrationFitsWriter.TryReadMap"/>), each on the
/// master's own grid.
/// </summary>
public enum MasterMap
{
    /// <summary>How many frames cover each pixel, or a drizzle's weight there: a denoise holds a thinly covered border to its own noise.</summary>
    Coverage,

    /// <summary>In how many frames each pixel was saturated: a white balance leaves out the stars it marks.</summary>
    Saturation,

    /// <summary>The noise the stack measured at each pixel, in the master's units: TianWen's own star remover reads it.</summary>
    StandardError,
}
