using CommunityToolkit.HighPerformance;
using nom.tam.fits;
using nom.tam.util;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using TianWen.Lib.Geometry;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging.Dataset;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    /// <summary>
    /// Bytes of one quantised band in <see cref="WriteToFitsFile(string, WCS?, IReadOnlyDictionary{string, ValueTuple{object, string}}?, FitsSampleStorage?)"/>:
    /// whole rows, quantised, swapped to big-endian and written, then reused for the next rows.
    /// </summary>
    private const int QuantiseBandBytes = 2 * 1024 * 1024;

    /// <summary>
    /// What makes a FITS file gzipped, on both ends: the reader decompresses a name ending this
    /// way and the writer compresses one. Stated once because a reader and a writer that disagree
    /// about it produce a file nothing can open.
    /// </summary>
    public const string GzipSuffix = ".gz";

    /// <summary>Whether a path names a gzipped FITS file.</summary>
    public static bool IsGzipped(string fileName)
        => fileName.EndsWith(GzipSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Opens a FITS file for reading, in the form its compression needs. Disposing the returned
    /// <see cref="Fits"/> closes the whole chain, including the file.
    /// </summary>
    /// <remarks>
    /// <para><b>A gzipped file must not be handed to FITS.Lib as a <c>BufferedFile</c>.</b> The
    /// library wraps whatever stream it is given in a <c>GZipStream</c> and then in a
    /// <c>BufferedDataStream</c>, and over a <c>BufferedFile</c> -- its own random-access reader --
    /// that combination yields an EMPTY HDU list instead of throwing. Measured on a 664-byte
    /// gzipped map: null through a <c>BufferedFile</c>, the image through a plain
    /// <c>FileStream</c>, through the string constructor, and through a <c>GZipStream</c> opened by
    /// hand. So every reader here answered "unreadable" for a compressed file, silently, for as
    /// long as the suffix has been recognised. Nothing had written one yet, which is why it went
    /// unnoticed; the coverage sidecar is the first.</para>
    /// <para>A gzip stream is forward-only in any case, so it gains nothing from a random-access
    /// reader, and a plain file keeps the one it has always used.</para>
    /// </remarks>
    public static Fits OpenFits(string fileName) => OpenFits(fileName, FrameReadAheadBytes);

    /// <summary>
    /// <see cref="OpenFits(string)"/> for a caller that reads a HEADER and nothing else: the same
    /// opener, with a read-ahead the size of a header rather than of a frame.
    /// </summary>
    /// <remarks>
    /// <para>A <c>BufferedFile</c> fills its whole buffer on the first read, so the frame-sized one
    /// read about 2 MB off the disk to parse one or two 2,880-byte blocks. Over an archive scan that
    /// is the scan's entire cost: the 2026-09-24 coverage run made 28,420 reads totalling 59.3 GB in
    /// its first 83 minutes, 2.09 MB apiece, five frames a second off a USB hard disk, and took
    /// 2 h 18 min for 46,537 headers (#307 <c>#97</c>). Measured cold on two comparable folders of
    /// 4.2 MB frames (<c>dataset coverage</c>, one never-read folder per reader): 17.5 frames a
    /// second at 2,039 KB read per frame before, 67.9 at 64 KB after. A header that outgrows the
    /// buffer is still read whole, one more fill at a time.</para>
    /// </remarks>
    public static Fits OpenFitsHeader(string fileName) => OpenFits(fileName, HeaderReadAheadBytes);

    /// <summary>Read-ahead for a caller that will read the pixels.</summary>
    internal const int FrameReadAheadBytes = 1000 * 2088;

    /// <summary>Read-ahead for a header-only read: 22 FITS blocks of 2,880 bytes. Every one of the
    /// 46,564 headers in the reference archive's four bake roots is 1 to 4 blocks (22,348 one,
    /// 24,176 two, 40 larger, all of them processed products; measured 2026-09-24), so one fill holds
    /// any of them with room to spare.</summary>
    internal const int HeaderReadAheadBytes = 1 << 16;

    private static Fits OpenFits(string fileName, int readAheadBytes)
        => IsGzipped(fileName)
            ? new Fits(new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), compressed: true)
            : new Fits(new BufferedFile(fileName, FileAccess.Read, FileShare.Read, readAheadBytes), compressed: false);

    /// <summary>
    /// Whether a FITS header's DATAMIN/DATAMAX have to be recomputed from the pixels because the
    /// file did not state a usable pair.
    /// </summary>
    /// <remarks>
    /// <para><b>This is a performance gate, and TianWen's own writer is on the good side of it.</b>
    /// <c>WriteToFitsFile</c> emits both cards for every frame it writes -- which is every captured
    /// light, flat, master and plate-solve input, since they all reach it through
    /// <c>IExternal.WriteFitsFileAsync</c> -- so reading our own files skips a full-frame min/max
    /// traversal. Third-party subs generally do not: measured on three ASI533 frames from N.I.N.A.,
    /// none carried either card. Pinned by <c>FitsDataMinMaxGateTests</c>.</para>
    /// <para>Extracted so the test asserts THIS rule rather than a second copy of it. A restated
    /// predicate would keep passing after the real one changed, which is the failure mode that makes
    /// a performance guard worthless.</para>
    /// <para>Both halves are required: a file stating only DATAMAX leaves min NaN and recalculates
    /// anyway, so writing one without the other buys nothing.</para>
    /// <para><b>A pair that passes is believed</b>, unless the caller asks for validation, in which case
    /// both pixel paths fold the planes and take the observed range when the samples leave the stated one
    /// (#804: <c>DATAMAX = 1</c> over drizzle weights up to 69). <see cref="ResolveRange"/> says why that
    /// is opt-in.</para>
    /// </remarks>
    internal static bool NeedsMinMaxRecalc(float minValue, float maxValue)
        => float.IsNaN(minValue) || minValue < 0 || float.IsNaN(maxValue)
            || maxValue is <= 0 || maxValue <= minValue;

    /// <summary>
    /// Reads a FITS file into a SELF-OWNED image (frame ownership: convention 2). Nothing is required
    /// of the caller and <see cref="Release"/> is a no-op; see the frame-ownership notes on
    /// <see cref="Image"/>, and the <c>pooled</c> overload below for the variant the
    /// caller OWNS.
    /// </summary>
    public static bool TryReadFitsFile(string fileName, [NotNullWhen(true)] out Image? image)
    {
        return TryReadFitsFile(fileName, out image, out _);
    }

    public static bool TryReadFitsFile(string fileName, [NotNullWhen(true)] out Image? image, out WCS? wcs)
    {
        return TryReadFitsFile(fileName, out image, out wcs, pooled: false);
    }

    /// <summary>
    /// Reads a FITS file, optionally renting the channel arrays from <see cref="Array2DPool{T}"/>
    /// so a bulk reader recycles them instead of handing the GC a fresh large-object array per file.
    ///
    /// <para><b>Pooling is opt-in, and the caller takes on an obligation.</b> It is the difference
    /// between frame-ownership convention 2 (self-owned, nothing required of the caller) and
    /// convention 3 (pool-owned, the caller OWNS the frame) -- see the frame-ownership notes on
    /// <see cref="Image"/>. With <paramref name="pooled"/> set, the returned image's channels carry a
    /// <see cref="ChannelBuffer"/> whose release returns the array to the pool, so
    /// <see cref="Release"/> stops being a no-op: the caller must not touch the image afterwards,
    /// exactly as for a camera frame. Every pre-existing call site passes <see langword="false"/>
    /// and is byte-for-byte unchanged -- several of them <see cref="Release"/> an image and keep
    /// reading it, which is harmless only while file loads own their arrays outright.</para>
    ///
    /// <para>Worth it only for a reader that loops over many frames: it is one full-size
    /// <c>float[,]</c> per channel per file, on the large-object heap, and for any integer BITPIX
    /// there are two live at once (FITS.Lib's typed array plus the float destination). Eight
    /// concurrent readers over 4144x2822x3 int32 frames is ~2.2 GB of churn, which is an
    /// <see cref="OutOfMemoryException"/> on a 16 GB box with other work running.</para>
    /// </summary>
    public static bool TryReadFitsFile(string fileName, [NotNullWhen(true)] out Image? image, out WCS? wcs, bool pooled)
    {
        return TryReadFitsFile(fileName, out image, out wcs, pooled, validateRange: false);
    }

    /// <summary>
    /// <see cref="TryReadFitsFile(string, out Image?, out WCS?, bool)"/>, and with
    /// <paramref name="validateRange"/> the file's stated <c>DATAMIN</c> / <c>DATAMAX</c> is checked against
    /// the samples rather than believed (<see cref="ResolveRange"/>: a full pass over the planes).
    /// </summary>
    public static bool TryReadFitsFile(string fileName, [NotNullWhen(true)] out Image? image, out WCS? wcs, bool pooled, bool validateRange)
    {
        // A TryX that throws is not a TryX, and this one threw while both its siblings did not:
        // TryReadFitsHeader (just below) has caught since it was written and TryReadTiff wraps its
        // whole body. Only the full-image path was bare, so a file the header scanner would merely
        // SKIP took the viewer's load task down with it -- and silently, because that load runs in a
        // Task.Run, where an escaping exception becomes an unobserved fault rather than a crash.
        //
        // This catch is a QUARANTINE BOUNDARY around FITS.Lib, not general practice. Our own code
        // should never be the thing throwing a NullReferenceException, and where it does the answer is
        // to fix it rather than to swallow it. FITS.Lib is the exception: it is a mechanical port of a
        // Java library whose error handling predates us and does not translate. The bug found here is
        // the shape of the whole class -- BasicHDU.ObservationDate caught a parse failure, assigned
        // null, then cast that null to DateTime, so the handler written to tolerate a bad date WAS the
        // crash. Fixed in FITS.Lib 5.0.401, and there is no reason to believe it was the only one.
        //
        // So the boundary deliberately catches everything, including the NRE class that a narrower
        // filter would let through. Nothing is hidden by it: the caller learns the file is unreadable
        // and ViewerController logs whatever escaped with its stack, which is how the next one gets
        // found and fixed upstream instead of vanishing.
        try
        {
            // A plain file is read by FITS.Lib's FitsReader, straight into the float planes; a gzipped
            // one, a tile-compressed one and any layout the reader declines go through the HDU reader
            // exactly as before. The two agree bit for bit (TryReadThroughFitsReader says how).
            if (!IsGzipped(fileName) && TryReadThroughFitsReader(fileName, out image, out wcs, pooled, validateRange))
            {
                return true;
            }

            using var fitsFile = OpenFits(fileName);
            return TryReadFitsFile(fitsFile, out image, out wcs, pooled, validateRange);
        }
        catch (Exception)
        {
            image = null;
            wcs = null;
            return false;
        }
    }

    /// <summary>
    /// Reads a plain FITS file through FITS.Lib's <see cref="FitsReader"/>: each plane straight from the
    /// file into its float plane, a band at a time. False when the reader declines the file (not FITS,
    /// tile-compressed, no image holding a sample, data cut short) or the image is one the conversion in
    /// <see cref="TryReadFitsFile(Fits, out Image?, out WCS?, bool)"/> does not take (NAXIS other than 2
    /// or 3, BITPIX 64 or -64); the caller then reads it through that path, which decides.
    /// </summary>
    /// <remarks>
    /// <para><b>Why.</b> The HDU reader allocates the whole frame again as FITS.Lib's typed array, plus a
    /// read-ahead buffer, before a sample is converted. Measured on a 26 MP 16-bit sub TianWen wrote
    /// (win-arm64, Release, from the page cache): pooled, 39.5 ms and 54.3 MB through the HDU reader
    /// against 10.5 ms and 56 KB through this; unpooled, 73.0 ms and 158.7 MB against 24.3 ms and the
    /// plane itself. From disk, pooled, 75 against 62 ms. The whole table, and why the reader does
    /// positional reads rather than map the file: <c>docs/plans/frame-path-allocations.md</c> P5.</para>
    /// <para><b>The same image, bit for bit.</b> The reader walks to the same HDU, the first image holding
    /// a sample (see <see cref="FitsHduExtensions"/>), and its header-only HDU is what the metadata parse
    /// below reads. It converts a sample as <c>ConvertChannel</c> does, <c>bscale * stored + bzero</c> in
    /// single precision, multiplied then added, and copies a float plane with no scaling unchanged, which
    /// is what adopting FITS.Lib's own float array amounted to. Pinned over every BITPIX, scaling and
    /// layout by <c>FitsReadPathParityTests</c>.</para>
    /// </remarks>
    internal static bool TryReadThroughFitsReader(string fileName, [NotNullWhen(true)] out Image? image, out WCS? wcs, bool pooled, bool validateRange = false)
    {
        image = null;
        wcs = null;
        if (!TryOpenPlain(fileName, out var reader, out var bitDepth))
        {
            return false;
        }

        using (reader)
        {
            var hdu = reader.Hdu;
            var (channelCount, height, width) = (reader.Planes, reader.Height, reader.Width);

            // The pedestal, metadata and range exactly as TryReadFitsFile(Fits) reads them.
            var pedestal = hdu.Header.GetFloatValue("PEDESTAL", hdu.Header.GetFloatValue("AD-PED", 0f));
            var imageMeta = ParseImageMetaFromHeader(hdu, channelCount);
            var minValue = (float)hdu.MinimumValue;
            var maxValue = (float)hdu.MaximumValue;

            var planes = new float[channelCount][,];
            var rented = pooled ? new bool[channelCount] : null;
            try
            {
                for (var c = 0; c < channelCount; c++)
                {
                    // A rented array arrives dirty; ReadPlane writes every sample of it.
                    planes[c] = pooled ? Array2DPool<float>.Rent(height, width) : new float[height, width];
                    if (rented is not null)
                    {
                        rented[c] = true;
                    }

                    reader.ReadPlane(c, MemoryMarshal.CreateSpan(ref planes[c][0, 0], planes[c].Length));
                }
            }
            catch
            {
                ReturnRented(planes, rented);
                throw;
            }

            // The same rule as the HDU path's, in one place.
            (minValue, maxValue) = ResolveRange(planes, minValue, maxValue, validateRange);

            image = rented is null
                ? new Image(planes, bitDepth, maxValue, minValue, pedestal, imageMeta)
                : OfRented(planes, bitDepth, maxValue, minValue, pedestal, imageMeta);
            wcs = WCS.FromHeader(hdu.Header);
            return true;
        }
    }

    /// <summary>
    /// Opens a plain FITS file whose picture <see cref="FitsReader"/> reads as the HDU path does: samples of a type it takes, in two or three axes. False for any
    /// other, which is the HDU path's to read.
    /// </summary>
    private static bool TryOpenPlain(string fileName, [NotNullWhen(true)] out FitsReader? reader, out BitDepth bitDepth)
    {
        bitDepth = default;
        if (!FitsReader.TryOpen(fileName, out reader))
        {
            return false;
        }

        // The layout the HDU path derives from the same axes (C order, NAXIS1 last), checked
        // against the reader's own so the two can never be reading different shapes.
        if (reader.BitPix is 8 or 16 or 32 or -32
            && BitDepth.FromValue(reader.Hdu.BitPix) is { } known
            && reader.Hdu.Axes is { Length: 2 or 3 } axes
            && (axes.Length == 2 ? (1, axes[0], axes[1]) : (axes[0], axes[1], axes[2])) == (reader.Planes, reader.Height, reader.Width))
        {
            bitDepth = known;
            return true;
        }

        reader.Dispose();
        reader = null;
        return false;
    }

    /// <summary>
    /// The picture of a plain FITS file made small by the means of blocks (<see cref="Downsample"/>) until neither side is longer than <paramref name="longSide"/>, for a look at it
    /// where nobody needs its pixels. It reads one colour after the other through one rented plane, so it never holds the whole picture. False for a file that
    /// <see cref="TryReadThroughFitsReader"/> does not take either.
    /// </summary>
    internal static bool TryReadSmall(string fileName, int longSide, [NotNullWhen(true)] out Image? small)
    {
        small = null;
        if (!TryOpenPlain(fileName, out var reader, out var bitDepth))
        {
            return false;
        }

        using (reader)
        {
            var hdu = reader.Hdu;
            var meta = ParseImageMetaFromHeader(hdu, reader.Planes);
            var factor = Math.Max(1, (Math.Max(reader.Width, reader.Height) + longSide - 1) / longSide);
            var planes = new float[reader.Planes][,];
            var (least, most) = (float.PositiveInfinity, float.NegativeInfinity);
            var plane = Array2DPool<float>.Rent(reader.Height, reader.Width);
            try
            {
                for (var c = 0; c < planes.Length; c++)
                {
                    reader.ReadPlane(c, MemoryMarshal.CreateSpan(ref plane[0, 0], plane.Length));
                    var (min, max) = ResolveRange([plane], (float)hdu.MinimumValue, (float)hdu.MaximumValue, validateRange: false);
                    (least, most) = (MathF.Min(least, min), MathF.Max(most, max));
                    planes[c] = factor == 1 ? plane.Copy() : new Image([plane], bitDepth, max, min, 0f, meta).Downsample(factor).GetChannelArray(0);
                }
            }
            finally
            {
                Array2DPool<float>.Return(plane);
            }

            // The range is the file's, as it is of a picture that is made small in memory: what its pixels are measured in goes by it.
            small = new Image(planes, bitDepth, most, least, hdu.Header.GetFloatValue("PEDESTAL", hdu.Header.GetFloatValue("AD-PED", 0f)), meta);
            return true;
        }
    }

    /// <summary>
    /// Reads only the FITS header for <paramref name="fileName"/>, skipping the pixel
    /// data block via <c>Fits.ReadHDUHeaderOnly</c>. Returns a header-only handle
    /// suitable for folder enumeration / frame manifests where pixel data isn't
    /// needed yet. Compared to <see cref="TryReadFitsFile(string, out Image?)"/>
    /// this avoids the per-file pixel allocation + read: 36 MB → ~3 KB per
    /// 3008² float32 frame, ~4 s saved on a 100-frame folder scan.
    /// </summary>
    /// <remarks>
    /// <para><b>This is a second ENTRY POINT, not a second parser.</b> It and
    /// <see cref="TryReadFitsFile(Fits, out Image?, out WCS?)"/> both call
    /// <c>ParseImageMetaFromHeader</c>, and a card added to one is therefore present in the other by
    /// construction. They used to keep their own copies -- this remark used to say "keep in sync" --
    /// and they drifted: one dropped <c>PIXSCALE</c>, and an <c>EXPOSURE</c> fallback read
    /// <c>{ EXPTIME, EXPTIME, 0 }</c>, so a frame carrying only that card was a zero-second exposure
    /// and <c>MasterGroupKey</c> picked its dark by it. Pinned since by
    /// <c>FitsPixelScaleTests.TheTwoReadPathsAgreeOnEveryMetadataField</c>.</para>
    /// <para>What differs is only whether the pixel block is read, which is the whole point: the
    /// folder scans, the calibration matcher and the dataset exporters group thousands of frames by
    /// header alone.</para>
    /// </remarks>
    public static bool TryReadFitsHeader(string fileName, [NotNullWhen(true)] out Calibration.FrameInfo? frameInfo)
        => TryReadFitsHeader(fileName, out frameInfo, out _);

    /// <summary>
    /// As <see cref="TryReadFitsHeader(string, out Calibration.FrameInfo?)"/>, also reporting whether
    /// the header is replayable from memory (<see cref="TryReadFitsHeaderFromBytes"/>): the image in the
    /// PRIMARY HDU of an uncompressed file. Zero for anything else (a gzipped file, a tile-compressed or
    /// extension image), which the header index then never caches.
    /// </summary>
    /// <param name="replayableHeaderBytes">For a replayable header, the size of the PARSED header. That
    /// is the header's length in the file unless the parser merged repeated cards, which takes whole
    /// blocks off it (#1529): the bytes to replay are the file's, through its END card
    /// (<see cref="Calibration.FitsHeaderBlocks.ReadThroughEnd"/>), and this is where that read starts
    /// looking.</param>
    internal static bool TryReadFitsHeader(
        string fileName, [NotNullWhen(true)] out Calibration.FrameInfo? frameInfo, out int replayableHeaderBytes)
    {
        replayableHeaderBytes = 0;
        // Resilient header read over an UNTRUSTED archive: a malformed / truncated / locked FITS,
        // or a header FITS.Lib itself can't parse, must be SKIPPED (return false), never fatal -- a
        // single bad file cannot abort a 20k-frame archive scan. The known offender is
        // BasicHDU.ObservationDate, which NREs by unboxing a null DateTime when DATE-OBS is missing
        // or unparseable (FitsDate throws -> result stays null -> (DateTime)null); such frames
        // (focusing junk, SharpCap captures, non-standard exports) are not usable session frames
        // anyway. Honour the TryX contract rather than propagate.
        try
        {
            using var fitsFile = OpenFitsHeader(fileName);
            if (!TryParseFrameInfo(fitsFile, fileName, out frameInfo, out var hdu))
            {
                return false;
            }

            if (!IsGzipped(fileName)
                && !fileName.EndsWith(".fz", StringComparison.OrdinalIgnoreCase)
                && hdu.Header.ContainsKey("SIMPLE"))
            {
                replayableHeaderBytes = checked((int)hdu.Header.Size);
            }
            return true;
        }
        catch (Exception)
        {
            frameInfo = null;
            return false;
        }
    }

    /// <summary>
    /// Parses a header held in memory: the first bytes of <paramref name="fileName"/>, as
    /// <see cref="TryReadFitsHeader(string, out Calibration.FrameInfo?, out int)"/> reported them
    /// replayable. The same parse as the file read, so a cached header answers what the file would.
    /// </summary>
    internal static bool TryReadFitsHeaderFromBytes(
        string fileName, byte[] header, [NotNullWhen(true)] out Calibration.FrameInfo? frameInfo)
    {
        // Bytes with no END card are not a header and are never handed to the parser: a cached header is whole
        // by construction (FitsHeaderBlocks.ReadThroughEnd), so such bytes are a damaged index, and until
        // FITS.Lib#11 (a 6.4 patch) FITS.Lib read a header that ended before its END for ever (#1529). The index
        // refuses such an entry itself (FitsHeaderIndex.TryGet); this is the same answer for any other caller.
        if (!Calibration.FitsHeaderBlocks.HoldsEnd(header))
        {
            frameInfo = null;
            return false;
        }

        try
        {
            using var fits = new Fits(new MemoryStream(header, writable: false), compressed: false);
            return TryParseFrameInfo(fits, fileName, out frameInfo, out _);
        }
        catch (Exception)
        {
            frameInfo = null;
            return false;
        }
    }

    /// <summary>The one header-to-<see cref="Calibration.FrameInfo"/> parse, for a file and for bytes.</summary>
    private static bool TryParseFrameInfo(
        Fits fitsFile, string fileName,
        [NotNullWhen(true)] out Calibration.FrameInfo? frameInfo, [NotNullWhen(true)] out BasicHDU? imageHdu)
    {
        frameInfo = null;
        imageHdu = null;
        var hdu = fitsFile.ReadFirstImageHduHeaderOnly();
        if (hdu?.Axes?.Length is not { } axisLength
            || hdu.Data is not ImageData
            || !(BitDepth.FromValue(hdu.BitPix) is { } bitDepth))
        {
            return false;
        }

        int height, width, channelCount;
        switch (axisLength)
        {
            case 2:
                height = hdu.Axes[0];
                width = hdu.Axes[1];
                channelCount = 1;
                break;
            case 3:
                channelCount = hdu.Axes[0];
                height = hdu.Axes[1];
                width = hdu.Axes[2];
                break;
            default:
                return false;
        }

        var imageMeta = ParseImageMetaFromHeader(hdu, channelCount);
        var stackedFrameCount = ReadStackedFrameCount(hdu.Header);
        frameInfo = new Calibration.FrameInfo(fileName, width, height, channelCount, bitDepth, imageMeta, stackedFrameCount)
        {
            IsLiveStack = ReadIsLiveStack(hdu.Header, imageMeta.ExposureDuration),
        };
        imageHdu = hdu;
        return true;
    }

    // Pointing intent for the master / re-solve hint. Captures the INTENDED
    // target -- sexagesimal OBJCTRA/OBJCTDEC, falling back to decimal RA/DEC
    // degrees (NINA writes both; neither throws) -- NOT the solved WCS centre
    // (CRVAL, which WCS.FromHeader handles separately). Mirrors WCS.FromHeader's
    // OBJCTRA/OBJCTDEC -> RA/DEC fallback order (see the reasoning there: RA/DEC
    // is the position the mount REPORTED and is only as good as its sync) so a
    // master written WITHOUT an embedded WCS still carries the coordinates needed
    // to (re-)plate-solve it, and so the two parse sites cannot answer differently.
    private static (double RaHours, double DecDeg) ParseTargetCoords(Header header)
    {
        // OBJCTRA "HH MM SS", OBJCTDEC "+DD MM SS" (space-separated).
        var objctRa = header.GetStringValue("OBJCTRA");
        var objctDec = header.GetStringValue("OBJCTDEC");
        if (!string.IsNullOrWhiteSpace(objctRa) && !string.IsNullOrWhiteSpace(objctDec))
        {
            var hours = CoordinateUtils.HMSToHours(objctRa.Replace(' ', ':'));
            var deg = CoordinateUtils.DMSToDegree(objctDec.Replace(' ', ':'));
            if (!double.IsNaN(hours) && !double.IsNaN(deg))
            {
                return (hours, deg);
            }
        }

        // Only reached when OBJCTRA/OBJCTDEC are absent or unparseable.
        var raDeg = header.GetDoubleValue("RA", double.NaN);
        var decDeg = header.GetDoubleValue("DEC", double.NaN);
        if (!double.IsNaN(raDeg) && !double.IsNaN(decDeg))
        {
            return (raDeg / 15.0, decDeg);
        }

        return (double.NaN, double.NaN);
    }

    /// <summary>Interprets the string form of the CFAIMAGE card, which capture/processing tools write
    /// inconsistently: N.I.N.A. omits it, some tools write a quoted <c>'T'</c>/<c>'F'</c>, and Astro
    /// Pixel Processor writes the Bayer PATTERN string (e.g. <c>'RGGB'</c>); reading that as a boolean
    /// yields <c>false</c> and wrongly forces <see cref="SensorType.Monochrome"/>, which drops an
    /// otherwise-matching Bayer master from calibration selection. A KNOWN pattern string therefore
    /// means the frame IS a CFA image; any other non-boolean token ("NONE", a corrupted card, a future
    /// sentinel) keeps the old GetBooleanValue-era safe default of NOT-CFA rather than guessing.
    /// Absent/empty → <c>null</c> (defer to BAYERPAT / COLORTYP).</summary>
    internal static bool? ParseCfaImageFlag(string? cfaImage)
    {
        if (string.IsNullOrWhiteSpace(cfaImage)) return null;
        var v = cfaImage.Trim();
        if (bool.TryParse(v, out var parsed)) return parsed;   // "True" / "False"
        if (v is "T" or "t" or "1") return true;
        if (v is "F" or "f" or "0") return false;
        return SensorType.IsKnownBayerPattern(v);              // "RGGB" => CFA; anything else => not
    }

    /// <summary>Reads the CFAIMAGE card in either of its wire encodings: a quoted STRING card (see
    /// <see cref="ParseCfaImageFlag"/>) via <c>GetStringValue</c>, or a genuine FITS LOGICAL card
    /// (unquoted <c>T</c>/<c>F</c>, the ASCOM form), which <c>GetStringValue</c> cannot see (it
    /// returns null for any non-string card), so that form falls back to <c>GetBooleanValue</c>.
    /// Returns the CFA flag plus the Bayer-pattern candidate when (and only when) the card itself
    /// carried a known pattern, so a boolean-form value can never masquerade as a pattern downstream.</summary>
    private static (bool? IsCfa, string? PatternCandidate) ParseCfaImageCard(Header header)
    {
        if (header.GetStringValue("CFAIMAGE") is { } cfaImage)
        {
            var v = cfaImage.Trim();
            return (ParseCfaImageFlag(v), SensorType.IsKnownBayerPattern(v) ? v : null);
        }
        return (header.ContainsKey("CFAIMAGE") ? header.GetBooleanValue("CFAIMAGE", false) : null as bool?, null);
    }

    /// <summary>Reads an integer-valued camera register card (GAIN / OFFSET / …) that some tools write
    /// as a FLOAT, Astro Pixel Processor masters carry <c>GAIN = 121.0</c>, which <c>GetIntValue</c>
    /// cannot coerce (Int64.Parse fails → silently returns its default, so the value reads "unknown"
    /// and e.g. a matching foreign master drops out of gain-scored calibration). Reads as double and
    /// rounds, exactly as FOCALLEN does for the same float-card reason. Absent or non-finite
    /// (<c>"NaN"</c>/<c>"Infinity"</c> parse as valid doubles but are meaningless register values,
    /// and must not collapse to gain 0) → <c>null</c>.</summary>
    private static int? ReadIntegerLikeCard(Header header, string key)
    {
        var value = header.GetDoubleValue(key, double.NaN);
        return double.IsNaN(value) || double.IsInfinity(value) ? null : (int)Math.Round(value);
    }

    /// <summary>The card a file says its samples are on a unit scale with, whatever its peak (<see cref="ImageMeta.UnitReferred"/>, #2504).</summary>
    internal const string UnitReferredCard = "UNITREF";

    /// <summary>The card Astro Pixel Processor (APP) says the kind of a calibration master in.</summary>
    private const string AppMasterCard = "CALFRAME";

    /// <summary>
    /// The filter a file names. On a calibration master of APP (it carries <see cref="AppMasterCard"/>) <c>FILTER</c> holds APP's own channel
    /// where the capture named none, and <c>FILT-1</c> the same word where there is no <c>FILTER</c>. A channel of one colour or line
    /// (<c>Luminance</c>, <c>H-Alpha</c>) is a filter; <c>RGB</c>, <c>MONO</c> and <c>all channels</c> say which camera it was and are none: read as a
    /// name, a colour camera's flat was another filter's to every light that does name one.
    /// </summary>
    private static string? ReadFilterName(Header header)
    {
        var stated = header.GetStringValue("FILTER");
        if (!header.ContainsKey(AppMasterCard))
        {
            return stated;
        }

        static string? Named(string? channel) => channel?.Trim().Replace('_', ' ').ToUpperInvariant() is null or "" or "RGB" or "MONO" or "ALL CHANNELS" ? null : channel;
        // One master of several filters (FILTNUM above 1) is no one filter's.
        return Named(stated) ?? (header.GetIntValue("FILTNUM", 1) == 1 ? Named(header.GetStringValue("FILT-1")) : null);
    }

    // Shared metadata parse: pulled out of TryReadFitsFile so the header-only
    // path uses the same logic. Min/max value computation stays in the pixel
    // read path because the header DATAMIN/DATAMAX fields are often missing or
    // wrong; the pixel-walk recomputes them.
    internal static ImageMeta ParseImageMetaFromHeader(BasicHDU hdu, int channelCount)
    {
        var exposureStartTime = new DateTime(hdu.ObservationDate.Ticks, DateTimeKind.Utc);
        // EXPTIME and EXPOSURE are both in the wild for the same quantity (N.I.N.A. writes both,
        // some capture software only the second), so either will do and 0 is the last resort.
        // The fallback list read { EXPTIME, EXPTIME, 0 } in BOTH copies of this parse, so EXPOSURE
        // was dead everywhere and a frame carrying only that card read as a ZERO-second exposure --
        // which is not inert, because exposure is part of MasterGroupKey and so decides which dark
        // calibrates what.
        var maybeExpTime = hdu.Header.GetDoubleValue("EXPTIME", double.NaN);
        var maybeExposure = hdu.Header.GetDoubleValue("EXPOSURE", double.NaN);
        var exposureDuration = TimeSpan.FromSeconds(new double[] { maybeExpTime, maybeExposure, 0.0 }.First(x => !double.IsNaN(x)));
        var instrument = hdu.Instrument;
        var telescope = hdu.Telescope;
        var xbinning = hdu.Header.GetIntValue("XBINNING", 1);
        var ybinning = hdu.Header.GetIntValue("YBINNING", 1);
        // XPIXSZ / YPIXSZ INCLUDE the binning (MaxIm DL's definition, which N.I.N.A. and SharpCap
        // follow; SharpCap's own comment on the card reads "microns, includes binning if any"), while
        // ImageMeta carries the unbinned photosite pitch. So this is the one place a card becomes a
        // photosite: 5.8 at XBINNING = 2 is a 2.9 um sensor. Reading the card as the photosite put
        // every binned frame from other software at BinX times its real pitch.
        var pixelSizeX = hdu.Header.GetFloatValue("XPIXSZ", float.NaN) / Math.Max(xbinning, 1);
        var pixelSizeY = hdu.Header.GetFloatValue("YPIXSZ", float.NaN) / Math.Max(ybinning, 1);
        // FOCALLEN is often written as a float (e.g. "270.0"), and nom.tam.fits's
        // GetIntValue won't coerce -- falls back to -1, which silently disables
        // pixel-scale derivation downstream (plate solver bails on null ImageDim).
        // Some software emits the keyword as "FOCLEN" instead; accept either.
        var focalLength = (int)Math.Round(hdu.Header.GetDoubleValue("FOCALLEN",
            hdu.Header.GetDoubleValue("FOCLEN", -1.0)));
        // APTDIA is often a float too ("80.0"), which GetIntValue does not coerce either.
        var aperture = (int)Math.Round(hdu.Header.GetDoubleValue("APTDIA", -1.0));
        // DATASEC / BIASSEC are IRAF section strings, 1-based and inclusive; FitsSection is the one
        // place that convention is converted. TRIMSEC is accepted as DATASEC's synonym only when
        // DATASEC is absent: where both exist they can differ (TRIMSEC is what a pipeline chose to
        // keep, DATASEC what the detector says is lit), and the detector's answer is the one meant
        // here. An unparseable card reads as absent rather than throwing: a malformed section is a
        // fact about somebody else's writer, and it must not stop the frame being read.
        var dataSection = FitsSection.TryParse(hdu.Header.GetStringValue("DATASEC"), out var parsedData)
            ? parsedData
            : FitsSection.TryParse(hdu.Header.GetStringValue("TRIMSEC"), out var parsedTrim) ? parsedTrim : null as PixelRect?;
        var biasSection = FitsSection.TryParse(hdu.Header.GetStringValue("BIASSEC"), out var parsedBias)
            ? parsedBias
            : null as PixelRect?;
        var stackSection = FitsSection.TryParse(hdu.Header.GetStringValue("STACKSEC"), out var parsedStack)
            ? parsedStack
            : null as PixelRect?;
        // A number with no stated source defaults to SOFTWARE, which is the WEAKER claim: a software
        // count cannot report a dropped frame, so a consumer told "software" concludes "cannot tell"
        // where "hardware" would let it conclude "none were dropped". Defaulting the other way would
        // turn a missing card into a guarantee nobody made. Only an explicit HW earns that.
        var frameSequence = hdu.Header.GetLongValue("FRAMESEQ", -1L);
        var frameCounterSource = frameSequence < 0
            ? FrameCounterSource.None
            : hdu.Header.GetStringValue("SEQSRC")?.Trim().ToUpperInvariant() switch
            {
                "HW" => FrameCounterSource.Hardware,
                _ => FrameCounterSource.Software,
            };
        var focusPos = hdu.Header.GetIntValue("FOCUSPOS", hdu.Header.GetIntValue("FOCPOS", FocuserPositions.None));
        var filterName = ReadFilterName(hdu.Header);
        var filterClassName = hdu.Header.GetStringValue("FILTCLAS");
        var sensorModel = hdu.Header.GetStringValue("SENSOR") ?? "";
        var readoutMode = hdu.Header.GetStringValue("READOUTM") is { } readoutCard && readoutCard.Trim() is { Length: > 0 } readoutName ? readoutName : null;
        var ccdTemp = hdu.Header.GetFloatValue("CCD-TEMP", float.NaN);
        var rowOrder = RowOrder.FromFITSValue(hdu.Header.GetStringValue("ROWORDER")) ?? RowOrder.TopDown;
        // CALFRAME and FRAME are Astro Pixel Processor's cards and come LAST, only when neither of the
        // usual two is present. APP says what a calibration master is in CALFRAME ('MasterFlat',
        // 'MasterDark', 'BadPixelMap'), and that is all it says of one made of frames without an IMAGETYP:
        // 252 of the 391 in the owner's archive (2026-12-29). FRAME it writes on derived products
        // ('Other/Processed') where there is no IMAGETYP at all, and that is the only thing distinguishing
        // such a file from a light.
        var frameTypeRaw = hdu.Header.GetStringValue("FRAMETYP")
            ?? hdu.Header.GetStringValue("IMAGETYP")
            ?? hdu.Header.GetStringValue(AppMasterCard)
            ?? hdu.Header.GetStringValue("FRAME");
        var statedType = FrameType.FromFITSValue(frameTypeRaw);
        var frameType = statedType ?? FrameType.None;
        var isMaster = FrameType.IsMasterFITSValue(frameTypeRaw);
        // A finished master without a capture date is dated by the day it was made: 39 of 65 of APP's flats in the owner's archive state only
        // that. Of the 16 that state both, none was made before its capture, 13 within two days of it and the last 17 days after (2026-12-29).
        // Undated, one of last year and one of this week would weigh the same.
        if (isMaster && exposureStartTime == default && hdu.Header.GetStringValue("DATE") is { } made
            && DateTime.TryParse(made.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var madeAt))
        {
            exposureStartTime = madeAt;
        }
        // Prefer FILTCLAS, fall back to FILTER. The blank guard is load-bearing: FromName(null)
        // returns None, NOT Unknown, so testing only `!= Unknown` accepted a missing FILTCLAS as a
        // definitive "no filter" and discarded FILTER unread. FILTCLAS is our own convention, so
        // that silently made EVERY third-party file with a filter (all of N.I.N.A.'s) read as
        // unfiltered. Pinned by FitsHeaderEditorTests + FilterHeaderFallbackTests.
        var filter = !string.IsNullOrWhiteSpace(filterClassName) && Filter.FromName(filterClassName) is { IsUnknown: false } f
            ? f : Filter.FromName(filterName);
        filter = filter with { RawName = filterName };
        var (isCFA, cfaPattern) = ParseCfaImageCard(hdu.Header);
        var (sensorType, bayerOffsetX, bayerOffsetY) = SensorType.FromFITSValue(
            isCFA,
            channelCount,
            // XBAYROFF/YBAYROFF is the living convention (MaxIm DL, N.I.N.A.). BAYOFFX/BAYOFFY is
            // the Atik Artemis legacy spelling that TianWen wrote until 2026-08-17 (and old SharpCap
            // emitted both sets side by side), kept as the read fallback so those files stay
            // legible. Reading only the legacy name made every N.I.N.A. file's offset silently land
            // at (0,0) -- benign only when (0,0) happens to be true.
            hdu.Header.GetIntValue("XBAYROFF", hdu.Header.GetIntValue("BAYOFFX", 0)),
            hdu.Header.GetIntValue("YBAYROFF", hdu.Header.GetIntValue("BAYOFFY", 0)),
            [hdu.Header.GetStringValue("BAYERPAT"), hdu.Header.GetStringValue("COLORTYP"), cfaPattern]
        );
        var latitude = hdu.Header.GetFloatValue("SITELAT", float.NaN);
        var longitude = hdu.Header.GetFloatValue("SITELONG", float.NaN);
        var siteElevation = hdu.Header.GetFloatValue("SITEELEV", float.NaN);
        // Informational, and kept as the capture software's own figure (see ImageMeta.Airmass).
        var airmass = hdu.Header.GetFloatValue("AIRMASS", float.NaN);
        // The white balance travels as four cards. All of them have to be present and finite for the
        // calibration to mean anything -- a partial triple is worse than none, since a consumer would
        // apply two channels of somebody else's calibration and leave the third alone.
        var wbR = hdu.Header.GetFloatValue("WBRED", float.NaN);
        var wbG = hdu.Header.GetFloatValue("WBGREEN", float.NaN);
        var wbB = hdu.Header.GetFloatValue("WBBLUE", float.NaN);
        var colourCalibration = float.IsFinite(wbR) && float.IsFinite(wbG) && float.IsFinite(wbB)
            ? new ColourCalibration(wbR, wbG, wbB, ColourCalibration.FromCard(hdu.Header.GetStringValue("WBSOURCE")),
                Applied: hdu.Header.GetBooleanValue(ColourCalibration.AppliedCard, false))
            {
                White = ColourWhite.FromCard(hdu.Header.GetStringValue(ColourWhiteExtensions.Card)),
            }
            : (ColourCalibration?)null;
        // Guiding: GUIDERMS alone decides presence. The others are refinements of it, and a frame that
        // states a total RMS has been guided whether or not it also managed to record a peak.
        var guideRms = hdu.Header.GetFloatValue("GUIDERMS", float.NaN);
        var guiding = float.IsFinite(guideRms)
            ? new GuidingStats(
                guideRms,
                hdu.Header.GetFloatValue("GUIRMSRA", float.NaN),
                hdu.Header.GetFloatValue("GUIRMSDE", float.NaN),
                hdu.Header.GetFloatValue("GUIDEPK", float.NaN),
                hdu.Header.GetIntValue("GUIDEN", 0))
            : (GuidingStats?)null;
        var objectName = hdu.Header.GetStringValue("OBJECT") ?? "";
        // OBSERVER names the person; ISOSPEED is a DSLR frame's ISO and is never the GAIN card (a camera
        // register of a different scale), so an absent card stays -1. Read here only, so both read paths agree.
        var observer = hdu.Header.GetStringValue("OBSERVER")?.Trim() ?? "";
        var isoSpeed = ReadIntegerLikeCard(hdu.Header, "ISOSPEED") ?? -1;
        var swModifier = hdu.Header.GetStringValue("SWMODIFY") ?? "";
        // GAIN/OFFSET are int cards in N.I.N.A. files but float cards in e.g. Astro Pixel Processor
        // masters -- ReadIntegerLikeCard coerces both forms (and rejects NaN/Infinity as unknown).
        var gain = (short)(ReadIntegerLikeCard(hdu.Header, "GAIN") ?? -1);
        var camOffset = ReadIntegerLikeCard(hdu.Header, "OFFSET") ?? ReadIntegerLikeCard(hdu.Header, "BLKLEVEL") ?? ReadIntegerLikeCard(hdu.Header, "CAMOFFS") ?? -1;
        var setCCDTemp = hdu.Header.GetFloatValue("SET-TEMP", float.NaN);
        var egain = hdu.Header.GetFloatValue("EGAIN", float.NaN);
        // SATURATE (astrometry.net / SExtractor / PixInsight convention): the ADU level at which the
        // sensor saturates, in the same units as the stored pixel data -> maps directly onto
        // ImageMeta.SensorFullScaleAdu. Written by TianWen itself (round-trip) and some third-party
        // tools; neither N.I.N.A. nor SharpCap emits it. NaN > 0 is false, so absent -> null.
        // Deliberately trusted as written -- no container-bit-depth plausibility gate like
        // ICameraDriver.GetImageAsync's live-path guard: a file-level SATURATE is an assertion by the
        // producing software, and 8-bit-origin data legitimately lands in 16-bit containers
        // (SATURATE=255 + BITPIX=16 is self-consistent, e.g. the PlateSolveTestFile fixture). A
        // genuinely tainted too-LOW claim is defused by the UnitScaleDivisor clamp (never below the
        // observed peak), which degrades exactly to the pre-SATURATE observed-peak behaviour.
        var saturate = hdu.Header.GetFloatValue("SATURATE", float.NaN);
        // SWCREATE is the SharpCap / N.I.N.A. spelling; SOFTWARE is what Astro Pixel Processor
        // writes. Read both so a file states its author whichever package made it -- APP's
        // integrations otherwise look authorless, and its SOFTWARE card is the only thing naming
        // a processing package rather than a capture one.
        var swCreator = hdu.Header.GetStringValue("SWCREATE")
            ?? hdu.Header.GetStringValue("SOFTWARE")
            ?? "";
        // PIERSIDE: N.I.N.A. + most modern capture software write a string ("East"
        // / "West" / "pierEast" / "pierWest"). ASCOM also defines numeric variants
        // (0 = Normal/East, 1 = ThroughThePole/West). Try both.
        var pierSide = ParsePierSide(hdu.Header.GetStringValue("PIERSIDE"));
        var (targetRa, targetDec) = ParseTargetCoords(hdu.Header);
        // The scale the FILE states for itself, preferred over deriving one from FOCALLEN because
        // that card is whatever a human typed into a capture profile. The pixel-read path used to
        // parse this into a local and drop it on the floor while this path never parsed it at all,
        // so a declared scale was unreachable however you opened the file.
        var declaredPixelScale = hdu.Header.GetFloatValue("PIXSCALE", hdu.Header.GetFloatValue("SCALE", float.NaN));

        return new ImageMeta(
            instrument,
            exposureStartTime,
            exposureDuration,
            frameType,
            telescope,
            pixelSizeX,
            pixelSizeY,
            focalLength,
            focusPos,
            filter,
            xbinning,
            ybinning,
            ccdTemp,
            sensorType,
            bayerOffsetX,
            bayerOffsetY,
            rowOrder,
            latitude,
            longitude,
            objectName,
            Gain: gain,
            Offset: camOffset,
            SetCCDTemperature: setCCDTemp,
            ElectronsPerADU: egain,
            SWCreator: swCreator,
            SWModifier: swModifier,
            Aperture: aperture,
            SensorModel: sensorModel,
            TargetRA: targetRa,
            TargetDec: targetDec,
            PierSide: pierSide,
            SensorFullScaleAdu: saturate > 0 ? saturate : null,
            DeclaredPixelScale: declaredPixelScale,
            SiteElevation: siteElevation,
            ColourCalibration: colourCalibration,
            Guiding: guiding,
            Airmass: airmass,
            Observer: observer,
            Iso: isoSpeed
        )
        {
            IsMaster = isMaster,
            UnknownFrameType = statedType is null && !string.IsNullOrWhiteSpace(frameTypeRaw) ? frameTypeRaw.Trim() : null,
            // SBFITSEXT's record of corrections already applied (MaxIm, iTelescope): a read guard (#466).
            PreCalibrated = Calibration.PreCalibration.Parse(hdu.Header.GetStringValue(Calibration.PreCalibration.CalStatCard)),
            DataSection = dataSection,
            BiasSection = biasSection,
            // Where a master (and every step after it) sits on its stack's reference frame (#2568).
            Alignment = Stacking.AlignmentProvenance.FromHeader(hdu.Header),
            StackSection = stackSection,
            ReadoutMode = readoutMode,
            FrameSequence = frameSequence,
            FrameCounterSource = frameCounterSource,
            ColourBalanceSaturation = hdu.Header.ContainsKey(Planetary.ColourBalance.SaturationCard)
                ? hdu.Header.GetDoubleValue(Planetary.ColourBalance.SaturationCard, 1) : null,
            // Ours (ImageMeta.FluxScale): absent is 1, a value that is not a positive number is not a scale.
            FluxScale = hdu.Header.GetDoubleValue("FLUXSCAL", double.NaN) is var fluxScale && fluxScale > 0 ? fluxScale : null,
            // Ours (ImageMeta.UnitReferred, #2504): absent is not declared, and the peak decides.
            UnitReferred = hdu.Header.GetBooleanValue(UnitReferredCard, false),
            // Ours (ImageMeta.NoiseReduction): absent is none, a value below 1 is not a reduction.
            NoiseReduction = hdu.Header.GetDoubleValue("NOISERED", double.NaN) is var noiseReduction && noiseReduction >= 1 ? noiseReduction : null,
            // Ours (ImageMeta.Colours): absent is no choice made.
            Colours = PictureColours.FromCard(hdu.Header.GetStringValue(PictureColoursExtensions.Card)),
            // Ours (ImageMeta.LinesApart, #535): absent is not done.
            LinesApart = hdu.Header.GetBooleanValue(LineLeak.Card, false),
            // Ours (ImageMeta.LimbEdge, #1349): absent, or not a number, is none read.
            LimbEdge = hdu.Header.GetDoubleValue("LIMBEDGE", double.NaN) is var limbEdge && double.IsFinite(limbEdge) ? limbEdge : null,
            // N.I.N.A. states it without an APTDIA, so the focal length by the aperture does not give it back.
            StatedFRatio = hdu.Header.GetDoubleValue("FOCRATIO", double.NaN) is var focalRatio && focalRatio > 0 && double.IsFinite(focalRatio) ? focalRatio : null,
        };
    }

    /// <summary>
    /// Parses the FITS <c>PIERSIDE</c> header into a <see cref="Devices.PointingState"/>.
    /// Recognises N.I.N.A.'s strings ("East"/"West"/"pierEast"/"pierWest"), the
    /// ASCOM short forms ("E"/"W"), the ASCOM numeric forms ("0"/"1"), and the
    /// "Normal"/"ThroughThePole" full names. Anything else (including
    /// null / empty / "unknown") returns <see cref="Devices.PointingState.Unknown"/>.
    /// </summary>
    private static Devices.PointingState ParsePierSide(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Devices.PointingState.Unknown;
        }
        var s = raw.Trim();
        // ASCOM standard: 0 = pierEast / Normal, 1 = pierWest / ThroughThePole
        // (these names trade off whether you index by physical-pier or by
        // mount-pointing -- "Normal" / "ThroughThePole" is the ASCOM canon).
        if (s.Equals("0", System.StringComparison.Ordinal) ||
            s.Equals("E", System.StringComparison.OrdinalIgnoreCase) ||
            s.Equals("East", System.StringComparison.OrdinalIgnoreCase) ||
            s.Equals("pierEast", System.StringComparison.OrdinalIgnoreCase) ||
            s.Equals("Normal", System.StringComparison.OrdinalIgnoreCase))
        {
            return Devices.PointingState.Normal;
        }
        if (s.Equals("1", System.StringComparison.Ordinal) ||
            s.Equals("W", System.StringComparison.OrdinalIgnoreCase) ||
            s.Equals("West", System.StringComparison.OrdinalIgnoreCase) ||
            s.Equals("pierWest", System.StringComparison.OrdinalIgnoreCase) ||
            s.Equals("ThroughThePole", System.StringComparison.OrdinalIgnoreCase))
        {
            return Devices.PointingState.ThroughThePole;
        }
        return Devices.PointingState.Unknown;
    }

    /// <summary>
    /// Hands every rented plane back to the pool. Used on the failure path, where no
    /// <see cref="Image"/> is constructed and so nothing else will ever release them.
    /// </summary>
    private static void ReturnRented(float[][,] planes, bool[]? rented)
    {
        if (rented is null)
        {
            return;
        }
        for (var c = 0; c < rented.Length; c++)
        {
            if (rented[c] && planes[c] is { } plane)
            {
                Array2DPool<float>.Return(plane);
            }
        }
    }

    /// <summary>
    /// Wraps the planes as channels, giving each RENTED one a <see cref="ChannelBuffer"/> that
    /// returns the array to <see cref="Array2DPool{T}"/> on release. This is the same ownership
    /// protocol a camera frame uses (<c>DALCameraDriver._freeBuffers</c>); only the recycler
    /// differs. A plane we did not rent gets no buffer, so <see cref="Release"/> leaves it alone.
    /// </summary>
    private static ImmutableArray<Channel> WrapPooledPlanes(float[][,] planes, bool[] rented, float minValue, float maxValue)
    {
        var builder = ImmutableArray.CreateBuilder<Channel>(planes.Length);
        for (var c = 0; c < planes.Length; c++)
        {
            var channel = new Channel(planes[c], default, minValue, maxValue, (byte)c);
            builder.Add(rented[c]
                ? channel with { Buffer = new ChannelBuffer(planes[c], ToThePool) }
                : channel);
        }
        return builder.MoveToImmutable();
    }

    /// <summary>
    /// How many raw frames were integrated to make this file, or 0 when it is a raw sub. Non-zero
    /// is what marks a file as a stacking PRODUCT, so the scan can drop it instead of re-ingesting
    /// a master as if it were a fresh frame.
    ///
    /// <para>Two spellings, because two producers: <c>STACK_N</c> is what
    /// <see cref="Stacking.IntegrationFitsWriter"/> stamps on our own masters and rejection maps,
    /// and <c>NUMFRAME</c> is Astro Pixel Processor's equivalent. Reading only the first missed
    /// every APP product, and for APP's LIGHT integrations it missed them ENTIRELY: APP marks a
    /// calibration master with <c>IMAGETYP='MASTERFLAT'</c> and friends, or in <c>CALFRAME</c> alone (which
    /// <see cref="FrameType.IsMasterFITSValue"/> catches), but a light integration keeps
    /// <c>IMAGETYP='LIGHT'</c> and copies the reference sub's header verbatim -- right down to
    /// <c>SWCREATE='N.I.N.A. ...'</c> -- so neither the master flag nor the TianWen-product check
    /// can see it. <c>NUMFRAME</c> is the one card present on all five APP product kinds.</para>
    ///
    /// <para>A third, <c>LUM_CNT</c>, is ASTAP's ("Luminance images combined"), and it is the only
    /// card that marks an ASTAP stack: ASTAP keeps the reference sub's <c>IMAGETYP='Light'</c> and
    /// even its <c>SWCREATE</c>, so a stack of 77 SharpCap subs reads as a 9,240 s SharpCap light
    /// (<c>Rosette RGB 120s</c>, 2024-12-29). Until 2026-10-04 only the dataset bake's 300 s light cap
    /// kept such a file out.</para>
    /// </summary>
    private static int ReadStackedFrameCount(Header header)
        => header.GetIntValue("STACK_N", 0) is var stackN and > 0 ? stackN
            : header.GetIntValue("NUMFRAME", 0) is var numFrame and > 0 ? numFrame
            : header.GetIntValue("LUM_CNT", 0);

    /// <summary>
    /// SharpCap's live stack (<c>Stack_&lt;bits&gt;bits_&lt;n&gt;frames_&lt;t&gt;s.fits</c>) states its
    /// accumulated exposure in <c>EXPTIME</c> beside a <c>SUBEXP</c> card, which every raw SharpCap 4
    /// sub carries too, equal to its own <c>EXPTIME</c> (988 of 988 such lights in the bake roots,
    /// 2026-10-04). So a <c>SUBEXP</c> well under the exposure marks a product, and nothing else in the
    /// header does: a live stack has no count card.
    ///
    /// <para>It is a MARK, never a count. <c>round(EXPTIME / SUBEXP)</c> is the frame count in the
    /// file name for 231 of the archive's 265 stacks, but later SharpCap versions write some other
    /// value there (<c>SUBEXP = 2</c> on a stack of ninety 60 s subs), so it stays out of
    /// <see cref="ReadStackedFrameCount"/>. Every stack measured has the ratio far above the 1.5
    /// asked for here.</para>
    /// </summary>
    private static bool ReadIsLiveStack(Header header, TimeSpan exposure)
        => header.GetDoubleValue("SUBEXP", double.NaN) is var subExposure and > 0
            && exposure.TotalSeconds > subExposure * 1.5;

    public static bool TryReadFitsFile(Fits fitsFile, [NotNullWhen(true)] out Image? image)
    {
        return TryReadFitsFile(fitsFile, out image, out _);
    }

    public static bool TryReadFitsFile(Fits fitsFile, [NotNullWhen(true)] out Image? image, out WCS? wcs)
    {
        return TryReadFitsFile(fitsFile, out image, out wcs, pooled: false);
    }

    /// <inheritdoc cref="TryReadFitsFile(string, out Image?, out WCS?, bool)"/>
    public static bool TryReadFitsFile(Fits fitsFile, [NotNullWhen(true)] out Image? image, out WCS? wcs, bool pooled)
    {
        return TryReadFitsFile(fitsFile, out image, out wcs, pooled, validateRange: false);
    }

    /// <inheritdoc cref="TryReadFitsFile(string, out Image?, out WCS?, bool, bool)"/>
    public static bool TryReadFitsFile(Fits fitsFile, [NotNullWhen(true)] out Image? image, out WCS? wcs, bool pooled, bool validateRange)
    {
        wcs = null;
        // Not ReadHDU: the image need not be in HDU 0, and in a tile-compressed file it never
        // is -- see FitsHduExtensions.
        var hdu = fitsFile.ReadFirstImageHdu();
        if (hdu?.Axes?.Length is not { } axisLength
            || hdu.Data is not ImageData imageData
            || imageData.DataArray is not Array dataArray
            || dataArray.Length == 0
            || !(BitDepth.FromValue(hdu.BitPix) is { } bitDepth)
        )
        {
            image = default;
            return false;
        }

        int height, width, channelCount;

        switch (axisLength)
        {
            case 2:
                height = hdu.Axes[0];
                width = hdu.Axes[1];
                channelCount = 1;
                break;

            case 3:
                channelCount = hdu.Axes[0];
                height = hdu.Axes[1];
                width = hdu.Axes[2];
                break;

            default:
                image = null;
                return false;
        }

        // Pixel-only locals. Everything else this frame says about itself comes from the ONE
        // metadata parse below -- the same one the header-only path uses. It used to be copied out
        // here, and the copies had drifted: this block parsed EXPOSURE, PIXSCALE/SCALE and EQUINOX
        // into locals it then never read, while the shared parse never learned about them at all.
        // PEDESTAL first, then APP's own spelling: Astro Pixel Processor writes no PEDESTAL card at
        // all, and the value it ADDED after its light-pollution correction is AD-PED, in the data's
        // own units (0.06215 on the Sag Triplet HOO composite, against a sky median of 0.0658). Same
        // nested-default shape as PIXSCALE/SCALE below.
        //
        // Do NOT unify the two without settling the SIGN separately: a MaxIm PEDESTAL of -100 means
        // +100 ADU was RE-ADDED (docs/todo/imaging.md), while AD-PED is positive for the same act.
        // AD-PED is therefore usable verbatim as the frame's zero point, which is what Pedestal is;
        // the MaxIm sign is left reading as it always has rather than changed underneath an archive.
        //
        // FIDELITY, not a render change: the display stretch takes its pedestal from the image's
        // MinValue (GetPedestralMedianAndMADScaledToUnit), never from this card, so reading it moves
        // no pixel on screen. Where it lands is Pedestal, which the stacking normaliser anchors every
        // frame of a group on and which travels through every rescale.
        var pedestal = hdu.Header.GetFloatValue("PEDESTAL", hdu.Header.GetFloatValue("AD-PED", 0f));
        var bzero = (float)hdu.BZero;
        var bscale = (float)hdu.BScale;
        var imageMeta = ParseImageMetaFromHeader(hdu, channelCount);

        var minValue = (float)hdu.MinimumValue;
        var maxValue = (float)hdu.MaximumValue;

        bool trivialScaling = bscale == 1f && bzero == 0f;
        var imgChannels = new float[channelCount][,];

        // Which channels were RENTED, so only those are handed back to the pool. The zero-copy
        // branch adopts FITS.Lib's own array, which we never rented -- returning it would seed the
        // pool with foreign arrays and blur who owns what.
        bool[]? rented = null;

        // Use GetChannel API from FITS.Lib 4.2 for per-channel access
        for (int c = 0; c < channelCount; c++)
        {
            var channelArray = imageData.GetChannel(c);

            if (trivialScaling && channelArray is float[,] floatChannel)
            {
                // Zero-copy: reuse float[,] from FITS.Lib directly
                imgChannels[c] = floatChannel;
            }
            else
            {
                // A rented array arrives dirty (the pool clears on neither Rent nor Return), which
                // is safe here only because ConvertChannel writes every pixel of the destination.
                imgChannels[c] = pooled ? Array2DPool<float>.Rent(height, width) : new float[height, width];
                if (pooled)
                {
                    (rented ??= new bool[channelCount])[c] = true;
                }
                switch (channelArray)
                {
                    case byte[,] src: ConvertChannel(src, imgChannels[c]); break;
                    case short[,] src: ConvertChannel(src, imgChannels[c]); break;
                    case int[,] src: ConvertChannel(src, imgChannels[c]); break;
                    case float[,] src: ConvertChannel(src, imgChannels[c]); break;
                    default:
                        ReturnRented(imgChannels, rented);
                        image = null;
                        return false;
                }
            }
        }

        // A stated range is believed, or checked against the samples when the caller asks (#804); a
        // missing one is folded from the planes. One rule for both read paths: ResolveRange.
        (minValue, maxValue) = ResolveRange(imgChannels, minValue, maxValue, validateRange);

        // No min/max tracking here on purpose: ObservedRange above computes exactly the same two
        // values from the same planes, vectorised, whenever ResolveRange needs them -- so
        // tracking them inline was a scalar duplicate of a pass that runs anyway, paid as a branch
        // and two MathF calls on every pixel of the hot conversion loop. The NaN semantics match:
        // the guard here skipped NaN and ObservedRange skips it too. (This used to claim the same of
        // TensorPrimitives MinNumber/MaxNumber, which answered NaN over any span holding one, so a
        // NaN-bearing file without DATAMIN/DATAMAX was read with a NaN peak.) A file with NO number at
        // all still reads as NaN, deliberately: it has no range, and the writer emits no DATAMIN /
        // DATAMAX for NaN, so it round-trips to the same answer rather than to a float.MinValue peak.
        //
        // Not a hypothetical path -- a real sub carries no DATAMIN/DATAMAX (measured on three ASI533
        // frames), so ResolveRange folds for the files this reader exists to read.
        void ConvertChannel<T>(T[,] src, float[,] dst) where T : struct, INumberBase<T>
        {
            var dstSpan = dst.AsSpan2D();
            for (int h = 0; h < height; h++)
            {
                var row = dstSpan.GetRowSpan(h);
                for (int w = 0; w < width; w++)
                {
                    row[w] = bscale * float.CreateTruncating(src[h, w]) + bzero;
                }
            }
        }

        image = rented is null
            ? new Image(imgChannels, bitDepth, maxValue, minValue, pedestal, imageMeta)
            : new Image(WrapPooledPlanes(imgChannels, rented, minValue, maxValue), bitDepth, pedestal, imageMeta);
        wcs = WCS.FromHeader(hdu.Header);
        return true;
    }

    public void WriteToFitsFile(string fileName, WCS? wcs = null)
        => WriteToFitsFile(fileName, wcs, extraHeaders: null);

    /// <summary>
    /// Overload that adds caller-supplied custom header records after the
    /// standard ImageMeta + WCS writes. Used by the stacking pipeline to
    /// stamp <c>STACK_N</c>, <c>REJ_RATE</c>, etc. on master output without
    /// expanding <see cref="ImageMeta"/> with stack-specific fields.
    /// </summary>
    /// <param name="extraHeaders">Maps FITS card name -&gt; (value, comment).
    /// Value type may be <see cref="int"/>, <see cref="long"/>,
    /// <see cref="float"/>, <see cref="double"/>, <see cref="bool"/>, or
    /// <see cref="string"/>; FITS.Lib's <c>Header.AddValue</c> overloads
    /// dispatch on type. Unsupported value types throw.</param>
    /// <param name="storage">The container the samples go into, when it is not the one this
    /// image's own <see cref="BitDepth"/> implies. Omitted, the file is written exactly as it
    /// always was. Supplied, it is how a caller says "this plane is a MAP, store it narrow":
    /// see <see cref="FitsSampleStorage"/> for why that is what makes a per-pixel map compress.
    /// <para>A <c>.gz</c> file name is written gzipped, which the reader has always understood
    /// (it keys on the same suffix). Worth it only once the samples are quantised: the same
    /// coverage map gzips 1.2x as float32 and 54x as 16-bit.</para></param>
    public void WriteToFitsFile(
        string fileName,
        WCS? wcs,
        IReadOnlyDictionary<string, (object Value, string Comment)>? extraHeaders,
        FitsSampleStorage? storage = null)
    {
        var (channelCount, width, height) = Shape;
        // The container the samples go into: the caller's, or the conventional one for this image's
        // own depth, which is what this writer produced before storage was expressible. Everything
        // below goes through it, so BITPIX, BSCALE and BZERO cannot disagree with the bytes.
        // An importer that put integer samples on [0, 1] keeps the file's depth (SamplesAreUnitReferred), and stored at that depth
        // they would be 0 and 1 with nothing between: a 16-bit PNG saved as FITS came out all but black (#515). Those are floats.
        var sampleStorage = storage ?? FitsSampleStorage.Conventional(SamplesAreUnitReferred ? BitDepth.Float32 : bitDepth);
        var storedDepth = sampleStorage.Depth;

        var dataIsInt = storedDepth switch
        {
            BitDepth.Int8 or BitDepth.Int16 => true,
            // A label map: every value is a whole number the reader converts straight back to
            // float, and a float32 plane would hold it exactly only up to 2^24. No BZERO offset,
            // FITS 32-bit integers are signed and a label is never negative.
            BitDepth.Int32 => true,
            BitDepth.Float32 => false,
            _ => throw new NotSupportedException($"Bits per pixel {storedDepth} is not supported"),
        };

        // The header of an image nobody has to hold: the samples are written after it, a band at a
        // time (WriteData), so an integer frame is never quantised into a copy the size of the frame.
        // Axes in FITS order, NAXIS1 = width; several channels are a cube of planes. It is the same
        // primary header the old FitsFactory path wrote, so a file from one is a file from the other.
        var header = channelCount == 1
            ? FitsWriter.ImageHeader((int)storedDepth, width, height)
            : FitsWriter.ImageHeader((int)storedDepth, width, height, channelCount);
        // The comments describe the affine rather than one depth's use of it: the old wording said
        // "offset data range to that of unsigned short", which a BITPIX 8 map with BZERO 0 makes
        // nonsense of, and a header should not say something untrue about its own numbers.
        AddScalingCard("BZERO", sampleStorage.BZero, "physical = BZERO + BSCALE * stored");
        AddScalingCard("BSCALE", sampleStorage.BScale, "physical units per stored step");
        AddHeaderValueIfHasValue("PEDESTAL", pedestal, "", isDataValue: true);
        AddHeaderValueIfHasValue("XBINNING", imageMeta.BinX, "");
        AddHeaderValueIfHasValue("YBINNING", imageMeta.BinY, "");
        // The card includes binning, ImageMeta does not (see ParseImageMetaFromHeader, which divides
        // back). YPIXSZ used to be written from PixelSizeX, harmless only while every pixel is square.
        AddHeaderValueIfHasValue("XPIXSZ", imageMeta.PixelSizeX * Math.Max(imageMeta.BinX, 1), "microns, includes binning if any");
        AddHeaderValueIfHasValue("YPIXSZ", imageMeta.PixelSizeY * Math.Max(imageMeta.BinY, 1), "microns, includes binning if any");
        AddHeaderValueIfHasValue("DATE-OBS", FitsDate.GetFitsDateString(imageMeta.ExposureStartTime.UtcDateTime), "UT");
        AddHeaderValueIfHasValue("EXPTIME", imageMeta.ExposureDuration.TotalSeconds, "seconds");
        AddHeaderValueIfHasValue("IMAGETYP", imageMeta.FrameType, "");
        AddHeaderValueIfHasValue("FRAMETYP", imageMeta.FrameType, "");
        AddHeaderValueIfHasValue("DATAMIN", MinValue, "");
        AddHeaderValueIfHasValue("DATAMAX", MaxValue, "");
        AddHeaderValueIfHasValue("INSTRUME", imageMeta.Instrument, "");
        AddHeaderValueIfHasValue("TELESCOP", imageMeta.Telescope, "");
        // OPTSYS is TianWen-defined (surveyed 2026-08-17: no optical-system-kind keyword exists in
        // SBFITSEXT, MaxIm DL, or N.I.N.A.; TELESCOP is only a name): the coarse kind behind
        // TELESCOP, so a reader can judge a field-radius trend without knowing the hardware by
        // name. Written only when it is a positive fact: an unknown telescope writes nothing
        // (never bake "(unclassified)" into a file forever), and a missing TELESCOP writes
        // nothing because at capture time an empty name may just be an unfilled profile, not
        // evidence of a bare lens (the report keeps that inference at read time).
        if (!string.IsNullOrWhiteSpace(imageMeta.Telescope)
            && OpticalSystems.Classify(imageMeta.Telescope) is not OpticalSystem.Unclassified and var opticalSystem)
        {
            AddHeaderValueIfHasValue("OPTSYS", opticalSystem.Label, "optical system kind, from TELESCOP");
        }
        AddHeaderValueIfHasValue("OBJECT", imageMeta.ObjectName, "");
        AddHeaderValueIfHasValue("ROWORDER", imageMeta.RowOrder, "");
        if (imageMeta.FocalLength > 0)
        {
            AddHeaderValueIfHasValue("FOCALLEN", imageMeta.FocalLength, "mm");
        }
        if (imageMeta.Aperture > 0)
        {
            AddHeaderValueIfHasValue("APTDIA", imageMeta.Aperture, "mm");
        }
        if (!double.IsNaN(imageMeta.DerivedApertureAreaCm2))
        {
            AddHeaderValueIfHasValue("APTAREA", imageMeta.DerivedApertureAreaCm2, "cm^2");
        }
        if ((imageMeta.StatedFRatio ?? imageMeta.DerivedFRatio) is var focalRatio && !double.IsNaN(focalRatio))
        {
            AddHeaderValueIfHasValue("FOCRATIO", focalRatio, "f-ratio");
        }
        // The scale of THIS frame's pixels, binning included, because that is how every reader takes
        // PIXSCALE (DeclaredPixelScale, and WCS.FromHeader's approximate CD). Written from the
        // per-photosite DerivedPixelScale until 2026-09-23, so a binned frame read back BinX times too
        // fine and the plate solver searched at the wrong scale.
        if (!double.IsNaN(imageMeta.DerivedImageScale))
        {
            AddHeaderValueIfHasValue("SCALE", imageMeta.DerivedImageScale, "arcsec/px");
            AddHeaderValueIfHasValue("PIXSCALE", imageMeta.DerivedImageScale, "arcsec/px");
        }
        // Every position is written, negative ones included (a QHY QFOC's counter goes below zero, #1763); only "none" is not.
        if (FocuserPositions.IsKnown(imageMeta.FocusPos))
        {
            AddHeaderValueIfHasValue("FOCUSPOS", imageMeta.FocusPos, "steps");
            AddHeaderValueIfHasValue("FOCPOS", imageMeta.FocusPos, "steps");
        }
        // Written only when the frame actually declares one: an absent section means "the whole
        // raster", so stamping the full frame on every file would turn a fact into noise and make
        // the cards useless for telling a cropped frame from an uncropped one. TRIMSEC is not
        // written at all, having no meaning until something here trims.
        if (imageMeta.DataSection is { } dataSection)
        {
            AddHeaderValueIfHasValue("DATASEC", FitsSection.Format(dataSection), "lit sub-raster, 1-based inclusive");
        }
        if (imageMeta.BiasSection is { } biasSection)
        {
            AddHeaderValueIfHasValue("BIASSEC", FitsSection.Format(biasSection), "shielded strip, 1-based inclusive");
        }
        if (imageMeta.StackSection is { } stackSection)
        {
            AddHeaderValueIfHasValue("STACKSEC", FitsSection.Format(stackSection),
                imageMeta.Alignment is { IsMosaic: true } ? "all of the mosaic, 1-based inclusive" : "reached by every frame, 1-based inclusive");
        }
        // Written only when a driver actually counted, so an absent card means "nobody was counting"
        // rather than "frame 0". The SOURCE travels with the number because a GAP in the sequence is
        // evidence of a dropped frame for a hardware counter and means nothing for a software one.
        if (imageMeta.FrameSequence >= 0 && imageMeta.FrameCounterSource is not FrameCounterSource.None)
        {
            AddHeaderValueIfHasValue("FRAMESEQ", imageMeta.FrameSequence, "frame index since camera open, 0-based");
            AddHeaderValueIfHasValue("SEQSRC", imageMeta.FrameCounterSource is FrameCounterSource.Hardware ? "HW" : "SW",
                "frame counter: HW gaps are dropped frames");
        }
        // FILTER = full manufacturer name (NINA convention), FILTCLAS = coarse classification
        AddHeaderValueIfHasValue("FILTER", imageMeta.Filter.FilterNameForFits, "");
        AddHeaderValueIfHasValue("FILTCLAS", imageMeta.Filter.Name, "");
        AddHeaderValueIfHasValue("SENSOR", imageMeta.SensorModel, "");
        if (imageMeta.ReadoutMode is { Length: > 0 } readoutMode)
        {
            AddHeaderValueIfHasValue("READOUTM", readoutMode, "Sensor readout mode");
        }
        // Round-trip PIERSIDE in N.I.N.A.'s string convention so other tools
        // recognise it without a numeric-vs-string ambiguity.
        if (imageMeta.PierSide is Devices.PointingState.Normal or Devices.PointingState.ThroughThePole)
        {
            AddHeaderValueIfHasValue("PIERSIDE",
                imageMeta.PierSide == Devices.PointingState.Normal ? "East" : "West",
                "Mount side of pier at exposure time");
        }
        AddHeaderValueIfHasValue("CCD-TEMP", imageMeta.CCDTemperature, "Celsius");
        AddHeaderValueIfHasValue("SET-TEMP", imageMeta.SetCCDTemperature, "Celsius");
        if (imageMeta.Gain >= 0)
        {
            AddHeaderValueIfHasValue("GAIN", (int)imageMeta.Gain, "");
        }
        if (imageMeta.Offset >= 0)
        {
            AddHeaderValueIfHasValue("OFFSET", imageMeta.Offset, "camera offset");
        }
        AddHeaderValueIfHasValue("EGAIN", imageMeta.ElectronsPerADU, "e-/ADU");
        // SATURATE (astrometry.net / SExtractor / PixInsight convention): saturation level in the
        // same units as the stored pixel data. Round-trips ImageMeta.SensorFullScaleAdu; also lets
        // third-party tools reject saturated stars. DATAMAX above stays the OBSERVED frame peak --
        // the two are deliberately different keywords for deliberately different concepts.
        if (imageMeta.SensorFullScaleAdu is { } fullScaleAdu and > 0)
        {
            AddHeaderValueIfHasValue("SATURATE", fullScaleAdu, "[adu] saturation level (sensor full scale)");
        }
        if (imageMeta.NoiseReduction is { } noiseReduction and >= 1)
        {
            AddHeaderValueIfHasValue("NOISERED", noiseReduction, "noise in over noise out of the enhance(s)");
        }
        if (imageMeta.FluxScale is { } fluxScale and > 0)
        {
            AddHeaderValueIfHasValue("FLUXSCAL", fluxScale, "values per count taken (a linear fit's slope)");
        }
        if (imageMeta.UnitReferred)
        {
            header.AddValue(UnitReferredCard, true, "samples on a unit scale; highlights may exceed 1");
        }
        if (imageMeta.LimbEdge is { } limbEdge && double.IsFinite(limbEdge))
        {
            AddHeaderValueIfHasValue("LIMBEDGE", limbEdge, "the limb's edge at 0.1 cycles a pixel, unturned (#1349)");
        }
        // Where the image sits on its stack's reference frame, carried from the file it was read from (#2568). A caller's own cards (the
        // stacker's, which knows the run's provenance) replace them whole: a caller that states ALIGNMNT states the rest or none of it, so no
        // origin of the input's is left beside a provenance it does not belong to.
        if (imageMeta.Alignment is { } alignment && extraHeaders?.ContainsKey("ALIGNMNT") is not true)
        {
            var cards = new Dictionary<string, (object Value, string Comment)>();
            alignment.AddHeaderCards(cards);
            foreach (var (key, (value, comment)) in cards)
            {
                switch (value)
                {
                    case int i: header.AddValue(key, i, comment); break;
                    case double d: header.AddValue(key, d, comment); break;
                    case string text: header.AddValue(key, text, comment); break;
                }
            }
        }

        // A balanced master says so however it is written (#1411); the balance's own cards, when a caller passes them, carry its gains too
        if (imageMeta.ColourBalanceSaturation is { } saturation && extraHeaders?.ContainsKey(Planetary.ColourBalance.SaturationCard) is not true)
        {
            header.AddValue(Planetary.ColourBalance.SaturationCard, saturation, "colour balance: saturation about the disk's colour (#1212)");
        }
        // The MaxIm DL / N.I.N.A. spelling. TianWen wrote the Atik-legacy BAYOFFX/BAYOFFY until
        // 2026-08-17; the reader keeps that as a fallback, the writer does not.
        AddHeaderValueIfHasValue("XBAYROFF", imageMeta.BayerOffsetX, "");
        AddHeaderValueIfHasValue("YBAYROFF", imageMeta.BayerOffsetY, "");
        AddHeaderValueIfHasValue("SITELAT", imageMeta.Latitude, "degrees");
        AddHeaderValueIfHasValue("SITELONG", imageMeta.Longitude, "degrees");
        AddHeaderValueIfHasValue("SITEELEV", imageMeta.SiteElevation, "metres above mean sea level");
        if (imageMeta.ColourCalibration is { } wb)
        {
            AddHeaderValueIfHasValue("WBSOURCE", ColourCalibration.CardOf(wb.Source), "How the white balance was derived");
            AddHeaderValueIfHasValue("WBRED", wb.R, "Red white-balance multiplier");
            AddHeaderValueIfHasValue("WBGREEN", wb.G, "Green white-balance multiplier");
            AddHeaderValueIfHasValue("WBBLUE", wb.B, "Blue white-balance multiplier");
            if (wb.Source is ColourCalibrationSource.Spcc)
            {
                AddHeaderValueIfHasValue(ColourWhiteExtensions.Card, wb.White.CardValue, "What the white balance holds to be white");
            }
            if (wb.Applied)
            {
                AddHeaderValueIfHasValue(ColourCalibration.AppliedCard, true, "White balance already applied to the pixels");
            }
        }
        if (imageMeta.Colours.CardValue is { } colours)
        {
            AddHeaderValueIfHasValue(PictureColoursExtensions.Card, colours, "How a picture of this is to be coloured");
        }
        if (imageMeta.LinesApart)
        {
            AddHeaderValueIfHasValue(LineLeak.Card, true, "Each colour holds its own emission line alone");
        }
        if (imageMeta.Guiding is { } guiding)
        {
            AddHeaderValueIfHasValue("GUIDERMS", guiding.RmsTotal, "arcsec RMS guide error over this exposure");
            AddHeaderValueIfHasValue("GUIRMSRA", guiding.RmsRa, "arcsec RMS guide error in RA");
            AddHeaderValueIfHasValue("GUIRMSDE", guiding.RmsDec, "arcsec RMS guide error in Dec");
            AddHeaderValueIfHasValue("GUIDEPK", guiding.Peak, "arcsec largest excursion in this exposure");
            AddHeaderValueIfHasValue("GUIDEN", guiding.SampleCount, "guide samples behind these statistics");
        }
        if (!double.IsNaN(imageMeta.TargetRA) && !double.IsNaN(imageMeta.TargetDec))
        {
            AddHeaderValueIfHasValue("OBJCTRA", Astrometry.CoordinateUtils.HoursToHMS(imageMeta.TargetRA, ' ', minuteSeparator: ' '), "");
            AddHeaderValueIfHasValue("OBJCTDEC", Astrometry.CoordinateUtils.DegreesToDMS(imageMeta.TargetDec, degreeSign: ' ', arcMinuteSign: ' '), "");
            AddHeaderValueIfHasValue("RA", imageMeta.TargetRA * 15.0, "degrees");
            AddHeaderValueIfHasValue("DEC", imageMeta.TargetDec, "degrees");
        }
        AddHeaderValueIfHasValue("SWCREATE", imageMeta.SWCreator, "");
        // BAYERPAT / COLORTYP only make sense on a single-channel raw CFA
        // image where the pattern is still latent in the pixel layout.
        // A debayered RGB master (channelCount==3) has separate R/G/B
        // planes -- downstream tools that see BAYERPAT will think they
        // need to debayer again and produce double-debayered garbage.
        // Note: XBAYROFF / YBAYROFF above are written unconditionally; for
        // a debayered image they're effectively meaningless metadata but
        // not actively misleading (no tool re-debayers from offsets
        // alone). If we ever propagate the original CFA pattern through
        // the integration result for forensics, gate them on the same
        // channelCount==1 predicate.
        if (imageMeta.SensorType is SensorType.RGGB && channelCount == 1)
        {
            AddHeaderValueIfHasValue("BAYERPAT", "RGGB", "");
            AddHeaderValueIfHasValue("COLORTYP", "RGGB", "");
        }
        if (wcs is { } wcsValue)
        {
            wcsValue.WriteToHeader(header);
        }

        // Caller-supplied extras. Dispatched per-type because nom.tam.fits's
        // Header.AddValue is overloaded rather than generic and won't accept
        // a boxed object directly.
        if (extraHeaders is not null)
        {
            foreach (var (key, (value, comment)) in extraHeaders)
            {
                switch (value)
                {
                    case int i: header.AddValue(key, i, comment); break;
                    case long l: header.AddValue(key, l, comment); break;
                    case float f: header.AddValue(key, f, comment); break;
                    case double d: header.AddValue(key, d, comment); break;
                    case bool b: header.AddValue(key, b, comment); break;
                    case string s: header.AddValue(key, s, comment); break;
                    default:
                        throw new ArgumentException(
                            $"Unsupported FITS header value type {value?.GetType().Name ?? "null"} for key '{key}'.",
                            nameof(extraHeaders));
                }
            }
        }

        if (fileName.EndsWith(GzipSuffix, StringComparison.OrdinalIgnoreCase))
        {
            // The reader has always keyed on this suffix, so the two ends agree with no format
            // negotiation.
            //
            // Straight down the compressing stream. FitsWriter only ever WRITES its stream, where FITS.Lib's
            // old writer wrapped any stream in a BufferedDataStream that built a BinaryReader over it
            // and so refused a write-only one ("Stream was not readable"): this used to write
            // a plain scratch file and then compress it.
            using var target = new FileStream(fileName, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            // Optimal rather than SmallestSize: on a quantised map the two land within a few
            // percent of each other and Optimal costs a fraction of the time.
            using var gzip = new GzipInPieces(target, CompressionLevel.Optimal);
            using var writer = new FitsWriter(gzip, leaveOpen: true);
            writer.WriteHeader(header);
            WriteData(writer);
            writer.Finish();
        }
        else
        {
            // Unbuffered and preallocated: every write is the header, a band or the padding.
            using var writer = FitsWriter.CreateFile(fileName, header);
            WriteData(writer);
            writer.Finish();
        }

        void WriteData(FitsWriter writer)
        {
            switch (storedDepth)
            {
                case BitDepth.Int8:
                    WriteQuantised<byte>(writer);
                    break;

                case BitDepth.Int16:
                    WriteQuantised<short>(writer);
                    break;

                case BitDepth.Int32:
                    WriteQuantised<int>(writer);
                    break;

                default:
                    // Float32: the planes themselves, swapped to big-endian through the writer's band,
                    // with no copy of our own.
                    for (var c = 0; c < channelCount; c++)
                    {
                        var plane = Planes[c].Data;
                        writer.Write<float>(MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length));
                    }
                    break;
            }
        }

        // One narrowing loop for every integer container: the storage decides what a physical value
        // becomes, so a byte, a short and an int differ only in the type it lands in. A band of whole
        // rows at a time, quantised into rented scratch and swapped to big-endian IN PLACE, so no plane
        // the size of the frame exists at any point; it used to be a new T[h, w] per write, 52 MB for a
        // 26 MP 16-bit sub.
        void WriteQuantised<T>(FitsWriter writer) where T : unmanaged, INumberBase<T>
        {
            var rowsPerBand = Math.Max(1, QuantiseBandBytes / (width * Unsafe.SizeOf<T>()));
            var band = ArrayPool<T>.Shared.Rent(rowsPerBand * width);
            try
            {
                for (var c = 0; c < channelCount; c++)
                {
                    // A row at a time: every term of the conversion but the sample itself is the same for
                    // the whole plane, and asking per pixel re-derives the container bounds, the offset
                    // conversion and two mode tests tens of millions of times per map.
                    var source = Planes[c].Data.AsSpan2D();
                    for (var y0 = 0; y0 < height; y0 += rowsPerBand)
                    {
                        var rows = Math.Min(rowsPerBand, height - y0);
                        var span = band.AsSpan(0, rows * width);
                        for (var r = 0; r < rows; r++)
                        {
                            sampleStorage.Narrow(source.GetRowSpan(y0 + r), span.Slice(r * width, width));
                        }

                        writer.WriteInPlace(span);
                    }
                }
            }
            finally
            {
                ArrayPool<T>.Shared.Return(band);
            }
        }

        // BZERO and BSCALE go out as integers whenever they are whole, which they are for every
        // unscaled write: a card reading "1" rather than "1.0" is what every file this writer has
        // ever produced carries, and a scaled map is the only thing that needs the decimal.
        void AddScalingCard(string key, double value, string comment)
        {
            if (double.IsFinite(value) && value == Math.Floor(value) && Math.Abs(value) <= int.MaxValue)
            {
                AddHeaderValueIfHasValue(key, (int)value, comment);
            }
            else
            {
                AddHeaderValueIfHasValue(key, value, comment);
            }
        }

        void AddHeaderValueIfHasValue<T>(string key, T value, string comment = "", bool isDataValue = false)
        {
            var card = value switch
            {
                float f when !float.IsNaN(f) => new HeaderCard(key, f, comment),
                float f when isDataValue && dataIsInt => new HeaderCard(key, (int)f, comment),
                double d when !double.IsNaN(d) => new HeaderCard(key, d, comment),
                double d when isDataValue && dataIsInt => new HeaderCard(key, (int)d, comment),
                int i => new HeaderCard(key, i, comment),
                long l => new HeaderCard(key, l, comment),
                string s when !string.IsNullOrWhiteSpace(s) => new HeaderCard(key, s.Length <= 68 ? s : s[..68], comment),
                bool b => new HeaderCard(key, b, comment),
                FrameType ft => new HeaderCard(key, ft.ToFITSValue(), comment),
                RowOrder ro => new HeaderCard(key, ro.ToFITSValue(), comment),
                _ => null
            };

            if (card is not null)
            {
                header.AddCard(card);
            }
        }
    }
}
