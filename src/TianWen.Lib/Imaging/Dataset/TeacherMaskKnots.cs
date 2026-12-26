using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>What <see cref="TeacherMaskKnots.LeaveOutAsync"/> did, its pixels counted inside the trainer's border alone
/// (<see cref="TeacherMaskStats.Border"/>).</summary>
/// <param name="Cells">The cache's cells.</param>
/// <param name="KnotCells">Those that such a source reaches into.</param>
/// <param name="Knots">The sources, one on several cells counted on each.</param>
/// <param name="Px">The pixels that the loss read before and does not read any more.</param>
public readonly record struct TeacherMaskKnotsStats(int Cells, int KnotCells, int Knots, long Px);

/// <summary>
/// <c>tianwen dataset teacher-mask-knots</c>'s work: the real-photo pairs' loss mask (<see cref="TeacherMaskRun"/>) with what the truth plates'
/// builder keeps left out of it, the small galaxies and knots of nebula where the star catalogue has no star
/// (<see cref="PlateSpotRepair.IsNoStar"/>, #2948). The pairs' answers are older models' pictures, and those models took such objects for stars: on
/// 48 tiles of M83's field the answers hold a hundredth or two of the light of most of them. A pair that counts there teaches the next model
/// to take them out, against the drawn stars' tiles, which keep them.
/// </summary>
public static class TeacherMaskKnots
{
    /// <summary>
    /// Writes <paramref name="outPath"/>, <paramref name="keepPath"/>'s mask without the pixels of such sources, as far as the light of each reaches
    /// (<see cref="PlateSpotRepair.KeptRadiusPx"/>), and <paramref name="outPath"/>.json, the first mask's own note with this step added.
    /// </summary>
    /// <param name="cacheFolder">The teacher's cache, only read.</param>
    /// <param name="keepPath">The mask to start from, made for that cache; its <c>.json</c> lies beside it.</param>
    /// <param name="plateRoots">The stores that hold the star tables of the cache's photos (<c>plates/&lt;stem&gt;_plate.stars.csv</c>), the first that has
    /// a photo's is taken. The table has to be of the very stack that the pair was cut from: its places are that stack's pixels.</param>
    /// <param name="outPath">The mask to write.</param>
    public static async Task<TeacherMaskKnotsStats> LeaveOutAsync(string cacheFolder, string keepPath, IReadOnlyList<string> plateRoots, string outPath,
        CancellationToken cancellationToken = default)
    {
        using var cache = TeacherCache.Open(cacheFolder, withTiles: false);
        const int size = TeacherPairMask.Tile;
        var plane = size * size;
        var expected = (long)cache.Cells * cache.Draws * plane;
        if (new FileInfo(keepPath).Length is var length && length != expected)
        {
            throw new InvalidDataException($"{keepPath}: {length} bytes, a mask of this cache is {expected}");
        }
        var note = JsonNode.Parse(await File.ReadAllTextAsync(keepPath + ".json", cancellationToken)) as JsonObject
            ?? throw new InvalidDataException($"{keepPath}.json: not a mask's note");
        if (note["keys_sha256"]?.GetValue<string>() is var stated && stated != cache.KeysSha256)
        {
            throw new InvalidDataException($"{keepPath} was made for another cache (its keys are {stated}, this one's {cache.KeysSha256})");
        }
        if (Path.GetFullPath(outPath) == Path.GetFullPath(keepPath))
        {
            throw new InvalidDataException($"{outPath}: the mask it starts from is not written over");
        }
        if (Path.GetFullPath(outPath).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheFolder)) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{outPath}: inside the cache folder; the cache is never written to");
        }

        var knots = new Dictionary<string, List<(double X, double Y, double Radius)>>(StringComparer.Ordinal);
        foreach (var session in cache.Keys.Select(static key => key.Session).Distinct(StringComparer.Ordinal))
        {
            knots[session] = await KnotsOfAsync(session, plateRoots, cancellationToken);
        }

        var (knotCells, reached, px) = (0, 0, 0L);
        await using (var input = new FileStream(keepPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
        await using (var output = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            var mask = new byte[plane];
            for (var cell = 0; cell < cache.Cells; cell++)
            {
                var key = cache.Keys[cell];
                List<(double X, double Y, double Radius)> here = [.. knots[key.Session]
                    .Select(knot => (X: knot.X - key.X, Y: knot.Y - key.Y, knot.Radius))
                    .Where(static knot => knot.X + knot.Radius >= 0 && knot.Y + knot.Radius >= 0 && knot.X - knot.Radius <= size - 1 && knot.Y - knot.Radius <= size - 1)];
                knotCells += here.Count > 0 ? 1 : 0;
                reached += here.Count;
                for (var draw = 0; draw < cache.Draws; draw++)
                {
                    await input.ReadExactlyAsync(mask, cancellationToken);
                    foreach (var (kx, ky, radius) in here)
                    {
                        px += LeaveOut(mask, size, kx, ky, radius, counts: draw == 0);
                    }
                    await output.WriteAsync(mask, cancellationToken);
                }
            }
        }

        note["kept_knots"] = new JsonObject
        {
            ["rule"] = "a source that the truth plates' builder kept because the star catalogue has no star there is out of the loss as far as its light reaches",
            ["from"] = keepPath,
            ["plates"] = new JsonArray([.. plateRoots.Select(static root => (JsonNode?)JsonValue.Create(root))]),
            ["cells"] = knotCells,
            ["sources"] = reached,
            ["px"] = px,
        };
        await File.WriteAllTextAsync(outPath + ".json", note.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        return new TeacherMaskKnotsStats(cache.Cells, knotCells, reached, px);
    }

    /// <summary>The places and reaches of the sources of <paramref name="session"/>'s photo that are no stars.</summary>
    private static async Task<List<(double X, double Y, double Radius)>> KnotsOfAsync(string session, IReadOnlyList<string> plateRoots, CancellationToken cancellationToken)
    {
        var stem = DatasetPlateRepair.StemOf(session);
        foreach (var root in plateRoots)
        {
            var plates = Path.Combine(root, "plates");
            var table = StarlessCatalogue.PathFor(plates, stem);
            if (!File.Exists(table))
            {
                continue;
            }
            var stars = await StarlessCatalogue.ReadAsync(table, cancellationToken);
            if (stars.All(static star => star.Catalogue == CatalogueWord.Silent))
            {
                throw new InvalidDataException($"{table}: the star catalogue was not asked (an older plate, or a photo without a plate solution), so it cannot say what is no star");
            }
            var profile = await StarlessFieldProfile.ReadAsync(StarlessFieldProfile.PathFor(plates, stem), cancellationToken)
                ?? throw new InvalidDataException($"{table}: no profile beside it, so the width of the photo's stars is not known");
            return [.. stars.Where(static star => PlateSpotRepair.IsNoStar(star))
                .Select(star => ((double)star.X, (double)star.Y, PlateSpotRepair.KeptRadiusPx(star, profile.Luminance.Fwhm)))];
        }
        throw new InvalidDataException($"'{session}': no star table in {string.Join(", ", plateRoots)}, so what its answers took for stars would go on counting");
    }

    /// <summary>Takes the disc out of the mask; returns how many pixels inside the border the loss read there before (0 with <paramref name="counts"/> off).</summary>
    private static long LeaveOut(byte[] mask, int size, double kx, double ky, double radius, bool counts)
    {
        var taken = 0L;
        const int border = TeacherMaskStats.Border;
        for (var y = Math.Max(0, (int)Math.Ceiling(ky - radius)); y <= Math.Min(size - 1, (int)Math.Floor(ky + radius)); y++)
        {
            for (var x = Math.Max(0, (int)Math.Ceiling(kx - radius)); x <= Math.Min(size - 1, (int)Math.Floor(kx + radius)); x++)
            {
                var at = (y * size) + x;
                if (mask[at] != 0 && ((x - kx) * (x - kx)) + ((y - ky) * (y - ky)) <= radius * radius)
                {
                    mask[at] = 0;
                    taken += counts && x >= border && y >= border && x < size - border && y < size - border ? 1 : 0;
                }
            }
        }
        return taken;
    }
}
