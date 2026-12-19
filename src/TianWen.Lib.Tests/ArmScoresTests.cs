using System.Linq;
using System.Text.Json;
using Shouldly;
using TianWen.Lib.Imaging.Dataset.Training;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="ArmScores"/> against the files <c>score_whole.py</c> left on DE1 (the fast_scratch root's
/// <c>r25-whole/w-r25f_s0</c>, 2026-12-17): the row split into words and numbers, and <c>score.json</c> flattened to dotted names.
/// </summary>
public sealed class ArmScoresTests
{
    private const string R25fRow = " w-r25f_s0 | And dark flat  37.2 dug   6.0 | blue 1.5-3 +0.03 3-4.5 -0.41 | Tar dark flat  78.2 left  21.3 core +0.25/+0.36/+0.54 | Tar crowded  91.3 BP17-19  97.1 purity 1.7 | Sag crowded  95.2 | nucleus -3.3/-2.9/-3.5 % | And glow G 81.1/518.5 above 32% | Tar glow G -58.8/399.0 above 31%";

    [Fact]
    public void ARowIsItsTagAndOneFieldPerPipe()
    {
        var row = ArmScores.ParseRow(R25fRow);

        row.Tag.ShouldBe("w-r25f_s0");
        row.Fields.Length.ShouldBe(8);
        row.Fields[0].Text.ShouldBe("And dark flat  37.2 dug   6.0");
    }

    [Fact]
    public void AFieldsWordsAreItsLabelAndItsNumbersItsValues()
    {
        var row = ArmScores.ParseRow(R25fRow);

        row.Fields.Select(f => f.Label).ShouldBe([
            "And dark flat · dug",
            "blue 1.5-3 · 3-4.5",
            "Tar dark flat · left · core",
            "Tar crowded · BP17-19 · purity",
            "Sag crowded",
            "nucleus",
            "And glow G · above",
            "Tar glow G · above",
        ]);
        row.Fields[0].Values.ShouldBe("37.2 · 6.0");
        row.Fields[1].Values.ShouldBe("+0.03 · -0.41", "a radius range such as 1.5-3 is a word, not a number");
        row.Fields[2].Values.ShouldBe("78.2 · 21.3 · +0.25/+0.36/+0.54");
        row.Fields[5].Values.ShouldBe("-3.3/-2.9/-3.5 %", "a lone % is the unit of the number before it");
        row.Fields[6].Values.ShouldBe("81.1/518.5 · 32%");
    }

    [Fact]
    public void AFieldSortsByItsFirstNumber()
    {
        var row = ArmScores.ParseRow(R25fRow);

        row.Fields[0].SortValue.ShouldBe(37.2);
        row.Fields[1].SortValue.ShouldBe(0.03);
        row.Fields[5].SortValue.ShouldBe(-3.3);
        row.Fields[6].SortValue.ShouldBe(81.1);
    }

    [Fact]
    public void AMissingValueIsADashThatDoesNotSort()
    {
        var row = ArmScores.ParseRow(" w-x | And stars on nebula taken - left -");

        row.Fields.Single().Label.ShouldBe("And stars on nebula taken · left");
        row.Fields.Single().Values.ShouldBe("- · -");
        row.Fields.Single().SortValue.ShouldBeNull();
    }

    [Fact]
    public void AScoreFlattensToDottedLeavesInDocumentOrder()
    {
        using var doc = JsonDocument.Parse("""
            { "andromeda": { "dark_flat": 37.2, "profile": { "R": [0.34, 0.05] }, "glow": { "G": { "n": 71, "median": 81.094 } } },
              "judge": "sxt", "solved": true, "missing": null }
            """);

        var leaves = ArmScores.Flatten(doc.RootElement);

        leaves.Select(l => l.Name).ShouldBe([
            "andromeda.dark_flat", "andromeda.profile.R.0", "andromeda.profile.R.1", "andromeda.glow.G.n", "andromeda.glow.G.median",
            "judge", "solved", "missing",
        ]);
        leaves[0].Number.ShouldBe(37.2);
        leaves[3].Number.ShouldBe(71);
        leaves[5].Number.ShouldBeNull();
        leaves[5].Text.ShouldBe("sxt");
        leaves[6].Text.ShouldBe("true");
        leaves[7].Text.ShouldBe("");
    }

    [Theory]
    [InlineData("w-r25f_s0", "r25f_s0")]
    [InlineData("score-r25fsc_s1", "r25fsc_s1")]
    [InlineData("r2i_synth4_s0", "r2i_synth4_s0")]
    public void AnArmIsNamedWithoutItsFoldersPrefix(string folder, string name) => ArmScores.ArmName(folder).ShouldBe(name);
}
