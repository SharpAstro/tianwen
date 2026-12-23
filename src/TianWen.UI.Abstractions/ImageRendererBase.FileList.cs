using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions
{
    partial class ImageRendererBase<TSurface>
    {
        // -----------------------------------------------------------------------
        // File list sidebar
        // -----------------------------------------------------------------------

        // File-list scroll controller (DIR.Lib atom model): row-snapped, fully interactive. It owns the
        // continuous scroll offset (so the trackpad wheel accumulator survives frame-to-frame) + the
        // correct Count-visible bound; ScanFolder requests an initial top via
        // ViewerState.PendingFileListScrollTop, applied once below. Rows are NOT registered clickables:
        // both viewer hosts route the press/move/release to the controller (the embedded path via
        // HandleViewerMouse*, the standalone via HandleFileListInput), so drag-to-scroll and the
        // grabbable thumb work, and select fires on the tap RELEASE (TakeAtomTap) like Planner/Equipment
        // -- a touch drag over the list scrolls it instead of selecting the row under the finger.
        /// <summary>
        /// Region id for the file-list rows, shared by the registration and the press handler's
        /// fall-through so the two cannot disagree about which regions are rows.
        /// </summary>
        /// <summary>
        /// Region id for the file-list rows, shared by the registration, the press handlers' fall-through
        /// and the hover tracking, so none of them can disagree about which regions are rows.
        ///
        /// PUBLIC because a host may route its own presses -- the standalone viewer's Program.cs does --
        /// and it has to be able to recognise a row hit in order to let it through to the scroll
        /// controller. There are two press dispatchers over this widget and both must exclude rows.
        /// </summary>
        public const string FileListId = "FileList";

        /// <summary>The header's pseudo-row index, so it shares the rows' hit shape.</summary>
        public const int HeaderRowIndex = -1;

        /// <summary>Extra vertical room per file row, on top of the font size.</summary>
        private const float FileListRowLeading = 9f;

        /// <summary>The fill a file row draws its name into.</summary>
        private const string FileRowNameKey = "FileRowName";

        /// <summary>The header's gap between its title and the folder, in ems.</summary>
        private const float FileListHeaderGapEm = 0.4f;

        private readonly ListScrollController _fileListScroll =
            new ListScrollController { SnapToAtom = true, Mode = ScrollBarMode.Interactive };

        /// <summary>
        /// File-list scroll surface for hosts with bespoke mouse dispatch (the standalone viewer's
        /// <c>Program.cs</c> mouse-down handler); the embedded <see cref="HandleInput"/> path routes
        /// internally. Viewport-gated by the controller -- returns <c>false</c> for presses elsewhere.
        /// </summary>
        public bool HandleFileListInput(InputEvent evt) => _fileListScroll.HandleInput(evt);

        /// <summary>
        /// The file list's scroll gestures, but only while the list is on screen.
        /// </summary>
        /// <remarks>
        /// <b>The controller's extent is set where the list PAINTS</b>
        /// (<c>SetExtent</c> in <see cref="RenderFileList"/>, which the caller gates on
        /// <see cref="ViewerState.ShowFileList"/>), so a collapsed list leaves it holding the band the
        /// list used to occupy. It viewport-gates against that stale extent, claims any press landing
        /// inside it, and returns true -- so the press never reached the pan and dragging was dead in
        /// a strip of the picture with nothing drawn in it. Reported as "even when the list is
        /// collapsed, pan doesn't work in that region".
        /// <para>The asymmetry that made it obvious: the INFO panel on the right has no such
        /// controller, so a press there falls through and you can drag the image from on top of it.</para>
        /// <para>Gated here rather than by zeroing the extent, so there is one place that says "a
        /// hidden widget consumes no input" -- the same rule the sky map's palette follows through
        /// <c>SkyBackdropActive</c>.</para>
        /// </remarks>
        private bool HandleFileListScroll(ViewerState state, InputEvent evt)
            => state.ShowFileList && _fileListScroll.HandleInput(evt);

        /// <summary>
        /// First file row the scroll controller is showing. Internal because the controller owns the
        /// offset (which is what keeps a wheel accumulator alive across frames), so a test asking whether
        /// the list followed the selection has nothing else to read.
        /// </summary>
        internal int FileListFirstVisibleRow => _fileListScroll.AtomOffset;

        /// <summary>
        /// The pane header: <c>Files</c>, plus the containing folder in brackets when there is room for
        /// it, with the full path as a hover tooltip.
        ///
        /// The folder earns its place because every name in the list below is a sibling -- the one thing
        /// the rows cannot tell you is WHICH folder you are looking at, and a viewer that rebinds on
        /// open/drop can change that underneath you. Only the leaf name is shown: the full path is
        /// routinely longer than the pane is wide, so it would be ellipsised down to nothing useful,
        /// which is what the tooltip is for instead.
        /// </summary>
        private void RenderFileListHeader(ViewerState state, float lx, float y, float height)
        {
            var folder = state.CurrentFolder is { Length: > 0 } current ? current : null;
            var suffix = folder is null ? null : FileListHeaderFolder(folder, lx);

            // A node (#1489): the title and the folder are text runs top-aligned where DrawText put them, the folder
            // half an em past the title in the DIM chrome colour (it is context, and must not compete with the file
            // names it sits above), and the row they make is the row that answers the pointer. It answers only while
            // a folder shows, as the list's own pseudo-row (index -1, no press, as a row), so the hover tracking in
            // HandleViewerMouseMove recognises it by the one pattern it matches for rows.
            var headerRect = new RectF32(lx, y, FileListWidth, height);
            RenderLayout(
                Layout.Builder.HStack(
                        Layout.Builder.Text("Files", FontSize, ViewerTheme.Palette.HeaderText,
                            vAlign: TextAlign.Near, trim: TextTrim.None),
                        Layout.Builder.Text(suffix ?? string.Empty, FontSize, ViewerTheme.Palette.DimText,
                            vAlign: TextAlign.Near, trim: TextTrim.End).WStar())
                    .WithGap(FontSize * FileListHeaderGapEm)
                    .Clickable(suffix is null ? null : new HitResult.ListItemHit(FileListId, HeaderRowIndex),
                        cursor: suffix is null ? null : CursorKind.Default)
                    .PadX(PanelPadding),
                headerRect, scale: DesignScale.One);

            // The tooltip is the FULL path, and it is offered whenever the pointer is over the header -- not only
            // when the leaf was trimmed. The leaf being legible does not tell you where it is, which is the question
            // the header raises. Hovered by the rule a declared node lights by, open popovers included.
            if (suffix is not null && folder is not null && PointerHovers(headerRect))
            {
                _revealedRowName = (folder, lx, y, height);
            }
        }

        /// <summary>
        /// The folder the header names after its title, in brackets, or null when the pane has no room for even one
        /// glyph of it: <c>parent/leaf</c> when that fits, else the leaf alone, which the header's run ellipsises to the
        /// width left as a last resort. Measured here only to CHOOSE between the two, which no node can do.
        /// </summary>
        private string? FileListHeaderFolder(string folder, float lx)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(folder);
            var leaf = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(leaf))
            {
                // A drive root has no leaf; the path IS the label.
                leaf = trimmed;
            }

            // Prefer parent/leaf, fall back to leaf alone. One folder name is often not enough to place
            // it -- 'My' says nothing, 'Astro/My' does -- and the pane is usually wide enough for both,
            // so showing only the leaf wastes the room it has. Forward slash regardless of platform:
            // this is a label, not a path to hand back to the filesystem.
            var parent = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? string.Empty);
            var withParent = string.IsNullOrEmpty(parent) ? leaf : parent + "/" + leaf;

            // Whatever is left of the pane after the title: the width the folder's run is laid out in.
            var suffixX = lx + PanelPadding + MeasureText("Files", FontSize) + FontSize * FileListHeaderGapEm;
            var available = lx + FileListWidth - PanelPadding - suffixX;
            if (available <= FontSize)
            {
                // Narrower than a single glyph: drawing '(...)' here would be chrome with no content.
                return null;
            }

            // Widest candidate that fits, then ellipsise the shortest rather than the longest -- an
            // ellipsised 'Astro/My' would read worse than a complete 'My'.
            var suffix = $"({withParent})";
            return MeasureText(suffix, FontSize) > available ? $"({leaf})" : suffix;
        }

        /// <summary>
        /// Where a row's label starts vertically, centring the text's line box in the row.
        /// <see cref="DrawText(string, float, float, float, RGBAColor32)"/> top-aligns within a line box
        /// of <c>fontSize * 1.3</c>, so centring the ROW means centring that box, not the font size.
        ///
        /// Shared with the hover tooltip, which draws the untruncated name over the row: the two must
        /// use one expression or the revealed text sits a pixel or two off and its underscores double up
        /// against the row beneath.
        /// </summary>
        internal float RowTextY(float rowY, float rowHeight) => rowY + (rowHeight - FontSize * 1.3f) * 0.5f;

        private void RenderFileList(ViewerState state)
        {
            // Pane geometry from the single arranged layout (the Split's first pane), not re-derived from
            // the outer toolbar/status heights.
            var fl = _layout.FileList;
            var lx = fl.X;
            var listTop = fl.Y;
            var listHeight = fl.Height;

            FillRect(lx, listTop, FileListWidth, listHeight, ViewerTheme.FileListBg);

            // The divider's grab is the Split's own (ComputeLayout): it drags itself, and its band is emitted after
            // both panes, so it answers a press over the list's edge before a row does.

            if (string.IsNullOrEmpty(FontPath))
            {
                return;
            }

            var y = listTop + PanelPadding;
            var headerHeight = FontSize + 4f;
            RenderFileListHeader(state, lx, y, headerHeight);
            y += headerHeight;

            FillRect(lx + PanelPadding, y, FileListWidth - PanelPadding * 2, 1, ViewerTheme.Palette.Separator);
            y += 3f;

            // Rows were FontSize + 4, which left the names looking packed -- the descenders of one
            // row nearly touching the caps of the next. The text offset below is DERIVED from this
            // height rather than fixed, so changing the spacing keeps the label centred.
            var itemHeight = FontSize + FileListRowLeading;

            // Hand the controller this frame's geometry (viewport = the items area below the header, one atom
            // = one file row); it owns the offset + wheel/drag/thumb math and reserves the scrollbar column,
            // and VisibleRows() owns row placement + the overflow cutoff (fixing the old Count-1 bound).
            var itemsRect = new RectF32(lx, y, FileListWidth, listTop + listHeight - y);
            _fileListScroll.SetExtent(itemsRect, itemHeight, state.ImageFileNames.Count, Scale);

            // Apply ScanFolder's one-shot requested top (clamped to the current geometry), then clear it. This
            // is a single jump, never a per-frame write, so it does not reset the controller's fractional offset.
            if (state.PendingFileListScrollTop is { } top)
            {
                _fileListScroll.AtomOffset = top;
                state.PendingFileListScrollTop = null;
            }

            // A selection that moved without a click asks to be brought into view, minimally: EnsureVisible
            // is a no-op while the row is already on screen, so a blink through a visible run does not
            // scroll at all and one that walks off the end scrolls by a row. It has to run HERE, after
            // SetExtent, because how many rows are visible is a property of the geometry handed over above.
            if (state.PendingFileListEnsureVisible is { } visible)
            {
                _fileListScroll.EnsureVisible(visible);
                state.PendingFileListEnsureVisible = null;
            }

            var mouseX = state.MouseScreenPosition.X;
            var mouseY = state.MouseScreenPosition.Y;

            // The frame the display is held to gets an [H] in front of its name, so the list says which
            // row every other row is being shown like -- the status bar names it, but the list is where
            // you look for it. A mark rather than a colour: the list has two colours already (selected,
            // hovered) and a third would have to survive both.
            var heldName = state.CarryDisplayAcrossFrames && _displayAnchor is { } anchor
                ? Path.GetFileName(anchor.FilePath)
                : null;

            // One snapshot of the grades for the whole list, so every row is coloured against the same best.
            var grades = state.FrameGrades;

            foreach (var (fileIndex, rowRect) in _fileListScroll.VisibleRows())
            {
                var fileName = state.ImageFileNames[fileIndex];
                var label = string.Equals(fileName, heldName, StringComparison.OrdinalIgnoreCase)
                    ? "[H] " + fileName
                    : fileName;

                var isSelected = fileIndex == state.SelectedFileIndex;
                // Selection (the loaded file) is deliberately NOT gated on an overlay -- it should stay
                // highlighted regardless; only hover is, by the rule a declared node lights by (PointerHovers:
                // inside the row and not claimed away by an open popover). Asked rather than declared with .BgHover:
                // the revealed name below needs the same answer, and a .BgHover on the inset highlight would answer
                // over a rect two pixels narrower each side than the row that takes the press, so the light and the
                // reveal would disagree at the row's edges.
                var isHovered = PointerHovers(rowRect);

                // MEASURED, not estimated. This was an assumed 0.6-em advance, which over-trims a
                // narrow-glyph name and lets a wide one overflow the pane -- and DrawText does not
                // bound a run to its rect, so the overflow paints over the image. TextFit is the
                // shared implementation and measures through the fallback chain, so a name needing a
                // fallback face is cut at the right length rather than against the wrong font.
                // The row's marks (#1951): a BAD_ name's thumbs down, then the causes its grade's verdict held it down for
                // (cloud, twilight), each a baked mask the size of the text at the row's right. The name is trimmed in the
                // paint below against the cell the ENGINE gave it, so the marks' room is measured once, by the tree that
                // places them. One verdict per row, which the tint below reads too.
                LightGradeVerdict? verdict = state.GradeOf(fileName) is { } rowGrade ? LightGrading.Verdict(grades, rowGrade, state.GradeReferences, state.ExpectedSky) : null;
                var marks = MarksFor(fileName, verdict);
                var markSize = FontSize;
                var markGap = FontSize * 0.25f;
                var textX = rowRect.X + PanelPadding;
                var displayName = label;

                // A DECLARED row (#1489), placed where the scroll controller put it (the controller owns which rows
                // show and where, which is what keeps a wheel accumulator and the row snap alive across frames).
                // The highlight is the inner box, two pixels in from each side; the name is drawn into it, its line
                // box centred in the row by the one expression the revealed name shares (RowTextY), until a text
                // leaf measures to its line box (#1490) and can be centred by the engine to the same pixel.
                //
                // Deliberately with no OnClick: an OnClick fires on PRESS, so a drag would open whichever row the
                // pointer started on, where selection is taken on the tap RELEASE by the scroll controller, which is
                // also what makes drag-to-scroll work. The row hands the press to that controller ITSELF: under a
                // router there is no declining, since a region under the pointer consumes the press whether or not
                // anything ran, so a row with only a hit would kill drag-to-scroll and every selection with it.
                // Returning null is "acted, but this is not a drag I own" -- the controller keeps whatever gesture
                // it armed.
                //
                // What the region is FOR is everything a geometry-only row could not do: it puts the row in the
                // region tree (so the inspector can see and drive it -- click_label on a file name works), and it
                // states the cursor instead of leaving the query to fall through to the pane beneath. ListItemHit
                // and NOT a bespoke hit type: the inspector derives a region's label from the hit and only labels
                // ButtonHit, ListItemHit and SliderHit, and a ButtonHit is out, since the press handler runs every
                // one whose action parses as a ToolbarAction and a file can be named anything.
                // One ink on every ground the row has: the panel, a grade's tint, the pointer's step and the selection.
                var nameColor = ViewerTheme.Palette.BodyText;
                var name = Layout.Builder.Fill(key: FileRowNameKey);
                var highlight = marks.IsEmpty
                    ? name.Stretch()
                    : Layout.Builder.HStack([name.WStar(), .. MarkNodes(marks, verdict, markSize, nameColor, GradeMarksInColour)])
                        .WithGap(markGap).Stretch();
                if (isSelected)
                {
                    highlight = highlight.Bg(ViewerTheme.Palette.Selection);
                }
                else if (isHovered)
                {
                    highlight = highlight.Bg(ChoiceFill);
                }
                else if (verdict is { } shownVerdict)
                {
                    // A graded frame's row says how it compares with the best of its group seen so far (LightGrading),
                    // under the selection and the hover, which say something about the row the pointer or the load is on.
                    highlight = highlight.Bg(LightGradeColours.RowTint(ViewerTheme.Palette, shownVerdict.Shown));
                }

                var row = Layout.Builder.HStack(highlight).PadX(2f)
                    .Pressable(new HitResult.ListItemHit(FileListId, fileIndex), press =>
                    {
                        // A right press is the row's context menu and arms no scroll gesture, so its
                        // release selects nothing; left and the rest belong to the scroll controller.
                        if (press.Button == MouseButton.Right)
                        {
                            TryOpenFileRowContextMenu(state, fileIndex, press.X, press.Y);
                            return null;
                        }

                        HandleFileListScroll(state, new InputEvent.MouseDown(press.X, press.Y, press.Button,
                            press.Modifiers, press.Clicks));
                        return null;
                    }, CursorKind.Default);
                RenderLayout(row, rowRect, scale: DesignScale.One, drawFill: (fill, fillRect) =>
                {
                    if (DrawGradeMark(fill, fillRect))
                    {
                        return;
                    }
                    // The name ends where its cell does, less half a padding of air before a mark or the row's edge.
                    displayName = TextFit.TrimToWidth(
                        Renderer, label, FontPath, FontFallback, FontSize, fillRect.Right - textX - PanelPadding / 2f, TextTrim.End);
                    DrawText(displayName, textX, RowTextY(rowRect.Y, rowRect.Height), FontSize, nameColor);
                });

                // Only when the name is actually cut -- a tooltip repeating a fully visible label is
                // noise. Anchored on the row so it appears where the pointer is.
                if (isHovered && !string.Equals(displayName, label, StringComparison.Ordinal))
                {
                    _revealedRowName = (fileName, rowRect.X, rowRect.Y, rowRect.Height);
                }
            }

            // Interactive scrollbar (grabbable thumb; no-op when the list fits).
            GuiTheme.Themed(_fileListScroll).DrawScrollBar(FillRect);

            // The resize divider between the file list and the content area is the Split's draw==hit divider
            // node, painted once in Render() from the single layout pass.
        }
    }
}
