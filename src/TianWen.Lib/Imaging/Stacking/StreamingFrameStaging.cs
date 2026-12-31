using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using TianWen.Lib.Geometry;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Disk-backed staging for warped frames during stacking. Header byte 12 is
/// a flag field that selects layout + pixel type:
/// <list type="bullet">
///   <item><b>0 (float32, full canvas)</b>: 16-byte header (channels / height /
///         width / flags), then channels * h * w float32 LE.</item>
///   <item><b>1 = <see cref="FlagHasFootprint"/> (float32 + footprint)</b>:
///         32-byte header (footprint origin/size in bytes 16..31), then
///         channels * footprintH * footprintW float32. Reader NaN-pads
///         outside footprint.</item>
///   <item><b>2 = <see cref="FlagHalfPrecision"/> (float16, full canvas)</b>:
///         16-byte header, then channels * h * w float16 (System.Half) LE.
///         Reader unpacks Half-&gt;float on stripe reads.</item>
///   <item><b>3 = both (float16 + footprint)</b>: 32-byte header, footprint
///         data in float16. (Combo deferred until both individual strategies
///         have shipped; reader code path already handles it.)</item>
/// </list>
/// </summary>
public static class StreamingFrameStaging
{
    /// <summary>Base header size in bytes (channels / height / width / flags).</summary>
    public const int HeaderBytesV1 = 16;

    /// <summary>Extended header size when <see cref="FlagHasFootprint"/> is set.
    /// Bytes 16..31 carry footprint origin (x, y) + size (w, h).</summary>
    public const int HeaderBytesV2 = 32;

    /// <summary>Legacy compat alias for <see cref="HeaderBytesV1"/>.</summary>
    public const int HeaderBytes = HeaderBytesV1;

    /// <summary>Legacy compat: no flags set, float32 full canvas.</summary>
    public const byte VersionV1 = 0;

    /// <summary>Legacy compat: <see cref="FlagHasFootprint"/> only,
    /// float32 + footprint.</summary>
    public const byte VersionV2WithFootprint = FlagHasFootprint;

    /// <summary>Flag bit indicating bytes 16..31 carry footprint metadata
    /// and pixel data is footprint-sized rather than full canvas.</summary>
    public const byte FlagHasFootprint = 0x01;

    /// <summary>Flag bit indicating pixel data is stored as
    /// <see cref="System.Half"/> (2 bytes/pixel) rather than float32.
    /// Reader unpacks to float on read.</summary>
    public const byte FlagHalfPrecision = 0x02;

    /// <summary>Writes <paramref name="image"/>'s pixels to <paramref name="path"/>
    /// in the v1 (full-canvas) staging format.</summary>
    public static void Write(Image image, string path)
    {
        var (channels, width, height) = image.Shape;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1 << 20);
        Span<byte> header = stackalloc byte[HeaderBytesV1];
        BitConverter.TryWriteBytes(header[0..4], channels);
        BitConverter.TryWriteBytes(header[4..8], height);
        BitConverter.TryWriteBytes(header[8..12], width);
        // bytes 12..15 reserved -- zero from stackalloc (byte 12 = VersionV1)
        fs.Write(header);

