using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Astrometry.PlateSolve;

public interface IPlateSolver : IAsyncSupportedCheck
{
    internal const float DefaultRange = 0.03f;

    string Name { get; }

    /// <summary>
    /// A number from (0..1), where closer to one mans higher priority.
    /// </summary>
    float Priority { get; }

    /// <summary>
    /// Solves FITS file <paramref name="fitsFile"/>, given the image resolution and a possible reference location
    /// <paramref name="searchOrigin"/> with a search radius <paramref name="searchRadius"/>.
    /// </summary>
    /// <param name="fitsFile">An absolute path to a FITS file without a lock. Path should be in system native format.</param>
    /// <param name="imageDim">Image dimensions, used if FITS file does not provide enough information</param>
    /// <param name="range"></param>
    /// <param name="searchOrigin">Where to look first, if known: without one the whole sky is looked through.</param>
    /// <param name="searchRadius">How far from <paramref name="searchOrigin"/> the frame may lie at most, in degrees; null where it is only a hint, and the frame may lie anywhere.</param>
    /// <param name="cancellationToken">cancellation token</param>
    /// <returns></returns>
    /// <exception cref="ArgumentOutOfRangeException">Will be thrown if any of the parameters are out of range.</exception>
    /// <exception cref="PlateSolverException">Will be thrown is solving failed to an abnormal error.</exception>
    /// <exception cref="TaskCanceledException">If cancellation was requested via <paramref name="cancellationToken"/> and no solution was found.</exception>
    Task<PlateSolveResult> SolveFileAsync(
        string fitsFile,
        ImageDim? imageDim = default,
        float range = DefaultRange,
        WCS? searchOrigin = default,
        double? searchRadius = default,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Solves an in-memory <paramref name="image"/> by using the provided <paramref name="imageDim"/>
    /// (or deriving it from metadata) and optionally using <paramref name="searchOrigin"/> as a hint.
    /// </summary>
    /// <param name="image">The image to plate solve.</param>
    /// <param name="imageDim">Image dimensions; if <c>null</c>, derived from image metadata.</param>
    /// <param name="range">Search tolerance.</param>
    /// <param name="searchOrigin">Where to look first, if known: without one the whole sky is looked through.</param>
    /// <param name="searchRadius">How far from <paramref name="searchOrigin"/> the frame may lie at most, in degrees; null where it is only a hint, and the frame may lie anywhere.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Plate solve result containing WCS if solved.</returns>
    async Task<PlateSolveResult> SolveImageAsync(
        Image image,
        ImageDim? imageDim = default,
        float range = DefaultRange,
        WCS? searchOrigin = default,
        double? searchRadius = default,
        CancellationToken cancellationToken = default
    )
    {
        var fitsFile = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".fits");
        try
        {
            image.WriteToFitsFile(fitsFile);
            // searchOrigin doubles as a scale source when the headers have none. This matters for every
            // solver, not just ours: an external one is handed the field of view derived from this dim,
            // so a frame with a solved CD matrix and no FOCALLEN would otherwise send ASTAP off to
            // search blind for a field size it was already told.
            return await SolveFileAsync(fitsFile, imageDim ?? image.GetImageDim(searchOrigin), range, searchOrigin, searchRadius, cancellationToken);
        }
        finally
        {
            if (File.Exists(fitsFile))
            {
                File.Delete(fitsFile);
            }
        }
    }
}
