using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions
{
    partial class ImageRendererBase<TSurface>
    {
        // -----------------------------------------------------------------------
        // Status bar
        // -----------------------------------------------------------------------

        private void RenderStatusBar(AstroImageDocument? document, ViewerState state)
        {
            if (string.IsNullOrEmpty(FontPath))
            {
                return;
            }

            var sb = _layout.StatusBar;

            var statusParts = new List<string>();

            var findings = Findings;
            if (findings.Wcs is { HasCDMatrix: true } wcs)
            {
                var scale = wcs.PixelScaleArcsec;
                var label = wcs.IsApproximate ? "approx" : "solved";
                var ra = CoordinateUtils.HoursToHMS(wcs.CenterRA);
                var dec = CoordinateUtils.DegreesToDMS(wcs.CenterDec);
                statusParts.Add($"WCS: {label} ({scale:F2}\"/px)  RA {ra}  Dec {dec}");
            }

            // No zoom readout here any more: the toolbar's Zoom button IS the readout (it reads "Fit",
            // "1:1" or the percentage), so a second copy down here said the same thing a screen-height
            // away from the control that changes it. Fit mode is the one case the button shows a word
            // rather than a number, and the button's tooltip carries the number for it.

            if (InfoPanelData.StarsStatus(document, state, findings) is { } stars)
            {
                statusParts.Add(stars);
            }

            // Say when this frame is NOT being shown with its own stretch, and name the frame it is
            // borrowing. Without it "why is this sub darker than the last one?" has no answer on screen
            // -- the carry is invisible by design, so the only honest place to declare it is here.
            if (document is { HoldDisplay: true, DisplayAnchor: { } anchor })
            {
                statusParts.Add(state.IsBlinking
                    ? $"Blink | held to {Path.GetFileName(anchor.FilePath)}"
                    : $"Held to {Path.GetFileName(anchor.FilePath)}");
            }
            else if (state.IsBlinking)
            {
                statusParts.Add("Blink");
            }

            // A crop hides part of the frame, so it has to be declared for the same reason the carry is:
            // otherwise the only evidence is a border that is missing, which looks like the file.
            if (state.DisplayCrop is { } crop)
            {
                statusParts.Add($"Crop {crop.Width}x{crop.Height}");
            }

            if (state.AutoShowsFrames)
            {
                statusParts.Add(ViewerState.AutoShowsFramesWording);
            }

            // What was just done is said last, where it moves nothing. A bar too narrow for all of it says that first, for it is
            // what a person looks for, and ends in an ellipsis, with the whole of it on hover.
            const string between = "  |  ";
            var reports = string.Join(between, statusParts);
            var (whole, messageFirst) = state.StatusMessage is not { Length: > 0 } message ? (reports, reports)
                : reports.Length == 0 ? (message, message)
                : ($"{reports}{between}{message}", $"{message}{between}{reports}");
            RenderLayout(Layout.Builder.HStack(Line(whole).OrWhenNarrow(Line(messageFirst).WithTooltip(whole)))
                .Pad(BasePanelPadding, 0f).Stretch().Bg(ViewerTheme.StatusBarBg), sb);

            static Layout.Node Line(string words)
                => Layout.Builder.Text(words, BaseFontSize, ViewerTheme.Palette.BodyText, TextAlign.Near, TextAlign.Center, trim: TextTrim.End).WStar().HStar();
        }

    }
}
