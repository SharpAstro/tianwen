using System;
using System.Collections.Generic;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// What the CPU surface keeps of the sky map: the map's star field drawn as the orrery's backdrop onto an
    /// <see cref="RgbaImage"/> (a GPU host draws it through its own pipeline), and the solar-system bodies the atlas
    /// draws, with their colours.
    /// </summary>
    public static class SkyMapRenderer
    {
        /// <summary>
        /// The map's star field as a BACKDROP (the orrery's, <see cref="SkyOrreryBackdrop"/>): the same stars, sizes and colours as the map
        /// draws on this surface, through the backdrop's gnomonic view, every star's alpha times its brightness and, under Night, its
        /// luminance in the tint. The CPU surface's counterpart of the GPU hosts' backdrop pass; the Milky Way is a texture only they draw.
        /// </summary>
        /// <remarks>
        /// Culled as the GPU pipelines cull, on both axes: the field is walked brightest first and stops at the magnitude limit, and a
        /// star outside the view's cone is skipped on three multiplications, from unit vectors made once per catalogue
        /// (<see cref="BackdropStarsOf"/>). Walking the whole catalogue through its lookups cost 250 ms a frame on this surface.
        /// </remarks>
        public static void DrawBackdropStars(RgbaImage image, ICelestialObjectDB db, SkyOrreryBackdrop view, float cx, float cy, float magLimit)
        {
            var m = view.View;
            var focal = view.PixelsPerRadian;
            var cosCone = Math.Cos(Math.Min(180, view.RadiusDeg) * Math.PI / 180);
            var (w, h) = (image.Width, image.Height);
            foreach (var star in BackdropStarsOf(db))
            {
                if (star.VMag > magLimit)
                {
                    break;
                }
                // Camera space, as the shader: x right, y up, the camera looking along -Z.
                var cosD = -((m.M31 * star.X) + (m.M32 * star.Y) + (m.M33 * star.Z));
                if (cosD < cosCone || cosD <= 0.05f)
                {
                    continue;
                }
                var k = focal / cosD;
                var sx = cx + (float)(((m.M11 * star.X) + (m.M12 * star.Y) + (m.M13 * star.Z)) * k);
                var sy = cy - (float)(((m.M21 * star.X) + (m.M22 * star.Y) + (m.M23 * star.Z)) * k);
                if (sx < -5 || sx >= w + 5 || sy < -5 || sy >= h + 5)
                {
                    continue;
                }
                DrawStar(image, sx, sy, star.VMag, star.Bv, view.FieldOfViewDeg, view.Brightness, view.Tint);
            }
        }

        /// <summary>A catalogue star as the backdrop walks it: its J2000 unit vector, magnitude and colour index.</summary>
        private readonly record struct BackdropStar(float X, float Y, float Z, float VMag, float Bv);

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ICelestialObjectDB, BackdropStar[]> BackdropStarCache = new();

        /// <summary>The catalogue's stars with a magnitude, brightest first, made once per catalogue (and kept as long as it lives).</summary>
        private static BackdropStar[] BackdropStarsOf(ICelestialObjectDB db) => BackdropStarCache.GetValue(db, static catalogue =>
        {
            var stars = new List<BackdropStar>(catalogue.HipStarCount);
            for (var hip = 1; hip <= catalogue.HipStarCount; hip++)
            {
                if (catalogue.TryLookupHIP(hip, out var ra, out var dec, out var vMag, out var bv) && !float.IsNaN(vMag))
                {
                    var (x, y, z) = SkyMapState.RaDecToUnitVec(ra, dec);
                    stars.Add(new BackdropStar(x, y, z, vMag, bv));
                }
            }
            stars.Sort(static (a, b) => a.VMag.CompareTo(b.VMag));
            return [.. stars];
        });

        // One star: its size by magnitude and field, its colour by B-V (as luminance in the tint under Night), a halo for the brighter.
        private static void DrawStar(RgbaImage image, float sx, float sy, float vMag, float bv, double fovDeg, float brightness, RGBAColor32? tint)
        {
            var radius = SkyMapProjection.StarRadius(vMag, fovDeg);
            var (r, g, b) = SkyMapProjection.StarColor(bv);
            if (tint is { } ink)
            {
                // Night: the star's luminance in the tint, the GPU shaders' Rec. 709 weights.
                var luma = ((0.2126f * r) + (0.7152f * g) + (0.0722f * b)) / 255f;
                (r, g, b) = ((byte)(luma * ink.Red), (byte)(luma * ink.Green), (byte)(luma * ink.Blue));
            }
            var iRadius = Math.Max(1, (int)(radius + 0.5f));

            // Dim halo for brighter stars (radius > 2): gives soft glow effect
            if (iRadius > 2)
            {
                var haloAlpha = (byte)(Math.Min(120, 40 + iRadius * 10) * brightness);
                FillCircle(image, sx, sy, iRadius + 1, new RGBAColor32(r, g, b, haloAlpha));
            }

            // Bright core
            FillCircle(image, sx, sy, iRadius, new RGBAColor32(r, g, b, (byte)(0xFF * brightness)));
        }

        // ── Planets ──

        internal static readonly CatalogIndex[] PlanetIndices =
        [
            CatalogIndex.Sol,
            CatalogIndex.Mercury,
            CatalogIndex.Venus,
            CatalogIndex.Mars,
            CatalogIndex.Jupiter,
            CatalogIndex.Saturn,
            CatalogIndex.Uranus,
            CatalogIndex.Neptune,
            CatalogIndex.Moon
        ];

        /// <summary>
        /// Approximate visual colours for solar system bodies based on B-V colour index.
        /// Used for planet dots and labels on the sky map.
        /// </summary>
        internal static RGBAColor32 GetPlanetColor(CatalogIndex idx) => idx switch
        {
            CatalogIndex.Sol     => new RGBAColor32(0xFF, 0xEE, 0x80, 0xFF), // yellow-white
            CatalogIndex.Mercury => new RGBAColor32(0xCC, 0xBB, 0xAA, 0xFF), // grey-tan
            CatalogIndex.Venus   => new RGBAColor32(0xFF, 0xEE, 0xCC, 0xFF), // pale yellow
            CatalogIndex.Mars    => new RGBAColor32(0xDD, 0x66, 0x44, 0xFF), // red-orange
            CatalogIndex.Jupiter => new RGBAColor32(0xDD, 0xCC, 0x99, 0xFF), // tan
            CatalogIndex.Saturn  => new RGBAColor32(0xDD, 0xBB, 0x77, 0xFF), // golden
            CatalogIndex.Uranus  => new RGBAColor32(0x88, 0xCC, 0xDD, 0xFF), // pale blue-green
            CatalogIndex.Neptune => new RGBAColor32(0x55, 0x88, 0xDD, 0xFF), // blue
            CatalogIndex.Moon    => new RGBAColor32(0xDD, 0xDD, 0xCC, 0xFF), // pale grey-yellow
            _                    => new RGBAColor32(0xFF, 0xEE, 0x88, 0xFF), // fallback yellow
        };

        /// <summary>
        /// Fills a star's disc of <paramref name="radius"/> whole pixels around (<paramref name="sx"/>, <paramref name="sy"/>):
        /// 2 * <paramref name="radius"/> pixels across both ways, its middle within half a pixel of the star. A radius of 1 is
        /// the one pixel the star is on.
        /// </summary>
        private static void FillCircle(RgbaImage image, float sx, float sy, int radius, RGBAColor32 color)
        {
            if (radius <= 1)
            {
                var (px, py) = ((int)MathF.Floor(sx), (int)MathF.Floor(sy));
                if (px >= 0 && px < image.Width && py >= 0 && py < image.Height)
                {
                    image.BlendPixelAt(px, py, color);
                }
                return;
            }

            // ONE span per row. The midpoint walk this replaced drew some rows twice (its four spans a step overlap where x and y
            // meet, and every step repeats the row its last x left), which an opaque colour hides and a translucent one shows as
            // bright bands: the orrery's dimmed backdrop drew its bright stars as banded discs that looked like planets.
            // Raster's FillEllipse fills each row once too, by the pixel-centre rule, in a box 2 * radius on a side around the
            // pixel corner nearest the star. The row walk it replaced spanned [cx - half, cx + half) (DrawHLine is half-open) and
            // left the top and bottom rows empty (their half rounds to 0): a disc 2r wide, 2r - 1 tall and half a pixel low.
            var (cx, cy) = ((int)MathF.Round(sx), (int)MathF.Round(sy));
            image.FillEllipse(cx - radius, cy - radius, cx + radius, cy + radius, color);
        }
    }
}
