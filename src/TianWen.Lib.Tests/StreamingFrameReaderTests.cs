using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A staged frame reads back the same from memory as from its file, in whatever strips it is asked for, and by several threads at once.</summary>
public sealed class StreamingFrameReaderTests : IDisposable
{
    private const int Width = 61, Height = 47, Channels = 3;
    private static readonly PixelRect Canvas = new(0, 0, Width, Height);

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    public static TheoryData<int, int, int, int> Footprints => new() { { 0, 0, Width, Height }, { 0, 5, Width, 30 }, { 7, 0, 40, Height }, { 9, 11, 33, 21 }, { Width - 1, Height - 1, 1, 1 } };

    [Theory]
    [MemberData(nameof(Footprints))]
    public void ACroppedFrameReadsBackWithinItsFootprintAndAsNothingOutsideIt(int x, int y, int width, int height)
    {
        var (frame, footprint) = (Frame(), new PixelRect(x, y, width, height));
        var path = Path.Combine(_folders.Create("reader-").FullName, "frame.bin");
        StreamingFrameStaging.WriteWithFootprint(frame, path, footprint);
        using var fromFile = new StreamingFrameReader(path);
        using var fromMemory = StreamingFrameReader.AdoptInMemory(frame, footprint);

        float Expected(int c, int row, int column) => footprint.Contains(column, row) ? frame[c, row, column] : float.NaN;
        ShouldRead(fromFile, Expected);
        ShouldRead(fromMemory, Expected);
    }

    [Fact]
    public void AWholeFrameReadsBackAsItIs()
    {
        var frame = Frame();
        var path = Path.Combine(_folders.Create("reader-").FullName, "frame.bin");
        StreamingFrameStaging.Write(frame, path);
        using var fromFile = new StreamingFrameReader(path);
        using var fromMemory = StreamingFrameReader.InMemoryOnly(frame);

        ShouldRead(fromFile, (c, y, x) => frame[c, y, x]);
        ShouldRead(fromMemory, (c, y, x) => frame[c, y, x]);
    }

    [Fact]
    public void AFrameInHalfPrecisionReadsBackRoundedFromMemoryToo()
    {
        var frame = Frame();
        var path = Path.Combine(_folders.Create("reader-").FullName, "frame.bin");
        StreamingFrameStaging.WriteHalf(frame, path);
        using var fromFile = new StreamingFrameReader(path);
        using var fromMemory = StreamingFrameReader.HalfInMemory(frame);

        ShouldRead(fromFile, (c, y, x) => (float)(Half)frame[c, y, x]);
        ShouldRead(fromMemory, (c, y, x) => (float)(Half)frame[c, y, x]);
    }

    /// <summary>Rows that were read ahead are those of the file, and so are the others: before and behind them, partly among them, of another channel, and once others have taken their place.</summary>
    [Theory]
    [MemberData(nameof(Footprints))]
    public void WhatWasReadAheadChangesNothing(int x, int y, int width, int height)
    {
        var (frame, footprint) = (Frame(), new PixelRect(x, y, width, height));
        var folder = _folders.Create("reader-").FullName;
        var (cropped, half) = (Path.Combine(folder, "cropped.bin"), Path.Combine(folder, "half.bin"));
        StreamingFrameStaging.WriteWithFootprint(frame, cropped, footprint);
        StreamingFrameStaging.WriteHalf(frame, half);
        using var croppedReader = new StreamingFrameReader(cropped);
        using var halfReader = new StreamingFrameReader(half);
        using var inMemory = StreamingFrameReader.InMemoryOnly(frame);
        (croppedReader.BytesPerSampleInItsFile, halfReader.BytesPerSampleInItsFile, inMemory.BytesPerSampleInItsFile).ShouldBe((4, 2, 0));

        foreach (var (channel, first, count) in new[] { (1, 8, 20), (2, 0, Height), (0, Height - 4, 4), (0, 13, 1) })
        {
            croppedReader.ReadAhead(channel, first, count);
            halfReader.ReadAhead(channel, first, count);
            inMemory.ReadAhead(channel, first, count);
            var read = halfReader.TimesRead;
            halfReader.ReadStripe(channel, first, count, new float[count * Width]);
            halfReader.TimesRead.ShouldBe(read, "what was read ahead is not asked for again");
            ShouldRead(croppedReader, (c, row, column) => footprint.Contains(column, row) ? frame[c, row, column] : float.NaN);
            ShouldRead(halfReader, (c, row, column) => (float)(Half)frame[c, row, column]);
            ShouldRead(inMemory, (c, row, column) => frame[c, row, column]);
        }
    }

