using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A map beside a master is compressed in pieces, several side by side (<see cref="GzipInPieces"/>). What comes out must be an ordinary gzip file: one that every reader takes, whole.
/// </summary>
public class GzipInPiecesTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(GzipInPieces.PieceBytes - 1)]
    [InlineData(GzipInPieces.PieceBytes)]
    [InlineData(GzipInPieces.PieceBytes + 1)]
    [InlineData((7 * GzipInPieces.PieceBytes) + 12345)]
    public void WhatWasWrittenIsReadBack(int length)
    {
        var data = Map(length);

        // Three pieces at once, in writes that end where no piece does: the last case fills all three more than twice.
        var file = Compress(data, atOnce: 3, bytesAWrite: 300_001);

        using var reader = new GZipStream(new MemoryStream(file), CompressionMode.Decompress);
        var back = new MemoryStream();
        reader.CopyTo(back);
        back.Length.ShouldBe(length);
        back.GetBuffer().AsSpan(0, length).SequenceEqual(data).ShouldBeTrue("every byte is as it was");
    }

    /// <summary>
    /// Many readers stop at the end of the first member of a gzip file, so there is one alone: its deflate stream, up to its last block, is all of the data, and the file's tail tells of all of it.
    /// </summary>
    [Fact]
    public void AReaderThatStopsAfterTheFirstMemberHasItAll()
    {
        var data = Map((3 * GzipInPieces.PieceBytes) + 5);

        var file = Compress(data, atOnce: 2, bytesAWrite: 1 << 20);

        var tail = file.AsSpan(^8);
        BinaryPrimitives.ReadUInt32LittleEndian(tail).ShouldBe(Crc32.HashToUInt32(data));
        BinaryPrimitives.ReadUInt32LittleEndian(tail[4..]).ShouldBe((uint)data.Length);
        // After the ten bytes of the header; a deflate stream ends at its own last block, whatever follows.
        using var member = new DeflateStream(new MemoryStream(file, 10, file.Length - 18), CompressionMode.Decompress);
        var back = new MemoryStream();
        member.CopyTo(back);
        back.Length.ShouldBe(data.Length);
        back.GetBuffer().AsSpan(0, data.Length).SequenceEqual(data).ShouldBeTrue("the first member holds every byte");
    }

    /// <summary>A stored result is compared by its bytes, so they must not depend on the computer it was made on.</summary>
    [Fact]
    public void TheFileIsTheSameHoweverManyPiecesAreCompressedAtOnce()
    {
        var data = Map((5 * GzipInPieces.PieceBytes) + 777);

        var one = Compress(data, atOnce: 1, bytesAWrite: data.Length);

        foreach (var (atOnce, bytesAWrite) in ((int?, int)[])[(2, 65_536), (4, 999_983), (64, data.Length), (null, 1 << 21)])
        {
            Compress(data, atOnce, bytesAWrite).AsSpan().SequenceEqual(one).ShouldBeTrue($"{atOnce?.ToString() ?? "as many as there are threads"} at once, {bytesAWrite:N0} bytes a write");
        }
    }

    [Fact]
    public void CuttingItUpCostsNoSizeWorthTheName()
    {
        var data = Map(8 * GzipInPieces.PieceBytes);
        var whole = new MemoryStream();
        using (var gzip = new GZipStream(whole, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(data);
        }

        Compress(data, atOnce: 4, bytesAWrite: 1 << 20).Length.ShouldBeLessThan((int)(whole.Length * 1.002));
    }

    private static byte[] Compress(byte[] data, int? atOnce, int bytesAWrite)
    {
        var file = new MemoryStream();
        using (var gzip = new GzipInPieces(file, CompressionLevel.Optimal, atOnce))
        {
            for (var at = 0; at < data.Length; at += bytesAWrite)
            {
                gzip.Write(data.AsSpan(at, Math.Min(bytesAWrite, data.Length - at)));
            }
        }
        // The stream it wrote to is the caller's, and still open.
        file.CanWrite.ShouldBeTrue();
        return file.ToArray();
    }

    // As a map's values lie on the disk: two bytes each, the upper one much the same from pixel to pixel, the lower one noise.
    private static byte[] Map(int length)
    {
        var random = new Random(20261231);
        var data = new byte[length];
        random.NextBytes(data);
        for (var i = 0; i < length; i += 2)
        {
            data[i] = (byte)(170 + (data[i] % 5));
        }
        return data;
    }
}
