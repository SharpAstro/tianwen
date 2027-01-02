using CommunityToolkit.HighPerformance;
using System;
using System.Collections.Immutable;
using System.Diagnostics;
using TianWen.Lib.Geometry;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.ColorCalibration;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Core document model for the astro image viewer. Manages the image lifecycle:
/// loading (FITS, TIFF), debayering, channel extraction, plate solving,
/// and conversion to display-ready RGBA pixels.
/// Stretch is performed entirely on the GPU via shader uniforms.
/// </summary>
public sealed class AstroImageDocument : IPreviewSource
{
    /// <summary>Supported file extensions for the image viewer. <c>.ser</c> is a multi-frame planetary
    /// video handled by <see cref="SerPreviewSource"/> (not this document's file loader), but it is listed
    /// here so folder scan / drag-drop / the file dialog accept it; <see cref="ViewerController"/> routes it.
    /// <c>.fz</c> is an fpack tile-compressed FITS and loads through the same FITS path as the rest.</summary>
    public static readonly ImmutableArray<string> SupportedExtensions = [".fits", ".fit", ".fts", ".fz", ".tif", ".tiff", ".cr2", ".cr3", ".ser"];

    /// <summary>
    /// What the open dialog offers: every supported type at once first (the default), then each family. Extensions are
    /// DIR.Lib's form, without dots and matched on a name's LAST extension, so a <c>.fits.fz</c> file is offered by
    /// <c>fz</c>.
    /// </summary>
    public static readonly ImmutableArray<DIR.Lib.FileDialogFilter> FileDialogFilters =
    [
        new("All supported images", string.Join(';', SupportedExtensions.Select(e => e.TrimStart('.')))),
        new("FITS files", "fits;fit;fts;fz"),
        new("TIFF files", "tif;tiff"),
        new("Canon RAW", "cr2;cr3"),
        new("SER video", "ser"),
    ];

    private string _filePath;

    /// <summary>The file path this document was loaded from, or where that file was renamed to since (<see cref="FollowRename"/>).</summary>
    public string FilePath => Volatile.Read(ref _filePath);

    /// <summary>
    /// The file this document was opened from was renamed under it (a thumbs mark in the Grade section, #1951), so the
    /// document follows: a solve or a reload after the rename reads the file where it now is, its readout source included
    /// (<see cref="IReadoutTileSource.FollowRename"/>, or a released float master could not be read back). Nothing is re-read,
    /// since the pixels are the same file's. One reference write each, so a background reader sees the old path or the new.
    /// The controller's own path-keyed state follows through <see cref="ViewerState.RecordFrameRename"/>.
    /// </summary>
    public void FollowRename(string newPath)
    {
        Volatile.Write(ref _filePath, newPath);
        ReadoutTiles?.FollowRename(newPath);
    }

    /// <summary>Debayered image (or raw image if it is a colour or mono image). This is the permanent base image.</summary>
    public Image UnstretchedImage { get; }

    private FrameFindings _findings;

    /// <summary>
    /// What is known about this frame beyond its pixels (<see cref="IPreviewSource.Findings"/>): its WCS, from
    /// the file or a solve here, and the stars detected in it with their median HFD and FWHM. The stars are
    /// <c>null</c> while detection is in progress, and empty on failure or when none were found.
    /// </summary>
    public FrameFindings Findings => Volatile.Read(ref _findings);

    /// <summary>Records <paramref name="stars"/> as this frame's, with their medians: a detection's result, or
    /// an empty list when one failed.</summary>
    public void RecordStars(StarList stars) => UpdateFindings(static (findings, list) => findings.WithStars(list), stars);

    // A solve and a star detection run on tasks of their own and either can land first, so each change is
    // applied to the record it read and applied again if the other landed in between: neither drops the
    // other's. The next record is built before the exchange, never inside it, and the change is pure, so
    // building it twice costs nothing but the build.
    private void UpdateFindings<TArg>(Func<FrameFindings, TArg, FrameFindings> change, TArg arg)
    {
        var current = Volatile.Read(ref _findings);
        while (true)
        {
            var next = change(current, arg);
            var seen = Interlocked.CompareExchange(ref _findings, next, current);
            if (ReferenceEquals(seen, current))
            {
                return;
            }
            current = seen;
        }
    }

    /// <summary>
    /// Where this document's pixels came from in a LARGER frame, or null when they are the whole frame.
    /// Set when an enhance is run on a cropped view: the pipeline is handed the crop, so the result IS
    /// the crop and there is no border left to hide.
    /// </summary>
    /// <remarks>
    /// The document owning this rather than the viewer holding a flag is what keeps the rules in one
    /// place: the crop button gates on it (there is nothing left to crop), the WCS (<see cref="Findings"/>) has already
    /// been translated by it, and anything wanting the original frame's pixel coordinates adds its
    /// origin. A UI flag would have to be cleared on every path that replaces the document, and the one
    /// that was missed would be a document claiming a crop it does not have.
    /// </remarks>
    public PixelRect? SourceCrop { get; private init; }

    /// <summary>
    /// How many pixel-channels were interpolated at load because no frame's footprint reached them, or
    /// zero for the great majority of images, which have no such pixel.
    /// </summary>
    /// <remarks>
    /// <b>Recorded because the fill is the one thing here that invents a number</b>, and a viewer that
    /// silently interpolates is a viewer you cannot trust a measurement from. It is bounded and local
    /// (each filled pixel is the mean of neighbours that WERE measured, and the canvas ring is never
    /// touched), but "bounded and local" is a reason to do it, not a reason to hide it. On the masters
    /// this was measured over it runs from 35 to 1,856 pixels against nine million, so anything much
    /// larger is worth a second look at the file rather than at the fill.
    /// </remarks>
    public int InteriorHolesFilled { get; private init; }

    /// <summary>
    /// The file's own samples through a small tile cache, for the cursor readout, or null where the document has
    /// no such file: an in-memory frame, a crop, a frame whose interior holes were filled (the file still holds
    /// the NaN), or a format the tile reader does not serve (CR2, gzip, a CMYK TIFF), all of which read the planes.
    /// </summary>
    /// <remarks>
    /// Attached only by <see cref="OpenAsync"/>, which knows the file IS the image: the image is read-only, so
    /// the document can never come to differ from it, and the source drops itself if the file does.
    /// </remarks>
    internal IReadoutTileSource? ReadoutTiles { get; private set; }

    /// <summary>
    /// The file's length and write time when it was opened, set where that file can give the float planes back
    /// (<see cref="EnsurePlanesAsync"/>): every document opened from a file but one whose 8-bit raster rebuilds them in memory.
    /// A document on show may release them only where the readout needs no plane either (<see cref="CanReadBack"/>); one that is
    /// off the screen always may (<see cref="LetPlanesGo"/>).
    /// </summary>
    private (long Length, DateTime LastWriteUtc)? _reloadStamp;

    private static (long Length, DateTime LastWriteUtc)? StampOf(string path)
        => new FileInfo(path) is { Exists: true } info ? (info.Length, info.LastWriteTimeUtc) : null;

    private readonly SemaphoreSlim _reloadGate = new(1, 1);

    /// <summary>How many times the planes were read back from the file, for the tests that pin when that happens.</summary>
    internal int PlaneReloads => Volatile.Read(ref _planeReloads);

    private int _planeReloads;

