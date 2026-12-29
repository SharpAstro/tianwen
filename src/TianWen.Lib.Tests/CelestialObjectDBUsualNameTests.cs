using System;
using System.Collections.Generic;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// An object is shown by its usual name also after it loses another object's: the names are read one by one, so which of the two
/// objects comes first must not matter.
/// </summary>
public class CelestialObjectDBUsualNameTests
{
    private const string Omega = "Omega Nebula";
    private const string Lobster = "Lobster Nebula";

    private static CatalogIndex Ngc(int number)
        => CatalogUtils.TryGetCleanedUpCatalogName($"NGC {number}", out var index) ? index : throw new InvalidOperationException($"NGC {number}");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnObjectThatLosesAnothersUsualNameKeepsItsOwn(bool lobsterFirst)
    {
        var (omega, lobster) = (Ngc(6618), Ngc(6357));
        var db = new CelestialObjectDB();
        // A catalogue has given NGC 6618 the name of NGC 6357, and it has a longer name than its usual one.
        db.AddEntry(Entry(omega, Omega, Lobster, "Checkmark or Swan Nebula"));
        db.AddEntry(Entry(lobster, "War and Peace Nebula"));

        (string Name, CatalogIndex Index)[] rows = lobsterFirst ? [(Lobster, lobster), (Omega, omega)] : [(Omega, omega), (Lobster, lobster)];
        foreach (var (name, index) in rows)
        {
            db.ShowAs(name, [index]);
        }

        db.TryLookupByIndex(omega, out var shown).ShouldBeTrue();
        shown.DisplayName.ShouldBe(Omega);
        shown.CommonNames.ShouldNotContain(Lobster);
        db.TryLookupByIndex(lobster, out var other).ShouldBeTrue();
        other.DisplayName.ShouldBe(Lobster);
        db.TryResolveCommonName(Lobster, out var named).ShouldBeTrue();
        named.ShouldBe([lobster]);
    }

    private static CelestialObject Entry(CatalogIndex index, params string[] names)
        => new CelestialObject(index, ObjectType.HIIReg, 18.0, -20.0, Constellation.Sagittarius, Half.NaN, Half.NaN, Half.NaN,
            new HashSet<string>(names));
}
