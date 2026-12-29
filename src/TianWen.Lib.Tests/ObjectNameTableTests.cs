using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The names people know an object by that no catalogue has: what counts as one, and the file that ships.</summary>
public class ObjectNameTableTests
{
    [Theory]
    [InlineData("Seagull Nebula", "Seagull Nebula")]
    [InlineData("Thor\u2019s Helmet", "Thor's Helmet")]
    [InlineData("47 Tucanae", "47 Tucanae")]
    [InlineData("37 Cluster", "37 Cluster")]
    [InlineData("Bow & Arrow Galaxy", "Bow & Arrow Galaxy")]
    [InlineData("IC 2177", null)]
    [InlineData("NGC2359", null)]
    [InlineData("Caldwell 49", null)]
    [InlineData("Caldwell Object 49", null)]
    [InlineData("PGC 14897", null)]
    [InlineData("Hyades (star cluster)", null)]
    [InlineData("LMC", null)]
    [InlineData("NEBULA", null)]
    [InlineData("\u0394 Sagittae", null)]
    [InlineData("Arp galaxies", null)]
    [InlineData("Pickerings Triangle", null)] // struck with an apostrophe, and so without one
    public void ATitleIsANameOrIsNone(string title, string? name) => ObjectNameTable.NameIn(title).ShouldBe(name);

    [Fact]
    public void ANameIsKeptOnceInItsBestSpellingAndNotWhereTheObjectHasIt()
        => ObjectNameTable.NewNames(
                ["NGC 281", "The Pacman Nebula", "Pacman nebula", "Pacman Nebula", "Pac Man Nebula", "The Hearts Nebula", "Heart's nebula"], ownNames: ["Heart\u2019s Nebula"])
            .ShouldBe(["Pac Man Nebula", "Pacman Nebula"], "a search compares letter by letter, so both ways to part the word stay");

    [Fact]
    public async Task TheShippedNamesAreInOrderEachOnceAndNoneOfThemStruck()
    {
        var text = await ShippedAsync();
        var rows = ObjectNameTable.Read(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        rows.Count.ShouldBeGreaterThan(500);

        var again = new StringWriter();
        ObjectNameTable.Write(again, rows);
        text.ShouldBe(again.ToString(), "the file is what the tool writes, not what a hand did to it");

        rows.Where(r => ObjectNameTable.NameIn(r.Name) != r.Name && !ByHand(r)).Select(r => r.Name).ShouldBeEmpty("no name by the rule");
        rows.GroupBy(r => ObjectNameTable.Folded(r.Name)).Where(g => g.Count() > 1 && !g.All(r => r.Usual)).Select(g => g.Key)
            .ShouldBeEmpty("a name of two objects, or twice");
    }

    private static bool ByHand(ObjectNameTable.Row row)
        => ObjectNameTable.Usual.Concat(ObjectNameTable.ForTheSearch)
            .Any(kept => kept.Name == row.Name && CatalogUtils.TryGetCleanedUpCatalogName(kept.Object, out var index) && index == row.Index);

    /// <summary>What a person decides goes into the code and reaches the file through the tool: the one must not be changed without the other.</summary>
    [Fact]
    public async Task WhatIsKeptByHandIsInTheShippedFileAndNothingElseIsMarked()
    {
        var rows = ObjectNameTable.Read(new MemoryStream(Encoding.UTF8.GetBytes(await ShippedAsync())));

        var again = ObjectNameTable.WithHandKept(rows.Where(r => !ByHand(r)).Select(r => (r.Name, r.Index)));

        again.ShouldBe(rows, ignoreOrder: true);
        ObjectNameTable.Usual.GroupBy(u => u.Object).Where(g => g.Count() > 1).Select(g => g.Key).ShouldBeEmpty("an object is shown by one name");
    }

    [Fact]
    public async Task TheCatalogueAnswersToEveryShippedNameAndShowsTheUsualOneAlone()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var wrong = new List<string>();
        foreach (var (name, index, usual) in ObjectNameTable.Read(new MemoryStream(Encoding.UTF8.GetBytes(await ShippedAsync()))))
        {
            if (!db.TryLookupByIndex(index, out var obj))
            {
                wrong.Add($"{name}: {index.ToCanonical()} is not in the catalogue");
            }
            else if (!db.TryResolveCommonName(name, out var matches) || !matches.Contains(obj.Index))
            {
                wrong.Add($"{name}: does not lead to {obj.Index.ToCanonical()}");
            }
            else if (usual && (obj.DisplayName != name || !obj.HasProperName))
            {
                wrong.Add($"{name}: {obj.Index.ToCanonical()} is shown as {obj.DisplayName}");
            }
            else if (!usual && obj.CommonNames.Contains(name))
            {
                wrong.Add($"{name}: is among the names of {obj.Index.ToCanonical()}, which the map writes and the planner counts");
            }
        }

        wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// What the map and the panel write. The catalogue's own names alone had the longest win: the "Checkmark Nebula", the "Seven Sisters",
    /// the "Amas de l'Ecu de Sobieski", "ksi Tuc"; and an object they do not name was a number.
    /// </summary>
    [Theory]
    [InlineData("IC 2177", "Seagull Nebula")]
    [InlineData("NGC 2359", "Thor's Helmet")]
    [InlineData("M17", "Omega Nebula")]
    [InlineData("M45", "Pleiades")]
    [InlineData("M11", "Wild Duck Cluster")]
    [InlineData("NGC 104", "47 Tucanae")]
    [InlineData("NGC 3372", "Carina Nebula")]
    [InlineData("Sh2-240", "Spaghetti Nebula")]
    [InlineData("Barnard 150", "Seahorse Nebula")] // our main entry is LDN 1082
    [InlineData("NGC 7000", "North America Nebula")] // the catalogue's own, untouched
    [InlineData("NGC 2447", "NGC 2447")] // the "Critter Cluster" is one author's: found, not shown
    public async Task AnObjectIsShownByWhatPeopleCallIt(string designation, string name)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);

