using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Calibration;

namespace TianWen.Lib.Imaging.Stacking
{
    /// <summary>What a run decided about one frame. A skip REASON is recorded rather than the frame
    /// being dropped from the list, because "considered and rejected for too few stars" and "never
    /// offered" are different facts and only the first is reproducible.</summary>
    public enum FrameFate
    {
        Matched,
        SkippedTooFewStars,
        SkippedNoQuadFit,
        SkippedQualityReject,
        // Left out by StackingOptions.RejectCloud: the viewer's grade called it cloud or twilight (#1981).
        SkippedCloud,
        // Left out by hand (StackingOptions.RejectedByHand): the person's own word, not a gate's.
        SkippedHandReject,
        // Placed, but it shares less than a third of its picture with the reference (RegisterLoop.SkipCause.TooLittleInCommon).
        SkippedTooLittleInCommon,
        // It shows its stars twice, since the telescope moved while it was exposed (RegisterLoop.SkipCause.StarsTwice).
        SkippedStarsTwice,
        // The only light that its panel of a mosaic has left, and a stack needs two.
        SkippedAloneInItsPanel,
    }

    /// <summary>What the stack measured on one light (the registration's detection), as a manifest records it. A plain class so the
    /// JSON never holds a nullable struct; a value the run did not read is NaN, written as a named literal.</summary>
    public sealed record ManifestMetrics
    {
        public float Hfd { get; set; } = float.NaN;
        public float Fwhm { get; set; } = float.NaN;
        public float Ellipticity { get; set; } = float.NaN;
        public int Stars { get; set; }
    }

    /// <summary>A light's own guiding (<see cref="GuidingStats"/>) as a manifest records it; absent when the light stated none.</summary>
    public sealed record ManifestGuiding
    {
        public float RmsTotal { get; set; } = float.NaN;
        public float Peak { get; set; } = float.NaN;
        public int Samples { get; set; }
    }

    /// <summary>The lines the run's quality gate drew over one group (<see cref="FrameGateLimits"/>), as a manifest records them. A line
    /// the gate did not draw is NaN.</summary>
    public sealed record ManifestGateLimits
    {
        public float HfdAbove { get; set; } = float.NaN;
        public float EllipticityAbove { get; set; } = float.NaN;
        public float StarsBelow { get; set; } = float.NaN;
        public float GuidingAbove { get; set; } = float.NaN;
        public bool GuidingIsPeak { get; set; }
        public bool FloorTriggered { get; set; }

        public FrameGateLimits ToLimits() => new(HfdAbove, EllipticityAbove, StarsBelow, GuidingAbove, GuidingIsPeak);
    }

