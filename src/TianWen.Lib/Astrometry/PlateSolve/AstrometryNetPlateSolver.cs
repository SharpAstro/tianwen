using TianWen.Lib.Imaging;
using System;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Astrometry.PlateSolve;

internal abstract class AstrometryNetPlateSolver : ExternalProcessPlateSolverBase
{
    private readonly string? _commandFolder;
    private readonly PlatformID _commandPlatform;

    public AstrometryNetPlateSolver(bool supportCygwin, ITimeProvider timeProvider) : base(timeProvider)
    {
        var maybeLocalAstrometryInstall = supportCygwin && Environment.OSVersion.Platform == PlatformID.Win32NT
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Astrometry", "bin")
            : null;
        if (!string.IsNullOrEmpty(maybeLocalAstrometryInstall) && Directory.Exists(maybeLocalAstrometryInstall))
        {
            _commandFolder = maybeLocalAstrometryInstall;
            _commandPlatform = CygwinPlatformId;
        }
        else
        {
            // try use WSL / Unix native version instead
            _commandFolder = null;
            _commandPlatform = PlatformID.Unix;
        }
    }

    public override string Name => "Astromentry.NET plate solver";

    protected override PlatformID CommandPlatform => _commandPlatform;

    protected override string? CommandFolder => _commandFolder;

    protected override string CommandFile => "solve-field";

    protected override ImmutableArray<string> FormatSearchPosition(WCS? searchOrigin, double? searchRadius)
        => searchOrigin is (double ra, double dec) && searchRadius is double radius
            ? ["--ra", Number(ra * 15.0, "0.######"), "--dec", Number(dec, "0.######"), "--radius", Number(radius, "0.##")]
            : [];

    protected override ImmutableArray<string> FormatSolveProcessArgs(string normalisedFilePath, ImmutableArray<string> pixelScale, ImmutableArray<string> searchPosition)
        =>
        [
            normalisedFilePath, "--no-plots", "--overwrite", .. pixelScale, .. searchPosition,
            "-N", "none", "-U", "none", "-S", "none", "-B", "none", "-M", "none", "-R", "none", "--crpix-center",
            .. CommandPlatform == PlatformID.Unix ? ImmutableArray.Create("--axy", "none", "--temp-axy") : ["--no-fits2fits"],
        ];

    protected override ImmutableArray<string> FormatImageDimenstions(ImageDim? imageDim, float range)
    {
        if (imageDim is ImageDim dim)
        {
            var low = dim.PixelScale - range;
            var high = dim.PixelScale + range;
            return ["-u", "app", "-L", Number(low, "0.##"), "-H", Number(high, "0.##")];
        }
        return [];
    }

    // As solve-field reads a number, whatever this computer writes one as.
    private static string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);
}