        for (var ch = 0; ch < channels; ch++)
        {
            var bytes = MemoryMarshal.AsBytes(image.GetChannelSpan(ch));
            fs.Write(bytes);
        }
    }

    /// <summary>
    /// Writes only the <paramref name="footprint"/> sub-region of <paramref name="image"/>
    /// to <paramref name="path"/> in the v2 staging format. Useful when the
    /// warped frame has NaN edges from the canvas-overhang regions where the
    /// source didn't cover -- staging only the non-NaN footprint trims disk
    /// usage 5-50% depending on frame motion.
    /// </summary>
    /// <param name="image">Canvas-sized warped frame.</param>
    /// <param name="path">Output file path.</param>
    /// <param name="footprint">Sub-rectangle of the canvas to actually persist.
    /// Must be entirely within <paramref name="image"/>'s shape.</param>
    /// <exception cref="ArgumentException">Footprint out of canvas bounds.</exception>
    public static void WriteWithFootprint(Image image, string path, PixelRect footprint)
    {
        var (channels, canvasWidth, canvasHeight) = image.Shape;
        if (footprint.X < 0 || footprint.Y < 0
            || footprint.Right > canvasWidth || footprint.Bottom > canvasHeight
            || footprint.Width <= 0 || footprint.Height <= 0)
        {
            throw new ArgumentException(
                $"Footprint {footprint} out of canvas bounds [0,0)-({canvasWidth},{canvasHeight}).",
                nameof(footprint));
        }

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1 << 20);
        Span<byte> header = stackalloc byte[HeaderBytesV2];
        BitConverter.TryWriteBytes(header[0..4], channels);
        BitConverter.TryWriteBytes(header[4..8], canvasHeight);
        BitConverter.TryWriteBytes(header[8..12], canvasWidth);
        header[12] = VersionV2WithFootprint;
        // bytes 13..15 reserved (zero from stackalloc)
        BitConverter.TryWriteBytes(header[16..20], footprint.X);
        BitConverter.TryWriteBytes(header[20..24], footprint.Y);
        BitConverter.TryWriteBytes(header[24..28], footprint.Width);
        BitConverter.TryWriteBytes(header[28..32], footprint.Height);
        fs.Write(header);

        // Pixel data: for each channel, footprint.Height rows of footprint.Width floats, in one piece where they lie in one.
        for (var ch = 0; ch < channels; ch++)
        {
            var plane = image.GetChannelSpan(ch);
            if (footprint.Width == canvasWidth)
            {
                fs.Write(MemoryMarshal.AsBytes(plane.Slice(footprint.Y * canvasWidth, footprint.Height * canvasWidth)));
                continue;
            }
            for (var y = footprint.Y; y < footprint.Bottom; y++)
            {
                fs.Write(MemoryMarshal.AsBytes(plane.Slice((y * canvasWidth) + footprint.X, footprint.Width)));
            }
        }
    }

    // Turned into halves and written in pieces of a megabyte.
    private const int HalvesAtOnce = 1 << 19;

    /// <summary>
    /// Writes <paramref name="image"/>'s pixels to <paramref name="path"/> as
    /// <see cref="System.Half"/> (float16) -- half the bytes of float32 at a
    /// 10-bit mantissa cost. Suitable for staging in disk-constrained
    /// environments; quantisation noise sits below typical sensor read noise.
    /// Reader unpacks Half-&gt;float on stripe reads so the integrator is
    /// unchanged.
    ///
    /// <para><b>The conversion saturates at ±<see cref="Half.MaxValue"/> (65,504) instead of
    /// overflowing to ±Inf, and that clamp is load-bearing.</b> A calibrated frame legitimately
    /// exceeds the Half range: a N.I.N.A. 16-bit light peaks at 65,532 before calibration, and
    /// flat division at a vignetted saturated star core pushes it higher still. A bare
    /// <c>(Half)</c> cast turns every such pixel into +Inf, integration then averages the Inf
    /// into the master (Inf where those samples dominate, NaN where the rejection math meets
    /// Inf-Inf), and everything derived from the master's MaxValue collapses -- measured
    /// 2026-08-11 on the real archive: 5 of 50 dataset sessions had their masters poisoned at
    /// exactly the saturated star cores and all 1,500 of their master tiles quantised to zero,
    /// while the zero-skew parity gate stayed green (zeros compare equal to zeros). A saturated
    /// core clamped to 65,504 is the honest value: the pixel was saturated at capture; the
    /// sensor never knew the true flux either.</para>
    ///
    /// <para>NaN passes through unchanged, deliberately: the warp fills the out-of-footprint
    /// border with NaN as its no-coverage marker, and both clamp comparisons are false for NaN.</para>
    /// </summary>
    public static void WriteHalf(Image image, string path)
    {
        var (channels, width, height) = image.Shape;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0);
        Span<byte> header = stackalloc byte[HeaderBytesV1];
        BitConverter.TryWriteBytes(header[0..4], channels);
        BitConverter.TryWriteBytes(header[4..8], height);
        BitConverter.TryWriteBytes(header[8..12], width);
        header[12] = FlagHalfPrecision;
        // bytes 13..15 reserved (zero)
        fs.Write(header);

        using var buffer = ArrayPoolHelper.Rent<Half>(Math.Min(HalvesAtOnce, width * height));
        for (var ch = 0; ch < channels; ch++)
        {
            for (var plane = image.GetChannelSpan(ch); plane.Length > 0;)
            {
                var halves = buffer.AsSpan(0, Math.Min(HalvesAtOnce, plane.Length));
                HalfRows.ToHalf(plane[..halves.Length], halves);
                fs.Write(MemoryMarshal.AsBytes(halves));
                plane = plane[halves.Length..];
            }
        }
    }
}

