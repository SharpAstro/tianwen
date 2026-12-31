using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// To ask whether an outside solver is there takes the start of a program, seconds where that lives in WSL. So a solver is asked only when its turn comes, and a picture that the best one solves waits for no other.
/// </summary>
public class PlateSolverFactoryTests
{
    [Fact(Timeout = 10_000)]
    public async Task WhereTheBestSolverSolvesNoOtherIsAsked()
    {
        var (best, slow) = (new Solver("best", 0.9f), new Solver("slow", 0.5f) { Answer = new TaskCompletionSource<bool>().Task });
        var factory = Of(slow, best);

        (await factory.CheckSupportAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
        (await factory.SolveFileAsync("a.fits", cancellationToken: TestContext.Current.CancellationToken)).Solution.ShouldNotBeNull();

        factory.SelectedPlateSolver.ShouldBe(best);
        (best.TimesAsked, best.Pictures).ShouldBe((1, 1));
        slow.TimesAsked.ShouldBe(0);
    }

    /// <summary>In the order of their priorities, whatever order they are registered in, past those that are not there, and each once however many pictures there are.</summary>
    [Fact]
    public async Task WhereItFindsNothingTheNextOnesFollow()
    {
        var order = new List<string>();
        var (first, missing, second, last) = (new Solver("first", 0.9f, order) { Solves = false }, new Solver("missing", 0.8f, order) { Answer = Task.FromResult(false) },
            new Solver("second", 0.7f, order), new Solver("last", 0.1f, order));
        var factory = Of(last, second, missing, first);

        for (var picture = 0; picture < 2; picture++)
        {
            (await factory.SolveFileAsync("a.fits", cancellationToken: TestContext.Current.CancellationToken)).Solution.ShouldNotBeNull();
        }

        order.ShouldBe(["first asked", "first solves", "missing asked", "second asked", "second solves", "first solves", "second solves"]);
        factory.SelectedPlateSolver.ShouldBe(first);
    }

    /// <summary>One may be installed while the program runs.</summary>
    [Fact]
    public async Task WhereNoneIsThereTheyAreAskedAgainTheNextTime()
    {
        var solver = new Solver("installed later", 0.9f) { Answer = Task.FromResult(false) };
        var factory = Of(solver);

        (await factory.CheckSupportAsync(TestContext.Current.CancellationToken)).ShouldBeFalse();
        factory.SelectedPlateSolver.ShouldBeNull();
        await Should.ThrowAsync<PlateSolverException>(() => factory.SolveFileAsync("a.fits", cancellationToken: TestContext.Current.CancellationToken));

        solver.Answer = Task.FromResult(true);
        (await factory.SolveFileAsync("a.fits", cancellationToken: TestContext.Current.CancellationToken)).Solution.ShouldNotBeNull();
        (solver.TimesAsked, solver.Pictures).ShouldBe((3, 1));
    }

    [Fact(Timeout = 10_000)]
    public async Task PicturesSolvedAtTheSameTimeAskASolverOnce()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var solver = new Solver("slow to answer", 0.9f) { Answer = answer.Task };
        var factory = Of(solver);

        var pictures = Enumerable.Range(0, 4).Select(_ => factory.SolveFileAsync("a.fits", cancellationToken: TestContext.Current.CancellationToken)).ToArray();
        answer.SetResult(true);
        await Task.WhenAll(pictures);

        (solver.TimesAsked, solver.Pictures).ShouldBe((1, 4));
    }

    /// <summary>A budget shorter than a program's start must not have it started again by every picture.</summary>
    [Fact(Timeout = 10_000)]
    public async Task WhereACallerStopsWaitingForAnAnswerTheNextOneTakesItUp()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (best, slow) = (new Solver("best", 0.9f) { Solves = false }, new Solver("slow", 0.5f) { Answer = answer.Task });
        var factory = Of(best, slow);
        using var budget = new CancellationTokenSource();

        var first = factory.SolveFileAsync("a.fits", cancellationToken: budget.Token);
        await budget.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => first);

        var second = factory.SolveFileAsync("a.fits", cancellationToken: TestContext.Current.CancellationToken);
        answer.SetResult(true);

        (await second).Solution.ShouldNotBeNull();
        (slow.TimesAsked, slow.Pictures).ShouldBe((1, 1));
    }

    private static PlateSolverFactory Of(params IPlateSolver[] solvers) => new(solvers, NullLogger<PlateSolverFactory>.Instance);

    private sealed class Solver(string name, float priority, List<string>? order = null) : IPlateSolver
    {
        private int _timesAsked, _pictures;

        public string Name => name;

        public float Priority => priority;

        public Task<bool> Answer { get; set; } = Task.FromResult(true);

        public bool Solves { get; init; } = true;

        public int TimesAsked => _timesAsked;

        public int Pictures => _pictures;

        public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _timesAsked);
            order?.Add($"{name} asked");
            return new ValueTask<bool>(Answer.WaitAsync(cancellationToken));
        }

        public Task<PlateSolveResult> SolveFileAsync(string fitsFile, ImageDim? imageDim = null, float range = IPlateSolver.DefaultRange, WCS? searchOrigin = null, double? searchRadius = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _pictures);
            order?.Add($"{name} solves");
            return Task.FromResult(new PlateSolveResult(Solves ? new WCS(1.0, 2.0) : null, TimeSpan.Zero));
        }
    }
}
