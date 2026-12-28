using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The atlas's search over the shipped catalogue, by the names people type. "Seagull" and "Thor's Helmet" found nothing (2026-12-28):
/// OpenNGC and SIMBAD do not have the names, and what the window then said was what it says before anything is typed.
/// </summary>
public class SkyMapSearchNamesTests
{
    // What is typed, and the object it has to find.
    private static readonly (string Typed, string Finds)[] Names =
    [
        ("Seagull", "IC 2177"),
        ("seagull nebula", "IC 2177"),
        ("Thor's Helmet", "NGC 2359"),
        ("thors helmet", "NGC 2359"),
        ("Thor\u2019s Helmet", "NGC 2359"), // the apostrophe of a tablet's keyboard
        ("helmet", "NGC 2359"),
        ("Heart Nebula", "IC 1805"),
        ("Pacman", "NGC 281"),
        ("Pac Man", "NGC 281"),
        ("Running Chicken", "IC 2944"),
        ("Skull", "NGC 246"),
        ("47 Tuc", "NGC 104"),
        ("30 Doradus", "NGC 2070"), // the nebula has two numbers, and this is the one the catalogue calls the Tarantula
        ("cats eye", "NGC 6543"),   // a name the catalogue always had, without its apostrophe
        ("cats paw", "NGC 6334"),
        ("barnards loop", "Sh2-276"),
        ("Kepler's Nova", "HR 6515"), // no star: the Bright Star Catalogue gave the nova of 1604 a number, and it stands for the remnant
    ];

    [Fact]
    public async Task TheNamesPeopleTypeFindTheirObjects()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var search = Opened(db);

        var missed = new List<string>();
        foreach (var (typed, finds) in Names)
        {
            db.TryLookupByIndex(finds, out var obj).ShouldBeTrue(finds);
            var rows = SkyMapSearchActions.FilterResults(search, db, typed);
            if (!rows.Any(r => r.Index == obj.Index))
            {
                missed.Add($"'{typed}' lists [{string.Join(", ", rows.Take(5).Select(r => $"{r.Display} = {r.Index?.ToCanonical()}"))}], not {finds}");
            }
        }

