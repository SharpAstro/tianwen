using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.AI.Imaging;

/// <summary>
/// R16 (#2713, docs/plans/star-remover-training.md, "R16: the catalogue as input planes"): with <see cref="Options.Catalogue"/>
/// a Stars-mode export writes beside each draw tile its catalogue planes (<see cref="CataloguePlanes"/>, the runner's own
/// renderer) of the scene a catalogue would list for that draw (<see cref="CatalogueEntries"/>): a real pair's from its
/// master's plate solution, a synthetic draw's from its master's galaxies and nebulae and its own drawn stars.
/// </summary>
public static partial class DatasetDegradationExporter
{
    /// <summary>The extension of a draw's catalogue planes, beside its tile: <c>&lt;stem&gt;.cat.f16</c>, the
    /// <see cref="CataloguePlanes.Channels"/> planes of the tile's size squared as fp16, channel-major then row-major,
    /// little-endian, as a tile is stored.</summary>
    public const string CatalogueTileExtension = ".cat.f16";

    /// <summary>The stream a draw's catalogue entries are drawn from (their drops, jitter and completeness), so every other
    /// number of the draw is the one it was without them.</summary>
    private const int CatalogueStream = 0x2545f491;

    /// <summary>The catalogue file of the tile at <paramref name="tilePath"/>, beside it (<see cref="CatalogueTileExtension"/>).</summary>
    public static string CataloguePathFor(string tilePath) => WithTileExtension(tilePath, CatalogueTileExtension);

    /// <summary>What a Stars-mode session's draws are given their scenes from: its master's scene, its zero point (null with
    /// too few calibration stars, and its synthetic draws are then blank) and the aperture a drawn star's flux is read in.</summary>
    internal sealed record CatalogueDraw(CatalogueScene Master, CatalogueZeroPoint.Result? ZeroPoint, double ApertureRadiusPx,
        ClippedTopMagnitude.Relation? GiantRelation = null);

    /// <summary>Why <paramref name="options"/> cannot draw catalogue planes, or null when it can or does not ask to. The
    /// planes go beside a Stars-mode draw, the star remover's own training, and are read from the embedded catalogue, which
    /// the caller hands in.</summary>
    public static string? CatalogueRefusal(Options options)
    {
        if (!options.Catalogue)
        {
            return null;
        }
        if (options.Mode != DegradationMode.Stars)
        {
            return "the catalogue planes go beside a Stars-mode draw; give --mode stars";
        }
        return options.CatalogueDb is null ? "the catalogue planes are read from the embedded catalogue, and none was handed to the export" : null;
    }

    /// <summary>
    /// Why an export of catalogue <paramref name="version"/> (null for none) cannot go into a folder whose tile manifest's
    /// draws were written with the <paramref name="exported"/> versions, or null. One folder holds one rule: a resumed
    /// export under another would leave draws with and without planes, or of two versions, in one cache.
    /// </summary>
    internal static string? AnotherCatalogueRefusal(IReadOnlyCollection<int?> exported, int? version)
    {
        foreach (var other in exported)
        {
            if (other != version)
            {
                return $"the folder holds draws {DescribeCatalogue(other)} and this export draws them {DescribeCatalogue(version)}; "
                    + "one folder holds one rule, so export into an empty folder";
            }
        }
        return null;
    }

    private static string DescribeCatalogue(int? version)
        => version is { } v ? string.Create(CultureInfo.InvariantCulture, $"with catalogue planes of version {v}") : "with no catalogue planes";

    /// <summary>The catalogue versions the draws of the tile manifest at <paramref name="manifestPath"/> were written with.</summary>
    private static async Task<HashSet<int?>> ReadExportedCataloguesAsync(string manifestPath, CancellationToken cancellationToken)
    {
        var versions = new HashSet<int?>();
        if (!File.Exists(manifestPath))
        {
            return versions;
        }
        foreach (var line in await File.ReadAllLinesAsync(manifestPath, cancellationToken))
        {
            if (line.Length == 0)
            {
                continue;
            }
            DatasetTileExporter.TileManifestRow? row;
            try
            {
                row = JsonSerializer.Deserialize(line, DatasetDegradationJsonContext.Default.TileManifestRow);
            }
            catch (JsonException)
            {
                // A torn last line from a killed run; the manifest's own reader skips it the same way.
                continue;
            }
            if (row is not null && row.Frame != FrameClean)
            {
                versions.Add(row.CatalogueVersion);
            }
        }
        return versions;
    }

