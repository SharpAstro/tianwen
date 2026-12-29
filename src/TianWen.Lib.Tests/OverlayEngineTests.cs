using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DIR.Lib;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using TianWen.UI.Abstractions.Overlays;
using Xunit;

namespace TianWen.Lib.Tests;

[Collection("Astrometry")]
public class OverlayEngineTests
{
    [Theory]
    // A pane 100 x 60 at (0, 0), ring centred in it: the farthest corner is sqrt(50^2 + 30^2) = 58.3 away.
    [InlineData(50f, 30f, 60f, true)]    // the whole pane is inside: the ring cannot show
    [InlineData(50f, 30f, 58f, false)]   // a corner pokes out: the ring crosses the pane
    [InlineData(500f, 30f, 60f, false)]  // centred far off to one side: most of the pane is outside
    [InlineData(50f, 30f, 0f, false)]    // no inside at all (a stroke wider than the radius)
    public void ARingIsSkippedOnlyWhenThePaneSitsWhollyInsideIt(float cx, float cy, float innerRadius, bool encloses)
    {
        OverlayEngine.RingEnclosesRect(cx, cy, innerRadius, 0f, 0f, 100f, 60f).ShouldBe(encloses);
    }

    // --- IsExtendedObjectType ---

    [Theory]
    [InlineData(ObjectType.Galaxy, true)]
    [InlineData(ObjectType.PairG, true)]
    [InlineData(ObjectType.GroupG, true)]
    [InlineData(ObjectType.OpenCluster, true)]
    [InlineData(ObjectType.GlobCluster, true)]
    [InlineData(ObjectType.PlanetaryNeb, true)]
    [InlineData(ObjectType.DarkNeb, true)]
    [InlineData(ObjectType.SNRemnant, true)]
    [InlineData(ObjectType.Association, true)]
    [InlineData(ObjectType.Star, false)]
    [InlineData(ObjectType.DoubleStar, false)]
    [InlineData(ObjectType.Mira, false)]
    public void IsExtendedObjectType_ClassifiesCorrectly(ObjectType ot, bool expected)
    {
        OverlayEngine.IsExtendedObjectType(ot).ShouldBe(expected);
    }

    // --- IsStarType ---

    [Theory]
    [InlineData(ObjectType.Star, true)]
    [InlineData(ObjectType.DoubleStar, true)]
    [InlineData(ObjectType.Mira, true)]
    [InlineData(ObjectType.Nova, true)]
    [InlineData(ObjectType.RRLyrae, true)]
    [InlineData(ObjectType.WolfRayetStar, true)]
    [InlineData(ObjectType.Galaxy, false)]
    [InlineData(ObjectType.OpenCluster, false)]
    [InlineData(ObjectType.PlanetaryNeb, false)]
    public void IsStarType_ClassifiesCorrectly(ObjectType ot, bool expected)
    {
        OverlayEngine.IsStarType(ot).ShouldBe(expected);
    }

    // --- ChooseMarkerKind ---

    [Theory]
    // Extended types use an ellipse only when a shape is present; without one they fall to a circle.
    [InlineData(ObjectType.Galaxy, true, OverlayMarkerKind.Ellipse)]
    [InlineData(ObjectType.Galaxy, false, OverlayMarkerKind.Circle)]
    [InlineData(ObjectType.DarkNeb, true, OverlayMarkerKind.Ellipse)]
    // Stars are always a cross, even when a stray/cross-linked shape exists (Antares = RedSG).
    [InlineData(ObjectType.Star, true, OverlayMarkerKind.Cross)]
    [InlineData(ObjectType.Star, false, OverlayMarkerKind.Cross)]
    [InlineData(ObjectType.RedSG, true, OverlayMarkerKind.Cross)]
    [InlineData(ObjectType.RedSG, false, OverlayMarkerKind.Cross)]
    public void ChooseMarkerKind_GatesEllipseOnExtendedType(ObjectType ot, bool hasShape, OverlayMarkerKind expected)
    {
        OverlayEngine.ChooseMarkerKind(ot, hasShape).ShouldBe(expected);
    }

    // --- GetNamePriority ---

    [Theory]
    [InlineData("Sirius", 1)]         // IAU proper name
    [InlineData("Whirlpool Galaxy", 1)] // Named DSO
    [InlineData("eta Ori", 2)]         // Bayer designation
    [InlineData("alf CMa", 2)]         // Bayer designation
    [InlineData("28 Ori", 3)]          // Flamsteed number
    [InlineData("7 CMa", 3)]           // Flamsteed number
    [InlineData("", 100)]              // Empty
    public void GetNamePriority_ReturnsExpectedScore(string name, int expected)
    {
        OverlayEngine.GetNamePriority(name).ShouldBe(expected);
    }

    [Fact]
    public void GetNamePriority_IAU_BeforesBayer_BeforeFlamsteed()
    {
        var iauPriority = OverlayEngine.GetNamePriority("Betelgeuse");
        var bayerPriority = OverlayEngine.GetNamePriority("alf Ori");
        var flamsteedPriority = OverlayEngine.GetNamePriority("58 Ori");

        iauPriority.ShouldBeLessThan(bayerPriority);
        bayerPriority.ShouldBeLessThan(flamsteedPriority);
    }

    // --- GetExtendedMagCutoff ---

    [Theory]
    [InlineData(2000.0, 8.0)]   // > 30 degrees FOV
    [InlineData(1801.0, 8.0)]   // Just above 1800
    [InlineData(400.0, 10.5)]   // 5-30 degrees: every Messier object, M32 and M110 included
    [InlineData(301.0, 10.5)]   // Just above 300
    [InlineData(100.0, 12.0)]   // 1-5 degrees
    [InlineData(61.0, 12.0)]    // Just above 60
    [InlineData(30.0, 20.0)]    // < 1 degree
    [InlineData(10.0, 20.0)]    // Narrow field
    public void GetExtendedMagCutoff_ReturnsCorrectCutoff(double fovArcmin, double expected)
    {
        OverlayEngine.GetExtendedMagCutoff(fovArcmin).ShouldBe(expected);
    }

    // --- GetStarMagCutoff ---

    [Theory]
    [InlineData(400.0, 1.0)]    // > 5 degrees
    [InlineData(200.0, 2.5)]    // 2-5 degrees
    [InlineData(90.0, 4.0)]     // 1-2 degrees
    [InlineData(45.0, 5.5)]     // 0.5-1 degrees
    [InlineData(10.0, 7.0)]     // < 0.5 degrees
    public void GetStarMagCutoff_ReturnsCorrectCutoff(double fovArcmin, double expected)
    {
        OverlayEngine.GetStarMagCutoff(fovArcmin).ShouldBe(expected);
    }

    // --- BuildOverlayLabel ---

    private static CelestialObject MakeObject(
        CatalogIndex index,
        ObjectType objectType = ObjectType.Galaxy,
        IReadOnlySet<string>? commonNames = null)
    {
        return new CelestialObject(
            Index: index,
            ObjectType: objectType,
            RA: 5.0,
            Dec: -2.0,
            Constellation: Constellation.Orion,
            V_Mag: (Half)8.0,
            SurfaceBrightness: Half.NaN,
            BMinusV: Half.NaN,
            CommonNames: commonNames ?? new HashSet<string>()
        );
    }

    [Fact]
    public void BuildOverlayLabel_ZoomedOut_ShowsBestNameOnly()
    {
        var obj = MakeObject(CatalogIndex.NGC1976, commonNames: new HashSet<string> { "Orion Nebula", "42 Ori" });
        var db = new FakeCelestialObjectDB(obj);

        var lines = OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom: 0.3f);

