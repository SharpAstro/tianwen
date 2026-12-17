using System;
using System.Collections.Immutable;
using DIR.Lib;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions
{
    partial class ImageRendererBase<TSurface>
    {
        /// <summary>
        /// The side, in design pixels, of the square each mark has to itself on average: what keeps a rich field's marks apart.
        /// Fitted to the window a Milky Way frame has tens of thousands of stars, whose rings would cover the picture.
        /// </summary>
        private const float StarMarkCellPx = 34f;

        /// <summary>A mark's stroke, in design pixels.</summary>
        private const float StarMarkStroke = 1.5f;

        /// <summary>What the last frame drew of the marks, for the legend.</summary>
        private StarMarkCount _starMarkCount;

        /// <summary>Test seam: how many of the marks the last frame had in view and drew.</summary>
        internal StarMarkCount StarMarksDrawn => _starMarkCount;

        /// <summary>
        /// One thing a click can land on: where it is in the image, how far from there a click still lands on it (in design pixels on
        /// screen), and the star it selects (a tick of a found star selects the found star, not the catalogue's place).
        /// </summary>
        private readonly record struct DrawnStarMark(float HitX, float HitY, float ReachPx, float X, float Y, float Significance);

        /// <summary>What a frame drew of the marks, and of which marks: the one source of what a click on the overlay can land on.</summary>
        private sealed record DrawnStarMarks(StarMarks From, ImmutableArray<DrawnStarMark> Marks);

        /// <summary>The marks the last frame drew, replaced whole by each frame, so the input thread reads a finished set.</summary>
        private DrawnStarMarks? _drawnStarMarks;

        /// <summary>
        /// The star overlay (#2206): a ring round every star found in the frame, ticks about every star the catalogue puts on it.
        /// Until the finder has run, and for a source with no document (a live preview), the rings are the measured stars.
        /// </summary>
        /// <remarks>
        /// <para><b>A star's two marks are drawn together or not at all.</b> Where there is no room for every mark the most
        /// significant stars are drawn; a catalogue mark without its ring, or a ring without its ticks, would say the star was not
        /// found or not catalogued. The catalogued stars nothing was found at have their own share, by brightness.</para>
        /// </remarks>
        private void RenderStarOverlay(ViewerState state, FrameFindings findings)
        {
            _starMarkCount = default;
            _drawnStarMarks = null;
            // Geometry from the single layout pass -- consistent with the rendered image by construction.
            var area = _layout.ImageArea;
            var layout = CurrentViewportLayout(state);
            var dpi = DpiScale;

            if (findings.Marks is not { } marks)
            {
                if (findings.Stars is not { Count: > 0 } measured)
                {
                    return;
                }
                foreach (var star in measured)
                {
                    var (sx, sy) = WcsAnnotationLayer.ImageToScreen(star.XCentroid, star.YCentroid, layout);
                    var own = MathF.Max(star.HFD * 0.5f * state.Zoom, 6f);
                    if (InView(area, (float)sx, (float)sy, own))
                    {
                        DrawFoundMark((float)sx, (float)sy, own, StarMarkStroke, onPicture: true);
                    }
                }
                return;
            }

            var radius = StarMarkRadius(findings, state.Zoom, dpi);
            var room = StarMarkRoom(area, dpi);
            // The marks drawn are the marks a click can land on: recorded here as they are drawn, never counted again beside this.
            // A ring is hit inside its radius; ticks reach out to their far ends.
            var tickReachPx = radius + (6.5f * dpi);
            var drawn = ImmutableArray.CreateBuilder<DrawnStarMark>();
            var (foundInView, foundShown) = (0, 0);
            foreach (var star in marks.Found.AsSpan())
            {
                var (sx, sy) = WcsAnnotationLayer.ImageToScreen(star.X, star.Y, layout);
                if (!InView(area, (float)sx, (float)sy, radius))
                {
                    continue;
                }
                foundInView++;
                if (foundShown >= room)
                {
                    continue;
                }
                foundShown++;
                if (star.Catalogue is { } known)
                {
                    // Where the plate solution puts it, not where it was found: the two apart is the solution's own error, on show.
                    var (kx, ky) = WcsAnnotationLayer.ImageToScreen(known.X, known.Y, layout);
                    DrawCatalogueMark((float)kx, (float)ky, radius, dpi);
                    drawn.Add(new DrawnStarMark(known.X, known.Y, tickReachPx, star.X, star.Y, star.Significance));
                }
                DrawFoundMark((float)sx, (float)sy, radius, StarMarkStroke, onPicture: true);
                drawn.Add(new DrawnStarMark(star.X, star.Y, radius, star.X, star.Y, star.Significance));
            }

            var (missingInView, missingShown) = (0, 0);
            foreach (var star in marks.CatalogueOnly.AsSpan())
            {
                var (sx, sy) = WcsAnnotationLayer.ImageToScreen(star.X, star.Y, layout);
                if (!InView(area, (float)sx, (float)sy, radius))
                {
                    continue;
                }
                missingInView++;
                if (missingShown < room)
                {
                    missingShown++;
                    DrawCatalogueMark((float)sx, (float)sy, radius, dpi);
                    drawn.Add(new DrawnStarMark(star.X, star.Y, tickReachPx, star.X, star.Y, float.NaN));
                }
            }
            _starMarkCount = new StarMarkCount(foundInView, foundShown, missingInView, missingShown);
            _drawnStarMarks = new DrawnStarMarks(marks, drawn.ToImmutable());
        }

        /// <summary>A mark's ring on screen: about the star's half-flux circle, and never too small to see.</summary>
        private static float StarMarkRadius(FrameFindings findings, float zoom, float dpi)
            => MathF.Max(float.IsFinite(findings.MedianHfd) ? findings.MedianHfd * 0.75f * zoom : 0f, 5f * dpi);

        /// <summary>How many marks of each kind the image area has room for; the drawing and the hit test both ask it.</summary>
        private static int StarMarkRoom(in RectF32 area, float dpi)
            => Math.Max(1, (int)(area.Width * area.Height / (StarMarkCellPx * StarMarkCellPx * dpi * dpi)));

        private static bool InView(in RectF32 area, float x, float y, float radius)
            => x + radius >= area.X && x - radius <= area.X + area.Width && y + radius >= area.Y && y - radius <= area.Y + area.Height;

        /// <summary>
        /// The ring round a found star, for the picture and the legend's swatch alike: the one place its colour and shape are drawn.
        /// <paramref name="stroke"/> is in the unit of the target (design pixels for the picture's overlay call, device pixels for the renderer).
        /// </summary>
        private void DrawFoundMark(float x, float y, float radius, float stroke, bool onPicture)
        {
            if (onPicture)
            {
                DrawEllipseOverlay(x, y, radius, radius, 0f, StarMarkLegend.FoundColor, stroke);
            }
            else
            {
                // On the renderer, not through the overlay's own call: that one draws on the picture.
                Renderer.DrawEllipse((x, y), (radius, 0f), (0f, radius), StarMarkLegend.FoundColor, stroke);
            }
        }

        /// <summary>
        /// Four ticks outside the ring's place, so a star that has both shows both and stays in view between them.
        /// <paramref name="unit"/> is what a design pixel is on the target: the picture's DPI scale, the legend's own scale.
        /// </summary>
        private void DrawCatalogueMark(float x, float y, float radius, float unit)
        {
            var dpi = unit;
            var color = StarMarkLegend.CatalogueColor;
            var thick = MathF.Max(1f, MathF.Round(StarMarkStroke * dpi));
            var length = 5f * dpi;
            var from = radius + (1.5f * dpi);
            FillRect(x - from - length, y - (thick * 0.5f), length, thick, color);
            FillRect(x + from, y - (thick * 0.5f), length, thick, color);
            FillRect(x - (thick * 0.5f), y - from - length, thick, length, color);
            FillRect(x - (thick * 0.5f), y + from, thick, length, color);
        }

        /// <summary>The legend, floating at the top left of the image area; the selection panels float at its bottom left.</summary>
        private void RenderStarLegend(ViewerState state, FrameFindings findings)
        {
            if (state.HideChrome || !state.ShowStarOverlay || string.IsNullOrEmpty(FontPath) || findings.Stars is not { } measured)
            {
                return;
            }

            var palette = SelectionPanelPalette;
            RenderLayout(
                Layout.Builder.Overlay(
                    Layout.Builder.Spacer(),
                    Layout.Builder.Anchored(StarMarkLegend.Build(findings.Marks, measured.Count, state.IsFindingStarMarks, _starMarkCount, in palette),
                        Layout.DockSide.Top, offsetAlong: 12f, margin: 12f)),
                _layout.ImageArea, scale: Scale,
                drawFill: (fill, rect) =>
                {
                    var (x, y) = (rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
                    // The same marks as the picture's, at the layout's own scale (the fill rect is in the units RenderLayout was given
                    // Scale for, not the DPI's): a ring, and ticks that end inside the swatch, both from its middle.
                    var unit = Scale.ToSurface(1f);
                    var radius = MathF.Max(2f * unit, (MathF.Min(rect.Width, rect.Height) * 0.5f) - (6.5f * unit));
                    switch (fill.Key)
                    {
                        case StarMarkLegend.FoundFillKey:
                            DrawFoundMark(x, y, radius, StarMarkStroke * unit, onPicture: false);
                            break;
                        case StarMarkLegend.CatalogueFillKey:
                            DrawCatalogueMark(x, y, radius, unit);
                            break;
                    }
                });
        }

        /// <summary>
        /// The mark a tap at image position (<paramref name="x"/>, <paramref name="y"/>) lands in, as a star with nothing measured but its place;
        /// null for none. Asked after the measured stars, which carry their numbers.
        /// </summary>
        private ImagedStar? FindStarMarkAt(ViewerState state, double x, double y)
        {
            // What is drawn is what is clickable: the marks the last frame drew, taken from that frame and never worked out again here.
            // A set drawn from other marks (a frame since replaced) answers nothing.
            if (_drawnStarMarks is not { } shown || !ReferenceEquals(shown.From, Findings.Marks) || state.Zoom <= 0f)
            {
                return null;
            }

            DrawnStarMark? best = null;
            var bestSq = float.PositiveInfinity;
            foreach (var mark in shown.Marks.AsSpan())
            {
                var (dx, dy) = ((float)x - mark.HitX, (float)y - mark.HitY);
                var sq = (dx * dx) + (dy * dy);
                var reach = mark.ReachPx / state.Zoom;
                if (sq <= reach * reach && sq <= bestSq)
                {
                    (best, bestSq) = (mark, sq);
                }
            }
            return best is { } hit
                ? new ImagedStar(HFD: float.NaN, StarFWHM: float.NaN, SNR: hit.Significance, Flux: float.NaN, XCentroid: hit.X, YCentroid: hit.Y, Ellipticity: float.NaN)
                : null;
        }
    }
}
