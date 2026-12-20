using System.Collections.Generic;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

public partial class PilotJobProgressTests
{
    // Copies of the patterns of ReportedProgress (src/Pilot.Node/Flights/JobProgressReaders.cs in SharpAstro/pilot, #262).
    private const string Num = @"[0-9]+(?:\.[0-9]+)?";

    [GeneratedRegex(@"^\s*pilot: progress (?<d>" + Num + @")(?:/(?<t>" + Num + @"))?(?: (?<u>[A-Za-z_][\w.-]*))?(?:: (?<s>\S.*?))?\s*$")]
    private static partial Regex Count();

    [GeneratedRegex(@"^\s*pilot: state (?<s>\S.*?)\s*$")]
    private static partial Regex StateOnly();

    private static bool Reads(string line) => Count().IsMatch(line) || StateOnly().IsMatch(line);

    [Fact]
    public void AFramesPhaseWordsAsProgress()
    {
        var line = PilotJobProgress.Words(new StepProgress("registering lights", "M31", 42, 135));
        line.ShouldBe("pilot: progress 42/135 frames: M31: registering lights");
        Reads(line).ShouldBeTrue();
    }

    [Fact]
    public void AStripsPhaseUsesThePluralUnit()
    {
        var line = PilotJobProgress.Words(new StepProgress("integrating", "M31", 7, 24, "strip"));
        line.ShouldBe("pilot: progress 7/24 strips: M31: integrating");
        Reads(line).ShouldBeTrue();
    }

    [Fact]
    public void APhaseWithoutACountIsAState()
    {
        var line = PilotJobProgress.Words(new StepProgress("writing the master", "M31", 0, 0));
        line.ShouldBe("pilot: state M31: writing the master");
        Reads(line).ShouldBeTrue();
    }

    [Fact]
    public void AnEmptyGroupLeavesTheGroupPartOff()
    {
        PilotJobProgress.Words(new StepProgress("scanning the folder", string.Empty, 0, 0)).ShouldBe("pilot: state scanning the folder");
        PilotJobProgress.Words(new StepProgress("registering lights", string.Empty, 1, 2)).ShouldBe("pilot: progress 1/2 frames: registering lights");
    }

    [Fact]
    public void AGroupWithAColonAndSpacesStaysOneLine()
    {
        var line = PilotJobProgress.Words(new StepProgress("registering lights", "10P: Tempel\n 2 (60 s)", 1, 3));
        line.ShouldNotContain("\n");
        Reads(line).ShouldBeTrue();
        line.ShouldBe("pilot: progress 1/3 frames: 10P: Tempel 2 (60 s): registering lights");
    }

    [Fact]
    public void FourHundredTicksGiveAtMostAHundredAndOneLines()
    {
        var job = new PilotJobProgress();
        var lines = new List<string>();
        for (var i = 1; i <= 400; i++)
        {
            if (job.LineFor(new StepProgress("registering lights", "M31", i, 400)) is { } line)
            {
                lines.Add(line);
            }
        }

        lines.Count.ShouldBeLessThanOrEqualTo(101);
        lines.Count.ShouldBeGreaterThan(1);
        lines[^1].ShouldBe("pilot: progress 400/400 frames: M31: registering lights");
        lines.ShouldAllBe(l => Reads(l));
    }

    [Fact]
    public void APhaseOrGroupChangeGivesALineAtOnce()
    {
        var job = new PilotJobProgress();
        job.LineFor(new StepProgress("registering lights", "M31", 10, 100)).ShouldNotBeNull();
        job.LineFor(new StepProgress("registering lights", "M31", 10, 100)).ShouldBeNull();
        job.LineFor(new StepProgress("integrating", "M31", 10, 100)).ShouldNotBeNull();
        job.LineFor(new StepProgress("integrating", "M33", 10, 100)).ShouldNotBeNull();
    }
}
