using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A graphics card runs the programs that are committed, not the sources beside them. Where one was changed and not baked again, the card would add up by yesterday's arithmetic, and the first to say
/// so would be its own check, on every computer, by leaving every stack to the processor.
/// </summary>
public class CardProgramsAreBakedTests
{
    [Fact]
    public void TheProgramsWereMadeOfTheSourcesAsTheyStand()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            return;
        }

        var folder = Path.Combine(root, "TianWen.Compute", "Shaders");
        var baked = File.ReadAllLines(Path.Combine(folder, "spirv", "sources.sha256")).Select(static line => line.Split("  ", 2)).ToDictionary(static parts => parts[1], static parts => parts[0]);

        foreach (var (name, hash) in baked)
        {
            var text = File.ReadAllText(Path.Combine(folder, name)).Replace("\r\n", "\n", StringComparison.Ordinal);
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
                .ShouldBe(hash, $"{name} has changed since the card's programs were made: run 'dotnet run --project tools/BakeShaders -c Release -- src/TianWen.Compute/Shaders' and commit what it writes");
        }

        string[] sources = [.. Directory.GetFiles(folder).Select(static file => Path.GetFileName(file))];
        baked.Keys.ShouldBeSubsetOf([.. sources, "../../TianWen.Lib/Imaging/Stacking/DrizzleMath.cs"]);
        sources.ShouldBeSubsetOf(baked.Keys, "every source is part of a program");
        sources.Where(static name => name.EndsWith(".comp", StringComparison.Ordinal)).ShouldAllBe(name => File.Exists(Path.Combine(folder, "spirv", name + ".spv")));
    }
}
