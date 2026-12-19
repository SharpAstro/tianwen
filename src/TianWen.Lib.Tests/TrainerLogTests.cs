using System;
using System.IO;
using System.Linq;
using System.Text;
using Shouldly;
using TianWen.Lib.Imaging.Dataset.Training;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="TrainerLog"/> against lines copied from DE1's real logs (2026-12-19), each named by its root in
/// <c>machine-paths.json</c>: the rounds root's R26k chain (<c>r25/kt/r26k_s0.train.log</c> and its <c>chain.log</c>) and
/// R25g's (<c>r25/g</c>), the experiments root's E16b (<c>e16b.log</c>, which has held-out lines) and an Azure run's watch
/// lines (<c>r2taz-chain.log</c>). The
/// real logs end their lines with CRLF and hold no bare CR; the reader splits on both anyway.
/// </summary>
public sealed class TrainerLogTests : IDisposable
{
    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    // The rounds root's r25/kt/r26k_s0.train.log, its last step line.
    private const string R26kLast = "  step   6000/6000  loss 0.00010  under 4.2585e-01 on 93.2 % of the pixels  coarse 4.8603e-06   20.2 tiles/s  elapsed  39.7 min";

    // The experiments root's e16b.log, a run with no optional term.
    private const string E16bStep = "  step    200/60000  loss 0.00137   54.0 tiles/s  elapsed   0.5 min";

    // The rounds root's r25/kt/chain.log: the chain copies the run's last line behind its own prefix.
    private const string ChainCopy = "12-19 18:54 train c s0: exit 0 | 18:54 r26k_s0: OK in 40 min | step   6000/6000  loss 0.00010  under 4.2585e-01 on 93.2 % of the pixels  coarse 4.8603e-06   20.2 tiles/s  elapsed  39.7 min";

    // The experiments root's r2taz-chain.log: an Azure run's progress as the watcher on DE1 logged it.
    private const string AzureWatch = "2026-10-21T20:36:15.6561106+11:00 r2taz training on the T4 (PowerState/running, 2026-10-21T09:30:01+00:00 alive), log 6 min old: step   5200/224500  loss 0.00001   40.1 tiles/s  elapsed  17.3 min";

    // The rounds root's r25/g, R25g's smoke as the chain copied it: flux, under and coarse terms.
    private const string R25gFlux = "  step    200/6000  loss 0.00207  flux 1.6807e-01  under 3.9558e+00 on 94.1 % of the pixels  coarse 2.1288e-04   15.5 tiles/s  elapsed   1.7 min";

    // The experiments root: a top-hinge run.
    private const string TopHinge = "  step    200/20000  loss 0.00005  top 1.4344e-10 over the bound 4.83e-05   51.5 tiles/s  elapsed   0.5 min";

    // The experiments root's e16b.log: the first held-out lines print "best inf at 0" until the plateau window fills; lines end in spaces.
    private const string HeldOutInf = "  val     500   held-out 1.348292e-03   window 1.348292e-03   best inf at 0   lr 2.00e-04   ";

    // The experiments root: a held-out line whose schedule halved the rate.
    private const string HeldOutPlateau = "  val   11000   held-out 1.887150e-05   window 2.182100e-05   best 1.906547e-05 at 9000   lr 2.00e-04   plateau: rate halved to 1.00e-04 (1/4)";

    [Fact]
    public void AStepLineWithTermsGivesEveryNumberAndEachTermByName()
    {
        TrainerLog.TryParseStep(R26kLast, out var step).ShouldBeTrue();

        step.Step.ShouldBe(6000);
        step.Steps.ShouldBe(6000);
        step.Loss.ShouldBe(0.00010);
        step.TilesPerSecond.ShouldBe(20.2);
        step.ElapsedMinutes.ShouldBe(39.7);
        step.Terms.Select(t => t.Name).ShouldBe(["under", "coarse"]);
        step.Terms[0].Value.ShouldBe(0.42585);
        step.Terms[0].Text.ShouldBe("under 4.2585e-01 on 93.2 % of the pixels");
        step.Terms[1].Value.ShouldBe(4.8603e-06);
    }

    [Fact]
    public void AStepLineWithoutTermsHasNone()
    {
        TrainerLog.TryParseStep(E16bStep, out var step).ShouldBeTrue();

        step.Step.ShouldBe(200);
        step.Steps.ShouldBe(60000);
        step.Loss.ShouldBe(0.00137);
        step.Terms.ShouldBeEmpty();
        step.TilesPerSecond.ShouldBe(54.0);
        step.ElapsedMinutes.ShouldBe(0.5);
    }

    [Fact]
    public void FluxAndTopHingeTermsAreSplitOnTheirDoubleSpaces()
    {
        TrainerLog.TryParseStep(R25gFlux, out var flux).ShouldBeTrue();
        flux.Terms.Select(t => (t.Name, t.Value)).ShouldBe([("flux", 0.16807), ("under", 3.9558), ("coarse", 2.1288e-04)]);

        TrainerLog.TryParseStep(TopHinge, out var top).ShouldBeTrue();
        top.Terms.Single().Name.ShouldBe("top");
        top.Terms.Single().Value.ShouldBe(1.4344e-10);
        top.Terms.Single().Text.ShouldBe("top 1.4344e-10 over the bound 4.83e-05");
    }

