using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Astrometry.PlateSolve;

public interface IPlateSolverFactory : IPlateSolver
{
    IPlateSolver? SelectedPlateSolver { get; }
}

/// <summary>The solvers there are, the best first. Each is asked whether it is there only when its turn comes, so a picture that the first one solves asks no other.</summary>
/// <remarks>
/// An outside program is asked by starting it (<see cref="ExternalProcessPlateSolverBase.CheckSupportAsync"/>), and one that lives in WSL has to wait until that has started. All of them used to be asked before
/// anything was solved, so the first solution of a program waited for the slowest answer, though our own solver is always there and needs a second for the picture.
/// </remarks>
internal sealed class PlateSolverFactory(IEnumerable<IPlateSolver> solvers, ILogger<PlateSolverFactory> logger) : IPlateSolverFactory
{
    private readonly SemaphoreSlim _initSem = new SemaphoreSlim(1, 1);

    private readonly IPlateSolver[] _solvers = [.. solvers.Where(static solver => solver is not PlateSolverFactory).OrderByDescending(static solver => solver.Priority)];

    private Answers _answers = Answers.None;

    /// <summary>The question to the next of <see cref="_solvers"/> while it has no answer. Only who holds <see cref="_initSem"/> reads or writes it.</summary>
    private Task<bool>? _asking;

    /// <param name="There">The solvers that are there, the best first.</param>
    /// <param name="Asked">How many of <see cref="_solvers"/> were asked, from the best on.</param>
    private sealed record Answers(ImmutableArray<IPlateSolver> There, int Asked)
    {
        public static readonly Answers None = new([], 0);
    }

    public IPlateSolver? SelectedPlateSolver => Volatile.Read(ref _answers).There is { IsEmpty: false } there ? there[0] : null;

    public string Name => SelectedPlateSolver?.Name ?? throw new InvalidOperationException("No plate solver selected");

    public float Priority => SelectedPlateSolver?.Priority ?? throw new InvalidOperationException("No plate solver selected");

