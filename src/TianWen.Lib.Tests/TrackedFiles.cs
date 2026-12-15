using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TianWen.Lib.Tests;

/// <summary>
/// The files git tracks, read from the repository's index, for a source guard whose rule is about tracked files. A walk of the
/// folder is not that list: it also meets what a build, a test run or a running app writes there, and such a file can be held open
/// by its writer (CI's crash log in <c>src/test-results</c>, on Windows). The index is read in process, so no test starts git.
/// </summary>
internal static class TrackedFiles
{
    private const int HeaderLength = 12;
    // Ten 32-bit stat fields and a 20-byte object id come before the flags; the path follows them.
    private const int FlagsOffset = 60;
    private const int ExtendedFlag = 0x4000;

    /// <summary>
    /// Every tracked path, relative to <paramref name="root"/> with forward slashes, or null when the folder is not a git checkout
    /// (an unpacked source archive). A path may name no file: one deleted but not yet staged, or a submodule.
    /// </summary>
    public static IReadOnlyList<string>? List(string root)
    {
        var git = Path.Combine(root, ".git");
        if (File.Exists(git))
        {
            // A worktree's .git is a file that names its own git folder, absolute or relative to the worktree.
            const string Pointer = "gitdir:";
            var line = File.ReadAllText(git).Trim();
            if (!line.StartsWith(Pointer, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"{git} does not name a git folder");
            }

            git = Path.Combine(root, line[Pointer.Length..].Trim());
        }

        var index = Path.Combine(git, "index");
        return File.Exists(index) ? ReadIndex(File.ReadAllBytes(index)) : null;
    }

    /// <summary>The paths in a git index of version 2, 3 or 4 (git's <c>Documentation/gitformat-index</c>), each once.</summary>
    public static IReadOnlyList<string> ReadIndex(ReadOnlySpan<byte> index)
    {
        if (index.Length < HeaderLength || !index.StartsWith("DIRC"u8))
        {
            throw new InvalidDataException("not a git index");
        }

        var version = BinaryPrimitives.ReadInt32BigEndian(index[4..]);
        if (version is < 2 or > 4)
        {
            throw new InvalidDataException($"a git index of version {version}, which this reader does not know");
        }

        var count = BinaryPrimitives.ReadInt32BigEndian(index[8..]);
        var paths = new List<string>(count);
        var previous = Array.Empty<byte>();
        var at = HeaderLength;
        for (var i = 0; i < count; i++)
        {
            var start = at;
            var flags = BinaryPrimitives.ReadUInt16BigEndian(index[(start + FlagsOffset)..]);
            at = start + FlagsOffset + sizeof(ushort) + ((flags & ExtendedFlag) != 0 ? sizeof(ushort) : 0);

            // Version 4 stores how many bytes to drop from the end of the path before, then the rest of this one.
            var kept = version == 4 ? previous.Length - ReadOffset(index, ref at) : 0;
            var length = index[at..].IndexOf((byte)0);
            byte[] path = [.. previous.AsSpan(0, kept), .. index.Slice(at, length)];

            // Versions 2 and 3 end an entry with one to eight NULs, up to a multiple of eight bytes; version 4 with one.
            at = version == 4 ? at + length + 1 : start + ((at + length - start) / 8 + 1) * 8;
            previous = path;

            // A path in a merge conflict has one entry per side, next to each other.
            var text = Encoding.UTF8.GetString(path);
            if (paths.Count == 0 || paths[^1] != text)
            {
                paths.Add(text);
            }
        }

        return paths;
    }

    /// <summary>Git's offset encoding: seven bits a byte, high first, and one added for each byte that continues.</summary>
    private static int ReadOffset(ReadOnlySpan<byte> index, ref int at)
    {
        var b = index[at++];
        var value = b & 0x7f;
        while ((b & 0x80) != 0)
        {
            b = index[at++];
            value = ((value + 1) << 7) | (b & 0x7f);
        }

        return value;
    }
}
