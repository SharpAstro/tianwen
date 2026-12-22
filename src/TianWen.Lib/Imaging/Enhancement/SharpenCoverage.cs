using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Enhancement;

/// <summary>
/// The master's coverage plane for an enhance's input (#2652, <see cref="SharpenRequest.Coverage"/>), one rule for every host
/// that enhances a file: the sidecar beside the master (<see cref="IntegrationFitsWriter.TryReadCoverageMap"/>), only where it lies on
/// the master's own grid, then cropped as the input was cropped from it.
/// </summary>
public static class SharpenCoverage
{
    /// <summary>
    /// The coverage plane for an input made from the master at <paramref name="masterPath"/>, cut by <paramref name="crop"/> where the
    /// input is that rectangle of the master; null where the master has no sidecar, the plane is on another grid than the master (an
    /// autocropped copy written without its own sidecar), or the rectangle does not lie inside it. The caller owns, and releases, what it is
    /// handed.
    /// </summary>
    /// <param name="masterPath">The file; null or empty for an image that came from none.</param>
    /// <param name="width">The width of the MASTER, not of the crop: a rectangle fits inside a larger plane of other pixels too, and what is
    /// cut out of that has the crop's size and passes for the crop's own.</param>
    /// <param name="height">The height of the master.</param>
    /// <param name="crop">The rectangle of the master the input is; null for the whole of it.</param>
    public static Image? For(string? masterPath, int width, int height, PixelRect? crop = null)
    {
        if (string.IsNullOrEmpty(masterPath) || !IntegrationFitsWriter.TryReadCoverageMap(masterPath, out var plane))
        {
            return null;
        }
        if (plane.Width != width || plane.Height != height
            || crop is { } asked && (asked.IsEmpty || asked.X < 0 || asked.Y < 0 || asked.Right > width || asked.Bottom > height))
        {
            plane.Release();
            return null;
        }
        if (crop is not { } rect)
        {
            return plane;
        }
        var cut = plane.Crop(rect);
        plane.Release();
        return cut;
    }
}
