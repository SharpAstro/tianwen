using System;
using System.IO;
using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

public class WorkbenchProjectFolderOfTests
{
    private static void WriteProject(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(WorkbenchProjectFile.PathIn(folder), "{}");
    }

    [Fact]
    public void AFolderHoldingAProjectWinsOverItsWorkdir()
    {
        using var folders = new TempFolders();
        var temp = folders.Create("projectfolderof-").FullName;
        var capture = temp;
        WriteProject(capture);
        WriteProject(WorkbenchProjects.WorkdirOf(capture));

        WorkbenchProjects.ProjectFolderOf(capture).ShouldBe(Path.GetFullPath(capture));
    }

    [Fact]
    public void ACaptureFolderResolvesToItsWorkdirHoldingAProject()
    {
        using var folders = new TempFolders();
        var temp = folders.Create("projectfolderof-").FullName;
        WriteProject(WorkbenchProjects.WorkdirOf(temp));

        WorkbenchProjects.ProjectFolderOf(temp).ShouldBe(WorkbenchProjects.WorkdirOf(temp));
    }

    [Fact]
    public void AFolderWithNoProjectAndAMissingFolderAreReturnedAsGiven()
    {
        using var folders = new TempFolders();
        var temp = folders.Create("projectfolderof-").FullName;
        WorkbenchProjects.ProjectFolderOf(temp).ShouldBe(Path.GetFullPath(temp));
        var missing = Path.Combine(temp, "nope");
        WorkbenchProjects.ProjectFolderOf(missing).ShouldBe(Path.GetFullPath(missing));
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void TheWorkbenchAwaitsNothingBetweenItsWindowAndItsEventLoop()
    {
        if (ChromeMeasuresThroughTheEngineTests.FindSourceRoot() is not { } src)
        {
            Assert.Skip("the sources are not beside the binaries here");
            return;
        }

        var text = File.ReadAllText(Path.Combine(src, "TianWen.UI.Workbench", "Program.cs"));
        var create = text.IndexOf("SdlVulkanWindow.Create(", StringComparison.Ordinal);
        var run = text.IndexOf("loop.Run(", StringComparison.Ordinal);
        create.ShouldBeGreaterThan(-1);
        run.ShouldBeGreaterThan(create);
        var between = text[create..run];
        System.Text.RegularExpressions.Regex.IsMatch(between, @"^(?!\s*//)(?!.*\basync\b).*\bawait\b", System.Text.RegularExpressions.RegexOptions.Multiline)
            .ShouldBeFalse("an await that completes on another thread splits the window, the context and the loop across threads");
    }
}
