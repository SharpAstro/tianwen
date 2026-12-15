using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard (#2777): no tracked text file holds a home folder path with a real name in it (Windows, macOS or Linux), and the
/// scripts (.ps1, .py, .sh) hold no MORE drive paths than the count below, so #2778 can only bring it down. A placeholder
/// (an angle-bracket name, <c>%USERPROFILE%</c>, <c>$HOME</c>) passes. The settings file lives in TianWen's data folder,
/// outside the repo, so the guard expects it nowhere.
/// </summary>
[Trait("Category", "Invariant")]
public class NoHomeFolderPathInTrackedFilesTests
{
    /// <summary>
    /// How many drive paths (a letter, a colon and a slash) the .ps1, .py and .sh scripts hold today. A PR that removes drive paths
    /// may lower it but is not required to (two such PRs would otherwise conflict on this line); the test fails only when the count goes up.
    /// </summary>
    private const int ScriptDrivePathCount = 1989;

    // Built from parts so this file does not match its own search.
    private static readonly string Users = "Us" + "ers";
    private static readonly string Home = "ho" + "me";

    // A drive, the users folder and a name, with either slash or doubled backslashes (a string literal).
    private static readonly Regex WindowsHome = new(@"[A-Za-z]:[\\/]+" + Users + @"[\\/]+(?<name>[^\\/\s""'<>|*?`]+)", RegexOptions.NonBacktracking);

    // /Users/name (macOS) and /home/name (Linux), not the tail of a relative path (src/home/x, ~/home/x, ${X}/home/x).
    private static readonly Regex UnixHome = new(
        @"(^|[^A-Za-z0-9_.~}$)-])(?<p>/(" + Users + "|" + Home + @")/(?<name>[A-Za-z0-9_.][A-Za-z0-9_.-]*))",
        RegexOptions.NonBacktracking | RegexOptions.Multiline);

    private static readonly Regex DrivePath = new(@"(^|[^A-Za-z0-9_])[A-Za-z]:[\\/]", RegexOptions.NonBacktracking | RegexOptions.Multiline);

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

    private static readonly string[] SkippedFolders = ["bin", "obj", ".git", ".vs", "node_modules", "artifacts", "TestResults"];

    // Other planes live here, and the *.local.json files are ignored by git.
    private const string WorktreesFolder = ".claude/worktrees";

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "TianWen.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    /// <summary>The text of a file, or null for a binary one (a NUL byte early on) or one too large to be source.</summary>
    private static string? ReadText(string file)
    {
        var info = new FileInfo(file);
        if (info.Length is 0 or > 8 * 1024 * 1024)
        {
            return null;
        }

        var bytes = File.ReadAllBytes(file);
        return Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 4096)) >= 0 ? null : System.Text.Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Every file under the repo, walking one folder at a time so a skipped folder (.git, another plane, bin, obj) is never entered.</summary>
    private static IReadOnlyList<string> RepoFiles(string root) => _files.Value;

    private static readonly Lazy<IReadOnlyList<string>> _files = new(() => FindRepoRoot() is { } r ? WalkRepo(r).ToArray() : []);

    private static IEnumerable<string> WalkRepo(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var entry in FileEnumeration.Enumerate(dir, recursive: false, static (ref System.IO.Enumeration.FileSystemEntry _) => true))
            {
                if (Directory.Exists(entry))
                {
                    if (!SkippedFolders.Contains(Path.GetFileName(entry), StringComparer.Ordinal)
                        && Path.GetRelativePath(root, entry).Replace('\\', '/') != WorktreesFolder)
                    {
                        pending.Push(entry);
                    }
                }
                else if (Path.GetFileName(entry) != ".git" && !entry.EndsWith(".local.json", StringComparison.OrdinalIgnoreCase))
                {
                    // A ".git" file is a worktree's pointer to its repository: a machine path git wrote, never tracked.
                    yield return entry;
                }
            }
        }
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

    private static bool IsAllowed(string relative, string name) =>
        AllowedMadeUpNames.Any(a => relative.EndsWith(a.FileSuffix, StringComparison.Ordinal) && a.Name == name);

    [Fact]
    public void NoTrackedTextFileHoldsAHomeFolderPathWithARealName()
    {
        if (FindRepoRoot() is not { } root)
        {
            return;
        }

        var offenders = RepoFiles(root)
            .SelectMany(f =>
            {
                var relative = Path.GetRelativePath(root, f).Replace('\\', '/');
                return ReadText(f) is { } text
                    ? HomePaths(text).Where(h => !IsAllowed(relative, h.Name)).Select(h => $"{relative}:{h.Line}  {h.Path}")
                    : [];
            })
            .Order(StringComparer.Ordinal)
            .ToArray();

        offenders.ShouldBeEmpty(
            "a home folder path with a real name; find the repo from the script's own folder, read the settings file in TianWen's data "
            + "folder, or write a placeholder (C:\\Users\\<name>, %USERPROFILE%, $HOME)");
    }

    [Fact]
    public void EveryAllowedMadeUpNameIsStillNeeded()
    {
        if (FindRepoRoot() is not { } root)
        {
            return;
        }

        var stale = AllowedMadeUpNames
            .Where(a => a.Reason.Length == 0
                || !RepoFiles(root).Any(f => Path.GetRelativePath(root, f).Replace('\\', '/').EndsWith(a.FileSuffix, StringComparison.Ordinal)
                    && ReadText(f) is { } text && HomePaths(text).Any(h => h.Name == a.Name)))
            .Select(a => $"{a.FileSuffix} {a.Name}")
            .ToArray();

        stale.ShouldBeEmpty("an allowed name no file holds any more (or with no reason); remove it from the list");
    }

    [Fact]
    public void TheScriptsHoldNoMoreDrivePathsThanToday()
    {
        if (FindRepoRoot() is not { } root)
        {
            return;
        }

        var count = RepoFiles(root)
            .Where(f => f.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
            .Sum(f => ReadText(f) is { } text ? DrivePaths(text) : 0);

        count.ShouldBeLessThanOrEqualTo(ScriptDrivePathCount,
            "a script gained a drive path (#2778 removes them, never adds): find the repo from the script's own folder or read the settings file");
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
    }
}