    /// <summary>
    /// Makes the float planes resident, reading them back from the file when they were released
    /// (<see cref="ReleasePlanesAfterLoad"/>, <see cref="TryReleaseForBudget"/>), and returns the <see cref="PlanesPin"/> that keeps them
    /// so while the caller reads: dispose it when done. A no-op pin for a document with no file to read back from.
    /// </summary>
    /// <remarks>
    /// <para>EVERY on-demand consumer of pixels awaits this first, off the render thread, and holds the pin while it reads:
    /// Calibrate, SPCC, Enhance, a channel toggle or any other texture upload, an export, an auto-crop. A release over the
    /// total budget skips a pinned document. A read of a released image throws
    /// (<see cref="Image.PlanesNeedReload"/>), so one that forgot is a loud failure rather than a disk read hidden
    /// in a getter or a plausible black picture.</para>
    /// <para>One reload serves every caller waiting (a gate, then a second look), and the file is checked against the length
    /// and write time it was opened with: a master a live stack replaced since is another image, and quoting its pixels
    /// under this document's statistics would be a silent wrong answer, so that throws too.</para>
    /// </remarks>
    public async ValueTask<PlanesPin> EnsurePlanesAsync(CancellationToken cancellationToken = default)
    {
        Touch();
        if (_reloadStamp is not { } stamp)
        {
            return PlanesPin.None;
        }

        // The gate orders a pin against a release: a release only looks while it holds the gate, so a pin taken here is
        // either counted before it looks or finds the planes gone and reads them back.
        await _reloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var image = UnstretchedImage;
            if (image.PlanesNeedReload)
            {
                var path = FilePath;
                var tiles = ReadoutTiles;
                await Task.Run(() =>
                {
                    if (StampOf(path) != stamp)
                    {
                        throw new IOException($"{Path.GetFileName(path)} changed on disk since it was opened; open it again to see its pixels.");
                    }

                    if (!image.TryReloadPlanes(() => tiles is null ? ReadAgain(path) : tiles.TryReadImage(out var read) ? read : null))
                    {
                        throw new IOException($"{Path.GetFileName(path)} could not be read back.");
                    }
                }, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _planeReloads);
            }

            Interlocked.Increment(ref _pins);
            return new PlanesPin(this);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="read"/> over the pixels beside the frames and leaves them as it found them: those that were read back from the file for it go there again, unless somebody else is at them by then.
    /// </summary>
    internal async Task ReadPixelsAsync(Func<Image, Task> read, CancellationToken cancellationToken)
    {
        var wereAway = ResidentPlaneBytes == 0;
        using (await EnsurePlanesAsync(cancellationToken).ConfigureAwait(false))
        {
            await read(UnstretchedImage).ConfigureAwait(false);
        }

        if (wereAway && !UnstretchedImage.TryEvictFloatPlanes())
        {
            TryReleaseForBudget();
        }
    }

    private int _pins;
    private long _lastUsedTick;
    private static long s_tick;

    /// <summary>How many pins are outstanding: a document with one is never released.</summary>
    internal int PinCount => Volatile.Read(ref _pins);

    /// <summary>When this document was last asked for pixels or shown, as a counter (greater is more recent), for the LRU order of a release.</summary>
    internal long LastUsedTick => Volatile.Read(ref _lastUsedTick);

    /// <summary>Marks the document as just used, so a release over budget takes the others first.</summary>
    public void Touch() => Volatile.Write(ref _lastUsedTick, Interlocked.Increment(ref s_tick));

    /// <summary>Bytes the float planes hold right now: zero once they are released, or where a raster rebuilds them.</summary>
    internal long ResidentPlaneBytes
        => UnstretchedImage.PlanesResident && !UnstretchedImage.PlanesNeedReload ? PlaneResidencyPolicy.FootprintBytes(UnstretchedImage) : 0;

    /// <summary>Whether the file could give the planes back: one a readout source serves (a plain FITS or a .fz), unchanged since it was opened.</summary>
    internal bool CanReadBack => _reloadStamp is not null && ReadoutTiles is { IsStale: false };

    /// <summary>
    /// Whether the planes can go to the file and come back from it, so that who reads them has to ask for them first. Not those of a document made in
    /// memory, which stay, nor of one whose raster is there to make them again.
    /// </summary>
    internal bool ReadsItsPlanesBack => _reloadStamp is not null;

    /// <summary>Whether the planes went back to a file that is another one by now, so that nothing can show this document any more. Asks the disk: never on the render thread.</summary>
    internal bool HasLostItsPixels() => UnstretchedImage.PlanesNeedReload && StampOf(FilePath) != _reloadStamp;

    // The file's image as the open made it: the same steps over the same file give the same samples, a drizzle's filled holes included.
    private static Image? ReadAgain(string path)
    {
        if (!IsFits(path))
        {
            return Image.TryReadImageFile(path, out var picture) ? picture : null;
        }

        if (!Image.TryReadFitsFile(path, out var image) || image is null)
        {
            return null;
        }

        var unit = image.IsUnitReferred ? image : image.ScaleFloatValuesToUnitInPlace();
        unit.FillInteriorHolesInPlace();
        return unit;
    }

    /// <summary>A test seam: the gate a pin and a release take turns on, so a test can stand in for a consumer arriving.</summary>
    internal SemaphoreSlim ReloadGate => _reloadGate;

    internal void Unpin()
    {
        if (Interlocked.Decrement(ref _pins) == 0 && _isOffTheScreen)
        {
            GivePlanesBack();
        }
    }

    /// <summary>
    /// Releases the float planes to the file for the sake of the TOTAL budget, whatever this document's own size: false when
    /// it cannot be read back, is pinned, is being pinned right now, or has no planes resident to give.
    /// </summary>
    internal bool TryReleaseForBudget() => CanReadBack && TryReleasePlanes();

    // Whether the document is off the screen, so that its planes stay no longer than somebody has a pin on them.
    private volatile bool _isOffTheScreen;

    /// <summary>
    /// The document goes off the screen, and its float planes back to where they came from: its raster in memory, else its file. Now, or when the last
    /// pin on them is let go. Nothing reads a pixel of it any more but an upload or a run, which awaits <see cref="EnsurePlanesAsync"/>, so its size
    /// does not matter, nor whether a readout could do without them. One made in memory keeps them: nothing could give them back.
    /// </summary>
    internal void LetPlanesGo()
    {
        _isOffTheScreen = true;
        GivePlanesBack();
    }

    /// <summary>The document is shown again, so planes that are read back from now on stay. To be said before they are asked for.</summary>
    internal void ComesOnShow() => _isOffTheScreen = false;

    /// <summary>A test seam: done once the planes have gone that a document off the screen was last asked to let go.</summary>
    internal Task PlanesGoing { get; private set; } = Task.CompletedTask;

    private void GivePlanesBack()
    {
        if (UnstretchedImage.TryEvictFloatPlanes() || _reloadStamp is null || UnstretchedImage.PlanesNeedReload)
        {
            return;
        }

        // On a thread of the pool: this one may be the one that draws, and what a draw can still ask of them is taken first, which reads every pixel.
        // The gate is waited for, since whoever holds it may release nothing.
        PlanesGoing = Task.Run(async () =>
        {
            await _reloadGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_isOffTheScreen)
                {
                    ReleaseUnpinnedPlanes();
                }
            }
            finally
            {
                _reloadGate.Release();
            }
        });
    }

    private bool TryReleasePlanes()
    {
        if (!_reloadGate.Wait(0))
        {
            return false;
        }

        try
        {
            return ReleaseUnpinnedPlanes();
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    // To be called with the gate held. A consumer that reads the planes now keeps them; the next release looks again.
    private bool ReleaseUnpinnedPlanes()
    {
        var image = UnstretchedImage;
        if (PinCount > 0 || image.PlanesNeedReload || !image.PlanesResident)
        {
            return false;
        }

        // The one lazy reader of pixels the render thread could reach: taken now, while they are here.
        _ = _planetaryStretch.Value;
        return image.TryEvictForReload();
    }

    /// <summary>A test seam: the budget <see cref="ReleasePlanesAfterLoad"/> measures against, the policy's own by default.</summary>
    internal long PlaneBudgetBytes { get; set; } = PlaneResidencyPolicy.BudgetBytes;

    /// <summary>
    /// Drops the float planes once the load-time readers are done, where the size policy says so
    /// (<see cref="PlaneResidencyPolicy.Decide"/>) and the file can give them back: false for everything else, which
    /// keeps its planes. A raster-backed document is evicted the cheaper way and never reaches here.
    /// </summary>
    internal bool ReleasePlanesAfterLoad()
    {
        var image = UnstretchedImage;
        if (_reloadStamp is null || image.PlanesNeedReload)
        {
            return image.PlanesNeedReload;
        }

        // Only looks while it holds the gate, like TryReleaseForBudget: a pin being taken right now is counted before this
        // reads PinCount, or this finds the gate busy and gives up. A busy gate is a consumer arriving, so false is right.
        if (!_reloadGate.Wait(0))
        {
            return false;
        }

        try
        {
            return PlaneResidencyPolicy.Decide(image, canReload: ReadoutTiles is { IsStale: false }, PlaneBudgetBytes) is PlaneResidency.Release
                && ReleaseUnpinnedPlanes();
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    /// <summary>
    /// A test seam: answer the readout from <see cref="ReadoutTiles"/> even while the planes are resident, which is
    /// the only way to exercise it before a float master's planes can be released.
    /// </summary>
    internal bool ReadoutPrefersFile { get; set; }

    /// <summary>Per-channel statistics computed from the raw image.</summary>
    public ImageHistogram[] ChannelStatistics { get; }

    /// <summary>
    /// The whole mosaic's histogram, for a Bayer frame only; null otherwise. <see cref="ChannelStatistics"/>
    /// holds that frame's R, G and B, so its first entry is no longer the frame -- and the iterative
    /// convergence runs on the luma statistics, which for a mosaic ARE the whole mosaic's, so it needs
    /// the histogram taken the same way.
    /// </summary>
    public ImageHistogram? MosaicHistogram { get; }

    /// <summary>Debayer algorithm actually used when loading this image.</summary>
    public DebayerAlgorithm DebayerAlgorithm { get; }

    /// <summary>Per-channel stretch stats from the processedRawImage image.</summary>
    public ChannelStretchStats[] PerChannelStats { get; }

    /// <summary>Luminance stretch stats (for luma mode). Only populated for color images (>=3 channels).</summary>
    public ChannelStretchStats? LumaStats { get; }

    /// <summary>
    /// Per-channel background values the DISPLAY is solved from (pedestal-subtracted): the average
    /// values of the darkest spatial region, ready to feed into <see cref="Image.StretchValue"/> to get
    /// the post-stretch background level -- or the anchor's, while one is held (see
    /// <see cref="DisplayAnchor"/>).
    /// </summary>
    public float[] PerChannelBackground => Basis._perChannelBackground;

    /// <summary>Luminance background the display is solved from (pedestal-subtracted).</summary>
    public float LumaBackground => Basis._lumaBackground;

    /// <summary>
    /// This frame's OWN measured background, whatever it is being displayed with. Read by the info
    /// panel: a readout is a measurement of the frame in front of the user, and quietly reporting the
    /// anchor's numbers there would be a lie -- the display consistency the carry buys is worth having
    /// only because the readout stays honest about what differs.
    /// </summary>
    public float[] MeasuredPerChannelBackground => _perChannelBackground;

    /// <summary>This frame's own measured luminance background. See <see cref="MeasuredPerChannelBackground"/>.</summary>
    public float MeasuredLumaBackground => _lumaBackground;

    private float[] _perChannelBackground;
    private float _lumaBackground;

    /// <summary>
    /// The frame this document's RUN is anchored to -- the first comparable frame of the folder -- or
    /// <c>null</c> when it starts a run of its own. Set by the viewer while stepping through a folder;
    /// see <see cref="DisplayCarry"/> for what is comparable and why the anchor is a document rather
    /// than a snapshot of its numbers.
    /// </summary>
    /// <remarks>
    /// <para><b>Two things ride on it, and they are carried on different terms.</b> The COLOUR
    /// CALIBRATION is carried whenever an anchor stands: it is the per-run answer (one fit, seconds,
    /// physically shared by frames of one target through one filter on one sensor), and a click in
    /// the file list wants it without asking. The DISPLAY STATISTICS -- the stretch, the backgrounds,
    /// the norm -- are carried only while <see cref="HoldDisplay"/> says so, because a click means
    /// "show me this frame" and a hold means "show me this frame the way you showed that one".</para>
    /// <para>It is a display concern only: the pixels, the star list, the WCS and
    /// <see cref="MeasuredPerChannelBackground"/> are always this frame's own.</para>
    /// </remarks>
    public AstroImageDocument? DisplayAnchor
    {
        get => _displayAnchor;
        // Never itself. Every accessor below takes exactly ONE hop through the anchor, which is what
        // keeps a cycle unrepresentable rather than merely unlikely; a self-reference would defeat the
        // hop silently instead of looping, and is what an over-eager reconcile would write.
        set => _displayAnchor = ReferenceEquals(value, this) ? null : value;
    }

    private AstroImageDocument? _displayAnchor;

    /// <summary>
    /// Whether the DISPLAY statistics are read through <see cref="DisplayAnchor"/> (the user's hold,
    /// <c>Ctrl+H</c>) rather than being this frame's own. The calibration does not ask this; see
    /// <see cref="DisplayAnchor"/>. Written by <see cref="DisplayCarry.Apply"/> beside the anchor.
    /// </summary>
    public bool HoldDisplay { get; internal set; }

    /// <summary>
    /// The document the DISPLAY numbers come from: the anchor while the display is held, else this
    /// frame. Every read through it is a field access, so the single hop can never become a chain.
    /// </summary>
    private AstroImageDocument Basis => HoldDisplay ? _displayAnchor ?? this : this;

    /// <summary>
    /// The document the COLOUR CALIBRATION comes from: the anchor whenever one stands, hold or no
    /// hold. Same single hop as <see cref="Basis"/>.
    /// </summary>
    private AstroImageDocument CalibrationBasis => _displayAnchor ?? this;

    /// <summary>
    /// Whether a display anchor is held, i.e. whether this document's auto-stretch is solved from
    /// ANOTHER document's statistics.
    /// </summary>
    /// <remarks>
    /// Internal for diagnostics rather than reflection (the house rule). It matters because
    /// <see cref="ComputeStretchUniforms"/> reads <c>Basis.PerChannelStats</c> while
    /// <see cref="PerChannelStats"/> is this document's OWN -- so a log that prints the latter can
    /// disagree with what the shader was actually given, which is the one thing a diagnostic must not
    /// do. See viewer-prerelease-fixes P30, where an anchor held across an enhance is one of the
    /// candidate explanations: the enhancer flattens the background, and a curve solved from the
    /// PRE-enhance pixels then has nothing to do with the pixels it is applied to.
    /// </remarks>
    internal bool HasDisplayAnchor => HoldDisplay && _displayAnchor is not null;

    /// <summary>The per-channel statistics <see cref="ComputeStretchUniforms"/> actually solves from.</summary>
    internal ChannelStretchStats[] BasisPerChannelStats => Basis.PerChannelStats;

    /// <summary>Per-channel stretch stats recomputed with star mask exclusion. Only available after star detection.</summary>
    public ChannelStretchStats[]? StarMaskedStats { get; private set; }

    /// <summary>Luminance stretch stats recomputed with star mask exclusion. Only available after star detection.</summary>
    public ChannelStretchStats? StarMaskedLumaStats { get; private set; }

    /// <summary>Time taken for star detection.</summary>
    public TimeSpan StarDetectionDuration { get; private set; }

    /// <summary>
    /// White balance multipliers from Tycho-2 / SPCC color calibration; null until computed. While a
    /// <see cref="DisplayAnchor"/> is held its triple wins, so the fit runs ONCE per run of comparable
    /// frames instead of once per file -- which is the half of P19 the user asked for as "so that they
    /// load faster". The frame's own measurement, if it has one, stays as the fallback.
    /// </summary>
    public (float R, float G, float B)? ColorCalibration => CalibrationBasis._colorCalibration ?? _colorCalibration;

    private (float R, float G, float B)? _colorCalibration;

    /// <summary>The <see cref="ColorCalibrationSummary.Method"/> a photometric fit reports, which is what makes a
    /// calibration fit to multiply into the pixels (<see cref="PhotometricColorCalibration"/>).</summary>
    internal const string SpccMethod = "SPCC";

    /// <summary>The <see cref="ColorCalibrationSummary.Method"/> of an SPCC fit the FILE states (its <c>WB*</c> cards, written
    /// by the stacker that fitted it), so the colour popover says where the calibration came from. Photometric like a fit
    /// made here.</summary>
    internal const string StatedSpccMethod = "SPCC, from the file";

    /// <summary>
    /// Whether this frame's white balance is already IN its pixels (<see cref="ColourCalibration.Applied"/>): an
    /// enhanced master whose broadband SPCC was multiplied into its linear data before the enhance. Such a frame is
    /// shown with an identity calibration and never fitted again, which would fit SPCC on stars the enhance reshaped.
    /// </summary>
    public bool IsColourInPixels => UnstretchedImage.ImageMeta.ColourCalibration is { Applied: true };

    /// <summary>
    /// The calibration the AI enhance multiplies into the linear pixels before any enhancer runs
    /// (<see cref="TianWen.Lib.Imaging.Enhancement.LinearEnhanceProgram.WhiteBalance"/>): this document's SPCC fit, when it has one,
    /// else null. The sky-background estimate stays a display multiplier, and a frame whose balance is already in its pixels has
    /// none left to apply.
    /// </summary>
    public ColourCalibration? PhotometricColorCalibration
        => ColorCalibration is { } wb && ColorCalibrationSummary is { Method: SpccMethod or StatedSpccMethod } summary && !IsColourInPixels
            ? new ColourCalibration(wb.R, wb.G, wb.B, ColourCalibrationSource.Spcc) { White = summary.White ?? default }
            : null;

    /// <summary>
    /// The balance that was measured on this picture's stars, in its pixels or still to be applied, and whether or not it is switched on: it says how strongly the
    /// picture's colours stand beside each other.
    /// </summary>
    private ColourCalibration? BalanceOfItsStars => IsColourInPixels ? UnstretchedImage.ImageMeta.ColourCalibration : PhotometricColorCalibration;

    // What a palette for two lines has to know of this picture, the same for each, and the balance it was read with. Without a look where reading it failed, which is not tried again.
    private LookRead? _paletteLook;

    private sealed record LookRead(PaletteLook? Look, ColourCalibration? Balance);

    /// <summary>
    /// Whether this picture is shown in a palette for two lines under <paramref name="mode"/> and what the palette has to know of it is still to be read off its pixels
    /// (<see cref="ReadPaletteLookAsync"/>). Until then it is shown in the palette alone, its lines mixed and its oxygen as faint as it is.
    /// </summary>
    internal bool LacksPaletteLook(StretchMode mode, bool applyColorCalibration = true)
        => PaletteUnder(mode, applyColorCalibration) is not null && Basis.LacksPaletteLook();

    private bool LacksPaletteLook() => HoldsColours && (_paletteLook is not { } read || read.Balance != BalanceOfItsStars);

    /// <summary>Whether the pixels hold colours: three each, or as a raw mosaic's do, which is one plane here and whose colours are made where it is drawn.</summary>
    internal bool HoldsColours => UnstretchedImage.ChannelCount >= 3 || UnstretchedImage.IsCfaMosaic;

    /// <summary>The palette for two lines that this picture is shown in under <paramref name="mode"/>, or none. Under Auto it is the one the picture asks for itself (<see cref="ImageMeta.Colours"/>).</summary>
    internal LinePalette? PaletteUnder(StretchMode mode, bool applyColorCalibration = true) => Resolved(mode, applyColorCalibration).Palette;

    /// <summary>
    /// The stretch that shows this picture in no palette: <paramref name="on"/> where that lays none, else the default, and for a picture that asks for a palette itself what
    /// the default would be if it did not.
    /// </summary>
    internal StretchMode InNoPalette(StretchMode on, bool applyColorCalibration = true)
        => PaletteUnder(on, applyColorCalibration) is null ? on
            : PaletteUnder(ViewerActions.DefaultStretchMode, applyColorCalibration) is null ? ViewerActions.DefaultStretchMode
            : Resolved(ViewerActions.DefaultStretchMode, applyColorCalibration, PictureColours.Auto);

    /// <summary>Why a palette shows this picture with its lines as the camera mixed them, in a sentence; null where they were taken apart, or nobody has looked yet.</summary>
    internal string? LinesLeftMixed => Basis._paletteLook?.Look?.LeftMixed is { } why ? $"The lines of this picture stay as the camera mixed them: {why}." : null;

    /// <summary>
    /// Reads what a palette for two lines has to know of this picture (<see cref="PaletteLook"/>), where it is shown in that under <paramref name="mode"/> and it is not
    /// known for the balance the picture has. Whoever draws a picture once, into a file or a terminal, awaits this first. Some hundred milliseconds, so never on
    /// the thread that draws.
    /// </summary>
    public async Task ReadPaletteLookAsync(StretchMode mode, bool applyColorCalibration = true, CancellationToken cancellationToken = default)
    {
        if (!LacksPaletteLook(mode, applyColorCalibration))
        {
            return;
        }

        var of = Basis;
        var balance = of.BalanceOfItsStars;
        try
        {
            await of.ReadPixelsAsync(async picture =>
            {
                // The lines are told apart in colours, which a raw mosaic has once it is demosaiced: for this read alone, as the white balance's is.
                var colours = picture.IsCfaMosaic ? await picture.DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: cancellationToken).ConfigureAwait(false) : picture;
                of._paletteLook = new LookRead(await PaletteLook.OfAsync(colours, colours.ImageMeta with { ColourCalibration = balance }, cancellationToken).ConfigureAwait(false), balance);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            of._paletteLook = new LookRead(null, balance);
            throw;
        }
    }

    // Where this picture's dark structures lie, and what it was shown with when they were looked for. Without a map where looking failed, which is not tried again.
    private DustFound? _dust;

    private sealed record DustFound(DustMap? Map, DustSought Under);

    /// <summary>What a picture's dark structures were looked for under. Where two of these agree the picture has the same ones.</summary>
    internal readonly record struct DustSought(StretchUniforms Shown, float Background, bool Starless);

    /// <summary>The dark structures that were found in this picture last, which may be as another stretch showed it (<see cref="LacksDust"/>); null where nobody has looked yet.</summary>
    internal DustMap? Dust => _dust?.Map;

    /// <summary>Whether dark structures can be drawn darker in this picture at all: not in a raw mosaic, whose colours lie in different pixels.</summary>
    public bool CanDarkenDust => !UnstretchedImage.IsCfaMosaic;

    /// <summary>
    /// Whether the dark structures of this picture are to be drawn darker and nobody has looked for them in it as <paramref name="stretch"/> shows it. Never of a raw mosaic, whose colours lie in different
    /// pixels.
    /// </summary>
    /// <param name="stretch">The stretch, with how much darker they are to be drawn (<see cref="StretchUniforms.DustAmount"/>).</param>
    /// <param name="starless">Whether what is stretched is the starless plate of the picture's <see cref="StarSplit"/>.</param>
    internal bool LacksDust(in StretchUniforms stretch, bool starless)
        => stretch.DustAmount > 0f && CanDarkenDust && _dust?.Under != SoughtUnder(stretch, starless);

    /// <summary>Whether <see cref="Dust"/> is what was found under <paramref name="sought"/>, or that looking under it failed.</summary>
    internal bool HasDustFor(in DustSought sought) => _dust?.Under == sought;

    internal DustSought SoughtUnder(in StretchUniforms stretch, bool starless)
        => new(stretch.BeforeTheDust, stretch.ComputePostStretchBackground(PerChannelBackground, LumaBackground), starless);

    /// <summary>
    /// Looks for the dark structures of this picture as <paramref name="stretch"/> shows it, where it lacks them (<see cref="LacksDust"/>), and answers with them; null where none are to be drawn darker. Whoever
    /// draws a picture once, into a file, awaits this first. Some hundred milliseconds, so never on the thread that draws.
    /// </summary>
    public async Task<DustMap?> FindDustAsync(StretchUniforms stretch, bool starless, CancellationToken cancellationToken = default)
    {
        if (!LacksDust(stretch, starless))
        {
            return stretch.DustAmount > 0f ? Dust : null;
        }

        var sought = SoughtUnder(stretch, starless);
        try
        {
            var map = await MakeDustMapAsync(sought, cancellationToken).ConfigureAwait(false);
            _dust = new DustFound(map, sought);
            return map;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _dust = new DustFound(null, sought);
            throw;
        }
    }

    /// <summary>
    /// The dark structures of this picture under <paramref name="sought"/>, handed to the caller and not kept: <see cref="Dust"/> stays as it is. For a second stretch the same picture is shown under, as a
    /// pinned half of a comparison is.
    /// </summary>
    internal async Task<DustMap?> MakeDustMapAsync(DustSought sought, CancellationToken cancellationToken = default)
    {
        DustMap? map = null;
        await ReadPixelsAsync(picture =>
        {
            map = DustMap.Of(picture, sought.Starless ? StarSplit?.Stars : null, sought.Shown, sought.Background);
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        return map;
    }

    /// <summary>
    /// Whether <see cref="ColorCalibration"/> was made through a LINE-SELECTIVE filter, i.e. one that
    /// passes emission lines only. The stars shine through its windows too, so a fit on them is a measurement
    /// there as well (<c>docs/plans/narrowband-colour.md</c>, ADR-14); a guess from the sky is not
    /// (<see cref="CalibrationIsAGuess"/>).
    /// </summary>
    /// <remarks>
    /// Read through <see cref="Basis"/> exactly as the calibration itself is, so a blink run shows every
    /// frame with the answer its anchor gave; a run where one frame disagreed would flicker between two
    /// stretch modes, which is the flicker the carry exists to remove.
    /// </remarks>
    public bool IsNarrowbandColorCalibration => CalibrationBasis._isNarrowbandColorCalibration || _isNarrowbandColorCalibration;

    private bool _isNarrowbandColorCalibration;

    /// <summary>
    /// Whether the calibration on show says nothing about colour: guessed from the sky of a frame that came through a line-selective
    /// filter, which a nebula's lines fill.
    /// </summary>
    public bool CalibrationIsAGuess
        => IsNarrowbandColorCalibration && !IsColourInPixels && ColorCalibrationSummary is not { Method: SpccMethod or StatedSpccMethod };

    /// <summary>
    /// Whether this frame's colour CANNOT be read as a measurement of the sky: its calibration is a guess
    /// (<see cref="CalibrationIsAGuess"/>), or its channels are not independent.
    /// </summary>
    /// <remarks>
    /// The second half is what reaches real files. An HOO composite assigns OIII to green AND blue, so a
    /// three-gain fit is being asked of two measurements; and the composite that prompted this carries no
    /// FILTER, INSTRUME or sensor card at all (Astro Pixel Processor writes its own FILT-1), so the
    /// filter-curve test has nothing to read while the duplicate plane is right there in the pixels.
    /// <para>
    /// Measured once, at construction, off the render thread. <see cref="ComputeStretchUniforms"/> runs
    /// per frame and must never scan a plane.
    /// </para>
    /// </remarks>
    public bool ColourIsNotPhotometric
        => CalibrationIsAGuess || CalibrationBasis._hasDuplicateChannels || _hasDuplicateChannels;

    /// <summary>
    /// Whether this frame's per-channel backgrounds are already level, so nothing downstream should
    /// try to neutralise them a second time.
    /// </summary>
    /// <remarks>
    /// <para><b>Measured, and it replaces a provenance flag that could only ever be right about our
    /// own output.</b> The old <c>BackgroundAlreadyExtracted</c> was set by the enhance path alone, on
    /// the reasoning that inference "needs a threshold nobody can defend". But the frames that most
    /// need the answer are the ones flattened in ANOTHER tool -- every Astro Pixel Processor, Siril or
    /// GraXpert master a user opens -- and those carried nothing, so they got the opposite answer and
    /// had three curves fitted to the noise between channels already in agreement.</para>
    /// <para>The threshold turned out to be defensible after all, because it was already measured: the
    /// enhanced 10P drizzle master that prompted the original rule had its channel medians within 0.15
    /// percent of each other, and the APP HOO composite sits at 0.1 percent. A frame that has not been
    /// levelled is not close -- an uncalibrated OSC sky is percents apart, which is exactly what an
    /// SPCC triple of 1.44 / 1.00 / 1.23 is describing.</para>
    /// <para>Free, which is why no fast path guards it: <see cref="PerChannelStats"/> is populated at
    /// document open because the stretch needs it to render the first frame, so this is a comparison of
    /// three floats already in hand. (A fresh star-masked scan, for reference, is 8.4 ms on a 9.5 MP
    /// three-channel frame.) The medians here are unmasked, which is fine for the question -- the sky
    /// dominates the median -- and star detection later refines the same numbers.</para>
    /// <para>The rule and its tolerance are <see cref="StretchSolver.ChannelsAgree"/>, beside the stats
    /// collector both renderers share: this property was the rule's only home, so the headless render
    /// resolved from three inputs where the viewer used four.</para>
    /// </remarks>
    public bool ChannelsAlreadyAgree => StretchSolver.ChannelsAgree(Basis.PerChannelStats);

    private readonly bool _hasDuplicateChannels;

    // The high-key planetary stretch of this frame (StretchMode.Planetary), the one planetary stack's preview renders with.
    private readonly Lazy<StretchUniforms> _planetaryStretch;

    /// <summary>
    /// Provenance for <see cref="ColorCalibration"/>: which method produced it, how many stars it
    /// stood on, and what it declared white. Null until a calibration has run.
    /// <para>
    /// Set on the SAME assignments as the triple, so the two can never describe different runs. The
    /// numbers used to exist only inside a formatted diagnostic string that went to the log and was
    /// then dropped, which left the UI able to show a multiplier but not a single thing about where
    /// it came from.
    /// </para>
    /// </summary>
    public ColorCalibrationSummary? ColorCalibrationSummary => CalibrationBasis._colorCalibrationSummary ?? _colorCalibrationSummary;

    private ColorCalibrationSummary? _colorCalibrationSummary;

    /// <summary>
    /// Carries <paramref name="from"/>'s colour calibration and its provenance over to this document,
    /// for a document derived from it by a spatial operation (the AI enhance). The enhanced raster is a
    /// different image with its own star list, so the calibration auto-retrigger would otherwise re-fit
    /// SPCC on deconvolved, denoised and recombined pixels and land on a different triple: the frame
    /// rendered right for a moment under the inherited nothing and then took on a new cast when the
    /// re-fit arrived. The measurement made on the original stars is the trustworthy one, and a spatial
    /// operation does not change what white is. Only the WB triple travels; background neutralisation is
    /// re-solved per document, because an enhanced background IS different (the same "share only the WB"
    /// rule the stacking pipeline's plates follow).
    /// </summary>
    public void InheritColorCalibration(AstroImageDocument from)
    {
        if (from.ColorCalibration is not { } wb)
        {
            return;
        }
        InheritColorCalibration(wb, from.ColorCalibrationSummary, from.IsNarrowbandColorCalibration);
    }

    /// <summary>
    /// Takes over the balance of the enhance's result made from this document, where that was measured, or brought to another white, after the
    /// enhance: the stars and the filter are this one's too. A balance that is in the result's pixels came from here, where it still multiplies.
    /// </summary>
    internal void TakeBalanceOf(AstroImageDocument result)
    {
        if (result is { IsEnhanceResult: true, IsColourInPixels: false } && result.ColorCalibration != ColorCalibration)
        {
            InheritColorCalibration(result);
        }
    }

    /// <summary>
    /// Whether this document is the output of the AI enhance, rather than a frame read off disk. Set
    /// by the enhance path beside <see cref="InheritColorCalibration"/>.
    /// </summary>
    /// <remarks>
    /// <para><b>It exists to keep the display anchor off an enhance result.</b>
    /// <see cref="DisplayCarry.AreComparable"/> asks about frame SHAPE -- size, channels, depth,
    /// sensor, filter, object -- and an enhance result matches its original on every one of them, so
    /// it was anchored to the pre-enhance frame like any other frame of the run. That put the
    /// ORIGINAL's statistics behind <see cref="Basis"/>, and the enhancer had just flattened the
    /// background: <see cref="ChannelsAlreadyAgree"/> read three channels percents apart, answered
    /// "not levelled" about a frame that was, and the background got neutralised a second time. A
    /// colour shift, arriving one frame after the enhance landed.</para>
    /// <para><b>Provenance here, unlike <c>BackgroundAlreadyExtracted</c>, is the right shape of
    /// answer.</b> That flag was deleted for asking "has this frame been flattened", which another
    /// tool can do without leaving a trace -- so it had to be measured. This asks "did OUR enhance
    /// produce this document", which nothing else can be the answer to and which is knowable exactly
    /// where it happens.</para>
    /// </remarks>
    public bool IsEnhanceResult { get; private set; }

    /// <summary>
    /// The enhance's star split, kept for the render: the starless plate every display lever acts on, and the linear stars
    /// plate, which the render stretches by its own colour asinh (<see cref="ViewerState.StarStretch"/>) and screens over the
    /// stretched starless picture, as the CLI's <c>--dual-stretch</c> composes them. Null for a frame with no split. The
    /// document's own image stays the recombined master: its statistics, its stars, what Save writes.
    /// </summary>
    public StarSplit? StarSplit { get; private set; }

    /// <summary>Keeps an enhance's stars plate for the render (<see cref="StarSplit"/>), on this document's grid: the starless one is this
    /// document's own image less those stars, so it is not held as well.</summary>
    public void AttachStars(Image stars)
    {
        if (stars.Width != UnstretchedImage.Width || stars.Height != UnstretchedImage.Height || stars.ChannelCount != UnstretchedImage.ChannelCount)
        {
            throw new System.ArgumentException("A star split's stars must be on the document's own grid.", nameof(stars));
        }
        StarSplit = new StarSplit(UnstretchedImage, stars);
    }

    /// <summary>Marks this document as the AI enhance's output. One-way; an enhance result never
    /// becomes an ordinary frame.</summary>
    public void MarkAsEnhanceResult() => IsEnhanceResult = true;

    /// <summary>
    /// Installs a colour calibration measured on another frame, with the provenance that goes with it.
    /// The document overload above is the caller for it; it is separate so a triple that never came
    /// from a loaded document -- a test's, or a future sidecar's -- has one way in rather than a second
    /// assignment path that could set the triple without its summary.
    /// </summary>
    internal void InheritColorCalibration((float R, float G, float B) whiteBalance, ColorCalibrationSummary? summary,
        bool isNarrowband = false)
    {
        _colorCalibration = whiteBalance;
        _colorCalibrationSummary = summary;
        // An enhanced plate is the same light through the same filter, so it inherits how the calibration
        // was arrived at along with the calibration.
        _isNarrowbandColorCalibration = isNarrowband;
    }

    // SPCC in-flight gate. The compute task runs on a thread-pool thread and
    // writes 0 from its finally; Render reads + tries to set 1 from the UI
    // thread. Plain bool would give no memory-ordering guarantee across the
    // boundary AND would race the check-then-set on the UI side, so we use
    // Interlocked + an int (per the project's "Single-flag in-flight gate"
    // convention).
    private int _colorCalibrationInFlight;

    /// <summary>True while an SPCC / Tycho-2 calibration task is in flight for
    /// this document.</summary>
    public bool ColorCalibrationInFlight => Volatile.Read(ref _colorCalibrationInFlight) != 0;

    /// <summary>Atomically claims the in-flight slot. Returns true if the caller
    /// won the race and should start the task; false if another caller is
    /// already running it.</summary>
    public bool TryBeginColorCalibration() =>
        Interlocked.CompareExchange(ref _colorCalibrationInFlight, 1, 0) == 0;

    /// <summary>Marks the SPCC task as no longer in flight. Always called from
    /// the task's finally so a faulted compute still releases the slot. Also records
    /// that an attempt HAPPENED (<see cref="ColorCalibrationAttempted"/>), so the
    /// per-frame auto-retrigger fires once per document rather than every frame when
    /// the fit cannot succeed.</summary>
    public void EndColorCalibration()
    {
        ColorCalibrationAttempted = true;
        Volatile.Write(ref _colorCalibrationInFlight, 0);
    }

    /// <summary>
    /// True once a calibration has been attempted on this document, whether it landed a triple or not.
    /// The auto-retrigger checks it so a document the fit cannot calibrate -- a starless comet layer has
    /// too few stars, and SPCC can decline -- is not re-attempted on every frame, which flickered the
    /// SPCC button's in-flight state. An explicit press (button / W) does not consult it, so the user can
    /// always retry; it resets naturally because a new document is a new instance.
    /// </summary>
    public bool ColorCalibrationAttempted { get; private set; }

    /// <summary>Background neutralization gains from pivot1 sampling (1,1,1) = no neutralization.</summary>
    public (float R, float G, float B)? BackgroundNeutralization { get; set; }

    /// <summary>
    /// The white balance <see cref="BackgroundNeutralization"/> was solved against, so a render using
    /// a different one can decline it. Null means "solved by a caller that set the property directly",
    /// which is treated as matching nothing.
    /// </summary>
    private (float R, float G, float B)? _bnSolvedForWb;

    // --- IPreviewSource (a still image is a single frame) ---
    // ChannelStatistics / PerChannelBackground / LumaBackground / ComputeStretchUniforms above already
    // satisfy the interface implicitly; the geometry, per-frame data, and frame-nav members are explicit
    // so they don't widen this class's public API (the renderer reaches them via the IPreviewSource ref).
    int IPreviewSource.Width => UnstretchedImage.Width;
    int IPreviewSource.Height => UnstretchedImage.Height;
    int IPreviewSource.ChannelCount => UnstretchedImage.ChannelCount;
    SensorType IPreviewSource.SensorType => UnstretchedImage.ImageMeta.SensorType;
    int IPreviewSource.BayerOffsetX => UnstretchedImage.ImageMeta.BayerOffsetX;
    int IPreviewSource.BayerOffsetY => UnstretchedImage.ImageMeta.BayerOffsetY;
    ReadOnlySpan<float> IPreviewSource.GetChannelData(int channel) => UnstretchedImage.GetChannelSpan(channel);
    ImageMeta? IPreviewSource.ImageMeta => UnstretchedImage.ImageMeta;

    // Read from the source raster where there is one. Not an optimisation: this runs on every mouse move,
    // and the indexer restores evicted float planes on access -- so reading it here would rebuild 8-bit
    // planes on the first hover and quietly undo D1 for the whole session. The values are identical rather
    // than close: the plane was normalised by the sample-format maximum from these very bytes, so this is
    // the same division over the same data.
    float IPreviewSource.SampleAt(int channel, int x, int y)
    {
        // A resident plane is free to read, so it answers while it is there; the file answers once the planes
        // are not, which is what lets a float master's planes ever be released (#368). Never the restoring indexer.
        if (ReadoutTiles is { } tiles
            && (ReadoutPrefersFile || !UnstretchedImage.PlanesResident)
            && !UnstretchedImage.TryGetSourceRaster(channel, out _)
            && tiles.TryRead(channel, x, y, out var fromFile))
        {
            return fromFile;
        }

        // Released for a reload and the file would not answer (a file replaced since): an unknown, never the
        // restoring read the planes would throw on, which on the per-move path would take the render thread down.
        if (UnstretchedImage.PlanesNeedReload)
        {
            return float.NaN;
        }

        return SampleAt(UnstretchedImage, channel, x, y);
    }
    int IPreviewSource.FrameCount => 1;
    int IPreviewSource.FrameIndex => 0;
    bool IPreviewSource.SelectFrame(int index) => false;
    bool IPreviewSource.HasTimestamps => false;
    DateTimeOffset IPreviewSource.TimestampOf(int index) => DateTimeOffset.MinValue;

    /// <summary>Per-method cache of computed background-neutralization gains. Switching
    /// method on a loaded document is a dict lookup + uniform write, not a recompute.
    /// Populated lazily by <see cref="ComputeBackgroundNeutralization"/>.</summary>
    private readonly System.Collections.Generic.Dictionary<(Lib.Imaging.BackgroundNeutralizationMethod Method, (float R, float G, float B) WhiteBalance, float[] Background), (float R, float G, float B)> _bnGainsByMethod = new();

    /// <summary>When true, the stretch factor is iteratively adjusted so the post-stretch median converges to <see cref="ConvergenceTarget"/>.</summary>
    public bool UseIterativeConvergence { get; set; }

    /// <summary>Target post-stretch median for iterative convergence (default 0.25, PixInsight STF convention).</summary>
    public double ConvergenceTarget { get; set; } = 0.25;

    /// <summary>Whether the image appears to be already stretched (e.g. processed TIFF). When true, STF should be disabled by default.</summary>
    public bool IsPreStretched { get; }

    /// <summary>
    /// The divisor the file's samples were scaled to [0, 1] by when the document adopted them (its
    /// <c>Image.UnitScaleDivisor</c>), or null where they were on [0, 1] already: see
    /// <see cref="IPreviewSource.FullScaleAdu"/>.
    /// </summary>
    public float? FullScaleAdu { get; private init; }


    /// <summary>Returns true if the given file extension is a supported image format.</summary>
    public static bool IsSupportedExtension(string extension)
        => SupportedExtensions.Any(ext => ext.Equals(extension, StringComparison.OrdinalIgnoreCase));

    private AstroImageDocument(
        string filePath,
        Image image,
        DebayerAlgorithm debayerAlgorithm,
        OpenStatistics statistics,
        WCS? wcs,
        bool isPreStretched)
    {
        _filePath = filePath;
        UnstretchedImage = image;
        DebayerAlgorithm = debayerAlgorithm;
        PerChannelStats = statistics.PerChannelStats;
        LumaStats = statistics.LumaStats;
        _perChannelBackground = statistics.PerChannelBg;
        _lumaBackground = statistics.LumaBg;
        _findings = FrameFindings.Placed(wcs);
        IsPreStretched = isPreStretched;

        // Three histograms for a Bayer mosaic, one per photosite colour taken on the mosaic in place, so
        // the statistics table and the histogram overlay show R, G and B as they would for a debayered
        // frame. The channel rule lives in StretchSolver beside the stretch statistics' own collector,
        // so a document and the live preview cannot drift into disagreeing about what a channel is.
        // Taken in the same walk as the stretch statistics (ComputeStretchStatsAsync), where this used to
        // walk every channel again for them.
        ChannelStatistics = statistics.ChannelStatistics;
        MosaicHistogram = statistics.MosaicHistogram;

        // Measured here for two reasons: the planes are still resident, so it costs a read rather than a
        // rebuild, and it must not happen on the render thread. An ordinary frame exits at the first
        // differing pixel; only a genuinely duplicated pair is scanned in full.
        _hasDuplicateChannels = image.ChannelCount > 1 && image.IndependentChannelCount() < image.ChannelCount;

        // A frame whose balance is already in its pixels is shown as it is: an identity calibration, which is active (so
        // Auto still renders Linked) and makes the calibration pass return before it fits anything. The triple that was
        // multiplied in is kept as the provenance beside it.
        if (image.ImageMeta.ColourCalibration is { Applied: true } inPixels)
        {
            _colorCalibration = (1f, 1f, 1f);
            _colorCalibrationSummary = SummaryOf($"{ColourCalibration.CardOf(inPixels.Source)}, in the pixels", inPixels);
        }

        // The planetary stretch reads two percentiles off every pixel, so it is taken once, and here, off the render thread, for a
        // frame that opens in it (StretchMode.ForFrame); any other frame takes it on the first render that asks.
        _planetaryStretch = new Lazy<StretchUniforms>(() => image.ComputePlanetaryStretchUniforms());
        if (StretchMode.ForFrame(image.ImageMeta, StretchMode.None) is StretchMode.Planetary)
        {
            _ = _planetaryStretch.Value;
        }

        // D1: the stats pass was the last thing that needed the float planes at load, and for a
        // document whose source was 8-bit they are pure duplication of a raster that can rebuild them
        // in memory. Declined for anything without one, so a float master is untouched.
        image.TryEvictFloatPlanes();
    }

    /// <summary>
    /// Creates a document from a live frame someone else owns, such as a session's
    /// <c>LastCapturedImages</c> slot, and leaves that frame exactly as it was: the frame is leased,
    /// copied, and the COPY is adopted.
    /// </summary>
    /// <remarks>
    /// <para><b>Why not <see cref="AdoptImageAsync"/>.</b> Adopting consumes its input and rescales it to
    /// <c>[0, 1]</c> in place, and a live frame is still its owner's: the session has it queued for its
    /// FITS write and runs star detection on it. The TUI's live preview adopted it directly, so the sub
    /// being written could be saved as 0 or 1 ADU, and the camera's recycled buffer ended up inside the
    /// document, where the next exposure would overwrite it.</para>
    /// <para><b>The lease is what makes the copy safe.</b> It holds a reference on every recycled channel
    /// buffer, so the camera cannot reuse the pixels while they are copied, and it is given back the
    /// moment the copy exists, so the owner's release still recycles the frame.</para>
    /// <para>Returns <see langword="null"/> when the frame was already given back before the lease
    /// (superseded): the next frame will show instead, so there is nothing to report.</para>
    /// <para><b>Frame ownership: a BORROW</b>, so the caller keeps whatever it held and releases nothing
    /// here. The copy is self-owned (convention 2), so the document it becomes owes the caller nothing.
    /// See the frame-ownership notes on <see cref="Image"/>.</para>
    /// </remarks>
    public static async Task<AstroImageDocument?> FromLiveFrameAsync(Image frame, CancellationToken cancellationToken = default)
    {
        if (!frame.TryLease(out var lease))
        {
            return null;
        }

        Image copy;
        using (lease)
        {
            copy = lease.Image.Clone();
        }

        return await AdoptImageAsync(copy, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Creates a document from an in-memory <see cref="Image"/> (e.g. from the live
    /// session capture). The document <b>adopts</b> the image: its pixel arrays are
    /// rescaled in place to <c>[0, 1]</c> via <see cref="Image.ScaleFloatValuesToUnitInPlace"/>
    /// to feed the histogram-based stretch stats without re-allocating the canvas.
    /// </summary>
    /// <remarks>
    /// The caller must not retain or use <paramref name="image"/> after this call; 
    /// its pixel data has been mutated to a normalised <c>[0, 1]</c> range while the
    /// original <see cref="Image.MaxValue"/> field is no longer consistent with the
    /// underlying samples on the source instance. Pass a freshly constructed image
    /// you own, or build a document via the file-loading overload instead.
    /// <para><b>Frame ownership: convention 4, a CONSUMED input</b> -- which is what the
    /// <c>Adopt</c> in the name states, per the rule that ownership transfer is visible in the name.
    /// See the frame-ownership notes on <see cref="Image"/>.</para>
    /// </remarks>
    public static async Task<AstroImageDocument> AdoptImageAsync(Image image, DebayerAlgorithm algorithm = DebayerAlgorithm.VNG, WCS? wcs = null, string filePath = "", PixelRect? sourceCrop = null, CancellationToken cancellationToken = default)
    {
        // For Bayer images: skip CPU debayer but normalize to [0,1] so stretch stats
        // match the existing histogram-based computation, and because the shader's VNG thresholds
        // are absolute. The GPU shader demosaics, in whichever branch `algorithm` selects.
        Image viewImage;
        // Auto is resolved HERE, the first point that has the frame to resolve against: the caller is
        // a file load, which cannot know the sensor type before opening it. A document is a still, so
        // the SER answer is not reachable from this path.
        algorithm = algorithm.ResolveAuto(image);

        // Read BEFORE the in-place scaling below, which spends it: the count a sample of 1 stands for, so the
        // pixel readout quotes the file's own counts. Null for a frame already on [0, 1], which has none.
        float? fullScaleAdu = image.IsUnitReferred || image.UnitScaleDivisor <= 0f ? null : image.UnitScaleDivisor;

        DebayerAlgorithm actualAlgorithm;
        if (image.ImageMeta.SensorType is SensorType.RGGB && algorithm is not DebayerAlgorithm.None)
        {
            // Normalize to [0,1] but don't debayer: GPU shader handles debayer. Asks Image for the
            // verdict rather than re-spelling it, so this and the histogram's float path cannot
            // disagree about what counts as already-normalised.
            viewImage = image.IsUnitReferred
                ? image
                : image.ScaleFloatValuesToUnitInPlace();
            actualAlgorithm = algorithm;
        }
        else
        {
            // Mono/color: normalize in place (no extra allocation)
            viewImage = image.IsUnitReferred
                ? image
                : image.ScaleFloatValuesToUnitInPlace();
            actualAlgorithm = DebayerAlgorithm.None;
        }

        // BEFORE the statistics, so every number the document carries is taken over pixels that have
        // one. A drizzle canvas leaves NaN wherever no drop's footprint reached -- 53 of the 79 masters
        // in one bake, every BayerDrizzle one (issue #250) -- and since 8.0 the auto-crop KEEPS those
        // holes rather than threading a rectangle between them, which is right for the crop and hands
        // every consumer downstream a NaN instead. This is the one place to answer that for all of them:
        // the render would paint it black, a save would write it back out, and each statistic would have
        // to remember to skip it. The canvas RING is never filled, so the crop keeps its evidence.
        //
        // Cheap where it does not apply: a frame with no NaN costs one sequential classify pass and
        // nothing else, no flood and no write, which is the overwhelming majority of what is opened.
        var interiorHolesFilled = viewImage.FillInteriorHolesInPlace();

        var statistics = await ComputeStretchStatsAsync(viewImage, cancellationToken);

        var document = new AstroImageDocument(
            filePath,
            viewImage,
            actualAlgorithm,
            statistics,
            wcs,
            DetectPreStretched(viewImage, statistics.PerChannelStats))
        {
            SourceCrop = sourceCrop,
            InteriorHolesFilled = interiorHolesFilled,
            FullScaleAdu = fullScaleAdu,
        };
        await document.AdoptStatedBalanceAsync(cancellationToken);
        return document;
    }

    /// <summary>
    /// The balance the FILE states becomes this document's calibration, as a fit made here would: ONE source for the
    /// balance a frame is shown with and an enhance puts into its pixels. A master stacked with SPCC (its <c>WB*</c> cards)
    /// therefore opens calibrated, as the CLI's render shows it, and the calibration button reads "SPCC on"; a balance
    /// already in the pixels was installed as identity by the constructor.
    /// </summary>
    private async Task AdoptStatedBalanceAsync(CancellationToken cancellationToken)
    {
        var meta = UnstretchedImage.ImageMeta;
        if (_colorCalibration is not null || meta.ColourCalibration is not { Source: ColourCalibrationSource.Spcc, Applied: false } stated)
        {
            return;
        }
        var lineSelective = await MasterPreviewRenderer.IsLineSelectiveAsync(meta, UnstretchedImage.ChannelCount, cancellationToken).ConfigureAwait(false);
        InheritColorCalibration((stated.R, stated.G, stated.B), SummaryOf(StatedSpccMethod, stated), lineSelective);
    }

    // What the colour popover says of a balance a file states: how it was made, and the white it holds where stars were asked.
    private static ColorCalibrationSummary SummaryOf(string method, ColourCalibration balance)
        => balance.Source is ColourCalibrationSource.Spcc
            ? new ColorCalibrationSummary(method, balance.R, balance.G, balance.B, StarCount: 0, Tycho2ColorCalibration.WhiteReference.Of(balance.White).Name) { White = balance.White }
            : new ColorCalibrationSummary(method, balance.R, balance.G, balance.B, StarCount: 0, WhiteReference: null);

    /// <summary>
    /// Whether the balance on show can be brought to another white (<see cref="ChangeWhiteAsync"/>): one that was measured from stars and is
    /// a display multiplier. One that is in the pixels already is in the stars of an enhance's split too, which a display multiplier does not reach.
    /// </summary>
    public bool CanChangeWhite => !IsColourInPixels && ColorCalibration is not null && ColorCalibrationSummary is { White: not null };

    /// <summary>
    /// Brings the balance on show to <paramref name="white"/>, or for null back to the one it has by itself: the white the file states, else the
    /// one its filter asks for (<see cref="ColourWhite.For"/>). No star is looked at again (<see cref="Tycho2ColorCalibration.WithWhite"/>). Every
    /// frame that shares the balance (<see cref="DisplayAnchor"/>) shows the new one.
    /// </summary>
    /// <returns>Whether anything changed.</returns>
    public async Task<bool> ChangeWhiteAsync(ColourWhite? white, CancellationToken cancellationToken = default)
    {
        if (!CanChangeWhite || ColorCalibration is not { } now || ColorCalibrationSummary is not { White: { } held } summary)
        {
            return false;
        }

        var meta = UnstretchedImage.ImageMeta;
        var wanted = white
            ?? (meta.ColourCalibration is { Source: ColourCalibrationSource.Spcc } own ? own.White : ColourWhite.For(IsNarrowbandColorCalibration));
        if (wanted == held)
        {
            return false;
        }

        var measured = new ColourCalibration(now.R, now.G, now.B, ColourCalibrationSource.Spcc) { White = held };
        var moved = await MasterPreviewRenderer.AgainstWhiteAsync(measured, wanted, meta, cancellationToken).ConfigureAwait(false);
        if (moved.White != wanted)
        {
            return false;
        }

        var basis = CalibrationBasis;
        basis._colorCalibration = _colorCalibration = moved.Gains;
        basis._colorCalibrationSummary = _colorCalibrationSummary = summary with
        {
            R = moved.R,
            G = moved.G,
            B = moved.B,
            White = wanted,
            WhiteReference = Tycho2ColorCalibration.WhiteReference.Of(wanted).Name,
        };
        NeutraliseBackgroundAfterCalibration();
        return true;
    }

    /// <summary>
    /// Opens an image file (FITS or TIFF), applies debayering if needed, and caches stretch statistics.
    /// The debayer result becomes the permanent base image; stretch is done on the GPU.
    /// </summary>
    public static async Task<AstroImageDocument?> OpenAsync(string filePath, DebayerAlgorithm algorithm = DebayerAlgorithm.VNG, CancellationToken cancellationToken = default)
    {
        if (IsFits(filePath))
        {
            return await OpenFitsAsync(filePath, algorithm, cancellationToken);
        }

        // TIFF, CR2, CR3: pure-managed: DIR.Lib TiffReader for TIFF,
        // FC.SDK.Raw for CR2/CR3. No Magick.NET fallback.
        return await OpenImageFileAsync(filePath, cancellationToken);
    }

    private static bool IsFits(string filePath)
        => Path.GetExtension(filePath) is { } ext
            && (ext.Equals(".fits", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".fit", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".fts", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".fz", StringComparison.OrdinalIgnoreCase));

    private static async Task<AstroImageDocument?> OpenFitsAsync(string filePath, DebayerAlgorithm algorithm, CancellationToken cancellationToken)
    {
        if (!Image.TryReadFitsFile(filePath, out var rawImage, out var fileWcs) || rawImage is null)
        {
            return null;
        }

        // If the FITS header didn't have a full CD matrix, try companion ASTAP .ini file
        if (fileWcs is not { HasCDMatrix: true } || fileWcs.Value.IsApproximate)
        {
            var iniPath = Path.ChangeExtension(filePath, ".ini");
            if (WCS.FromAstapIniFile(iniPath) is { HasCDMatrix: true } astapWcs)
            {
                fileWcs = astapWcs;
            }
        }

        // The factor the adoption below multiplies every sample by, read BEFORE it spends the image: the readout
        // reads the file's samples through the same number.
        float? unitScale = rawImage.IsUnitReferred || rawImage.UnitScaleDivisor <= 0f ? null : 1.0f / rawImage.UnitScaleDivisor;

        var document = await AdoptImageAsync(rawImage, algorithm, fileWcs, filePath, cancellationToken: cancellationToken);
        document._reloadStamp = StampOf(filePath);
        // A source only opens a plain or tile-compressed FITS with no fill, which is exactly what a reload reads back the same.
        if (document.InteriorHolesFilled == 0 && ReadoutTileSources.TryOpen(filePath, unitScale, out var tiles)
            && tiles.ChannelCount == document.UnstretchedImage.ChannelCount
            && tiles.Width == document.UnstretchedImage.Width && tiles.Height == document.UnstretchedImage.Height)
        {
            document.ReadoutTiles = tiles;
        }

        return document;
    }

    private static async Task<AstroImageDocument?> OpenImageFileAsync(string filePath, CancellationToken cancellationToken)
    {
        if (!Image.TryReadImageFile(filePath, out var image))
        {
            return null;
        }

        var isPreStretched = Image.DetectPreStretched(image);

        // Image is already normalized to [0,1] by TryReadImageFile. Its statistics are taken exactly as a
        // FITS document's are: this method used to spell the same steps out a second time.
        var statistics = await ComputeStretchStatsAsync(image, cancellationToken);

        // Try companion ASTAP .ini file for WCS
        WCS? wcs = null;
        var iniPath = Path.ChangeExtension(filePath, ".ini");
        if (WCS.FromAstapIniFile(iniPath) is { HasCDMatrix: true } astapWcs)
        {
            wcs = astapWcs;
        }

        var document = new AstroImageDocument(filePath, image, DebayerAlgorithm.None, statistics, wcs, isPreStretched);
        await document.AdoptStatedBalanceAsync(cancellationToken);

        // A TIFF master reads its samples back from the file like a plain FITS (#1853). A raster-backed document (8-bit)
        // already evicts its planes the cheaper way and rebuilds them in memory, so it never takes the file route.
        var ext = Path.GetExtension(filePath);
        var doc = document.UnstretchedImage;
        if (doc.TryGetSourceRaster(0, out _))
        {
            return document;
        }

        document._reloadStamp = StampOf(filePath);
        if ((ext.Equals(".tif", StringComparison.OrdinalIgnoreCase) || ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase))
            && TiffReadoutTiles.TryOpen(filePath, unitScale: null, out var tiles)
            && tiles.ChannelCount == doc.ChannelCount && tiles.Width == doc.Width && tiles.Height == doc.Height)
        {
            document.ReadoutTiles = tiles;
        }

        return document;
    }

    /// <summary>
    /// Whether the pixels have already been through a transfer function, decided from the
    /// WHOLE-IMAGE median this method is handed rather than from a sample.
    ///
    /// <para>Every FITS reaches the viewer through <see cref="AdoptImageAsync"/>, which passed a
    /// hardcoded <c>false</c> here -- so for the entire FITS path this was never detected at all, and
    /// only TIFF/PNG/raw (which run <see cref="Image.DetectPreStretched"/> in OpenImageFileAsync)
    /// ever got it right. A scanned photographic plate, or any already-stretched FITS, therefore
    /// opened with the screen stretch applied ON TOP of a stretch and rendered nearly black.</para>
    ///
    /// <para>The threshold matches <see cref="Image.DetectPreStretched"/> deliberately -- a linear
    /// frame sits near its black point, so a median above 0.2 is not something a linear sub does --
    /// but the INPUT is better. That method medians 1024 contiguous samples from the middle of the
    /// buffer, i.e. one strip across the frame centre, which a bright object dead centre can drag
    /// over the threshold on a perfectly linear image. The median here is the real one, already
    /// computed for the stretch and free to reuse.</para>
    ///
    /// <para>Channel 0 alone, and only for a Bayer mosaic would that be a mosaic channel -- where it
    /// is still the right answer, since a CFA plane has the same distribution as the frame.</para>
    /// </summary>
    private static bool DetectPreStretched(Image image, ChannelStretchStats[] perChannelStats)
        // Bit depth first, for the reason given on CarriesDisplayDataOnly: it is a fact about the
        // container, where the median is an inference from content. Same predicate the TIFF/PNG path
        // consults through Image.DetectPreStretched, so the two cannot answer differently for the
        // same file.
        => image.BitDepth.CarriesDisplayDataOnly
            || (perChannelStats.Length > 0 && perChannelStats[0].Median > 0.2f);

    /// <summary>
    /// Everything a document takes from its pixels at open, taken once: the stretch statistics, the
    /// histograms a display draws, and the sky background the neutralisation levels.
    /// </summary>
    private readonly record struct OpenStatistics(
        ChannelStretchStats[] PerChannelStats,
        ChannelStretchStats? LumaStats,
        float[] PerChannelBg,
        float LumaBg,
        ImageHistogram[] ChannelStatistics,
        ImageHistogram? MosaicHistogram);

    private static async Task<OpenStatistics> ComputeStretchStatsAsync(
        Image processedRawImage, CancellationToken cancellationToken)
    {
        var isRawBayer = processedRawImage.ImageMeta.SensorType is SensorType.RGGB
            && processedRawImage.ChannelCount == 1;

        if (isRawBayer)
        {
            return await ComputeBayerStretchStatsAsync(processedRawImage, cancellationToken);
        }

        var channelCount = processedRawImage.ChannelCount;
        // One walk per channel for its stretch statistics AND the histogram a display draws, the channels
        // in parallel (#631). The histograms used to be a second walk of every channel, in the constructor.
        var (perChannelStats, channelStatistics) = StretchSolver.CollectStats(processedRawImage);

        ChannelStretchStats? lumaStats = null;
        if (channelCount >= 3)
        {
            var (lumaPed, lumaMed, lumaMad) = await processedRawImage.GetLumaStretchStatsAsync(cancellationToken);
            lumaStats = new ChannelStretchStats(lumaPed, lumaMed, lumaMad);
        }

        Span<float> pedestals = stackalloc float[channelCount];
        for (var c = 0; c < channelCount; c++) { pedestals[c] = perChannelStats[c].Pedestal; }
        var (perChannelBg, lumaBg) = processedRawImage.ScanBackgroundRegion(pedestals);

        return new OpenStatistics(perChannelStats, lumaStats, perChannelBg, lumaBg, channelStatistics, MosaicHistogram: null);
    }

    /// <summary>
    /// Computes per-channel stretch stats from a raw Bayer mosaic: R, G and B each over their own
    /// photosites, on the mosaic in place (<see cref="CfaChannel"/>), plus a luminance from the whole
    /// mosaic. Nothing is debayered or split for it.
    /// </summary>
    /// <remarks>
    /// This used to take ONE statistic over the whole mosaic and replicate it three times, on the
    /// argument that the GPU debayer would separate the colours anyway. It does -- and that is the
    /// problem: the shader debayers BEFORE the curve, so a curve positioned by the blend of all four
    /// photosites met three different colours with the same shadows and midtones. Linked and Unlinked
    /// solved identical uniforms on every OSC sub, and background neutralisation had nothing to level.
    /// The sub-3% per-channel white balance was the only thing telling the three apart.
    /// </remarks>
    private static async Task<OpenStatistics> ComputeBayerStretchStatsAsync(
        Image rawImage, CancellationToken cancellationToken)
    {
        // The three colours (one walk each, stretch statistics and histogram together) and the whole mosaic,
        // all at once. The whole mosaic is every photosite with equal weight: a luminance in all but the
        // weighting, and, from the same walk, the histogram a display draws for the mosaic itself, which the
        // constructor used to walk the mosaic again for.
        var coloursTask = Task.Run(() => StretchSolver.CollectStats(rawImage), cancellationToken);
        var wholeTask = Task.Run(() => rawImage.GetStats(0), cancellationToken);
        await Task.WhenAll(coloursTask, wholeTask);
        var colours = await coloursTask;
        var (mosaicHistogram, lumaStats) = await wholeTask;

        Span<float> pedestals = stackalloc float[1];
        pedestals[0] = lumaStats.Pedestal;
        var (perChannelBg, lumaBg) = rawImage.ScanBackgroundRegion(pedestals);
        // ScanBackgroundRegion already demosaics 1-channel RGGB into proper
        // per-channel (R, G, B) medians for Bayer images. Use them directly --
        // replicating bg[0] (just R) here would discard G and B, giving
        // ComputeGains an all-identical input and producing (1,1,1) gains so
        // bg neutralization had no visible effect on raw Bayer lights.
        var bg3 = perChannelBg.Length >= 3
            ? new[] { perChannelBg[0], perChannelBg[1], perChannelBg[2] }
            : new[] { perChannelBg[0], perChannelBg[0], perChannelBg[0] };

        return new OpenStatistics(colours.Stretch, lumaStats, bg3, lumaBg, colours.Histograms, mosaicHistogram);
    }

    /// <summary>
    /// Resolves a <see cref="LumaWeighting"/> profile to the concrete (R,G,B) triple stored
    /// in <see cref="StretchUniforms.LumaWeights"/>. For <see cref="LumaWeighting.SensorMatched"/>
    /// queries <see cref="FilterCurveDatabase"/> for the sensor's broadband response;
    /// falls back to Rec.709 if the database is not loaded or the sensor name cannot be matched.
    /// </summary>
    public (float R, float G, float B) ResolveLumaWeights(LumaWeighting weighting)
        => StretchSolver.ResolveLumaWeights(weighting, UnstretchedImage.ImageMeta);

    /// <summary>
    /// Computes stretch shader uniforms for the current stretch mode and parameters.
    /// Optional knobs mirror the SetiAstro UX: luma weighting profile (Rec.709/601/2020/SensorMatched),
    /// luma-vs-linked blend (only meaningful when <paramref name="mode"/> is
    /// <see cref="StretchMode.Luma"/>), and post-stretch normalize.
    /// </summary>
    public StretchUniforms ComputeStretchUniforms(
        StretchMode mode,
        StretchParameters parameters,
        LumaWeighting weighting = LumaWeighting.Rec709,
        float lumaBlend = 1f,
        bool normalize = false,
        int curvesMode = 0,
        System.ReadOnlySpan<float> curveLut = default,
        float curvesBoost = 0f,
        float curvesMidpoint = 0.25f,
        float hdrAmount = 0f,
        float hdrKnee = 0.8f,
        float bgNeutralizationStrength = 1f,
        (float R, float G, float B)? manualWhiteBalance = null,
        bool applyColorCalibration = true)
    {
        // Through Basis, not `this`: while a DisplayAnchor is held every frame of the run is solved
        // from ONE set of statistics, which is what stops a step between two subs of the same field
        // from re-solving the auto-stretch and flickering. Basis is `this` when nothing is held, so a
        // single open is unchanged.
        var stats = Basis.PerChannelStats;
        var luma = Basis.LumaStats;
        var factor = parameters.Factor;
        var clipping = parameters.ShadowsClipping;
        var weights = ResolveLumaWeights(weighting);

        // White balance enters the pipeline two ways, and manual vs auto WB use them differently:
        //   * stat scaling  -- the AUTO calibration (ColorCalibration) scales the per-channel stats so the
        //     shadow clip stays in the post-WB coordinate space (keeps the background neutral; see the
        //     static overload's doc). This is what makes auto calibration a colour *correction*.
        //   * shader multiply -- uniforms.WhiteBalance, applied per channel in the GLSL/CPU stretch.
        // If the MANUAL WB also scaled the stats, a per-channel auto-normalised stretch (Unlinked / the
        // SER linear default) would re-derive each channel's curve from the scaled stats and *cancel* the
        // multiplier -- the slider would appear to do nothing. So manual WB is applied ONLY as the shader
        // multiply (autoWb scales the stats; autoWb x manual is the multiply), giving a direct, always-
        // visible colour shift. A neutral/null manual triple leaves shaderWb == autoWb, so the existing
        // auto-only numeric path is bit-identical.
        // The toggle gates the RENDER here, not the measurement: switching SPCC off must show the frame
        // as if no calibration existed, and switching it on again must bring the same triple back
        // without a re-fit. It used to gate only the toolbar highlight and the manual-WB stash, so
        // "turning SPCC off" changed nothing on screen.
        var autoWb = applyColorCalibration ? ColorCalibration : null;
        var shaderWb = StretchSolver.ComposeWhiteBalance(autoWb, manualWhiteBalance);

        if (mode is StretchMode.Planetary)
        {
            // planetary stack's preview stretch, from the frame's own percentiles. Only the MANUAL white balance applies: a planet has
            // no stars to calibrate on, and its common scale already keeps the stack's colour as stacked.
            var planetary = Basis._planetaryStretch.Value with
            {
                LumaWeights = weights,
                WhiteBalance = manualWhiteBalance ?? (1f, 1f, 1f),
            };
            return WithDisplayOptions(planetary, lumaBlend, normalize, curvesMode, curveLut, curvesBoost, curvesMidpoint, hdrAmount, hdrKnee);
        }

        mode = Resolved(mode, applyColorCalibration);

        // A palette is laid on lines that are apart, so its stretch goes by the statistics they have then (PaletteLook).
        var look = mode.Palette is not null ? Basis._paletteLook?.Look : null;
        if (look is not null)
        {
            stats = look.Stats;
        }
        else if (UseIterativeConvergence && Basis.StarMaskedStats is { } masked)
        {
            // Star-masked stats have a lower median (stars excluded), so a fixed
            // stretchFactor under-stretches. Convergence compensates by adjusting
            // the factor to hit the target median regardless of which stats are used.
            stats = masked;
            luma = Basis.StarMaskedLumaStats ?? luma;

            var convStats = luma ?? stats[0];
            // The histogram has to be taken over the same pixels as convStats. A mosaic's luma IS the
            // whole mosaic, and ChannelStatistics[0] is its red photosites -- see MosaicHistogram.
            var hist = Basis.MosaicHistogram
                ?? (Basis.ChannelStatistics.Length > 0 ? Basis.ChannelStatistics[0] : null);
            if (hist is not null)
            {
                // For luma convergence the WB scalar is the weighting-profile-weighted
                // average; for channel-0 fallback it's wb.R. Convergence operates in the
                // stat-scaled coordinate space, which only the AUTO WB scales, so this
                // uses autoWb (manual WB is a pure shader multiply and never scales stats).
                var wbScalar = autoWb is { } wb
                    ? (luma is not null ? weights.R * wb.R + weights.G * wb.G + weights.B * wb.B : wb.R)
                    : 1f;

                (factor, _) = Image.ConvergeStretchFactor(
                    hist, convStats.Pedestal, convStats.Median, convStats.Mad,
                    factor, clipping, ConvergenceTarget, whiteBalance: wbScalar);
            }
        }

        // The anchor's observed peak too: NormFactor is 1/MaxValue, so two frames whose brightest
        // pixel differs would otherwise normalise differently before the curve ever ran.
        // The gains are solved for ONE white balance (which is why the WB is in their cache key), so
        // they may only be applied to a render using that same one. Toggling the calibration off used
        // to leave them in place, neutralising a background that nothing was re-tinting any more --
        // measured as 0/181/17 against a neutral 25/25/25.
        var renderWb = autoWb ?? (1f, 1f, 1f);
        (float R, float G, float B)? bgNeut = null;
        if (BackgroundNeutralization is { } bn && _bnSolvedForWb is { } solvedFor && solvedFor == renderWb)
        {
            // Lerp the gain toward identity by `strength`. Cheap: no recompute,
            // no extra uniform, no shader change. effective = (1-s)*1 + s*gain.
            var s = Math.Clamp(bgNeutralizationStrength, 0f, 1f);
            bgNeut = s >= 0.9999f
                ? bn
                : (
                    R: 1f + s * (bn.R - 1f),
                    G: 1f + s * (bn.G - 1f),
                    B: 1f + s * (bn.B - 1f));
        }

        // Passed IN rather than attached afterwards: the shader applies these BEFORE the curve, so
        // the stats that position the curve have to carry them (StretchSolver.Prepared). Attaching
        // them to a finished StretchUniforms is what anchored each channel's curve where its data no
        // longer arrived.
        // Sized by the data's real noise: an enhanced frame's measured noise times what the enhance took out of it.
        var uniforms = ComputeStretchUniforms(mode, new StretchParameters(factor, clipping), stats, luma,
            Basis.UnstretchedImage.MaxValue, autoWb, weights, shaderWb, bgNeut, Basis.UnstretchedImage.ImageMeta.NoiseReduction,
            Basis.UnstretchedImage.IsUnitReferred);
        return WithDisplayOptions(look?.On(uniforms) ?? uniforms, lumaBlend, normalize, curvesMode, curveLut, curvesBoost, curvesMidpoint, hdrAmount, hdrKnee);
    }

    // Resolve the Auto intent here, where both inputs are known: whether this frame is colour, and
    // whether a calibration is actually being applied to it. A calibrated colour frame renders
    // Linked so the WB shows; an uncalibrated one Unlinked so each channel's background neutralises.
    // A balance already IN the pixels (an enhanced master, IsColourInPixels) is a calibration being
    // shown, as the headless render counts it: rendered Unlinked, each channel's own curve undid it,
    // and the enhanced L-Quad Sculptor master came out olive where the CLI rendered it balanced.
    // asked: what the picture is to ask for in place of what it does (ImageMeta.Colours).
    private StretchMode Resolved(StretchMode mode, bool applyColorCalibration, PictureColours? asked = null)
    {
        var isColour = UnstretchedImage.ChannelCount >= 3
            || UnstretchedImage.ImageMeta.SensorType is SensorType.RGGB;
        return mode.ResolveAuto(isColour, (applyColorCalibration && ColorCalibration is not null) || IsColourInPixels, ColourIsNotPhotometric,
            ChannelsAlreadyAgree, asked ?? UnstretchedImage.ImageMeta.Colours);
    }

    // The luma blend and the post-stretch normalisation, which apply to any stretch's uniforms alike.
    private StretchUniforms WithDisplayOptions(StretchUniforms uniforms, float lumaBlend, bool normalize, int curvesMode,
        System.ReadOnlySpan<float> curveLut, float curvesBoost, float curvesMidpoint, float hdrAmount, float hdrKnee)
    {
        if (lumaBlend != 1f)
        {
            uniforms = uniforms with { LumaBlend = System.Math.Clamp(lumaBlend, 0f, 1f) };
        }
        if (normalize)
        {
            var scale = Image.PredictPostStretchMaxScale(
                uniforms,
                Basis.ChannelStatistics.AsSpan(),
                curvesMode: curvesMode,
                curveLut: curveLut,
                curvesBoost: curvesBoost,
                curvesMidpoint: curvesMidpoint,
                hdrAmount: hdrAmount,
                hdrKnee: hdrKnee);
            uniforms = uniforms with { NormalizeScale = scale };
        }
        return uniforms;
    }

    /// <summary>
    /// Computes stretch shader uniforms from stats directly; no <see cref="AstroImageDocument"/> needed.
    /// When <paramref name="whiteBalance"/> is non-null, per-channel stats are scaled by the WB
    /// multipliers before deriving shadows/midtones/rescale, so the shadow clip lands in the
    /// same coordinate space as the post-WB norm in the GLSL stretch loop. Without this
    /// adjustment, channels reduced by WB (e.g. B with wb=0.94) would have their post-WB norm
    /// fall below the un-adjusted shadow and clamp to zero, tinting the bg toward the boosted
    /// channels.
    /// <para>
    /// <paramref name="shaderWhiteBalance"/> is the triple written to <see cref="StretchUniforms.WhiteBalance"/>
    /// (the per-channel shader multiply). It defaults to <paramref name="whiteBalance"/>, so a single-WB
    /// caller is unchanged. Passing a <i>different</i> value decouples the shader multiply from the
    /// stat scaling: that is how a MANUAL WB slider stays visible even in a per-channel auto-normalised
    /// stretch (the manual portion multiplies but does not scale the stats, so the curve can't re-absorb
    /// it), while the AUTO calibration keeps scaling the stats to preserve a neutral background.
    /// </para>
    /// </summary>
    public static StretchUniforms ComputeStretchUniforms(
        StretchMode mode,
        StretchParameters parameters,
        ChannelStretchStats[] perChannelStats,
        ChannelStretchStats? lumaStats,
        float imageMaxValue,
        (float R, float G, float B)? whiteBalance = null,
        (float R, float G, float B)? lumaWeights = null,
        (float R, float G, float B)? shaderWhiteBalance = null,
        (float R, float G, float B)? backgroundNeutralization = null,
        double? noiseScale = null,
        bool imageUnitReferred = false)
    {
        return StretchSolver.ComputeStretchUniforms(
            mode, parameters, perChannelStats, lumaStats, imageMaxValue,
            whiteBalance, lumaWeights, shaderWhiteBalance, backgroundNeutralization, noiseScale, imageUnitReferred);
    }

    /// <summary>
    /// Plate-solves the image using the provided factory.
    /// When the document already has an approximate WCS (from FITS headers or ASTAP .ini),
    /// it is passed as the search origin so that the catalog plate solver can use it.
    /// </summary>
    public async Task<bool> PlateSolveAsync(IPlateSolverFactory solverFactory, CancellationToken cancellationToken = default)
    {
        var imageDim = UnstretchedImage.GetImageDim();
        var result = await solverFactory.SolveFileAsync(FilePath, imageDim, searchOrigin: Findings.Wcs, cancellationToken: cancellationToken);
        if (result.Solution is { } wcs)
        {
            UpdateFindings(static (findings, solved) => findings with { Wcs = solved }, wcs);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Detects stars in the image. Should be called as a background task after loading.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="whileResident">Runs over the image and the stars once they are found, BEFORE they are published to
    /// <see cref="Findings"/> and before the planes are released (<see cref="ReleasePlanesAfterLoad"/>), for a reader that needs both
    /// and is synchronous, such as <see cref="LightGrading"/>: what it records lands before anything shows the stars, so the info
    /// strip never shows a frame's stars without its grade.</param>
    public async Task DetectStarsAsync(CancellationToken cancellationToken = default, Action<Image, StarList>? whileResident = null)
    {
        // The pin is let go in a finally: the viewer cancels the previous document's detection on every open, and a pin
        // a cancelled or failed read kept would hold the planes for the document's life, out of the budget's reach.
        var pin = await EnsurePlanesAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DetectStarsPinnedAsync(whileResident, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            pin.Dispose();
        }

        // Done reading: the release below would skip a document this call still held.
        if (!UnstretchedImage.TryEvictFloatPlanes())
        {
            // No raster to rebuild them from: a float master over the budget goes back to its file instead.
            ReleasePlanesAfterLoad();
        }
    }

    /// <summary>
    /// Finds what the star overlay shows (<see cref="FrameFindings.Marks"/>): the frame's stars first, recorded at once, then the
    /// catalogue's on it. Stars found before are kept, so a plate solution that lands later costs only the catalogue.
    /// A background task: the finder takes seconds on a full frame.
    /// </summary>
    /// <param name="catalogue">Gives the embedded catalogue, asked only for a solved frame; null where the host has none. Never an
    /// installed ASTAP database: the marks of one frame are the same on every computer, and what Tycho-2 has is what an
    /// ordinary frame shows, so a star marked by the catalogue alone means something.</param>
    /// <param name="whenFound">Called once the frame's own stars are recorded, before the catalogue is read.</param>
    public async Task FindStarMarksAsync(Func<CancellationToken, Task<ICelestialObjectDB?>>? catalogue, Action? whenFound = null, CancellationToken cancellationToken = default)
    {
        var findings = Findings;
        if (findings.Marks is not { } marks)
        {
            var pin = await EnsurePlanesAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                marks = StarMarks.OfFrame(FrameStarFinder.Find(UnstretchedImage, findings.MedianFwhm, cancellationToken: cancellationToken),
                    wcs: null, "No catalogue stars yet");
            }
            finally
            {
                pin.Dispose();
            }

            // Given back as a detection gives them back.
            if (!UnstretchedImage.TryEvictFloatPlanes())
            {
                ReleasePlanesAfterLoad();
            }
            UpdateFindings(static (known, found) => known with { Marks = found }, marks);
            whenFound?.Invoke();
        }

        var wcs = Findings.Wcs;
        if (wcs is not { } solution || !CatalogFrameStars.IsSolved(solution))
        {
            marks = StarMarks.OfFrame(marks.Found, wcs, "No catalogue stars: this frame has no plate solution");
        }
        else
        {
            try
            {
                var db = catalogue is null ? null : await catalogue(cancellationToken).ConfigureAwait(false);
                if (db is null)
                {
                    // Said for a person: the reader's own wording names the ASTAP database, which the overlay never asks.
                    marks = StarMarks.OfFrame(marks.Found, wcs, "No catalogue stars: this computer has no star catalogue");
                }
                else
                {
                    var (stars, why) = await CatalogFrameStars.ReadAsync(solution, UnstretchedImage.Width, UnstretchedImage.Height, installed: null, db, cancellationToken).ConfigureAwait(false);
                    marks = stars is null
                        ? StarMarks.OfFrame(marks.Found, wcs, $"No catalogue stars: {why}")
                        : marks.WithCatalogue(stars.Stars, solution, Findings.MedianFwhm);
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Recorded here, with the solution this run asked (read above): so the legend says the read failed and not "yet" for
                // ever, this solution is not asked again, and one that landed meanwhile still is. The caller is told too.
                UpdateFindings(static (known, failed) => known with { Marks = failed },
                    StarMarks.OfFrame(marks.Found, wcs, "No catalogue stars: reading the catalogue failed"));
                throw;
            }
        }
        UpdateFindings(static (known, found) => known with { Marks = found }, marks);
    }

    private async Task DetectStarsPinnedAsync(Action<Image, StarList>? whileResident, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var stars = await UnstretchedImage.FindStarsAsync(
            channel: UnstretchedImage.ReferenceStarChannel, snrMin: 10f, maxStars: 2000, cancellationToken: cancellationToken);
        sw.Stop();

        // The reader runs BEFORE the stars are published: a frame shown with its stars and no grade yet read as "Not graded: no stars
        // found" for as long as the background rescan below and the grade took, which on a 4164 x 2795 light is long enough to see
        // when stepping through a folder.
        whileResident?.Invoke(UnstretchedImage, stars);
        RecordStars(stars);
        StarDetectionDuration = sw.Elapsed;

        if (stars.Count > 0)
        {
            // Re-scan background with star mask for more accurate boost operation
            Span<float> pedestals = stackalloc float[PerChannelStats.Length];
            for (var c = 0; c < PerChannelStats.Length; c++) { pedestals[c] = PerChannelStats[c].Pedestal; }
            var (perChannelBg, lumaBg) = UnstretchedImage.ScanBackgroundRegion(pedestals, squareSize: 48, stars.StarMask);
            _perChannelBackground = perChannelBg;
            _lumaBackground = lumaBg;

            // Recompute stretch stats with star mask exclusion
            if (stars.StarMask is { } mask)
            {
                var isCfa = UnstretchedImage.IsCfaMosaic;
                var maskedStats = new ChannelStretchStats[PerChannelStats.Length];
                for (var c = 0; c < maskedStats.Length; c++)
                {
                    // A mosaic's three slots are its three photosite colours, masked on the mosaic in
                    // place -- the walk that produced PerChannelStats. Replicating slot 0 here used to
                    // put the load-time R/G/B back to one shared curve the moment the stars landed.
                    var (p, m, madd) = isCfa
                        ? UnstretchedImage.GetStarMaskedMedianAndMADScaledToUnit(0, mask, cfa: (CfaChannel)c)
                        : UnstretchedImage.GetStarMaskedMedianAndMADScaledToUnit(c, mask);
                    maskedStats[c] = new ChannelStretchStats(p, m, madd);
                }
                StarMaskedStats = maskedStats;

                if (LumaStats is not null)
                {
                    if (isCfa)
                    {
                        // The whole mosaic, as LumaStats was taken -- and the stride is what makes that
                        // true. Without a `cfa` the walk is a fixed grid from (0, 0), so ANY EVEN stride
                        // sits on one CFA phase for the whole frame and measures a single colour: the
                        // default 4 gave a "luma" that was whichever photosite the origin landed on,
                        // against a LumaStats taken over every photosite at stride 1. Match it.
                        var (lp, lm, lmad) = UnstretchedImage.GetStarMaskedMedianAndMADScaledToUnit(0, mask, pixelStride: 1);
                        StarMaskedLumaStats = new ChannelStretchStats(lp, lm, lmad);
                    }
                    else
                    {
                        StarMaskedLumaStats = maskedStats[0];
                    }
                }
            }
        }

        // The passes above read the float planes, and a read restores them (Image.Planes publishes what it
        // rebuilds), so an 8-bit document left here would hold 12 B/px for the rest of its life instead of
        // the 6 B/px D1' evicted it to. Whatever reads next restores them again, for as long as it needs them.
    }

    /// <summary>
    /// The SKY-BACKGROUND white balance: the fallback, for a frame
    /// <see cref="ComputeSpccColorCalibrationAsync"/> could not calibrate. Returns 1 when it produced a
    /// triple, 0 when it could not, with a diagnostic either way.
    /// </summary>
    /// <remarks>
    /// <para><b>This is NOT the photometric calibration, whatever the name suggests</b>, and this
    /// comment used to claim it was: "Computes Tycho-2 photometric color calibration. Requires
    /// plate-solved WCS and detected stars." It requires neither and matches no catalogue. It takes
    /// the median colour of the darkest 10% of star-masked sky and returns the multipliers that make
    /// that grey. The Tycho-2 fit is <see cref="ComputeSpccColorCalibrationAsync"/>, which
    /// <c>ImageRendererBase.CalibrateColorAsync</c> always tries first; this runs only when that
    /// declines, and it logs which one answered.</para>
    /// <para>The false claim cost a reading of this code on 2026-09-13 that concluded the viewer never
    /// ran SPCC at all, which is the opposite of the truth. A comment that names a different algorithm
    /// from the one below it is worse than no comment, because it is believed.</para>
    /// <para><b>Neither method promises a grey background</b>, and the photometric one deliberately
    /// does not: SPCC makes a star of the white reference's spectrum render neutral, and the sky is
    /// not that spectrum. Even here the answer is a multiplier, which can only cancel a per-channel
    /// offset at one brightness. Background neutralisation
    /// (<see cref="ComputeBackgroundNeutralization"/>) is the step that greys a sky, and it is solved
    /// after the white balance for exactly that reason.</para>
    /// </remarks>
    public async Task<(int MatchCount, string? Diag)> ComputeColorCalibrationAsync(CancellationToken cancellationToken = default)
    {
        if (ColorCalibration.HasValue) return (0, null);
        if (Findings.Stars is not { Count: >= 5 } starList) return (0, "Need ≥5 stars");
        if (starList.StarMask is not { } mask) return (0, "No star mask");

        using var pin = await EnsurePlanesAsync(cancellationToken).ConfigureAwait(false);
        var calibrateImage = UnstretchedImage;
        if (calibrateImage.ChannelCount < 3 && calibrateImage.ImageMeta.SensorType is SensorType.RGGB)
            calibrateImage = await calibrateImage.DebayerAsync(DebayerAlgorithm, cancellationToken: cancellationToken);

        if (calibrateImage.ChannelCount < 3) return (0, "Need color image");

        var wb = await Task.Run(() => ComputeSkyBackgroundWB(calibrateImage, mask), cancellationToken);

        if (wb is not { } w)
            return (0, "No valid bg samples");

        _colorCalibration = (w.R, w.G, w.B);
        // No white reference: a sky-background estimate declares the SKY neutral, which is an
        // assumption about the frame rather than a spectrum, so there is nothing honest to name.
        var summary = new ColorCalibrationSummary(
            "Sky background", w.R, w.G, w.B, StarCount: 0, WhiteReference: null);
        _colorCalibrationSummary = summary;
        NeutraliseBackgroundAfterCalibration();
        return (1, summary.Describe());
    }

    /// <summary>
    /// Re-solves background neutralisation for the calibration just applied, which is the step that
    /// makes a white balance safe to look at.
    /// </summary>
    /// <remarks>
    /// <para><b>A white balance is a per-channel MULTIPLY, so it moves a background that is not at
    /// zero.</b> On the Sag Triplet HOO composite the sky sits at 0.0658 with a MAD of 9.4e-5, and an
    /// SPCC triple of (1.443, 1.000, 1.228) pulls the three channels 0.029 apart -- about 300 MADs.
    /// Nothing downstream can absorb that in Linked mode, where one shared curve serves all three:
    /// the frame rendered as a solid crimson field (measured 169/0/33 against a neutral 25/25/25),
    /// confirmed on the GPU path in the viewer as well as the CPU mirror.</para>
    /// <para>So the neutralisation is not an optional extra here and is not the user's NeutBg
    /// preference: it is the second half of applying a photometric calibration at all, which is the
    /// order PixInsight uses for the same reason. Solved AFTER the white balance, because the gains
    /// are solved so the POST-WB background is neutral.</para>
    /// <para>Best effort by construction: with no star-masked background yet (star detection still
    /// running, or a frame with too few stars) <see cref="ComputeBackgroundNeutralization"/> answers
    /// null and nothing is pinned, which is the pre-calibration behaviour.</para>
    /// </remarks>
    private void NeutraliseBackgroundAfterCalibration() => ComputeBackgroundNeutralization();

    /// <summary>
    /// Computes background neutralization gains from the darkest spatial region.
    /// Results flow through the GPU shader as <see cref="StretchUniforms.BackgroundNeutralization"/>.
    /// Method results are cached per document: switching methods on the same
    /// document hits the cache, never re-walks pixels.
    /// </summary>
    public (float R, float G, float B)? ComputeBackgroundNeutralization(
        Lib.Imaging.BackgroundNeutralizationMethod method = Lib.Imaging.BackgroundNeutralizationMethod.Mean,
        bool applyColorCalibration = true)
    {
        if (PerChannelBackground is not { Length: >= 3 } bg)
            return null;

        // The gains depend on the CALIBRATION as well as the method, because they are solved so the
        // background is neutral AFTER the shader's WB multiply -- so the white balance belongs in the
        // cache key. Keyed on method alone, a calibration landing after the first neutralisation
        // would keep serving gains computed for the previous (or absent) triple: the same
        // stale-cached-projection shape as a palette-derived texture that outlives a theme switch.
        var wb = (applyColorCalibration ? ColorCalibration : null) ?? (1f, 1f, 1f);
        // The BACKGROUND array is part of the key too, by reference, because it is replaced rather than
        // mutated -- by star detection, which re-scans it behind a mask, and by a DisplayAnchor being
        // taken up or dropped. Keyed on method and WB alone, gains solved for a background this frame
        // no longer displays with would go on being served: the same stale-cached-projection shape the
        // WB was already in the key to prevent.
        var key = (method, wb, bg);
        if (!_bnGainsByMethod.TryGetValue(key, out var gains))
        {
            gains = Lib.Imaging.BackgroundNeutralization.ComputeGains(bg, method, wb);
            _bnGainsByMethod[key] = gains;
        }

        // Always pin the chosen method's gain onto the document, even when it
        // happens to be near-identity for this image, so subsequent renders
        // reflect the user's explicit choice rather than a stale value left
        // over from a previously-selected method.
        BackgroundNeutralization = gains;
        // Pinned WITH the white balance they were solved against: the render declines gains solved
        // for a different one rather than applying them to a background nothing is re-tinting.
        _bnSolvedForWb = wb;
        return gains;
    }

    /// <summary>
    /// Computes spectrophotometric color calibration via Pickles SEDs + system throughput.
    /// Falls back to sky-background method if SPCC can't run (no plate solve, no filter data).
    /// </summary>
    /// <param name="db">The star catalogue.</param>
    /// <param name="white">What the balance is to hold to be white; null goes by the filter (<see cref="ColourWhite.For"/>).</param>
    /// <param name="cancellationToken">Cancels the fit.</param>
    public async Task<(int MatchCount, string? Diag)> ComputeSpccColorCalibrationAsync(
        ICelestialObjectDB db, ColourWhite? white = null, CancellationToken cancellationToken = default)
    {
        if (ColorCalibration.HasValue) return (0, null);
        var findings = Findings;
        if (findings.Stars is not { Count: >= 3 } starList) return (0, "Need ≥3 stars");
        if (findings.Wcs is not { HasCDMatrix: true } wcs) return (0, "Need plate-solved WCS");

        // SELF-INIT, the same contract CatalogPlateSolver has for the object DB: any caller works
        // without having remembered to load this upstream. LoadAsync is idempotent and the fast path
        // is one field read, so a warm process pays nothing.
        //
        // This was a bare `if (!IsLoaded) return` guard, and it meant SPCC could never run in the
        // FITS VIEWER at all: only the stacking renderer and the session loop call LoadAsync, so in
        // tianwen-fits the database was always cold, the guard always returned 0, and the caller
        // always fell through to the sky-background estimate. On an already-background-neutralised
        // master that fallback returns ~(1.00, 1.00, 1.00), which is indistinguishable from a
        // successful calibration -- so the failure was invisible from the UI and from the log.
        await FilterCurveDatabase.LoadAsync(cancellationToken);

        using var pin = await EnsurePlanesAsync(cancellationToken).ConfigureAwait(false);
        var calibrateImage = UnstretchedImage;
        if (calibrateImage.ChannelCount < 3 && calibrateImage.ImageMeta.SensorType is SensorType.RGGB)
            calibrateImage = await calibrateImage.DebayerAsync(DebayerAlgorithm, cancellationToken: cancellationToken);

        if (calibrateImage.ChannelCount < 3) return (0, "Need color image");

        var meta = calibrateImage.ImageMeta;
        var channels = await Task.Run(() => FilterCurveDatabase.BuildChannelThroughputs(meta), cancellationToken);
        if (channels is null)
            return (0, $"No throughput for {meta.Instrument}/{meta.SensorModel}/{meta.Filter.FilterNameForFits}");
        var (tsysR, tsysG, tsysB) = channels.Value;

        // Measured here, from the very curves the fit is about to use, rather than from the filter's name. Through an
        // Ha + OIII filter the stars are measured against a star like the Sun where nobody chose a white, and where the fit
        // fails the guess from the sky that follows says nothing (CalibrationIsAGuess), so Auto will not ASSERT it as colour
        // (StretchModeExtensions.ResolveAuto).
        _isNarrowbandColorCalibration = FilterCurveDatabase.IsLineSelective(tsysR, tsysG, tsysB);
        var against = white ?? ColourWhite.For(_isNarrowbandColorCalibration);

        var result = await Task.Run(() =>
            Tycho2ColorCalibration.ComputeSpectrophotometricWhiteBalance(
                calibrateImage, starList, wcs, db, tsysR, tsysG, tsysB,
                whiteReference: Tycho2ColorCalibration.WhiteReference.Of(against), minStars: 3),
            cancellationToken);

        if (result is not { } r)
            return (0, "Insufficient SPCC matches");

        _colorCalibration = (r.R, r.G, r.B);
        var summary = new ColorCalibrationSummary(
            SpccMethod, r.R, r.G, r.B, r.MatchCount, r.WhiteReferenceName) { White = against };
        _colorCalibrationSummary = summary;
        NeutraliseBackgroundAfterCalibration();
        return (r.MatchCount, summary.Describe());
    }

    /// <summary>
    /// Samples the darkest 10% of non-star pixels to find the true sky background color.
    /// Stars and nebulae are brighter and get excluded by the percentile threshold,
    /// so only true sky background contributes to the color estimate.
    /// </summary>
    /// <summary>
    /// Derives an (R, G, B) white-balance triple from the median colour of the
    /// darkest 10% of star-masked sky pixels in a 3-channel image. The
    /// "sky should be grey" assumption: divide G by R and G by B, clamp the
    /// ratios to [0.5, 2], and return them as the multipliers that, applied
    /// to the channels, neutralise the sky cast.
    /// <para>Pure function -- safe to call from headless pipelines (the
    /// stacking E2E uses it as a fallback when SPCC can't run because no
    /// plate-solve / sensor throughput is available). Returns <c>null</c>
    /// when too few clean samples remain after the star-mask exclusion
    /// (&lt; 100) or green collapses to ~0.</para>
    /// </summary>
    public static (float R, float G, float B)? ComputeSkyBackgroundWB(Image image, BitMatrix starMask)
    {
        return StretchSolver.ComputeSkyBackgroundWB(image, starMask);
    }

    /// <summary>
    /// One sample, from the source raster when the image carries one and from the float plane
    /// otherwise. The pixel readout reaches it through <see cref="IPreviewSource.SampleAt"/>
    /// (<c>ViewerActions.ReadPixel</c>).
    /// </summary>
    private static float SampleAt(Image image, int channel, int x, int y)
        => image.TryGetSourceRaster(channel, out var raster)
            ? raster[y * image.Width + x] / 255f
            : image[channel, y, x];
}
