using TianWen.Lib.Imaging;
using System;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Astrometry.PlateSolve;

internal class AstapPlateSolver(ITimeProvider timeProvider) : ExternalProcessPlateSolverBase(timeProvider)
{
    public override string Name => "ASTAP Plate Solver";

    protected override PlatformID CommandPlatform => Environment.OSVersion.Platform;

    protected override string? CommandFolder => CommandPlatform == PlatformID.Win32NT
        ? Path.Combine(Environment.ExpandEnvironmentVariables("%ProgramW6432%"), "astap")
        : null;

    protected override string CommandFile => CommandPlatform == PlatformID.Win32NT ? "astap_cli.exe" : "astap";

    /// <inheritdoc/>
    public override float Priority => 0.95f;

    protected override ImmutableArray<string> FormatImageDimenstions(ImageDim? imageDim, float range)
    {
        const float ScaleFactor = 0.007f / IPlateSolver.DefaultRange;

        ImmutableArray<string> tolerance = ["-t", Number(range * ScaleFactor, "0.000")];
        return imageDim is { } dim ? ["-fov", Number(dim.FieldOfView.height, "0.000"), .. tolerance] : tolerance;
    }

    protected override ImmutableArray<string> FormatSearchPosition(WCS? searchOrigin, double? searchRadius)
    {
        if (!searchOrigin.HasValue)
        {
            return [];
        }
        (var ra, var dec) = searchOrigin.Value;

        ImmutableArray<string> position = ["-ra", Number(Math.Clamp(ra, 0, 24), "0.0000"), "-spd", Number(Math.Clamp(dec + 90.0, 0.0, 180.0), "0.0000")];
        return searchRadius is double radius ? [.. position, "-r", Number(radius)] : position;
    }

    protected override ImmutableArray<string> FormatSolveProcessArgs(string normalisedFilePath, ImmutableArray<string> pixelScale, ImmutableArray<string> searchPosition)
        => ["-f", normalisedFilePath, .. pixelScale, .. searchPosition, "-wcs"];

    // As ASTAP reads a number, whatever this computer writes one as.
    private static string Number(double value, string? format = null) => value.ToString(format, CultureInfo.InvariantCulture);
}
