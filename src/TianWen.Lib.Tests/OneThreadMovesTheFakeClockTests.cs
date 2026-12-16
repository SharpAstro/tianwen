using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: no test sleeps on the fake clock, or advances it, in a loop of its own while it waits for a task that uses the same
/// clock (<c>while (!task.IsCompleted) { await clock.SleepAsync(...); }</c>). It pumps through
/// <see cref="FakeTimeProviderWrapper.PumpUntilCompletedAsync"/> with <see cref="FakeTimeProviderWrapper.ExternalTimePump"/> on.
/// <para>
/// Why: such a loop and the code it waits for both move the clock. Only one thread at a time fires its timers, and an advance made
/// meanwhile on another returns without firing any, so a session got through 50 minutes of waits in 7 ms while the timer it waited for
/// had not fired (#2462; <c>docs/architecture/session-test-harness.md</c>). An <c>Advance</c> loop chooses its own step too, and with only
/// a yield between two steps it holds a core until the task is done.
/// </para>
/// </summary>
[Trait("Category", "Invariant")]
public class OneThreadMovesTheFakeClockTests
{
    private static readonly Regex MovesTheClockUntilATaskIsDone = new(
        @"while\s*\(\s*!\s*\w+\.IsCompleted\b[^{;]*\{[^{}]*\.(?:SleepAsync|Advance)\s*\(", RegexOptions.NonBacktracking);

    private static string? FindSourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src");
            if (File.Exists(Path.Combine(candidate, "TianWen.slnx")))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string[] HitsIn(string file, string text)
        => [.. MovesTheClockUntilATaskIsDone.Matches(text).Select(match => $"{file}:{text.AsSpan(0, match.Index).Count('\n') + 1}")];

    [Fact]
    public void NoTestMovesTheClockBesideTheWorkItWaitsFor()
    {
        if (FindSourceRoot() is not { } root)
        {
            Assert.Skip("the sources are not beside the test binary");
            return;
        }

        var files = Directory.EnumerateDirectories(root, "TianWen.Lib.Tests*")
            .SelectMany(project => FileEnumeration.EnumerateFiles(project, ".cs", recursive: true))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && Path.GetFileName(file) != $"{nameof(OneThreadMovesTheFakeClockTests)}.cs")
            .ToArray();
        files.Length.ShouldBeGreaterThan(100, "premise: the test projects were found");

        files.SelectMany(file => HitsIn(Path.GetRelativePath(root, file), File.ReadAllText(file))).ShouldBeEmpty(
            "a loop that sleeps on the fake clock or advances it until a task is done moves the clock beside that task. Set ExternalTimePump and use PumpUntilCompletedAsync.");
    }

    [Theory]
    [InlineData("while (!run.IsCompleted && !ct.IsCancellationRequested)\n{\n    await clock.SleepAsync(TimeSpan.FromSeconds(1), ct);\n    await Task.Delay(10, ct);\n}", 1)]
    [InlineData("while (!home.IsCompleted)\n{\n    clock.Advance(TimeSpan.FromSeconds(1));\n    await Task.Yield();\n}", 1)]
    [InlineData("while (!run.IsCompleted) { await Task.Delay(10, ct); }", 0)]
    [InlineData("while (await focuser.GetIsMovingAsync(ct)) { await clock.SleepAsync(TimeSpan.FromSeconds(1), ct); }", 0)]
    public void TheGuardSeesTheLoopAndNothingElse(string code, int hits) => HitsIn("a.cs", code).Length.ShouldBe(hits);
}
