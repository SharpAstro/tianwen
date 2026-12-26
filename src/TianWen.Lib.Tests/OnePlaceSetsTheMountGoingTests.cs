using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: a run's mount is sent out, and set to track, in one place, <c>Session.Goto.cs</c>, which asks first whether the mount has ended the run. A limit acts once, so
/// nothing stops a mount that is sent out, or set to track, after it. The question was asked by each caller for itself, and five of them had left it out, every
/// one after a wait in which a limit can act (#2912).
/// <para>
/// What it reads: every <c>Session.*.cs</c> under <c>src/TianWen.Lib/Sequencing</c>, with the comments blanked. A call that sets a mount going, or that waits for a
/// slew of it, is a hit in any file but its own. The timed moves of a mount without goto stay with their routine: <c>Session.Goto.cs</c> starts it for the observation
/// loop's pointing, and centring and the meridian flip start theirs themselves, so this guard says nothing about those. Parking and
/// switching the tracking off are not looked at: the end of a run and a limit do both.
/// </para>
/// </summary>
public class OnePlaceSetsTheMountGoingTests
{
    private const string TheOnePlace = "Session.Goto.cs";

    private static readonly (string Home, Regex Call)[] Rules =
    [
        (TheOnePlace, new(@"\.\s*(BeginSlew\w*|WaitForSlewCompleteAsync|WaitWhileSlewingAsync|EnsureTrackingAsync|FindHomeAsync|SetSideOfPierAsync)\b", RegexOptions.NonBacktracking)),
        (TheOnePlace, new(@"\.\s*SetTrackingAsync\s*\(\s*(tracking\s*:\s*)?[^f\s]", RegexOptions.NonBacktracking)),
        ("Session.SlewLess.cs", new(@"\.\s*MoveAxisAsync\b", RegexOptions.NonBacktracking)),
    ];

    /// <summary>The calls in <paramref name="code"/> that do not belong into <paramref name="file"/>, as file:line and the call.</summary>
    internal static string[] FindStrays(string file, string code)
        => [.. Rules.Where(rule => rule.Home != file)
            .SelectMany(rule => rule.Call.Matches(code))
            .Select(m => $"{file}:{code.AsSpan(0, m.Index).Count('\n') + 1} {m.Value}")];

    [Fact]
    [Trait("Category", "Invariant")]
    public void ARunsMountIsSetGoingInOnePlace()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var sources = FileEnumeration.EnumerateFiles(Path.Combine(root, "TianWen.Lib", "Sequencing"), ".cs", recursive: false)
            .Select(path => (File: Path.GetFileName(path), Path: path))
            .Where(f => f.File.StartsWith("Session.", StringComparison.Ordinal))
            .Select(f => (f.File, Code: NoWallClockDeadlineTests.BlankComments(File.ReadAllText(f.Path))))
            .ToArray();
        sources.Length.ShouldBeGreaterThan(10, "the session's sources were found");

        sources.SelectMany(s => FindStrays(s.File, s.Code)).ShouldBeEmpty(
            "a goto of a run is one of Session.Goto.cs, and its tracking is switched on by EnsureMountTracksAsync: both ask whether the mount has ended the run");
        // The files the rules name still hold what they are named for.
        foreach (var home in Rules.Select(rule => rule.Home).Distinct())
        {
            Rules.Where(rule => rule.Home == home).Any(rule => rule.Call.IsMatch(sources.Single(s => s.File == home).Code)).ShouldBeTrue(home);
        }
    }

    [Theory]
    [InlineData("Session.Imaging.cs", "ct => mount.Driver.BeginSlewToTargetAsync(target, 10, ct)", true)]
    [InlineData("Session.Focus.cs", "await CatchAsync(mount.Driver.FindHomeAsync, ct)", true)]
    [InlineData("Session.Imaging.cs", "ct => mount.Driver.WaitForSlewCompleteAsync(PollDeviceStatesAsync, ct)", true)]
    [InlineData("Session.Imaging.cs", "ct => mount.Driver.WaitWhileSlewingAsync(PollDeviceStatesAsync, ct)", true)]
    [InlineData("Session.Lifecycle.cs", "mount.EnsureTrackingAsync(cancellationToken: ct)", true)]
    [InlineData("Session.Lifecycle.cs", "mount.SetTrackingAsync(true, ct)", true)]
    [InlineData("Session.Lifecycle.cs", "mount.SetTrackingAsync(wasTracking, ct)", true)]
    [InlineData("Session.Lifecycle.cs", "mount.SetTrackingAsync(false, ct)", false)]
    [InlineData("Session.Goto.cs", "mount.BeginSlewToZenithAsync(distMeridian, ct); mount.EnsureTrackingAsync(cancellationToken: ct)", false)]
    [InlineData("Session.Goto.cs", "mount.MoveAxisAsync(TelescopeAxis.Primary, rate, ct)", true)]
    [InlineData("Session.SlewLess.cs", "mount.MoveAxisAsync(TelescopeAxis.Primary, rate, ct)", false)]
    [InlineData("Session.Lifecycle.cs", "await CatchAsync(mount.Driver.ParkAsync, ct)", false)]
    public void TheMatcherSeesItsFault(string file, string code, bool isAStray)
        => FindStrays(file, code).Any().ShouldBe(isAStray);
}