        missed.ShouldBeEmpty();
    }

    /// <summary>
    /// A name is looked for by any part of it, whatever begins with the same letters. "Galaxy Cen A" is the only name that begins with
    /// "galaxy", and all the others stood hidden behind it.
    /// </summary>
    [Theory]
    [InlineData("galaxy", "NGC 5128", "NGC 224")]       // Galaxy Cen A, Andromeda Galaxy
    [InlineData("nebula", "NGC 1976", "NGC 6905")]      // Nebula of Orion, Blue Flash Nebula
    [InlineData("running man", "NGC 1545", "NGC 1977")] // Running Man Cluster, the Running Man Nebula
    public async Task ANameIsFoundByAnyPartOfIt(string typed, string begins, string holds)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        db.TryLookupByIndex(begins, out var first).ShouldBeTrue(begins);
        db.TryLookupByIndex(holds, out var second).ShouldBeTrue(holds);

        var rows = SkyMapSearchActions.FilterResults(Opened(db), db, typed);

        rows.ShouldContain(r => r.Index == first.Index, begins);
        rows.ShouldContain(r => r.Index == second.Index, holds);
    }

    /// <summary>
    /// The designations are too many to be looked through at every letter, and are where nothing begins with what was typed. "1157" is a
    /// part of one name ("LDN 1157 IRS", which is HH 375) and of a hundred designations, and that one name must not stand for them all.
    /// </summary>
    [Fact]
    public async Task ANumberInsideOneNameStillFindsTheDesignationsThatHoldIt()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);

        SkyMapSearchActions.FilterResults(Opened(db), db, "1157").Length.ShouldBe(SkyMapSearchActions.MaxResults);
    }

    /// <summary>
    /// A name that people use finds the object, and stands in its row only where none of the object's own fits as well: "Horse head
    /// nebula" and "Omega Cen" come first by the alphabet.
    /// </summary>
    [Theory]
    [InlineData("horse", "Barnard 33", "Horsehead Nebula")]
    [InlineData("Omega", "NGC 5139", "Omega Centauri")]
    [InlineData("omega cen", "NGC 5139", "Omega Cen")] // typed to the letter
    [InlineData("Virgo A", "NGC 4486", "Virgo A")]     // the object's own, "Virgo Galaxy", does not fit
    public async Task TheRowSaysTheObjectsOwnNameWhereItFits(string typed, string designation, string says)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        db.TryLookupByIndex(designation, out var obj).ShouldBeTrue();

        SkyMapSearchActions.FilterResults(Opened(db), db, typed).ShouldContain(r => r.Index == obj.Index && r.Display == says);
    }

    [Theory]
    [InlineData("", 900u, "Type to search catalog...")]
    [InlineData("S", 900u, "Type to search catalog...")]
    [InlineData("Seagull of my grandmother", 900u, SkyMapTab<RgbaImage>.NothingFound)]
    [InlineData("Seagull of my grandmother", 380u, SkyMapTab<RgbaImage>.NothingFound)] // a telephone held upright
    public async Task AnEmptyListSaysWhetherAnythingWasLookedFor(string typed, uint width, string says)
        => (await DrawnAsync(typed, width, $"search-{typed.Length}-letters-{width}")).ShouldContain(says);

    /// <summary>
    /// The window can be open before the catalogue has loaded. What it looked in then was made of the few entries there were, and stayed
    /// for the session: nothing was found any more.
    /// </summary>
    [Fact]
    public async Task ASearchOpenedDuringTheLoadSaysSoAndFindsAtTheNextLetterAfter()
    {
        CatalogUtils.TryGetCleanedUpCatalogName("IC 2177", out var index).ShouldBeTrue();
        var db = new FakeCelestialObjectDB { IsInitialized = false };
        (await DrawnAsync("Seagull", 900, "search-loading", db)).ShouldContain(SkyMapTab<RgbaImage>.StillLoading);
        var search = Opened(db);
        SkyMapSearchActions.FilterResults(search, db, "IC 21").ShouldBeEmpty();

        db.AddObject(new CelestialObject(index, ObjectType.HIIReg, 7.07, -10.5, Constellation.Monoceros, Half.NaN, Half.NaN, Half.NaN, new HashSet<string>()));
        db.IsInitialized = true;

        SkyMapSearchActions.FilterResults(search, db, "IC 217").ShouldHaveSingleItem().Index.ShouldBe(index);
    }

    [Fact]
    public async Task TheRowSaysTheNameThatWasTyped()
        => (await DrawnAsync("Seagull", 900, "search-seagull")).ShouldContain("Seagull Nebula");

    private static SkyMapSearchState Opened(ICelestialObjectDB db)
    {
        var search = new SkyMapSearchState();
        SkyMapSearchActions.OpenSearch(search, db, new TextInputFocus());
        return search;
    }

    // The map with the search window open and this typed: every word the window paints, in its order.
    private static async Task<string> DrawnAsync(string typed, uint width, string capture, ICelestialObjectDB? catalogue = null)
    {
        var db = catalogue ?? await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        using var renderer = new RgbaImageRenderer(width, 700);
        var tab = new SkyMapTab<RgbaImage>(renderer) { FontPath = AppFace.Text };
        var now = new DateTimeOffset(2026, 6, 21, 22, 0, 0, TimeSpan.Zero);
        var planner = new PlannerState { ObjectDb = db, SiteLatitude = 45.0, SiteLongitude = -75.0, SiteTimeZone = TimeSpan.Zero, PlanningDate = now };
        var search = tab.State.Search;
        search.Interaction = new SkyMapSearchInteraction(search, db, commit: () => { }, close: () => { }, requestRedraw: () => { });
        SkyMapSearchActions.OpenSearch(search, db, new TextInputFocus());
        search.SearchInput.Text = typed;
        search.SearchInput.OnTextChanged?.Invoke(typed);

        tab.Render(planner, new RectF32(0, 0, renderer.Width, renderer.Height), new FakeTimeProviderWrapper(now));
        HomeSharingTests.Keep(renderer, capture);

        var nodes = new List<Layout.ArrangedNode<float>>();
        tab.CollectPaintedNodes(nodes);
        return string.Join(' ', nodes.Select(n => n.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value));
    }
}
