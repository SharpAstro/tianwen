using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Enhancement;

/// <summary>
/// The master's coverage plane for an enhance's input (#2652, <see cref="SharpenRequest.Coverage"/>), one rule for every host
/// that enhances a file: the sidecar beside the master (<see cref="IntegrationFitsWriter.TryReadCoverageMap"/>), cropped as the
/// input was cropped from it, and only where it then lies on the input's grid.
/// </summary>
public static class SharpenCoverage
{
    /// <summary>
    /// The coverage plane for an input of <paramref name="width"/> by <paramref name="height"/> made from the master at
    /// <paramref name="masterPath"/>, cut by <paramref name="crop"/> where the input is that rectangle of the master; null
    /// where the master has no sidecar, the rectangle does not lie inside it, or the plane is on another grid (an autocropped
    /// copy written without its own sidecar). The caller owns, and releases, what it is handed.
    /// </summary>
    public static Image? For(string? masterPath, int width, int height, PixelRect? crop = null)
    {
        if (string.IsNullOrEmpty(masterPath) || !IntegrationFitsWriter.TryReadCoverageMap(masterPath, out var plane))
        {
            return null;
        }
        var placed = plane;
        if (crop is { } rect)
        {
            if (rect.IsEmpty || rect.X < 0 || rect.Y < 0 || rect.Right > plane.Width || rect.Bottom > plane.Height)
            {
                plane.Release();
                return null;
            }
            placed = plane.Crop(rect);
            plane.Release();
        }
        if (placed.Width == width && placed.Height == height)
        {
            return placed;
        }
        placed.Release();
        return null;
    }
}
