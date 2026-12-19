using System;
using System.IO;

namespace TianWen.Lib.IO;

/// <summary>
/// Whole-file reads that open with every share (<c>ReadWrite | Delete</c>), so a read never fails with a sharing violation
/// because another process (a trainer, a scorer) has the file open for writing. <see cref="File.ReadAllBytes(string)"/> and
/// <see cref="File.ReadLines(string)"/> open with <see cref="FileShare.Read"/> and are refused by such a writer.
/// </summary>
public static class SharedRead
{
    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);

    /// <summary>All bytes of <paramref name="path"/>, whoever else has it open.</summary>
    public static byte[] AllBytes(string path)
    {
        using var stream = Open(path);
        var bytes = new byte[checked((int)stream.Length)];
        var read = 0;
        while (read < bytes.Length)
        {
            var n = stream.Read(bytes, read, bytes.Length - read);
            if (n == 0)
            {
                break;
            }
            read += n;
        }
        if (read < bytes.Length)
        {
            Array.Resize(ref bytes, read);
        }
        return bytes;
    }

    /// <summary>The first line of <paramref name="path"/> that holds more than white space, or null when there is none.</summary>
    public static string? FirstNonBlankLine(string path)
    {
        using var stream = Open(path);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                return line;
            }
        }
        return null;
    }
}
