using System;
using System.Buffers.Binary;
using static TianWen.Lib.Astrometry.Catalogs.CatalogUtils;

namespace TianWen.Lib.Astrometry.Catalogs;

/// <summary>
/// The Tycho-2 star of each number of another star catalogue, as <c>hip_to_tyc.bin</c> and <c>hd_to_tyc.bin</c> have it:
/// five bytes a number (TYC1 and TYC2 little-endian, TYC3), all zero for a number without a star.
/// </summary>
/// <remarks>
/// A record is read when its number is asked for. All 479,487 of them used to be turned into catalogue indices at every
/// start: 118 ms on the desktop, where another thread did it, and on the page's one thread in a browser
/// (<c>docs/plans/web-showcase.md</c>, "What a returning visitor waits for").
/// </remarks>
internal sealed class Tycho2CrossReference(byte[] records)
{
    private const int RecordSize = 5;

    /// <summary>The highest number there is a record for.</summary>
    public int Count { get; } = records.Length / RecordSize;

    /// <summary>The star of <paramref name="number"/>, which counts from 1; false where it has none.</summary>
    public bool TryGet(int number, out ushort tyc1, out ushort tyc2, out byte tyc3)
    {
        if (number <= 0 || number > Count)
        {
            (tyc1, tyc2, tyc3) = (0, 0, 0);
            return false;
        }

        var record = Record(number);
        tyc1 = BinaryPrimitives.ReadUInt16LittleEndian(record);
        tyc2 = BinaryPrimitives.ReadUInt16LittleEndian(record[2..]);
        tyc3 = record[4];
        return tyc1 != 0 || tyc2 != 0 || tyc3 != 0;
    }

    /// <summary>The star of <paramref name="number"/> as its catalogue index, 0 where it has none.</summary>
    public CatalogIndex IndexOf(int number)
        => TryGet(number, out var tyc1, out var tyc2, out var tyc3) ? Tyc2CatalogIndex(Catalog.Tycho2, tyc1, tyc2, tyc3) : 0;

    /// <summary>
    /// Gives <paramref name="number"/> a star where it has none: a number of several stars has no record here, and is in
    /// a file of its own.
    /// </summary>
    public void SetIfNone(int number, ushort tyc1, ushort tyc2, byte tyc3)
    {
        if (number <= 0 || number > Count || TryGet(number, out _, out _, out _))
        {
            return;
        }

        var record = Record(number);
        BinaryPrimitives.WriteUInt16LittleEndian(record, tyc1);
        BinaryPrimitives.WriteUInt16LittleEndian(record[2..], tyc2);
        record[4] = tyc3;
    }

    private Span<byte> Record(int number) => records.AsSpan((number - 1) * RecordSize, RecordSize);
}