/// <summary>
/// Read-only random-access view into a <see cref="StreamingFrameStaging"/> file, or a frame that is held in
/// memory with no file behind it: as a file of half precision would give it back (<see cref="HalfInMemory"/>),
/// or as the <see cref="Image"/> it is (<see cref="InMemoryOnly"/>). Supports both v1 (full-canvas) and v2
/// (footprint-cropped) on-disk layouts; callers see canvas-sized stripes
/// either way (v2 stripes NaN-padded outside the footprint region). Several threads may read at once.
/// </summary>
/// <remarks>
/// A frame comes back the same from memory as from its file, so how many of them the memory took is no part of a stack's
/// result. Until 2026-12-31 a frame on the disk was read from the picture it had been written from for as long as the garbage
/// collector left that alive, in single precision, and from its file in half precision after that: the same stack came out
/// different in its last digits from run to run.
/// </remarks>
public sealed class StreamingFrameReader : IDisposable
{
    // One of these three has the samples.
    private readonly SafeFileHandle? _file;
    private readonly ScratchMemory<Half>[]? _halves; // [channel], the whole canvas
    private readonly Image? _image;

    private readonly bool _ownsTheImage;
    private readonly bool _isHalf;
    private readonly PixelRect _footprint;
    private readonly long _firstSample; // where the file's samples begin

    // The rows of a channel that were read ahead, those within the footprint, as the file has them.
    private ScratchMemory<byte>? _ahead;
    private (int Channel, int First, int End) _rowsAhead;
    private int _timesRead;

    public string Path { get; }
    public int Channels { get; }
    /// <summary>Canvas height. For v1 files this equals the file height; for
    /// v2 files the on-disk channel is footprint-sized but stripes returned to
    /// callers are canvas-sized.</summary>
    public int Height { get; }
    /// <summary>Canvas width. See <see cref="Height"/>.</summary>
    public int Width { get; }

    /// <summary>Bytes one canvas-sized channel plane would occupy. Kept for
    /// backward compatibility with callers that compute output buffer sizes
    /// from this; the actual on-disk channel for v2 is smaller.</summary>
    public long ChannelBytes => (long)Height * Width * sizeof(float);

    /// <summary>
    /// Build an in-memory-only reader. No staging file is opened (or required);
    /// every <see cref="ReadStripe"/> call slices directly from
    /// <paramref name="image"/>, which stays its owner's.
    /// </summary>
    public static StreamingFrameReader InMemoryOnly(Image image) => new(image, new PixelRect(0, 0, image.Width, image.Height), ownsTheImage: false, halves: null);

    /// <summary>The same for a frame that is given to the reader, which releases it when it is disposed. It reads back as its <see cref="StreamingFrameStaging.WriteWithFootprint"/> file would: nothing lies
    /// outside <paramref name="footprint"/>.</summary>
    internal static StreamingFrameReader AdoptInMemory(Image image, PixelRect footprint) => new(image, footprint, ownsTheImage: true, halves: null);

    /// <summary>A copy of <paramref name="image"/> in memory that reads back as its <see cref="StreamingFrameStaging.WriteHalf"/> file would, in half the room of the frame itself.</summary>
    internal static StreamingFrameReader HalfInMemory(Image image)
    {
        var halves = new ScratchMemory<Half>[image.ChannelCount];
        for (var ch = 0; ch < halves.Length; ch++)
        {
            var plane = image.GetChannelSpan(ch);
            halves[ch] = ScratchMemory.Rent<Half>(plane.Length);
            HalfRows.ToHalf(plane, halves[ch].AsSpan());
        }
        return new StreamingFrameReader(image, new PixelRect(0, 0, image.Width, image.Height), ownsTheImage: false, halves);
    }

    private StreamingFrameReader(Image image, PixelRect footprint, bool ownsTheImage, ScratchMemory<Half>[]? halves)
    {
        Path = string.Empty;
        (Channels, Width, Height) = image.Shape;
        _footprint = footprint;
        (_image, _ownsTheImage, _halves) = (halves is null ? image : null, ownsTheImage, halves);
    }

