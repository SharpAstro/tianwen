using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The star of a HIP or HD number, read from its five bytes when it is asked for and not turned into an index for every
/// number at start (<see cref="Tycho2CrossReference"/>).
/// </summary>
public class Tycho2CrossReferenceTests
{
    // Number 1 is TYC 9537-12121-3, number 2 has no star, number 3 is TYC 1-2-1.
    private static Tycho2CrossReference ThreeNumbers() => new([0x41, 0x25, 0x59, 0x2F, 3, 0, 0, 0, 0, 0, 1, 0, 2, 0, 1]);

    [Theory]
    [InlineData(1, true, 9537, 12121, 3)]
    [InlineData(2, false, 0, 0, 0)]
    [InlineData(3, true, 1, 2, 1)]
    [InlineData(0, false, 0, 0, 0)]
    [InlineData(-1, false, 0, 0, 0)]
    [InlineData(4, false, 0, 0, 0)]
    public void ANumbersStarIsReadFromItsRecord(int number, bool has, int tyc1, int tyc2, int tyc3)
    {
        var stars = ThreeNumbers();

        stars.Count.ShouldBe(3);
        stars.TryGet(number, out var t1, out var t2, out var t3).ShouldBe(has);
        ((int)t1, (int)t2, (int)t3).ShouldBe((tyc1, tyc2, tyc3));
        stars.IndexOf(number).ShouldBe(has ? CatalogUtils.Tyc2CatalogIndex(Catalog.Tycho2, t1, t2, t3) : 0);
    }

    [Fact]
    public void ANumberOfSeveralStarsGetsTheFirstOfThemAndKeepsTheOneItHas()
    {
        var stars = ThreeNumbers();

        stars.SetIfNone(2, 300, 400, 2);
        stars.SetIfNone(2, 5, 6, 1);
        stars.SetIfNone(3, 5, 6, 1);
        stars.SetIfNone(4, 5, 6, 1);
        stars.SetIfNone(0, 5, 6, 1);

        stars.TryGet(2, out var tyc1, out var tyc2, out var tyc3).ShouldBeTrue();
        (tyc1, tyc2, tyc3).ShouldBe(((ushort)300, (ushort)400, (byte)2), "the first star it was given");
        stars.TryGet(3, out tyc1, out tyc2, out tyc3).ShouldBeTrue();
        (tyc1, tyc2, tyc3).ShouldBe(((ushort)1, (ushort)2, (byte)1), "the star of its own record");
        stars.Count.ShouldBe(3);
    }
}
