using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The list a search completes from is made in parts, so that a browser's one thread can draw between two of them
/// (docs/plans/web-showcase.md, "What a returning visitor waits for"). It has to be the list it was when it was
/// written down and sorted in one go.
/// </summary>
public class AutoCompleteNamesTests
{
    [Fact]
    public async Task TheListMadeInPartsHoldsEveryNameOnceAndInOrder()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);

        var parts = AutoCompleteNames.InParts(db.AllObjectIndices, db.CommonNames).ToList();

        var made = parts[^1];
        made.Zip(made.Skip(1)).Count(pair => StringComparer.OrdinalIgnoreCase.Compare(pair.First, pair.Second) > 0).ShouldBe(0);

        string[] expected =
        [
            .. db.AllObjectIndices
                .SelectMany(index => new[] { index.ToCanonical(CanonicalFormat.Normal), index.ToCanonical(CanonicalFormat.Alternative) })
                .Distinct(StringComparer.Ordinal),
            .. db.CommonNames,
        ];
        made.Length.ShouldBe(expected.Length);
        made.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)).ShouldBeTrue();

        // A part is short, or the work is not in parts: none writes down more than a twentieth of the list.
        parts.Count.ShouldBeGreaterThan(20);
        parts[0].Length.ShouldBeLessThan(made.Length / 20);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    [InlineData(3, 2)]
    [InlineData(0, 10_000)]
    public void AShortListOrNoneIsMadeAsWell(int objects, int names)
    {
        CatalogIndex[] indices = [CatalogIndex.NGC7293, CatalogIndex.C041, CatalogIndex.HIP017499];
        string[] commonNames = [.. Enumerable.Range(0, names).Select(i => $"Name {i}")];

        var made = AutoCompleteNames.InParts(indices[..objects], commonNames).Last();

        string[] expected = [.. indices[..objects].SelectMany(i => new[] { i.ToCanonical(CanonicalFormat.Normal), i.ToCanonical(CanonicalFormat.Alternative) }).Distinct(), .. commonNames];
        made.ShouldBe([.. expected.Order(StringComparer.OrdinalIgnoreCase)]);
    }
}
