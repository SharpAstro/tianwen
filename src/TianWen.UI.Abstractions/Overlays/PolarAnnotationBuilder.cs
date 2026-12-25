using System.Collections.Immutable;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Sequencing.PolarAlignment;

namespace TianWen.UI.Abstractions.Overlays
{
    /// <summary>
    /// Builds a generic <see cref="WcsAnnotation"/> from a routine-specific
    /// <see cref="PolarOverlay"/>. Pure data transformation: routine-specific
    /// pole/axis sky positions in -> generic markers + rings out, ready to
    /// hand to <see cref="WcsAnnotationLayer"/> with no polar-specific
    /// shader code in the renderer.
    ///
    /// Composition for the polar-alignment side panel:
    /// <list type="bullet">
    /// <item>True-pole cross (white by day) labelled "NCP/SCP (True)".</item>
    /// <item>Refracted-pole cross (green by day) labelled "NCP/SCP (Refracted)"; the
    /// refraction-corrected target the rotation axis should hit.</item>
    /// <item>Current rotation-axis crosshair (red, plain Cross glyph at 32px) --
    /// "center of rotation": where the camera sweeps around as the RA encoder
    /// turns. The user nudges polar knobs to walk this onto the refracted pole.</item>
    /// <item>5'/15'/30' rings (faint green by day) around the refracted pole.</item>
    /// </list>
    /// </summary>
    public static class PolarAnnotationBuilder
    {
        // The colours are the table's (SkyMapColors), a day's and a night's. The live view builds the annotation anew in every frame, so a change of theme is in the next one.
        private static SkyMapColors Colors => SkyMapColors.Current;

        /// <summary>
        /// Minimal "preview" annotation shown during polar-align mode before the
        /// first probe frame solves. Just the J2000 celestial pole as a crosshair
        /// labelled NCP/SCP plus one 30' reference ring -- enough to anchor the
        /// user's eye on the actual pole while the rotation phase runs and the
        /// WCS grid sweeps past. Hemisphere is read off the WCS center Dec sign;
        /// when the camera is genuinely far from any pole the crosshair will be
        /// off-frame, which is fine -- the annotation simply doesn't render.
        /// </summary>
        public static WcsAnnotation BuildJ2000PolePreview(double centerDecDeg)
        {
            var hemisphere = centerDecDeg >= 0 ? Hemisphere.North : Hemisphere.South;
            var poleLabel = hemisphere == Hemisphere.North ? "NCP" : "SCP";
            var poleDec = hemisphere == Hemisphere.North ? 90.0 : -90.0;

            var markers = ImmutableArray.Create(
                new SkyMarker(
                    RaHours: 0.0,
                    DecDeg: poleDec,
                    Glyph: SkyMarkerGlyph.Cross,
                    Color: Colors.PolarTruePole,
                    Label: $"{poleLabel} (J2000)",
                    SizePx: 32f));

            // Single 30' reference ring during Phase A. The 4-ring set used
            // post-Phase-A is too busy here -- on long-focal-length OTAs the
            // 45' ring extends past the image rect and reads as overlapping
            // the side panel. The shader's WCS grid still layers
            // meridian/parallel reference on top.
            var ringRadii = new[] { 30f };
            var rings = ImmutableArray.CreateBuilder<SkyRing>(ringRadii.Length);
            foreach (var r in ringRadii)
            {
                rings.Add(new SkyRing(
                    CenterRaHours: 0.0,
                    CenterDecDeg: poleDec,
                    RadiusArcmin: r,
                    Color: Colors.PolarPreviewRing,
                    Label: $"{r:F0}'"));
            }

            return new WcsAnnotation(markers, rings.ToImmutable(), ImmutableArray<SkyArrow>.Empty);
        }