        db.TryLookupByIndex(designation, out var obj).ShouldBeTrue();

        obj.DisplayName.ShouldBe(name);
    }

    [Fact]
    public async Task TheUsualNameTakesThePlaceOfTheSameNameInAnotherSpelling()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);

        db.TryLookupByIndex("NGC 1977", out var runningMan).ShouldBeTrue();

        runningMan.CommonNames.ShouldHaveSingleItem("not \"the Running Man Nebula\" beside it").ShouldBe("Running Man Nebula");
    }

    /// <summary>SIMBAD gives the Cave's name to Cederblad 201 too, nine degrees from it: the map wrote it at both, and the search led to either.</summary>
    [Fact]
    public async Task ANameIsTakenFromTheObjectItIsNotTheNameOf()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);

        db.TryLookupByIndex("Ced 201", out var other).ShouldBeTrue();
        other.CommonNames.ShouldBeEmpty();
        db.TryLookupByIndex("Sh2-155", out var cave).ShouldBeTrue();
        cave.DisplayName.ShouldBe("Cave Nebula");
        db.TryResolveCommonName("Cave Nebula", out var matches).ShouldBeTrue();
        matches.ShouldBe([cave.Index]);
    }

    [Theory]
    [InlineData("Vega", true)]
    [InlineData("North America Nebula", true)]
    [InlineData("Tycho's SN", true)]
    [InlineData("49 Leo", false)]
    [InlineData("nu.02 Sco", false)]
    [InlineData("LDN 1551 IRS 5 3rd Component", false)]
    [InlineData("Cr 121", false)]
    public void ADesignationAmongTheNamesIsNoName(string name, bool proper)
        => new CelestialObject(CatalogIndex.NGC1976, ObjectType.HIIReg, 0, 0, Constellation.Orion, Half.NaN, Half.NaN, Half.NaN, new HashSet<string> { name })
            .HasProperName.ShouldBe(proper);

    [Fact]
    public void ALineThatIsNoNameAndDesignationIsRefused()
    {
        static List<ObjectNameTable.Row> Read(string text) => ObjectNameTable.Read(new MemoryStream(Encoding.UTF8.GetBytes(text)));

        Should.Throw<InvalidDataException>(() => Read("Seagull Nebula IC 2177\n")).Message.ShouldContain("Seagull");
        Should.Throw<InvalidDataException>(() => Read("Seagull Nebula\t*\n")).Message.ShouldContain("Seagull");
        Read("# a note\n\nSeagull Nebula\tIC 2177\n").ShouldHaveSingleItem().Usual.ShouldBeFalse();
        Read("Seagull Nebula\tIC 2177\t*\n").ShouldHaveSingleItem().Usual.ShouldBeTrue();
    }

    private static async Task<string> ShippedAsync()
    {
        using var stream = await DataFiles.Embedded.OpenAsync(ObjectNameTable.FileName, TestContext.Current.CancellationToken);
        using var reader = new StreamReader(stream ?? throw new InvalidOperationException($"{ObjectNameTable.FileName} is not embedded."), Encoding.UTF8);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }
}
