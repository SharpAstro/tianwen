using System;
using System.Globalization;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// The info panel must report what the camera was SET to, and must say nothing where it does not
    /// know.
    /// </summary>
    /// <remarks>
    /// <para>Gain and offset were parsed into <see cref="ImageMeta"/> and written back out to FITS long
    /// before they were ever drawn, so the panel simply omitted two of the three capture settings while
    /// showing the third (exposure). That is the gap these tests pin.</para>
    /// <para>The suppression half matters as much as the presence half: all three fields carry -1 as
    /// their "unknown" sentinel, so a row that formats unconditionally reads <c>Gain: -1</c>, which
    /// looks like a real value read from a real header. A file that knows nothing must produce no row
    /// at all.</para>
    /// </remarks>
    [Collection("UI")]
    public class InfoPanelMetadataTests
    {
        private const int Width = 4;
        private const int Height = 3;

        [Fact]
        public async Task AnAstroCameraFrameReportsGainAndOffset()
        {
            var document = await NewDocumentAsync(Meta() with { Gain = 120, Offset = 30 });

            var lines = InfoPanelData.GetMetadataLines(document);

            lines.ShouldContain("Gain: 120");
            lines.ShouldContain("Offset: 30");
        }

        [Fact]
        public async Task TheCaptureSettingsSitTogether()
        {
            var document = await NewDocumentAsync(
                Meta() with { ExposureDuration = TimeSpan.FromSeconds(30), Gain = 100, Offset = 10 });

            var lines = InfoPanelData.GetMetadataLines(document);

            // Order is the point: exposure, then what the camera was set to, before the optics rows.
            var exposure = lines.IndexOf("Exposure: 30.0s");
            var gain = lines.IndexOf("Gain: 100");
            var offset = lines.IndexOf("Offset: 10");
            exposure.ShouldBeGreaterThanOrEqualTo(0);
            gain.ShouldBe(exposure + 1);
            offset.ShouldBe(gain + 1);
        }

        /// <summary>
        /// APTDIA was parsed and written back long before it was drawn, as gain and offset were. With the focal length
        /// it reads as the focal ratio too; alone, as the aperture; unknown, as nothing.
        /// </summary>
        [Theory]
        [InlineData(530, 106, "Aperture: 106mm (f/5.0)")]
        [InlineData(-1, 106, "Aperture: 106mm")]
        [InlineData(530, -1, null)]
        public async Task TheApertureIsReportedWithItsFocalRatio(int focalLength, int aperture, string? expected)
        {
            var document = await NewDocumentAsync(Meta() with { FocalLength = focalLength, Aperture = aperture });

            var lines = InfoPanelData.GetMetadataLines(document);

            if (expected is null)
            {
                lines.ShouldNotContain(line => line.StartsWith("Aperture:"));
            }
            else
            {
                lines.ShouldContain(expected);
            }
        }

        [Fact]
        public async Task AnUnknownGainOrOffsetProducesNoRowAtAll()
        {
            // The default ImageMeta sentinels, i.e. a file whose header carried neither card.
            var document = await NewDocumentAsync(Meta());

            var lines = InfoPanelData.GetMetadataLines(document);

            lines.ShouldNotContain(l => l.StartsWith("Gain:", StringComparison.Ordinal));
            lines.ShouldNotContain(l => l.StartsWith("Offset:", StringComparison.Ordinal));
            lines.ShouldNotContain(l => l.StartsWith("ISO:", StringComparison.Ordinal));
            // The sentinel must never reach the screen through any row.
            lines.ShouldNotContain(l => l.Contains("-1", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ACameraRawReportsIsoInsteadOfGain()
        {
            // The raw import path populates Iso from EXIF and leaves Gain unknown; ISO 51200 is also
            // the case that rules out folding it into the short-typed Gain register.
            var document = await NewDocumentAsync(Meta() with { Iso = 51200 });

            var lines = InfoPanelData.GetMetadataLines(document);

            lines.ShouldContain("ISO: 51200");
            lines.ShouldNotContain(l => l.StartsWith("Gain:", StringComparison.Ordinal));
        }

        [Fact]
        public async Task AnUnstatedFrameTypeProducesNoRow()
        {
            // FrameType.None is the enum default, i.e. the file carried no IMAGETYP / FRAMETYP card.
            // Rendering it produced the literal "Frame: None", which reads like a frame kind.
            var document = await NewDocumentAsync(Meta() with { FrameType = FrameType.None });

            var lines = InfoPanelData.GetMetadataLines(document);

            lines.ShouldNotContain(l => l.StartsWith("Frame:", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ARealFrameTypeIsStillNamed()
        {
            var document = await NewDocumentAsync(Meta() with { FrameType = FrameType.Flat });

            var lines = InfoPanelData.GetMetadataLines(document);

            lines.ShouldContain("Frame: Flat");
        }

        [Fact]
        public async Task AnUnrecognisedFilterIsShownByItsOwnName()
        {
            // Every FITS file with a descriptive FILTER card reads as Unknown carrying that text, and
            // the panel compared against the bare Unknown instance, so it said "Filter: Unknown" over
            // an image SPCC had just calibrated through that very filter's curve.
            var document = await NewDocumentAsync(Meta() with { Filter = Filter.FromName("IDAS LPS-D3") });

            var lines = InfoPanelData.GetMetadataLines(document);

            lines.ShouldContain("Filter: IDAS LPS-D3");
        }

        /// <summary>
        /// The date the frame was taken, which the panel never said (2026-12-02): DATE-OBS in the civil time of the site its own
        /// header states, daylight saving included, under the object's name. The two instants are the owner's Sculptor nights
        /// near Melbourne: September is standard time (UTC+10), mid-October is daylight time (UTC+11), and the second crosses
        /// midnight into the next day.
        /// </summary>
        [Theory]
        [InlineData("2026-09-12T11:55:08Z", "Date: Sat 12 Sep 2026 21:55:08 site time")]
        [InlineData("2026-10-17T14:14:39Z", "Date: Sun 18 Oct 2026 01:14:39 site time")]
        public async Task TheDateIsTheSitesCivilTimeUnderTheObject(string utc, string expected)
        {
            var document = await NewDocumentAsync(Meta() with
            {
                ObjectName = "Sculptor Galaxy",
                ExposureStartTime = DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture),
                Latitude = -37.876945f,
                Longitude = 145.1775f,
            });

            var lines = InfoPanelData.GetMetadataLines(document);

            lines.IndexOf(expected).ShouldBe(lines.IndexOf("Object: Sculptor Galaxy") + 1);
        }

        [Fact]
        public async Task WithNoSiteTheDateIsUtcAndSaysSo()
        {
            var document = await NewDocumentAsync(Meta() with { ExposureStartTime = new DateTimeOffset(2026, 5, 11, 11, 22, 54, TimeSpan.Zero) });

            InfoPanelData.GetMetadataLines(document).ShouldContain("Date: Mon 11 May 2026 11:22:54 UTC");
        }

        /// <summary>A file with no DATE-OBS reads as year 1, and one that claims a time before digital capture is no time either.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(1970)]
        public async Task AFrameThatStatesNoTimeHasNoDateRow(int year)
        {
            var document = await NewDocumentAsync(Meta() with { ExposureStartTime = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero) });

            InfoPanelData.GetMetadataLines(document).ShouldNotContain(l => l.StartsWith("Date:", StringComparison.Ordinal));
        }

        private static Task<AstroImageDocument> NewDocumentAsync(ImageMeta meta)
        {
            var plane = new float[Height, Width];
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    plane[y, x] = 1000f + y * Width + x;
                }
            }

            return AstroImageDocument.AdoptImageAsync(
                new Image([plane], BitDepth.Int16, 65535f, 0f, 0f, meta),
                DebayerAlgorithm.None);
        }

        private static ImageMeta Meta()
            => new("synth", DateTimeOffset.UnixEpoch, TimeSpan.Zero, FrameType.Light, "",
                0f, 0f, -1, -1, Filter.None, 1, 1, float.NaN, SensorType.Monochrome, 0, 0,
                RowOrder.TopDown, float.NaN, float.NaN);
    }
}
