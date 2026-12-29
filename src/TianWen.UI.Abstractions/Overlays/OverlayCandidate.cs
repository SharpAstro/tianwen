using System;
using System.Collections.Generic;
using System.Numerics;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.UI.Abstractions.Overlays;

/// <summary>
/// View-matrix-independent snapshot of a sky-map overlay object. Produced by
/// <see cref="OverlayEngine.GatherSkyMapOverlayCandidates"/> (the heavy spatial-grid
/// walk + filtering pass) and consumed by
/// <see cref="OverlayEngine.ProjectSkyMapCandidatesInto"/> (the cheap per-frame
/// projection pass).
/// </summary>
/// <remarks>
/// Splitting the overlay computation lets the GUI tab cache the candidate list
/// independently of the current view matrix. At wide FOV (>= 90 deg) the spatial
/// scan already sweeps the whole sphere, so the candidate set is strictly a
/// function of FOV-bucket + rect + dpi + pins, not the pan angle. Caching on
/// that key means a drag-pan triggers only the lightweight projection phase,
/// instead of the full grid walk + hundreds of List/HashSet allocs per frame.
/// </remarks>
public readonly record struct OverlayCandidate
{
    public required CatalogIndex CatalogIndex { get; init; }

    /// <summary>Catalog object type. Lets the GUI gate overlay visibility by layer --
    /// e.g. dark nebulae follow the [D] toggle while everything else follows [O] -- and says the
    /// marker's colour where it is drawn (<see cref="SkyMapColors.Of(ObjectType)"/>).</summary>
    public required ObjectType ObjectType { get; init; }

    /// <summary>Right ascension in hours (J2000).</summary>
    public required double RA { get; init; }

    /// <summary>Declination in degrees (J2000).</summary>
    public required double Dec { get; init; }

    /// <summary>J2000 unit sphere position, cached so the GPU instance buffer can
    /// feed the vertex shader directly without recomputing sin/cos per frame.</summary>
    public required Vector3 UnitVec { get; init; }

    /// <summary>Marker shape in view-independent form -- screen PA / pixel sizes
    /// are derived at projection time from <see cref="OverlayEngine.GetArcminToPixels"/>.</summary>
    public required OverlayCandidateMarker Marker { get; init; }

    public required IReadOnlyList<string> LabelLines { get; init; }

    public required bool IsPinned { get; init; }

    public required float LabelPriority { get; init; }

    public required int LabelSlotHint { get; init; }

    /// <summary>
    /// Angular major axis in arcminutes for an object whose visibility depends on how big it
    /// lands on screen (dark nebulae), or <see cref="float.NaN"/> when no such test applies.
    ///
    /// <para>It is here because the test is VIEW-dependent while this record is deliberately
    /// view-independent: the gather admits a superset using the widest FOV its cache key can be
    /// reused across, and <see cref="OverlayEngine.ProjectSkyMapCandidatesInto"/> applies the
    /// exact test for the current frame. That split is what lets the FOV drop out of the cache
    /// key above <see cref="OverlayEngine.WideFovDeg"/> even with dark nebulae switched on --
    /// before it, a wide zoom re-ran the full-sky walk for every 10% FOV bucket it crossed
    /// (measured on the deployed build over a 60-to-180 degree zoom-out: 6 gathers and 632 ms of
    /// gathering, against 3 and 193 ms with them switched off).</para>
    /// </summary>
    public required float ScreenSizeFilterArcmin { get; init; }

    /// <summary>
    /// Whether the object's verified article has a picture (<see cref="OverlayEngine.HasVerifiedPicture"/>),
    /// which the atlas marks after the label so a photo can be found before a click. Resolved at gather
    /// time, once per candidate, not per frame.
    /// </summary>
    public bool HasPicture { get; init; }

    /// <summary>See <see cref="OverlayItem.NumberedArcmin"/>.</summary>
    public float? NumberedArcmin { get; init; }
}

/// <summary>Marker payload that still requires the current view matrix (for screen PA)
/// or the current dpi / ppr (for pixel sizes) before it becomes an <see cref="OverlayMarker"/>.</summary>
public abstract record OverlayCandidateMarker
{
    /// <summary>Ellipse with semi-axes in arcminutes and position angle from north
    /// (J2000). Converted to an <see cref="OverlayMarker.Ellipse"/> at projection
    /// time via arcmin-to-pixel scaling plus tangent-plane screen PA.</summary>
    public sealed record Ellipse(float SemiMajArcmin, float SemiMinArcmin, System.Half PositionAngle)
        : OverlayCandidateMarker;

    /// <summary>Fixed-size cross marker (stars) -- pixel size is a function of dpi only.</summary>
    public sealed record Cross(float ArmPxAtDpi1) : OverlayCandidateMarker;

    /// <summary>
    /// An object whose size no catalogue of ours has: 1,046 of the 1,352 nebulae, and a few clusters. Zoomed out it is a dot, as an object
    /// is whose size is known, and close in a ring, to be found among the stars.
    /// </summary>
    /// <remarks>
    /// The ring says nothing about the size. Until 2026-12-29 it was drawn in every view, sixteen pixels across, and zoomed out a thousand
    /// of them covered the Milky Way.
    /// </remarks>
    /// <param name="RadiusPxAtDpi1">The ring's radius close in, in design units.</param>
    public sealed record Circle(float RadiusPxAtDpi1) : OverlayCandidateMarker
    {
        // The ring never covers more of the sky than this, in radius, so it starts to shrink at some twenty degrees of field.
        private const float MostArcmin = 10f;

        private const float DotRadiusPxAtDpi1 = 1.5f;

        /// <summary>The radius on the screen, in pixels. A pinned object keeps its ring at every zoom, inside its halo.</summary>
        public float RadiusPx(bool isPinned, float dpiScale, float arcminToPixels)
            => isPinned
                ? RadiusPxAtDpi1 * dpiScale
                : Math.Clamp(MostArcmin * arcminToPixels, DotRadiusPxAtDpi1 * dpiScale, RadiusPxAtDpi1 * dpiScale);
    }
}
