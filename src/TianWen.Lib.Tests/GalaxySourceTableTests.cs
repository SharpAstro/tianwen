using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What Gaia lists inside other galaxies and is no star of ours (#2974): the table <c>tools/bake-galaxy-sources</c> writes, and the star list that leaves its places off.
/// </summary>
public sealed class GalaxySourceTableTests : IDisposable
{
    // On M83, by Gaia DR3: a star cluster beside its nucleus and a knot of an arm (neither moves; their light is spread), and a star of ours of magnitude 10.5 in front.
    private static readonly (double RaDegrees, double DecDegrees) Cluster = (204.251402, -29.866203);
    private static readonly (double RaDegrees, double DecDegrees) Knot = (204.223053, -29.886379);
    private static readonly (double RaDegrees, double DecDegrees) Star = (204.311341, -29.937960);

    // Another star of ours there, of magnitude 14.8, with a false companion 0.75 arc seconds beside it that Gaia lists without a motion.
    private static readonly (double RaDegrees, double DecDegrees) StarWithACompanion = (204.265372, -29.955675);

    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    private sealed class Only(byte[]? table) : IDataFileSource
    {
        public ValueTask<Stream?> OpenAsync(string fileName, CancellationToken cancellationToken = default) => new(OpenIfAtHand(fileName));

        public Stream? OpenIfAtHand(string fileName) => table is not null && fileName == GalaxySourceTable.FileName ? new MemoryStream(table) : null;
    }

    private static Only TableOf(params (double RaDegrees, double DecDegrees)[] places)
    {
        using var stream = new MemoryStream();
        GalaxySourceTable.Write(stream, places);
        return new Only(stream.ToArray());
    }

    [Fact]
    public async Task ItHoldsEveryPlaceWrittenAndNoneBesideThem()
    {
        // The turn of the right ascension, a high declination, two places of one declination, and one written twice.
        (double Ra, double Dec)[] places = [(359.99995, 10), (0.00005, 20), (150, 89.5), (30, -45), (210, -45), (210, -45), (204.25, -29.87)];

        var table = (await GalaxySourceTable.OpenAsync(TableOf(places), TestContext.Current.CancellationToken)).ShouldNotBeNull();

        table.Count.ShouldBe(6);
        foreach (var (ra, dec) in places)
        {
            var across = 1 / Math.Cos(double.DegreesToRadians(dec));
            table.Holds(ra / 15, dec).ShouldBeTrue($"{ra} {dec}");
            table.Holds(((ra + (across * 0.3 / 3600) + 360) % 360) / 15, dec - (0.3 / 3600)).ShouldBeTrue($"{ra} {dec}, 0.42 arc seconds off");
            table.Holds(((ra - (across * 0.3 / 3600) + 360) % 360) / 15, dec + (0.3 / 3600)).ShouldBeTrue($"{ra} {dec}, 0.42 arc seconds off to the other side");
            table.Holds(ra / 15, dec + (0.8 / 3600)).ShouldBeFalse($"{ra} {dec}, 0.8 arc seconds north");
            table.Holds((ra + (across * 0.8 / 3600)) / 15, dec).ShouldBeFalse($"{ra} {dec}, 0.8 arc seconds east");
        }
        table.Holds(12, 0).ShouldBeFalse();
    }

    [Fact]
    public async Task TheTableTheProgramCarriesKnowsM83sKnotsFromTheStarsInFrontOfIt()
    {
        var table = (await GalaxySourceTable.OpenAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();

        table.Count.ShouldBeGreaterThan(10_000);
        table.Holds(Cluster.RaDegrees / 15, Cluster.DecDegrees).ShouldBeTrue();
        table.Holds(Knot.RaDegrees / 15, Knot.DecDegrees).ShouldBeTrue();
        table.Holds(Star.RaDegrees / 15, Star.DecDegrees).ShouldBeFalse();
        table.Holds(StarWithACompanion.RaDegrees / 15, StarWithACompanion.DecDegrees).ShouldBeFalse();
        table.Holds((StarWithACompanion.RaDegrees + (0.75 / 3600 / 0.8665)) / 15, StarWithACompanion.DecDegrees).ShouldBeFalse();
    }

    [Fact]
    public async Task ABuildWithoutTheTableOrWithAnotherSchemasGoesWithoutIt()
    {
        var other = new MemoryStream();
        await using (var gzip = new System.IO.Compression.GZipStream(other, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write("TWGALSRC"u8);
            gzip.Write([99, 0, 0, 0, 0, 0, 0, 0]);
        }

        (await GalaxySourceTable.OpenAsync(new Only(null), TestContext.Current.CancellationToken)).ShouldBeNull();
        (await GalaxySourceTable.OpenAsync(new Only(other.ToArray()), TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    // The database holds the knot and the star alike, as the installed ones made from Gaia do.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFramesStarListLeavesAnotherGalaxysOwnSourcesOff(bool withTable)
    {
        const int side = 400;
        const double scale = 1.5 / 3600;
        var folder = _temp.Create("astapdb").FullName;
        File.WriteAllBytes(Path.Combine(folder, "t50_0101.1"), AstapStarDatabaseTests.FileOf(AstapStarDatabaseTests.Gaia,
            (10.5f, [(Star.RaDegrees / 15, Star.DecDegrees)]), (17.3f, [(Knot.RaDegrees / 15, Knot.DecDegrees)])));
        var wcs = new WCS(204.2538 / 15, -29.8658) { CRPix1 = (side - 1) / 2.0, CRPix2 = (side - 1) / 2.0, CD1_1 = -scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = scale };

        var (list, why) = await CatalogFrameStars.ReadAsync(wcs, side, side, AstapStarDatabase.Discover(folder).ShouldHaveSingleItem(), embedded: null,
            TestContext.Current.CancellationToken, withTable ? TableOf(Cluster, Knot) : new Only(null));

        list.ShouldNotBeNull(why).Stars.Select(static s => s.Magnitude).ShouldBe(withTable ? [10.5f] : [10.5f, 17.3f], ignoreOrder: true);
        list.Source.Contains("1 left off as parts of other galaxies", StringComparison.Ordinal).ShouldBe(withTable);
    }
}
