using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.IO;

namespace TianWen.Lib.Astrometry.Catalogs;

/// <summary>
/// What Gaia lists inside other galaxies and is no star of ours (#2974): their clouds of gas, their star clusters and their brightest stars, which a photo
/// shows as knots in the galaxy's arms. A star list made from Gaia holds them beside the stars in front of the galaxy, so what goes by that list takes the
/// galaxy's knots out with them; <see cref="Imaging.StarRemoval.CatalogFrameStars"/> leaves them off.
/// </summary>
/// <remarks>
/// <para>Baked by <c>tools/bake-galaxy-sources</c>, which says how one is told from a star: it neither moves nor has a parallax, and its light or its place is
/// not a single point's. About one entry in 25 is a faint star of ours all the same (counted in the sky beside each galaxy).</para>
/// <para>The file is gzipped: <c>TWGALSRC</c>, the schema version and the number of places as 32-bit integers, then every declination less the one before it,
/// ascending, and every right ascension, in milliarcseconds; little-endian.</para>
/// </remarks>
public sealed class GalaxySourceTable
{
    /// <summary>The table's data file, as a data file source is asked for it.</summary>
    public const string FileName = "galaxy_sources.gz";

    /// <summary>How near an entry a listed star is to be it, in arc seconds. The two are the same entry of Gaia, whose place the star databases round by less than a
    /// tenth; a second away is another star.</summary>
    public const double MatchArcsec = 0.5;

    private const int SchemaVersion = 1;
    private const double MasPerDegree = 3_600_000.0;
    private const int FullTurn = 1_296_000_000;

    private readonly int[] _dec;
    private readonly int[] _ra;

    private GalaxySourceTable(int[] dec, int[] ra) => (_dec, _ra) = (dec, ra);

    /// <summary>How many places the table holds.</summary>
    public int Count => _dec.Length;

    private static ReadOnlySpan<byte> Magic => "TWGALSRC"u8;

    /// <summary>Whether the place at <paramref name="raHours"/> (J2000, hours) and <paramref name="decDegrees"/> is one of the table's.</summary>
    public bool Holds(double raHours, double decDegrees)
    {
        var (ra, dec) = (raHours * 15 * MasPerDegree, decDegrees * MasPerDegree);
        var reach = MatchArcsec * 1000;
        var first = Array.BinarySearch(_dec, (int)Math.Ceiling(dec - reach));
        for (var i = first < 0 ? ~first : FirstOf(first); i < _dec.Length && _dec[i] <= dec + reach; i++)
        {
            var across = Math.IEEERemainder(_ra[i] - ra, FullTurn) * Math.Cos(double.DegreesToRadians(decDegrees));
            var up = _dec[i] - dec;
            if ((across * across) + (up * up) <= reach * reach)
            {
                return true;
            }
        }
        return false;
    }

    // A search among equal values answers with any one of them.
    private int FirstOf(int found)
    {
        while (found > 0 && _dec[found - 1] == _dec[found])
        {
            found--;
        }
        return found;
    }

    /// <summary>The table from <paramref name="files"/> (<see cref="DataFiles.Source"/> where null), or null where the build carries none or carries one of another schema: a reader then goes by the star list as it is.</summary>
    public static async ValueTask<GalaxySourceTable?> OpenAsync(IDataFileSource? files = null, CancellationToken cancellationToken = default)
    {
        var stream = await (files ?? DataFiles.Source).OpenAsync(FileName, cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }
        await using (stream.ConfigureAwait(false))
        {
            using var plain = new MemoryStream();
            var gzip = new GZipStream(stream, CompressionMode.Decompress);
            await using (gzip.ConfigureAwait(false))
            {
                await gzip.CopyToAsync(plain, cancellationToken).ConfigureAwait(false);
            }
            return Read(plain.GetBuffer().AsSpan(0, (int)plain.Length));
        }
    }

    private static GalaxySourceTable? Read(ReadOnlySpan<byte> bytes)
    {
        var header = Magic.Length + (2 * sizeof(int));
        if (bytes.Length < header || !bytes.StartsWith(Magic) || BinaryPrimitives.ReadInt32LittleEndian(bytes[Magic.Length..]) != SchemaVersion)
        {
            return null;
        }
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes[(Magic.Length + sizeof(int))..]);
        var rows = bytes[header..];
        if (count < 0 || rows.Length != 2L * count * sizeof(int))
        {
            throw new InvalidDataException($"{FileName} says it holds {count} places and carries {rows.Length} bytes of them.");
        }
        var dec = new int[count];
        var ra = new int[count];
        var last = 0;
        for (var i = 0; i < count; i++)
        {
            last += BinaryPrimitives.ReadInt32LittleEndian(rows[(i * sizeof(int))..]);
            dec[i] = last;
            ra[i] = BinaryPrimitives.ReadInt32LittleEndian(rows[((count + i) * sizeof(int))..]);
        }
        return new GalaxySourceTable(dec, ra);
    }

    /// <summary>Writes the table of <paramref name="places"/> (J2000, degrees), in any order.</summary>
    public static void Write(Stream destination, IEnumerable<(double RaDegrees, double DecDegrees)> places)
    {
        var rows = places.Select(static p => (Dec: (int)Math.Round(p.DecDegrees * MasPerDegree), Ra: (int)(Math.Round(p.RaDegrees * MasPerDegree) % FullTurn)))
            .Distinct().Order().ToArray();
        var bytes = new byte[Magic.Length + (2 * sizeof(int)) + (2 * rows.Length * sizeof(int))];
        Magic.CopyTo(bytes);
        var at = Magic.Length;
        Put(SchemaVersion);
        Put(rows.Length);
        var last = 0;
        foreach (var (dec, _) in rows)
        {
            Put(dec - last);
            last = dec;
        }
        foreach (var (_, ra) in rows)
        {
            Put(ra);
        }
        using var gzip = new GZipStream(destination, CompressionLevel.SmallestSize, leaveOpen: true);
        gzip.Write(bytes);

        void Put(int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value);
            at += sizeof(int);
        }
    }
}
