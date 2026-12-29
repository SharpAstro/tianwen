using TianWen.Lib.Astrometry.Catalogs;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

[Collection("Device")]
public class ObjectTypeTests
{
    [Theory]
    [InlineData(ObjectType.RefNeb, "Reflection Nebula")]
    [InlineData(ObjectType.GalNeb, "Galactic Nebula")]
    [InlineData(ObjectType.GlobCluster, "Globular Cluster")]
    [InlineData(ObjectType.EmObj, "Emission Object")]
    [InlineData(ObjectType.GroupG, "Group of Galaxies")]
    [InlineData(ObjectType.HIIReg, "HII Region")]
    [InlineData(ObjectType.Association, "Association")]
    public void GivenObjectTypeWhenToNameThenPascalCaseNameIsSplitNaturally(ObjectType objectType, string expectedToName)
    {
        objectType.ToName().ShouldBe(expectedToName);
    }

    // SIMBAD marks these four with the star sign: "**", "As*", "Cl*" and "St*". Only the first is a star.
    [Theory]
    [InlineData(ObjectType.DoubleStar, true)]
    [InlineData(ObjectType.Association, false)]
    [InlineData(ObjectType.ClusterStar, false)]
    [InlineData(ObjectType.Stream, false)]
    public void AGroupOfStarsIsNoStar(ObjectType objectType, bool isStar) => objectType.IsStar.ShouldBe(isStar);
}