    [Fact]
    public void StarAndSpeckleTermsAsTheTrainerPrintsThem()
    {
        // No log on DE1 holds them today; built from n2n_smoke.py's print statement (star :.4f, speckle :.4e).
        TrainerLog.TryParseStep("  step   1400/20000  loss 0.00012  star 0.0312  speckle 2.1000e-05   33.3 tiles/s  elapsed  14.0 min", out var step).ShouldBeTrue();

        step.Terms.Select(t => (t.Name, t.Value)).ShouldBe([("star", 0.0312), ("speckle", 2.1e-05)]);
    }

    [Fact]
    public void APrefixedLineIsMatchedWhereverTheStepSits()
    {
        TrainerLog.TryParseStep(ChainCopy, out var chain).ShouldBeTrue();
        chain.Step.ShouldBe(6000);
        chain.Terms.Select(t => t.Name).ShouldBe(["under", "coarse"]);

        TrainerLog.TryParseStep(AzureWatch, out var azure).ShouldBeTrue();
        azure.Step.ShouldBe(5200);
        azure.Steps.ShouldBe(224500);
        azure.Loss.ShouldBe(0.00001);
        azure.Terms.ShouldBeEmpty();
        azure.ElapsedMinutes.ShouldBe(17.3);
    }

    [Theory]
    [InlineData("  stopped at step 3400: the held-out objective's best was 1.234567e-05 at step 3000")]
    [InlineData("  steps per regime: synth=4000  half=2000")]
    [InlineData("init from r13/r13_s0.pt: the model begins at those weights; optimiser, schedule and plateau are fresh")]
    [InlineData("  peak GPU memory: 1.96 GiB allocated, 2.86 GiB reserved")]
    [InlineData("12-19 18:14 train: start")]
    public void OtherLinesAreNotStepLines(string line) => TrainerLog.TryParseStep(line, out _).ShouldBeFalse();

    [Fact]
    public void AHeldOutLineBeforeThePlateauWindowFillsHasAnInfiniteBest()
    {
        TrainerLog.TryParseHeldOut(HeldOutInf, out var held).ShouldBeTrue();

        held.Step.ShouldBe(500);
        held.HeldOut.ShouldBe(1.348292e-03);
        held.Window.ShouldBe(1.348292e-03);
        double.IsPositiveInfinity(held.Best).ShouldBeTrue();
        held.BestStep.ShouldBe(0);
        held.Rate.ShouldBe("2.00e-04");
        held.Note.ShouldBe("");
    }

    [Fact]
    public void AHeldOutLineCarriesTheSchedulesNote()
    {
        TrainerLog.TryParseHeldOut(HeldOutPlateau, out var held).ShouldBeTrue();

        held.Step.ShouldBe(11000);
        held.Best.ShouldBe(1.906547e-05);
        held.BestStep.ShouldBe(9000);
        held.Rate.ShouldBe("2.00e-04");
        held.Note.ShouldBe("plateau: rate halved to 1.00e-04 (1/4)");
    }

    [Fact]
    public void AGroupWithItsOwnRateStaysInTheRateNotTheNote()
    {
        // n2n_smoke.py's rates_text: "<trunk> (<group> <rate>, ...)" when a group (the catalogue stem) has a rate of its own.
        const string line = "  val    1000   held-out 1.234567e-04   window 1.198765e-04   best 1.198765e-04 at 1000   lr 5.00e-05 (catalogue 1.00e-03)   plateau: rate halved to 2.50e-05 (catalogue 5.00e-04) (1/3)";

        TrainerLog.TryParseHeldOut(line, out var held).ShouldBeTrue();

        held.Rate.ShouldBe("5.00e-05 (catalogue 1.00e-03)");
        held.Note.ShouldBe("plateau: rate halved to 2.50e-05 (catalogue 5.00e-04) (1/3)");
    }

    [Fact]
    public void ADivergedHeldOutReadsAsNotANumber()
    {
        TrainerLog.TryParseHeldOut("  val    2000   held-out nan   window nan   best 1.000000e-04 at 1500   lr 1.00e-04   ", out var held).ShouldBeTrue();

        double.IsNaN(held.HeldOut).ShouldBeTrue();
        held.Best.ShouldBe(1e-04);
    }

