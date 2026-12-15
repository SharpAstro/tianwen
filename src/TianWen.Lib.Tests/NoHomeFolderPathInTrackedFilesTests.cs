using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard (#2777): no tracked text file holds a home folder path with a real name in it (Windows, macOS or Linux), and the
/// scripts (.ps1, .py, .sh) hold no drive path at all unless <c>tools/drive-path-proof/left.tsv</c> lists the script with a reason (#2778
/// moved every folder a script reads into the settings file). A placeholder
/// (an angle-bracket name, <c>%USERPROFILE%</c>, <c>$HOME</c>) passes. The settings file lives in TianWen's data folder,
/// outside the repo, so the guard expects it nowhere. The files are the ones git's index lists (<see cref="TrackedFiles"/>), never what
/// a walk of the folder finds: a run or an app writes logs there and holds them open. So a new file is read once it is staged.
/// </summary>
[Trait("Category", "Invariant")]
public class NoHomeFolderPathInTrackedFilesTests
{
    // Built from parts so this file does not match its own search.
    private static readonly string Users = "Us" + "ers";
    private static readonly string Home = "ho" + "me";

    // A drive, the users folder and a name, with either slash or doubled backslashes (a string literal).
    private static readonly Regex WindowsHome = new(@"[A-Za-z]:[\\/]+" + Users + @"[\\/]+(?<name>[^\\/\s""'<>|*?`]+)", RegexOptions.NonBacktracking);

    // /Users/name (macOS) and /home/name (Linux), not the tail of a relative path (src/home/x, ~/home/x, ${X}/home/x).
    private static readonly Regex UnixHome = new(
        @"(^|[^A-Za-z0-9_.~}$)-])(?<p>/(" + Users + "|" + Home + @")/(?<name>[A-Za-z0-9_.][A-Za-z0-9_.-]*))",
        RegexOptions.NonBacktracking | RegexOptions.Multiline);

    private static readonly Regex DrivePath = new(@"(^|[^A-Za-z0-9_\\])[A-Za-z]:[\\/]", RegexOptions.NonBacktracking | RegexOptions.Multiline);

    // A name that is a placeholder or a shared account, never a person.
    private static readonly HashSet<string> PlaceholderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "public", "default", "defaultuser", "user", "username", "name", "you", "yourname", "me", "runner", "vsts", "root", "example",
    };

    /// <summary>Made-up names that tests, fixtures and VM scripts hold on purpose: (file suffix, name, why).</summary>
    private static readonly (string FileSuffix, string Name, string Reason)[] AllowedMadeUpNames =
    [
        ("TianWen.Lib.Tests/WorkbenchFrameSetTests.cs", "a.fits", "a fixture path whose last segment is a file name, no person in it"),
        ("TianWen.Lib.Tests/WorkbenchCaptureTests.cs", "someone", "a made-up user name in a path-shape fixture"),
        ("TianWen.Lib.Tests/WireframeSweepTests.cs", "observer", "a made-up user name in a path-shape fixture"),
        ("TianWen.Lib.Tests/FitsFixture.cs", "ABCDEF~1", "a Windows 8.3 short name a test reproduces, not a person"),
        ("training/azure/vm/train.sh", "tw", "the account the training VM is created with, a service account"),
    ];

    /// <summary>What one pass over the tracked text files found: each real-name home path, each drive path a script holds that left.tsv does
    /// not list, and how many a listed script holds.</summary>
    private sealed record Scan(
        IReadOnlyList<(string File, int Line, string Name, string Path)> HomePaths,
        IReadOnlyList<(string File, int Line)> ScriptDrivePaths,
        IReadOnlyDictionary<string, int> ListedScriptDrivePaths);

    /// <summary>The scripts that keep their drive paths: (file, count, reason), from <c>tools/drive-path-proof/left.tsv</c>. The same list proof.py reads.</summary>
    private static IReadOnlyList<(string File, int Count, string Reason)> LeftScripts(string root)
    {
        var path = Path.Combine(root, "tools", "drive-path-proof", "left.tsv");
        if (!File.Exists(path))
        {
            return [];
        }

        return File.ReadAllLines(path)
            .Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => l.Split('\t'))
            .Select(c => (File: c[0].Trim(), Count: int.TryParse(c.ElementAtOrDefault(1), out var n) ? n : -1, Reason: c.ElementAtOrDefault(2)?.Trim() ?? ""))
            .ToArray();
    }

    // One pass for the three tests that search the repo.
    private static readonly Lazy<Scan?> TrackedScan = new(ScanTracked);

    /// <summary>The scan, or a skip where this is not a git checkout (a packaged run, an unpacked source archive).</summary>
    private static Scan ScanOrSkip()
    {
        Assert.SkipWhen(TrackedScan.Value is null, "no git checkout around the test binary, so no tracked files to read");
        return TrackedScan.Value;
    }

    private static Scan? ScanTracked()
    {
        if (ChromeMeasuresThroughTheEngineTests.FindSourceRoot() is not { } source
            || Path.GetDirectoryName(source) is not { } root
            || TrackedFiles.List(root) is not { } files)
        {
            return null;
        }

        var homePaths = new List<(string File, int Line, string Name, string Path)>();
        var scriptDrivePaths = new List<(string File, int Line)>();
        var left = LeftScripts(root).Select(l => l.File).ToHashSet(StringComparer.Ordinal);
        var listed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (ReadText(Path.Combine(root, file)) is not { } text)
            {
                continue;
            }

            homePaths.AddRange(HomePaths(text).Select(h => (file, h.Line, h.Name, h.Path)));
            if (file.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
            {
                if (left.Contains(file))
                {
                    listed[file] = DrivePaths(text);
                }
                else
                {
                    scriptDrivePaths.AddRange(DrivePathLines(text).Select(n => (file, n)));
                }
            }
        }

        return new Scan(homePaths, scriptDrivePaths, listed);
    }

    /// <summary>The text of a file, or null for a binary one (a NUL byte early on), one too large to be source, or a path that is no
    /// file (a submodule, or one deleted and not yet staged).</summary>
    private static string? ReadText(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length is 0 or > 8 * 1024 * 1024)
        {
            return null;
        }

        var bytes = File.ReadAllBytes(file);
        return Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 4096)) >= 0 ? null : Encoding.UTF8.GetString(bytes);
    }

    private static bool IsPlaceholder(string name) =>
        name.Length == 0 || "<%$@{[(*.".Contains(name[0]) || PlaceholderNames.Contains(name);

    /// <summary>Every home folder path in <paramref name="text"/> whose name is a real one: "line  path".</summary>
    internal static IEnumerable<(int Line, string Name, string Path)> HomePaths(string text)
    {
        foreach (var regex in new[] { WindowsHome, UnixHome })
        {
            foreach (Match m in regex.Matches(text))
            {
                var name = m.Groups["name"].Value;
                if (!IsPlaceholder(name))
                {
                    var path = m.Groups["p"].Success ? m.Groups["p"] : m.Groups[0];
                    yield return (text.AsSpan(0, path.Index).Count('\n') + 1, name, path.Value);
                }
            }
        }
    }

    internal static int DrivePaths(string text) => DrivePath.Count(text);

    /// <summary>The 1-based line of every drive path in <paramref name="text"/>.</summary>
    internal static IEnumerable<int> DrivePathLines(string text) =>
        DrivePath.Matches(text).Select(m => text.AsSpan(0, m.Index + m.Length - 3).Count('\n') + 1);

    private static bool IsAllowed(string relative, string name) =>
        AllowedMadeUpNames.Any(a => relative.EndsWith(a.FileSuffix, StringComparison.Ordinal) && a.Name == name);

    [Fact]
    public void NoTrackedTextFileHoldsAHomeFolderPathWithARealName()
    {
        var offenders = ScanOrSkip().HomePaths
            .Where(h => !IsAllowed(h.File, h.Name))
            .Select(h => $"{h.File}:{h.Line}  {h.Path}")
            .Order(StringComparer.Ordinal)
            .ToArray();

        offenders.ShouldBeEmpty(
            "a home folder path with a real name; find the repo from the script's own folder, read the settings file in TianWen's data "
            + "folder, or write a placeholder (C:\\Users\\<name>, %USERPROFILE%, $HOME)");
    }

    [Fact]
    public void EveryAllowedMadeUpNameIsStillNeeded()
    {
        var found = ScanOrSkip().HomePaths;
        var stale = AllowedMadeUpNames
            .Where(a => a.Reason.Length == 0
                || !found.Any(h => h.File.EndsWith(a.FileSuffix, StringComparison.Ordinal) && h.Name == a.Name))
            .Select(a => $"{a.FileSuffix} {a.Name}")
            .ToArray();

        stale.ShouldBeEmpty("an allowed name no file holds any more (or with no reason); remove it from the list");
    }

    [Fact]
    public void NoScriptHoldsADrivePathThatLeftTsvDoesNotList()
    {
        var offenders = ScanOrSkip().ScriptDrivePaths
            .Select(d => $"{d.File}:{d.Line}")
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

        offenders.ShouldBeEmpty(
            "a script holds a drive path; use the settings file's keys (training/denoise/machine-paths.example.json) as 'Converting a script' "
            + "in training/README.md says, or, for a folder that no longer exists and no key names, list the script in tools/drive-path-proof/left.tsv with its reason");
    }

    [Fact]
    public void EveryScriptLeftWithADrivePathHoldsExactlyTheNumberItsEntryStatesAndSaysWhy()
    {
        var scan = ScanOrSkip();
        var root = Path.GetDirectoryName(ChromeMeasuresThroughTheEngineTests.FindSourceRoot()!)!;
        var wrong = LeftScripts(root)
            .Where(l => l.Reason.Length == 0
                || !scan.ListedScriptDrivePaths.TryGetValue(l.File, out var actual)
                || actual != l.Count)
            .Select(l => $"{l.File}: lists {l.Count}, holds {(scan.ListedScriptDrivePaths.TryGetValue(l.File, out var a) ? a.ToString() : "no such tracked script")}"
                + (l.Reason.Length == 0 ? ", and no reason" : ""))
            .ToArray();

        wrong.ShouldBeEmpty("an entry of tools/drive-path-proof/left.tsv that is not true any more; correct its count or remove it");
    }

    [Theory]
    [InlineData("C:\\" + "Us" + "ers\\jane\\repo")]
    [InlineData("D:/" + "Us" + "ers/jane/repo")]
    [InlineData("\"C:\\\\" + "Us" + "ers\\\\jane\\\\x\"")]
    [InlineData("cd /" + "Us" + "ers/jane/work")]
    [InlineData("cd /" + "ho" + "me/jane/work")]
    [InlineData("path=\"/" + "ho" + "me/jane\"")]
    public void ARealNameHomePathIsFound(string text) => HomePaths(text).ShouldNotBeEmpty(text);

    [Theory]
    [InlineData("C:\\" + "Us" + "ers\\<name>\\repo")]
    [InlineData("%USERPROFILE%\\repo")]
    [InlineData("$HOME/repo")]
    [InlineData("~/repo")]
    [InlineData("${X}/" + "ho" + "me/jane")]
    [InlineData("src/" + "ho" + "me/page.cs")]
    [InlineData("C:\\" + "Us" + "ers\\Public\\Documents")]
    [InlineData("/" + "ho" + "me/runner/work")]
    [InlineData("/" + "Us" + "ers/<name>/x")]
    public void APlaceholderPasses(string text) => HomePaths(text).ShouldBeEmpty(text);

    [Fact]
    public void ADrivePathIsCounted()
    {
        DrivePaths("a C:\\x and D:/y and http://z and e:").ShouldBe(2);
        DrivePathLines("one\ntwo C:/x\n\nD:\\y z:/q").ShouldBe([2, 4, 4]);

        // A regular expression such as \d:\d (training/azure/az-driver.ps1) is not a drive path: a letter after a backslash is a class.
        DrivePaths(@"re.search(r'\d:\d\d', text)").ShouldBe(0);
        DrivePaths(@"re.search(r'(\d{4}-\d\d) \d\d:\d\d', text)").ShouldBe(0);
    }
}
