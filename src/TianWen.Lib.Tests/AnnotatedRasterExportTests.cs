using System;
using System.Collections.Concurrent;
using TianWen.Lib.Geometry;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using System.Threading.Tasks;
using SharpAstro.Exif;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// The ANNOTATED save (P22): the display raster with the viewer's overlays drawn over it, at the
    /// image's own resolution.
    /// </summary>
    /// <remarks>
    /// <para>Two claims are worth pinning, and they pull in opposite directions. The pixels UNDER the
    /// annotation must be the clean raster exactly -- otherwise the two saves are two pictures and the
    /// annotated one is not "the same thing with marks on it". And the marks must actually reach the
    /// file -- otherwise the feature is an expensive copy of the clean save. So one test asserts
    /// byte-equality with the clean raster when nothing is switched on, and the next asserts a
    /// difference, in the right place, when something is.</para>
    /// <para>The export runs off the render thread against the LIVE state, so the third test is that
    /// it leaves that state alone: the snapshot exists because flipping zoom and chrome on the real
    /// instance would race the frame in flight and visibly jump the window to 1:1.</para>
    /// </remarks>
    public sealed class AnnotatedRasterExportTests
    {
        private const int ImageW = 96;
        private const int ImageH = 64;

        /// <summary>EXIF's UserComment tag, in the Exif sub-IFD.</summary>
        private const ushort ExifUserComment = 0x9286;

        [Fact]
        public async Task WithNoOverlaysOn_ItIsTheCleanRasterPixelForPixel()
        {
            var document = await NewDocumentAsync();
            var state = NewState();

            var annotated = await ExportAnnotatedAsync(document, state);
            var clean = await ExportCleanAsync(document, state);

            annotated.Width.ShouldBe(ImageW, "the export is the IMAGE's size, not a window's");
            annotated.Height.ShouldBe(ImageH);
            annotated.Pixels.ShouldBe(clean.Pixels,
                "with nothing switched on, the annotated save must BE the clean save -- the two files "
                + "are of one picture, and an annotation is the only thing allowed to differ");
        }

        /// <summary>
        /// The plain save writes into the PNG how the picture was rendered: the program, and every display setting as JSON,
        /// the moved ones and the defaults alike.
        /// </summary>
        [Fact]
        public async Task ThePlainSaveCarriesItsRenditionInThePng()
        {
            var document = await NewColourDocumentAsync();
            var state = NewState();
            state.FinishSaturation = 1.24f;
            state.DustAmount = 0.7f;
            state.BackgroundSkyLevel = 0.09f;

            var text = (await ExportCleanAsync(document, state)).Text;

            text.ShouldContain(t => t.Keyword == "Software" && t.Text.StartsWith("TianWen "));
            var rendition = text.Where(t => t.Keyword == DisplayRasterText.RenditionKeyword).ShouldHaveSingleItem();
            using var json = System.Text.Json.JsonDocument.Parse(rendition.Text);
            var root = json.RootElement;
            root.GetProperty("stretch").GetString().ShouldBe(nameof(StretchMode.None));
            root.GetProperty("finishSaturation").GetSingle().ShouldBe(1.24f);
            root.GetProperty("dustLanes").GetSingle().ShouldBe(0.7f);
            root.GetProperty("backgroundSkyLevel").GetSingle().ShouldBe(0.09f);
            root.GetProperty("finishContrast").GetSingle().ShouldBe(0f, "a setting at its default is recorded too");
            root.TryGetProperty("stars", out _).ShouldBeFalse("no star split is shown");
        }

        /// <summary>
        /// A JPEG save carries the same rendition, as EXIF (Software, and the JSON as UserComment) and as XMP
        /// (<c>tianwen:Rendition</c>), since a JPEG has no text chunks.
        /// </summary>
        [Fact]
        public async Task AJpegSaveCarriesItsRenditionInExifAndXmp()
        {
            var document = await NewColourDocumentAsync();
            var state = NewState();
            state.FinishSaturation = 1.24f;

            var jpeg = await ExportCleanBytesAsync(document, state, DisplayRasterFormat.Jpeg, ".jpg");

            var exif = ExifReader.FromJpeg(jpeg).ShouldNotBeNull("the JPEG must carry an EXIF segment");
            exif.Software.ShouldNotBeNull().ShouldStartWith("TianWen ");
            var comment = exif.RawTags[ExifUserComment].Bytes;
            Encoding.ASCII.GetString(comment, 0, 8).ShouldBe("ASCII\0\0\0");
            using (var json = JsonDocument.Parse(comment.AsMemory(8)))
            {
                json.RootElement.GetProperty("finishSaturation").GetSingle().ShouldBe(1.24f);
            }

            var start = jpeg.AsSpan().IndexOf("<x:xmpmeta"u8);
            var end = jpeg.AsSpan().IndexOf("</x:xmpmeta>"u8);
            start.ShouldBeGreaterThanOrEqualTo(0, "the JPEG must carry an XMP packet");
            var packet = XDocument.Parse(Encoding.UTF8.GetString(jpeg, start, end + "</x:xmpmeta>".Length - start));
            var rendition = packet.Descendants().Attributes(XName.Get("Rendition", DisplayRasterText.XmpNamespaceUri))
                .ShouldHaveSingleItem().Value;
            using (var json = JsonDocument.Parse(rendition))
            {
                json.RootElement.GetProperty("finishSaturation").GetSingle().ShouldBe(1.24f);
            }
        }

        /// <summary>
        /// An enhanced frame's star split and the Tone finish reach the plain save as they reach the screen and the
        /// annotated save (2026-10-23: the plain save of the enhanced Sculptor in Luma came out pale, the recombined frame
        /// through the picture's curve with no finish, while the screen showed the split and the saturation).
        /// </summary>
        [Fact]
        public async Task AStarSplitAndTheFinishReachThePlainSaveAsTheyReachTheScreen()
        {
            var document = await NewColourDocumentAsync();
            var stars = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                stars[c] = new float[ImageH, ImageW];
                stars[c][20, 30] = 0.02f * (c + 1);
                stars[c][40, 70] = 0.01f * (3 - c);
            }
            document.AttachStars(new Image(stars, BitDepth.Float32, 1f, 0f, 0f, document.UnstretchedImage.ImageMeta));

            var state = NewState();
            state.StretchMode = StretchMode.Luma;
            state.FinishSaturation = 1.8f;
            state.FinishContrast = 0.4f;
            state.StarStretch = 120f;

            var annotated = await ExportAnnotatedAsync(document, state);
            var clean = await ExportCleanAsync(document, state);
            clean.Pixels.ShouldBe(annotated.Pixels, "the plain save is not the picture on screen");

            // And the split and the finish are IN it: without them the same save is a different picture.
            var bare = NewState();
            bare.StretchMode = StretchMode.Luma;
            var withoutFinish = await ExportCleanAsync(document, bare);
            withoutFinish.Pixels.ShouldNotBe(clean.Pixels, "the finish and the star dials changed nothing in the plain save");
        }

        [Fact]
        public async Task TheStarOverlayReachesTheFile()
        {
            var document = await NewDocumentAsync();
            document.RecordStars(new StarList(
            [
                new ImagedStar(HFD: 8f, StarFWHM: 8f, SNR: 100f, Flux: 1000f,
                    XCentroid: 48f, YCentroid: 32f, Ellipticity: 0f),
            ]));

            var plain = NewState();
            var withStars = NewState();
            withStars.ShowStarOverlay = true;

            var before = await ExportAnnotatedAsync(document, plain);
            var after = await ExportAnnotatedAsync(document, withStars);

            after.Pixels.ShouldNotBe(before.Pixels, "the star marker never reached the file");

            // And it landed ON the star rather than somewhere else: every changed pixel is inside the
            // marker's own box. A marker drawn at the wrong scale or the wrong origin still changes
            // pixels, so "it differs" on its own would pass a transposed overlay.
            var (minX, minY, maxX, maxY) = ChangedBounds(before, after);
            minX.ShouldBeGreaterThanOrEqualTo(48 - 12);
            maxX.ShouldBeLessThanOrEqualTo(48 + 12);
            minY.ShouldBeGreaterThanOrEqualTo(32 - 12);
            maxY.ShouldBeLessThanOrEqualTo(32 + 12);
        }

        [Fact]
        public async Task TheLiveStateIsNotTouched()
        {
            var document = await NewDocumentAsync();
            var state = NewState();
            state.Zoom = 3.5f;
            state.PanOffset = (17f, 23f);
            state.ShowInfoPanel = true;
            state.ShowFileList = true;
            state.HideChrome = false;

            await ExportAnnotatedAsync(document, state);

            // The export renders at 1:1 with no chrome. If it did that by mutating this instance, the
            // window would jump -- and on a background thread it would race the frame in flight.
            state.Zoom.ShouldBe(3.5f);
            state.PanOffset.ShouldBe((17f, 23f));
            state.ShowInfoPanel.ShouldBeTrue();
            state.ShowFileList.ShouldBeTrue();
            state.HideChrome.ShouldBeFalse();
        }

        /// <summary>
        /// A view crop reaches the annotated file too, and every annotation stays exactly where it was.
        /// </summary>
        /// <remarks>
        /// This path crops the finished RASTER rather than the pixels going in, and the parity half is
        /// what says so. Annotations are placed through the document's WCS in FULL-frame coordinates, so
        /// an implementation that cropped the input instead would shift every marker by the crop's
        /// origin while the sky it points at stayed put: the file would still be the right SIZE, and
        /// every label would be in the wrong place.
        /// </remarks>
        [Fact]
        public async Task TheAnnotatedCropIsASubRectangleWithTheAnnotationsUnmoved()
        {
            var document = await NewDocumentAsync();
            var state = NewState();

            var full = await ExportAnnotatedAsync(document, state);

            // Asymmetric on both axes, so a transposed crop and an origin-ignoring one are different
            // failures rather than the same one.
            var region = new PixelRect(3, 2, full.Width - 7, full.Height - 5);
            state.DisplayCrop = region;
            var cropped = await ExportAnnotatedAsync(document, state);

            cropped.Width.ShouldBe(region.Width);
            cropped.Height.ShouldBe(region.Height);

            var samples = SamplesPerPixel(full);
            SamplesPerPixel(cropped).ShouldBe(samples);

            for (var y = 0; y < region.Height; y++)
            {
                for (var x = 0; x < region.Width; x++)
                {
                    for (var c = 0; c < samples; c++)
                    {
                        var from = ((((y + region.Y) * full.Width) + x + region.X) * samples) + c;
                        var to = (((y * region.Width) + x) * samples) + c;
                        cropped.Pixels[to].ShouldBe(full.Pixels[from],
                            $"pixel ({x},{y}) sample {c} moved, so an annotation did not stay put");
                    }
                }
            }
        }

        private static (int MinX, int MinY, int MaxX, int MaxY) ChangedBounds(PngImage a, PngImage b)
        {
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            var stride = a.Width * SamplesPerPixel(a);
            for (var y = 0; y < a.Height; y++)
            {
                for (var x = 0; x < a.Width; x++)
                {
                    var at = (y * stride) + (x * SamplesPerPixel(a));
                    if (a.Pixels[at] == b.Pixels[at]
                        && a.Pixels[at + 1] == b.Pixels[at + 1]
                        && a.Pixels[at + 2] == b.Pixels[at + 2])
                    {
                        continue;
                    }

                    minX = Math.Min(minX, x);
                    minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x);
                    maxY = Math.Max(maxY, y);
                }
            }

            minX.ShouldNotBe(int.MaxValue, "nothing changed at all");
            return (minX, minY, maxX, maxY);
        }

        private static int SamplesPerPixel(PngImage png) => png.ColorType switch
        {
            6 => 4,
            2 => 3,
            _ => 1,
        };

        internal static async Task<PngImage> ExportAnnotatedAsync(AstroImageDocument document, ViewerState state,
            DotNext.Threading.AsyncLazy<ICelestialObjectDB>? catalogue = null)
        {
            var path = Path.Combine(Path.GetTempPath(), $"annotated-{Guid.NewGuid():N}.png");
            try
            {
                await AnnotatedRasterExport.WriteAsync(document, state, path, AnnotatedRasterFormat.Png, catalogue,
                    cancellationToken: TestContext.Current.CancellationToken);
                return PngReader.Decode(await File.ReadAllBytesAsync(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        /// <summary>
        /// The clean raster through the path the Save button takes, so the comparison above is against
        /// what the viewer actually writes rather than against a second render written here.
        /// </summary>
        private static async Task<PngImage> ExportCleanAsync(AstroImageDocument document, ViewerState state)
        {
            var path = Path.Combine(Path.GetTempPath(), $"clean-{Guid.NewGuid():N}.png");
            try
            {
                await ViewerController.WriteDisplayedRasterAsync(document, state, path, DisplayRasterFormat.Png8,
                    TestContext.Current.CancellationToken);

                return PngReader.Decode(await File.ReadAllBytesAsync(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static async Task<byte[]> ExportCleanBytesAsync(
            AstroImageDocument document, ViewerState state, DisplayRasterFormat format, string extension)
        {
            var path = Path.Combine(Path.GetTempPath(), $"clean-{Guid.NewGuid():N}{extension}");
            try
            {
                await ViewerController.WriteDisplayedRasterAsync(document, state, path, format,
                    TestContext.Current.CancellationToken);

                return await File.ReadAllBytesAsync(path);
            }
            finally
            {
                File.Delete(path);
            }
        }

        internal static ViewerState NewState() => new ViewerState
        {
            StretchMode = StretchMode.None,
            ShowGrid = false,
            ShowOverlays = false,
            ShowStarOverlay = false,
        };

        private static async Task<AstroImageDocument> NewColourDocumentAsync()
        {
            var planes = new float[3][,];
            for (var c = 0; c < 3; c++)
            {
                planes[c] = new float[ImageH, ImageW];
                for (var y = 0; y < ImageH; y++)
                {
                    for (var x = 0; x < ImageW; x++)
                    {
                        // A sky with a gradient and a colourful blob, so a saturation and a contrast have something to move.
                        var blob = MathF.Exp(-(((x - 48) * (x - 48)) + ((y - 32) * (y - 32))) / 200f);
                        planes[c][y, x] = 0.01f + (y * 0.0001f) + (x * 0.00005f) + (blob * 0.05f * (1f + (0.4f * (c - 1))));
                    }
                }
            }

            return await AstroImageDocument.AdoptImageAsync(
                new Image(planes, BitDepth.Float32, 1f, 0f, 0f,
                    new ImageMeta("synth", DateTimeOffset.UnixEpoch, TimeSpan.Zero, FrameType.Light, "",
                        0f, 0f, -1, FocuserPositions.None, Filter.None, 1, 1, float.NaN, SensorType.Color, 0, 0,
                        RowOrder.TopDown, float.NaN, float.NaN)),
                DebayerAlgorithm.None);
        }

        internal static async Task<AstroImageDocument> NewDocumentAsync()
        {
            var plane = new float[ImageH, ImageW];
            for (var y = 0; y < ImageH; y++)
            {
                for (var x = 0; x < ImageW; x++)
                {
                    // Two axes, so a transposed or mirrored render is a different picture rather than
                    // an equal one.
                    plane[y, x] = 1000f + (y * 37) + (x * 7);
                }
            }

            return await AstroImageDocument.AdoptImageAsync(
                new Image([plane], BitDepth.Int16, 65535f, 0f, 0f,
                    new ImageMeta("synth", DateTimeOffset.UnixEpoch, TimeSpan.Zero, FrameType.Light, "",
                        0f, 0f, -1, FocuserPositions.None, Filter.None, 1, 1, float.NaN, SensorType.Monochrome, 0, 0,
                        RowOrder.TopDown, float.NaN, float.NaN)),
                DebayerAlgorithm.None);
        }
    }

    /// <summary>What the theme does to a saved file: nothing. Apart from <see cref="AnnotatedRasterExportTests"/>, because it switches the theme of the whole process.</summary>
    [Collection(ThemeCollection.Name)]
    public sealed class AnnotatedRasterExportThemeTests
    {
        /// <summary>The same for the other marks over a photo: the objects with their names, and the coordinate grid's labels.</summary>
        [Fact]
        public async Task AFileSavedAtNightHasTheObjectsAndGridLabelsOfTheDay()
        {
            const int width = 600, height = 400;
            const double scaleDeg = 2.0 / 3600.0;
            var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
            db.TryLookupByIndex(CatalogIndex.NGC5194, out var galaxy).ShouldBeTrue();
            var catalogue = new DotNext.Threading.AsyncLazy<ICelestialObjectDB>(db);
            var wcs = new WCS(galaxy.RA, galaxy.Dec)
            {
                CRPix1 = width / 2.0,
                CRPix2 = height / 2.0,
                CD1_1 = -scaleDeg,
                CD1_2 = 0.0,
                CD2_1 = 0.0,
                CD2_2 = -scaleDeg,
            };
            var document = await AstroImageDocument.AdoptImageAsync(
                new Image([new float[height, width]], BitDepth.Int16, 65535f, 0f, 0f,
                    new ImageMeta("synth", DateTimeOffset.UnixEpoch, TimeSpan.Zero, FrameType.Light, "",
                        0f, 0f, -1, FocuserPositions.None, Filter.None, 1, 1, float.NaN, SensorType.Monochrome, 0, 0,
                        RowOrder.TopDown, float.NaN, float.NaN)),
                DebayerAlgorithm.None, wcs, filePath: "synthetic.fits", cancellationToken: TestContext.Current.CancellationToken);

            var state = AnnotatedRasterExportTests.NewState();
            Task<PngImage> ExportAsync() => AnnotatedRasterExportTests.ExportAnnotatedAsync(document, state, catalogue);
            var bare = await ExportAsync();
            state.ShowGrid = true;
            var gridOnly = await ExportAsync();
            gridOnly.Pixels.AsSpan().SequenceEqual(bare.Pixels).ShouldBeFalse("the grid's labels are in the file");
            state.ShowGrid = false;
            state.ShowOverlays = true;
            (await ExportAsync()).Pixels.AsSpan().SequenceEqual(bare.Pixels).ShouldBeFalse("the galaxy's marker and name are in the file");

            state.ShowGrid = true;
            var byDay = await ExportAsync();
            try
            {
                GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
                (await ExportAsync()).Pixels.AsSpan().SequenceEqual(byDay.Pixels).ShouldBeTrue("the file has the window's night colours in it");
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        /// <summary>
        /// A picture saved at the mount, with the window in Night, is the one the same press saves on a desk: a file is looked at anywhere. The marks in the window
        /// do take the night's colours, and the file is drawn by the same code.
        /// </summary>
        [Fact]
        public async Task AFileSavedAtNightHasTheMarksOfTheDay()
        {
            var document = await AnnotatedRasterExportTests.NewDocumentAsync();
            document.RecordStars(new StarList(
            [
                new ImagedStar(HFD: 8f, StarFWHM: 8f, SNR: 100f, Flux: 1000f, XCentroid: 48f, YCentroid: 32f, Ellipticity: 0f),
            ]));
            var state = AnnotatedRasterExportTests.NewState();
            var bare = await AnnotatedRasterExportTests.ExportAnnotatedAsync(document, state);
            state.ShowStarOverlay = true;

            var byDay = await AnnotatedRasterExportTests.ExportAnnotatedAsync(document, state);
            byDay.Pixels.AsSpan().SequenceEqual(bare.Pixels).ShouldBeFalse("the star's ring is in the file, or nothing below is being compared");
            try
            {
                GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
                var atNight = await AnnotatedRasterExportTests.ExportAnnotatedAsync(document, state);
                atNight.Pixels.AsSpan().SequenceEqual(byDay.Pixels).ShouldBeTrue("the file has the window's night colours in it");
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }
    }
}
