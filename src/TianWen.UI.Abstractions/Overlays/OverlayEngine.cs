using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using DIR.Lib;
using TianWen.Lib;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions.Overlays;

/// <summary>
/// Backend-agnostic overlay computation engine.
/// Computes which celestial objects are visible and produces <see cref="OverlayItem"/>s
/// ready for rendering by any backend (OpenGL, Skia, etc.).
/// </summary>
public static class OverlayEngine
{
    /// <summary>
    /// Maximum number of overlay labels to emit (to prevent clutter). A map has fewer the wider its field (<see cref="MapLabelLimits"/>).
    /// </summary>
    public const int MaxOverlayLabels = 80;

    /// <summary>
    /// Whether a ring centred at (<paramref name="cx"/>, <paramref name="cy"/>) whose INSIDE reaches
    /// <paramref name="innerRadiusPx"/> contains the whole rectangle, so no part of the ring can be seen in
    /// it. Such a ring draws nothing, yet its quad covers the rectangle: one full-pane fragment pass per
    /// ring, and a deep zoom inside a nebula complex encloses dozens. For an ellipse pass its semi-minor
    /// axis less half the stroke, the largest circle it is sure to contain at any position angle.
    /// </summary>
    public static bool RingEnclosesRect(float cx, float cy, float innerRadiusPx,
        float left, float top, float width, float height)
    {
        if (innerRadiusPx <= 0f)
        {
            return false;
        }

        // The rectangle is inside the circle exactly when its farthest corner is.
        var dx = MathF.Max(MathF.Abs(left - cx), MathF.Abs(left + width - cx));
        var dy = MathF.Max(MathF.Abs(top - cy), MathF.Abs(top + height - cy));
        return dx * dx + dy * dy < innerRadiusPx * innerRadiusPx;
    }

    /// <summary>
    /// Object types considered "extended" (drawn as ellipses/markers).
    /// </summary>
    public static bool IsExtendedObjectType(ObjectType ot) => ot is
        ObjectType.Galaxy or ObjectType.PairG or ObjectType.GroupG or
        ObjectType.OpenCluster or ObjectType.GlobCluster or
        ObjectType.GalNeb or ObjectType.PlanetaryNeb or ObjectType.EmObj or
        ObjectType.HIIReg or ObjectType.RefNeb or ObjectType.DarkNeb or
        ObjectType.SNRemnant or ObjectType.Association or
        ObjectType.Unknown;

    /// <summary>
    /// Whether the object type is a star (single, double, variable, etc.).
    /// </summary>
    public static bool IsStarType(ObjectType ot) => ot.IsStar;

    /// <summary>
    /// Chooses the marker shape for an overlay object. The ellipse is gated on the object
    /// being an EXTENDED type (galaxy / nebula / cluster), NOT merely on a shape entry
    /// existing: a star can pick up a stray or cross-linked shape -- e.g. Antares (alpha
    /// Sco) sits inside the rho-Oph dark-cloud complex, so a nebula's shape can be
    /// cross-linked onto the star's catalog index -- and must still render as a cross,
    /// never an extended-object ellipse. Single source of truth shared by
    /// <see cref="ComputeOverlays"/>, <see cref="GatherSkyMapOverlayCandidates"/>, and the
    /// sky-map search selection marker (<c>SkyMapTab.TryDrawShapeMarker</c>).
    /// </summary>
    /// <param name="hasShape">Whether a usable (non-NaN) angular shape exists for the object.</param>
    public static OverlayMarkerKind ChooseMarkerKind(ObjectType type, bool hasShape) => type switch
    {
        _ when hasShape && IsExtendedObjectType(type) => OverlayMarkerKind.Ellipse,
        _ when IsStarType(type)                       => OverlayMarkerKind.Cross,
        _                                             => OverlayMarkerKind.Circle,
    };

    /// <summary>
    /// Returns a priority score for a common name (lower = better). Delegates to
    /// <see cref="CelestialObject.NamePriority"/> so label placement and the sky-map
    /// info panel agree on which name to show.
    /// </summary>
    public static int GetNamePriority(string name) => CelestialObject.NamePriority(name);

