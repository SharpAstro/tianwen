using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging.Dataset.Training;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="MachinePaths"/> reads <c>machine-paths.json</c> by <c>training/denoise/machine_paths.py</c>'s rules: the
/// variable first when set and not empty, else the file (the one <c>TIANWEN_MACHINE_PATHS</c> names, else the one in the
/// data folder), the value as written, a key neither states absent, and an underscore key a comment.
/// </summary>
public sealed class MachinePathsTests : IDisposable
{
    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    private static Func<string, string?> Environment(params (string Name, string Value)[] variables)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in variables)
        {
            map[name] = value;
        }
        return name => map.TryGetValue(name, out var value) ? value : null;
    }

    private string DataRootWith(string json, bool withBom = false)
    {
        var root = _temp.Create("mp").FullName;
        var bytes = Encoding.UTF8.GetBytes(json);
        File.WriteAllBytes(Path.Combine(root, MachinePaths.FileName), withBom ? [0xEF, 0xBB, 0xBF, .. bytes] : bytes);
        return root;
    }

    [Fact]
    public void TheVariableIsTianWenPlusTheKeyUpperCased()
    {
        MachinePaths.VariableName("fast_scratch").ShouldBe("TIANWEN_FAST_SCRATCH");
        MachinePaths.VariableName("rounds").ShouldBe("TIANWEN_ROUNDS");
    }

    [Fact]
    public async Task TheFileInTheDataFolderAnswersWithTheValueAsWritten()
    {
        var root = DataRootWith("""{ "_what": "a comment", "rounds": "D:/temp/tianwen-scratch", "scratch": "C:\\temp\\tianwen-scratch" }""");

        var paths = await MachinePaths.ReadAsync(Environment(), root, TestContext.Current.CancellationToken);

        paths.SettingsFile.ShouldBe(Path.Combine(root, MachinePaths.FileName));
        paths.FileProblem.ShouldBeNull();
        paths.TryGet("rounds", out var rounds).ShouldBeTrue();
        rounds.ShouldBe("D:/temp/tianwen-scratch");
        paths.TryGet("scratch", out var scratch).ShouldBeTrue();
        scratch.ShouldBe("C:\\temp\\tianwen-scratch", "the value is returned as written, no slash changed");
    }

    [Fact]
    public async Task ASetVariableWinsOverTheFileAndAnEmptyOneDoesNot()
    {
        var root = DataRootWith("""{ "rounds": "D:/from-file", "scratch": "C:/from-file" }""");
        var env = Environment(("TIANWEN_ROUNDS", "E:/from-variable"), ("TIANWEN_SCRATCH", ""));

        var paths = await MachinePaths.ReadAsync(env, root, TestContext.Current.CancellationToken);

        paths.TryGet("rounds", out var rounds).ShouldBeTrue();
        rounds.ShouldBe("E:/from-variable");
        paths.TryGet("scratch", out var scratch).ShouldBeTrue();
        scratch.ShouldBe("C:/from-file", "an empty variable is as good as unset");
    }

    [Fact]
    public async Task TheFileTheVariableNamesIsReadInsteadOfTheDataFoldersOne()
    {
        var root = DataRootWith("""{ "rounds": "D:/data-folder" }""");
        var elsewhere = Path.Combine(_temp.Create("mp-else").FullName, "other.json");
        await File.WriteAllTextAsync(elsewhere, """{ "rounds": "D:/named-file" }""", TestContext.Current.CancellationToken);

        var paths = await MachinePaths.ReadAsync(Environment((MachinePaths.FileVariable, elsewhere)), root, TestContext.Current.CancellationToken);

        paths.SettingsFile.ShouldBe(elsewhere);
        paths.TryGet("rounds", out var rounds).ShouldBeTrue();
        rounds.ShouldBe("D:/named-file");
    }

    [Fact]
    public async Task AKeyNeitherStatesIsAbsentAndNeverGuessed()
    {
        var root = DataRootWith("""{ "rounds": "D:/r", "empty": "", "number": 3, "nested": { "x": "y" } }""");

        var paths = await MachinePaths.ReadAsync(Environment(), root, TestContext.Current.CancellationToken);

        paths.TryGet("experiments", out _).ShouldBeFalse();
        paths.TryGet("empty", out _).ShouldBeFalse("an empty string is not a folder");
        paths.TryGet("number", out _).ShouldBeFalse("only a string is a folder");
        paths.TryGet("nested", out _).ShouldBeFalse();
        paths.TryGet("Rounds", out _).ShouldBeFalse("keys are matched by case");
        var why = paths.WhyAbsent("experiments");
        why.ShouldContain("'experiments'");
        why.ShouldContain("TIANWEN_EXPERIMENTS");
        why.ShouldContain(paths.SettingsFile);
        why.ShouldContain("does not hold it");
    }

    [Fact]
    public async Task AnUnderscoreKeyIsACommentNeverAnAnswer()
    {
        var root = DataRootWith("""{ "_rounds": "the rounds' bulk data", "rounds": "D:/r" }""");

        var paths = await MachinePaths.ReadAsync(Environment(), root, TestContext.Current.CancellationToken);

        paths.TryGet("_rounds", out _).ShouldBeFalse();
        paths.WhyAbsent("_rounds").ShouldContain("comment");
    }

    [Fact]
    public async Task AMissingFileLeavesEveryKeyAbsentAndSaysSo()
    {
        var root = _temp.Create("mp-none").FullName;

        var paths = await MachinePaths.ReadAsync(Environment(("TIANWEN_ROUNDS", "E:/v")), root, TestContext.Current.CancellationToken);

        paths.FileProblem.ShouldNotBeNull().ShouldContain("does not exist");
        paths.TryGet("scratch", out _).ShouldBeFalse();
        paths.WhyAbsent("scratch").ShouldContain("does not exist");
        paths.TryGet("rounds", out var rounds).ShouldBeTrue("the variable needs no file");
        rounds.ShouldBe("E:/v");
    }

    [Fact]
    public async Task AFileThatIsNotJsonIsAProblemNotAThrow()
    {
        var root = DataRootWith("{ not json");

        var paths = await MachinePaths.ReadAsync(Environment(), root, TestContext.Current.CancellationToken);

        paths.FileProblem.ShouldNotBeNull().ShouldContain("cannot be read");
        paths.TryGet("rounds", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task AByteOrderMarkIsReadAsPythonsUtf8SigReadsIt()
    {
        var root = DataRootWith("""{ "rounds": "D:/bom" }""", withBom: true);

        var paths = await MachinePaths.ReadAsync(Environment(), root, TestContext.Current.CancellationToken);

        paths.TryGet("rounds", out var rounds).ShouldBeTrue();
        rounds.ShouldBe("D:/bom");
    }

    [Fact]
    public async Task ARepeatedKeyAnswersWithItsLastValueAsPythonsJsonLoadDoes()
    {
        var root = DataRootWith("""{ "rounds": "D:/first", "rounds": "D:/last" }""");

        var paths = await MachinePaths.ReadAsync(Environment(), root, TestContext.Current.CancellationToken);

        paths.TryGet("rounds", out var rounds).ShouldBeTrue();
        rounds.ShouldBe("D:/last");
    }
}