    /// <summary>A frame that was given to its reader is given back when that one is done, and one that was only shown to it is not.</summary>
    [Fact]
    public void OnlyAFrameThatWasGivenIsReleased()
    {
        var (given, shown, copied) = (Frame(), Frame(), Frame());

        StreamingFrameReader.AdoptInMemory(given, Canvas).Dispose();
        StreamingFrameReader.InMemoryOnly(shown).Dispose();
        StreamingFrameReader.HalfInMemory(copied).Dispose();

        (given.IsReleased, shown.IsReleased, copied.IsReleased).ShouldBe((true, false, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFileThatEndsTooSoonSaysSo(bool half)
    {
        var path = Path.Combine(_folders.Create("reader-").FullName, "frame.bin");
        if (half)
        {
            StreamingFrameStaging.WriteHalf(Frame(), path);
        }
        else
        {
            StreamingFrameStaging.Write(Frame(), path);
        }
        using (var file = new FileStream(path, FileMode.Open))
        {
            file.SetLength(file.Length - 10);
        }
        using var reader = new StreamingFrameReader(path);
        var rows = new float[Width * 2];

        Should.Throw<EndOfStreamException>(() => reader.ReadStripe(Channels - 1, Height - 2, 2, rows));
        reader.ReadStripe(Channels - 1, Height - 5, 2, rows);
        var before = rows.ToArray();

        // Nor is what a failed read left behind taken for rows of the file.
        reader.ReadAhead(Channels - 1, Height - 5, 4);
        Should.Throw<EndOfStreamException>(() => reader.ReadAhead(Channels - 1, Height - 2, 2));
        reader.ReadStripe(Channels - 1, Height - 5, 2, rows);
        rows.ShouldBe(before);
    }

    // Strips of one to nine rows from every row on, each by its own piece of work.
    private static void ShouldRead(StreamingFrameReader reader, Func<int, int, int, float> expected)
    {
        (reader.Channels, reader.Width, reader.Height).ShouldBe((Channels, Width, Height));
        Parallel.For(0, Channels * Height * 9, i =>
        {
            var (c, first, count) = (i % Channels, i / Channels % Height, 1 + (i / Channels / Height));
            count = Math.Min(count, Height - first);
            // Behind the strip nothing is written.
            var rows = new float[(count * Width) + 1];
            Array.Fill(rows, -7f);
            reader.ReadStripe(c, first, count, rows);
            for (var at = 0; at < count * Width; at++)
            {
                var want = expected(c, first + (at / Width), at % Width);
                if (!(rows[at].Equals(want)))
                {
                    throw new ShouldAssertException($"channel {c}, row {first + (at / Width)}, column {at % Width}, read as {count} rows from {first} on: {rows[at]:R} and should be {want:R}");
                }
            }
            rows[^1].ShouldBe(-7f);
        });
    }

    private static Image Frame()
    {
        var random = new Random(8);
        var planes = new float[Channels][,];
        for (var c = 0; c < Channels; c++)
        {
            planes[c] = new float[Height, Width];
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    planes[c][y, x] = random.Next(40) == 0 ? float.NaN : (60_000f * random.NextSingle()) - 300f;
                }
            }
        }
        return new Image(planes, BitDepth.Float32, 60_000f, -300f, 0f, new ImageMeta { SensorType = SensorType.Color });
    }
}