    /// <param name="Path">Frame path as this run saw it. For legibility in a log; NEVER identity.</param>
    /// <param name="DataDigest">SHA-256 over the FITS DATA section. This is identity.</param>
    /// <param name="StarTransform">The six <see cref="Matrix3x2"/> elements of the STAR solution, or
    /// <c>null</c> when the frame did not match. Deliberately the star solution rather than whatever
    /// the producing run composed on top: a comet run subtracts the body's drift AFTER the star
    /// solution, so storing the composed transform would bake one run's target into every later layer.</param>
    /// <param name="ColourOffsets">Where red and blue sat from green on THIS frame's stars (#1993), as <see cref="ChannelShifts"/>
    /// flattened to x,y pairs for red, green, blue: six floats for the mosaic's reading, twelve when the demosaiced reading the
    /// debayered strategies correct follows it, which a drizzle has no use for and does not take. <c>null</c> when the frame was not measured (too few stars, a mono frame, the option
    /// off) and for a manifest written before colour alignment existed: a run reading <c>null</c> measures that frame on its own
    /// plate, as it always did. Recorded because a starless plate has no stars to measure on, so a layer built from this manifest
    /// takes the offsets of the frame it was derived from, the way it takes the star transform.</param>
    /// <param name="Background">The star-masked sky level of the raw frame in its counts, as the cloud judge read it. Recorded only by a run
    /// that judged cloud (<see cref="StackingOptions.RejectCloud"/>), which reads it anyway; any other run leaves it NaN rather than pay a
    /// pass over every frame for it, so Inspect's Sky column after such a stack reads <c>-</c>.</param>
    /// <param name="ColourMagnification">By what share the lens draws red, green and blue larger (#2916), and the frame's middle about which, x and y: five
    /// floats beside the mosaic's <paramref name="ColourOffsets"/>, ten beside the two readings. <c>null</c> where no colour is larger, and in a
    /// manifest from before it was read.</param>
    public sealed record ManifestFrame(
        string Path,
        string DataDigest,
        FrameFate Fate,
        DateTimeOffset ExposureStartUtc,
        float[]? StarTransform,
        float[]? ColourOffsets = null,
        ManifestMetrics? Metrics = null,
        ManifestGuiding? Guiding = null,
        string? RejectReasons = null,
        float Background = float.NaN,
        float[]? ColourMagnification = null)
    {
        /// <summary>
        /// How much of the light of its stars the frame shows beside the others, in red, green and blue (<see cref="SharedContrast.Starlight"/>), by which a drizzle brings its frames to one
        /// contrast. Null where its stars were not compared, or were too few, and in a manifest written before 2027.
        /// </summary>
        public float[]? Starlight { get; init; }

        public Matrix3x2? AsMatrix() => StarTransform is { Length: 6 } t
            ? new Matrix3x2(t[0], t[1], t[2], t[3], t[4], t[5])
            : null;

        public static float[] From(Matrix3x2 m) => [m.M11, m.M12, m.M21, m.M22, m.M31, m.M32];

        /// <summary>
        /// The wire form of one frame's colour offsets, or <c>null</c> when nothing was measured (an all-zero <see cref="ChannelShifts"/>
        /// is what an unmeasured frame carries, so it is not recorded as a reading).
        /// </summary>
        public static float[]? OffsetsFrom(ChannelShifts mosaic, ChannelShifts? demosaiced)
        {
            if (mosaic.IsZero)
            {
                return null;
            }
            var offsets = Flatten(mosaic);
            if (demosaiced is not { } d)
            {
                return offsets;
            }
            float[] both = [.. offsets, .. Flatten(d)];
            return both;
        }

        /// <summary>
        /// The recorded offsets as the shifts the stacker carries: the mosaic's, and the demosaiced reading when recorded
        /// (<c>null</c> when it was not). <c>false</c> when this frame carries no offsets.
        /// </summary>
        public bool TryGetColourShifts(out ChannelShifts mosaic, out ChannelShifts? demosaiced)
        {
            if (ColourOffsets is { Length: 6 or 12 } o)
            {
                mosaic = WithMagnification(Unflatten(o, 0), 0);
                demosaiced = o.Length == 12 ? WithMagnification(Unflatten(o, 6), 5) : null;
                return true;
            }
            mosaic = default;
            demosaiced = null;
            return false;
        }

        /// <summary>The wire form of what the lens draws larger, or <c>null</c> where it draws nothing larger. See <see cref="OffsetsFrom"/>.</summary>
        public static float[]? MagnificationFrom(ChannelShifts mosaic, ChannelShifts? demosaiced)
        {
            if (mosaic.Larger == Vector3.Zero && (demosaiced?.Larger ?? Vector3.Zero) == Vector3.Zero)
            {
                return null;
            }
            float[] both = demosaiced is { } d ? [.. Of(mosaic), .. Of(d)] : Of(mosaic);
            return both;

            static float[] Of(ChannelShifts s) => [s.Larger.X, s.Larger.Y, s.Larger.Z, s.About.X, s.About.Y];
        }

        private ChannelShifts WithMagnification(ChannelShifts shifts, int at) => ColourMagnification is { } m && m.Length >= at + 5
            ? shifts with { Larger = new Vector3(m[at], m[at + 1], m[at + 2]), About = new Vector2(m[at + 3], m[at + 4]) }
            : shifts;

        private static float[] Flatten(ChannelShifts s) => [s.Red.X, s.Red.Y, s.Green.X, s.Green.Y, s.Blue.X, s.Blue.Y];

        private static ChannelShifts Unflatten(float[] o, int at)
            => new(new Vector2(o[at], o[at + 1]), new Vector2(o[at + 2], o[at + 3]), new Vector2(o[at + 4], o[at + 5]));
    }

