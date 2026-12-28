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

        rows.Where(r => ObjectNameTable.NameIn(r.Name) != r.Name).Select(r => r.Name).ShouldBeEmpty("no name by the rule");
        rows.GroupBy(r => ObjectNameTable.Folded(r.Name)).Where(g => g.Count() > 1).Select(g => g.Key).ShouldBeEmpty("a name of two objects, or twice");
    }

    [Fact]
    public async Task TheCatalogueAnswersToEveryShippedNameAndKeepsItOutOfTheObjectsOwn()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var wrong = new List<string>();
        foreach (var (name, index) in ObjectNameTable.Read(new MemoryStream(Encoding.UTF8.GetBytes(await ShippedAsync()))))
        {
            if (!db.TryLookupByIndex(index, out var obj))
            {
                wrong.Add($"{name}: {index.ToCanonical()} is not in the catalogue");
            }
            else if (!db.TryResolveCommonName(name, out var matches) || !matches.Contains(obj.Index))
            {
                wrong.Add($"{name}: does not lead to {obj.Index.ToCanonical()}");
            }
            else if (obj.CommonNames.Contains(name))
            {
                wrong.Add($"{name}: is among the names of {obj.Index.ToCanonical()}, which the map writes and the planner counts");
            }
        }

        wrong.ShouldBeEmpty();
    }

    [Fact]
    public void ALineThatIsNoNameAndDesignationIsRefused()
    {
        Should.Throw<InvalidDataException>(() => ObjectNameTable.Read(new MemoryStream(Encoding.UTF8.GetBytes("Seagull Nebula IC 2177\n"))))
            .Message.ShouldContain("Seagull");
        ObjectNameTable.Read(new MemoryStream(Encoding.UTF8.GetBytes("# a note\n\nSeagull Nebula\tIC 2177\n"))).ShouldHaveSingleItem().Name.ShouldBe("Seagull Nebula");
    }

    private static async Task<string> ShippedAsync()
    {
        using var stream = await DataFiles.Embedded.OpenAsync(ObjectNameTable.FileName, TestContext.Current.CancellationToken);
        using var reader = new StreamReader(stream ?? throw new InvalidOperationException($"{ObjectNameTable.FileName} is not embedded."), Encoding.UTF8);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }
}
