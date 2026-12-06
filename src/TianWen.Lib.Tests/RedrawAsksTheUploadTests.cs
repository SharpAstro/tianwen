using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: a redraw question asks <c>ViewerController.TextureUploadWantsFrame</c>, never <c>ViewerState.NeedsTextureUpdate</c>
/// alone. The flag starts set and only an upload clears it, and the upload runs only when there is a picture, so a host that asked the
/// flag with no picture on show (the workbench's Home, a step with no image yet) owed a frame for every frame: tianwen-edit drew 32
/// whole frames a second idle, 20 % of the GPU's 3D engine on the laptop (2026-12-06; docs/plans/damage-based-repaint.md, "An idle
/// window owes no frame"). The behaviour half is <c>WorkbenchE2ETests.AnIdleHomeScreenAsksForNoFrameAfterItsFirst</c> and its sibling.
/// <para>
/// What it reads: every <c>.cs</c> and <c>.razor</c> under the UI projects (<c>src/TianWen.UI.*</c>, none of them a test project), with
/// the comments blanked. A hit is a READ of <c>NeedsTextureUpdate</c> (any use that is not an assignment) outside the three files that
/// own the flag: the state that holds it, the renderer that uploads and clears it, and the controller that answers the question.
/// Setting the flag is free everywhere: it asks for an upload, and the upload happens when there is something to upload.
/// </para>
/// </summary>
public class RedrawAsksTheUploadTests
{
    private static readonly string[] Owners =
    [
        "TianWen.UI.Abstractions/ViewerState.cs",
        "TianWen.UI.Abstractions/ImageRendererBase.cs",
        "TianWen.UI.Abstractions/ViewerController.cs",
    ];

    // Every use of the flag with what follows it; one followed by a lone "=" is an assignment, anything else ("==" too) a read.
    private static readonly Regex Use = new(@"\bNeedsTextureUpdate\b(\s*==?)?", RegexOptions.NonBacktracking);

    [Fact]
    public void NoRedrawQuestionAsksTheTextureFlagAlone()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var sep = Path.DirectorySeparatorChar;
        var files = Directory.EnumerateDirectories(root, "TianWen.UI.*")
            .SelectMany(project => new[] { ".cs", ".razor" }.SelectMany(extension => FileEnumeration.EnumerateFiles(project, extension, recursive: true)))
            .Where(f => !f.Contains($"{sep}bin{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal))
            .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Full: f))
            .Where(f => !f.Path.Contains(".Tests", StringComparison.Ordinal) && !f.Path.Contains(".E2E", StringComparison.Ordinal) && !Owners.Contains(f.Path))
            .ToArray();
        files.Length.ShouldBeGreaterThan(100, "the UI projects' sources were found");

        var hits = files.SelectMany(file =>
        {
            var code = NoWallClockDeadlineTests.BlankComments(File.ReadAllText(file.Full));
            return Use.Matches(code).Where(static match => match.Groups[1].Value.Trim() != "=").Select(match => $"{file.Path}:{code.AsSpan(0, match.Index).Count('\n') + 1}");
        }).ToArray();

        hits.ShouldBeEmpty("ask ViewerController.TextureUploadWantsFrame: the flag alone stays set with no picture, so every frame asks for the next");
    }
}