    /// <summary>
    /// What one stacking run decided, so a later run is built from IDENTICAL inputs rather than
    /// re-deriving them and hoping they agree.
    ///
    /// <para><b>Reproducibility is the point; speed is the side effect.</b> Reusing the transforms
    /// skips measure AND register, which the stage table puts at 44.6% + 3.8% of wall clock. But the
    /// failure this exists to prevent is "re-run it and get a different reference frame": the
    /// reference is picked by composite PSF score independently per run, so a different reference is
    /// a different canvas origin and orientation, and two layers that do not overlay at all. A screen
    /// combine of those is meaningless rather than merely inconsistent.</para>
    ///
    /// <para><b>Three things are pinned</b>, in increasing order of how badly they bite: the frame
    /// LIST (a frame one layer dropped must not silently contribute to the other, or the layers differ
    /// in depth and noise); the per-frame TRANSFORM (a starless plate has no quads and cannot be
    /// star-registered at all, so its transform has to come from the original it was derived from);
    /// and the REFERENCE frame.</para>
    ///
    /// <para><b>Identity is a digest of the DATA section, never a path and never an mtime.</b> The
    /// 2026-08-25 SITEELEV amendment rewrote 525 headers and changed every mtime without touching a
    /// pixel, and star positions depend only on pixels, so an mtime key would have invalidated a whole
    /// archive for a header edit. The path travels alongside because it is what a human reads in a
    /// log, but a frame is never matched on it.</para>
    ///
    /// <para>Detection parameters are recorded because a star list found at one threshold is not the
    /// list found at another, so transforms derived under different settings are not interchangeable.</para>
    /// </summary>
    public sealed record StackManifest(
        int SchemaVersion,
        string Slug,
        string CreatedBy,
        DateTimeOffset CreatedUtc,
        string ReferencePath,
        string ReferenceDigest,
        float SnrMin,
        int MinStars,
        ManifestFrame[] Frames,
        ManifestGateLimits? GateLimits = null)
    {
        public const int CurrentSchemaVersion = 1;

        /// <summary>
        /// Whether it is a mosaic's (<see cref="StackingOptions.Mosaic"/>). The lights of one lie bent on its canvas, and a frame's
        /// <see cref="ManifestFrame.StarTransform"/> says only about where that is, so no stack is built from it. Absent from a manifest that is none.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsMosaic { get; init; }

        /// <summary>Sidecar path for a master: <c>master_foo.fits</c> -&gt; <c>master_foo.manifest.json</c>, named as its maps are
        /// (<see cref="IntegrationFitsWriter.SidecarBaseOf"/>).</summary>
        public static string PathFor(string masterFitsPath)
            => IntegrationFitsWriter.SidecarBaseOf(masterFitsPath) + ".manifest.json";

        /// <summary>
        /// Digest over the first image HDU's DATA section, via <see cref="ContentDigest"/> (which
        /// carries the reasoning about why this is not a cryptographic hash).
        ///
        /// <para>The DATA section rather than the file, which is the whole point: the 2026-08-25
        /// SITEELEV amendment rewrote 525 headers and changed every mtime without touching a pixel,
        /// and star positions depend only on pixels. XISF draws the same line, checksumming data
        /// blocks rather than whole units.</para>
        ///
        /// <para>Walks HDUs the way every reader does (see <c>FitsHduExtensions</c>): a tile-compressed
        /// or multi-extension file opens with an empty primary, so stopping at the first END would
        /// digest zero bytes for all of them and make every such file identical.</para>
        /// </summary>
        public static string DigestData(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            while (true)
            {
                var shape = (Naxis: -1L, Bitpix: 0L, Npix: 1L);
                // A header is followed to its END however long it is, as this reader always has: the file's own end is
                // what bounds it. A file that ends inside a header has nothing to digest.
                if (FitsHeaderBlocks.WalkCards(fs, ref shape, static (ReadOnlySpan<byte> bytes, ref (long Naxis, long Bitpix, long Npix) hdu) =>
                    {
                        var card = Encoding.ASCII.GetString(bytes);
                        if (card[8] != '=')
                        {
                            return false;
                        }
                        var key = card.AsSpan(0, 8).Trim();
                        var val = card.AsSpan(10, 20).Trim();
                        if (key.SequenceEqual("BITPIX"))
                        {
                            _ = long.TryParse(val, out hdu.Bitpix);
                        }
                        else if (key.SequenceEqual("NAXIS"))
                        {
                            _ = long.TryParse(val, out hdu.Naxis);
                        }
                        else if (key.StartsWith("NAXIS") && long.TryParse(val, out var axis))
                        {
                            hdu.Npix *= axis;
                        }
                        return false;
                    }, maxBlocks: int.MaxValue) is not FitsHeaderBlocks.Walk.End)
                {
                    return "";
                }

                if (shape.Naxis <= 0)
                {
                    // NAXIS=0 is an empty HDU with no data unit, so the next block starts the next
                    // header. This is the normal shape of an fpack primary.
                    continue;
                }

                var dataBytes = Math.Abs(shape.Bitpix) / 8 * shape.Npix;
                return ContentDigest.OfStream(fs, dataBytes);
            }
        }

        /// <summary>Writes atomically. A half-written manifest that still parses is worse than none:
        /// the next run would build its layer from a truncated frame list and the combine would look
        /// perfectly fine while being shallower on one side.</summary>
        public async Task WriteAsync(string path, CancellationToken cancellationToken = default)
        {
            var tmp = path + ".tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(fs, this, StackManifestJsonContext.Default.StackManifest, cancellationToken);
            }
            File.Move(tmp, path, overwrite: true);
        }

