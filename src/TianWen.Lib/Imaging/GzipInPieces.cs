using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Writes a gzip file whose data is compressed in pieces, several side by side: a stream to write to, as <see cref="GZipStream"/> is. What comes out is one ordinary gzip file, which every reader takes.
/// </summary>
/// <remarks>
/// <para>Compressing a map beside a master goes at some 23 MB a second on one thread. The two maps of a mosaic of 77 megapixels are 0.9 GB.</para>
/// <para>Each piece is deflated by itself and then flushed to a whole byte, WITHOUT the mark that ends the data, so the pieces follow each other as the blocks of one deflate stream; an empty last block
/// ends it. RFC 1952 would allow a member of its own for each, but then a reader has to know that it must go on after the first.</para>
/// <para>A piece cannot refer back to what lies before it, which makes a map a hundred-thousandth larger. The data is cut by its place alone, so a file is the same whatever the number of threads.</para>
/// </remarks>
internal sealed class GzipInPieces : Stream
{
    /// <summary>The data in one piece.</summary>
    internal const int PieceBytes = 1 << 20;

    /// <summary>More pieces than this are never held at once, each as it is and compressed.</summary>
    private const int MostAtOnce = 16;

    // What deflate's own flush leaves out: an empty last block, by the fixed code.
    private static ReadOnlySpan<byte> EmptyLastBlock => [0x03, 0x00];

    private readonly Stream _target;
    private readonly CompressionLevel _level;
    private readonly ScratchMemory<byte> _pieces;
    private readonly (MemoryStream Packed, int Length)[] _packed;
    private readonly Crc32 _crc = new Crc32();
    private int _filled;
    private long _length;
    private bool _ended;

    /// <param name="target">Where the file goes; it stays the caller's.</param>
    /// <param name="level">How hard each piece is compressed.</param>
    /// <param name="atOnce">How many pieces are compressed at once; null for one a thread of this computer. It changes the time alone.</param>
    public GzipInPieces(Stream target, CompressionLevel level = CompressionLevel.Optimal, int? atOnce = null)
    {
        _target = target;
        _level = level;
        _packed = new (MemoryStream, int)[Math.Clamp(atOnce ?? Environment.ProcessorCount, 1, MostAtOnce)];
        for (var i = 0; i < _packed.Length; i++)
        {
            _packed[i] = (new MemoryStream(), 0);
        }
        _pieces = ScratchMemory.Rent<byte>(_packed.Length * PieceBytes);
        // Deflate, no name, no time, an operating system that is not stated.
        target.Write([0x1F, 0x8B, 8, 0, 0, 0, 0, 0, 0, 0xFF]);
    }

    /// <inheritdoc/>
    public override bool CanRead => false;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => !_ended;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <inheritdoc/>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_ended, this);
        _crc.Append(buffer);
        _length += buffer.Length;
        while (!buffer.IsEmpty)
        {
            var room = _pieces.AsSpan()[_filled..];
            var taken = Math.Min(room.Length, buffer.Length);
            buffer[..taken].CopyTo(room);
            buffer = buffer[taken..];
            _filled += taken;
            if (taken == room.Length)
            {
                WritePieces();
            }
        }
    }

    /// <summary>Does nothing: a piece is written once it is whole, and the last one when the stream is disposed.</summary>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_ended)
        {
            _ended = true;
            try
            {
                WritePieces();
                _target.Write(EmptyLastBlock);
                Span<byte> tail = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(tail, _crc.GetCurrentHashAsUInt32());
                BinaryPrimitives.WriteUInt32LittleEndian(tail[4..], unchecked((uint)_length));
                _target.Write(tail);
            }
            finally
            {
                ((IDisposable)_pieces).Dispose();
            }
        }
        base.Dispose(disposing);
    }

    private void WritePieces()
    {
        var count = (_filled + PieceBytes - 1) / PieceBytes;
        ParallelFor.Run(count, i =>
        {
            var packed = _packed[i].Packed;
            packed.SetLength(0);
            // What disposing it adds is the mark that ends the data, so the length is read before.
            using var deflate = new DeflateStream(packed, _level, leaveOpen: true);
            var from = i * PieceBytes;
            deflate.Write(_pieces.AsSpan()[from..Math.Min(from + PieceBytes, _filled)]);
            deflate.Flush();
            _packed[i].Length = (int)packed.Length;
        });
        for (var i = 0; i < count; i++)
        {
            var (packed, length) = _packed[i];
            _target.Write(packed.GetBuffer().AsSpan(0, length));
        }
        _filled = 0;
    }
}