        /// <summary>Build the annotation. Caller hands the result to the renderer.</summary>
        public static WcsAnnotation Build(in PolarOverlay overlay)
        {
            var poleLabel = overlay.Hemisphere == Hemisphere.North ? "NCP" : "SCP";

            // Three reference markers: true pole, refracted pole, current axis.
            // The correction arrow's target reticle (when present) is appended
            // as a fourth Circle marker so the user can see the destination
            // even if the renderer skips the arrow shaft (sub-pixel or
            // off-screen endpoint).
            var markersBuilder = ImmutableArray.CreateBuilder<SkyMarker>(overlay.CorrectionArrow is null ? 3 : 4);
            markersBuilder.Add(new SkyMarker(
                RaHours: overlay.TruePoleRaHours,
                DecDeg: overlay.TruePoleDecDeg,
                Glyph: SkyMarkerGlyph.Cross,
                Color: Colors.PolarTruePole,
                Label: $"{poleLabel} (True)",
                SizePx: 12f));
            markersBuilder.Add(new SkyMarker(
                RaHours: overlay.RefractedPoleRaHours,
                DecDeg: overlay.RefractedPoleDecDeg,
                Glyph: SkyMarkerGlyph.Cross,
                Color: Colors.PolarRefractedPole,
                Label: $"{poleLabel} (Refracted)",
                SizePx: 12f));
            markersBuilder.Add(new SkyMarker(
                RaHours: overlay.AxisRaHours,
                DecDeg: overlay.AxisDecDeg,
                Glyph: SkyMarkerGlyph.Cross,
                Color: Colors.PolarAxis,
                Label: "Center of rotation",
                SizePx: 32f));
            if (overlay.CorrectionArrow is { } arrow)
            {
                markersBuilder.Add(new SkyMarker(
                    RaHours: arrow.EndRaHours,
                    DecDeg: arrow.EndDecDeg,
                    Glyph: SkyMarkerGlyph.Circle,
                    Color: Colors.PolarCorrection,
                    Label: null,
                    SizePx: 16f));
            }

            // Default ring set mirrors SharpCap (5'/15'/30'/45'): coarse-to-
            // fine readout. The shader's WCS grid stays on top of these and
            // provides the meridian/parallel reference -- no need for an
            // overlay-side cross.
            var radii = overlay.RingRadiiArcmin.IsDefaultOrEmpty
                ? ImmutableArray.Create(5f, 15f, 30f, 45f)
                : overlay.RingRadiiArcmin;

            var ringsBuilder = ImmutableArray.CreateBuilder<SkyRing>(radii.Length);
            foreach (var radius in radii)
            {
                ringsBuilder.Add(new SkyRing(
                    CenterRaHours: overlay.RefractedPoleRaHours,
                    CenterDecDeg: overlay.RefractedPoleDecDeg,
                    RadiusArcmin: radius,
                    Color: Colors.PolarRing,
                    Label: $"{radius:F0}'"));
            }

            // Meridian + prime-vertical reference lines through the apparent
            // pole. The meridian is the great circle of constant RA = LST;
            // perpendicular at LST + 6h is the prime vertical. Both project
            // as straight lines on a TAN tangent plane near the pole, so a
            // 1deg sample along each is enough to render the orientation.
            // Sign on the Dec offset points "away from the pole toward the
            // zenith" -- positive for north hemi (Dec=+90 -> +89), negative
            // for south (Dec=-90 -> -89). The two lines form a + cross at
            // the pole telling the user which direction their az / alt knobs
            // displace the rotation axis.
            //
            // Stored as bare line segments (HeadSizePx = 0) so the renderer
            // draws a plain line, no arrowhead.
            ImmutableArray<SkyArrow>.Builder arrowsBuilder = ImmutableArray.CreateBuilder<SkyArrow>();
            if (!double.IsNaN(overlay.LSTHours))
            {
                var poleSign = overlay.Hemisphere == Hemisphere.North ? -1.0 : 1.0;
                var meridianRa = overlay.LSTHours;
                var primeVerticalRa = (meridianRa + 6.0) % 24.0;
                var endDec = overlay.RefractedPoleDecDeg + poleSign * 1.0;

                // Meridian: vertical line through pole + zenith (alt knob axis).
                arrowsBuilder.Add(new SkyArrow(
                    StartRaHours: meridianRa,
                    StartDecDeg: overlay.RefractedPoleDecDeg,
                    EndRaHours: meridianRa,
                    EndDecDeg: endDec,
                    Color: Colors.PolarMeridian,
                    Label: "Alt",
                    ThicknessPx: 1f,
                    HeadSizePx: 0f));
                // Prime vertical: perpendicular at the pole (az knob axis).
                arrowsBuilder.Add(new SkyArrow(
                    StartRaHours: primeVerticalRa,
                    StartDecDeg: overlay.RefractedPoleDecDeg,
                    EndRaHours: primeVerticalRa,
                    EndDecDeg: endDec,
                    Color: Colors.PolarMeridian,
                    Label: "Az",
                    ThicknessPx: 1f,
                    HeadSizePx: 0f));
            }

            // Optional SharpCap-style yellow correction arrow: shaft + 12px
            // head + a target reticle marker (added above) at the head so the
            // user sees "drag this star into that circle".
            if (overlay.CorrectionArrow is { } a)
            {
                arrowsBuilder.Add(new SkyArrow(
                    StartRaHours: a.StartRaHours,
                    StartDecDeg: a.StartDecDeg,
                    EndRaHours: a.EndRaHours,
                    EndDecDeg: a.EndDecDeg,
                    Color: Colors.PolarCorrection,
                    Label: null,
                    ThicknessPx: 2f,
                    HeadSizePx: 12f));
            }

            return new WcsAnnotation(markersBuilder.ToImmutable(), ringsBuilder.ToImmutable(), arrowsBuilder.ToImmutable());
        }
    }
}