    public StreamingFrameReader(string path)
    {
        Path = path;
        _file = File.OpenHandle(path);
        Span<byte> header = stackalloc byte[StreamingFrameStaging.HeaderBytesV2];
        ReadExactly(header[..StreamingFrameStaging.HeaderBytesV1], 0);
        Channels = BitConverter.ToInt32(header[0..4]);
        Height = BitConverter.ToInt32(header[4..8]);
        Width = BitConverter.ToInt32(header[8..12]);
        var flags = header[12];
        _isHalf = (flags & StreamingFrameStaging.FlagHalfPrecision) != 0;

        if (Channels <= 0 || Height <= 0 || Width <= 0)
        {
            throw new InvalidDataException(
                $"Bad streaming-staging header: c={Channels}, h={Height}, w={Width} in {path}.");
        }

        // Reject unknown flag bits so future format extensions don't get
        // silently misinterpreted by an old reader.
        const byte KnownFlags = StreamingFrameStaging.FlagHasFootprint | StreamingFrameStaging.FlagHalfPrecision;
        if ((flags & ~KnownFlags) != 0)
        {
            throw new InvalidDataException($"Unknown staging flags 0x{flags:X2} in {path}.");
        }

        if ((flags & StreamingFrameStaging.FlagHasFootprint) == 0)
        {
            // No footprint: file pixel data spans the full canvas.
            _footprint = new PixelRect(0, 0, Width, Height);
            _firstSample = StreamingFrameStaging.HeaderBytesV1;
            return;
        }

        ReadExactly(header[StreamingFrameStaging.HeaderBytesV1..], StreamingFrameStaging.HeaderBytesV1);
        _footprint = new PixelRect(BitConverter.ToInt32(header[16..20]), BitConverter.ToInt32(header[20..24]), BitConverter.ToInt32(header[24..28]), BitConverter.ToInt32(header[28..32]));
        _firstSample = StreamingFrameStaging.HeaderBytesV2;
        if (_footprint.X < 0 || _footprint.Y < 0
            || _footprint.Width <= 0 || _footprint.Height <= 0
            || _footprint.Right > Width
            || _footprint.Bottom > Height)
        {
            throw new InvalidDataException(
                $"Bad footprint: origin=({_footprint.X},{_footprint.Y}) " +
                $"size=({_footprint.Width}x{_footprint.Height}) on canvas {Width}x{Height} in {path}.");
        }
    }

    /// <summary>How often this frame's file was asked for samples: a disk that has to seek takes its time for each. Told for the tests.</summary>
    internal int TimesRead => Volatile.Read(ref _timesRead);

    /// <summary>The bytes that a sample takes in this frame's file; 0 for a frame in memory.</summary>
    internal int BytesPerSampleInItsFile => _file is null ? 0 : _isHalf ? sizeof(short) : sizeof(float);

    /// <summary>
    /// Reads rows of a frame's file in one piece: from then on <see cref="ReadStripe"/> has them from memory, until the next such call. Nothing is to be done for a frame that is in memory. It is the one call here
    /// that nobody may read beside.
    /// </summary>
    internal void ReadAhead(int channel, int rowStart, int rowCount)
    {
        var (first, end) = (Math.Max(rowStart, _footprint.Y), Math.Min(rowStart + rowCount, _footprint.Bottom));
        if (_file is null || end <= first)
        {
            return;
        }
        var length = (end - first) * _footprint.Width * BytesPerSampleInItsFile;
        if (_ahead is null || _ahead.AsSpan().Length < length)
        {
            ((IDisposable?)_ahead)?.Dispose();
            _ahead = ScratchMemory.Rent<byte>(length);
        }
        // What was there before is written over, also by a read that then fails.
        _rowsAhead = default;
        Interlocked.Increment(ref _timesRead);
        ReadExactly(_ahead.AsSpan()[..length], PlaceOf(channel, first));
        _rowsAhead = (channel, first, end);
    }

    // Where the file has the first sample of a row within the footprint.
    private long PlaceOf(int channel, int row) => _firstSample + ((((long)channel * _footprint.Height) + (row - _footprint.Y)) * _footprint.Width * BytesPerSampleInItsFile);