    /// <summary>The plate solution in the header of the master at <paramref name="masterPath"/>, or null where it holds none
    /// or will not read: a header read alone, not the pixels again. A master that will not read is logged with its exception
    /// (<paramref name="logger"/>), so it is told from one that holds no solution.</summary>
    internal static WCS? ReadMasterWcs(string masterPath, ILogger? logger = null)
    {
        try
        {
            using var fits = Image.OpenFitsHeader(masterPath);
            return WCS.FromFits(fits);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger?.LogWarning(e, "[degrade] the master {Master} would not read, so it has no plate solution here", masterPath);
            return null;
        }
    }

    /// <summary>The scene of a session's master from its own plate solution, said in one line.</summary>
    private static async Task<CatalogueScene> MasterSceneAsync(Options options, string sessionId, int width, int height, ILogger? logger, CancellationToken cancellationToken)
    {
        var db = options.CatalogueDb ?? throw new InvalidOperationException("the catalogue planes need the embedded catalogue");
        var wcs = ReadMasterWcs(RetainedMasterStore.PathFor(options.BakeRoot, sessionId), logger);
        var scene = await CatalogueScene.FromSolutionAsync(wcs, width, height, db, cancellationToken);
        if (scene.Solved)
        {
            logger?.LogInformation("[degrade] {Session}: catalogue planes from its plate solution, {Stars} stars to V {Max}, {Galaxies} galaxies, {Nebulae} nebulae",
                sessionId, scene.Stars.Length, CatalogueScene.MaxMagnitude, scene.Galaxies.Length, scene.Nebulae.Length);
        }
        else
        {
            logger?.LogWarning("[degrade] {Session}: its master carries no plate solution, so its draws' catalogue planes are blank (solved 0)", sessionId);
        }
        return scene;
    }

    /// <summary>A Stars-mode session's catalogue: its master's scene and its zero point on the unit scale
    /// (<see cref="CatalogueZeroPoint.Measure"/>, against the master over <paramref name="divisor"/>), said in one line.</summary>
    private static async Task<CatalogueDraw> SessionCatalogueAsync(Options options, string sessionId, Image master, float divisor, double fwhmPx,
        BitMatrix? absent, ILogger? logger, CancellationToken cancellationToken)
    {
        var scene = await MasterSceneAsync(options, sessionId, master.Width, master.Height, logger, cancellationToken);
        var zeroPoint = scene.Solved ? CatalogueZeroPoint.Measure(master, 1.0 / divisor, scene.Stars, fwhmPx, absent) : null;
        if (scene.Solved && zeroPoint is { } zp)
        {
            logger?.LogInformation("[degrade] {Session}: catalogue zero point {ZeroPoint:F2} over {Stars} stars, scatter {Scatter:F2} mag",
                sessionId, zp.ZeroPoint, zp.Stars, zp.Scatter);
        }
        else if (scene.Solved)
        {
            logger?.LogWarning("[degrade] {Session}: fewer than {Min} catalogued stars to read a zero point on, so its synthetic draws' catalogue planes are blank",
                sessionId, CatalogueZeroPoint.MinStars);
        }
        return new CatalogueDraw(scene, zeroPoint, CatalogueZeroPoint.ApertureFwhm * fwhmPx);
    }

    /// <summary>The planes of <paramref name="scene"/> for the tile of <paramref name="size"/> at (<paramref name="x0"/>,
    /// <paramref name="y0"/>) on the frame, beside the tile at <paramref name="tilePath"/>.</summary>
    private static void WriteCatalogueTile(CatalogueScene scene, int x0, int y0, int size, string tilePath)
    {
        var planes = new float[CataloguePlanes.Channels * size * size];
        CataloguePlanes.Render(scene, x0, y0, size, planes);
        WriteHalfFile(planes, CataloguePathFor(tilePath));
    }
}