    [Theory]
    [InlineData("  val    1000   held-out main 1.021738e-04   extra 2.000000e-04   combined 1.100000e-04 (0.838 / 0.162), the schedule reads combined")]
    [InlineData("  val    1000   held-out as mono 1.021738e-04   (the main cache's held-out cells shown as a mono frame is run; logged, the schedule does not read it)")]
    [InlineData("  val    1000   held-out with blank planes 1.021738e-04   (the main cache's held-out cells fed blank catalogue planes, as an unsolved frame is; logged, the schedule does not read it)")]
    [InlineData("  clip   1000   clipped 3 of the last 500 steps, median gradient norm 1.234e-01, largest 3.456e-01")]
    [InlineData("an interval 500 held-out 1.0e-04 window 1.0e-04 best 1.0e-04 at 500 lr 1e-3")]
    public void OtherValLinesAreNotHeldOutLines(string line) => TrainerLog.TryParseHeldOut(line, out _).ShouldBeFalse();

    [Theory]
    [InlineData("inf", double.PositiveInfinity)]
    [InlineData("-inf", double.NegativeInfinity)]
    [InlineData("1.348292e-03", 1.348292e-03)]
    [InlineData("0.00010", 0.0001)]
    [InlineData("+0.03", 0.03)]
    public void PythonFloatsParse(string text, double expected)
    {
        TrainerLog.TryParsePythonFloat(text, out var value).ShouldBeTrue();
        value.ShouldBe(expected);
    }

    [Fact]
    public void PythonNanParses()
    {
        TrainerLog.TryParsePythonFloat("nan", out var value).ShouldBeTrue();
        double.IsNaN(value).ShouldBeTrue();
        TrainerLog.TryParsePythonFloat("main", out _).ShouldBeFalse();
    }

    [Fact]
    public void ALogIsRecognisedByAStepLineInItsTail()
    {
        TrainerLog.HasStepLine(Encoding.UTF8.GetBytes("header\r\n" + E16bStep + "\r\n  peak GPU memory: 1.96 GiB allocated\r\n")).ShouldBeTrue();
        TrainerLog.HasStepLine(Encoding.UTF8.GetBytes("12-19 18:13 mask: exit 0 | MASK READY\r\n12-19 18:14 smoke: start\r\n")).ShouldBeFalse();
    }

    [Fact]
    public void ALogReadAsItGrowsKeepsOnlyWholeLinesAndItsOffset()
    {
        var path = Path.Combine(_temp.Create("tlog").FullName, "r26k_s0.train.log");
        File.WriteAllText(path, "device cuda, U-Net base=48\r\n  step    200/6000  loss 0.00264  under 1.1101e+01 on 93.2 % of the pixels  coarse 4.3002e-04   20.6 tiles/s  elapsed   1.3 min\r\n  step    400/6000  loss 0.000");

        var first = TrainerLog.ReadMore(TrainerLogState.Empty, path);

        first.Steps.Select(s => s.Step).ShouldBe([200]);
        first.Offset.ShouldBe(Encoding.UTF8.GetByteCount("device cuda, U-Net base=48\r\n  step    200/6000  loss 0.00264  under 1.1101e+01 on 93.2 % of the pixels  coarse 4.3002e-04   20.6 tiles/s  elapsed   1.3 min\r\n"));

        File.AppendAllText(path, "73  under 3.5744e+00 on 93.0 % of the pixels  coarse 9.6956e-05   20.7 tiles/s  elapsed   2.6 min\r\n  val    500   held-out 1.0e-04   window 1.0e-04   best inf at 0   lr 1.00e-03   \r\n");
        var second = TrainerLog.ReadMore(first, path);

        second.Steps.Select(s => (s.Step, s.Loss)).ShouldBe([(200, 0.00264), (400, 0.00073)]);
        second.HeldOut.Single().Step.ShouldBe(500);
        TrainerLog.ReadMore(second, path).ShouldBeSameAs(second, "nothing new is the same state");
    }

    [Fact]
    public void ALineEndedByABareCarriageReturnIsAWholeLine()
    {
        var state = TrainerLog.Append(TrainerLogState.Empty, "  step    200/6000  loss 0.1   1.0 tiles/s  elapsed   1.0 min\r  step    400/6000  loss 0.2   1.0 tiles/s  elapsed   2.0 min\n");

        state.Steps.Select(s => s.Step).ShouldBe([200, 400]);
    }

    [Fact]
    public void AFileThatShrankIsReadFromTheStartAgain()
    {
        var path = Path.Combine(_temp.Create("tlog").FullName, "x.log");
        File.WriteAllText(path, E16bStep + "\r\n  step    400/60000  loss 0.00098   54.6 tiles/s  elapsed   1.0 min\r\n");
        var before = TrainerLog.ReadMore(TrainerLogState.Empty, path);
        before.Steps.Length.ShouldBe(2);

        using (var stream = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite))
        {
            var bytes = Encoding.UTF8.GetBytes("  step    200/100  loss 0.5   9.0 tiles/s  elapsed   0.1 min\r\n");
            stream.Write(bytes);
        }
        var after = TrainerLog.ReadMore(before, path);