    /// <summary>Reads <paramref name="rowCount"/> consecutive canvas rows
    /// starting at <paramref name="rowStart"/> from <paramref name="channel"/>
    /// into <paramref name="destination"/>. For v2 frames, rows outside the
    /// footprint are filled with NaN so the integrator's NaN-skipping handles
    /// them uniformly. Destination span must hold at least
    /// <c>rowCount * Width</c> floats.</summary>
    public void ReadStripe(int channel, int rowStart, int rowCount, Span<float> destination)
    {
        if ((uint)channel >= (uint)Channels)
            throw new ArgumentOutOfRangeException(nameof(channel));
        if ((uint)rowStart >= (uint)Height || rowStart + rowCount > Height)
            throw new ArgumentOutOfRangeException(nameof(rowStart));
        if (destination.Length < rowCount * Width)
            throw new ArgumentException("Destination span too small for the requested stripe.", nameof(destination));

        var stripe = destination[..(rowCount * Width)];
        if (_halves is { } halves)
        {
            HalfRows.ToSingle(halves[channel].AsSpan().Slice(rowStart * Width, stripe.Length), stripe);
            return;
        }

        // Only within the footprint is there anything, and a file has no more than that.
        var (first, end) = (Math.Max(rowStart, _footprint.Y), Math.Min(rowStart + rowCount, _footprint.Bottom));
        if (_footprint.Width < Width || end - first < rowCount)
        {
            stripe.Fill(float.NaN);
        }
        if (end <= first)
        {
            return;
        }
        var rows = stripe[((first - rowStart) * Width)..];
        if (_image is { } image)
        {
            var plane = image.GetChannelSpan(channel).Slice(first * Width, (end - first) * Width);
            if (_footprint.Width == Width)
            {
                plane.CopyTo(rows);
                return;
            }
            for (var at = _footprint.X; at < plane.Length; at += Width)
            {
                plane.Slice(at, _footprint.Width).CopyTo(rows[at..]);
            }
            return;
        }

        var bytesOfARow = _footprint.Width * BytesPerSampleInItsFile;
        var length = (end - first) * bytesOfARow;
        if (_ahead is { } ahead && channel == _rowsAhead.Channel && first >= _rowsAhead.First && end <= _rowsAhead.End)
        {
            Unpack(ahead.AsSpan().Slice((first - _rowsAhead.First) * bytesOfARow, length), rows);
            return;
        }
        using var read = ArrayPoolHelper.Rent<byte>(length);
        Interlocked.Increment(ref _timesRead);
        ReadExactly(read.AsSpan(0, length), PlaceOf(channel, first));
        Unpack(read.AsSpan(0, length), rows);
    }

    // Rows of the footprint as the file has them, into rows of the canvas.
    private void Unpack(ReadOnlySpan<byte> bytes, Span<float> rows)
    {
        var bytesOfARow = _footprint.Width * BytesPerSampleInItsFile;
        for (var r = 0; r * bytesOfARow < bytes.Length; r++)
        {
            var row = rows.Slice((r * Width) + _footprint.X, _footprint.Width);
            var staged = bytes.Slice(r * bytesOfARow, bytesOfARow);
            if (_isHalf)
            {
                HalfRows.ToSingle(MemoryMarshal.Cast<byte, Half>(staged), row);
            }
            else
            {
                MemoryMarshal.Cast<byte, float>(staged).CopyTo(row);
            }
        }
    }

    private void ReadExactly(Span<byte> bytes, long at)
    {
        if (_file is not { } file)
        {
            throw new InvalidOperationException("a frame that is held in memory has no file to be read from");
        }
        while (bytes.Length > 0)
        {
            var read = RandomAccess.Read(file, bytes, at);
            if (read == 0)
            {
                throw new EndOfStreamException($"{Path} ends at byte {at}, before the samples that its header promises.");
            }
            bytes = bytes[read..];
            at += read;
        }
    }

    public void Dispose()
    {
        _file?.Dispose();
        ((IDisposable?)_ahead)?.Dispose();
        _ahead = null;
        foreach (IDisposable held in _halves ?? [])
        {
            held.Dispose();
        }
        if (_ownsTheImage)
        {
            _image?.Release();
        }
    }
}