        lines.Count.ShouldBe(1);
        lines[0].ShouldBe("Orion Nebula"); // IAU name (priority 1) beats Flamsteed (priority 3)
    }

    [Fact]
    public void BuildOverlayLabel_ZoomedOut_NoName_ShowsCanonical()
    {
        var obj = MakeObject(CatalogIndex.NGC1976);
        var db = new FakeCelestialObjectDB(obj);

        var lines = OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom: 0.3f);

        lines.Count.ShouldBe(1);
        lines[0].ShouldBe(CatalogIndex.NGC1976.ToCanonical());
    }

    /// <summary>M22 was "NGC 6656" on the map and "M22" in its panel. A Caldwell number is no such name.</summary>
    [Theory]
    [InlineData(0.3f, "M42")]
    [InlineData(0.7f, "M42|NGC 1976")]
    [InlineData(1.5f, "M42|NGC 1976")]
    public void AnObjectWithoutANameGoesByItsMessierNumber(float zoom, string expected)
    {
        var obj = MakeObject(CatalogIndex.NGC1976);
        var db = new FakeCelestialObjectDB(obj, crossIndices: new HashSet<CatalogIndex> { CatalogIndex.M042 });
        OverlayEngine.BuildOverlayLabel(obj, obj.Index, db, zoom).ShouldBe(expected.Split('|'));

        var caldwell = MakeObject(CatalogIndex.NGC6302);
        OverlayEngine.BuildOverlayLabel(caldwell, caldwell.Index, new FakeCelestialObjectDB(caldwell, new HashSet<CatalogIndex> { CatalogIndex.C069 }), 0.3f)
            .ShouldBe([CatalogIndex.NGC6302.ToCanonical()]);
    }

    /// <summary>Over a quarter of the sky the number of a bright cluster came before a great nebula, none of which has a magnitude.</summary>
    [Fact]
    public void ANameOutweighsANumber()
    {
        static CelestialObjectShape Size(double arcmin) => new((Half)arcmin, (Half)arcmin, Half.NaN);
        var db = new FakeCelestialObjectDB();
        float Weight(CatalogIndex index, double mag, double arcmin, string? name, params CatalogIndex[] cross)
        {
            var obj = MakeObject(index, ObjectType.HIIReg, name is null ? null : new HashSet<string> { name }) with { V_Mag = (Half)mag };
            db.AddObject(obj, new HashSet<CatalogIndex>(cross), Size(arcmin));
            return OverlayEngine.ComputeLabelPriority(obj, index, db);
        }

        var nebula = Weight(CatalogIndex.NGC3372, double.NaN, 120, "Carina Nebula");
        var cluster = Weight(CatalogIndex.NGC7331, 4.6, 27, null);

        nebula.ShouldBeGreaterThan(cluster);
        Weight(CatalogIndex.NGC7293, 4.6, 27, "LDN 1551 IRS 5").ShouldBe(cluster, "a designation among the names is no name");
        Weight(CatalogIndex.NGC1976, 4.6, 27, null, CatalogIndex.M042).ShouldBeInRange(cluster + 1f, nebula, "a Messier number is something between");
        Weight(CatalogIndex.NGC6164, double.NaN, 120, null).ShouldBeGreaterThan(Weight(CatalogIndex.NGC1333, double.NaN, 1, null), "without a magnitude the larger one");
    }

    /// <summary>
    /// At full zoom the identification stack is only for objects the PHOTOGRAPH contains. An object
    /// on the sky drawn around the frame keeps its one-line name however far in the view is.
    /// </summary>
    /// <remarks>
    /// Reported from a 1:1 view with the sky behind the frame: a star carried five stacked lines
    /// (tau PsA / 15 PsA / HIP 109422 / HR 8447 / HD 210302). That is information over a subject and
    /// decoration over bare sky, and with a backdrop most of what projects into the pane is the
    /// latter. The zoom tiers themselves are untouched -- 100 percent stays right for the stars a
    /// frame is of.
    /// </remarks>
    [Fact]
    public void BuildOverlayLabel_FullZoom_OutsideTheFrame_ShowsNameOnly()
    {
        var obj = MakeObject(CatalogIndex.NGC1976,
            commonNames: new HashSet<string> { "Orion Nebula", "42 Ori" });
        var db = new FakeCelestialObjectDB(obj);

        var inside = OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom: 2f, inFrame: true);
        var outside = OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom: 2f, inFrame: false);

        outside.Count.ShouldBe(1, "outside the picture the name is the whole label");
        outside[0].ShouldBe("Orion Nebula");
        inside.Count.ShouldBeGreaterThan(outside.Count, "inside it, the full stack is the point");
    }

    /// <summary>
    /// The gate applies to the FULL-zoom tier only: below it the label was already one or two lines,
    /// so an object outside the frame must read exactly as it did before.
    /// </summary>
    [Theory]
    [InlineData(0.3f)]
    [InlineData(0.7f)]
    public void BuildOverlayLabel_BelowFullZoom_TheFrameGateChangesNothing(float zoom)
    {
        var obj = MakeObject(CatalogIndex.NGC1976, commonNames: new HashSet<string> { "Orion Nebula" });
        var db = new FakeCelestialObjectDB(obj);

        OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom, inFrame: false)
            .ShouldBe(OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom, inFrame: true));
    }

    [Fact]
    public void BuildOverlayLabel_MediumZoom_ShowsNameAndCanonical()
    {
        var obj = MakeObject(CatalogIndex.NGC1976, commonNames: new HashSet<string> { "Orion Nebula" });
        var db = new FakeCelestialObjectDB(obj);

        var lines = OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom: 0.7f);

        lines.Count.ShouldBe(2);
        lines[0].ShouldBe("Orion Nebula");
        lines[1].ShouldBe(CatalogIndex.NGC1976.ToCanonical());
    }

    [Fact]
    public void BuildOverlayLabel_MediumZoom_NoName_ShowsCanonicalOnce()
    {
        var obj = MakeObject(CatalogIndex.NGC1976);
        var db = new FakeCelestialObjectDB(obj);

        var lines = OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom: 0.7f);

        lines.Count.ShouldBe(1);
        lines[0].ShouldBe(CatalogIndex.NGC1976.ToCanonical());
    }

    [Fact]
    public void BuildOverlayLabel_FullZoom_ShowsAllNamesAndCrossIndices()
    {
        var names = new HashSet<string> { "Orion Nebula", "42 Ori" };
        var obj = MakeObject(CatalogIndex.NGC1976, commonNames: names);
        var crossIndices = new HashSet<CatalogIndex> { CatalogIndex.M042 };
        var db = new FakeCelestialObjectDB(obj, crossIndices);

        var lines = OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom: 1.5f);

        // Should contain: "Orion Nebula" (best), "42 Ori" (second), canonical, cross-index
        lines.Count.ShouldBeGreaterThanOrEqualTo(3);
        lines[0].ShouldBe("Orion Nebula"); // IAU name first
        lines.ShouldContain("42 Ori");
        lines.ShouldContain(CatalogIndex.M042.ToCanonical());
    }

    [Fact]
    public void BuildOverlayLabel_FullZoom_SortsNamesByPriority()
    {
        // Bayer should come before Flamsteed
        var names = new HashSet<string> { "28 Ori", "eta Ori" };
        var obj = MakeObject(CatalogIndex.HIP025281, ObjectType.Star, names);
        var db = new FakeCelestialObjectDB(obj);

        var lines = OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.HIP025281, db, zoom: 1.5f);

        lines[0].ShouldBe("eta Ori"); // Bayer (priority 2) before Flamsteed (priority 3)
        lines[1].ShouldBe("28 Ori");
    }

    [Fact]
    public void BuildOverlayLabel_EqualPriorityNames_MatchesInfoPanelDisplayName()
    {
        // Several equal-priority (IAU-style, capital-leading) common names of different
        // lengths. The overlay label must pick the SAME name the info panel shows
        // (CelestialObject.DisplayName breaks a priority tie by longest-then-alphabetical),
        // not an arbitrary HashSet-iteration-order alias. Regression: a pinned "Ophiuchus
        // Molecular Cloud" landmark rendered its short alias "OPHIUCUS" while the info panel
        // (SkyMapInfoPanelData.FromCatalogObject, which reads DisplayName) said the full name.
        var names = new HashSet<string> { "OPHIUCUS", "Oph Cloud", "Ophiuchus Molecular Cloud" };
        var obj = MakeObject(CatalogIndex.NGC1976, ObjectType.StarFormingReg, names);
        var db = new FakeCelestialObjectDB(obj);

        var lines = OverlayEngine.BuildOverlayLabel(obj, CatalogIndex.NGC1976, db, zoom: 0.3f);

        lines.Count.ShouldBe(1);
        lines[0].ShouldBe("Ophiuchus Molecular Cloud"); // longest equal-priority name
        lines[0].ShouldBe(obj.DisplayName);             // and exactly what the info panel shows
    }

    // --- ComputeScreenPA ---

    [Fact]
    public void ComputeScreenPA_NaN_ReturnsZero()
    {
        var wcs = MakeSimpleWCS();
        OverlayEngine.ComputeScreenPA(wcs, 5.0, -2.0, Half.NaN).ShouldBe(0f);
    }

    // The angle is consumed by exactly one thing, EllipseAxes, which lays the major axis along
    // (cos, sin) in the screen frame WcsAnnotationLayer.ImageToScreen produces. So the
    // assertion has to be against a direction in THAT frame, derived from something other than the
    // position angle itself -- the two bugs these replace were both REFLECTIONS (one about the
    // screen diagonal, one about the horizontal), and a reflection is invisible to any check that
    // re-derives its expectation through the same convention it is testing. The earlier tests
    // asserted only float.IsFinite, which no reflection can fail.
    //
    // The real solved WCS of a real frame, and a real object lying ON the axis being drawn:
    // NGC 206 is a star cloud in M31's disk, so the direction from M31's centre to NGC 206 IS the
    // major-axis direction -- computed from NGC 206's own catalogue coordinates, with the position
    // angle playing no part. Values are the plate solution of
    // Andromeda_Galaxy-RGB-session_1.fits (mirrored parity, north near screen-left).
    private static WCS MakeAndromedaWCS() => new(10.63258680649 / 15.0, 41.2676601067)
    {
        CRPix1 = 2073.0,
        CRPix2 = 1468.0,
        CD1_1 = 3.310103049885E-05,
        CD1_2 = 0.00192724902166,
        CD2_1 = -0.001922796635882,
        CD2_2 = 3.720760482945E-05,
    };

    private const double M31RaHours = 10.6847 / 15.0;
    private const double M31DecDeg = 41.2691;
    private const double Ngc206RaHours = 10.1300 / 15.0;
    private const double Ngc206DecDeg = 40.7233;

    [Fact]
    public void ComputeScreenPA_PointsTheMajorAxisAtAnObjectLyingOnIt()
    {
        var wcs = MakeAndromedaWCS();

        // Ground truth, from coordinates alone: M31's centre to NGC 206, in the SAME screen frame
        // ImageToScreen builds -- which does NOT flip Y (sy = offset + imgY * zoom). Getting that
        // wrong is the second bug: the star markers go through ImageToScreen and always landed
        // correctly, while the ellipse negated Y here and came out reflected about the horizontal.
        var centre = wcs.SkyToPixel(M31RaHours, M31DecDeg);
        var onAxis = wcs.SkyToPixel(Ngc206RaHours, Ngc206DecDeg);
        centre.ShouldNotBeNull();
        onAxis.ShouldNotBeNull();
        var tx = (float)(onAxis.Value.X - centre.Value.X);
        var ty = (float)(onAxis.Value.Y - centre.Value.Y);
        var tlen = MathF.Sqrt((tx * tx) + (ty * ty));
        tx /= tlen;
        ty /= tlen;

        var pa = OverlayEngine.ComputeScreenPA(wcs, M31RaHours, M31DecDeg, (Half)35.0);
        float.IsFinite(pa).ShouldBeTrue();
        var (mx, my) = (MathF.Cos(pa), MathF.Sin(pa));

        // An axis is a line, so either direction along it is correct: compare |cos| of the angle
        // between them. 3 degrees of slack covers NGC 206 not being exactly on the centre line.
        var alignment = MathF.Abs((mx * tx) + (my * ty));
        alignment.ShouldBeGreaterThan(MathF.Cos(3f * MathF.PI / 180f));
    }

    [Fact]
    public void ComputeScreenPA_Zero_PointsAtCelestialNorthInTheSameFrameTheMarkersUse()
    {
        // PA 0 is north by definition, so it must land along the screen direction of north -- and
        // north's screen direction is whatever projecting a point 1 arcmin north gives, in
        // ImageToScreen's unflipped frame. This is what pins the absence of the Y negation.
        var wcs = MakeAndromedaWCS();
        var centre = wcs.SkyToPixel(M31RaHours, M31DecDeg);
        var north = wcs.SkyToPixel(M31RaHours, M31DecDeg + (1.0 / 60.0));
        centre.ShouldNotBeNull();
        north.ShouldNotBeNull();
        var nx = (float)(north.Value.X - centre.Value.X);
        var ny = (float)(north.Value.Y - centre.Value.Y);
        var nlen = MathF.Sqrt((nx * nx) + (ny * ny));
        nx /= nlen;
        ny /= nlen;

        var pa = OverlayEngine.ComputeScreenPA(wcs, M31RaHours, M31DecDeg, (Half)0.0);
        MathF.Cos(pa).ShouldBe(nx, 1e-3f);
        MathF.Sin(pa).ShouldBe(ny, 1e-3f);
    }

    // --- ComputeEllipseScreenAxes (shared CPU selection marker / GPU overlay convention) ---

    [Fact]
    public void ComputeEllipseScreenAxes_PaZero_MajorAlongNorth()
    {
        // North points up on screen (screen +y grows downward, so "up" is -y). A zero
        // position angle must lay the major axis along celestial north.
        var (mx, my, _, _) = OverlayEngine.ComputeEllipseScreenAxes(0f, -1f, 0f, mirrored: false);
        mx.ShouldBe(0f, 1e-5f);
        my.ShouldBe(-1f, 1e-5f);
    }

    [Fact]
    public void ComputeEllipseScreenAxes_Pa90_MajorAlongEast_IsScreenLeft()
    {
        // The sky map is east-left, so PA = 90 deg (measured north -> east) rotates the
        // major axis to screen-left (-x). This is the convention the GPU overlay shader
        // mirrors; a regression here means the selection ellipse and [O] overlay diverge.
        var (mx, my, _, _) = OverlayEngine.ComputeEllipseScreenAxes(0f, -1f, MathF.PI / 2f, mirrored: false);
        mx.ShouldBe(-1f, 1e-5f);
        my.ShouldBe(0f, 1e-5f);
    }

    [Fact]
    public void ComputeEllipseScreenAxes_AxesAreOrthonormal()
    {
        var (mx, my, nx, ny) = OverlayEngine.ComputeEllipseScreenAxes(0.3f, -0.8f, 0.7f, mirrored: false);
        MathF.Sqrt(mx * mx + my * my).ShouldBe(1f, 1e-5f); // major is unit length
        MathF.Sqrt(nx * nx + ny * ny).ShouldBe(1f, 1e-5f); // minor is unit length
        (mx * nx + my * ny).ShouldBe(0f, 1e-5f);           // major perpendicular to minor
    }

    [Fact]
    public void ComputeEllipseScreenAxes_DegenerateNorth_FallsBackToScreenAxes()
    {
        var (mx, my, nx, ny) = OverlayEngine.ComputeEllipseScreenAxes(0f, 0f, 1.23f, mirrored: false);
        mx.ShouldBe(1f);
        my.ShouldBe(0f);
        nx.ShouldBe(0f);
        ny.ShouldBe(1f);
    }

    // --- EllipseLegibilityScale (selection ellipse + pinned halo sizing) ---

    [Fact]
    public void EllipseLegibilityScale_SmallShape_GrowsToTheFloor()
    {
        // A 2 px semi-major axis (a typical galaxy at an ordinary zoom) is scaled until it
        // reaches the 10 px floor. This is the case that used to BAIL out of the ellipse path
        // and fall back to a fixed circle LARGER than the ellipse drawn underneath.
        var scale = OverlayEngine.EllipseLegibilityScale(2f, 10f, 1f);
        scale.ShouldBe(5f, 1e-5f);
        (2f * scale).ShouldBe(10f, 1e-4f);
    }

    [Fact]
    public void EllipseLegibilityScale_IsUniform_SoTheAxisRatioSurvives()
    {
        // The whole point of a scale factor (rather than a per-axis floor or a circle of the
        // major-axis radius) is that the marker keeps the object's shape. A 6:1 needle stays
        // 6:1 after being grown to the floor.
        const float semiMajor = 3f, semiMinor = 0.5f;
        var scale = OverlayEngine.EllipseLegibilityScale(semiMajor, 12f, 1f);
        var ratioBefore = semiMajor / semiMinor;
        var ratioAfter = semiMajor * scale / (semiMinor * scale);
        ratioAfter.ShouldBe(ratioBefore, 1e-4f);
    }

    [Fact]
    public void EllipseLegibilityScale_LargeShape_GetsOnlyTheMinScale()
    {
        // Already well past the floor: the object's true projected size is kept, with just the
        // caller's slack (the selection ring sits outside the object's own outline; the pinned
        // halo sits 1.5x outside its marker).
        OverlayEngine.EllipseLegibilityScale(400f, 10f, 1.15f).ShouldBe(1.15f, 1e-5f);
        OverlayEngine.EllipseLegibilityScale(400f, 16f, 1.5f).ShouldBe(1.5f, 1e-5f);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-3f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void EllipseLegibilityScale_DegenerateSize_YieldsMinScaleNotNaN(float semiMajorPx)
    {
        // Guards the division: a degenerate projection must not produce an infinite or NaN
        // scale, which would push the traced ring's vertices to non-finite coordinates.
        var scale = OverlayEngine.EllipseLegibilityScale(semiMajorPx, 10f, 1.5f);
        scale.ShouldBe(1.5f);
        float.IsFinite(scale).ShouldBeTrue();
    }

    // --- GetNamePriority edge cases ---

    [Fact]
    public void GetNamePriority_SpecialChar_ReturnsFallback()
    {
        // Names starting with non-letter non-digit characters get fallback score
        OverlayEngine.GetNamePriority("*foo").ShouldBe(50);
        OverlayEngine.GetNamePriority("+bar").ShouldBe(50);
    }

    // --- ComputeOverlays integration ---

    [Fact]
    public void ComputeOverlays_EmptyImage_ReturnsEmpty()
    {
        var layout = new ViewportLayout(1920, 1080, 0, 0, 1.0f, (0, 0), 0, 40, 1920, 1000, 1.0f);
        var wcs = MakeSimpleWCS();
        var db = new FakeCelestialObjectDB();

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.ShouldBeEmpty();
    }

    [Fact]
    public void ComputeOverlays_GalaxyInView_ReturnsEllipseMarker()
    {
        var wcs = MakeSimpleWCS();
        var obj = MakeObject(CatalogIndex.NGC1976, commonNames: new HashSet<string> { "Orion Nebula" });
        var shape = new CelestialObjectShape((Half)7.0, (Half)5.0, (Half)45.0);
        var db = new FakeCelestialObjectDB(obj, shape: shape, gridRA: 5.0, gridDec: -2.0);

        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.5f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.Count.ShouldBeGreaterThanOrEqualTo(1);
        items[0].Marker.Kind.ShouldBe(OverlayMarkerKind.Ellipse);
        items[0].LabelLines.Count.ShouldBeGreaterThanOrEqualTo(1);
        items[0].ObjectType.ShouldBe(obj.ObjectType, "the marker and the name are coloured by it");
    }

    [Fact]
    public void ComputeOverlays_StarInView_ReturnsCrossMarker()
    {
        var wcs = MakeSimpleWCS();
        var names = new HashSet<string> { "Betelgeuse" };
        var obj = new CelestialObject(
            CatalogIndex.HIP025281, ObjectType.Star, 5.0, -2.0,
            Constellation.Orion, (Half)0.5, Half.NaN, (Half)0.65, names);
        var db = new FakeCelestialObjectDB(obj, gridRA: 5.0, gridDec: -2.0);

        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.5f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.Count.ShouldBeGreaterThanOrEqualTo(1);
        items[0].Marker.Kind.ShouldBe(OverlayMarkerKind.Cross);
        items[0].ObjectType.ShouldBe(ObjectType.Star, "the marker and the name are coloured by it");
    }

    [Fact]
    public void ComputeOverlays_StarWithShape_ReturnsCrossNotEllipse()
    {
        // Regression (Antares / alpha Sco): a star can pick up an extended-object
        // shape entry: the rho-Oph dark-cloud complex sits right on Antares, so a
        // nebula shape cross-links onto the RedSG star index. A star must still render
        // as a cross marker, never an extended-object ellipse, even when a shape is
        // present. The marker choice must gate on object TYPE, not merely "has a shape".
        var wcs = MakeSimpleWCS();
        var names = new HashSet<string> { "Antares" };
        var antares = new CelestialObject(
            CatalogIndex.HIP025281, ObjectType.RedSG, 5.0, -2.0,
            Constellation.Orion, (Half)0.9, Half.NaN, (Half)1.84, names);
        // A bogus (cross-linked) extended shape large enough to draw as an ellipse.
        var shape = new CelestialObjectShape((Half)7.0, (Half)5.0, (Half)45.0);
        var db = new FakeCelestialObjectDB(antares, shape: shape, gridRA: 5.0, gridDec: -2.0);

        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.5f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.Count.ShouldBeGreaterThanOrEqualTo(1);
        // RedSG is a star (its packed 's*r' code contains '*'), so the marker must be
        // a cross: the shape entry must not promote it to an ellipse.
        items[0].Marker.Kind.ShouldBe(OverlayMarkerKind.Cross);
    }

    [Fact]
    public void ComputeOverlays_ExtendedWithoutShape_ReturnsCircleMarker()
    {
        var wcs = MakeSimpleWCS();
        var obj = MakeObject(CatalogIndex.NGC1976);
        // No shape data
        var db = new FakeCelestialObjectDB(obj, gridRA: 5.0, gridDec: -2.0);

        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.5f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.Count.ShouldBeGreaterThanOrEqualTo(1);
        items[0].Marker.Kind.ShouldBe(OverlayMarkerKind.Circle);
    }

    [Fact]
    public void ComputeOverlays_FaintStar_FilteredByMagnitudeCutoff()
    {
        // Wide FOV (starMagCutoff ~1.0), star at mag 5 should be filtered out
        var wcs = MakeSimpleWCS();
        var obj = new CelestialObject(
            CatalogIndex.HIP025281, ObjectType.Star, 5.0, -2.0,
            Constellation.Orion, (Half)5.0, Half.NaN, (Half)0.65, new HashSet<string>());
        var db = new FakeCelestialObjectDB(obj, gridRA: 5.0, gridDec: -2.0);

        // Very small zoom = very wide FOV → star mag cutoff is ~1.0
        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.01f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.ShouldBeEmpty();
    }

    /// <summary>
    /// An ellipse too small to show its shape is still marked, with the circle a shapeless object of
    /// its type gets. It used to be dropped, which made zooming out remove exactly the objects that
    /// HAVE a shape while shapeless ones beside them kept their circle (Stephan's Quintet: NGC 7319
    /// and 7320 gone, HCG 92 and NGC 7318 still ringed).
    /// </summary>
    [Fact]
    public void ComputeOverlays_TinyEllipse_TakesTheShapelessCircle()
    {
        var wcs = MakeSimpleWCS();
        var obj = MakeObject(CatalogIndex.NGC1976);
        // Very tiny shape: well under 3 px at this zoom
        var shape = new CelestialObjectShape((Half)0.01, (Half)0.005, (Half)0.0);
        var db = new FakeCelestialObjectDB(obj, shape: shape, gridRA: 5.0, gridDec: -2.0);

        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.5f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        var item = items.ShouldHaveSingleItem("too small for its shape is not too small to mark");
        item.Marker.Kind.ShouldBe(OverlayMarkerKind.Circle, "it takes the circle a shapeless object gets");
        item.Marker.RadiusPx.ShouldBe(8f * layout.DpiScale, 1e-4f, "the same circle, at the same size");
    }

    // On a frame more than five degrees wide a star has to be of magnitude 1 to be marked, and an extended object of 10.5. An association
    // is the second, whatever the star sign in its type says.
    [Theory]
    [InlineData(ObjectType.Association, 1)]
    [InlineData(ObjectType.Star, 0)]
    public void ComputeOverlays_AssociationOnAWideFrame_IsNotHeldToTheStarsCutoff(ObjectType type, int marked)
    {
        var obj = new CelestialObject(
            CatalogIndex.NGC1976, type, 5.0, -2.0, Constellation.Orion, (Half)4.5, Half.NaN, Half.NaN, new HashSet<string>());
        var db = new FakeCelestialObjectDB(obj, gridRA: 5.0, gridDec: -2.0);
        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.25f, (0, 0), 0, 40, 1920, 1000, 1.0f);
        OverlayEngine.ViewFieldArcmin(layout, MakeSimpleWCS()).ShouldBeGreaterThan(300.0);

        OverlayEngine.ComputeOverlays(layout, MakeSimpleWCS(), db, (_, _) => 50f, 18f).Count.ShouldBe(marked);
    }

    [Fact]
    public void ComputeOverlays_CrossIndexDuplicate_IsDeduped()
    {
        var wcs = MakeSimpleWCS();

        // Two catalog entries for the same star, cross-referenced
        var obj1 = new CelestialObject(
            CatalogIndex.HIP025281, ObjectType.Star, 5.0, -2.0,
            Constellation.Orion, (Half)2.0, Half.NaN, (Half)0.65, new HashSet<string> { "eta Ori" });
        var obj2 = new CelestialObject(
            CatalogIndex.HD035411, ObjectType.Star, 5.0, -2.0,
            Constellation.Orion, (Half)2.0, Half.NaN, (Half)0.65, new HashSet<string> { "eta Ori" });

        var crossIndices = new HashSet<CatalogIndex> { CatalogIndex.HIP025281, CatalogIndex.HD035411 };
        var db = new FakeCelestialObjectDB();
        db.AddObject(obj1, crossIndices: crossIndices, gridRA: 5.0, gridDec: -2.0);
        db.AddObject(obj2, crossIndices: crossIndices, gridRA: 5.0, gridDec: -2.0);

        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.5f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        // Should only get one item despite two catalog entries
        items.Count.ShouldBe(1);
    }

    [Fact]
    public void ComputeOverlays_MultipleObjects_SortedByMagnitude()
    {
        var wcs = MakeSimpleWCS();

        // Faint object
        var faint = new CelestialObject(
            CatalogIndex.NGC1976, ObjectType.Galaxy, 5.0, -2.0,
            Constellation.Orion, (Half)12.0, Half.NaN, Half.NaN, new HashSet<string>());
        // Bright object
        var bright = new CelestialObject(
            CatalogIndex.M042, ObjectType.Galaxy, 5.001, -2.001,
            Constellation.Orion, (Half)4.0, Half.NaN, Half.NaN, new HashSet<string> { "Orion Nebula" });

        var db = new FakeCelestialObjectDB();
        db.AddObject(faint, gridRA: 5.0, gridDec: -2.0);
        db.AddObject(bright, gridRA: 5.0, gridDec: -2.0);

        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.5f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.Count.ShouldBe(2);
        // Brightest first
        items[0].LabelLines.ShouldContain("Orion Nebula");
    }

    [Fact]
    public void ComputeOverlays_BrightNamedObject_HasHighLabelPriority()
    {
        var wcs = MakeSimpleWCS();
        var obj = new CelestialObject(
            CatalogIndex.HIP025281, ObjectType.Star, 5.0, -2.0,
            Constellation.Orion, (Half)0.5, Half.NaN, (Half)0.65, new HashSet<string> { "Betelgeuse" });
        var db = new FakeCelestialObjectDB(obj, gridRA: 5.0, gridDec: -2.0);

        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.5f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.Count.ShouldBe(1);
        // Priority = 6 (named) + max(0, 15 - 0.5) = 20.5 → definitely > 15
        items[0].LabelPriority.ShouldBeGreaterThan(15f);
    }

    [Fact]
    public void ComputeOverlays_FaintUnnamedObject_HasLowerPriority()
    {
        var wcs = MakeSimpleWCS();
        var obj = MakeObject(CatalogIndex.NGC1976); // V_Mag = 8.0, no common name in test helper
        var db = new FakeCelestialObjectDB(obj, gridRA: 5.0, gridDec: -2.0);

        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.5f, (0, 0), 0, 40, 1920, 1000, 1.0f);

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.Count.ShouldBe(1);
        // Priority <= 15 (no name bonus, mag 8 → ~7 brightness contribution + size)
        items[0].LabelPriority.ShouldBeLessThan(15f);
    }

    // --- PlaceLabels reserved regions (mount reticle label collision avoidance) ---

    private static OverlayItem MakeLabelItem(
        float screenX, float screenY, int slotHint = 0, float priority = 10f, ulong key = 1, OverlayMarker? marker = null, CatalogIndex index = default,
        string[]? lines = null, bool pinned = false, float? numbered = null) =>
        new OverlayItem
        {
            ScreenX = screenX,
            ScreenY = screenY,
            ObjectType = ObjectType.Star,
            Marker = marker ?? new OverlayMarker { Kind = OverlayMarkerKind.Cross },
            LabelLines = lines ?? ["X" + key],
            LabelPriority = priority,
            LabelSlotHint = slotHint,
            StableSortKey = key,
            Index = index,
            IsPinned = pinned,
            NumberedArcmin = numbered,
        };

    [Fact]
    public void PlaceLabels_NoReservation_LabelTakesPreferredSlot()
    {
        var item = MakeLabelItem(500f, 500f, slotHint: 0); // prefers slot 0 (right of marker)
        var placed = new List<(OverlayItem Item, float X, float Y)>();

        OverlayEngine.PlaceLabels([item], labelSize: 10f, labelPad: 4f,
            measureText: (_, _) => 100f,
            drawLabelLines: label => placed.Add((label.Item, label.X, label.Y)));

        placed.Count.ShouldBe(1);
        placed[0].X.ShouldBe(510f); // right slot: cx + labelPad + 6
        placed[0].Y.ShouldBe(494f); // cy - totalH/2 (totalH = 10*1.2 = 12)
    }

    [Fact]
    public void PlaceLabels_ReservedRegionOverPreferredSlot_PushesLabelToFreeSlot()
    {
        var item = MakeLabelItem(500f, 500f, slotHint: 0);
        var placed = new List<(OverlayItem Item, float X, float Y)>();

        // Reserve exactly the right-slot box (where the label would otherwise land),
        // mimicking the mount reticle label occupying that space. Named-tuple element
        // names don't affect the type, so this array satisfies the reservedRegions param.
        (float X, float Y, float W, float H)[] reserved = [(510f, 494f, 100f, 12f)];

        OverlayEngine.PlaceLabels([item], labelSize: 10f, labelPad: 4f,
            measureText: (_, _) => 100f,
            drawLabelLines: label => placed.Add((label.Item, label.X, label.Y)),
            reservedRegions: reserved);

        placed.Count.ShouldBe(1);
        // Rotated to the left slot, clear of the reserved box.
        placed[0].X.ShouldBe(390f); // cx - maxLineW - labelPad - 6
        placed[0].Y.ShouldBe(494f);
        // And the chosen label box must not intersect the reserved region.
        var (lx, ly) = (placed[0].X, placed[0].Y);
        var intersects = lx < 610f && lx + 100f > 510f && ly < 506f && ly + 12f > 494f;
        intersects.ShouldBeFalse();
    }

    [Fact]
    public void PlaceLabelsBestEffort_NoReservation_DrawsLabel()
    {
        var item = MakeLabelItem(500f, 500f, slotHint: 3); // below slot
        var placed = new List<(OverlayItem Item, float X, float Y)>();

        OverlayEngine.PlaceLabelsBestEffort([item], labelSize: 10f, labelPad: 4f,
            measureText: (_, _) => 100f,
            drawLabelLines: label => placed.Add((label.Item, label.X, label.Y)));

        placed.Count.ShouldBe(1);
        placed[0].X.ShouldBe(450f); // below slot: cx - maxLineW/2
        placed[0].Y.ShouldBe(510f); // cy + labelPad + 6
    }

    // Three objects, two of them on one spot: what the browser's map drew over each other at every zoom (2026-12-28).
    private static OverlayItem[] TwoOnOneSpotAndOneApart() =>
    [
        MakeLabelItem(500f, 500f, priority: 1f, key: 1),
        MakeLabelItem(502f, 503f, priority: 9f, key: 2),
        MakeLabelItem(500f, 800f, priority: 0f, key: 3),
    ];

    private static List<ulong> KeysOf(List<PlacedLabel> placed) => placed.ConvertAll(l => l.Item.StableSortKey);

    [Theory]
    [InlineData(OverlayEngine.MaxOverlayLabels)]
    [InlineData(2)] // the one that gives way takes no place of the cap
    public void PlaceLabelsBestEffort_TwoOnOneSpot_TheMoreImportantOneStands(int maxLabels)
    {
        var placed = new List<PlacedLabel>();

        OverlayEngine.PlaceLabelsBestEffort(TwoOnOneSpotAndOneApart(), labelSize: 10f, labelPad: 4f, (_, _) => 100f, placed.Add, maxLabels);

        KeysOf(placed).ShouldBe([2UL, 3UL]);
    }

    // A host leaves the map to name its selection (#1994), so in a crowded view the selection's label does not give way.
    [Fact]
    public void PlaceMapLabels_TheHostsSelectionIsPlacedAheadOfAMoreImportantLabel()
    {
        var items = new OverlayItem[OverlayEngine.FreeSideExit + 1];
        Array.Fill(items, MakeLabelItem(500f, 500f, priority: 9f, key: 1, index: CatalogIndex.NGC1976));
        items[^1] = MakeLabelItem(502f, 503f, priority: 1f, key: 2, index: CatalogIndex.NGC5194);
        var placed = new List<PlacedLabel>();
        var freeSides = false;

        OverlayEngine.PlaceMapLabels(ref freeSides, in s_noLimits, items, 10f, 4f, (_, _) => 100f, placed.Add, placeFirst: CatalogIndex.NGC5194);

        freeSides.ShouldBeFalse();
        KeysOf(placed).ShouldBe([2UL]);
    }

    /// <summary>
    /// With few objects a label looks for a free side, so both of the two on one spot have their names; in a crowded view it keeps its
    /// side. Which of the two it is changes at one count going down and at another going up, or a pinch would flip them all.
    /// </summary>
    [Fact]
    public void PlaceMapLabels_AFewObjectsFindFreeSides_AndTheWayDoesNotFlipAtOneCount()
    {
        var placed = new List<PlacedLabel>();
        var freeSides = false;
        OverlayEngine.PlaceMapLabels(ref freeSides, in s_noLimits, TwoOnOneSpotAndOneApart(), 10f, 4f, (_, _) => 100f, placed.Add);
        freeSides.ShouldBeTrue();
        KeysOf(placed).ShouldBe([2UL, 1UL, 3UL]);

        bool With(int count)
        {
            var items = new OverlayItem[count];
            Array.Fill(items, MakeLabelItem(500f, 500f));
            OverlayEngine.PlaceMapLabels(ref freeSides, in s_noLimits, items, 10f, 4f, (_, _) => 100f, _ => { });
            return freeSides;
        }

        With(OverlayEngine.FreeSideExit).ShouldBeTrue("on the way up it holds on");
        With(OverlayEngine.FreeSideExit + 1).ShouldBeFalse();
        With(OverlayEngine.FreeSideEnter + 1).ShouldBeFalse("on the way down too");
        With(OverlayEngine.FreeSideEnter).ShouldBeTrue();
    }

    private static readonly RectF32 s_desk = new(0f, 0f, 1400f, 900f);
    private static readonly RectF32 s_phone = new(0f, 0f, 390f, 620f);

    private static readonly MapLabelLimits s_noLimits = new(OverlayEngine.MaxOverlayLabels, 0f, default);

    // --- MapLabelLimits: fewer names the further a map is zoomed out ---

    /// <summary>A map drew up to 80 names at every zoom, over a quarter of the sky as over ten degrees of it (reported 2026-12-29).</summary>
    [Theory]
    [InlineData(1.0, 80)]
    [InlineData(10.0, 80)]
    [InlineData(20.0, 49)]
    [InlineData(30.0, 37)]
    [InlineData(60.0, 23)]
    [InlineData(90.0, 17)]
    [InlineData(180.0, 11)]
    public void AMapNamesFewerObjectsTheWiderItsField(double fov, int names)
        => MapLabelLimits.For(fov, s_desk, 1f).MaxLabels.ShouldBe(names);

    [Fact]
    public void ZoomingOutNeverBringsANameBack()
    {
        var last = MapLabelLimits.For(0.1, s_desk, 1f);
        for (var fov = 0.2; fov <= 180.0; fov *= 1.05)
        {
            var limits = MapLabelLimits.For(fov, s_desk, 1f);
            limits.MaxLabels.ShouldBeLessThanOrEqualTo(last.MaxLabels, $"{fov} degrees");
            limits.MinNumberedArcmin.ShouldBeGreaterThan(last.MinNumberedArcmin, $"{fov} degrees");
            last = limits;
        }
    }

    [Fact]
    public void ASmallPaneNamesFewerObjectsAndADenserScreenTheSame()
    {
        var desk = MapLabelLimits.For(60.0, s_desk, 1f);
        MapLabelLimits.For(60.0, s_phone, 1f).MaxLabels.ShouldBeInRange(5, desk.MaxLabels / 2, "a phone");

        MapLabelLimits.For(10.0, new RectF32(0f, 0f, 3840f, 2160f), 1f).MaxLabels
            .ShouldBe(OverlayEngine.MaxOverlayLabels, "a large pane names no more than the most there is room for");

        var dense = MapLabelLimits.For(60.0, new RectF32(0f, 0f, 2800f, 1800f), 2f);
        dense.MaxLabels.ShouldBe(desk.MaxLabels);
        dense.MinNumberedArcmin.ShouldBe(desk.MinNumberedArcmin, tolerance: 0.01f);
    }

    // The two ways a map places its labels (OverlayEngine.PlaceMapLabels), by how many other objects are in view.
    public static TheoryData<bool> BothWays => new(true, false);

    private static List<ulong> Placed(bool freeSides, MapLabelLimits limits, params OverlayItem[] items)
    {
        // Under the ground of what is asked: they fill the view, and none has a label.
        OverlayItem[] all = freeSides ? items : [.. items, .. Enumerable.Repeat(MakeLabelItem(0f, 0f, priority: -1f, key: 99, lines: []), OverlayEngine.FreeSideExit)];
        var placed = new List<PlacedLabel>();
        var way = freeSides;
        OverlayEngine.PlaceMapLabels(ref way, in limits, all, 10f, 4f, (_, _) => 100f, placed.Add);
        way.ShouldBe(freeSides);
        return KeysOf(placed);
    }

    [Theory]
    [MemberData(nameof(BothWays))]
    public void APinnedObjectIsNamedBesideTheOthers(bool freeSides)
        => Placed(freeSides, new(1, 0f, default),
            MakeLabelItem(100f, 100f, priority: 109f, key: 1, pinned: true), MakeLabelItem(100f, 300f, priority: 108f, key: 2, pinned: true),
            MakeLabelItem(100f, 500f, priority: 9f, key: 3), MakeLabelItem(100f, 700f, priority: 8f, key: 4))
            .ShouldBe([1UL, 2UL, 3UL], "what a person pinned is named, and takes nobody's place");

    [Theory]
    [MemberData(nameof(BothWays))]
    public void ANumberIsWrittenWhereTheObjectIsLargeEnoughToSee(bool freeSides)
        => Placed(freeSides, new(80, 10f, default),
            MakeLabelItem(100f, 100f, priority: 9f, key: 1, numbered: 9f), MakeLabelItem(100f, 300f, priority: 8f, key: 2, numbered: 11f),
            MakeLabelItem(100f, 500f, priority: 107f, key: 3, numbered: 1f, pinned: true), MakeLabelItem(100f, 700f, priority: 1f, key: 4))
            .ShouldBe([3UL, 2UL, 4UL], "one with a name is not asked for its size, nor is a pinned one");

    /// <summary>
    /// The items hold what lies up to a hundred pixels beside the pane, whose circles may reach in. On a phone those are half of all,
    /// and a map that names eight objects spent four of them on names nobody could see.
    /// </summary>
    [Theory]
    [MemberData(nameof(BothWays))]
    public void ANameOutsideThePaneTakesNobodysPlace(bool freeSides)
        => Placed(freeSides, new(2, 0f, s_phone),
            MakeLabelItem(-60f, 100f, slotHint: 1, priority: 9f, key: 1), MakeLabelItem(-5f, 200f, slotHint: 0, priority: 8f, key: 2),
            MakeLabelItem(100f, 300f, priority: 7f, key: 3), MakeLabelItem(100f, 500f, priority: 6f, key: 4), MakeLabelItem(100f, 600f, priority: 5f, key: 5))
            .ShouldBe([3UL, 4UL]);

    /// <summary>"uck Cluster" stood at the left edge of a phone. The label is a hundred wide, and begins ten from its object.</summary>
    [Theory]
    [InlineData(1, 30f, 40f)] // left of an object by the left edge: on its right
    [InlineData(0, 370f, 260f)]
    [InlineData(2, 30f, 40f)] // above it, half its width would be past the edge, and below it too
    [InlineData(1, 130f, 20f)] // its own side, where that is seen
    public void AtTheEdgeOfThePaneANameStandsWhereItIsSeenWhole(int side, float x, float expected)
    {
        var item = MakeLabelItem(x, 100f, side);
        var placed = new List<PlacedLabel>();

        OverlayEngine.PlaceLabels([item], 10f, 4f, (_, _) => 100f, placed.Add, pane: s_phone);
        OverlayEngine.PlaceLabelsBestEffort([item], 10f, 4f, (_, _) => 100f, placed.Add, pane: s_phone);

        placed.ConvertAll(l => l.X).ShouldBe([expected, expected], "one from each way of placing");
    }

    /// <summary>"Eagle Nebula" stood twice on the map, at the nebula and at the cluster in it, and "Network Nebula" at each half of the Veil's east.</summary>
    [Theory]
    [MemberData(nameof(BothWays))]
    public void OneNameServesTwoObjectsSideBySide(bool freeSides)
        => Placed(freeSides, s_noLimits,
            MakeLabelItem(500f, 500f, 0, 9f, 1, lines: ["Eagle Nebula"]), MakeLabelItem(500f, 540f, 0, 8f, 2, lines: ["Eagle Nebula"]),
            MakeLabelItem(500f, 900f, 0, 7f, 3, lines: ["Eagle Nebula"]), MakeLabelItem(500f, 580f, 0, 6f, 4, lines: ["Eagle Nebula", "IC 4703"]))
            .ShouldBe([1UL, 3UL, 4UL], "far apart it is written at both, and so it is where a second line says which is which");

    /// <summary>
    /// A circle or a cross grows with the screen's density and the gap to its label did not: at 175 % a label began inside its circle.
    /// </summary>
    [Theory]
    [InlineData(0, 4f, false)] // the gap of ten stays where the marker is smaller
    [InlineData(0, 14f, false)]
    [InlineData(1, 14f, true)]
    [InlineData(2, 30f, false)]
    [InlineData(3, 30f, true)]
    public void ALabelBeginsOutsideItsMarker(int side, float reach, bool cross)
    {
        var item = MakeLabelItem(500f, 500f, side, marker: cross ? OverlayMarker.Cross(reach) : OverlayMarker.Circle(reach));
        var placed = new List<PlacedLabel>();

        OverlayEngine.PlaceLabels([item], 10f, 4f, (_, _) => 100f, placed.Add);
        OverlayEngine.PlaceLabelsBestEffort([item], 10f, 4f, (_, _) => 100f, placed.Add);

        placed.Count.ShouldBe(2, "one from each way of placing");
        foreach (var (_, x, y, w, h) in placed)
        {
            var away = side switch { 0 => x - 500f, 1 => 500f - (x + w), 2 => 500f - (y + h), _ => y - 500f };
            away.ShouldBeGreaterThanOrEqualTo(MathF.Max(reach, 10f));
        }
    }

    // --- PassesMagnitudeCutoff: what is bright enough for a field ---

    [Theory]
    [InlineData("HR 1", ObjectType.Star, 1.0, false)]            // a star the eye sees, whose row lacks the number, is none of the brightest
    [InlineData("HR 1", ObjectType.Star, 5.5, true)]
    [InlineData("HH 30", ObjectType.YSO, 1.0, false)]            // the star behind a jet
    [InlineData("HH 30", ObjectType.YSO, 5.5, false)]
    [InlineData("HH 30", ObjectType.YSO, 7.0, true)]             // the narrowest fields show it
    [InlineData("NGC 1554", ObjectType.DoubleStar, 1.0, false)]  // stars once taken for a nebula
    [InlineData("NGC 7000", ObjectType.HIIReg, 1.0, true)]       // the large nebulae have no magnitude
    [InlineData("NGC 869", ObjectType.Association, 1.0, true)]   // no star, though its type carries the star sign
    public void AStarOfNoStarCatalogueWithoutAMagnitudeIsAFaintOne(string designation, ObjectType type, double cutoff, bool passes)
    {
        CatalogUtils.TryGetCleanedUpCatalogName(designation, out var index).ShouldBeTrue();
        var obj = MakeObject(index, type) with { V_Mag = Half.NaN };

        OverlayEngine.PassesMagnitudeCutoff(in obj, cutoff).ShouldBe(passes);
    }

    [Theory]
    [InlineData(0.5, true)]
    [InlineData(1.5, false)]
    public void AMagnitudeIsComparedWithTheCutoff(double magnitude, bool passes)
    {
        var obj = MakeObject(CatalogIndex.NGC1976) with { V_Mag = (Half)magnitude };

        OverlayEngine.PassesMagnitudeCutoff(in obj, cutoff: 1.0).ShouldBe(passes);
    }

    [Fact]
    public void PlaceLabelsBestEffort_ReservedRegionOverSlot_DropsLabel()
    {
        var item = MakeLabelItem(500f, 500f, slotHint: 3);
        var placed = new List<(OverlayItem Item, float X, float Y)>();

        // The best-effort "below" slot lands at (450, 510); reserve it so the label
        // would bury the mount reticle label and must therefore be dropped instead.
        (float X, float Y, float W, float H)[] reserved = [(450f, 510f, 100f, 12f)];

        OverlayEngine.PlaceLabelsBestEffort([item], labelSize: 10f, labelPad: 4f,
            measureText: (_, _) => 100f,
            drawLabelLines: label => placed.Add((label.Item, label.X, label.Y)),
            reservedRegions: reserved);

        placed.ShouldBeEmpty();
    }

    // --- the picture mark after a label ---

    private static float TenPerChar(string text, float _) => text.Length * 10f;

    private static OverlayItem MakePictureItem(bool hasPicture, int slotHint = 0) =>
        new OverlayItem
        {
            ScreenX = 500f,
            ScreenY = 500f,
            ObjectType = ObjectType.SNRemnant,
            Marker = new OverlayMarker { Kind = OverlayMarkerKind.Cross },
            LabelLines = ["Veil Nebula", "NGC 6960"],
            LabelPriority = 10f,
            LabelSlotHint = slotHint,
            StableSortKey = 1,
            HasPicture = hasPicture,
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APictureMarkWidensOnlyTheFirstLineOfAnItemWithAPicture(bool collision)
    {
        var withPicture = new List<PlacedLabel>();
        var without = new List<PlacedLabel>();

        foreach (var (hasPicture, sink) in new[] { (true, withPicture), (false, without) })
        {
            if (collision)
            {
                OverlayEngine.PlaceLabels([MakePictureItem(hasPicture)], 10f, 4f, TenPerChar, sink.Add,
                    pictureMarkWidth: 30f);
            }
            else
            {
                OverlayEngine.PlaceLabelsBestEffort([MakePictureItem(hasPicture)], 10f, 4f, TenPerChar, sink.Add,
                    pictureMarkWidth: 30f);
            }
        }

        // "Veil Nebula" is 110 wide and the widest line; the mark makes the box 140, and the text still ends at 110.
        withPicture.ShouldHaveSingleItem().Width.ShouldBe(140f);
        withPicture[0].FirstLineWidth.ShouldBe(110f);
        without.ShouldHaveSingleItem().Width.ShouldBe(110f);
        without[0].FirstLineWidth.ShouldBe(110f);
    }

    [Fact]
    public void NoPictureMarkWidthLeavesEveryBoxAsItWas()
    {
        var placed = new List<PlacedLabel>();

        OverlayEngine.PlaceLabelsBestEffort([MakePictureItem(hasPicture: true)], 10f, 4f, TenPerChar, placed.Add);

        placed.ShouldHaveSingleItem().Width.ShouldBe(110f);
    }

    [Fact]
    public void ALeftSlotLabelEndsBeforeTheMarkerMarkIncluded()
    {
        var placed = new List<PlacedLabel>();

        OverlayEngine.PlaceLabelsBestEffort([MakePictureItem(hasPicture: true, slotHint: 1)], 10f, 4f, TenPerChar,
            placed.Add, pictureMarkWidth: 30f);

        // cx - width - labelPad - 6: the mark sits between the text and the marker, not on the marker.
        placed.ShouldHaveSingleItem().X.ShouldBe(500f - 140f - 4f - 6f);
    }

    [Fact]
    public void ThePictureMarkCollidesLikeTheText()
    {
        // A reserved box just past the text of the preferred right slot (text 510..620, mark 620..650).
        (float X, float Y, float W, float H)[] reserved = [(630f, 494f, 10f, 24f)];
        var withMark = new List<PlacedLabel>();
        var withoutMark = new List<PlacedLabel>();

        OverlayEngine.PlaceLabels([MakePictureItem(hasPicture: true)], 10f, 4f, TenPerChar, withMark.Add,
            reservedRegions: reserved, pictureMarkWidth: 30f);
        OverlayEngine.PlaceLabels([MakePictureItem(hasPicture: true)], 10f, 4f, TenPerChar, withoutMark.Add,
            reservedRegions: reserved);

        withoutMark.ShouldHaveSingleItem().X.ShouldBe(510f, "the text alone fits the right slot");
        withMark.ShouldHaveSingleItem().X.ShouldNotBe(510f, "with its mark it no longer does, so it moves");
    }

    // --- Helpers ---

    // --- constellation-figure stars appear at wider fields ---

    /// <summary>
    /// The figure set resolves to the same <see cref="CatalogIndex"/> encoding the enum itself uses.
    /// </summary>
    /// <remarks>
    /// <b>This is the test that stops the whole feature being silently inert.</b>
    /// <see cref="ConstellationFigures.AllFigureStarHipNumbers"/> is keyed by HIP NUMBER, and
    /// <see cref="OverlayEngine"/> packs those into indices to compare against a candidate. If the
    /// packing were wrong, the set would hold a thousand values matching nothing, every star would
    /// take the plain tier, and NOTHING would fail -- the overlay would just look like it did before.
    /// So the oracle here is the enum's own hand-written literals, which is an encoding this code did
    /// not produce: HIP 4427 draws Cassiopeia's W and HIP 16537 (eps Eri) draws Eridanus, while
    /// HIP 25281 is in no figure at all.
    /// </remarks>
    [Fact]
    public void TheFigureStarSetPacksToTheEnumsOwnEncoding()
    {
        OverlayEngine.IsConstellationFigureStar(CatalogIndex.HIP004427, null)
            .ShouldBeTrue("HIP 4427 is one of Cassiopeia's figure stars");
        OverlayEngine.IsConstellationFigureStar(CatalogIndex.HIP016537, null)
            .ShouldBeTrue("HIP 16537 (eps Eri) is one of Eridanus' figure stars");
        OverlayEngine.IsConstellationFigureStar(CatalogIndex.HIP025281, null)
            .ShouldBeFalse("HIP 25281 draws no constellation line");
    }

    /// <summary>
    /// A figure star found under some OTHER catalogue is still recognised, through its
    /// cross-references -- which is the normal case, not the exception: the same star is HIP 109422,
    /// HR 8447 and HD 210302, and which one an overlay candidate arrives as depends on the catalogue
    /// it was found in rather than on anything about the star.
    /// </summary>
    [Fact]
    public void AFigureStarIsRecognisedThroughItsCrossReferences()
    {
        var crossIndices = new HashSet<CatalogIndex> { CatalogIndex.HIP004427 };

        OverlayEngine.IsConstellationFigureStar(CatalogIndex.NGC1976, crossIndices).ShouldBeTrue();
        OverlayEngine.IsConstellationFigureStar(CatalogIndex.NGC1976, null).ShouldBeFalse();
    }

    /// <summary>
    /// The floor can only ever RAISE a cutoff: every field narrow enough to have its own opinion
    /// already admits fainter stars than the floor does.
    /// </summary>
    /// <remarks>
    /// Asserted directly rather than through a rendered frame because it is a property of the two
    /// numbers, and it is the half that would be lost by writing the rule as an assignment instead of
    /// a floor -- a "figure stars use 5.0" rule would DARKEN a 100 percent view, hiding stars that are
    /// on screen today.
    /// </remarks>
    [Fact]
    public void TheFigureFloorNeverDarkensANarrowField()
    {
        OverlayEngine.GetStarMagCutoff(20.0).ShouldBeGreaterThan(OverlayEngine.FigureStarMagCutoff);
        OverlayEngine.GetStarMagCutoff(45.0).ShouldBeGreaterThan(OverlayEngine.FigureStarMagCutoff);

        // And the wide tiers are the ones it exists to lift.
        OverlayEngine.GetStarMagCutoff(1000.0).ShouldBeLessThan(OverlayEngine.FigureStarMagCutoff);
    }

    /// <summary>
    /// <b>The report.</b> At a wide field the tiers admit magnitude 1.0 only, which drops most of
    /// every constellation -- "esp. the ones in the constellation should certainly trigger earlier".
    /// A figure star now survives it; its twin, identical in every respect except that no
    /// constellation line runs through it, still does not.
    /// </summary>
    [Fact]
    public void AtAWideFieldAFigureStarDrawsAndItsTwinDoesNot()
    {
        var wcs = MakeSimpleWCS();

        // Magnitude 4.5: under the figure floor, far over the 1.0 the wide tier allows.
        var figure = new CelestialObject(
            CatalogIndex.HIP004427, ObjectType.Star, 5.0, -2.0,
            Constellation.Cassiopeia, (Half)4.5, Half.NaN, (Half)0.65, new HashSet<string>());
        var plain = new CelestialObject(
            CatalogIndex.HIP025281, ObjectType.Star, 5.001, -2.001,
            Constellation.Orion, (Half)4.5, Half.NaN, (Half)0.65, new HashSet<string>());

        var db = new FakeCelestialObjectDB();
        db.AddObject(figure, gridRA: 5.0, gridDec: -2.0);
        db.AddObject(plain, gridRA: 5.0, gridDec: -2.0);

        // Zoom 0.1 over a ~6"/px frame puts the field near 1000 arcmin, well into the widest tier.
        var layout = new ViewportLayout(1920, 1080, 1000, 1000, 0.1f, (0, 0), 0, 40, 1920, 1000, 1.0f);
        OverlayEngine.GetStarMagCutoff(1000.0).ShouldBeLessThan(4.5, "the fixture must be a wide field");

        var items = OverlayEngine.ComputeOverlays(layout, wcs, db, (_, _) => 50f, 18f);

        items.Count.ShouldBe(1, "only the constellation-figure star may survive the widest tier");

        // An OverlayItem carries no catalogue index, so the two are told apart by position -- which is
        // why the twin was placed a thousandth of an hour away rather than on top of it.
        items[0].RA.ShouldBe(5.0, 1e-6);
        items[0].Dec.ShouldBe(-2.0, 1e-6);
    }

    private static WCS MakeSimpleWCS()
    {
        // Simple WCS centered at RA=5h, Dec=-2° with ~6"/px scale
        return new WCS(5.0, -2.0)
        {
            CRPix1 = 500.5,
            CRPix2 = 500.5,
            CD1_1 = -0.001658,  // ~6"/px
            CD1_2 = 0.0,
            CD2_1 = 0.0,
            CD2_2 = 0.001658,
        };
    }

    // A Star Forming Region / molecular cloud is NOT an "extended" overlay type, so the overlay
    // normally filters it out. When the user PINS it, it must still be gathered and rendered as a
    // landmark. Regression: the object-TYPE gate ran BEFORE the pinned-bypass, so pinned SFR/cloud
    // targets (e.g. "Ophiuchus Molecular Cloud") silently vanished from the map while a pinned
    // ordinary nebula (Trifid) showed.
    [Fact]
    public void GatherSkyMapOverlayCandidates_PinnedNonExtendedType_IsStillGathered()
    {
        var cloud = new CelestialObject(
            CatalogIndex.NGC1976, ObjectType.StarFormingReg, 12.0, 0.0,
            default, Half.NaN, Half.NaN, Half.NaN,
            new HashSet<string> { "Ophiuchus Molecular Cloud" });
        var db = new FakeCelestialObjectDB(cloud, gridRA: 12.0, gridDec: 0.0);

        var state = new SkyMapState
        {
            Mode = SkyMapMode.Equatorial,
            CenterRA = 12.0,
            CenterDec = 0.0,
            FieldOfViewDeg = 10.0,
        };
        var viewMatrix = state.ComputeViewMatrix();
        var rect = new RectF32(0, 0, 1000, 1000);
        var output = new List<OverlayCandidate>();

        // Not pinned -> dropped by the type gate (SFR is neither extended nor a star).
        OverlayEngine.GatherSkyMapOverlayCandidates(
            viewMatrix, state.FieldOfViewDeg, rect, 1.0f, db, pinnedCatalogIndices: null, output);
        output.ShouldNotContain(c => c.CatalogIndex == cloud.Index,
            "an unpinned Star Forming Region is not an extended type, so it is filtered out");

        // Pinned -> survives the type gate and is gathered as a pinned landmark.
        OverlayEngine.GatherSkyMapOverlayCandidates(
            viewMatrix, state.FieldOfViewDeg, rect, 1.0f, db,
            new HashSet<CatalogIndex> { cloud.Index }, output);
        var gathered = output.ShouldHaveSingleItem();
        gathered.CatalogIndex.ShouldBe(cloud.Index);
        gathered.IsPinned.ShouldBeTrue("a pinned target must render regardless of its object type");
    }
}