        after.Steps.Select(s => (s.Step, s.Steps)).ShouldBe([(200, 100)]);
        after.Segments.ShouldBe(1);
    }

    [Fact]
    public void AFileRewrittenInPlaceThatGrewPastTheOldOffsetIsReadFromTheStartAgain()
    {
        var path = Path.Combine(_temp.Create("tlog").FullName, "x.log");
        File.WriteAllText(path, E16bStep + "\r\n  step    400/60000  loss 0.00098   54.6 tiles/s  elapsed   1.0 min\r\n");
        var before = TrainerLog.ReadMore(TrainerLogState.Empty, path);
        before.Steps.Length.ShouldBe(2);

        // A relaunch with `>`: same file (same creation time), new content, already longer than the offset kept.
        var lines = Enumerable.Range(1, 40).Select(i => $"  step {i * 100,6}/100000  loss 0.5   9.0 tiles/s  elapsed   0.1 min\r\n");
        using (var stream = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.Write(Encoding.UTF8.GetBytes(string.Concat(lines)));
        }
        new FileInfo(path).Length.ShouldBeGreaterThan(before.Offset);
        var after = TrainerLog.ReadMore(before, path);

        after.Steps.Length.ShouldBe(40);
        after.Steps[0].Step.ShouldBe(100);
        after.Segments.ShouldBe(1);
    }

    [Fact]
    public void ARelaunchWithAnIdenticalBannerThatGrewPastTheOldOffsetIsReadFromTheStartAgain()
    {
        var path = Path.Combine(_temp.Create("tlog").FullName, "x.log");
        // A banner longer than the 256-byte head window, so the head hash sees only banner in both runs.
        var banner = string.Concat(Enumerable.Range(0, 12).Select(i => $"config line {i}: same settings in both runs of this log\r\n"));
        banner.Length.ShouldBeGreaterThan(300);
        File.WriteAllText(path, banner + E16bStep + "\r\n  step    400/60000  loss 0.00098   54.6 tiles/s  elapsed   1.0 min\r\n");
        var before = TrainerLog.ReadMore(TrainerLogState.Empty, path);
        before.Steps.Length.ShouldBe(2);

        var lines = Enumerable.Range(1, 40).Select(i => $"  step {i * 100,6}/100000  loss 0.5   9.0 tiles/s  elapsed   0.1 min\r\n");
        using (var stream = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.Write(Encoding.UTF8.GetBytes(banner + string.Concat(lines)));
        }
        new FileInfo(path).Length.ShouldBeGreaterThan(before.Offset);
        var after = TrainerLog.ReadMore(before, path);

        after.Steps.Length.ShouldBe(40);
        after.Steps[0].Step.ShouldBe(100);
    }

    [Fact]
    public void AChainsCopiesOfSeveralRunsAreSegments()
    {
        // r25/kt/chain.log's three copied lines: the smoke's 40 steps, then seed 0's and seed 1's 6000.
        var state = TrainerLog.Append(TrainerLogState.Empty, string.Join("\r\n",
            "12-19 18:14 smoke c: exit 0 | 18:14 smoke r26k_s0: OK in 0 min | step     40/40  loss 0.00592  under 2.4391e+01 on 93.6 % of the pixels  coarse 1.0219e-03   19.5 tiles/s  elapsed   0.3 min",
            ChainCopy,
            "12-19 19:34 train c s1: exit 0 | 19:34 r26k_s1: OK in 40 min | step   6000/6000  loss 0.00012  under 5.5619e-01 on 92.7 % of the pixels  coarse 7.0758e-06   19.9 tiles/s  elapsed  40.2 min",
            "12-19 19:34 CHAIN DONE: score next", ""));

        state.Steps.Select(s => (s.Step, s.Segment)).ShouldBe([(40, 0), (6000, 1), (6000, 2)]);
        state.Segments.ShouldBe(3);
    }

    [Fact]
    public void AResumeContinuesItsRunAndReplacesWhatWasLoggedPastItsCheckpoint()
    {
        // The experiments root's r8baz0-batch/r8baz0.log: an Azure run moved to a new node resumes from its step 14000 checkpoint, so the
        // lines it logged after 14000 are trained again; the trainer says so before its first step line.
        var state = TrainerLog.Append(TrainerLogState.Empty, string.Join("\r\n",
            "  val   14000   held-out 5.900000e-05   window 9.000000e-05   best 5.445292e-05 at 13000   lr 2.00e-04   ",
            "  val   14500   held-out 6.151490e-05   window 9.307933e-05   best 5.445292e-05 at 13000   lr 2.00e-04   ",
            "  step  14600/480000  loss 0.00002   19.3 tiles/s  elapsed 101.1 min",
            "  step  14800/480000  loss 0.00002   19.3 tiles/s  elapsed 102.3 min",
            "2026-12-03T17:11:12+00:00 resumed on a new node from the container's resume checkpoint",
            "resumed from /mnt/batch/tasks/workitems/r8baz0/job-1/train/wd/cache/r8b_synth32twgn_s0.resume.pt after step 14000 (best 5.445292e-05 at 13000, 0 halvings, lr 2.00e-04)",
            "  step  14200/480000  loss 0.00002   19.3 tiles/s  elapsed  98.2 min",
            "  step  14400/480000  loss 0.00003   19.3 tiles/s  elapsed  99.4 min", ""));

        state.Segments.ShouldBe(1);
        state.Steps.Select(s => (s.Step, s.Segment)).ShouldBe([(14200, 0), (14400, 0)]);
        state.HeldOut.Select(h => h.Step).ShouldBe([14000]);
    }

    [Fact]
    public void AResumeThatRepeatsTheLastStepIsStillTheSameRun()
    {
        // The same log's resume after step 48000: its first step line repeats the last one logged before the move.
        var state = TrainerLog.Append(TrainerLogState.Empty, string.Join("\r\n",
            "  val   48000   held-out 1.944445e-05   window 4.312225e-05   best 2.037727e-05 at 38000   lr 2.00e-04   ",
            "  step  48000/480000  loss 0.00002   19.8 tiles/s  elapsed 322.8 min",
            "  step  48200/480000  loss 0.00001   19.8 tiles/s  elapsed 324.0 min",
            "resumed from /mnt/batch/tasks/workitems/r8baz0/job-1/train/wd/cache/r8b_synth32twgn_s0.resume.pt after step 48000 (best 2.037727e-05 at 38000, 0 halvings, lr 2.00e-04)",
            "  step  48200/480000  loss 0.00001   19.8 tiles/s  elapsed 324.0 min",
            "  step  48400/480000  loss 0.00002   19.8 tiles/s  elapsed 325.3 min", ""));

        state.Segments.ShouldBe(1);
        state.Steps.Select(s => s.Step).ShouldBe([48000, 48200, 48400]);
        state.HeldOut.Select(h => h.Step).ShouldBe([48000]);
    }

    [Fact]
    public void ARunsHeldOutLinesStayInItsSegmentAndASecondRunStartsTheNext()
    {
        var state = TrainerLog.Append(TrainerLogState.Empty, string.Join("\r\n",
            "  step    400/60000  loss 0.00098   54.6 tiles/s  elapsed   1.0 min",
            HeldOutInf,
            "  step    600/60000  loss 0.00079   51.4 tiles/s  elapsed   1.6 min",
            "  val    1000   held-out 7.613950e-04   window 1.054844e-04   best inf at 0   lr 2.00e-04   ",
            "  step   1000/60000  loss 0.00058   51.1 tiles/s  elapsed   2.6 min",
            "  step    200/60000  loss 0.00137   54.0 tiles/s  elapsed   0.5 min",
            "  val     500   held-out 2.0e-03   window 2.0e-03   best inf at 0   lr 2.00e-04   ", ""));

        state.Steps.Select(s => (s.Step, s.Segment)).ShouldBe([(400, 0), (600, 0), (1000, 0), (200, 1)]);
        state.HeldOut.Select(h => (h.Step, h.Segment)).ShouldBe([(500, 0), (1000, 0), (500, 1)]);
    }

    [Fact]
    public void ARunThatWroteLatelyAndHasNotReachedItsTotalIsLiveWithTimeLeft()
    {
        var log = TrainerLog.Append(TrainerLogState.Empty, string.Join("\r\n",
            "  step   1000/6000  loss 0.00034   20.6 tiles/s  elapsed   6.5 min",
            "  step   1200/6000  loss 0.00034   20.6 tiles/s  elapsed   7.8 min",
            "  val    1200   held-out 3.0e-04   window 3.2e-04   best 3.1e-04 at 1100   lr 1.00e-03   ", ""));
        var lastWrite = new DateTime(2026, 12, 19, 18, 22, 0, DateTimeKind.Utc);

        var summary = TrainerLog.Summarise(log, lastWrite, lastWrite.AddMinutes(2), status: null);

        summary.State.ShouldBe(TrainerRunState.Live);
        summary.Finished.ShouldBeFalse();
        summary.Last.ShouldNotBeNull().Step.ShouldBe(1200);
        summary.BestHeldOut.ShouldBe(3.1e-04);
        summary.BestHeldOutStep.ShouldBe(1100);
        // 4800 steps to go at 1.3 minutes per 200, measured between the last two lines.
        summary.MinutesLeft.ShouldNotBeNull().ShouldBe(4800 * 1.3 / 200, 1e-9);
    }

    [Fact]
    public void ARunQuietForLongerThanItsLimitHasEndedUnfinished()
    {
        var log = TrainerLog.Append(TrainerLogState.Empty, "  step   1000/6000  loss 0.00034   20.6 tiles/s  elapsed   6.5 min\r\n  step   1200/6000  loss 0.00034   20.6 tiles/s  elapsed   7.8 min\r\n");
        var lastWrite = new DateTime(2026, 12, 19, 18, 22, 0, DateTimeKind.Utc);

        TrainerLog.QuietLimit(log).ShouldBe(TimeSpan.FromMinutes(15), "three 1.3-minute intervals are under the floor");
        TrainerLog.Summarise(log, lastWrite, lastWrite.AddMinutes(14), null).State.ShouldBe(TrainerRunState.Live);

        var quiet = TrainerLog.Summarise(log, lastWrite, lastWrite.AddMinutes(16), null);
        quiet.State.ShouldBe(TrainerRunState.Ended);
        quiet.Finished.ShouldBeFalse();
        quiet.MinutesLeft.ShouldBeNull();
    }

    [Fact]
    public void ARunAtItsTotalOrPastItsEndLineOrWithADoneStatusHasEnded()
    {
        var lastWrite = new DateTime(2026, 12, 19, 18, 54, 0, DateTimeKind.Utc);
        var atTotal = TrainerLog.Append(TrainerLogState.Empty, R26kLast + "\r\n");
        var summary = TrainerLog.Summarise(atTotal, lastWrite, lastWrite, null);
        summary.State.ShouldBe(TrainerRunState.Ended);
        summary.Finished.ShouldBeTrue();

        var stopped = TrainerLog.Append(TrainerLogState.Empty, "  step   3400/6000  loss 0.00015   20.4 tiles/s  elapsed  22.3 min\r\n  stopped at step 3400: the held-out objective's best was 1.2e-05 at step 3000\r\n");
        TrainerLog.Summarise(stopped, lastWrite, lastWrite, null).State.ShouldBe(TrainerRunState.Ended);

        var running = TrainerLog.Append(TrainerLogState.Empty, "  step   3400/6000  loss 0.00015   20.4 tiles/s  elapsed  22.3 min\r\n");
        TrainerLog.Summarise(running, lastWrite, lastWrite, "done 2026-09-30T20:15:38.8608374+10:00: checked").State.ShouldBe(TrainerRunState.Ended);
        TrainerLog.Summarise(running, lastWrite, lastWrite, "failed: exit 1").State.ShouldBe(TrainerRunState.Ended);
    }

    // The rounds root's r25/kt folder after its R26k round: each seed's own log, and the lines its chain copied of them.
    private const string S1Step200 = "  step    200/6000  loss 0.00321  under 1.3432e+01 on 92.9 % of the pixels  coarse 5.2515e-04   19.9 tiles/s  elapsed   1.3 min";
    private const string S1Step400 = "  step    400/6000  loss 0.00090  under 3.4349e+00 on 92.5 % of the pixels  coarse 1.2381e-04   19.8 tiles/s  elapsed   2.7 min";
    private const string S1Step5800 = "  step   5800/6000  loss 0.00012  under 5.5979e-01 on 93.0 % of the pixels  coarse 7.2703e-06   19.9 tiles/s  elapsed  38.9 min";
    private const string S1Step6000 = "  step   6000/6000  loss 0.00012  under 5.5619e-01 on 92.7 % of the pixels  coarse 7.0758e-06   19.9 tiles/s  elapsed  40.2 min";
    private const string S0Step200 = "  step    200/6000  loss 0.00264  under 1.1101e+01 on 93.2 % of the pixels  coarse 4.3002e-04   20.6 tiles/s  elapsed   1.3 min";
    private const string S0Step6000 = "  step   6000/6000  loss 0.00010  under 4.2585e-01 on 93.2 % of the pixels  coarse 4.8603e-06   20.2 tiles/s  elapsed  39.7 min";
    private const string SmokeStep40 = "  step     40/40  loss 0.00592  under 2.4391e+01 on 93.6 % of the pixels  coarse 1.0219e-03   19.5 tiles/s  elapsed   0.3 min";

    // chain.log: the chain's summary keeps each run's last step line behind its own words.
    private const string ChainLog =
        "12-19 18:14 smoke c: exit 0 | 18:14 smoke r26k_s0: OK in 0 min | step     40/40  loss 0.00592  under 2.4391e+01 on 93.6 % of the pixels  coarse 1.0219e-03   19.5 tiles/s  elapsed   0.3 min\r\n"
        + "12-19 18:54 train c s0: exit 0 | 18:54 r26k_s0: OK in 40 min | step   6000/6000  loss 0.00010  under 4.2585e-01 on 93.2 % of the pixels  coarse 4.8603e-06   20.2 tiles/s  elapsed  39.7 min\r\n"
        + "12-19 19:34 train c s1: exit 0 | 19:34 r26k_s1: OK in 40 min | step   6000/6000  loss 0.00012  under 5.5619e-01 on 92.7 % of the pixels  coarse 7.0758e-06   19.9 tiles/s  elapsed  40.2 min\r\n";

    // train-c1.out.log: the seed's launcher keeps its last line.
    private const string TrainC1Log =
        "19:34 r26k_s1: OK in 40 min | step   6000/6000  loss 0.00012  under 5.5619e-01 on 92.7 % of the pixels  coarse 7.0758e-06   19.9 tiles/s  elapsed  40.2 min\r\n";

    private static readonly DateTime RoundEnd = new(2026, 12, 19, 6, 34, 26, DateTimeKind.Utc);

    private static TrainerLogState LogOf(params string[] lines) => TrainerLog.Append(TrainerLogState.Empty, string.Join("\r\n", lines) + "\r\n");

    [Fact]
    public void AStepLineCopiedBehindAPrefixHasTheTrainersOwnLinesKey()
    {
        TrainerLog.TryParseStep(S1Step6000, out var own).ShouldBeTrue();
        TrainerLog.TryParseStep(TrainC1Log.TrimEnd(), out var copy).ShouldBeTrue();
        TrainerLog.TryParseStep(S0Step6000, out var other).ShouldBeTrue();

        own.Key.ShouldNotBe(0UL);
        copy.Key.ShouldBe(own.Key);
        other.Key.ShouldNotBe(own.Key);
        own.Copied.ShouldBeFalse();
        copy.Copied.ShouldBeTrue();
    }

    [Fact]
    public void TheChainsCopiesFoldIntoTheRunsThatWroteThem()
    {
        var runs = new[]
        {
            TrainerLog.LinesOf(LogOf(S1Step200, S1Step400, S1Step5800, S1Step6000), "r26k_s1.train.log", RoundEnd),
            TrainerLog.LinesOf(LogOf(S0Step200, S0Step6000), "r26k_s0.train.log", RoundEnd.AddMinutes(-40)),
            TrainerLog.LinesOf(LogOf(SmokeStep40), "smoke-r26k_s0.train.log", RoundEnd.AddMinutes(-80)),
            TrainerLog.LinesOf(TrainerLog.Append(TrainerLogState.Empty, ChainLog), "chain.log", RoundEnd),
            TrainerLog.LinesOf(TrainerLog.Append(TrainerLogState.Empty, TrainC1Log), "train-c1.out.log", RoundEnd),
        }.SelectMany(r => r).ToArray();

        runs.Select(r => (r.Path, r.Segment)).ShouldBe([("r26k_s1.train.log", 0), ("r26k_s0.train.log", 0), ("smoke-r26k_s0.train.log", 0),
            ("chain.log", 0), ("chain.log", 1), ("chain.log", 2), ("train-c1.out.log", 0)]);

        var copies = TrainerLog.FindCopies(runs);

        copies[0].ShouldBeEmpty();
        copies[1].ShouldBeEmpty();
        copies[2].ShouldBeEmpty();
        copies[3].ShouldBe([2]);
        copies[4].ShouldBe([1]);
        copies[5].ShouldBe([0]);
        copies[6].ShouldBe([0]);
    }

    [Fact]
    public void ASummaryLineStaysARunWhenTheRunsOwnLogIsNotIndexed()
    {
        // Without the seeds' own logs, each line of the chain is the fullest copy there is; the launcher's copy of the
        // last one folds into the chain's, which was written later.
        var runs = new[]
        {
            TrainerLog.LinesOf(TrainerLog.Append(TrainerLogState.Empty, ChainLog), "chain.log", RoundEnd.AddSeconds(1)),
            TrainerLog.LinesOf(TrainerLog.Append(TrainerLogState.Empty, TrainC1Log), "train-c1.out.log", RoundEnd),
        }.SelectMany(r => r).ToArray();

        var copies = TrainerLog.FindCopies(runs);

        copies[0].ShouldBeEmpty();
        copies[1].ShouldBeEmpty();
        copies[2].ShouldBeEmpty();
        copies[3].ShouldBe([2]);
    }

    [Fact]
    public void EveryLineCopiedBehindAPrefixIsTheCopyOfTheTrainersLogThoughWrittenLater()
    {
        var own = TrainerLog.LinesOf(LogOf(S1Step200, S1Step400, S1Step5800, S1Step6000), "r26k_s1.train.log", RoundEnd);
        var watched = TrainerLog.LinesOf(LogOf(
            "12-19 18:55 watch s1 | " + S1Step200.Trim(), "12-19 18:56 watch s1 | " + S1Step400.Trim(),
            "12-19 19:33 watch s1 | " + S1Step5800.Trim(), "12-19 19:34 watch s1 | " + S1Step6000.Trim()), "watch.log", RoundEnd.AddMinutes(1));

        var copies = TrainerLog.FindCopies([.. watched, .. own]);

        copies[0].ShouldBe([1]);
        copies[1].ShouldBeEmpty();
    }

    [Fact]
    public void ALogCopiedWholeToAnotherFolderIsOneRunTheLaterWritten()
    {
        var first = TrainerLog.LinesOf(LogOf(S1Step200, S1Step400, S1Step5800, S1Step6000), "a/r26k_s1.train.log", RoundEnd);
        var second = TrainerLog.LinesOf(LogOf(S1Step200, S1Step400, S1Step5800, S1Step6000), "b/r26k_s1.train.log", RoundEnd.AddHours(1));

        var copies = TrainerLog.FindCopies([.. first, .. second]);

        copies[0].ShouldBe([1]);
        copies[1].ShouldBeEmpty();
    }

    [Fact]
    public void RunsThatShareSomeLinesButNotAllAreBothKept()
    {
        // The second log has a line the first does not: it is a run of its own, though it shares two lines.
        var full = TrainerLog.LinesOf(LogOf(S1Step200, S1Step400, S1Step5800, S1Step6000), "r26k_s1.train.log", RoundEnd);
        var other = TrainerLog.LinesOf(LogOf(S1Step200, S1Step400,
            "  step    600/6000  loss 0.00051  under 2.0000e+00 on 92.6 % of the pixels  coarse 8.0000e-05   19.9 tiles/s  elapsed   4.0 min"), "other.log", RoundEnd);

        var copies = TrainerLog.FindCopies([.. full, .. other]);

        copies[0].ShouldBeEmpty();
        copies[1].ShouldBeEmpty();
    }

    [Fact]
    public void ALogsEarlierRunIsSummarisedOnItsOwnAndEnded()
    {
        var chain = TrainerLog.Append(TrainerLogState.Empty, ChainLog);

        var first = TrainerLog.Summarise(chain, 0, RoundEnd, RoundEnd, status: null);

        first.Last.ShouldNotBeNull().Step.ShouldBe(40);
        first.Last.Steps.ShouldBe(40);
        first.State.ShouldBe(TrainerRunState.Ended);
        TrainerLog.Summarise(chain, 2, RoundEnd, RoundEnd, status: null).Last.ShouldNotBeNull().Loss.ShouldBe(0.00012);
    }

    // The lines a run prints about its data, as R26k, R13, E16b and an Azure run printed them; each path stands for the
    // machine's own (a root from machine-paths.json, or the Azure node's).
    [Fact]
    public void ARunsLogNamesTheCachesItReadsAndTheExportItPreparedFrom()
    {
        var log = TrainerLog.Append(TrainerLogState.Empty, string.Join("\r\n",
            "rows of S:/rounds/r25/kt/cache-short-cc: NOT checked (prepared before the stamps), the files' sizes are as stated",
            "regime: synthetic (a degraded draw against the clean target in slot 0). Note the target is a MASTER, so it carries its own 1/sqrt(N) noise and the model learns to leave that; score against a held-out half, never against this target.",
            "rows of S:/rounds/r25/kt/cache-teach: 579 cells of 579 files are the ones --prepare wrote",
            "extra cache ON: 579 training cells x 1 draw(s) of S:/rounds/r25/kt/cache-teach, 16.2% of the training draw, each regressing onto its own truth; 0 held-out cells",
            "per-pixel noise planes: 7830 (master 870, draws/subs 6960, half A 0, half B 0) from S:\\scratch\\degraded\\e16b",
            "cached 870 cells (3.50 GiB) in 0.1 min -> S:\\scratch\\n2n-e16b-ctl\\tiles.f16",
            "2026-12-03T15:05:15+00:00 command: /mnt/batch/tasks/shared/venv/bin/python n2n_smoke.py --train --cache /mnt/batch/tasks/workitems/r8baz0/job-1/train/wd/cache --extra-cache /mnt/batch/tasks/workitems/r8baz0/job-1/train/wd/clusters --synthetic --out r8b_synth32twgn_s0.pt ",
            R26kLast, ""));

        log.Facts.Caches.ShouldBe(["S:/rounds/r25/kt/cache-short-cc", "S:/rounds/r25/kt/cache-teach", "S:\\scratch\\n2n-e16b-ctl",
            "/mnt/batch/tasks/workitems/r8baz0/job-1/train/wd/cache"]);
        log.Facts.ExtraCaches.ShouldBe(["S:/rounds/r25/kt/cache-teach"]);
        log.Facts.Exports.ShouldBe(["S:\\scratch\\degraded\\e16b"]);
        log.Facts.StarPlanes.ShouldBeFalse();
    }

    [Theory]
    [InlineData("catalogue ON (--catalogue, R16): each draw's 4 catalogue planes (version 1) into a 3 x 3 stem on the first conv that starts at zero; views turn them with their tile, the grey share leaves them; 20% of the rows fed blank planes (--catalogue-blank)")]
    [InlineData("objective: drawn stars' pixels (star layer low-passed at 1 px, 5 times its noise, grown by one pixel) on ground 0.3 or brighter weighed 3 times (--ground-weight, R9a)")]
    public void ARunThatSaysItsDrawsCarryStarsIsMarked(string line)
    {
        var log = TrainerLog.Append(TrainerLogState.Empty, line + "\r\n" + R26kLast + "\r\n");

        log.Facts.StarPlanes.ShouldBeTrue();
        log.Facts.Caches.ShouldBeEmpty();
    }

    [Fact]
    public void ALogReadInPiecesKeepsWhatItsFirstLinesSaid()
    {
        var first = TrainerLog.Append(TrainerLogState.Empty, "rows of S:/rounds/r25/kt/cache-short-cc: NOT checked (prepared before the stamps), the files' sizes are as stated\r\n");
        var later = TrainerLog.Append(first, R26kLast + "\r\n");

        later.Facts.Caches.ShouldBe(["S:/rounds/r25/kt/cache-short-cc"]);
    }
}