    public async ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken = default) => await ThereAsync(0, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>The solver at <paramref name="place"/> among those that are there, for which no more are asked than that takes; null where there are not so many.</summary>
    private async ValueTask<IPlateSolver?> ThereAsync(int place, CancellationToken cancellationToken)
    {
        var answers = Volatile.Read(ref _answers);
        if (place < answers.There.Length)
        {
            return answers.There[place];
        }

        using var @lock = await _initSem.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

        answers = Volatile.Read(ref _answers);
        while (place >= answers.There.Length && answers.Asked < _solvers.Length)
        {
            var solver = _solvers[answers.Asked];
            // The question is not asked under the caller's token. A caller's budget can be shorter than the start of a program (a rung of polar alignment has seconds, a WSL
            // that hangs takes ProbeTimeout to be given up), and a question cut short leaves no answer, so every call would ask anew and wait out its budget again. The
            // caller only stops waiting; the question ends by itself, and the next caller takes it up.
            var asking = _asking ??= solver.CheckSupportAsync(CancellationToken.None).AsTask();
            bool isThere;
            try
            {
                isThere = await asking.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch when (asking.IsFaulted || asking.IsCanceled)
            {
                _asking = null;
                throw;
            }
            _asking = null;
            answers = new Answers(isThere ? answers.There.Add(solver) : answers.There, answers.Asked + 1);
            Volatile.Write(ref _answers, answers);
        }
        if (place < answers.There.Length)
        {
            return answers.There[place];
        }
        if (answers.There.IsEmpty)
        {
            // Not one: they are asked again the next time, when one may have been installed.
            Volatile.Write(ref _answers, Answers.None);
        }
        return null;
    }

    public async Task<PlateSolveResult> SolveFileAsync(string fitsFile, ImageDim? imageDim = null, float range = 0.03F, WCS? searchOrigin = null, double? searchRadius = null, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("PlateSolve file: {File}, imageDim={ImageDim}, searchOrigin={SearchOrigin}, searchRadius={SearchRadius}",
            fitsFile, imageDim, searchOrigin, searchRadius);

        var attempts = new List<string>();
        for (var place = 0; await ThereAsync(place, cancellationToken).ConfigureAwait(false) is { } solver; place++)
        {
            try
            {
                logger.LogDebug("Trying solver: {SolverName} (priority={Priority})", solver.Name, solver.Priority);
                var result = await solver.SolveFileAsync(fitsFile, imageDim, range, searchOrigin, searchRadius, cancellationToken);
                if (result.Solution is not null)
                {
                    logger.LogInformation("Solved by {SolverName} in {Elapsed}ms: RA={RA:F4}h Dec={Dec:F2}°",
                        solver.Name, result.Elapsed.TotalMilliseconds, result.Solution.Value.CenterRA, result.Solution.Value.CenterDec);
                    return result;
                }
                else
                {
                    attempts.Add($"{solver.Name}: no solution");
                    logger.LogDebug("Solver {SolverName} returned no solution", solver.Name);
                }
            }
            // Catch anything a solver can throw, not just PlateSolverException. The point of this loop
            // is fallback, and it only delivers that if ONE solver's failure cannot end it: an
            // IOException out of a FITS parse used to escape here and abort the chain, so a later
            // solver that could have handled the file was never asked. A cancellation is different --
            // it is the caller's decision, not a solver's failure -- so it still propagates.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                attempts.Add($"{solver.Name}: {Summarise(ex.Message)}");
                logger.LogDebug(ex, "Solver {SolverName} failed", solver.Name);
            }
        }

        // ONE warning naming every solver and what it said. The per-solver lines above are Debug, which
        // is right for detail, but it left a failed solve with no record at all at the default level --
        // while a SUCCESSFUL one logged at Information. That asymmetry is backwards: failure is exactly
        // when the reason is wanted, and a status string in the UI is gone by the time anyone looks.
        logger.LogWarning("No plate solver could solve the image. Tried: {Attempts}", string.Join(" | ", attempts));
        throw new PlateSolverException("No plate solver could solve the image");
    }

    public async Task<PlateSolveResult> SolveImageAsync(Image image, ImageDim? imageDim = null, float range = 0.03F, WCS? searchOrigin = null, double? searchRadius = null, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("PlateSolve image: {Width}x{Height}, imageDim={ImageDim}, searchOrigin={SearchOrigin}, searchRadius={SearchRadius}",
            image.Width, image.Height, imageDim, searchOrigin, searchRadius);

        var attempts = new List<string>();
        for (var place = 0; await ThereAsync(place, cancellationToken).ConfigureAwait(false) is { } solver; place++)
        {
            try
            {
                logger.LogDebug("Trying solver: {SolverName} (priority={Priority})", solver.Name, solver.Priority);
                var result = await solver.SolveImageAsync(image, imageDim, range, searchOrigin, searchRadius, cancellationToken);
                if (result.Solution is not null)
                {
                    logger.LogInformation("Solved by {SolverName} in {Elapsed}ms: RA={RA:F4}h Dec={Dec:F2}°",
                        solver.Name, result.Elapsed.TotalMilliseconds, result.Solution.Value.CenterRA, result.Solution.Value.CenterDec);
                    return result;
                }
                else
                {
                    attempts.Add($"{solver.Name}: no solution");
                    logger.LogDebug("Solver {SolverName} returned no solution", solver.Name);
                }
            }
            // Catch anything a solver can throw, not just PlateSolverException. The point of this loop
            // is fallback, and it only delivers that if ONE solver's failure cannot end it: an
            // IOException out of a FITS parse used to escape here and abort the chain, so a later
            // solver that could have handled the file was never asked. A cancellation is different --
            // it is the caller's decision, not a solver's failure -- so it still propagates.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                attempts.Add($"{solver.Name}: {Summarise(ex.Message)}");
                logger.LogDebug(ex, "Solver {SolverName} failed", solver.Name);
            }
        }

        // ONE warning naming every solver and what it said. The per-solver lines above are Debug, which
        // is right for detail, but it left a failed solve with no record at all at the default level --
        // while a SUCCESSFUL one logged at Information. That asymmetry is backwards: failure is exactly
        // when the reason is wanted, and a status string in the UI is gone by the time anyone looks.
        logger.LogWarning("No plate solver could solve the image. Tried: {Attempts}", string.Join(" | ", attempts));
        throw new PlateSolverException("No plate solver could solve the image");
    }

    /// <summary>Keeps one solver's failure readable in a joined summary line.</summary>
    private static string Summarise(string message)
    {
        var firstLine = message.AsSpan();
        var newline = firstLine.IndexOfAny('\r', '\n');
        if (newline >= 0)
        {
            firstLine = firstLine[..newline];
        }
        return firstLine.Length > 200 ? string.Concat(firstLine[..200], "...") : firstLine.ToString();
    }
}
