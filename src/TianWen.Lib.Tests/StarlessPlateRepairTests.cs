using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;
using static TianWen.Lib.Tests.CoreStarsTests;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="StarlessPlateRepair"/> and <see cref="DatasetPlateRepair"/> (the owner, 2026-12-10: a galaxy's core a training
/// plate took for a star put back by core protection, and the plate's pits filled): the cores come back only where the
/// catalogue can tell a catalogued star from a nucleus, and a pit under a removed star is filled whatever the cores.
/// </summary>
[Collection("Imaging")]
public sealed class StarlessPlateRepairTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    // A field star of the scene's grid, well away from the galaxy, and a pit dug under it: the plate stands 6 noise sigmas
    // under its sky over a 3 px disc where the input held the star.
    private const int PitX = 60, PitY = 60;
    private const float Noise = 1e-4f;

    // The scene's galaxy as the deep-sky catalogue would place it: a few pixels off the core's map peak, as a real one is.
    private static readonly GalaxyNuclei.Candidate[] TheGalaxy = [new("NGC 9999", Cx + 3, Cy - 2)];

    private static float[,] WithPit(float[,] model)
    {
        var plate = new float[model.GetLength(0), model.GetLength(1)];
        Array.Copy(model, plate, model.Length);
        for (var y = PitY - 3; y <= PitY + 3; y++)
        {
            for (var x = PitX - 3; x <= PitX + 3; x++)
            {
                if (((x - PitX) * (x - PitX)) + ((y - PitY) * (y - PitY)) <= 9)
                {
                    plate[y, x] -= 6 * Noise;
                }
            }
        }
        return plate;
    }

    [Fact]
    public void AnUnsolvedMasterKeepsItsPlatesCoresAndHasItsPitFilled()
    {
        var (frame, model, _) = Scene();
        var plate = WithPit(model);

        var outcome = StarlessPlateRepair.Repair(ImageOf(frame), ImageOf(plate), solved: false, catalogStars: null, galaxies: null);

        outcome.Cores.ShouldBe(PlateCoreDecision.NoSolution);
        Restored(outcome.Plate, frame, model, Cx, Cy).ShouldBe(0.0, 1e-3, "without a solution the nucleus stays as the plate had it");
        output.WriteLine($"pit: plate {plate[PitY, PitX]:E4}, repaired {outcome.Plate[0, PitY, PitX]:E4}, sky {model[PitY, PitX]:E4}");
        (outcome.Plate[0, PitY, PitX] - model[PitY, PitX]).ShouldBeGreaterThan(-2 * Noise, "the pit under the removed star is filled to about its sky");
        outcome.DigShare.ShouldBeGreaterThan(0.0);
    }

    [Fact]
    public void ASolvedMasterGetsItsNucleusBackAndItsCataloguedStarsStayRemoved()
    {
        var (frame, model, catalogue) = Scene();
        var plate = WithPit(model);

        var outcome = StarlessPlateRepair.Repair(ImageOf(frame), ImageOf(plate), solved: true, catalogue, TheGalaxy);

        outcome.Cores.ShouldBe(PlateCoreDecision.Protected);
        outcome.CoreCount.ShouldBe(1);
        outcome.GalaxyCores.ShouldBe(1);
        outcome.StarsLeftOut.ShouldBe(CoreStarsAt.Length);
        outcome.CorePixels.ShouldBeGreaterThan(0);
        Restored(outcome.Plate, frame, model, Cx, Cy).ShouldBe(1.0, 1e-3, "the nucleus has no catalogued star on it and is the input's");
        foreach (var (x, y, _) in CoreStarsAt)
        {
            Restored(outcome.Plate, frame, model, x, y).ShouldBe(0.0, 1e-3, "a catalogued star inside the core stays removed");
        }
        (outcome.Plate[0, PitY, PitX] - model[PitY, PitX]).ShouldBeGreaterThan(-2 * Noise, "the pit is filled too");
    }

    [Fact]
    public void WithoutACatalogueOrAZeroPointTheCoresAreLeftAsThePlateHadThem()
    {
        var (frame, model, catalogue) = Scene();

        var noCatalogue = StarlessPlateRepair.Repair(ImageOf(frame), ImageOf(model), solved: true, catalogStars: null, TheGalaxy);
        noCatalogue.Cores.ShouldBe(PlateCoreDecision.NoCatalogue);
        Restored(noCatalogue.Plate, frame, model, Cx, Cy).ShouldBe(0.0, 1e-3);

        var noGalaxyCatalogue = StarlessPlateRepair.Repair(ImageOf(frame), ImageOf(model), solved: true, catalogue, galaxies: null);
        noGalaxyCatalogue.Cores.ShouldBe(PlateCoreDecision.NoCatalogue);
        Restored(noGalaxyCatalogue.Plate, frame, model, Cx, Cy).ShouldBe(0.0, 1e-3);

        // Only the two stars inside the core: no zero point can be read, and protection alone would put them back with the
        // nucleus (CoreStarsTests.WithTooFewStarsToReadAZeroPointTheMaskIsLeftAsItWas), so a target is better without it.
        List<FrameStar> inCoreOnly = [];
        foreach (var (x, y, peak) in CoreStarsAt)
        {
            inCoreOnly.Add(new FrameStar(x, y, (float)(15 - (2.5 * Math.Log10(peak / 100)))));
        }
        var noZeroPoint = StarlessPlateRepair.Repair(ImageOf(frame), ImageOf(model), solved: true, inCoreOnly, TheGalaxy);
        output.WriteLine($"in-core stars only: {noZeroPoint.Cores}, {noZeroPoint.PeaksInCores} peaks looked at");
        noZeroPoint.Cores.ShouldBe(PlateCoreDecision.NoZeroPoint);
        Restored(noZeroPoint.Plate, frame, model, Cx, Cy).ShouldBe(0.0, 1e-3);
        foreach (var (x, y, _) in CoreStarsAt)
        {
            Restored(noZeroPoint.Plate, frame, model, x, y).ShouldBe(0.0, 1e-3, "no star inside the core comes back");
        }
    }

    [Fact]
    public void ACoreWithNoCataloguedGalaxyInItIsLeftAsThePlateHadIt()
    {
        // The same bright round source, but the deep-sky catalogue holds no galaxy there (a globular cluster's core, a nebula's
        // knot): the input there would bring back stars the catalogue does not hold, so the plate's core stands.
        var (frame, model, catalogue) = Scene();
        GalaxyNuclei.Candidate[] farGalaxy = [new("NGC 9998", Cx + 60, Cy)];

        var none = StarlessPlateRepair.Repair(ImageOf(frame), ImageOf(model), solved: true, catalogue, []);
        var far = StarlessPlateRepair.Repair(ImageOf(frame), ImageOf(model), solved: true, catalogue, farGalaxy);

        foreach (var outcome in new[] { none, far })
        {
            outcome.Cores.ShouldBe(PlateCoreDecision.NoGalaxy);
            outcome.CoreCount.ShouldBe(1);
            outcome.GalaxyCores.ShouldBe(0);
            outcome.CorePixels.ShouldBe(0);
            Restored(outcome.Plate, frame, model, Cx, Cy).ShouldBe(0.0, 1e-3);
        }
    }

    [Fact]
    public void KeepingNoCoreLeavesAMaskThatPutsNothingBackAndKeepingEveryCoreIsTheMaskItself()
    {
        var (frame, _, catalogue) = Scene();
        var mask = ExtendedCoreMask.Find(ImageOf(frame), ExtendedCoreMask.Options.Default, catalogue);
        mask.Cores.Length.ShouldBe(1);

        mask.Keeping(static _ => true).ShouldBeSameAs(mask);
        var none = mask.Keeping(static _ => false);
        none.Cores.ShouldBeEmpty();
        none.Weight.ShouldAllBe(static w => w == 0f);
        none.StarsLeftOut.ShouldBe(mask.StarsLeftOut);
    }

    [Fact]
    public void ASessionIdNamesItsPlateAsTheBakeNamesItsMaster()
        => DatasetPlateRepair.StemOf("ZWO-ASI533MC-Pro/IDAS-LPS-D3/M83/2023-05-15|ZWO ASI533MC Pro|M83 OSC|IDAS LPS D3")
            .ShouldBe("ZWO-ASI533MC-Pro_IDAS-LPS-D3_M83_2023-05-15_ZWO ASI533MC Pro_M83 OSC_IDAS LPS D3");

    [Fact]
    public async Task ARootIsRepairedIntoANewOneWithItsSidecarsAndAStoreThatResumes()
    {
        var (frame, model, _) = Scene();
        var root = _folders.Create("plate-repair").FullName;
        var masters = Directory.CreateDirectory(Path.Combine(root, "masters")).FullName;
        var plates = Directory.CreateDirectory(Path.Combine(root, "source", "plates")).FullName;
        const string Stem = "Session_2026-01-01_Cam_Target_L";
        ImageOf(frame).WriteToFitsFile(Path.Combine(masters, Stem + ".fits"));
        ImageOf(WithPit(model)).WriteToFitsFile(Path.Combine(plates, Stem + DatasetPlateRepair.PlateSuffix));
        File.WriteAllText(Path.Combine(plates, Stem + "_plate.stars.csv"), "x,y\n1,2\n");
        File.WriteAllText(Path.Combine(plates, Stem + "_plate.profile.json"), "{}");
        // A plate with no master is counted and left alone.
        ImageOf(model).WriteToFitsFile(Path.Combine(plates, "Orphan" + DatasetPlateRepair.PlateSuffix));
        var outRoot = Path.Combine(root, "repaired");
        var options = new DatasetPlateRepair.RunOptions(plates, [masters], outRoot);

        var first = await DatasetPlateRepair.RunAsync(options, embedded: null, cancellationToken: TestContext.Current.CancellationToken);

        first.ShouldBe(new DatasetPlateRepair.RunResult(Repaired: 1, Skipped: 0, Missing: 1, Failed: 0, Stopped: false));
        var repaired = Path.Combine(outRoot, "plates", Stem + DatasetPlateRepair.PlateSuffix);
        Image.TryReadFitsFile(repaired, out var written).ShouldBeTrue();
        (written[0, PitY, PitX] - model[PitY, PitX]).ShouldBeGreaterThan(-2 * Noise, "the written plate has its pit filled");
        File.ReadAllText(Path.Combine(outRoot, "plates", Stem + "_plate.stars.csv")).ShouldBe("x,y\n1,2\n");
        File.Exists(Path.Combine(outRoot, "plates", Stem + "_plate.profile.json")).ShouldBeTrue();
        var store = File.ReadAllText(Path.Combine(outRoot, "stats", DatasetPlateRepair.StoreFileName));
        store.ShouldContain($"\"Stem\":\"{Stem}\"");
        store.ShouldContain("\"Cores\":\"NoSolution\"", customMessage: "a master written with no WCS is unsolved");

        var second = await DatasetPlateRepair.RunAsync(options, embedded: null, cancellationToken: TestContext.Current.CancellationToken);
        second.ShouldBe(new DatasetPlateRepair.RunResult(Repaired: 0, Skipped: 1, Missing: 1, Failed: 0, Stopped: false));

        await Should.ThrowAsync<ArgumentException>(() => DatasetPlateRepair.RunAsync(
            options with { OutputRoot = Path.Combine(root, "source") }, embedded: null, cancellationToken: TestContext.Current.CancellationToken));
    }
}