        public static async Task<StackManifest?> TryReadAsync(string path, CancellationToken cancellationToken = default)
        {
            if (!File.Exists(path))
            {
                return null;
            }
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await JsonSerializer.DeserializeAsync(fs, StackManifestJsonContext.Default.StackManifest, cancellationToken);
        }

        /// <summary>The matched frames keyed by data digest, which is what a consuming run selects on.</summary>
        public Dictionary<string, ManifestFrame> MatchedByDigest()
        {
            var byDigest = new Dictionary<string, ManifestFrame>(Frames.Length, StringComparer.Ordinal);
            foreach (var frame in Frames)
            {
                if (frame.Fate is FrameFate.Matched && frame.DataDigest.Length > 0)
                {
                    byDigest[frame.DataDigest] = frame;
                }
            }
            return byDigest;
        }
    }

    // Enums as STRINGS here, unlike the hosting wire contract which is deliberately numeric. This is
    // a file a human reads, and the whole argument for carrying paths alongside digests is legibility;
    // a bare 0 defeats that. It also makes the format reorder-proof: renumbering FrameFate would
    // silently change what every manifest already on disk means.
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UseStringEnumConverter = true,
        // A metric a run did not read is NaN (a light with no stars has no HFD); the file says so by name.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
    [JsonSerializable(typeof(StackManifest))]
    public sealed partial class StackManifestJsonContext : JsonSerializerContext
    {
    }
}
