using System.IO;
using System.Text;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging.Dataset.Training;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="TrainingTruths"/>: what an export's degrade command line says its truth and draws are (the training board's
/// real or synthetic label), and the session file names a bake's master is found by. The command lines are the shape DE1's
/// exports wrote on 2026-12-21; paths stand for the machine's own.
/// </summary>
public sealed class TrainingTruthsTests
{
    private static TruthFinding Read(string line) => TrainingTruths.FromDegradeCommandLine(Encoding.UTF8.GetBytes(line));

    [Fact]
    public void AStarsExportOnTheRepairedPlateHasARealTruthAndDrawnStars()
    {
        var found = Read("""["dataset","degrade","--bake","bake","--plates","store","--mode","stars","--shape","warped","--background","repaired","--draws","4"]""");

        found.ShouldBe(new TruthFinding(TruthSky.StarlessPlate, DrawKind.DrawnStars));
        found.IsReal.ShouldBeTrue();
        found.TruthLabel.ShouldBe("truth: starless plate of the photo");
        found.DrawLabel(1).ShouldBe("draw 1: drawn stars on the truth (synthetic)");
    }

    [Theory]
    [InlineData("""["dataset","degrade","--mode","stars"]""", TruthSky.StarlessPlate, DrawKind.DrawnStars)]
    [InlineData("""["dataset","degrade","--mode","stars","--background","plate"]""", TruthSky.StarlessPlate, DrawKind.DrawnStars)]
    [InlineData("""["dataset","degrade","--mode","stars","--background","synthetic"]""", TruthSky.SyntheticSky, DrawKind.DrawnStars)]
    [InlineData("""["dataset","degrade","--mode","stars","--background","real"]""", TruthSky.StarlessPlate, DrawKind.RealStars)]
    [InlineData("""["dataset","degrade","--bake","bake"]""", TruthSky.Photo, DrawKind.Noise)]
    [InlineData("""["dataset","degrade","--mode","noise"]""", TruthSky.Photo, DrawKind.Noise)]
    [InlineData("""["dataset","degrade","--mode","blur"]""", TruthSky.Photo, DrawKind.Blur)]
    [InlineData("""["dataset","degrade","--mode","Stars"]""", TruthSky.StarlessPlate, DrawKind.DrawnStars)]
    [InlineData("""["dataset","degrade","--mode","BLUR"]""", TruthSky.Photo, DrawKind.Blur)]
    public void EachModeAndBackgroundNamesItsTruthAndDraws(string line, TruthSky sky, DrawKind draws)
        => Read(line).ShouldBe(new TruthFinding(sky, draws));

    [Theory]
    [InlineData(true, TrainingGoal.StarRemoval, DrawKind.DrawnStars)]
    [InlineData(true, TrainingGoal.Denoise, DrawKind.Noise)]
    [InlineData(true, TrainingGoal.Deconvolution, DrawKind.Blur)]
    [InlineData(true, TrainingGoal.Unknown, DrawKind.NotRecorded)]
    [InlineData(false, TrainingGoal.StarRemoval, DrawKind.RealSubs)]
    public void ACacheNamesItsDrawsByItsGoal(bool injected, TrainingGoal goal, DrawKind draws)
        => TrainingTruths.FromCache(injected, goal).ShouldBe(new TruthFinding(TruthSky.NotRecorded, draws));

    [Theory]
    [InlineData("""["dataset","degrade","--mode","stars","--background","mystery"]""")]
    [InlineData("""["dataset","degrade","--mode","sideways"]""")]
    [InlineData("""{"mode":"stars"}""")]
    [InlineData("""["dataset","degrade","--mode",""")]
    [InlineData("")]
    public void ALineThisDoesNotUnderstandRecordsNothing(string line)
    {
        var found = Read(line);

        found.ShouldBe(TruthFinding.NotRecorded);
        found.IsReal.ShouldBeFalse();
        found.TruthLabel.ShouldBe("truth");
        found.DrawLabel(2).ShouldBe("draw 2");
    }

