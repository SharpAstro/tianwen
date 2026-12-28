using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: the command line reports through <see cref="SynchronousProgress{T}"/>, never through <see cref="Progress{T}"/>. A console program has no
/// synchronization context, so <see cref="Progress{T}"/> posts every line to the thread pool: two of them come in whatever order the pool takes them, and one
/// that still waits there when the verb returns comes after its last word or never. A verb that failed on a photo had lost the line that said why (#3026).
/// </summary>
[Trait("Category", "Invariant")]
public class AVerbSaysItsLinesInOrderTests
{
    private static readonly Regex OnThePool = new(@"\bnew\s+(System\.)?Progress\s*<", RegexOptions.NonBacktracking);

    [Fact]
    public void NoVerbReportsThroughThePool()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "TianWen.slnx")))
        {
            dir = dir.Parent;
        }
        // A packaged run has no sources beside it, and not seeing them is no regression.
        if (dir is null)
        {
            return;
        }

        var cli = Path.Combine(dir.FullName, "src", "TianWen.Cli");
        var (bin, obj) = (Path.Combine(cli, "bin") + Path.DirectorySeparatorChar, Path.Combine(cli, "obj") + Path.DirectorySeparatorChar);
        string[] files = [.. FileEnumeration.EnumerateFiles(cli, ".cs", recursive: true).Where(f => !f.StartsWith(bin, StringComparison.Ordinal) && !f.StartsWith(obj, StringComparison.Ordinal))];
        var offenders = files.SelectMany(f => File.ReadLines(f).Select((line, i) => (Line: line, At: $"{Path.GetFileName(f)}:{i + 1}")))
            .Where(static l => OnThePool.IsMatch(l.Line)).Select(static l => $"{l.At}  {l.Line.Trim()}").ToArray();

        files.Length.ShouldBeGreaterThan(10, "premise: the command line's sources were read");
        offenders.ShouldBeEmpty("a verb's lines posted to the pool: use SynchronousProgress<T>, which says them in order and before the verb returns");
    }
}
