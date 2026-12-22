using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.Lib.IO;
using Xunit;
using Scaling = TianWen.Lib.Tests.WorkbenchEnhanceParityTests.Scaling;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a project's store serves, hands out and tidies (<see cref="StepStore"/>, docs/architecture/workbench-operations.md): a result is
/// served only while it and the maps beside it are whole, an export takes the maps with it, a step's own command line never writes into the
/// store, and what a run that was ended left there is taken away.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchStoredResultTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static string Said(WorkbenchReport report)
        => string.Join("; ", report.Images.Select(static image => image.Refusal).Append(report.Refusal)
            .Concat(report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)).Where(static said => said is { Length: > 0 }));

    private static JsonObject Amount(float amount) => new() { ["amount"] = amount };

    // A project of one image "m" with these edits, its master beside project.json.
    private async Task<(string Folder, string Master)> ProjectAsync(string name, params ProjectEdit[] edits)
    {
        var folder = _folders.Create(name + "-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, edits)), TestContext.Current.CancellationToken);
        return (folder, master);
    }

    // A count plane of the fixtures' size: 1 at the left edge and one more every 16 columns.
    private static Image Counts()
    {
        var plane = new float[WorkbenchFixtures.H, WorkbenchFixtures.W];
        for (var y = 0; y < WorkbenchFixtures.H; y++)
        {
            for (var x = 0; x < WorkbenchFixtures.W; x++)
            {
                plane[y, x] = 1 + (x / 16);
            }
        }

        return new Image([plane], BitDepth.Float32, WorkbenchFixtures.W / 16, 1f, 0f, WorkbenchFixtures.Meta());
    }

    private static void CutInHalf(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Write);
        stream.SetLength(stream.Length / 2);
    }

    [Fact(Timeout = 60_000)]
    public async Task AStepsOwnCommandLineRunWithAnotherNumberLeavesTheStoredResultAsItWas()
    {
        // The line the app's Copy button gives named the store's own file as its output until 2026-12-22: run from a terminal with one number
        // changed, it wrote over the kept result, which the next status called kept and every later step took.
        var ct = TestContext.Current.CancellationToken;
        var add = new AddOperation("add");
        var (folder, _) = await ProjectAsync("command-line", WorkbenchFixtures.Edit("add", Amount(1)));
        var runner = new WorkbenchRunner(new OperationCatalog([add]));
        var step = (await runner.RunAsync(folder, cancellationToken: ct)).Images.Single().Steps.Single();
        var made = WorkbenchFixtures.Read(step.Output.ShouldNotBeNull())[0, 5, 5];

        var line = step.CommandLine;
        var target = line[line.IndexOf("-o") + 1];
        target.ShouldBe(WorkbenchFixtures.ByHand(folder, "add", step.Key), "the result by hand goes into the project's folder, beside the store");

        // A person changes the number and runs it.
        (await add.RunAsync(new AddSettings { Amount = 5f }, [OperationInput.FromFile(line[1])], target, null, ct)).Succeeded.ShouldBeTrue();
        var again = (await runner.RunAsync(folder, cancellationToken: ct)).Images.Single().Steps.Single();

        again.State.ShouldBe(StepState.Kept);
        WorkbenchFixtures.Read(again.Output.ShouldNotBeNull())[0, 5, 5].ShouldBe(made, "the step is still 'add 1', and so are its pixels");
    }

    [Fact(Timeout = 60_000)]
    public async Task AStoredResultCutShortIsMadeAgain()
    {
        // A project copied or synced and cut off part way: half a file was "up to date".
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("cut-short", WorkbenchFixtures.Edit("add", Amount(1)));
        var runner = new WorkbenchRunner(new OperationCatalog([new AddOperation("add")]));
        var stored = (await runner.RunAsync(folder, cancellationToken: ct)).Images.Single().Steps.Single().Output.ShouldNotBeNull();
        CutInHalf(stored);

        (await runner.StatusAsync(folder, cancellationToken: ct)).Images.Single().Steps.Single().State.ShouldBe(StepState.WillRun, "half a file is not the step's result");
        var again = (await runner.RunAsync(folder, cancellationToken: ct)).Images.Single().Steps.Single();

        again.State.ShouldBe(StepState.Ran);
        Image.TryReadFitsFile(stored, out _).ShouldBeTrue("the store holds a whole result again");
    }

    [Fact(Timeout = 60_000)]
    public async Task AStoredResultWhoseMapWasCutShortIsMadeAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, master) = await ProjectAsync("cut-map", WorkbenchFixtures.Edit(DenoiseOperation.Id));
        IntegrationFitsWriter.WriteCoverageMap(master, Counts(), frameCount: 16);
        var runner = new WorkbenchRunner(new OperationCatalog([new DenoiseOperation(new Scaling("Test/Denoiser", 0.8f))]));
        var first = await runner.RunAsync(folder, cancellationToken: ct);
        first.Succeeded.ShouldBeTrue(Said(first));
        var stored = first.Images.Single().Steps.Single().Output.ShouldNotBeNull();
        var map = IntegrationFitsWriter.ExistingSidecarPath(IntegrationFitsWriter.CoveragePathFor(stored)).ShouldNotBeNull("the count goes with the result");
        CutInHalf(map);

        var again = (await runner.RunAsync(folder, cancellationToken: ct)).Images.Single().Steps.Single();

        again.State.ShouldBe(StepState.Ran, "a result with half of its map is not whole");
        IntegrationFitsWriter.TryReadCoverageMap(stored, out var coverage).ShouldBeTrue();
        coverage.ShouldNotBeNull()[0, 0, WorkbenchFixtures.W - 1].ShouldBe(16f);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnExportTakesTheMapsBesideTheResultAndNoneOfAnEarlierFilesStay()
    {
        // An exported master had no coverage beside it, so a crop or a denoise of the export found none; and a map another file had left at
        // that path was read as the export's.
        var ct = TestContext.Current.CancellationToken;
        var (folder, master) = await ProjectAsync("export", WorkbenchFixtures.Edit(DenoiseOperation.Id));
        IntegrationFitsWriter.WriteCoverageMap(master, Counts(), frameCount: 16);
        var runner = new WorkbenchRunner(new OperationCatalog([new DenoiseOperation(new Scaling("Test/Denoiser", 0.8f))]));
        var export = Path.Combine(_folders.Create("exported-").FullName, "night.fits");
        IntegrationFitsWriter.WriteSaturationMap(export, Counts(), frameCount: 16);

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Image = "m", ExportPath = export }, ct);

        report.Succeeded.ShouldBeTrue(Said(report));
        report.Exported.ShouldBe(export);
        File.ReadAllBytes(export).AsSpan().SequenceEqual(File.ReadAllBytes(report.Images.Single().Steps.Single().Output.ShouldNotBeNull())).ShouldBeTrue();
        IntegrationFitsWriter.TryReadCoverageMap(export, out var coverage).ShouldBeTrue("what finds a map beside a master finds it beside the export");
        coverage.ShouldNotBeNull()[0, 0, WorkbenchFixtures.W - 1].ShouldBe(16f);
        IntegrationFitsWriter.TryReadSaturationMap(export, out _).ShouldBeFalse("that map described the file that was here before");
    }

    [Fact(Timeout = 60_000)]
    public async Task WhatARunThatWasEndedLeftInTheStoresStagingIsTakenAwayByALaterRunAndWhatALiveOneWritesIsNot()
    {
        // A killed run could not tidy up after itself, and what a drizzle had written by then is gigabytes that nothing ever removed.
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("staging", WorkbenchFixtures.Edit("add", Amount(1)));
        var store = Path.Combine(folder, StepStore.FolderName);
        var staging = Path.Combine(store, ".staging");

        // One that is still working: its folder and the lock it holds.
        using var live = (await StepStore.OpenAsync(store, ct)).Work();
        await File.WriteAllBytesAsync(Path.Combine(live.Folder, "half.fits"), new byte[2880], ct);

        // One that was ended: the same, its lock let go. And one from before the locks, not written to for months.
        string Left(string name, bool locked)
        {
            var left = Path.Combine(staging, name);
            Directory.CreateDirectory(left);
            var half = Path.Combine(left, "half.fits");
            File.WriteAllBytes(half, new byte[2880]);
            if (locked)
            {
                File.WriteAllBytes(left + ".lock", []);
            }
            else
            {
                var longAgo = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(half, longAgo);
                Directory.SetLastWriteTimeUtc(left, longAgo);
            }

            return left;
        }

        var ended = Left("0123456789abcdef0123456789abcdef", locked: true);
        var older = Left("fedcba9876543210fedcba9876543210", locked: false);

        var report = await new WorkbenchRunner(new OperationCatalog([new AddOperation("add")])).RunAsync(folder, cancellationToken: ct);

        report.Succeeded.ShouldBeTrue(Said(report));
        Directory.Exists(ended).ShouldBeFalse("nobody holds its lock");
        File.Exists(ended + ".lock").ShouldBeFalse();
        Directory.Exists(older).ShouldBeFalse("no program writes into a folder it left months ago");
        File.Exists(Path.Combine(live.Folder, "half.fits")).ShouldBeTrue("another run is still working in this one");
        live.Dispose();
        Directory.GetFileSystemEntries(staging).ShouldBeEmpty("and it takes its own away when it ends");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatIsLeftIsTakenAwayInWhateverOrderTheFileSystemListsIt(bool lockFirst)
    {
        // ext4 lists a folder in the order of its names' hashes. A lock that came before its folder took the folder away, and the folder's own
        // turn then ended the whole tidying, so what came after it stayed (CI, linux-arm64, 2026-12-22). NTFS lists by name and never does that.
        var staging = _folders.Create("staging-order-").FullName;
        FileEntry Entry(string name, bool isFolder)
        {
            var path = Path.Combine(staging, name);
            if (isFolder)
            {
                Directory.CreateDirectory(path);
                File.WriteAllBytes(Path.Combine(path, "half.fits"), new byte[2880]);
            }
            else
            {
                File.WriteAllBytes(path, []);
            }

            return new FileEntry(path, name, isFolder, 0, default);
        }

        var ended = Entry("0123456789abcdef0123456789abcdef", isFolder: true);
        var itsLock = Entry(ended.Name + ".lock", isFolder: false);
        var older = Entry("fedcba9876543210fedcba9876543210", isFolder: true);
        // A folder with no lock is judged by its age alone, so the time handed in is that of a run some days later.
        var later = Directory.GetLastWriteTimeUtc(older.Path) + TimeSpan.FromDays(3);

        FileEntry[] listing = lockFirst ? [itsLock, ended, older] : [ended, itsLock, older];
        StagingFolder.TakeAwayAbandoned(listing, later);

        Directory.GetFileSystemEntries(staging).ShouldBeEmpty();
    }

    [Fact(Timeout = 60_000)]
    public async Task AFolderWithNoLockThatWasJustWrittenToIsLeftAlone()
    {
        // A program from before the locks may be the one working in it.
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("staging-new", WorkbenchFixtures.Edit("add", Amount(1)));
        var unlocked = Path.Combine(folder, StepStore.FolderName, ".staging", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(unlocked);
        await File.WriteAllBytesAsync(Path.Combine(unlocked, "half.fits"), new byte[2880], ct);

        (await new WorkbenchRunner(new OperationCatalog([new AddOperation("add")])).RunAsync(folder, cancellationToken: ct)).Succeeded.ShouldBeTrue();

        Directory.Exists(unlocked).ShouldBeTrue();
    }
}
