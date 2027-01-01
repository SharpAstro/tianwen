using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Comets;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The search lists are the catalogue's own sorted names with the comets and the meteor showers put in between, which
/// must read exactly as if all of it had been sorted together: the sky map's search looks a prefix up by halving the list.
/// </summary>
public class SortedNamesTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("", "b|a")]
    [InlineData("a|b", "")]
    [InlineData("m|n", "a|b")]
    [InlineData("a|b", "n|m")]
    [InlineData("b|d|f", "g|a|c|e")]
    [InlineData("B|d|F", "D|b|f|A")]
    [InlineData("Halley|M 31|NGC 224", "1P/Halley|C/2023 A3 (Tsuchinshan-ATLAS)|m 31|Perseids")]
    public void NamesPutIntoASortedListReadAsIfAllHadBeenSortedTogether(string sorted, string more)
    {
        var inOrder = Split(sorted);
        var added = Split(more);

        var merged = SortedNames.With(inOrder, [.. added]);

        merged.Order(StringComparer.Ordinal).ShouldBe(inOrder.Concat(added).Order(StringComparer.Ordinal), "every name is there, and no other");
        merged.ShouldBe(merged.OrderBy(name => name, StringComparer.OrdinalIgnoreCase), "and they are in order");
    }

    /// <summary>The list of the planner's search box, over the real catalogue.</summary>
    [Fact]
    public async System.Threading.Tasks.Task ThePlannersListOverTheWholeCatalogueHoldsTheCometsInOrder()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var comets = new StubCometRepository(
            StubCometRepository.Comet("1P", "Halley"),
            StubCometRepository.Comet("C/2023 A3", "Tsuchinshan-ATLAS"),
            StubCometRepository.Comet("10P", "Tempel"));

        var catalogue = db.CreateAutoCompleteList();
        var list = PlannerActions.BuildAutoCompleteList(db, comets);

        OutOfOrder(catalogue).ShouldBe(0, "the merge takes the catalogue's own list as sorted, so it has to be");
        OutOfOrder(list).ShouldBe(0);
        foreach (var comet in comets.All)
        {
            list.ShouldContain(comet.DisplayName);
        }
        list.Length.ShouldBe(catalogue.Length + comets.All.Length + TianWen.Lib.Astrometry.MeteorShowers.MeteorShowerTable.All.Length);
    }

    private static int OutOfOrder(IReadOnlyList<string> names)
        => Enumerable.Range(1, names.Count - 1).Count(i => StringComparer.OrdinalIgnoreCase.Compare(names[i - 1], names[i]) > 0);

    private static string[] Split(string names) => names.Split('|', StringSplitOptions.RemoveEmptyEntries);
}
