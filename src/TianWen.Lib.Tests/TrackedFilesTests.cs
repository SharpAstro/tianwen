using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The index reader the tracked-files guards stand on (<see cref="TrackedFiles"/>), over indexes built here byte by byte.</summary>
public class TrackedFilesTests
{
    private static readonly string[] Paths = [".gitignore", "a", "src/TianWen.Lib/a.cs", "src/TianWen.Lib/b.cs", "src/x/étoile.txt", "training/run.ps1"];

    /// <summary>An index of <paramref name="paths"/> as git writes it. <paramref name="extended"/> gives every entry the second flags
    /// word that version 3 added.</summary>
    private static byte[] Index(int version, bool extended, params IReadOnlyList<string> paths)
    {
        var bytes = new List<byte>([.. "DIRC"u8]);
        AddInt32(version);
        AddInt32(paths.Count);
        byte[] previous = [];
        foreach (var path in paths)
        {
            var name = Encoding.UTF8.GetBytes(path);
            var start = bytes.Count;
            // The stat fields and the object id; none is 0, so a reader that starts the path too early does not find an empty one.
            bytes.AddRange(Enumerable.Repeat((byte)0xAB, 60));
            bytes.AddRange([(byte)(extended ? 0x40 : 0), (byte)name.Length]);
            if (extended)
            {
                bytes.AddRange([0x20, 0]);
            }

            if (version == 4)
            {
                var shared = name.AsSpan().CommonPrefixLength(previous);
                AddOffset(previous.Length - shared);
                bytes.AddRange(name[shared..]);
                bytes.Add(0);
            }
            else
            {
                bytes.AddRange(name);
                do
                {
                    bytes.Add(0);
                }
                while ((bytes.Count - start) % 8 != 0);
            }

            previous = name;
        }

        // What follows the entries (an extension, the checksum) is not read.
        bytes.AddRange("TREE"u8.ToArray());
        return [.. bytes];

        void AddInt32(int value)
        {
            var word = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(word, value);
            bytes.AddRange(word);
        }

        void AddOffset(int value)
        {
            var groups = new Stack<byte>();
            groups.Push((byte)(value & 0x7f));
            while ((value >>= 7) != 0)
            {
                value--;
                groups.Push((byte)(0x80 | (value & 0x7f)));
            }

            bytes.AddRange(groups);
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void EveryPathOfAnIndexIsRead(int version, bool extended) =>
        TrackedFiles.ReadIndex(Index(version, extended, Paths)).ShouldBe(Paths);

    /// <summary>Every path length from 1 to 24, so each count of padding bytes is met (versions 2 and 3 pad, 1 to 8).</summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void EveryPaddingIsSteppedOver(int version, bool extended)
    {
        var paths = new List<string>();
        for (var length = 1; length <= 24; length++)
        {
            paths.Add(new string('p', length));
        }

        TrackedFiles.ReadIndex(Index(version, extended, paths)).ShouldBe(paths);
    }

    /// <summary>Version 4 drops more than 127 bytes of the path before, which takes git's offset encoding a second byte.</summary>
    [Fact]
    public void ALongDropInVersion4IsRead()
    {
        string[] paths = ["a/" + new string('x', 200), "a/y", "b/" + new string('z', 128), "c"];
        TrackedFiles.ReadIndex(Index(4, extended: false, paths)).ShouldBe(paths);
    }

    [Fact]
    public void AConflictedPathIsListedOnce() =>
        TrackedFiles.ReadIndex(Index(2, extended: false, "a.txt", "b.txt", "b.txt", "b.txt", "c.txt")).ShouldBe(["a.txt", "b.txt", "c.txt"]);

    [Fact]
    public void AFileThatIsNoIndexIsRefused()
    {
        Should.Throw<InvalidDataException>(() => TrackedFiles.ReadIndex("not an index"u8));
        Should.Throw<InvalidDataException>(() => TrackedFiles.ReadIndex(Index(5, extended: false, "a")));
    }

    /// <summary>The list is git's, not the folder's: a log written beside the tracked files, and held open by its writer the way CI's
    /// crash log is, is not on it, whether the checkout is a clone or a worktree (whose .git is a file).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUntrackedFileIsNotListed(bool worktree)
    {
        using var temp = new TempFolders();
        var root = temp.Create("tracked-").FullName;
        var git = Path.Combine(root, ".git");
        if (worktree)
        {
            git = Directory.CreateDirectory(Path.Combine(root, "elsewhere", "worktrees", "w")).FullName;
            File.WriteAllText(Path.Combine(root, ".git"), $"gitdir: {git.Replace('\\', '/')}\n");
        }

        Directory.CreateDirectory(git);
        File.WriteAllBytes(Path.Combine(git, "index"), Index(2, extended: false, "a.txt"));
        File.WriteAllText(Path.Combine(root, "a.txt"), "a");
        using var held = new FileStream(Path.Combine(root, "crash.sequence.log"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        TrackedFiles.List(root).ShouldBe(["a.txt"]);
    }

    [Fact]
    public void AFolderWithNoRepositoryHasNoList()
    {
        using var temp = new TempFolders();
        TrackedFiles.List(temp.Create("tracked-").FullName).ShouldBeNull();
    }

    /// <summary>This checkout's own index names this file and the solution, and every path it names is spelled from the root.</summary>
    [Fact]
    public void ThisCheckoutsOwnFilesAreListed()
    {
        var source = ChromeMeasuresThroughTheEngineTests.FindSourceRoot();
        Assert.SkipWhen(source is null, "no sources around the test binary");
        var files = TrackedFiles.List(Path.Combine(source, ".."));
        Assert.SkipWhen(files is null, "no git checkout around the test binary");

        files.ShouldContain("src/TianWen.slnx");
        files.ShouldContain("src/TianWen.Lib.Tests/" + nameof(NoHomeFolderPathInTrackedFilesTests) + ".cs");
        files.ShouldAllBe(f => f.Length > 0 && f[0] != '/' && !f.Contains('\\'));
    }
}
