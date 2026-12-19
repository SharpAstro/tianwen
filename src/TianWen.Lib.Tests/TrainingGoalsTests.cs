using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging.Dataset.Training;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="TrainingGoals"/> against what DE1's files held on 2026-12-19: cache meta.json fields, draw-minus-truth tails
/// measured on 45 caches, the degradation rows' modes, score_whole.py's scorecard and a launcher's command file. Paths stand
/// for the machine's own.
/// </summary>
public sealed class TrainingGoalsTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void ACacheWithCataloguePlanesIsAStarRemoversByItsMeta()
    {
        var meta = Json("""{ "cells": 747, "slots": 11, "injected": true, "has_subs": true, "draws": 4, "psf01_labels": 0, "kernel_labels": 0, "catalogue_version": 1, "catalogue_draws": 4 }""");

        TrainingGoals.FromCacheMeta(meta).ShouldNotBeNull().Goal.ShouldBe(TrainingGoal.StarRemoval);
    }

    [Fact]
    public void ACacheWithBlurLabelsIsADeconvolversByItsMeta()
    {
        var meta = Json("""{ "cells": 200, "slots": 11, "injected": true, "has_subs": true, "draws": 4, "psf01_labels": 800, "kernel_labels": 0 }""");

        TrainingGoals.FromCacheMeta(meta).ShouldNotBeNull().Goal.ShouldBe(TrainingGoal.Deconvolution);
    }

    [Fact]
    public void ACacheOfRealSubsIsADenoisersByItsMeta()
    {
        // n2n-e16b-evalb: real subs of the session against their master, the noise-to-noise regime.
        var meta = Json("""{ "cells": 240, "slots": 11, "injected": false, "has_subs": true, "draws": 8, "psf01_labels": 0, "kernel_labels": 0 }""");

        TrainingGoals.FromCacheMeta(meta).ShouldNotBeNull().Goal.ShouldBe(TrainingGoal.Denoise);
    }

    [Fact]
    public void AnInjectedCacheWithNeitherIsLeftToItsData()
    {
        // fix-denoise-top/check/cache-tiny and r2-synth32 both read like this; only their draws tell them apart.
        var meta = Json("""{ "cells": 22, "slots": 11, "injected": true, "has_subs": true, "draws": 8, "psf01_labels": 0, "kernel_labels": 0, "bake": null }""");

        TrainingGoals.FromCacheMeta(meta).ShouldBeNull();
    }

    [Theory]
    // Shares measured on DE1's caches (8 cells x up to 2 draws each, 5 robust sigma): the star removers' lowest, a typical one,
    // the one with most pixels far below, and the injected denoisers.
    [InlineData(0.0173, 6.36e-7, TrainingGoal.StarRemoval)]   // r15/fake-cache
    [InlineData(0.206, 3.24e-3, TrainingGoal.StarRemoval)]    // r25/kt/cache-short-cc
    [InlineData(0.162, 1.33e-2, TrainingGoal.StarRemoval)]    // r4j-check/extra
    [InlineData(0, 2.16e-5, TrainingGoal.Denoise)]            // fix-denoise-top/check/cache-tiny
    [InlineData(9.22e-6, 1.67e-4, TrainingGoal.Denoise)]      // n2n-e18-arm
    [InlineData(1e-4, 5e-3, TrainingGoal.Unknown)]            // far below without far above: a blur reads like this, unmeasured
    [InlineData(4e-3, 1e-4, TrainingGoal.Unknown)]            // between the two: no call
    public void DrawMinusTruthDecidesBetweenStarsAndNoise(double above, double below, TrainingGoal goal)
    {
        const long count = 10_000_000;
        var tails = new DifferenceTails((long)Math.Round(above * count), (long)Math.Round(below * count), count);

        TrainingGoals.FromTails(tails).Goal.ShouldBe(goal);
    }

    [Fact]
    public void TheTailsCountPixelsFiveRobustSigmasFromTheMedian()
    {
        // Noise of five levels (-0.02 to 0.02, so a robust sigma of 0.0148) on a flat truth, 1000 star pixels far above and
        // 200 pixels far below.
        const int plane = 256 * 256, channels = 3;
        var truth = new Half[plane * channels];
        var draw = new Half[plane * channels];
        for (var i = 0; i < truth.Length; i++)
        {
            truth[i] = (Half)0.2f;
            var noise = (i % 5 - 2) * 0.01f;
            // Stars on every 157th pixel up to 156,843; the dark pixels every 101st from 157,007, past the last star.
            var extra = i % 157 == 0 && i / 157 < 1000 ? 0.5f : i >= 157_007 && (i - 157_007) % 101 == 0 && (i - 157_007) / 101 < 200 ? -0.15f : 0f;
            draw[i] = (Half)(0.2f + noise + extra);
        }

        var tails = TrainingGoals.MeasureTails(draw, truth);

        tails.Count.ShouldBe(plane * channels);
        tails.Above.ShouldBe(1000);
        tails.Below.ShouldBe(200);
    }

    [Fact]
    public void ADrawClippedAtBlackOverMostlyBlackTruthIsNotReadAsStars()
    {
        // 60 % of the pixels are exactly 0 apart (a zero MAD); the rest carry bounded positive noise, as a clipped draw does.
        var truth = new Half[100_000];
        var draw = new Half[truth.Length];
        for (var i = 0; i < draw.Length; i++)
        {
            draw[i] = i % 5 < 3 ? (Half)0f : (Half)(0.01f * (i % 5 - 1));
        }

        var tails = TrainingGoals.MeasureTails(draw, truth);

        tails.Above.ShouldBe(0);
        TrainingGoals.FromTails(tails).Goal.ShouldBe(TrainingGoal.Denoise);
    }

    [Fact]
    public void NoiseFreeStarDrawsStillReadAsStarsWhenTheMadIsZero()
    {
        // Injected stars and no sub noise: the draw equals its truth away from the stars, so the MAD is 0 and the mean deviation
        // (which includes the stars) sets the reach. 64 round stars, peak 0.5, sigma 1.5 px, on a 0.1 sky: about 12 % of the
        // pixels differ, the reach is about 0.05, so the faint wings drop out but the cores (about 3 % of the pixels) do not.
        const int Size = 256;
        var truth = new Half[3 * Size * Size];
        var draw = new Half[truth.Length];
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var dy = y % 32 - 16;
                    var dx = x % 32 - 16;
                    var star = 0.5f * MathF.Exp(-(dx * dx + dy * dy) / (2f * 1.5f * 1.5f));
                    var i = (c * Size + y) * Size + x;
                    truth[i] = (Half)0.1f;
                    draw[i] = (Half)(0.1f + (star >= 1e-4f ? star : 0f));
                }
            }
        }

        var tails = TrainingGoals.MeasureTails(draw, truth);

        tails.Below.ShouldBe(0);
        ((double)tails.Above / tails.Count).ShouldBeGreaterThan(0.02);
        TrainingGoals.FromTails(tails).Goal.ShouldBe(TrainingGoal.StarRemoval);
    }

    [Fact]
    public void AnExtraCacheOfAnotherGoalDoesNotOutvoteTheMainCache()
    {
        // The trainer logs "rows of <extra cache>:" too, so the extra cache is in Caches as well as in ExtraCaches.
        var facts = new TrainerRunFacts(["S:/main", "S:/extra"], [], ["S:/extra"], StarPlanes: false);

        TrainingGoals.ForRun(facts, [], c => c == "S:/main" ? Noise : Star, _ => null).Goal.ShouldBe(TrainingGoal.Denoise);
    }

    [Fact]
    public void EveryDegradationModeOfTheExporterNamesAGoal()
    {
        foreach (var mode in Enum.GetNames<DatasetDegradationExporter.DegradationMode>())
        {
            TrainingGoals.FromDegradationModes(mode, mode).Goal.ShouldNotBe(TrainingGoal.Unknown, mode);
        }
        TrainingGoals.FromDegradationModes("Stars", "Stars").Goal.ShouldBe(TrainingGoal.StarRemoval);
        TrainingGoals.FromDegradationModes("Noise", "Noise").Goal.ShouldBe(TrainingGoal.Denoise);
        TrainingGoals.FromDegradationModes("Blur", "Blur").Goal.ShouldBe(TrainingGoal.Deconvolution);
    }

    [Fact]
    public void AnExportWhoseRowsDisagreeOrSayNothingIsUnknown()
    {
        TrainingGoals.FromDegradationModes("Stars", "Noise").Goal.ShouldBe(TrainingGoal.Unknown);
        TrainingGoals.FromDegradationModes(null, null).Goal.ShouldBe(TrainingGoal.Unknown);
    }

    [Fact]
    public void ADegradationRowsModeIsReadWhereverItSits()
    {
        // The first row of a star export, as the exporter writes it.
        var row = """{"Tile":"tiles/2025-03-07_QHY294PROC_M83_IDAS D3 LPS/x1194_y233_deg000.f16","SessionId":"2025-03-07|QHY294PROC|M83|IDAS D3 LPS","Frame":"deg000","CellX":1194,"CellY":233,"Draw":0,"Mode":"Stars","Shape":"Warped","StackedFrames":50}""";

        TrainingGoals.ModeOfDegradationRow(Encoding.UTF8.GetBytes(row)).ShouldBe("Stars");
        TrainingGoals.ModeOfDegradationRow(Encoding.UTF8.GetBytes("""{"Tile":"a","Mode":"Bl""")).ShouldBeNull();
    }

    [Fact]
    public void ScoreWholesScorecardIsAStarRemoversAndOtherScoresAreNot()
    {
        // The fast_scratch root's r25-whole/w-r25f_s0/score.json, trimmed.
        TrainingGoals.IsStarRemovalScorecard(Json("""{"andromeda": {"dark_flat": 37.2, "dark_dug": 6.0}, "tarantula": {"dark_flat": 78.2, "purity": 1.7}, "nucleus": [-3.3, -2.9, -3.5]}"""))
            .ShouldBeTrue();
        TrainingGoals.IsStarRemovalScorecard(Json("""{"psnr": 41.2, "ssim": 0.97}""")).ShouldBeFalse();
        TrainingGoals.IsStarRemovalScorecard(Json("""[1, 2]""")).ShouldBeFalse();
    }

    [Fact]
    public void ALaunchersCommandFileNamesTheCacheButNotTheExtraCache()
    {
        // r25/kt/r26k_s1.command.json, shortened.
        string[] args = ["pwsh", "-NoProfile", "-File", "gpu-run.ps1", "python", "n2n_smoke.py", "--train", "--synthetic", "--steps", "6000",
            "--extra-keep", "S:/rounds/r25/kt/teach-nostars.keep.u8", "--cache", "S:/rounds/r25/kt/cache-short-cc",
            "--extra-cache", "S:/rounds/r25/kt/cache-teach", "--catalogue", "--out", "r26k_s1.pt"];

        TrainingGoals.CachesOfCommand(args).ShouldBe(["S:/rounds/r25/kt/cache-short-cc"]);
    }

    private static readonly TrainingGoalFinding Star = new(TrainingGoal.StarRemoval, "test");
    private static readonly TrainingGoalFinding Noise = new(TrainingGoal.Denoise, "test");

    [Fact]
    public void ARunTakesItsCachesGoalFirst()
    {
        var facts = new TrainerRunFacts(["S:/c"], ["S:/e"], [], StarPlanes: false);

        var goal = TrainingGoals.ForRun(facts, [], c => c == "S:/c" ? Noise : null, e => Star);

        goal.Goal.ShouldBe(TrainingGoal.Denoise);
    }

    [Fact]
    public void ARunWithNoKnownCacheTakesItsCommandFilesThenItsExportsThenItsOwnWords()
    {
        TrainingGoals.ForRun(new TrainerRunFacts(["/mnt/x/cache"], [], [], false), ["S:/c"], c => c == "S:/c" ? Star : null, _ => null)
            .Goal.ShouldBe(TrainingGoal.StarRemoval);
        TrainingGoals.ForRun(new TrainerRunFacts([], ["S:/e"], [], false), [], _ => null, e => Noise)
            .Goal.ShouldBe(TrainingGoal.Denoise);
        TrainingGoals.ForRun(new TrainerRunFacts([], [], [], StarPlanes: true), [], _ => null, _ => null)
            .Goal.ShouldBe(TrainingGoal.StarRemoval);
        TrainingGoals.ForRun(new TrainerRunFacts([], [], ["S:/x"], false), [], c => Star, _ => null)
            .Goal.ShouldBe(TrainingGoal.StarRemoval);
        TrainingGoals.ForRun(TrainerRunFacts.Empty, [], _ => null, _ => null).Goal.ShouldBe(TrainingGoal.Unknown);
    }

    [Fact]
    public void FindingsThatDisagreeSettleNothing()
    {
        TrainingGoals.Agreeing([Star, Star, TrainingGoalFinding.Unknown("x")], "its eval sets").Goal.ShouldBe(TrainingGoal.StarRemoval);
        TrainingGoals.Agreeing([Star, Noise], "its eval sets").Goal.ShouldBe(TrainingGoal.Unknown);
        TrainingGoals.Agreeing([], "its eval sets").Goal.ShouldBe(TrainingGoal.Unknown);
    }
}
