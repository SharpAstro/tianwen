using Shouldly;
using System;
using System.Globalization;
using System.Text;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What an external plate solver is started with: a word for each argument, so a file may have any name and stays the one
/// word it is, whether Windows starts the tool, Cygwin's shell does or WSL.
/// </summary>
public class ExternalSolverArgumentsTests
{
    // What a file may be called, with everything in it that a shell or a parser of a line gives a meaning.
    private const string AnyName = "/data/M 31 $(id) `id`; & | > 'x' \"y\" \\ $HOME.fits";

    [Theory]
    [InlineData(null, "solve-field", new string[0])]
    [InlineData(PlatformID.Win32NT, "solve-field", new string[0])]
    [InlineData(PlatformID.Unix, "wsl", new[] { "--exec", "solve-field" })]
    public void AFilesNameIsOneWordOfItsOwnOnEveryWayToTheTool(PlatformID? fromWindows, string program, string[] before)
    {
        var start = new AstrometryNetPlateSolverUnix(SystemTimeProvider.Instance).StartInfoOf("solve-field", [AnyName, "--no-plots"], fromWindows);

        start.FileName.ShouldBe(program);
        start.Arguments.ShouldBeEmpty();
        start.ArgumentList.ShouldBe([.. before, AnyName, "--no-plots"]);
        start.UseShellExecute.ShouldBeFalse();
        // WSL's print UTF-8; one of the system's own prints as the system does.
        start.StandardOutputEncoding.ShouldBe(fromWindows is PlatformID.Unix ? Encoding.UTF8 : null);
    }

    /// <summary>
    /// A program of Cygwin's takes its words out of the line by rules of its own, so each stands in double quotes there.
    /// (<c>ExternalPlateSolverProcessTests</c> asks a real one.)
    /// </summary>
    [Theory]
    [InlineData(ExternalProcessPlateSolverBase.CygwinPlatformId, "bash", """ "-l" "-c" "exec \"$0\" \"$@\"" "solve-field" "O'Brien" "M31_{1,2}.fits" "a \"b\"\\" "" """)]
    [InlineData(ExternalProcessPlateSolverBase.CygwinProgramPlatformId, "solve-field", """ "O'Brien" "M31_{1,2}.fits" "a \"b\"\\" "" """)]
    public void AProgramOfCygwinsHasEveryWordInQuotes(PlatformID fromWindows, string program, string line)
    {
        var start = new AstrometryNetPlateSolverUnix(SystemTimeProvider.Instance).StartInfoOf("solve-field", ["O'Brien", "M31_{1,2}.fits", "a \"b\"\\", ""], fromWindows);

        start.FileName.ShouldBe(program);
        start.ArgumentList.ShouldBeEmpty();
        start.Arguments.ShouldBe(line.Trim());
        start.UseShellExecute.ShouldBeFalse();
        start.StandardOutputEncoding.ShouldBe(Encoding.UTF8);
        // Without it an old Cygwin takes the quotes round a word with a letter outside ASCII for a part of the word. CI has none that old.
        start.Environment["LC_ALL"].ShouldBe("en_US.UTF-8");
    }

    [Fact]
    public void AstapIsToldTheFileTheFieldAndWhereToLook()
    {
        var solver = new AstapPlateSolver(SystemTimeProvider.Instance);
        var dim = new ImageDim(1.5, 4800, 2400);

        InGerman(() => solver.SolveArguments(AnyName, dim, IPlateSolver.DefaultRange, new WCS(5.5, -12.25), 2.5))
            .ShouldBe(["-f", AnyName, "-fov", "1.000", "-t", "0.007", "-ra", "5.5000", "-spd", "77.7500", "-r", "2.5", "-wcs"]);
        InGerman(() => solver.SolveArguments(AnyName, null, IPlateSolver.DefaultRange, null, null)).ShouldBe(["-f", AnyName, "-t", "0.007", "-wcs"]);
    }

    [Fact]
    public void SolveFieldIsToldTheFileTheScaleAndWhereToLook()
    {
        var solver = new AstrometryNetPlateSolverUnix(SystemTimeProvider.Instance);
        string[] kept = ["-N", "none", "-U", "none", "-S", "none", "-B", "none", "-M", "none", "-R", "none", "--crpix-center", "--axy", "none", "--temp-axy"];

        InGerman(() => solver.SolveArguments(AnyName, new ImageDim(1.5, 4800, 2400), 0.25f, new WCS(5.5, -12.25), 2.5))
            .ShouldBe([AnyName, "--no-plots", "--overwrite", "-u", "app", "-L", "1.25", "-H", "1.75", "--ra", "82.5", "--dec", "-12.25", "--radius", "2.5", .. kept]);
        InGerman(() => solver.SolveArguments(AnyName, null, 0.25f, null, null)).ShouldBe([AnyName, "--no-plots", "--overwrite", .. kept]);
    }

    // On a computer that writes a decimal comma: the tools read a point.
    private static System.Collections.Immutable.ImmutableArray<string> InGerman(Func<System.Collections.Immutable.ImmutableArray<string>> words)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            return words();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
