using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What <c>tianwen stack</c> prints of its passes over the frames (<see cref="StackStageLines"/>).</summary>
public class StackStageLinesTests
{
    /// <summary>
    /// The ticks of a pass over four lights, and then one for each light that is looked at again, with the count still full: a stack of 243 said the end of the registering 243 times.
    /// </summary>
    private static IEnumerable<StackingProgress> Registering(string group)
    {
        for (var done = 0; done <= 4; done++)
        {
            yield return new StackingProgress(StackingPhase.Registering, group, done, 4);
        }
        for (var light = 0; light < 4; light++)
        {
            yield return new StackingProgress(StackingPhase.Registering, group, 4, 4) { Item = $"light_{light}.fits: its sky is clear" };
        }
    }

    [Fact]
    public void APassIsSaidWhereItStartsAndOnceWhereItEnds()
    {
        var lines = new StackStageLines(verbose: false);

        var said = Registering("M31").Concat(Registering("M33")).Select(lines.LineFor).OfType<string>().ToArray();

        said.ShouldBe(["[stack] M31: registering lights, 0 of 4", "[stack] M31: registering lights, 4 of 4", "[stack] M33: registering lights, 0 of 4", "[stack] M33: registering lights, 4 of 4"]);
    }

    [Fact]
    public void WhereEverythingIsAskedForEachFrameIsSaidOnce()
    {
        var lines = new StackStageLines(verbose: true);

        Registering("M31").Select(lines.LineFor).OfType<string>().ShouldBe(
            Enumerable.Range(0, 5).Select(static done => $"[stack] M31: registering lights, {done} of 4"));
    }

    /// <summary>Each master begins and ends with a tick that has no count, which says nothing that the first did not.</summary>
    [Fact]
    public void ThatTheMastersAreBuiltIsSaidOnce()
    {
        var lines = new StackStageLines(verbose: false);
        StackingProgress[] ticks =
        [
            new(StackingPhase.BuildingMasters, "", 0, 0), new(StackingPhase.BuildingMasters, "dark", 0, 0), new(StackingPhase.BuildingMasters, "dark", 6, 6),
            new(StackingPhase.BuildingMasters, "flat", 0, 0), new(StackingPhase.BuildingMasters, "flat", 6, 6), new(StackingPhase.BuildingMasters, "", 0, 0),
        ];

        ticks.Select(lines.LineFor).OfType<string>().ShouldBe(
            ["[stack] Building the calibration masters...", "[stack] dark: building the calibration masters, frame 6 of 6", "[stack] flat: building the calibration masters, frame 6 of 6"]);
    }

    [Theory]
    [InlineData(StackingPhase.Scanning)]
    [InlineData(StackingPhase.Integrating)]
    [InlineData(StackingPhase.PostProcessing)]
    public void WhatIsNoPassOverTheFramesHasLinesOfItsOwn(StackingPhase phase)
        => new StackStageLines(verbose: true).LineFor(new StackingProgress(phase, "M31", 4, 4)).ShouldBeNull();
}
