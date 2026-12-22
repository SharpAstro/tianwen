using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A project keeps its calibration masters and takes one again only where it was made from the very frames of its set, those of the
/// pedestal it had taken out included (<see cref="TianWen.Lib.Imaging.Calibration.MasterFrameBuilder"/>'s stamps). So the one key of a Calibrate step names the same
/// masters in a project that has been worked in for weeks and in one made afresh over the same frames.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchMastersFollowTheirFramesTests : IDisposable
{
    private const int W = 128;
    private const int H = 96;

    private readonly TempFolders _folders = new();
    private readonly WorkbenchRunner _runner = new(new OperationCatalog([new CalibrateOperation()]));

    public void Dispose() => _folders.Dispose();

    private static void WriteFrame(string folder, string name, FrameType kind, int minute, TimeSpan exposure, Func<int, float> at)
    {
        Directory.CreateDirectory(folder);
        var pixels = new float[H, W];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                pixels[y, x] = at(x);
            }
        }

        var meta = new ImageMeta
        {
            Instrument = "Synth",
            ExposureStartTime = new DateTimeOffset(2026, 12, 21, 0, minute, 0, TimeSpan.Zero),
            ExposureDuration = exposure,
            FrameType = kind,
            PixelSizeX = 3.76f,
            PixelSizeY = 3.76f,
            FocalLength = 1000,
            BinX = 1,
            BinY = 1,
            CCDTemperature = -5f,
            SensorType = SensorType.Monochrome,
            ObjectName = "",
            Gain = 100,
            Offset = 25,
            Latitude = 50f,
            Longitude = 0f,
        };
        new Image(data: [pixels], bitDepth: BitDepth.Int16, maxValue: 16384f, minValue: 0f, pedestal: 0f, imageMeta: meta)
            .WriteToFitsFile(Path.Combine(folder, name));
    }

    private async Task<string> ProjectOverAsync(string frames)
    {
        var folder = _folders.Create("calibrate-").FullName;
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(CalibrateOperation.Id))),
            TestContext.Current.CancellationToken);
        return folder;
    }

    private async Task<StepReport> CalibrateAsync(string project)
    {
        var report = await _runner.RunAsync(project, cancellationToken: TestContext.Current.CancellationToken);
        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message).Append(report.Refusal)));
        return report.Images.Single().Steps.Single();
    }

    // The level near the right edge over the level near the left one of the project's one master of this kind: what a master's scale cannot change.
    private static float Falloff(string project, StepReport step, FrameType kind)
    {
        var finding = CalibrationFinding.Read(step.Output.ShouldNotBeNull()).ShouldNotBeNull();
        var master = WorkbenchFixtures.Read(Path.Combine(StepStore.MastersIn(project), finding.Masters.Single(each => each.Kind == kind.ToString()).File));
        return master[0, H / 2, W - 4] / master[0, H / 2, 3];
    }

    // The project worked in all along, calibrated again, against one made afresh over the capture as it is now.
    private async Task ShouldAgreeWithAFreshProjectAsync(string frames, string project, FrameType kind, string why)
    {
        var again = await CalibrateAsync(project);
        var fresh = await ProjectOverAsync(frames);
        var made = await CalibrateAsync(fresh);

        again.State.ShouldBe(StepState.Ran, why);
        again.Key.ShouldBe(made.Key, "one key for both projects");
        Falloff(project, again, kind).ShouldBe(Falloff(fresh, made, kind), 0.005, "so one master for both");
    }

    [Fact(Timeout = 120_000)]
    public async Task AFlatMasterIsMadeAgainWhenTheBiasTakenOutOfItIsAnother()
    {
        // The flats stand, more bias frames come: Calibrate ran again, and took the flat with the OLD bias taken out for "already made from
        // the same frames".
        var frames = Path.Combine(_folders.Create("capture-").FullName, "night");
        for (var i = 0; i < 6; i++)
        {
            WriteFrame(Path.Combine(frames, "FLAT"), $"flat_{i:D2}.fits", FrameType.Flat, i, TimeSpan.FromSeconds(1), static x => 11000f - (5000f * x / (W - 1)));
        }

        for (var i = 0; i < 3; i++)
        {
            WriteFrame(Path.Combine(frames, "BIAS"), $"bias_{i:D2}.fits", FrameType.Bias, 20 + i, TimeSpan.FromMilliseconds(1), static _ => 200f);
        }

        var project = await ProjectOverAsync(frames);
        _ = await CalibrateAsync(project);
        for (var i = 3; i < 11; i++)
        {
            WriteFrame(Path.Combine(frames, "BIAS"), $"bias_{i:D2}.fits", FrameType.Bias, 20 + i, TimeSpan.FromMilliseconds(1), static _ => 1000f);
        }

        await ShouldAgreeWithAFreshProjectAsync(frames, project, FrameType.Flat, "the capture gained frames");
    }

    [Fact(Timeout = 120_000)]
    public async Task AMasterFollowsItsFramesPixelsAndNotOnlyTheirNamesAndDates()
    {
        // Darks written again under the same names and dates: the frames' digests change the step's key, and the kept master, which was
        // known by names and dates alone, was still taken.
        var frames = Path.Combine(_folders.Create("capture-").FullName, "night");
        var darks = Path.Combine(frames, "DARK");
        void Write(Func<int, float> at)
        {
            for (var i = 0; i < 4; i++)
            {
                WriteFrame(darks, $"dark_{i:D2}.fits", FrameType.Dark, i, TimeSpan.FromSeconds(10), at);
            }
        }

        Write(static x => 100f + x);
        var project = await ProjectOverAsync(frames);
        _ = await CalibrateAsync(project);
        Write(static _ => 500f);
        foreach (var file in Directory.EnumerateFiles(darks))
        {
            // A file system that keeps coarse times must not hide the change from the digest index.
            File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddMinutes(1));
        }

        await ShouldAgreeWithAFreshProjectAsync(frames, project, FrameType.Dark, "other pixels, so another key");
    }
}
