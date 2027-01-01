using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

public class SkyMapFirstPictureTests
{
    /// <summary>
    /// The browser's first picture of the sky takes the bright stars by their numbers. They are the ones a walk over
    /// every object of the catalogue finds, which is how they were taken until 2027-01-01.
    /// </summary>
    [Fact]
    public async Task TheBrightStarsTakenByNumberAreAllTheCatalogueHas()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);

        var walked = new List<(float X, float Y, float Z, float Magnitude, float Colour)>();
        foreach (var index in db.AllObjectIndices.Where(index => index.ToCatalog() is Catalog.HR))
        {
            if (db.TryLookupByIndex(index, out var star) && !Half.IsNaN(star.V_Mag))
            {
                var (x, y, z) = SkyMapState.RaDecToUnitVec(star.RA, star.Dec);
                walked.Add((x, y, z, (float)star.V_Mag, Half.IsNaN(star.BMinusV) ? 0.65f : (float)star.BMinusV));
            }
        }

        var floats = SkyMapGpuGeometry.BuildHrStarInstances(db);
        SkyMapState.FloatsPerStar.ShouldBe(5);
        var byNumber = floats.Chunk(5).Select(f => (X: f[0], Y: f[1], Z: f[2], Magnitude: f[3], Colour: f[4])).ToList();

        byNumber.Count.ShouldBeGreaterThan(8_000);
        byNumber.Count.ShouldBe(walked.Count);
        byNumber.Order().SequenceEqual(walked.Order()).ShouldBeTrue();
    }
}