    [Theory]
    [InlineData("Noise", TruthSky.Photo, DrawKind.Noise)]
    [InlineData("Blur", TruthSky.Photo, DrawKind.Blur)]
    [InlineData("Stars", TruthSky.NotRecorded, DrawKind.DrawnStars)]
    [InlineData(null, TruthSky.NotRecorded, DrawKind.NotRecorded)]
    [InlineData("Sideways", TruthSky.NotRecorded, DrawKind.NotRecorded)]
    public void AnOlderExportSaysWhatItsRowsModeSays(string? mode, TruthSky sky, DrawKind draws)
        => TrainingTruths.FromDegradationMode(mode).ShouldBe(new TruthFinding(sky, draws));

    [Fact]
    public void TheNewestLineOfAFileIsItsLast()
    {
        var text = Encoding.UTF8.GetBytes("[\"dataset\",\"degrade\",\"--mode\",\"noise\"]\r\n[\"dataset\",\"degrade\",\"--mode\",\"stars\"]\r\n\r\n");

        TrainingTruths.FromDegradeCommandLine(TrainingTruths.LastLine(text)).ShouldBe(new TruthFinding(TruthSky.StarlessPlate, DrawKind.DrawnStars));
        TrainingTruths.LastLine("one line"u8).ToArray().ShouldBe("one line"u8.ToArray());
        TrainingTruths.LastLine(""u8).Length.ShouldBe(0);
    }

    [Fact]
    public void ASessionIdBecomesTheStemItsMasterIsNamedBy()
    {
        const string id = "ZWO-ASI533MC-Pro/IDAS-LPS-D3/Ophiuchus-Molecular-Cloud/2024-05-28|ZWO ASI533MC Pro|Oph Mol Cloud 120s F2.8 RGB|IDAS LPS D3";
        const string stem = "ZWO-ASI533MC-Pro_IDAS-LPS-D3_Ophiuchus-Molecular-Cloud_2024-05-28_ZWO ASI533MC Pro_Oph Mol Cloud 120s F2.8 RGB_IDAS LPS D3";

        TrainingTruths.SessionStem(id).ShouldBe(stem);
        TrainingTruths.SessionStem("a\\b:c*d?e\"f<g>h").ShouldBe("a_b_c_d_e_f_g_h");
        TrainingTruths.SessionMasterPath("bake", id).ShouldBe(Path.Combine("bake", "session-masters", stem + ".fits"));
        // The exporter and the master store name files by the same rule.
        DatasetTileExporter.Sanitize(id).ShouldBe(stem);
        RetainedMasterStore.PathFor("bake", id).ShouldBe(TrainingTruths.SessionMasterPath("bake", id));
    }

    /// <summary>
    /// The badge a page sets beside a truth and a draw: our starless plate of the photo is real sky, never "synthetic" (the
    /// review design's first draft called it so); only a sky the exporter made, or what it drew, is.
    /// </summary>
    [Theory]
    [InlineData(TruthSky.Photo, DrawKind.RealSubs, "real", false, "real")]
    [InlineData(TruthSky.StarlessPlate, DrawKind.DrawnStars, "real sky, stars out", false, "synthetic")]
    [InlineData(TruthSky.StarlessPlate, DrawKind.RealStars, "real sky, stars out", false, "real")]
    [InlineData(TruthSky.SyntheticSky, DrawKind.DrawnStars, "synthetic", true, "synthetic")]
    [InlineData(TruthSky.Photo, DrawKind.Noise, "real", false, "synthetic")]
    [InlineData(TruthSky.Photo, DrawKind.Blur, "real", false, "synthetic")]
    [InlineData(TruthSky.NotRecorded, DrawKind.NotRecorded, "not recorded", false, "not recorded")]
    public void ATruthsBadgeSaysWhetherItsSkyIsReal(TruthSky sky, DrawKind draws, string skyBadge, bool synthetic, string drawBadge)
    {
        var found = new TruthFinding(sky, draws);
        found.SkyBadge.ShouldBe(skyBadge);
        found.SkyIsSynthetic.ShouldBe(synthetic);
        found.DrawBadge.ShouldBe(drawBadge);
    }
}
