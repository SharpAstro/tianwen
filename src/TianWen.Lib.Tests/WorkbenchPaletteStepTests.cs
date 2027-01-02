using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DIR.Lib;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The workbench's palette step: its choice is made from small pictures of its own input (<see cref="PalettePreviews.OfStretched"/>), the same tiles as the viewer's
/// popover has (<see cref="PaletteTiles"/>).
/// </summary>
[Collection("Viewer")]
public sealed class WorkbenchPaletteStepTests : IDisposable
{
    private const int Width = 900, Height = 600;
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static OperationCatalog Catalog() => new([new PaletteOperation()]);

    private static WorkbenchRunner Runner() => new(Catalog());

    // A stretched picture of a nebula of hydrogen and one of oxygen half over it, on the scale given.
    private static Image Nebula(float scale = 1f, int colours = 3)
    {
        var planes = Image.CreateChannelData(colours, Height, Width);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                for (var c = 0; c < colours; c++)
                {
                    planes[c][y, x] = scale * (0.1f + (c == 0 ? 0.75f * Glow(x, y, 380, 290) : 0.6f * Glow(x, y, 560, 330)));
                }
            }
        }

        return new Image(planes, BitDepth.Float32, scale, 0f, 0f, WorkbenchFixtures.Meta() with { SensorType = colours == 3 ? SensorType.Color : SensorType.Monochrome });

        static float Glow(int x, int y, float atX, float atY) => MathF.Exp(-(((x - atX) * (x - atX)) + ((y - atY) * (y - atY))) / (2f * 130f * 130f));
    }

    // A project of one picture with a palette step for each of these, one after the other.
    private async Task<string> ProjectAsync(Image original, params LinePalette[] palettes)
    {
        var folder = _folders.Create("palettes-").FullName;
        var file = WorkbenchFixtures.WriteMaster(folder, "stretched", original);
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", file,
            [.. palettes.Select(static palette => WorkbenchFixtures.Edit(PaletteOperation.Id, new JsonObject { ["palette"] = palette.ToString() }))])), TestContext.Current.CancellationToken);
        return folder;
    }

    // Takes cards out of a file's header. A card is eighty bytes, and one of spaces says nothing.
    private static void Blank(string file, params string[] cards)
    {
        var bytes = File.ReadAllBytes(file);
        foreach (var card in cards)
        {
            var at = bytes.AsSpan(0, 2880 * 2).IndexOf(Encoding.ASCII.GetBytes(card));
            (at >= 0 && at % 80 == 0).ShouldBeTrue($"premise: the file has a card {card}");
            bytes.AsSpan(at, 80).Fill((byte)' ');
        }

        File.WriteAllBytes(file, bytes);
    }

    private static RectF32 Tile(WorkbenchE2E e2e, LinePalette palette)
    {
        var region = e2e.Regions().Single(region => region.Result == PaletteTiles.Hit(palette));
        return new RectF32(region.X, region.Y, region.Width, region.Height);
    }

    /// <summary>Before the step has run, its tiles show what it would make of its input in each palette, and a press chooses one.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(1f, 1f)]
    [InlineData(1.5f, 60000f)]
    public async Task ThePalettesAreChosenFromSmallPicturesOfTheStepsInput(float dpi, float scale)
    {
        var ct = TestContext.Current.CancellationToken;
        var picture = Nebula(scale);
        var folder = await ProjectAsync(picture, LinePalette.NaturalMix);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width: 2000, height: 1500);
        await e2e.OpenProjectAsync(folder, ct);

        e2e.SelectStepOf(PaletteOperation.Id);
        await e2e.PumpWhenAskedAsync(() => e2e.Viewer.Rasters.Count == LinePalette.All.Length, "the small pictures", ct);

        foreach (var palette in LinePalette.All)
        {
            var small = e2e.Actions.PalettePictureOf(palette).ShouldNotBeNull();
            (small.Width, small.Height).ShouldBe((300, 200));
            var (r, g, b) = (PlaneAt(0), PlaneAt(1), PlaneAt(2));
            Image.LayPalette(ref r, ref g, ref b, palette.Mix);
            var at = ((100 * small.Width) + 150) * 4;
            ((float)small.Rgba[at]).ShouldBe(255f * r, 1.5f, $"{palette}: red");
            ((float)small.Rgba[at + 1]).ShouldBe(255f * g, 1.5f, $"{palette}: green");
            ((float)small.Rgba[at + 2]).ShouldBe(255f * b, 1.5f, $"{palette}: blue");
            e2e.Viewer.Rasters[PaletteTiles.PictureKey(palette)].Width.ShouldBeLessThanOrEqualTo(Tile(e2e, palette).Width);
        }
        var panel = e2e.Host.Screen.PanelRect;
        LinePalette.All.Select(palette => Tile(e2e, palette)).ShouldAllBe(tile => tile.X >= panel.X && tile.X + tile.Width <= panel.X + panel.Width);

        e2e.Click(Tile(e2e, LinePalette.RedTeal));
        await e2e.PumpUntilAsync(() => e2e.Actions.SettingControls().Single().Value == nameof(LinePalette.RedTeal), "the other palette in the project", ct);
        File.ReadAllText(Path.Combine(folder, "project.json")).ShouldContain("\"RedTeal\"");

        // The middle of the block of nine pixels that the small picture's middle is the mean of.
        float PlaneAt(int colour) => picture.GetChannelArray(colour)[301, 451] / scale;
    }

    /// <summary>While a run goes no setting changes, and a tile says so on hover. Its own words, what the palette makes of a picture, stood before the reason.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ATileThatWaitsForARunSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new GateOperation();
        var catalog = new OperationCatalog([new PaletteOperation(), gate]);
        var folder = _folders.Create("palettes-wait-").FullName;
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", WorkbenchFixtures.WriteMaster(folder, "stretched", Nebula()),
            WorkbenchFixtures.Edit(PaletteOperation.Id, new JsonObject { ["palette"] = nameof(LinePalette.NaturalMix) }), WorkbenchFixtures.Edit("gate"))), ct);
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog, width: 2000, height: 1500);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.SelectStepOf(PaletteOperation.Id);
        await NothingUnderWay();
        Hover(LinePalette.RedTeal).ShouldNotBeNull().ShouldContain(LinePalette.RedTeal.Words);

        e2e.Actions.SelectStep(1);
        await NothingUnderWay();
        e2e.ClickRun();
        await e2e.PumpFramesUntilAsync(() => gate.Started.Task.IsCompleted, "the step at its gate", ct);
        e2e.SelectStepOf(PaletteOperation.Id);
        foreach (var palette in LinePalette.All)
        {
            Hover(palette).ShouldBe(WorkbenchActions.StepsWaitForTheRun, palette.ToString());
        }
        e2e.Click(Tile(e2e, LinePalette.RedTeal));
        e2e.Actions.SettingControls().Single().Value.ShouldBe(nameof(LinePalette.NaturalMix), "nothing is chosen meanwhile");

        gate.Release.SetResult();
        await NothingUnderWay();
        e2e.SelectStepOf(PaletteOperation.Id);
        Hover(LinePalette.RedTeal).ShouldNotBeNull().ShouldContain(LinePalette.RedTeal.Words);

        string? Hover(LinePalette palette) => e2e.Regions().Single(region => region.Result == PaletteTiles.Hit(palette)).Tooltip;
        Task NothingUnderWay() => e2e.PumpUntilAsync(() => e2e.State is { IsReading: false, ChangesUnderWay: 0 } && !e2e.Actions.Jobs.IsRunning, "nothing to be under way", ct);
    }

    /// <summary>An input with nothing to mix has no small pictures. The tiles show samples of the palettes' colours, and the file is not read again in every frame.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnInputOfOneColourHasSamplesInstead()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync(Nebula(colours: 1), LinePalette.Foraxx);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);

        e2e.SelectStepOf(PaletteOperation.Id);
        await e2e.PumpUntilAsync(() => !e2e.Actions.HasPalettePictures, "the answer that there are none", ct);

        e2e.Settle();
        (e2e.Actions.HasPalettePictures, e2e.Viewer.Rasters.Count, e2e.Tracker.HasPending).ShouldBe((false, 0, false));
        Tile(e2e, LinePalette.RedTeal).Width.ShouldBeGreaterThan(100f);
    }

    /// <summary>The tiles show the input of the step that is selected. One that nobody has made yet has samples in them, and not the small pictures of the step before.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnotherStepsTilesAreOfItsOwnInput()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync(Nebula(), LinePalette.NaturalMix, LinePalette.RedTeal);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        e2e.Actions.SelectStep(0);
        await e2e.PumpWhenAskedAsync(() => e2e.Actions.PalettePictureOf(LinePalette.Foraxx) is not null, "the small pictures", ct);

        e2e.Actions.SelectStep(1);
        e2e.Settle();
        (e2e.Actions.HasPalettePictures, e2e.Actions.PalettePictureOf(LinePalette.Foraxx)).ShouldBe((false, null), "its input is the result of a step that has not run");
        Tile(e2e, LinePalette.NaturalMix).Width.ShouldBeGreaterThan(100f);

        e2e.Actions.SelectStep(0);
        await e2e.PumpWhenAskedAsync(() => e2e.Actions.PalettePictureOf(LinePalette.Foraxx) is not null, "the small pictures again", ct);
    }

    /// <summary>A press on the palette that is chosen already changes nothing, so the project is not written again.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APressOnThePaletteThatIsOnWritesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync(Nebula(), LinePalette.NaturalMix);
        var project = Path.Combine(folder, "project.json");
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        e2e.SelectStepOf(PaletteOperation.Id);
        await e2e.PumpUntilAsync(() => e2e.Actions.PalettePictureOf(LinePalette.Foraxx) is not null, "the small pictures", ct);
        var written = File.GetLastWriteTimeUtc(project);

        e2e.Click(Tile(e2e, LinePalette.NaturalMix));
        await e2e.PumpUntilAsync(static () => true, "what the press began", ct);
        File.GetLastWriteTimeUtc(project).ShouldBe(written);

        e2e.Click(Tile(e2e, LinePalette.RedTeal));
        await e2e.PumpUntilAsync(() => File.GetLastWriteTimeUtc(project) != written, "premise: another one is written", ct);
    }

    /// <summary>A file's picture made small piece by piece is the one that is made small in memory, and its values are on the same scale: where the file does not say how far they reach, as far as all its colours do.</summary>
    [Theory]
    [InlineData(3, 1f, 320, true)]
    [InlineData(1, 60000f, 320, true)]
    [InlineData(3, 1f, 2000, true)]
    [InlineData(3, 1f, 320, false)]
    public void AFilesPictureIsMadeSmallWithoutHoldingItAll(int colours, float scale, int longSide, bool saysItsRange)
    {
        var file = Path.Combine(_folders.Create("small-").FullName, "picture.fits");
        var picture = Nebula(scale, colours);
        new Image([.. Enumerable.Range(0, colours).Select(picture.GetChannelArray)], BitDepth.Float32, scale, 0f, 0.05f * scale, picture.ImageMeta).WriteToFitsFile(file);
        if (!saysItsRange)
        {
            Blank(file, "DATAMIN ", "DATAMAX ");
            picture.GetChannelArray(0).Cast<float>().Max().ShouldBeGreaterThan(picture.GetChannelArray(2).Cast<float>().Max() + 0.1f, "premise: the last colour does not reach as far as the first");
        }

        Image.TryReadFitsFile(file, out var whole).ShouldBeTrue();
        whole.ShouldNotBeNull().Pedestal.ShouldBe(0.05f * scale, 1e-3f * scale, "premise: it states one");

        Image.TryReadSmall(file, longSide, out var small).ShouldBeTrue();

        var expected = longSide == 320 ? whole.ShouldNotBeNull().Downsample(3) : whole.ShouldNotBeNull();
        small.ShouldNotBeNull().Shape.ShouldBe(expected.Shape);
        (small.MaxValue, small.MinValue, small.Pedestal, small.UnitScaleDivisor).ShouldBe((expected.MaxValue, expected.MinValue, expected.Pedestal, expected.UnitScaleDivisor));
        for (var c = 0; c < colours; c++)
        {
            small.GetChannelSpan(c).SequenceEqual(expected.GetChannelSpan(c)).ShouldBeTrue($"colour {c}");
        }
    }

    [Fact]
    public void AFileThatIsNoPictureIsNotMadeSmall()
    {
        var file = Path.Combine(_folders.Create("none-").FullName, "words.fits");
        File.WriteAllText(file, "no picture");

        Image.TryReadSmall(file, 320, out var small).ShouldBeFalse();
        small.ShouldBeNull();
        PalettePreviews.OfStretched(file).ShouldBeEmpty();
    }
}
