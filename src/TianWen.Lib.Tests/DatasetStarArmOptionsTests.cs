using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Cli;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The CLI's check of which star-arm flags cannot be given together (#1949).</summary>
public class DatasetStarArmOptionsTests
{
    [Fact]
    public void TheClampAndAChromaticWidthAreRefusedWithTheReason()
    {
        var message = DatasetSubCommand.StarArmConflict(clampWingRelations: true, channelWingCut: false, chromaticWidth: true, channelRelations: false);
        message.ShouldNotBeNull();
        message.ShouldContain("--clamp-wing-relations and --chromatic-width");
        message.ShouldContain("channel widths");
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, false, false)]
    public void EachFlagAloneIsAllowed(bool clamp, bool wingCut, bool chromatic, bool relations) =>
        DatasetSubCommand.StarArmConflict(clamp, wingCut, chromatic, relations).ShouldBeNull();

    [Theory]
    [InlineData(true, true, false, false, "--clamp-wing-relations and --channel-wing-cut are two arms; give one")]
    [InlineData(false, true, false, true, "--channel-wing-cut and --channel-relations are two arms; give one")]
    [InlineData(false, false, true, true, "--chromatic-width and --channel-relations or --channel-wing-cut are two arms; give one")]
    [InlineData(false, true, true, false, "--chromatic-width and --channel-relations or --channel-wing-cut are two arms; give one")]
    public void TheOlderPairsKeepTheirMessages(bool clamp, bool wingCut, bool chromatic, bool relations, string expected) =>
        DatasetSubCommand.StarArmConflict(clamp, wingCut, chromatic, relations).ShouldBe(expected);

    [Fact]
    public void SpikesByOpticsIsRefusedWithTheOtherSpikeFlagsOutsideStarsModeAndItsCompanionsWithoutIt()
    {
        DatasetSubCommand.SpikesByOpticsConflict(spikesByOptics: false, starSpikes: false, starSpikeAngle: false, starsMode: true, companions: false).ShouldBeNull();
        DatasetSubCommand.SpikesByOpticsConflict(true, false, false, starsMode: true, companions: true).ShouldBeNull();
        DatasetSubCommand.SpikesByOpticsConflict(true, starSpikes: true, false, true, false).ShouldNotBeNull().ShouldContain("--star-spikes");
        DatasetSubCommand.SpikesByOpticsConflict(true, false, starSpikeAngle: true, true, false).ShouldNotBeNull().ShouldContain("--star-spike-angle");
        DatasetSubCommand.SpikesByOpticsConflict(true, false, false, starsMode: false, false).ShouldNotBeNull().ShouldContain("--mode stars");
        DatasetSubCommand.SpikesByOpticsConflict(false, false, false, true, companions: true).ShouldNotBeNull().ShouldContain("--optics, --spike-share and --spikes-as-measured");
        // The stars arm's own spike flags are still allowed with each other, and with nothing of the optics' kind.
        DatasetSubCommand.SpikesByOpticsConflict(false, starSpikes: true, starSpikeAngle: true, true, false).ShouldBeNull();
    }

    [Fact]
    public void SpikesAsMeasuredTakesNoShareAndOnlyTheBladesMeasured()
    {
        SpikeOpticsOverride Lens(int? blades) => new("Orion-Wide", SpikeOptics.Lens, null) { Blades = blades };
        DatasetSubCommand.SpikesAsMeasuredConflict(false, spikeShare: true, [Lens(6)]).ShouldBeNull();
        DatasetSubCommand.SpikesAsMeasuredConflict(true, spikeShare: false, [Lens(8), Lens(9), Lens(null)]).ShouldBeNull();
        DatasetSubCommand.SpikesAsMeasuredConflict(true, spikeShare: true, []).ShouldNotBeNull().ShouldContain("--spike-share");
        DatasetSubCommand.SpikesAsMeasuredConflict(true, spikeShare: false, [Lens(8), Lens(6)]).ShouldNotBeNull().ShouldContain("lens6");
    }

    [Fact]
    public void CoreMinPeakTakesOnlyAPositiveFiniteNumberOrNone()
    {
        DatasetSubCommand.CoreMinPeakError(null).ShouldBeNull();
        DatasetSubCommand.CoreMinPeakError(30.0).ShouldBeNull();
        DatasetSubCommand.CoreMinPeakError(0.0).ShouldNotBeNull().ShouldContain("--core-min-peak");
        DatasetSubCommand.CoreMinPeakError(-5.0).ShouldNotBeNull();
        DatasetSubCommand.CoreMinPeakError(double.NaN).ShouldNotBeNull();
        DatasetSubCommand.CoreMinPeakError(double.PositiveInfinity).ShouldNotBeNull();
    }

    [Fact]
    public void BurntCoreStarNeedsTheBurntCoresTheGiantsTheOpticsTheCatalogueTheListingAndStarsMode()
    {
        DatasetSubCommand.BurntCoreStarConflict(false, false, false, false, false, false, false).ShouldBeNull();
        DatasetSubCommand.BurntCoreStarConflict(true, true, true, true, true, true, true).ShouldBeNull();
        DatasetSubCommand.BurntCoreStarConflict(true, true, true, true, true, true, false).ShouldNotBeNull().ShouldContain("--mode stars");
        DatasetSubCommand.BurntCoreStarConflict(true, false, true, true, true, true, true).ShouldNotBeNull().ShouldContain("--burnt-cores");
        DatasetSubCommand.BurntCoreStarConflict(true, true, false, true, true, true, true).ShouldNotBeNull().ShouldContain("--giant-stars");
        DatasetSubCommand.BurntCoreStarConflict(true, true, true, false, true, true, true).ShouldNotBeNull().ShouldContain("--spikes-by-optics");
        DatasetSubCommand.BurntCoreStarConflict(true, true, true, true, false, true, true).ShouldNotBeNull().ShouldContain("--catalogue");
        DatasetSubCommand.BurntCoreStarConflict(true, true, true, true, true, false, true).ShouldNotBeNull().ShouldContain("--giants-listed-by-size");
    }

    [Fact]
    public void TheReflectionShapingOptionsNeedReflectionNebulae()
    {
        DatasetSubCommand.ReflectionShapeConflict(false, false, false, false).ShouldBeNull();
        DatasetSubCommand.ReflectionShapeConflict(true, true, true, true).ShouldBeNull();
        DatasetSubCommand.ReflectionShapeConflict(true, false, false, false).ShouldNotBeNull().ShouldContain("--reflection-nebulae");
        DatasetSubCommand.ReflectionShapeConflict(false, true, false, false).ShouldNotBeNull().ShouldContain("--reflection-nebulae");
        DatasetSubCommand.ReflectionShapeConflict(false, false, true, false).ShouldNotBeNull().ShouldContain("--reflection-through-psf");
        DatasetSubCommand.ReflectionShapeConflict(false, false, true, true).ShouldBeNull();
    }

    [Fact]
    public void GiantsListedBySizeNeedsTheCatalogueTheGiantsAndStarsMode()
    {
        DatasetSubCommand.GiantsListedBySizeConflict(giantsListedBySize: false, catalogue: false, giantStars: false, starsMode: false).ShouldBeNull();
        DatasetSubCommand.GiantsListedBySizeConflict(true, catalogue: true, giantStars: true, starsMode: true).ShouldBeNull();
        DatasetSubCommand.GiantsListedBySizeConflict(true, catalogue: false, giantStars: true, starsMode: true).ShouldNotBeNull().ShouldContain("--catalogue");
        DatasetSubCommand.GiantsListedBySizeConflict(true, catalogue: true, giantStars: false, starsMode: true).ShouldNotBeNull().ShouldContain("--giant-stars");
        DatasetSubCommand.GiantsListedBySizeConflict(true, catalogue: true, giantStars: true, starsMode: false).ShouldNotBeNull().ShouldContain("--mode stars");
    }

    [Theory]
    [InlineData(DatasetDegradationExporter.DegradationMode.Noise, 1.1, null, "--max-field-swelling")]
    [InlineData(DatasetDegradationExporter.DegradationMode.Noise, null, "0.12,1.4", "--star-width-spread")]
    public void TheStarWidthOptionsAreRefusedOutsideStarsMode(DatasetDegradationExporter.DegradationMode mode, double? swelling, string? spread, string name)
        => DatasetSubCommand.StarWidthOptionsError(mode, swelling, spread).ShouldNotBeNull().ShouldContain(name);

    [Fact]
    public void TheStarWidthOptionsAreAllowedInStarsModeAndWhenNotGiven()
    {
        DatasetSubCommand.StarWidthOptionsError(DatasetDegradationExporter.DegradationMode.Stars, 1.1, "0.12,1.4").ShouldBeNull();
        DatasetSubCommand.StarWidthOptionsError(DatasetDegradationExporter.DegradationMode.Noise, null, null).ShouldBeNull();
    }

    [Theory]
    [InlineData("0.12,1.4", true)]
    [InlineData("0.5,1.59", true)]
    [InlineData("0.12", false)]
    [InlineData("0.12,1.4,2", false)]
    [InlineData("0,1.4", false)]
    [InlineData("0.6,1.4", false)]
    [InlineData("0.12,1", false)]
    [InlineData("0.12,1.6", false)]
    [InlineData("a,b", false)]
    public void TheWidthSpreadIsSigmaCommaWidestInItsRanges(string text, bool valid)
    {
        DatasetSubCommand.TryParseStarWidthSpread(text, out var spread).ShouldBe(valid);
        if (valid)
        {
            spread.ShouldNotBeNull();
        }
    }
}