    /// <summary>
    /// Builds label lines for an overlay object based on zoom level.
    /// ≤50%: best name only. 50-100%: name + catalog designation. ≥100%: all names + cross indices.
    /// </summary>
    /// <param name="inFrame">
    /// Whether the object falls inside the PHOTOGRAPH, as opposed to on the sky drawn around it.
    /// </param>
    /// <remarks>
    /// <b>The full stack is only for objects the photograph actually contains.</b> Five stacked
    /// identifications (tau PsA / 15 PsA / HIP 109422 / HR 8447 / HD 210302 was the reported case) are
    /// information when they name a star in your subject and decoration when they name a star sitting
    /// on bare sky beside it -- and the sky map behind the frame means most of what projects into the
    /// pane is now the latter. Everything outside the frame keeps the one-line name it had at 50
    /// percent, whatever the zoom. The zoom tiers themselves are unchanged: 100 percent is the right
    /// threshold for the stars a frame is of.
    /// </remarks>
    public static List<string> BuildOverlayLabel(CelestialObject obj, CatalogIndex idx, ICelestialObjectDB db,
        float zoom, bool inFrame = true)
    {
        var lines = new List<string>(4);
        var canonical = obj.Index.ToCanonical();

        // Primary label name. Delegate to CelestialObject.DisplayName so the overlay
        // label and the sky-map info panel (SkyMapInfoPanelData.FromCatalogObject, which
        // reads DisplayName) ALWAYS pick the same name. A bare lowest-score scan keeps the
        // FIRST equal-priority name in HashSet iteration order, which surfaced an arbitrary
        // short alias (e.g. "OPHIUCUS" instead of "Ophiuchus Molecular Cloud") for objects
        // carrying several IAU-style names. DisplayName breaks priority ties by
        // longest-then-alphabetical, so the two agree. DisplayName itself falls back to the
        // canonical designation when there are no common names; we keep null in that case so
        // the `?? canonical` below, and the "add canonical" logic further down, are unchanged.
        // An object without a name goes by its Messier number where it has one, in the panel's title too: "M22" is what people call it.
        string? bestName = obj.CommonNames.Count > 0 ? obj.DisplayName : SkyMapInfoPanelData.MessierNumber(idx, db)?.ToCanonical();

        if (zoom <= 0.5f)
        {
            // Zoomed out: best name only, or catalog designation if no name
            lines.Add(bestName ?? canonical);
        }
        else if (zoom < 1.0f)
        {
            // Medium zoom: best name + catalog designation if different
            lines.Add(bestName ?? canonical);
            if (bestName is not null && bestName != canonical)
            {
                lines.Add(canonical);
            }
        }
        else if (!inFrame)
        {
            // Outside the picture: the name, and nothing else. Same as the zoomed-out tier, because
            // what it is competing with for the reader's attention is the photograph.
            lines.Add(bestName ?? canonical);
        }
        else
        {
            // Full zoom (≥100%): all common names + primary designation + cross indices
            lines.Add(bestName ?? canonical);

            // Add remaining common names (sorted by priority)
            if (obj.CommonNames.Count > 1)
            {
                var sortedNames = new List<(int Priority, string Name)>();
                foreach (var name in obj.CommonNames)
                {
                    if (name != bestName)
                    {
                        sortedNames.Add((GetNamePriority(name), name));
                    }
                }
                sortedNames.Sort((a, b) => a.Priority.CompareTo(b.Priority));
                foreach (var (_, name) in sortedNames)
                {
                    lines.Add(name);
                }
            }

            // Add canonical designation if not already shown as a common name
            if (bestName is not null && bestName != canonical && !obj.CommonNames.Contains(canonical))
            {
                lines.Add(canonical);
            }

            // Add cross-catalog indices, capped to keep the label block readable.
            // Some NGC/IC/UGC entries have 50+ cross-references (NED designations,
            // mirror entries, etc.) which would otherwise dump a wall of text over
            // a single object. Three lines is plenty for a user to recognize the
            // object; the catalog browser can show the full list on demand.
            const int MaxCrossIndices = 3;
            if (db.TryGetCrossIndices(idx, out var crossIndices))
            {
                var added = 0;
                foreach (var crossIdx in crossIndices)
                {
                    if (added >= MaxCrossIndices) break;

                    var crossCanon = crossIdx.ToCanonical();
                    // Skip Tycho entries (too verbose) and what already stands above
                    if (crossIdx.ToCatalog() != Catalog.Tycho2 && crossCanon != canonical && crossCanon != bestName)
                    {
                        lines.Add(crossCanon);
                        added++;
                    }
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// Computes the screen-space position angle by projecting a small sky offset through the WCS.
    /// Returns angle in radians (0 = up on screen, clockwise positive).
    /// </summary>
    public static float ComputeScreenPA(WCS wcs, double raH, double decDeg, Half paFromNorth)
    {
        if (Half.IsNaN(paFromNorth))
        {
            return 0f;
        }

        var paDeg = (double)paFromNorth;
        var paRad = paDeg * Math.PI / 180.0;

        // Compute a small offset along the PA direction in sky coordinates
        var offsetArcmin = 1.0;
        var offsetDeg = offsetArcmin / 60.0;

        // PA is measured N through E on the sky
        var dDecDeg = offsetDeg * Math.Cos(paRad);
        var dRADeg = offsetDeg * Math.Sin(paRad) / Math.Cos(decDeg * Math.PI / 180.0);
        var dRAH = dRADeg / 15.0;

        var center = wcs.SkyToPixel(raH, decDeg);
        var tip = wcs.SkyToPixel(raH + dRAH, decDeg + dDecDeg);

        if (center is not { } c || tip is not { } t)
        {
            return 0f;
        }

        // The angle is consumed by EllipseAxes, which lays the major axis along
        // (cos, sin) -- a MATH angle measured from screen +x, in the SAME screen frame
        // WcsAnnotationLayer.ImageToScreen produces. So this is a plain atan2(dY, dX)
        // over that mapping's own output and nothing else.
        //
        // Two separate reflections used to live in these three lines, which is why the
        // ellipse could look plausible at some angles and never be right:
        //   * atan2(dx, dy) measured from screen UP (a compass bearing), reflecting the
        //     shape about the screen diagonal -- a fixed point at PA 45.
        //   * dy was NEGATED "because screen Y is flipped". ImageToScreen does not flip
        //     it (sy = offset + imgY * zoom), and that mapping is what every WCS-drawn
        //     thing uses -- which is why the star markers always landed correctly while
        //     the ellipse did not. Negating here reflected it about the horizontal axis.
        var dx = (float)(t.X - c.X);
        var dy = (float)(t.Y - c.Y);
        return MathF.Atan2(dy, dx);
    }

    /// <summary>
    /// The semi-axis VECTORS of an overlay ellipse, from its semi-axes in pixels and its angle: the
    /// major axis lies along <c>(cos, sin)</c> of <paramref name="angleRad"/>, a MATH angle from
    /// screen +x in the frame <c>WcsAnnotationLayer.ImageToScreen</c> produces (the convention
    /// <see cref="ComputeScreenPA"/> documents), and the minor axis is a quarter turn on. These are
    /// what <c>Renderer.DrawEllipse</c> and <c>Renderer.FillEllipse</c> take, so the FITS viewer's
    /// GPU overlay (<c>VkOverlayShapes.DrawEllipse</c>) and the CPU "save annotated view" path
    /// (<c>AnnotatedRasterExport.DrawEllipseOverlay</c>) draw the marker's own shape through the
    /// abstraction, anti-aliased and with a pixel-width stroke, on every backend alike.
    /// </summary>
    /// <remarks>
    /// This replaces a polyline walk both callers shared (16 to 64 flat segments with an integer
    /// stroke), which itself replaced a copy in the viewer that had drifted to using the angle only
    /// to size an axis-aligned bounding box (found on M31: PA 35 degrees rendered upright and barely
    /// elongated). The walk existed because the renderer's ellipse was axis-aligned only; DIR.Lib
    /// 10.4 declares the affine one on the abstraction, so the one thing left to state here is which
    /// way the axes point. <see cref="TianWen.UI.Abstractions.SkyMapTab"/>'s atlas markers do NOT go
    /// through this: that path derives its axes by reprojecting through the view matrix in the vertex
    /// shader every frame (the atlas view rotates freely) and draws hundreds of markers as one
    /// instanced call.
    /// </remarks>
    public static ((float X, float Y) U, (float X, float Y) V) EllipseAxes(float semiMajor, float semiMinor, float angleRad)
    {
        var (sin, cos) = MathF.SinCos(angleRad);
        return ((semiMajor * cos, semiMajor * sin), (-semiMinor * sin, semiMinor * cos));
    }

    /// <summary>
    /// Single source of truth for overlay-ellipse orientation, shared by the CPU
    /// selection marker (<c>SkyMapTab.TryDrawShapeMarker</c>) and -- as a
    /// hand-maintained GPU mirror -- the sky-map overlay shader
    /// (<c>VkSkyMapPipeline.OverlayEllipseVertexSource</c>). The shader computes the
    /// equivalent angle form <c>totalAngle = atan2(north.y, north.x) - paFromNorth</c>
    /// and draws the major axis along <c>(cos(totalAngle), sin(totalAngle))</c>; keep
    /// the two in lockstep.
    /// <para>
    /// Given the screen-space direction of celestial north at the object (already
    /// projected; screen +x is right, +y is DOWN) and the position angle in radians
    /// measured from north toward east, returns the screen-space unit vectors of the
    /// ellipse major and minor axes. The sky map is east-left (see
    /// <see cref="SkyMapProjection"/>: "RA increases to the left"), so a positive PA
    /// rotates the major axis from north toward screen-left -- i.e. true sky position
    /// angle. At PA = 0 the major axis lies along celestial north.
    /// </para>
    /// <para>
    /// <b>North alone does not fix east, which is why <paramref name="mirrored"/> exists.</b>
    /// East is derived here as a fixed quarter turn of north, and that encodes ONE
    /// handedness. <see cref="SkyMapState.MirrorView"/> reflects the view's right axis
    /// (<see cref="SkyMapState.ComputeViewMatrix"/>), which leaves the projected north
    /// direction looking perfectly reasonable while putting east on the other side -- so
    /// a mirrored view drew every ellipse reflected about north, tracking nothing. The
    /// handedness is a property of the VIEW, not of the marker, because the view matrix
    /// is rigid and the projection conformal; one flag covers the whole frame.
    /// </para>
    /// <para>
    /// Mirroring is applied as a NEGATED POSITION ANGLE, because it is exactly that:
    /// <c>cos(pa)*north - sin(pa)*east == cos(-pa)*north + sin(-pa)*east</c>. That
    /// identity is what lets both GPU copies of this stay byte-identical -- the caller
    /// negates the angle it puts in the instance stream
    /// (<see cref="OverlayEllipseInstances.Build"/>) and the shaders need no mirror
    /// uniform, no edit and no re-bake.
    /// </para>
    /// </summary>
    /// <param name="mirrored">Whether the view reflects the sky's handedness
    /// (<see cref="SkyMapState.MirrorView"/>). Deliberately not optional: every caller
    /// has a view, and a silent default is how the sky map came to have this bug.</param>
    /// <returns>Major and minor axis screen-space unit vectors. Falls back to the
    /// screen axes (1,0)/(0,1) when the supplied north direction is degenerate.</returns>
    public static (float MajorX, float MajorY, float MinorX, float MinorY)
        ComputeEllipseScreenAxes(float northX, float northY, float paRad, bool mirrored)
    {
        if (mirrored)
        {
            paRad = -paRad;
        }

        var nlen = MathF.Sqrt(northX * northX + northY * northY);
        if (nlen < 1e-6f)
        {
            return (1f, 0f, 0f, 1f);
        }
        var nx = northX / nlen;
        var ny = northY / nlen;

        // East = north rotated -90 deg in screen space (east-left map): (ny, -nx).
        var ex = ny;
        var ey = -nx;

        var (sin, cos) = MathF.SinCos(paRad);
        // Major axis = cos(PA) * north + sin(PA) * east.
        var majorX = cos * nx + sin * ex;
        var majorY = cos * ny + sin * ey;
        // Minor axis is the major axis rotated +90 deg in screen space. The sign is
        // irrelevant for a symmetric ellipse, but matching the GPU keeps the two exact.
        var minorX = -majorY;
        var minorY = majorX;
        return (majorX, majorY, minorX, minorY);
    }

    /// <summary>Pinned-target halo geometry, shared by the CPU primitive overlay
    /// (<c>SkyMapTab.RenderObjectOverlayPrimitive</c>) and the GPU instanced overlay
    /// (<c>VkSkyMapTab</c>) so the two surfaces draw the same halo. The numbers used to be
    /// restated in both, in code and again in each comment.</summary>
    /// <remarks>1.5x the marker's own size, never under 16 px (dpi-scaled) on the semi-major
    /// axis, stroked 3 px. Feed the first two to <see cref="EllipseLegibilityScale"/> for an
    /// ellipse marker so the halo keeps the object's axis ratio.</remarks>
    public const float PinnedHaloScale = 1.5f;

    /// <inheritdoc cref="PinnedHaloScale"/>
    public const float PinnedHaloMinSemiMajorPx = 16f;

    /// <inheritdoc cref="PinnedHaloScale"/>
    public const float PinnedHaloStrokePx = 3f;

    /// <summary>
    /// The HOVER spot's radius bounds, in screen pixels before the dpi scale. The spot is drawn at
    /// the hit radius the resolver actually used, clamped between these two: below the floor a
    /// point source's own radius is smaller than the cursor and the spot would be invisible under
    /// it, above the ceiling a frame-filling nebula's hit radius would wash the whole view.
    /// </summary>
    /// <remarks>
    /// Clamping means the spot stops being a literal picture of the hit region for the largest and
    /// smallest objects, which is the right trade: it is there to say WHICH object a click would
    /// take, and the answer is the same whatever size the wash is drawn at. What it must never do
    /// is disagree with the click about the object itself, which is why both come from one resolver
    /// (<c>SkyMapSearchActions.TryResolveHit</c>) rather than from two hit tests.
    /// </remarks>
    public const float HoverSpotMinRadiusPx = 9f;

    /// <inheritdoc cref="HoverSpotMinRadiusPx"/>
    public const float HoverSpotMaxRadiusPx = 36f;

    /// <summary>
    /// A SELECTION marker's sizing, shared by the sky atlas's crosshair ellipse
    /// (<c>SkyMapTab.TryDrawShapeMarker</c>) and the FITS viewer's selection ring
    /// (<c>ImageRendererBase.TryDrawSelectionShape</c>), for the same reason the halo geometry above
    /// is shared: a selection that changes size or tightness depending on which host drew it is not
    /// one marker, and the user meets both surfaces in the same session.
    /// </summary>
    /// <remarks>
    /// The floor scales the ellipse UNIFORMLY through <see cref="EllipseLegibilityScale"/>, so the
    /// marker always keeps the object's real axis ratio and position angle; it is a legibility
    /// minimum on the projected semi-major axis (most galaxies project to a couple of pixels at
    /// ordinary zooms). There is no slack: the ring IS the object's ellipse, drawn from the same
    /// inputs the overlay marker is, in the selection colour at <see cref="SelectionStrokePx"/>. The
    /// viewer leaves the marker out under it and the atlas covers its own; a ring a few percent
    /// outside the marker, which is what a slack factor gave, read as a double outline rather than a
    /// selection.
    /// </remarks>
    public const float SelectionMinSemiMajorPx = 10f;

    /// <summary>
    /// The stroke of a shaped object's selection ring, in design pixels, on both surfaces: the two
    /// 1.5 px strokes of the shapeless circle pair, as one. The viewer's ring used to be a pair too,
    /// with the outer a uniform scale of the inner, and a uniformly scaled pair cannot read as two
    /// rings on anything elongated: the rings sit 4.5 px apart along the major axis and 4.5 times the
    /// axis ratio apart along the minor, which on M31 is 1.6 px, less than the strokes themselves, so
    /// the pair fused into one line along the sides and split into two at the ends. One ring of the
    /// pair's combined weight is what the pair was trying to be.
    /// </summary>
    public const float SelectionStrokePx = 3f;

    /// <summary>
    /// The alpha an overlay marker or label draws at: 0 under the ground (below the horizon while the
    /// caller draws the ground, <paramref name="clipBelowHorizon"/>), else <paramref name="fovAlpha"/>
    /// unless it is pinned. A caller skips a marker at 0 rather than drawing it unseen.
    /// </summary>
    /// <remarks>
    /// A pinned target is exempt from the wide-FOV fade but NOT from the ground, which is the
    /// half that kept getting restated slightly differently: the rule appears once per marker kind
    /// per surface (ellipse instances, crosses, labels; desktop and browser), and a landmark that
    /// fades with zoom on one of them stops being a landmark. The ground is opaque (the owner,
    /// 2026-11-25: you cannot see through it); it used to dim such a marker to 0.35.
    /// </remarks>
    public static float MarkerAlpha(
        bool isPinned, double ra, double dec, bool clipBelowHorizon, SiteContext site, float fovAlpha)
    {
        if (clipBelowHorizon && !site.IsAboveHorizon(ra, dec))
        {
            return 0f;
        }
        return isPinned ? 1f : fovAlpha;
    }

    /// <summary>
    /// Drops the projected items under the ground (below the horizon while <paramref name="clipBelowHorizon"/>), so no
    /// label is placed, drawn or made clickable for an object nobody can see; in place, without a per-frame closure.
    /// </summary>
    public static void RemoveUnderTheGround(List<OverlayItem> items, bool clipBelowHorizon, SiteContext site)
    {
        if (!clipBelowHorizon)
        {
            return;
        }

        var kept = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (site.IsAboveHorizon(item.RA, item.Dec))
            {
                items[kept++] = item;
            }
        }
        items.RemoveRange(kept, items.Count - kept);
    }

    /// <summary>
    /// Uniform scale factor that grows a projected ellipse to a legibility floor on its
    /// semi-major axis, never returning less than <paramref name="minScale"/>.
    /// <para>
    /// Shared by the three places that need a marker to stay visible when the object projects
    /// to a couple of pixels: the search selection ellipse
    /// (<c>SkyMapTab.TryDrawShapeMarker</c>) and the pinned-target halo on both the CPU
    /// (<c>SkyMapTab.DrawOverlayEllipse</c>) and GPU (<c>VkSkyMapTab</c>) overlay paths. The
    /// factor is deliberately UNIFORM (callers apply it to both semi-axes), so the marker
    /// keeps the object's real axis ratio and position angle. Sizing one axis alone (or
    /// substituting a circle of the major-axis radius, which both halo paths used to do) turns
    /// an elongated galaxy's marker into a circle, which is what made a selected or pinned
    /// ellipse read as a circle at ordinary zooms.
    /// </para>
    /// </summary>
    /// <param name="semiMajorPx">Projected semi-major axis in screen pixels.</param>
    /// <param name="minSemiMajorPx">Legibility floor for the semi-major axis, in screen pixels
    /// (callers pass a dpi-scaled value).</param>
    /// <param name="minScale">Scale applied even when the projected size already clears the
    /// floor; 1 keeps the true size, more sits outside the object's own outline.</param>
    /// <returns>A factor >= <paramref name="minScale"/>. A non-positive or non-finite
    /// <paramref name="semiMajorPx"/> yields <paramref name="minScale"/> rather than an
    /// infinite or NaN scale.</returns>
    public static float EllipseLegibilityScale(float semiMajorPx, float minSemiMajorPx, float minScale)
        => semiMajorPx > 0f && float.IsFinite(semiMajorPx)
            ? MathF.Max(minSemiMajorPx / semiMajorPx, minScale)
            : minScale;

    /// <summary>
    /// Computes a label priority score (higher = more important) used to decide
    /// which labels to place when crowded. Factors in: has-a-name bonus,
    /// brightness (V_Mag), and on-sky size (shape major axis).
    /// </summary>
    /// <remarks>
    /// <para>A name outweighs a number of about the same brightness: at six points for any name at all, the bare "NGC 6633" (magnitude
    /// 4.6) was written over a quarter of the sky before the North America Nebula, which nobody gave a magnitude.</para>
    /// The score is a stable function of the object alone; it does not depend
    /// on the current viewport or on neighbouring objects. That is what makes
    /// priority-based label placement stable under panning: the relative order
    /// of items never changes frame-to-frame for a given catalog state.
    /// </remarks>
    public static float ComputeLabelPriority(CelestialObject obj, CatalogIndex idx, ICelestialObjectDB db)
    {
        var priority = 0f;

        // Having a name (e.g. "Andromeda", "Sirius") is the strongest
        // signal that the object is culturally / observationally significant,
        // and a Messier number says it is one that people look for.
        if (obj.HasProperName)
        {
            priority += 10f;
        }
        if (SkyMapInfoPanelData.MessierNumber(idx, db) is not null)
        {
            priority += 3f;
        }

        // Size: log-scaled so a 1 deg object doesn't dominate a 0.1 deg one
        // by 10x. Capped so giant nebulae don't drown everything else.
        var size = 0f;
        if (db.TryGetShape(idx, out var shape) && !Half.IsNaN(shape.MajorAxis))
        {
            var majorArcmin = (float)shape.MajorAxis;
            if (majorArcmin > 0f)
            {
                size = Math.Clamp(MathF.Log10(majorArcmin + 1f), 0f, 3f);
            }
        }

        // Brightness: V_Mag 0 contributes ~15, V_Mag 15 contributes 0. Objects
        // with unknown magnitude get a small baseline so they can still be
        // labeled in sparse regions, and more the larger they are: the large
        // nebulae are the ones without one.
        priority += Half.IsNaN(obj.V_Mag) ? 2f + (3f * size) : Math.Max(0f, 15f - (float)obj.V_Mag);

        return priority + size;
    }

    /// <summary>
    /// Computes the extended-object magnitude cutoff based on field-of-view in arcminutes.
    /// </summary>
    /// <remarks>
    /// The 5-to-30 degree tier admits the whole Messier list (its faintest member, M91, is V 10.2).
    /// It used to stop at 8.0, which was labelled "Messier-class only" and was not: M32 (V 8.13) and
    /// M110 (V 8.15) fell off an 8-degree M31 frame shown at fit, while NGC 218 and NGC 389 beside
    /// it, which carry no V magnitude at all and so pass every tier, stayed marked. Any frame wider
    /// than 5 degrees on its short side sat in that tier, which is every widefield lens. The 8.0
    /// tier survives past 30 degrees, where the wide gather sweeps the whole sphere and the cutoff
    /// is what bounds its cost; <see cref="WideFovDeg"/> lies above it, so the wide overlay key's
    /// claim that both cutoffs are flat by then still holds.
    /// </remarks>
    public static double GetExtendedMagCutoff(double fovArcmin) => fovArcmin switch
    {
        > 1800.0 => 8.0,  // > 30 degrees: the brightest only
        > 300.0 => 10.5,  // 5-30 degrees: the whole Messier list
        > 60.0 => 12.0,   // 1-5 degrees: bright NGC/IC
        _ => 20.0          // < 1 degree: show all
    };

    /// <summary>
    /// The field of view, in arcminutes, the magnitude cutoffs are asked at: the short side of the
    /// VISIBLE area, not the whole frame.
    /// </summary>
    /// <remarks>
    /// One derivation for the overlay's gather and for the click resolver, so a click is gated by
    /// exactly the cutoff the overlay drew with (#709).
    /// </remarks>
    public static double ViewFieldArcmin(ViewportLayout layout, WCS wcs)
        => MathF.Min(layout.AreaWidth, layout.AreaHeight) / layout.Zoom * wcs.PixelScaleArcsec / 60.0;

    /// <summary>
    /// Computes the star magnitude cutoff based on field-of-view in arcminutes.
    /// </summary>
    public static double GetStarMagCutoff(double fovArcmin) => fovArcmin switch
    {
        > 300.0 => 1.0,   // > 5 degrees: only the very brightest
        > 120.0 => 2.5,   // 2-5 degrees: naked-eye bright
        > 60.0 => 4.0,    // 1-2 degrees: moderate
        > 30.0 => 5.5,    // 0.5-1 degrees
        _ => FaintestStarMagCutoff // < 0.5 degrees: show fainter stars
    };

    /// <summary>
    /// Whether an object is bright enough for a field with this magnitude cutoff: the one rule of the viewer's overlay, the map's
    /// gather and what the map's pointer lands on.
    /// </summary>
    /// <remarks>
    /// <para>An object nobody gave a magnitude passes at every field, because the large nebulae have none.</para>
    /// <para><b>A star of a star catalogue whose row lacks the number</b> (481 of the Bright Star Catalogue's) is one the eye can see and
    /// none of the brightest, so it counts as magnitude <see cref="UnmeasuredStarMag"/>: 183 of them have a designation to show, and at
    /// every field they wrote "49 Leo", "10 Vir" and "32 Boo" over half the sky.</para>
    /// <para><b>A star only a catalogue of nebulae or clusters lists, and without a magnitude, is a faint one</b>: the infrared source
    /// that drives a jet (HH 30 IRS, LDN 1551 IRS 5), or the star an observer once took for a nebula (NGC 1554). It passed at every field
    /// too, and put "LDN 1551 IRS 5 3rd Component" on a map twenty degrees wide where a star has to be brighter than magnitude 1
    /// (reported 2026-12-28). It now waits for the cutoff of the narrowest fields.</para>
    /// </remarks>
    public static bool PassesMagnitudeCutoff(in CelestialObject obj, double cutoff)
        => !Half.IsNaN(obj.V_Mag)
            ? (double)obj.V_Mag <= cutoff
            : IsFaintStarWithoutMagnitude(in obj) ? cutoff >= FaintestStarMagCutoff
            : !IsStarWithoutMagnitude(in obj) || cutoff >= UnmeasuredStarMag;

    /// <summary>
    /// A star without a magnitude that no star catalogue lists: see <see cref="PassesMagnitudeCutoff"/>. An association, a cluster and
    /// a stream carry the star sign in their type too and are no star.
    /// </summary>
    public static bool IsFaintStarWithoutMagnitude(in CelestialObject obj)
        => IsStarWithoutMagnitude(in obj)
            && obj.Index.ToCatalog() is not (Catalog.HR or Catalog.HD or Catalog.HIP or Catalog.Tycho2 or Catalog.Pl);

    private static bool IsStarWithoutMagnitude(in CelestialObject obj)
        => Half.IsNaN(obj.V_Mag) && IsStarType(obj.ObjectType) && !IsExtendedObjectType(obj.ObjectType)
            && obj.ObjectType is not (ObjectType.ClusterStar or ObjectType.Stream) && obj.Index.ToCatalog() is not Catalog.Pl;

    // What a star of a star catalogue counts as where its row has no magnitude: the catalogue ends at 6.5, and most are near the end.
    private const double UnmeasuredStarMag = 5.0;

    // The star cutoff of the narrowest fields (GetStarMagCutoff): what a star of unknown brightness has to wait for.
    private const double FaintestStarMagCutoff = 7.0;

    /// <summary>
    /// The faintest a CONSTELLATION-FIGURE star may be and still be drawn, whatever the field of view.
    /// </summary>
    /// <remarks>
    /// <para><b>A star that draws a constellation line is not competing with the rest of the sky for
    /// the reader's attention -- it IS the reader's landmark</b>, so the field-of-view tiers above are
    /// the wrong gate for it. At a wide field they leave only magnitude 1.0, which drops most of every
    /// figure: tau PsA is about 4.9 and needed the field under a degree before it appeared at all.
    /// Reported as "esp. the ones in the constellation should certainly trigger earlier", with "100
    /// percent makes still sense for the constellation stars".</para>
    /// <para><b>5.0 rather than a waiver.</b> The figure set is roughly a thousand stars and its
    /// faintest members are around the naked-eye limit, so waiving the cutoff outright would put every
    /// one of them in a wide view; 5.0 keeps the stars a figure is actually READ by (about 1600 over
    /// the whole sky) and drops the rest back onto the tiers. It is a floor, never a ceiling -- a
    /// narrow field still shows fainter stars through <see cref="GetStarMagCutoff"/>, figure member or
    /// not.</para>
    /// <para><b>This is the DRAW gate, not the label tier.</b> Making figure stars appear earlier is
    /// the ask; making them show a five-line identification stack earlier is not, and
    /// <see cref="BuildOverlayLabel"/> still decides that from the zoom (and from whether the star is
    /// in the frame at all).</para>
    /// </remarks>
    public const double FigureStarMagCutoff = 5.0;

    /// <summary>
    /// The constellation-figure stars as HIP <see cref="CatalogIndex"/> values, so a candidate can be
    /// tested by identity rather than by re-deriving a HIP number per frame.
    /// </summary>
    /// <remarks>
    /// <see cref="ConstellationFigures.AllFigureStarHipNumbers"/> is keyed by HIP NUMBER (it is what
    /// the figure polylines are drawn from), while an overlay candidate arrives as whatever catalogue
    /// the object was found under -- commonly TYC or HD. Packing the numbers into indices once, here,
    /// is what makes the per-candidate test a set lookup against the index and its cross-references.
    /// </remarks>
    private static readonly FrozenSet<CatalogIndex> _figureStarIndices = BuildFigureStarIndices();

    private static FrozenSet<CatalogIndex> BuildFigureStarIndices()
    {
        var hipNumbers = ConstellationFigures.AllFigureStarHipNumbers;
        var digits = Catalog.HIP.GetNumericalIndexSize();
        var set = new HashSet<CatalogIndex>(hipNumbers.Count);

        foreach (var hip in hipNumbers)
        {
            var idx = EnumHelper.PrefixedNumericToASCIIPackedInt<CatalogIndex>(
                (ulong)Catalog.HIP, hip, digits);
            if (idx != default)
            {
                set.Add(idx);
            }
        }

        return set.ToFrozenSet();
    }

    /// <summary>
    /// Whether <paramref name="index"/> -- or any catalogue it cross-references -- is one of the stars
    /// a constellation figure is drawn through.
    /// </summary>
    /// <remarks>
    /// The cross-references are why this is not a single lookup: the same star is HIP 109422, HR 8447
    /// and HD 210302, and which of those an overlay candidate arrives as depends on the catalogue it
    /// was found in rather than on anything about the star.
    /// </remarks>
    public static bool IsConstellationFigureStar(CatalogIndex index, IReadOnlySet<CatalogIndex>? crossIndices)
    {
        if (_figureStarIndices.Contains(index))
        {
            return true;
        }

        if (crossIndices is null)
        {
            return false;
        }

        foreach (var cross in crossIndices)
        {
            if (_figureStarIndices.Contains(cross))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes all overlay items for the current viewport.
    /// </summary>
    /// <param name="layout">Viewport geometry.</param>
    /// <param name="wcs">World Coordinate System for pixel ↔ sky conversions.</param>
    /// <param name="db">Celestial object database.</param>
    /// <param name="measureText">Callback to measure text width: (text, fontSize) → width in pixels.</param>
    /// <param name="baseFontSize">Base font size (before DPI scaling) for labels.</param>
    /// <returns>Sorted list of overlay items (brightest first).</returns>
    /// <param name="onlyWithPicture">The <c>[I]</c> sub-setting of the object layer: narrow to the
    /// objects the imagery bake verified a picture for. Carried here because the viewer's in-frame
    /// overlay is a FOURTH producer of markers driven by the same palette rows, and a row that
    /// reaches the sky around the photograph but not the photograph itself leaves the objects it
    /// filtered still marked and labelled on the frame.</param>
    /// <param name="showDarkNebulae">Whether dark nebulae are among the types drawn. False drops
    /// them, which is what the sky map's own [D] row means -- and this overlay has to honour it too
    /// while both are on screen, or switching the row off leaves every dark nebula INSIDE the frame
    /// still marked, by a producer the row does not reach.</param>
    public static List<OverlayItem> ComputeOverlays(
        ViewportLayout layout,
        WCS wcs,
        ICelestialObjectDB db,
        Func<string, float, float> measureText,
        float baseFontSize,
        bool showDarkNebulae = true,
        bool onlyWithPicture = false)
    {
        var result = new List<OverlayItem>();

        if (layout.ImageWidth <= 0 || layout.ImageHeight <= 0)
        {
            return result;
        }

        var scale = layout.Zoom;

        // Use the full image extent for RA/Dec query (matching the WCS grid),
        // so overlays are found for all objects on the image regardless of pan position.
        // Off-screen culling below still clips to the visible viewport for rendering.
        // In the frame's own pixel coordinates, where the centre of pixel i is i and the raster
        // therefore runs from -0.5 to Width - 0.5.
        var visLeft = -0.5;
        var visRight = layout.ImageWidth - 0.5;
        var visTop = -0.5;
        var visBottom = layout.ImageHeight - 0.5;

        // Compute FOV for zoom-dependent filtering
        var pixelScaleArcsec = wcs.PixelScaleArcsec;
        var fovArcmin = ViewFieldArcmin(layout, wcs);

        var magCutoff = GetExtendedMagCutoff(fovArcmin);
        var starMagCutoff = GetStarMagCutoff(fovArcmin);

        // Get RA/Dec bounds of the visible area
        var corners = new (double RA, double Dec)?[]
        {
            wcs.PixelToSky(visLeft, visTop),
            wcs.PixelToSky(visRight, visTop),
            wcs.PixelToSky(visLeft, visBottom),
            wcs.PixelToSky(visRight, visBottom),
            wcs.PixelToSky((visLeft + visRight) / 2, (visTop + visBottom) / 2),
        };

        double minRA = double.MaxValue, maxRA = double.MinValue;
        double minDec = double.MaxValue, maxDec = double.MinValue;
        foreach (var c in corners)
        {
            if (c is not { } sky)
            {
                continue;
            }
            minRA = Math.Min(minRA, sky.RA);
            maxRA = Math.Max(maxRA, sky.RA);
            minDec = Math.Min(minDec, sky.Dec);
            maxDec = Math.Max(maxDec, sky.Dec);
        }

        if (minRA > maxRA || minDec > maxDec)
        {
            return result;
        }

        // Handle RA wraparound
        var raWrapped = maxRA - minRA > 12.0;
        if (raWrapped)
        {
            double wrapMin = double.MaxValue, wrapMax = double.MinValue;
            foreach (var c in corners)
            {
                if (c is not { } sky) continue;
                var ra = sky.RA < 12.0 ? sky.RA + 24.0 : sky.RA;
                wrapMin = Math.Min(wrapMin, ra);
                wrapMax = Math.Max(wrapMax, ra);
            }
            minRA = wrapMin;
            maxRA = wrapMax;
        }

        // Expand bounds slightly (1 degree) to catch objects near edges
        minRA -= 1.0 / 15.0;
        maxRA += 1.0 / 15.0;
        minDec = Math.Max(-90.0, minDec - 1.0);
        maxDec = Math.Min(90.0, maxDec + 1.0);

        // Query the spatial index for candidate objects (deep-sky only, no Tycho2)
        var grid = db.DeepSkyCoordinateGrid;
        var seen = new HashSet<CatalogIndex>();
        var candidates = new List<(CatalogIndex Index, CelestialObject Obj, float ScreenX, float ScreenY, bool InFrame)>();

        // Iterate over 1-degree RA/Dec cells covering the viewport
        var decStep = 1.0;
        var raStep = 1.0 / 15.0;

        for (var dec = Math.Floor(minDec); dec <= maxDec; dec += decStep)
        {
            for (var ra = Math.Floor(minRA * 15.0) / 15.0; ra <= maxRA; ra += raStep)
            {
                var queryRA = ra;
                if (raWrapped && queryRA >= 24.0) queryRA -= 24.0;
                if (queryRA < 0.0) queryRA += 24.0;

                foreach (var idx in grid[queryRA, dec])
                {
                    if (!seen.Add(idx))
                    {
                        continue;
                    }

                    if (!db.TryLookupByIndex(idx, out var obj))
                    {
                        continue;
                    }

                    // An association carries the star sign in its type and is no star: held to the stars' cutoff, the Coathanger
                    // and M24 were on no view wider than two degrees.
                    var isExtended = IsExtendedObjectType(obj.ObjectType);
                    var isStar = !isExtended && IsStarType(obj.ObjectType);

                    if (!isExtended && !isStar)
                    {
                        continue;
                    }

                    // The sky map's own [D] and [I] rows, honoured here too while both producers
                    // are drawing: one row has to act everywhere, not only outside the frame. Through
                    // the SAME predicate the gather and the click resolver ask, so this producer
                    // cannot answer differently -- it was a fourth producer with its own copy of the
                    // [D] rule and no copy at all of [I], which left a filtered object unmarked in
                    // the sky and still marked on the photograph.
                    //
                    // showObjects is true here by construction: this overlay only runs when the
                    // viewer's own [O] equivalent (state.ShowOverlays) is on.
                    if (!PassesLayerFilter(obj.ObjectType, isPinned: false,
                            hasPicture: onlyWithPicture && HasVerifiedPicture(db, idx),
                            showObjects: true, showDarkNebulae, onlyWithPicture))
                    {
                        continue;
                    }

                    // Resolved once and used twice: for the duplicate test below and, for a star, to
                    // ask whether it is one a constellation figure is drawn through -- which it can
                    // only answer through the cross-references, since the figure set is keyed by HIP
                    // and a candidate arrives under whatever catalogue it was found in.
                    var hasCrossIndices = db.TryGetCrossIndices(idx, out var crossIndices);

                    // Deduplicate cross-catalog entries (e.g. HIP/HD/HR for the same star)
                    if (hasCrossIndices)
                    {
                        var isDuplicate = false;
                        foreach (var crossIdx in crossIndices)
                        {
                            if (crossIdx != idx && seen.Contains(crossIdx))
                            {
                                isDuplicate = true;
                                break;
                            }
                        }
                        if (isDuplicate)
                        {
                            continue;
                        }
                    }

                    // Magnitude cutoff. A constellation-figure star takes the FigureStarMagCutoff
                    // floor, so it survives a wide field the tiers would have dropped it from -- see
                    // that constant for why it is a floor and not a waiver.
                    var effectiveMagCutoff = isStar ? starMagCutoff : magCutoff;
                    if (isStar
                        && effectiveMagCutoff < FigureStarMagCutoff
                        && IsConstellationFigureStar(idx, hasCrossIndices ? crossIndices : null))
                    {
                        effectiveMagCutoff = FigureStarMagCutoff;
                    }

                    if (!PassesMagnitudeCutoff(in obj, effectiveMagCutoff))
                    {
                        continue;
                    }

                    // Project to pixel coordinates
                    var pixel = wcs.SkyToPixel(obj.RA, obj.Dec);
                    if (pixel is not { } px)
                    {
                        continue;
                    }

                    // Convert to screen coordinates through the one mapping every WCS-drawn thing
                    // uses, so the marker lands where the picture shows the object.
                    var (screenXd, screenYd) = WcsAnnotationLayer.ImageToScreen(px.X, px.Y, layout);
                    var screenX = (float)screenXd;
                    var screenY = (float)screenYd;

                    // Skip if off-screen: margin based on actual object extent
                    var margin = 100f;
                    if (db.TryGetShape(idx, out var earlyShape) && !Half.IsNaN(earlyShape.MajorAxis))
                    {
                        var shapeScreenPx = (float)((double)earlyShape.MajorAxis / 2.0 * scale / (pixelScaleArcsec / 60.0)) + 50f;
                        if (shapeScreenPx > margin) margin = shapeScreenPx;
                    }
                    if (screenX < layout.AreaLeft - margin || screenX > layout.AreaLeft + layout.AreaWidth + margin ||
                        screenY < layout.AreaTop - margin || screenY > layout.AreaTop + layout.AreaHeight + margin)
                    {
                        continue;
                    }

                    // Inside the sensor's own raster. This is what separates an object the frame
                    // CONTAINS from one merely drawn beside it on the sky behind.
                    var inFrame = WcsAnnotationLayer.IsOnImage(px.X, px.Y, layout);
                    candidates.Add((idx, obj, screenX, screenY, inFrame));
                }
            }
        }

        if (candidates.Count == 0)
        {
            return result;
        }

        // Sort by magnitude (brightest first) with CatalogIndex as stable tiebreaker.
        // The tiebreaker is what keeps label placement from twitching when panning the
        // sky map: List<T>.Sort is unstable (QuickSort), and equal-magnitude objects
        // would otherwise swap order between frames, causing the collision loop to
        // hand out different label slots frame-to-frame.
        candidates.Sort((a, b) =>
        {
            var aMag = Half.IsNaN(a.Obj.V_Mag) ? 99.0 : (double)a.Obj.V_Mag;
            var bMag = Half.IsNaN(b.Obj.V_Mag) ? 99.0 : (double)b.Obj.V_Mag;
            var c = aMag.CompareTo(bMag);
            return c != 0 ? c : ((ulong)a.Index).CompareTo((ulong)b.Index);
        });

        var arcminToPixels = scale / (pixelScaleArcsec / 60.0);
        var labelSize = baseFontSize * layout.DpiScale * 0.85f;

        foreach (var (idx, obj, cx, cy, inFrame) in candidates)
        {
            OverlayMarker marker;
            var hasShape = db.TryGetShape(idx, out var shape)
                && !Half.IsNaN(shape.MajorAxis) && !Half.IsNaN(shape.MinorAxis);
            var circleRadius = 8f * layout.DpiScale;
            switch (ChooseMarkerKind(obj.ObjectType, hasShape))
            {
                case OverlayMarkerKind.Ellipse:
                {
                    var semiMajPx = (float)((double)shape.MajorAxis / 2.0 * arcminToPixels);
                    var semiMinPx = (float)((double)shape.MinorAxis / 2.0 * arcminToPixels);

                    // An ellipse under 3 px cannot show its shape, so it takes the circle a shapeless
                    // object of its type gets. It used to be DROPPED here, which made zooming out remove
                    // exactly the objects that HAVE a shape while shapeless ones beside them kept their
                    // circle: on Stephan's Quintet, NGC 7319 and 7320 went and HCG 92 and NGC 7318 stayed
                    // ringed. Too small for its shape is not too small to mark.
                    if (semiMajPx < 3f)
                    {
                        marker = OverlayMarker.Circle(circleRadius);
                        break;
                    }

                    var paScreen = ComputeScreenPA(wcs, obj.RA, obj.Dec, shape.PositionAngle);
                    marker = OverlayMarker.Ellipse(semiMajPx, semiMinPx, paScreen);
                    break;
                }
                case OverlayMarkerKind.Cross:
                {
                    var arm = 6f * layout.DpiScale;
                    marker = OverlayMarker.Cross(arm);
                    break;
                }
                default:
                {
                    marker = OverlayMarker.Circle(circleRadius);
                    break;
                }
            }

            var lines = BuildOverlayLabel(obj, idx, db, scale, inFrame);

            result.Add(new OverlayItem
            {
                Index = idx,
                ScreenX = cx,
                ScreenY = cy,
                RA = obj.RA,
                Dec = obj.Dec,
                ObjectType = obj.ObjectType,
                Marker = marker,
                LabelLines = lines,
                LabelPriority = ComputeLabelPriority(obj, idx, db),
                LabelSlotHint = (int)((ulong)idx & 3),
                StableSortKey = (ulong)idx,
                HasPicture = HasVerifiedPicture(db, idx),
            });
        }

        return result;
    }

    /// <summary>
    /// Whether the object's verified article carries a picture: the table the imagery bake produced
    /// (<see cref="ICelestialObjectDB.TryGetArticle"/>), never a guess from a designation. It is what the
    /// atlas's picture mark after a label asks, so a mark and the panel's picture can never disagree.
    /// </summary>
    public static bool HasVerifiedPicture(ICelestialObjectDB db, CatalogIndex index)
        => db.TryGetArticle(index, out var article) && article.Image is not null;

    /// <summary>
    /// Whether a gathered candidate survives the per-layer visibility gates: dark nebulae follow the
    /// [D] layer, every other catalog object follows [O], and <paramref name="onlyWithPicture"/>
    /// narrows whatever those admit to the objects the imagery bake verified a picture for. A pinned
    /// planner target passes all three -- it is a landmark, and the user asked for it by name.
    /// </summary>
    /// <remarks>
    /// One predicate, three callers: the desktop's background gather, the browser / offline
    /// primitive path, and the CLICK resolver (<c>SkyMapSearchActions</c>), which has to answer the
    /// same question or a hidden object stays selectable through apparently-empty sky. The first two
    /// had already been written out twice and had to agree by hand; the picture filter would have
    /// made that three copies of a four-term rule.
    /// <para>The picture filter does NOT reach the dark-nebula layer; the comment on the [D] branch
    /// below says why, and <c>TheFilterDoesNotReachTheDarkNebulaLayer</c> pins it. This paragraph
    /// used to say the opposite, from before that branch was written.</para>
    /// </remarks>
    public static bool PassesLayerFilter(
        ObjectType objectType, bool isPinned, bool hasPicture,
        bool showObjects, bool showDarkNebulae, bool onlyWithPicture)
    {
        if (isPinned)
        {
            return true;
        }

        // [D] is its OWN layer and the picture filter does not reach it. That is not a softening of
        // "only with photo": the row is presented as a sub-setting of [O] -- indented under it, and
        // unavailable while it is off -- so filtering a layer that [O] does not govern contradicted
        // the control's own shape, and it did so invisibly.
        //
        // It was also a trap in two keystrokes. With [O] on, turn [I] on; then turn [O] off and [D]
        // on. The filter went on applying (almost no dust lane has a verified article, so the layer
        // emptied), while SkyMapLayer.Toggle answered false because the row is unavailable and
        // ItemsFor drew it dimmed and OFF -- a filter in force, reported as off, with no way to
        // reach it but turning [O] back on. Scoping it here is what makes the row's availability
        // rule and its effect the same rule.
        if (objectType == ObjectType.DarkNeb)
        {
            return showDarkNebulae;
        }

        return showObjects && (!onlyWithPicture || hasPicture);
    }

    /// <summary>
    /// Drops every candidate <see cref="PassesLayerFilter"/> rejects, in place. A no-op when all
    /// three layers are wide open, which is the common case and worth not walking the list for.
    /// </summary>
    public static void ApplyLayerFilter(
        List<OverlayCandidate> candidates,
        bool showObjects, bool showDarkNebulae, bool onlyWithPicture)
    {
        if (showObjects && showDarkNebulae && !onlyWithPicture)
        {
            return;
        }

        // Note the picture filter alone is NOT a no-op even with both layers on, because it narrows
        // the [O] half; and with [O] off it changes nothing, which is why the row may be unavailable
        // then without stranding a filter nobody can reach.

        candidates.RemoveAll(c => !PassesLayerFilter(
            c.ObjectType, c.IsPinned, c.HasPicture, showObjects, showDarkNebulae, onlyWithPicture));
    }

    /// <summary>
    /// Computes the arcmin-to-screen-pixels scale factor for a given viewport height
    /// and FOV. Factored out so candidate gather and per-frame projection agree on
    /// how big an object of a given angular size should appear.
    /// </summary>
    public static float GetArcminToPixels(float viewportHeightPx, double fovDeg)
    {
        var ppr = SkyMapProjection.PixelsPerRadian(viewportHeightPx, fovDeg);
        return (float)(ppr * Math.PI / (180.0 * 60.0));
    }

    /// <summary>
    /// Field of view at or above which the candidate walk sweeps the WHOLE sphere, so the
    /// gathered set stops depending on where the view is pointed.
    ///
    /// <para>One constant rather than the three literal 90s it replaced, because the cache keys
    /// that drop the centre (and now the FOV) above this threshold are only correct if they use
    /// the same number the scan switches on. Two of the three lived in hand-maintained mirrors of
    /// each other, which is exactly the pair that silently drifts.</para>
    /// </summary>
    public const double WideFovDeg = 90.0;

    /// <summary>
    /// Minimum on-screen size, in pixels, for a dark nebula's label and outline to be worth
    /// drawing. Below this it is illegible clutter. Continuous in pixel space rather than the
    /// old binary FOV cut, so appearance fades smoothly with zoom instead of flickering a pile
    /// of labels in and out as a touch zoom crosses a boundary.
    /// </summary>
    public const float DarkNebulaMinOnScreenPx = 6f;

    /// <summary>
    /// Phase A: walk the spatial grid, filter, dedupe, and build label lines. Produces
    /// a view-matrix-independent list of <see cref="OverlayCandidate"/>s.
    /// </summary>
    /// <remarks>
    /// At wide FOV (>= 90 deg) the RA/Dec scan bounds are the whole sphere regardless
    /// of pan angle, so the gathered candidates are a pure function of FOV + rect +
    /// dpi + pins + DB. The GUI tab caches this list and re-projects every frame,
    /// which removes the per-pan grid walk and all per-rebuild List/HashSet allocs
    /// that previously made wide-FOV panning sluggish.
    /// </remarks>
    /// <param name="pinnedOnly">
    /// True when the caller will keep NOTHING but the pinned targets -- i.e. both the [O] and [D]
    /// layers are off and the overlay pass is running only to draw planner landmarks. Then the
    /// grid walk is skipped entirely and the pinned objects are looked up directly.
    ///
    /// <para><b>Without this the walk ran at full price to produce two markers</b>, and worse than
    /// full price: the cheap magnitude/type gate below is disabled whenever any pin exists (a pin
    /// bypasses those filters, and recognising one needs the cross-index closure), so every object
    /// in every scanned cell paid the most expensive question in the loop -- and the caller then
    /// dropped all but the pinned handful. Pinning two DSOs with the overlay OFF therefore made
    /// panning markedly SLOWER than pinning nothing, which is the opposite of what the toggle
    /// suggests, and it is the one configuration a probe with an empty planner never reaches.</para>
    /// </param>
    public static void GatherSkyMapOverlayCandidates(
        in Matrix4x4 viewMatrix,
        double fieldOfViewDeg,
        RectF32 contentRect,
        float dpiScale,
        ICelestialObjectDB db,
        IReadOnlySet<CatalogIndex>? pinnedCatalogIndices,
        List<OverlayCandidate> output,
        bool pinnedOnly = false,
        OverlayGatherScratch? reuse = null)
    {
        // NOTE: this walk is the heavy Phase A pass (60-170ms in dense regions / pole-in-view).
        // It takes the view matrix + FOV by value rather than reading a live SkyMapState so it
        // can run on a background thread (see VkSkyMapTab's async gather) without tearing on the
        // render thread's view updates. It only reads the (immutable-after-init) catalog DB.
        output.Clear();

        if (contentRect.Width <= 0 || contentRect.Height <= 0)
        {
            return;
        }

        if (pinnedOnly)
        {
            GatherPinnedOnly(db, pinnedCatalogIndices, LabelZoomFor(fieldOfViewDeg), output);
            return;
        }

        var ppr = SkyMapProjection.PixelsPerRadian(contentRect.Height, fieldOfViewDeg);
        var cxView = contentRect.X + contentRect.Width * 0.5f;
        var cyView = contentRect.Y + contentRect.Height * 0.5f;

        // FOV-driven magnitude cutoffs share the viewer's heuristics; FOV is in arcminutes.
        var fovArcmin = fieldOfViewDeg * 60.0;
        var magCutoff = GetExtendedMagCutoff(fovArcmin);
        var starMagCutoff = GetStarMagCutoff(fovArcmin);

        // RA/Dec bounds: sample a 5x5 grid of viewport points and take the min/max.
        // A coarser 3x3 grid missed RA/Dec extent at certain viewing angles (especially
        // in Horizon mode where the equatorial grid is rotated relative to the viewport),
        // causing overlays to vanish on one side of the screen.
        Span<(double RA, double Dec)> corners = stackalloc (double, double)[25];
        var idx = 0;
        for (var iy = 0; iy < 5; iy++)
        {
            for (var ix = 0; ix < 5; ix++)
            {
                var sx = contentRect.X + ix * 0.25f * contentRect.Width;
                var sy = contentRect.Y + iy * 0.25f * contentRect.Height;
                corners[idx++] = SkyMapProjection.UnprojectWithMatrix(sx, sy, viewMatrix, ppr, cxView, cyView);
            }
        }

        double minRA = double.MaxValue, maxRA = double.MinValue;
        double minDec = double.MaxValue, maxDec = double.MinValue;
        foreach (var (ra, dec) in corners)
        {
            if (double.IsNaN(ra) || double.IsNaN(dec)) continue;
            minRA = Math.Min(minRA, ra);
            maxRA = Math.Max(maxRA, ra);
            minDec = Math.Min(minDec, dec);
            maxDec = Math.Max(maxDec, dec);
        }

        if (minRA > maxRA || minDec > maxDec)
        {
            return;
        }

        // RA wraparound: if the projected span straddles 0h/24h, re-scan with shifted RA.
        var raWrapped = maxRA - minRA > 12.0;
        if (raWrapped)
        {
            double wrapMin = double.MaxValue, wrapMax = double.MinValue;
            foreach (var (ra, _) in corners)
            {
                if (double.IsNaN(ra)) continue;
                var raShifted = ra < 12.0 ? ra + 24.0 : ra;
                wrapMin = Math.Min(wrapMin, raShifted);
                wrapMax = Math.Max(wrapMax, raShifted);
            }
            minRA = wrapMin;
            maxRA = wrapMax;
        }

        // If a celestial pole is inside (or near) the view frustum, the 9-corner
        // sample's RA bounds are meaningless: every RA projects through the pole.
        // Detect pole-in-view directly by projecting both poles and widen to a full
        // RA/Dec sweep if either sits inside the viewport plus a cull-margin band.
        // This replaces a hard FieldOfViewDeg >= 90 switch that caused objects to
        // pop in/out as the user zoomed across 90 degrees.
        var polePadding = 200f;
        var poleInView =
            (SkyMapProjection.ProjectWithMatrix(0.0, 90.0, viewMatrix, ppr, cxView, cyView,
                out var npx, out var npy)
             && npx >= contentRect.X - polePadding && npx <= contentRect.X + contentRect.Width + polePadding
             && npy >= contentRect.Y - polePadding && npy <= contentRect.Y + contentRect.Height + polePadding)
            ||
            (SkyMapProjection.ProjectWithMatrix(0.0, -90.0, viewMatrix, ppr, cxView, cyView,
                out var spx, out var spy)
             && spx >= contentRect.X - polePadding && spx <= contentRect.X + contentRect.Width + polePadding
             && spy >= contentRect.Y - polePadding && spy <= contentRect.Y + contentRect.Height + polePadding);

        // Scan margin beyond the sampled bounds. Sized to the Phase A cache
        // quantization in VkSkyMapTab.RenderObjectOverlay: the candidate cache is
        // keyed on the view centre quantized to FOV/8 cells, so the gathered set
        // must stay valid while the centre drifts anywhere inside a cell
        // (max step/2 * sqrt(2) ~= 0.09 * FOV). 0.15 * FOV covers that with slack;
        // the 1 deg floor keeps the old near-edge behaviour at narrow FOVs.
        var marginDeg = Math.Max(1.0, fieldOfViewDeg * 0.15);

        if (fieldOfViewDeg >= WideFovDeg)
        {
            // Whole sphere, and this branch is tested FIRST -- ahead of the pole case below --
            // because above the threshold the gathered set MUST NOT depend on the field of view.
            // That is what entitles the consumers' cache keys to drop the FOV (SkyMapTab.
            // BuildOverlayKey and its VkSkyMapTab mirror), and it is not a free-standing claim:
            // the magnitude cutoffs are already flat past 5 degrees and the dark-nebula pre-filter
            // is clamped to the threshold, so the scan bounds were the last FOV-dependent input.
            //
            // Ordered the other way round it silently was not. A pole in view took the branch
            // below, whose Dec bounds come from the corner sample and so move with the FOV -- and
            // at these fields of view a wide-angle projection folds those corners into a narrower
            // strip rather than a wider one. Measured on a real catalog at centre 18h -25 deg, the
            // gathered set differed by 959 objects between 90 and 120 degrees, ALL of them present
            // at 90 and missing at 120. Pinned by
            // SkyMapDarkNebulaScreenFilterTests.TheGatheredSetIsIdenticalAcrossTheWholeWideRange,
            // which is what caught it.
            minRA = 0.0;
            maxRA = 24.0;
            minDec = -90.0;
            maxDec = 90.0;
            raWrapped = false;
        }
        else if (poleInView)
        {
            // Every RA projects through the pole, so the corner sample's RA bounds
            // are meaningless: sweep the full 24 h. But the Dec bounds from the
            // 5x5 sample are still valid (the farthest-from-pole corners give the
            // visible declination edge), so we only scan the visible strip instead
            // of the whole sky. This cuts pole-in-view scan cost by ~5-10x at
            // moderate FOVs: a fix for pre-existing jerky pan performance.
            minRA = 0.0;
            maxRA = 24.0;
            raWrapped = false;
            minDec = Math.Max(-90.0, minDec - Math.Max(2.0, marginDeg));
            maxDec = Math.Min(90.0, maxDec + Math.Max(2.0, marginDeg));
        }
        else
        {
            // Expand to catch near-edge objects AND to keep the cached candidate set
            // valid while the quantized-centre cache key holds (see above). The RA
            // margin widens by 1/cos(dec) (clamped) so it covers the same on-sky
            // distance at high declinations.
            var maxAbsDec = Math.Min(Math.Max(Math.Abs(minDec), Math.Abs(maxDec)), 89.0);
            var cosDec = Math.Max(Math.Cos(maxAbsDec * Math.PI / 180.0), 0.05);
            minRA -= marginDeg / 15.0 / cosDec;
            maxRA += marginDeg / 15.0 / cosDec;
            minDec = Math.Max(-90.0, minDec - marginDeg);
            maxDec = Math.Min(90.0, maxDec + marginDeg);
        }

        var grid = db.DeepSkyCoordinateGrid;
        // The set of what the walk has met and the list of what it kept are the caller's to lend (OverlayGatherScratch):
        // made new, they and the walk of each cell through the collection's interface were 4 of the 5 MB that four
        // gathers of a pan allocated (traced 2026-11-25), and a pan runs several gathers a second.
        var seen = reuse?.Seen ?? new HashSet<CatalogIndex>();
        seen.Clear();

        // Pin recognition, resolved ONCE for the pinned set instead of per scanned object.
        //
        // A pinned target may be saved under any catalog variant, so "is this object pinned" has to
        // cover the object's own index, the grid key we entered on, AND the cross-index closure. It
        // used to be asked the expensive way round -- close over EVERY object and test the result
        // against the pins -- which forced the cheap magnitude/type gate below to be disabled
        // whenever a pin existed, because an object that fails those gates can still be pinned. The
        // closure is a connected component of an undirected alias table, so membership is symmetric:
        // closing over the PINS instead and testing containment answers the identical question with
        // two hash lookups, and the gate goes back to running for everyone.
        var pinnedClosure = ExpandPinnedIndices(db, pinnedCatalogIndices);

        // Arcmin -> pixels for the dark-nebula on-screen-size PRE-filter, deliberately computed
        // at the most permissive field of view this gather's cache key can be reused across --
        // NOT at the caller's actual FOV.
        //
        // Above WideFovDeg the scan already sweeps the whole sphere and both magnitude cutoffs
        // are flat, so the consumer's cache key drops the FOV and one gathered set has to serve
        // every FOV in [WideFovDeg, 180]. Admittance grows as the FOV narrows, so the union over
        // that range is exactly the set admitted AT the threshold. Clamping here is what makes
        // "the FOV is not in the key" true rather than nearly true.
        //
        // It stays a pre-filter, not the filter: this admits a superset, and
        // ProjectSkyMapCandidatesInto applies the exact test for the CURRENT view every frame.
        // Deleting the pre-filter outright would also be correct and is what a first attempt
        // reached for, but it costs far too much: only 190 of 4,827 shaped dark nebulae survive
        // at 180 degrees, so dropping it would inflate the cached set (and its label building) by
        // ~4,600 entries. Clamping to the threshold admits 1,655 instead.
        var filterPpr = SkyMapProjection.PixelsPerRadian(
            contentRect.Height, Math.Min(fieldOfViewDeg, WideFovDeg));
        var darkNebFilterArcminToPixels = (float)(filterPpr * Math.PI / (180.0 * 60.0));

        var decStep = 1.0;
        var raStep = 1.0 / 15.0;

        var labelZoom = LabelZoomFor(fieldOfViewDeg);

        // Scratch list used so the magnitude sort happens before label/priority
        // construction -- keeps output in brightest-first order without sorting
        // OverlayCandidate (which owns a big reference-typed payload).
        var scratch = reuse?.Found ?? new List<(CatalogIndex CatIdx, CelestialObject Obj, bool IsPinned)>();
        scratch.Clear();

        for (var dec = Math.Floor(minDec); dec <= maxDec; dec += decStep)
        {
            for (var ra = Math.Floor(minRA * 15.0) / 15.0; ra <= maxRA; ra += raStep)
            {
                var queryRA = ra;
                if (raWrapped && queryRA >= 24.0) queryRA -= 24.0;
                if (queryRA < 0.0) queryRA += 24.0;
                if (queryRA >= 24.0) queryRA -= 24.0;

                // EnumerateCell, not the cell's collection: walked through the interface, each cell's array costs an
                // enumerator, and a gather walks thousands of cells.
                foreach (var catIdx in grid.EnumerateCell(queryRA, dec))
                {
                    if (!seen.Add(catIdx))
                    {
                        continue;
                    }

                    if (!db.TryLookupByIndex(catIdx, out var obj))
                    {
                        continue;
                    }

                    // An association carries the star sign in its type and is no star: held to the stars' cutoff, the Coathanger
                    // and M24 were on no view wider than two degrees.
                    var isExtended = IsExtendedObjectType(obj.ObjectType);
                    var isStar = !isExtended && IsStarType(obj.ObjectType);

                    // Pin recognition has to cover obj.Index (canonical), catIdx (the spatial-grid
                    // key we happened to enter on), AND any cross-refs -- otherwise a pinned target
                    // indexed under a different catalog variant than the saved one would be missed.
                    // Computed UP FRONT so pinned planner targets bypass not only the magnitude and
                    // dark-nebula filters but also the object-TYPE gate below: otherwise a pinned
                    // target of a type the overlay doesn't normally draw (e.g. a Star Forming Region /
                    // molecular cloud, which is not an "extended" type) would be dropped here and
                    // never render, even though the user explicitly pinned it.
                    // CHEAP GATES FIRST. Everything below this point is only reachable by an object
                    // that will actually be kept, or that might be pinned. The two questions here cost
                    // a field read and a comparison; the cross-index closure below is, by this file's
                    // own account, the single most expensive question asked per candidate, and it used
                    // to be asked of EVERY object in every scanned cell with the magnitude test coming
                    // last. That is backwards precisely where it hurts most: past 90 degrees the walk
                    // sweeps the whole sphere (65,160 cells, the entire DSO catalog) while the cutoff
                    // is at its tightest -- GetExtendedMagCutoff returns 8.0, "Messier-class only" --
                    // so nearly every object paid for a cross-index lookup and was then dropped on
                    // magnitude.
                    var effectiveMagCutoffEarly = isStar ? starMagCutoff : magCutoff;
                    var magPasses = PassesMagnitudeCutoff(in obj, effectiveMagCutoffEarly);
                    var typePasses = isExtended || isStar;

                    // A pinned target bypasses both gates. Answered against the pre-expanded closure
                    // (see pinnedClosure above), so the gate runs whether or not anything is pinned --
                    // it used to be switched off entirely by the presence of a single pin.
                    var isPinnedEarly = pinnedClosure is not null
                        && (pinnedClosure.Contains(catIdx)
                            || (obj.Index != default && pinnedClosure.Contains(obj.Index)));

                    if (!(magPasses && typePasses) && !isPinnedEarly)
                    {
                        continue;
                    }

                    // ONE cross-index closure per object, for the duplicate check below. It is the
                    // single most expensive question asked per candidate, so it is asked only of
                    // objects that have already passed the gates above.
                    var hasCrossIndices = db.TryGetCrossIndices(catIdx, out var crossIndices);

                    // Only extended objects (galaxies / nebulae / clusters) and stars are drawn --
                    // unless the object is pinned, in which case the user wants to see it regardless
                    // of its type.
                    if (!isExtended && !isStar && !isPinnedEarly)
                    {
                        continue;
                    }

                    // Screen-size PRE-filter for DarkNeb, at the clamped FOV (see above): admit
                    // anything that could be legible anywhere in this cache key's FOV range, and
                    // let the projection decide per frame. Pinned planner targets bypass it, as
                    // they bypass every other filter here. Entries without shape data (e.g. Simbad
                    // NAME-only, no VizieR match) are hidden entirely -- they'd otherwise clutter
                    // wide views with placeholder circles -- and THAT half is a property of the
                    // catalog rather than of the view, so it stays in the gather.
                    if (obj.ObjectType == ObjectType.DarkNeb && !isPinnedEarly)
                    {
                        if (!db.TryGetShape(catIdx, out var dnShape) || Half.IsNaN(dnShape.MajorAxis))
                        {
                            continue;
                        }
                        var dnScreenPx = (float)((double)dnShape.MajorAxis * darkNebFilterArcminToPixels);
                        if (dnScreenPx < DarkNebulaMinOnScreenPx)
                        {
                            continue;
                        }
                    }

                    // Cross-catalog dedupe (e.g. HIP/HD/HR for the same star)
                    if (hasCrossIndices)
                    {
                        var isDuplicate = false;
                        foreach (var crossIdx in crossIndices)
                        {
                            if (crossIdx != catIdx && seen.Contains(crossIdx))
                            {
                                isDuplicate = true;
                                break;
                            }
                        }
                        if (isDuplicate)
                        {
                            continue;
                        }
                    }

                    // Pinned planner targets bypass the magnitude cutoff (and the type / dark-nebula
                    // filters above) so the user always sees their planned targets on the map. Reuse
                    // the full recognition from isPinnedEarly (obj.Index + catIdx + cross-refs) rather
                    // than an obj.Index-only check, so a target pinned under any catalog variant both
                    // survives the filters AND renders as the orange landmark.
                    var isPinned = isPinnedEarly;

                    if (!isPinned && !magPasses)
                    {
                        continue;
                    }

                    // Note: no per-candidate projection / off-screen cull here anymore.
                    // Projection is deferred to ProjectSkyMapCandidatesInto so a drag-pan
                    // just re-projects cached candidates instead of re-walking the grid.
                    scratch.Add((catIdx, obj, isPinned));
                }
            }
        }

        if (scratch.Count == 0)
        {
            return;
        }

        // Sort by magnitude (brightest first) so collision avoidance downstream
        // favours bright labels, and tie-break on catalog index so the order is
        // stable across rebuilds (label slot placement depends on this).
        scratch.Sort((a, b) =>
        {
            var aMag = Half.IsNaN(a.Obj.V_Mag) ? 99.0 : (double)a.Obj.V_Mag;
            var bMag = Half.IsNaN(b.Obj.V_Mag) ? 99.0 : (double)b.Obj.V_Mag;
            var c = aMag.CompareTo(bMag);
            return c != 0 ? c : ((ulong)a.CatIdx).CompareTo((ulong)b.CatIdx);
        });

        foreach (var (catIdx, obj, isPinned) in scratch)
        {
            AppendCandidate(db, catIdx, obj, isPinned, labelZoom, output, reuse);
        }
    }

    /// <summary>
    /// Zoom-equivalent knob for label verbosity. At narrow FOV (zoomed in) we show more
    /// cross-index detail; the viewer's <see cref="BuildOverlayLabel"/> uses an image-zoom scalar
    /// with the same 0.5/1.0 breakpoints, so map FOV to an equivalent zoom value.
    /// </summary>
    private static float LabelZoomFor(double fieldOfViewDeg)
        => (float)Math.Clamp(10.0 / Math.Max(fieldOfViewDeg, 0.5), 0.25, 2.0);

    // Which of BuildOverlayLabel's three forms a label zoom asks for: the name alone, the name and the designation, or all
    // of it. Two zooms of one tier make the same label, so the tier, not the zoom, is what a kept candidate is keyed on.
    private static int LabelTier(float zoom) => zoom <= 0.5f ? 0 : zoom < 1.0f ? 1 : 2;

    // What a pin adds to a label's priority (see AppendCandidate).
    private const float PinnedLabelPriorityBoost = 100f;

    // The size an object without one is taken to have when a map asks whether to write its number (OverlayItem.NumberedArcmin): that
    // of a small nebula, so a field of some twelve degrees and under has them.
    private const float UnknownSizeArcmin = 5f;

    /// <summary>
    /// The pinned set closed over cross-catalog aliases, so a per-object pin test is two hash
    /// lookups rather than a per-object closure. Returns null when nothing is pinned, which is the
    /// signal the walk uses to skip the test altogether.
    /// </summary>
    private static IReadOnlySet<CatalogIndex>? ExpandPinnedIndices(
        ICelestialObjectDB db, IReadOnlySet<CatalogIndex>? pinnedCatalogIndices)
    {
        if (pinnedCatalogIndices is null || pinnedCatalogIndices.Count == 0)
        {
            return null;
        }

        var expanded = new HashSet<CatalogIndex>(pinnedCatalogIndices);
        foreach (var pin in pinnedCatalogIndices)
        {
            if (db.TryGetCrossIndices(pin, out var aliases))
            {
                foreach (var alias in aliases)
                {
                    expanded.Add(alias);
                }
            }

            // The saved index may be an alias whose canonical record carries a different index
            // again; TryLookupByIndex resolves it, and that resolved index is what the grid walk
            // would have entered on.
            if (db.TryLookupByIndex(pin, out var obj) && obj.Index != default)
            {
                expanded.Add(obj.Index);
            }
        }

        return expanded;
    }

    /// <summary>
    /// <paramref name="pinnedCatalogIndices"/> looked up directly, with no grid walk: the whole
    /// gather when both catalog layers are off (see the <c>pinnedOnly</c> parameter of
    /// <see cref="GatherSkyMapOverlayCandidates"/>). Candidate construction is the shared
    /// <see cref="AppendCandidate"/>, so a landmark looks the same whichever path produced it.
    /// </summary>
    private static void GatherPinnedOnly(
        ICelestialObjectDB db, IReadOnlySet<CatalogIndex>? pinnedCatalogIndices,
        float labelZoom, List<OverlayCandidate> output)
    {
        if (pinnedCatalogIndices is null || pinnedCatalogIndices.Count == 0)
        {
            return;
        }

        var resolved = new List<(CatalogIndex CatIdx, CelestialObject Obj)>(pinnedCatalogIndices.Count);
        var seen = new HashSet<CatalogIndex>();
        foreach (var pin in pinnedCatalogIndices)
        {
            if (!db.TryLookupByIndex(pin, out var obj))
            {
                continue;
            }

            // Two pins that are aliases of one object must not produce two markers. Key on the
            // resolved index for the same reason the walk dedupes on the canonical entry.
            var catIdx = obj.Index != default ? obj.Index : pin;
            if (seen.Add(catIdx))
            {
                resolved.Add((catIdx, obj));
            }
        }

        // Same order rule as the walk (brightest first, catalog index as the stable tie-break), so
        // label slot placement does not depend on which path gathered.
        resolved.Sort(static (a, b) =>
        {
            var aMag = Half.IsNaN(a.Obj.V_Mag) ? 99.0 : (double)a.Obj.V_Mag;
            var bMag = Half.IsNaN(b.Obj.V_Mag) ? 99.0 : (double)b.Obj.V_Mag;
            var c = aMag.CompareTo(bMag);
            return c != 0 ? c : ((ulong)a.CatIdx).CompareTo((ulong)b.CatIdx);
        });

        foreach (var (catIdx, obj) in resolved)
        {
            AppendCandidate(db, catIdx, obj, isPinned: true, labelZoom, output);
        }
    }

    /// <summary>
    /// Builds one <see cref="OverlayCandidate"/> (marker geometry, colour, label lines, priority)
    /// and appends it. Shared by the grid walk and the pinned-only lookup.
    /// </summary>
    private static void AppendCandidate(
        ICelestialObjectDB db, CatalogIndex catIdx, CelestialObject obj, bool isPinned,
        float labelZoom, List<OverlayCandidate> output, OverlayGatherScratch? reuse = null)
    {
        // The candidate an earlier gather made for this object at this tier, with this gather's pin (OverlayGatherScratch.Made).
        var tier = LabelTier(labelZoom);
        if (reuse is not null)
        {
            if (!ReferenceEquals(reuse.MadeFrom, db) || reuse.Made.Count >= OverlayGatherScratch.MadeLimit)
            {
                reuse.Made.Clear();
                reuse.MadeFrom = db;
            }

            if (reuse.Made.TryGetValue((catIdx, tier), out var made))
            {
                output.Add(isPinned ? made with { IsPinned = true, LabelPriority = made.LabelPriority + PinnedLabelPriorityBoost } : made);
                return;
            }
        }

        OverlayCandidateMarker marker;
        var shapeKnown = db.TryGetShape(catIdx, out var shape);
        var hasShape = shapeKnown
            && !Half.IsNaN(shape.MajorAxis) && !Half.IsNaN(shape.MinorAxis);

        // Carried so the projection can re-apply the on-screen-size test at the actual FOV.
        // Read from the shape rather than off the marker: a dark nebula with a major axis but
        // no minor axis draws as a Circle, which has no angular size at all, and that is
        // precisely the entry a marker-derived size would silently stop filtering.
        var sizeFilterArcmin = obj.ObjectType == ObjectType.DarkNeb
            && shapeKnown && !Half.IsNaN(shape.MajorAxis)
                ? (float)shape.MajorAxis
                : float.NaN;

        switch (ChooseMarkerKind(obj.ObjectType, hasShape))
        {
            case OverlayMarkerKind.Ellipse:
                marker = new OverlayCandidateMarker.Ellipse(
                    (float)((double)shape.MajorAxis / 2.0),
                    (float)((double)shape.MinorAxis / 2.0),
                    shape.PositionAngle);
                break;
            case OverlayMarkerKind.Cross:
                marker = new OverlayCandidateMarker.Cross(6f);
                break;
            default:
                marker = new OverlayCandidateMarker.Circle(8f);
                break;
        }

        var lines = BuildOverlayLabel(obj, catIdx, db, labelZoom);

        // Pinned items get a large priority boost so their labels are never
        // dropped by collision avoidance. The +100 puts them well above any
        // natural ComputeLabelPriority score (~20 max for a bright named DSO).
        var priority = ComputeLabelPriority(obj, catIdx, db);

        var (ux, uy, uz) = SkyMapState.RaDecToUnitVec(obj.RA, obj.Dec);
        var candidate = new OverlayCandidate
        {
            CatalogIndex = catIdx,
            ObjectType = obj.ObjectType,
            RA = obj.RA,
            Dec = obj.Dec,
            UnitVec = new Vector3((float)ux, (float)uy, (float)uz),
            Marker = marker,
            LabelLines = lines,
            IsPinned = false,
            LabelPriority = priority,
            LabelSlotHint = (int)((ulong)catIdx & 3),
            ScreenSizeFilterArcmin = sizeFilterArcmin,
            HasPicture = HasVerifiedPicture(db, catIdx),
            NumberedArcmin = obj.HasProperName || !IsExtendedObjectType(obj.ObjectType) || SkyMapInfoPanelData.MessierNumber(catIdx, db) is not null ? null
                : shapeKnown && !Half.IsNaN(shape.MajorAxis) ? (float)shape.MajorAxis
                : UnknownSizeArcmin,
        };
        reuse?.Made.TryAdd((catIdx, tier), candidate);
        output.Add(isPinned ? candidate with { IsPinned = true, LabelPriority = priority + PinnedLabelPriorityBoost } : candidate);
    }

    /// <summary>
    /// Phase B: project cached <see cref="OverlayCandidate"/>s into <see cref="OverlayItem"/>s
    /// using the current view matrix + dpi. Cheap (no grid walk, no allocation of label lines
    /// or priority scores) -- intended to run every frame even during active drag-pan.
    /// </summary>
    /// <param name="reuse">The items an earlier projection of THESE candidates made, by candidate index, or null. An
    /// item found there is moved (<see cref="OverlayItem.MoveTo"/>) and one made here is put there, so a pan makes
    /// no item after its first frame. The caller empties it when the candidate list changes.</param>
    public static void ProjectSkyMapCandidatesInto(
        IReadOnlyList<OverlayCandidate> candidates,
        SkyMapState state,
        RectF32 contentRect,
        float dpiScale,
        List<OverlayItem> output,
        OverlayItem?[]? reuse = null)
    {
        output.Clear();

        if (candidates.Count == 0 || contentRect.Width <= 0 || contentRect.Height <= 0)
        {
            return;
        }

        var viewMatrix = state.CurrentViewMatrix;
        var ppr = SkyMapProjection.PixelsPerRadian(contentRect.Height, state.FieldOfViewDeg);
        var cxView = contentRect.X + contentRect.Width * 0.5f;
        var cyView = contentRect.Y + contentRect.Height * 0.5f;
        var arcminToPixels = (float)(ppr * Math.PI / (180.0 * 60.0));

        // Most candidates are off screen: the gather covers the cells around the view so that a pan inside them needs
        // no second gather, about four candidates for each one on show. Each was taken through the whole projection
        // (two sines and cosines, the matrix, the cull) to be dropped at its end, which was most of what a frame of a
        // pan cost with the Objects layer on (2.2 ms of 4.4 for 2,242 candidates, 2026-11-25). The candidate's unit
        // vector is in hand, so how far it is from the view's centre is one dot product with the view's forward row,
        // and a candidate further than the corner of the view plus its margin is dropped on that alone. The stereographic
        // radius r of a point at angle t from the centre is 2 ppr tan(t/2), and tan^2(t/2) = (1 - cos t)/(1 + cos t), so
        // "r is within R" is "cos t is at least (1 - q)/(1 + q)" with q = (R / 2 ppr)^2: no trigonometry for a candidate.
        // The test is of the circle AROUND the rectangle the exact cull below keeps, a little wider for the vector's
        // single precision, so it drops nothing that cull would have kept. That rectangle is the view grown by the
        // margin on every side, so the circle reaches ITS corner: the view's own half diagonal plus the margin falls
        // short of it, and dropped the objects in the corners of the margin (SkyMapOverlayProjectionCullTests).
        var forwardX = -viewMatrix.M31;
        var forwardY = -viewMatrix.M32;
        var forwardZ = -viewMatrix.M33;
        var halfWidth = 0.5 * contentRect.Width;
        var halfHeight = 0.5 * contentRect.Height;
        var twoPpr = 2.0 * ppr;
        const float conePrecision = 1e-4f;
        static float LeastCosine(double halfWidth, double halfHeight, double margin, double twoPpr)
        {
            var w = halfWidth + margin;
            var h = halfHeight + margin;
            var q = (w * w + h * h) / (twoPpr * twoPpr);
            return (float)((1.0 - q) / (1.0 + q));
        }
        var leastCosine = LeastCosine(halfWidth, halfHeight, 100.0, twoPpr) - conePrecision;

        // The candidates in place where the list is one (a candidate is a hundred bytes: read by reference, not copied
        // out through the interface for each).
        var inPlace = candidates switch
        {
            List<OverlayCandidate> list => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list),
            OverlayCandidate[] array => array,
            _ => default(ReadOnlySpan<OverlayCandidate>),
        };
        var readInPlace = inPlace.Length == candidates.Count;
        OverlayCandidate copied = default;

        for (var candIndex = 0; candIndex < candidates.Count; candIndex++)
        {
            if (!readInPlace)
            {
                copied = candidates[candIndex];
            }
            ref readonly var cand = ref readInPlace ? ref inPlace[candIndex] : ref copied;

            var cosine = forwardX * cand.UnitVec.X + forwardY * cand.UnitVec.Y + forwardZ * cand.UnitVec.Z;
            if (cosine < leastCosine)
            {
                // A large shape reaches the view from further out: asked again with its own margin.
                if (cand.Marker is not OverlayCandidateMarker.Ellipse far
                    || far.SemiMajArcmin * arcminToPixels + 50f <= 100f
                    || cosine < LeastCosine(halfWidth, halfHeight, far.SemiMajArcmin * arcminToPixels + 50.0, twoPpr) - conePrecision)
                {
                    continue;
                }
            }

            // The exact half of the dark-nebula on-screen-size rule. The gather admits a superset
            // (see OverlayCandidate.ScreenSizeFilterArcmin), so the decision for THIS field of
            // view is made here, per frame, where the real ppr is known. Pinned targets bypass it,
            // matching every other filter in the gather. NaN means the object has no size test.
            if (!float.IsNaN(cand.ScreenSizeFilterArcmin) && !cand.IsPinned
                && cand.ScreenSizeFilterArcmin * arcminToPixels < DarkNebulaMinOnScreenPx)
            {
                continue;
            }

            // SkyMapProjection.ProjectWithMatrix, from the unit vector the candidate carries rather than from its RA and
            // Dec: the gather made that vector from them with the same call (SkyMapState.RaDecToUnitVec), so the place is
            // the same to the bit, without two sines and cosines a candidate on every frame of a pan.
            var ux = cand.UnitVec.X;
            var uy = cand.UnitVec.Y;
            var uz = cand.UnitVec.Z;
            var camX = viewMatrix.M11 * ux + viewMatrix.M12 * uy + viewMatrix.M13 * uz;
            var camY = viewMatrix.M21 * ux + viewMatrix.M22 * uy + viewMatrix.M23 * uz;
            var cosD = -(viewMatrix.M31 * ux + viewMatrix.M32 * uy + viewMatrix.M33 * uz);
            if (cosD <= -0.99f)
            {
                continue;
            }

            var k = 2.0 / (1.0 + cosD);
            var screenX = cxView + (float)(camX * k * ppr);
            var screenY = cyView - (float)(camY * k * ppr);

            // Off-screen cull with generous margin -- for large shapes the centre
            // may be far outside the viewport while the body still overlaps, so
            // extend the margin by the on-screen semi-major axis.
            var margin = 100f;
            if (cand.Marker is OverlayCandidateMarker.Ellipse ellipseCand)
            {
                var shapeScreenPx = ellipseCand.SemiMajArcmin * arcminToPixels + 50f;
                if (shapeScreenPx > margin) margin = shapeScreenPx;
            }
            if (screenX < contentRect.X - margin || screenX > contentRect.X + contentRect.Width + margin ||
                screenY < contentRect.Y - margin || screenY > contentRect.Y + contentRect.Height + margin)
            {
                continue;
            }

            OverlayMarker marker;
            switch (cand.Marker)
            {
                case OverlayCandidateMarker.Ellipse e:
                {
                    // Size is kept in pixels on the OverlayItem for any consumer that still
                    // uses the CPU draw path. The sky-map GPU pipeline reads arcmin + PA
                    // directly off the candidate, so AngleRad stays 0 and the per-candidate
                    // CPU screen-PA computation is skipped.
                    var semiMajPx = e.SemiMajArcmin * arcminToPixels;
                    var semiMinPx = e.SemiMinArcmin * arcminToPixels;
                    marker = OverlayMarker.Ellipse(MathF.Max(semiMajPx, 1f), MathF.Max(semiMinPx, 0.5f), 0f);
                    break;
                }
                case OverlayCandidateMarker.Cross c:
                    marker = OverlayMarker.Cross(c.ArmPxAtDpi1 * dpiScale);
                    break;
                case OverlayCandidateMarker.Circle c:
                    marker = OverlayMarker.Circle(c.RadiusPx(cand.IsPinned, dpiScale, arcminToPixels));
                    break;
                default:
                    continue;
            }

            // The item made for this candidate by an earlier frame is the same object at another place: moved, not
            // made again (OverlayItem.MoveTo).
            if (reuse is not null && candIndex < reuse.Length && reuse[candIndex] is { } kept)
            {
                kept.MoveTo(screenX, screenY, marker);
                output.Add(kept);
                continue;
            }

            var item = new OverlayItem
            {
                Index = cand.CatalogIndex,
                ScreenX = screenX,
                ScreenY = screenY,
                RA = cand.RA,
                Dec = cand.Dec,
                ObjectType = cand.ObjectType,
                Marker = marker,
                LabelLines = cand.LabelLines,
                IsPinned = cand.IsPinned,
                LabelPriority = cand.LabelPriority,
                LabelSlotHint = cand.LabelSlotHint,
                StableSortKey = (ulong)cand.CatalogIndex,
                CandidateIndex = candIndex,
                HasPicture = cand.HasPicture,
                NumberedArcmin = cand.NumberedArcmin,
            };
            if (reuse is not null && candIndex < reuse.Length)
            {
                reuse[candIndex] = item;
            }
            output.Add(item);
        }
    }

    /// <summary>
    /// Label order: higher <see cref="OverlayItem.LabelPriority"/> first, ties broken on the raw
    /// catalog-index bits. Negative means <paramref name="a"/> labels first.
    ///
    /// <para>The tiebreak is load-bearing rather than tidy: priority is a function of the object
    /// alone, so without it two equal-priority stars fought over the same slot and one flickered
    /// away each frame.</para>
    /// </summary>
    private static int CompareLabelOrder(OverlayItem a, OverlayItem b)
    {
        var c = b.LabelPriority.CompareTo(a.LabelPriority);
        return c != 0 ? c : a.StableSortKey.CompareTo(b.StableSortKey);
    }

    /// <summary>
    /// Yields overlay items in label order while doing only the work the caller actually consumes.
    ///
    /// <para><b>Why not just sort.</b> Both placement routines stop once <c>maxLabels</c> labels are
    /// down -- 80 by default -- but they used to copy the whole item list and sort it completely to
    /// find those 80. At a full-sky zoom that is ~7,800 items copied and sorted every frame to pick
    /// 80 of them, measured at 1.84 ms per frame on desktop .NET and paid again on every repaint
    /// (the browser has no render loop, so a gesture repaints per event). Heapify is O(n) and each
    /// pop is O(log n), so the same 80 cost O(n + 80 log n).</para>
    ///
    /// <para>It is LAZY rather than a bounded top-80 select, because the collision variant may walk
    /// well past 80 items: a label that cannot find a free slot is dropped and the next one gets a
    /// chance. Truncating the input would silently change which labels appear. Popping preserves
    /// the previous order exactly, element for element.</para>
    ///
    /// <para>Backed by <see cref="ArrayPool{T}"/>, so the steady state allocates nothing at all;
    /// the old form allocated a fresh <see cref="List{T}"/> of every item per frame. Callers must
    /// <see cref="Dispose"/> it -- via <c>try/finally</c>, since the draw callbacks can throw.</para>
    /// </summary>
    private struct LabelOrder
    {
        private OverlayItem[]? _heap;
        private int _count;

        private OverlayItem? _first;

        public static LabelOrder Build(IReadOnlyList<OverlayItem> items, CatalogIndex? first, float minNumberedArcmin)
        {
            var heap = ArrayPool<OverlayItem>.Shared.Rent(Math.Max(items.Count, 1));
            OverlayItem? ahead = null;
            var n = 0;
            for (var i = 0; i < items.Count; i++)
            {
                if (ahead is null && items[i].Index == first)
                {
                    ahead = items[i];
                }
                else if (items[i].IsPinned || !(items[i].NumberedArcmin < minNumberedArcmin))
                {
                    heap[n++] = items[i];
                }
            }
            // Floyd's construction: sift down every internal node, bottom up. O(n), not O(n log n).
            for (var i = (n >> 1) - 1; i >= 0; i--)
            {
                SiftDown(heap, n, i);
            }
            return new LabelOrder { _heap = heap, _count = n, _first = ahead };
        }

        public bool TryPop([MaybeNullWhen(false)] out OverlayItem item)
        {
            if (_first is { } ahead)
            {
                _first = null;
                item = ahead;
                return true;
            }

            var heap = _heap;
            if (heap is null || _count == 0)
            {
                item = null;
                return false;
            }

            item = heap[0];
            _count--;
            if (_count > 0)
            {
                heap[0] = heap[_count];
                SiftDown(heap, _count, 0);
            }
            return true;
        }

        public void Dispose()
        {
            if (_heap is { } heap)
            {
                _heap = null;
                // Cleared on return: OverlayItem is a class holding label strings, so a pooled
                // array would otherwise keep a frame's worth of them reachable indefinitely.
                ArrayPool<OverlayItem>.Shared.Return(heap, clearArray: true);
            }
        }

        private static void SiftDown(OverlayItem[] heap, int count, int index)
        {
            while (true)
            {
                var left = 2 * index + 1;
                if (left >= count)
                {
                    return;
                }

                var best = left;
                var right = left + 1;
                if (right < count && CompareLabelOrder(heap[right], heap[left]) < 0)
                {
                    best = right;
                }
                if (CompareLabelOrder(heap[best], heap[index]) >= 0)
                {
                    return;
                }

                (heap[index], heap[best]) = (heap[best], heap[index]);
                index = best;
            }
        }
    }

    /// <summary>
    /// Places labels for the given overlay items using a 4-position collision-avoidance
    /// scheme shared between the FITS viewer and the sky map. The caller supplies the
    /// marker-and-label draw delegate; this helper owns the geometry and placed-label set.
    /// </summary>
    /// <param name="items">Overlay items (already sorted brightest-first).</param>
    /// <param name="labelSize">Font size in pixels for label lines.</param>
    /// <param name="labelPad">Padding in pixels between the marker and label box.</param>
    /// <param name="measureText">Callback: measure (text, fontSize) → pixel width.</param>
    /// <param name="drawLabelLines">Callback: draw a label block in the box the pass settled on --
    /// its top-left at (<see cref="PlacedLabel.X"/>, <see cref="PlacedLabel.Y"/>), line-height
    /// <paramref name="labelSize"/> * 1.2 -- for the item it names.</param>
    /// <param name="maxLabels">Label cap to prevent clutter. Defaults to <see cref="MaxOverlayLabels"/>.</param>
    /// <param name="reservedRegions">Screen-space boxes (x, y, w, h) that are already
    /// occupied by something the engine doesn't own, e.g. the live mount-reticle label,
    /// drawn later in a separate pass. Catalog labels treat them as pre-placed and stack
    /// around them, so the mount label is never overlapped by an object name.</param>
    /// <param name="pictureMarkWidth">What an item with <see cref="OverlayItem.HasPicture"/> reserves after
    /// its FIRST line for the caller's picture mark (gap included), so the mark is part of the box the
    /// pass collides. Zero, the default, reserves nothing and leaves every box as it was.</param>
    /// <param name="placeFirst">The object whose label is placed before every other, whatever their priorities: the host's
    /// selection, which the host leaves the map to name.</param>
    /// <param name="minNumberedArcmin">An object whose label is a number (<see cref="OverlayItem.NumberedArcmin"/>) is left without it
    /// under this size; 0, the default, leaves none out.</param>
    public static void PlaceLabels(
        IReadOnlyList<OverlayItem> items,
        float labelSize,
        float labelPad,
        Func<string, float, float> measureText,
        Action<PlacedLabel> drawLabelLines,
        int maxLabels = MaxOverlayLabels,
        IReadOnlyList<(float X, float Y, float W, float H)>? reservedRegions = null,
        float pictureMarkWidth = 0f,
        CatalogIndex? placeFirst = null,
        float minNumberedArcmin = 0f,
        RectF32 pane = default)
    {
        // Iterate in priority order (high -> low) so bright / named / large
        // objects claim their preferred slot first; lower-priority labels drop
        // silently when they collide. This produces stable placement under
        // panning -- priority is a function of the object alone, not of
        // neighbours, so the relative order never flips frame-to-frame.
        // The order (and its StableSortKey tiebreak) lives in LabelOrder, which yields it
        // lazily: this loop usually consumes ~80 of several thousand items, so the copy +
        // full sort this replaced was doing work for items it would never look at.
        // Seed the occupied set with any externally-owned boxes (the mount reticle label)
        // so the first catalog label that would land there is forced to another slot.
        var placedLabels = new List<(float X, float Y, float W, float H)>();
        if (reservedRegions is { Count: > 0 })
        {
            placedLabels.AddRange(reservedRegions);
        }
        var labelCount = 0;
        var named = new List<OverlayItem>();

        var order = LabelOrder.Build(items, placeFirst, minNumberedArcmin);
        try
        {
            while (order.TryPop(out var item))
            {
                if ((labelCount >= maxLabels && !item.IsPinned) || item.LabelLines.Count == 0 || !IsIn(pane, item))
                {
                    continue;
                }

                var (maxLineW, firstLineW) = MeasureLabel(item, labelSize, measureText, pictureMarkWidth);
                if (IsNamedBeside(named, item, maxLineW))
                {
                    continue;
                }
                var lineH = labelSize * 1.2f;
                var totalH = lineH * item.LabelLines.Count;

                // Start from the item's stable preferred slot so the same object keeps
                // the same label side across frames: otherwise panning causes labels to
                // fight for position 0 and reshuffle every frame.
                for (var p = 0; p < 4; p++)
                {
                    var (lx, ly) = LabelCorner(item, item.LabelSlotHint + p, maxLineW, totalH, labelPad);
                    if (IsSeenWhole(pane, lx, ly, maxLineW, totalH) && IsFree(placedLabels, lx, ly, maxLineW, totalH))
                    {
                        drawLabelLines(new PlacedLabel(item, lx, ly, maxLineW, totalH) { FirstLineWidth = firstLineW });
                        placedLabels.Add((lx, ly, maxLineW, totalH));
                        named.Add(item);
                        labelCount += item.IsPinned ? 0 : 1;
                        break;
                    }
                }

                // If all 4 rotations collided, the label is dropped (no force fallback).
                // Because the pop order is priority-ordered, the dropped labels are always
                // the least important ones in a dense region: stable and principled. It is
                // also why the order has to stay LAZY rather than a bounded top-N select --
                // a drop here lets the next item through, so this loop can walk well past
                // maxLabels before it is done.
            }
        }
        finally
        {
            order.Dispose();
        }
    }

    /// <summary>
    /// The labels of a crowded map: each item's label goes to the side its <see cref="OverlayItem.LabelSlotHint"/> says (a pure
    /// function of the catalog index) and to no other, and gives way where a more important label already stands. So a label is drawn
    /// or not, but never jumps to another side while the map is panned, and no label is drawn over another. The one exception is the
    /// pane's edge: a name that would be cut off there goes to the side where it is seen whole.
    /// </summary>
    /// <remarks>
    /// <para>Until 2026-12-28 there was no test between labels at all ("Stellarium-style"), for its O(N^2) cost over the hundreds of
    /// candidates of a wide field. That cost is not there to save: a label is tested against the labels DRAWN, at most
    /// <paramref name="maxLabels"/> of them, and what a label costs is measuring its text. The browser placed every label this way at
    /// every zoom, and around Lynds 1551 six of them stood on one spot, none of them readable.</para>
    /// <para>A label that gives way takes no place of the cap, so the next one gets it. Only so many are looked at
    /// (<see cref="LabelTriesPerPlace"/>), which bounds a field where nearly all of them stand on one spot.</para>
    /// </remarks>
    public static void PlaceLabelsBestEffort(
        IReadOnlyList<OverlayItem> items,
        float labelSize,
        float labelPad,
        Func<string, float, float> measureText,
        Action<PlacedLabel> drawLabelLines,
        int maxLabels = MaxOverlayLabels,
        IReadOnlyList<(float X, float Y, float W, float H)>? reservedRegions = null,
        float pictureMarkWidth = 0f,
        CatalogIndex? placeFirst = null,
        float minNumberedArcmin = 0f,
        RectF32 pane = default)
    {
        // A reserved box belongs to something more important than a catalog name (the mount reticle's label, the host's
        // photograph), so it is there before the first label.
        var placedLabels = new List<(float X, float Y, float W, float H)>();
        if (reservedRegions is { Count: > 0 })
        {
            placedLabels.AddRange(reservedRegions);
        }
        var maxTries = LabelTriesPerPlace * (long)Math.Max(maxLabels, MaxOverlayLabels);
        var labelCount = 0;
        var tries = 0;
        var named = new List<OverlayItem>();
        var order = LabelOrder.Build(items, placeFirst, minNumberedArcmin);
        try
        {
            while (order.TryPop(out var item))
            {
                // What a person pinned is named whatever the zoom, and takes no other's place. The pins come first, so the end is
                // reached at the first object that is none.
                if ((!item.IsPinned && (labelCount >= maxLabels || tries >= maxTries)) || item.LabelLines.Count == 0)
                {
                    break;
                }
                if (!IsIn(pane, item))
                {
                    continue;
                }

                var (maxLineW, firstLineW) = MeasureLabel(item, labelSize, measureText, pictureMarkWidth);
                var totalH = labelSize * 1.2f * item.LabelLines.Count;
                if (!TrySideSeenWhole(pane, item, maxLineW, totalH, labelPad, out var lx, out var ly))
                {
                    continue;
                }
                tries += item.IsPinned ? 0 : 1;
                if (!IsFree(placedLabels, lx, ly, maxLineW, totalH) || IsNamedBeside(named, item, maxLineW))
                {
                    continue;
                }

                drawLabelLines(new PlacedLabel(item, lx, ly, maxLineW, totalH) { FirstLineWidth = firstLineW });
                placedLabels.Add((lx, ly, maxLineW, totalH));
                named.Add(item);
                labelCount += item.IsPinned ? 0 : 1;
            }
        }
        finally
        {
            order.Dispose();
        }
    }

    /// <summary>
    /// Whether the same name stands already at another object close by: two parts of the Eastern Veil, a nebula and the cluster in it.
    /// It is written once where it is all the label says; closer in, a second line has the number that tells them apart.
    /// </summary>
    private static bool IsNamedBeside(List<OverlayItem> named, OverlayItem item, float width)
    {
        if (item.LabelLines.Count == 1)
        {
            foreach (var other in named)
            {
                if (MathF.Abs(other.ScreenX - item.ScreenX) < SameNameReach * width && MathF.Abs(other.ScreenY - item.ScreenY) < SameNameReach * width
                    && other.LabelLines.Count == 1 && other.LabelLines[0] == item.LabelLines[0])
                {
                    return true;
                }
            }
        }
        return false;
    }

    // How far, in widths of the name, one name serves two objects.
    private const float SameNameReach = 1.5f;

    /// <summary>Whether an object's centre is in the pane: a name beside one that is not would name nothing one sees. Without a pane (the
    /// viewer's overlay) every one is.</summary>
    private static bool IsIn(RectF32 pane, OverlayItem item)
        => pane.Width <= 0f || pane.Contains(item.ScreenX, item.ScreenY);

    /// <summary>Whether all of a label would be seen in the pane.</summary>
    private static bool IsSeenWhole(RectF32 pane, float x, float y, float w, float h)
        => pane.Width <= 0f || (x >= pane.X && y >= pane.Y && x + w <= pane.X + pane.Width && y + h <= pane.Y + pane.Height);

    /// <summary>The object's own side, or where the pane ends there the opposite one, or right or left of it. Where a label stands follows
    /// from the object and the pane alone, never from its neighbours.</summary>
    private static bool TrySideSeenWhole(RectF32 pane, OverlayItem item, float w, float h, float labelPad, out float x, out float y)
    {
        (x, y) = LabelCorner(item, item.LabelSlotHint, w, h, labelPad);
        for (var other = 0; other < 3 && !IsSeenWhole(pane, x, y, w, h); other++)
        {
            (x, y) = LabelCorner(item, other == 0 ? item.LabelSlotHint ^ 1 : other - 1, w, h, labelPad);
        }
        return IsSeenWhole(pane, x, y, w, h);
    }

    /// <summary>How many labels <see cref="PlaceLabelsBestEffort"/> looks at for each it may draw, and never for fewer than
    /// <see cref="MaxOverlayLabels"/>: with a place for ten, forty that stand on each other would leave the map bare.</summary>
    private const int LabelTriesPerPlace = 4;

    /// <summary>At or under so many objects in view, a map's labels start to look for a free side (<see cref="PlaceMapLabels"/>).</summary>
    internal const int FreeSideEnter = 60;

    /// <summary>Over so many objects in view they stop. Apart from <see cref="FreeSideEnter"/>, so a pinch that hovers about one
    /// count does not flip every label between the two ways.</summary>
    internal const int FreeSideExit = 100;

    /// <summary>
    /// The sky map's labels, placed the one way every host places them: with few objects in view a label looks for a free side of its
    /// object (<see cref="PlaceLabels"/>), in a crowded view it keeps its own side or gives way (<see cref="PlaceLabelsBestEffort"/>).
    /// </summary>
    /// <remarks>
    /// One rule in one place because it was in one HOST: the desktop chose between the two and the browser only ever had the second, so
    /// the same view was readable in one and not in the other (reported 2026-12-28).
    /// </remarks>
    /// <param name="freeSides">Which of the two the host's last placement was; the host keeps it from frame to frame.</param>
    /// <param name="limits">How many names this view has room for (<see cref="MapLabelLimits.For"/>).</param>
    /// <inheritdoc cref="PlaceLabels"/>
    public static void PlaceMapLabels(
        ref bool freeSides,
        in MapLabelLimits limits,
        IReadOnlyList<OverlayItem> items,
        float labelSize,
        float labelPad,
        Func<string, float, float> measureText,
        Action<PlacedLabel> drawLabelLines,
        IReadOnlyList<(float X, float Y, float W, float H)>? reservedRegions = null,
        float pictureMarkWidth = 0f,
        CatalogIndex? placeFirst = null)
    {
        freeSides = items.Count <= (freeSides ? FreeSideExit : FreeSideEnter);
        if (freeSides)
        {
            PlaceLabels(items, labelSize, labelPad, measureText, drawLabelLines, limits.MaxLabels,
                reservedRegions: reservedRegions, pictureMarkWidth: pictureMarkWidth, placeFirst: placeFirst, minNumberedArcmin: limits.MinNumberedArcmin,
                pane: limits.Pane);
        }
        else
        {
            PlaceLabelsBestEffort(items, labelSize, labelPad, measureText, drawLabelLines, limits.MaxLabels,
                reservedRegions: reservedRegions, pictureMarkWidth: pictureMarkWidth, placeFirst: placeFirst, minNumberedArcmin: limits.MinNumberedArcmin,
                pane: limits.Pane);
        }
    }

    /// <summary>
    /// Where a label block of this size stands on one side of its object: 0 right, 1 left, 2 above, 3 below (any number, taken by its
    /// last two bits). It starts clear of a circle or a cross, whose size follows the screen's density while the pad does not: at 175 %
    /// a circle reaches 14 px and a label that began 10 px from the centre began inside it. An ellipse may fill the screen, so its name
    /// stays by the centre.
    /// </summary>
    private static (float X, float Y) LabelCorner(OverlayItem item, int side, float width, float height, float labelPad)
    {
        var marker = item.Marker;
        var gap = MathF.Max(labelPad + 6f, marker.Kind switch
        {
            OverlayMarkerKind.Circle => marker.RadiusPx + labelPad,
            OverlayMarkerKind.Cross => marker.ArmPx + labelPad,
            _ => 0f,
        });
        return (side & 3) switch
        {
            1 => (item.ScreenX - width - gap, item.ScreenY - height / 2f),
            2 => (item.ScreenX - width / 2f, item.ScreenY - height - gap),
            3 => (item.ScreenX - width / 2f, item.ScreenY + gap),
            _ => (item.ScreenX + gap, item.ScreenY - height / 2f),
        };
    }

    private static bool IsFree(List<(float X, float Y, float W, float H)> taken, float x, float y, float w, float h)
    {
        foreach (var (px, py, pw, ph) in taken)
        {
            if (x < px + pw && x + w > px && y < py + ph && y + h > py)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// A label block's width, the widest line with the picture mark counted on the FIRST line, and that
    /// line's own text width, which is where the mark starts. One measure for both placement routines, so
    /// they cannot disagree about a box.
    /// </summary>
    private static (float MaxLineWidth, float FirstLineWidth) MeasureLabel(
        OverlayItem item, float labelSize, Func<string, float, float> measureText, float pictureMarkWidth)
    {
        var maxLineW = 0f;
        var firstLineW = 0f;
        for (var i = 0; i < item.LabelLines.Count; i++)
        {
            var w = measureText(item.LabelLines[i], labelSize);
            if (i == 0)
            {
                firstLineW = w;
                if (item.HasPicture)
                {
                    w += pictureMarkWidth;
                }
            }
            if (w > maxLineW)
            {
                maxLineW = w;
            }
        }
        return (maxLineW, firstLineW);
    }
}
