using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Imaging;
using TianWen.Lib.Extensions;

namespace TianWen.Lib.Devices;

public interface ICameraDriver : IDeviceDriver
{
    bool CanGetCoolerPower { get; }

    bool CanGetCoolerOn { get; }

    bool CanSetCoolerOn { get; }

    bool CanGetCCDTemperature { get; }

    bool CanSetCCDTemperature { get; }

    bool CanGetHeatsinkTemperature { get; }

    bool CanStopExposure { get; }

    bool CanAbortExposure { get; }

    bool CanFastReadout { get; }

    bool CanSetBitDepth { get; }

    bool CanPulseGuide { get; }

    /// <summary>
    /// True when an RA pulse and a Dec pulse may be in flight at the same time on this camera's
    /// ST-4 port. See
    /// <see cref="IMountDriver.CanPulseGuideSimultaneously"/> for the full reasoning.
    /// </summary>
    /// <remarks>
    /// An ST-4 port is four independent relay lines, so the CABLE can always carry a diagonal pulse.
    /// That does not settle it: a camera that delegates to a coupled mount inherits the mount's
    /// answer, and an SDK that serialises its own guide calls cannot deliver one whatever the wiring
    /// says.
    /// </remarks>
    bool CanPulseGuideSimultaneously { get; }

    /// <summary>
    /// True if the camera supports mirror lockup (MLU) control.
    /// When supported, <see cref="GetMirrorLockupAsync"/> and <see cref="SetMirrorLockupAsync"/>
    /// can be used to read/write the setting. Primarily relevant for Canon DSLRs.
    /// </summary>
    bool CanMirrorLockup => false;

    /// <summary>
    /// True if <see cref="Gain"/> value is supported. Exclusive with <see cref="UsesGainMode"/>.
    /// </summary>
    bool UsesGainValue { get; }

    /// <summary>
    /// True if <see cref="Gain"/> mode is supported. Exclusive with <see cref="UsesGainValue"/>.
    /// </summary>
    bool UsesGainMode { get; }

    /// <summary>
    /// True if <see cref="Offset"/> value mode is supported. Exclusive with  <see cref="UsesOffsetMode"/>.
    /// </summary>
    bool UsesOffsetValue { get; }

    /// <summary>
    /// True if <see cref="Offset"/> mode is supported. Exclusive with <see cref="UsesOffsetValue"/>.
    /// </summary>
    bool UsesOffsetMode { get; }

    double PixelSizeX { get; }

    double PixelSizeY { get; }

    /// <summary>
    /// Returns the maximum allowed binning for the X camera axis.
    /// </summary>
    short MaxBinX { get; }

    /// <summary>
    /// Returns the maximum allowed binning for the Y camera axis.
    /// </summary>
    short MaxBinY { get; }

    /// <summary>
    /// Sets the binning factor for the X axis, also returns the current value.
    /// </summary>
    int BinX { get; set; }

    /// <summary>
    /// Sets the binning factor for the Y axis, also returns the current value.
    /// </summary>
    int BinY { get; set; }

    /// <summary>
    /// Sets the subframe start position for the X axis (0 based) and returns the current value.
    /// </summary>
    int StartX { get; set; }

    /// <summary>
    /// Sets the subframe start position for the Y axis (0 based). Also returns the current value.
    /// </summary>
    int StartY { get; set; }

    /// <summary>
    /// Sets the subframe width (in binned pixels). Also returns the current value.
    /// </summary>
    int NumX { get; set; }

    /// <summary>
    /// Sets the subframe height (in binned pixels). Also returns the current value.
    /// </summary>
    int NumY { get; set; }

    /// <summary>
    /// Sets the subframe's width and height together (in binned pixels): <see cref="NumX"/> and <see cref="NumY"/> in one
    /// call. A camera that streams reads the size between two frames, so a stream pass that falls between two separate
    /// writes restarts it at the new width and the OLD height, and then again at the size asked for (#2760). A driver whose
    /// stream reads the size while it runs overrides this and publishes both at once.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The size does not fit the binned sensor.</exception>
    void SetFrameSize(int width, int height)
    {
        NumX = width;
        NumY = height;
    }

    /// <summary>
    /// Returns the width of the camera chip in unbinned pixels or a value smaller than 0 when not initialised.
    /// </summary>
    int CameraXSize { get; }

    /// <summary>
    /// Returns the height of the camera chip in unbinned pixels or a value smaller than 0 when not initialised.
    /// </summary>
    int CameraYSize { get; }

    /// <summary>
    /// The hardware constraints on the sub-frame / region-of-interest rectangle (step / alignment / min /
    /// max) in the <see cref="NumX"/> coordinate space. The default is a free rect over the full sensor
    /// (any size, any origin -- ASCOM / Alpaca / the universal fallback); cameras with alignment rules
    /// (ZWO width % 8 / height % 2, QHY, ...) override. The planetary ROI picker snaps the user's chosen
    /// rect to this and clamps it to the sensor, so the UI never encodes a per-vendor rule.
    /// </summary>
    RoiConstraints RoiConstraints => Devices.RoiConstraints.ForSensor(CameraXSize, CameraYSize);

    /// <summary>
    /// The camera's readout modes by name, empty when it has one or does not say. A mode can change the sensor's geometry
    /// (<see cref="CameraXSize"/>, <see cref="PixelSizeX"/>, the bins), so read those again after
    /// <see cref="SetReadoutModeAsync"/>.
    /// </summary>
    IReadOnlyList<string> ReadoutModes => [];

    ValueTask<string?> GetReadoutModeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Switches to the readout mode named <paramref name="value"/>, one of <see cref="ReadoutModes"/> in any case; null changes nothing, and a mode the
    /// camera does not have is refused.
    /// </summary>
    ValueTask SetReadoutModeAsync(string? value, CancellationToken cancellationToken = default);

    ValueTask<bool> GetFastReadoutAsync(CancellationToken cancellationToken = default);

    ValueTask SetFastReadoutAsync(bool value, CancellationToken cancellationToken = default);

    Imaging.Channel? ImageData { get; }

    /// <summary>
    /// Signals that the consumer is done with the current image data returned by <see cref="ImageData"/>.
    /// The camera driver may reuse the backing <c>float[,]</c> arrays for the next exposure.
    /// Must be called after FITS writing and any processing that reads the raw pixel data.
    /// <para>
    /// The default <see cref="GetImageAsync"/> calls this after transferring buffer ownership to the
    /// returned <see cref="Image"/>, so <see cref="ImageData"/> reads null once <see cref="GetImageAsync"/>
    /// returns. If you need the raw <see cref="Imaging.Channel"/> directly, read <see cref="ImageData"/>
    /// <em>before</em> calling <see cref="GetImageAsync"/>.
    /// </para>
    /// </summary>
    void ReleaseImageData();

    /// <summary>
    /// Returns bit depth, usually <see cref="BitDepth.Int8"/> or <see cref="BitDepth.Int16"/> or <see langword="null"/> if camera is not initialised.
    /// Will throw if <see cref="CanSetBitDepth"/> is <see langword="false" /> and an attempt to set value is made.
    /// </summary>
    ValueTask<BitDepth?> GetBitDepthAsync(CancellationToken cancellationToken = default);

    ValueTask SetBitDepthAsync(BitDepth? value, CancellationToken cancellationToken = default);

    /// <summary>
    /// The gain the camera stands at: a number between <see cref="GainMin"/> and <see cref="GainMax"/>, or the place of its name in
    /// <see cref="Gains"/>. <see cref="short.MinValue"/>, never 0, where it has none or cannot say: <c>ReadGainAsync</c>
    /// (<see cref="CameraGainExtensions"/>) answers null for that. A connected camera that does not answer the read throws, as for every status.
    /// </summary>
    ValueTask<short> GetGainAsync(CancellationToken cancellationToken = default);

    ValueTask SetGainAsync(short value, CancellationToken cancellationToken = default);

    short GainMin { get; }

    short GainMax { get; }

    IReadOnlyList<string> Gains { get; }

    async ValueTask<string?> GetGainModeAsync(CancellationToken cancellationToken = default)
    {
        if (Connected && UsesGainMode && Gains.ToList() is { Count: > 0 } gains && await GetGainAsync(cancellationToken) is short idx && idx >= 0 && idx < gains.Count)
        {
            return gains[idx];
        }
        return null;
    }

    async ValueTask SetGainModeAsync(string? value, CancellationToken cancellationToken = default)
    {
        if (Connected && UsesGainMode && Gains.ToList() is { Count: > 0 } gains && value is not null && gains.IndexOf(value) is var idx and <= short.MaxValue)
        {
            await SetGainAsync((short)idx, cancellationToken);
        }
    }

    /// <summary>The offset, as <see cref="GetGainAsync"/> the gain; <see cref="int.MinValue"/> where the camera cannot say (<c>ReadOffsetAsync</c>: null).</summary>
    ValueTask<int> GetOffsetAsync(CancellationToken cancellationToken = default);

    ValueTask SetOffsetAsync(int value, CancellationToken cancellationToken = default);

    int OffsetMin { get; }

    int OffsetMax { get; }

    async ValueTask<string?> GetOffsetModeAsync(CancellationToken cancellationToken = default)
    {
        if (Connected && UsesOffsetMode && Offsets.ToList() is { Count: > 0 } offsets && await GetOffsetAsync(cancellationToken) is int idx && idx >= 0 && idx < offsets.Count)
        {
            return offsets[idx];
        }
        return null;
    }

    async ValueTask SetOffsetModeAsync(string? value, CancellationToken cancellationToken = default)
    {
        if (Connected && UsesOffsetMode && Offsets.ToList() is { Count: > 0 } offsets && value is not null && offsets.IndexOf(value) is var idx)
        {
            await SetOffsetAsync(idx, cancellationToken);
        }
    }

    IReadOnlyList<string> Offsets { get; }

    double ExposureResolution { get; }

    /// <summary>
    /// Reports the maximum ADU value the camera can produce.
    /// </summary>
    int MaxADU { get; }

    /// <summary>
    /// Reports the full well capacity of the camera in electrons, at the current camera settings (binning, SetupDialog settings, etc.)
    /// </summary>
    double FullWellCapacity { get; }

    /// <summary>
    /// Returns the gain of the camera in photoelectrons per A/D unit.
    /// </summary>
    double ElectronsPerADU { get; }

    DateTimeOffset? LastExposureStartTime { get; }

    TimeSpan? LastExposureDuration { get; }

    FrameType LastExposureFrameType { get; }

    SensorType SensorType { get; }

    /// <summary>
    /// Sensor die model name, e.g. "IMX533" or "KAF-8300" (FITS: SENSOR).
    /// Default returns null: drivers with known sensor mappings override this.
    /// </summary>
    string? SensorModelName => null;

    int BayerOffsetX { get; }

    int BayerOffsetY { get; }

    ValueTask<bool> GetImageReadyAsync(CancellationToken cancellationToken = default);

    ValueTask<CameraState> GetCameraStateAsync(CancellationToken cancellationToken = default);

    ValueTask<double> GetCCDTemperatureAsync(CancellationToken cancellationToken = default);

    ValueTask<double> GetHeatSinkTemperatureAsync(CancellationToken cancellationToken = default);

    ValueTask<double> GetCoolerPowerAsync(CancellationToken cancellationToken = default);

    ValueTask<bool> GetCoolerOnAsync(CancellationToken cancellationToken = default);

    ValueTask SetCoolerOnAsync(bool value, CancellationToken cancellationToken = default);

    ValueTask<double> GetSetCCDTemperatureAsync(CancellationToken cancellationToken = default);

    ValueTask SetSetCCDTemperatureAsync(double value, CancellationToken cancellationToken = default);

    ValueTask<bool> GetIsPulseGuidingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns whether mirror lockup is currently enabled.
    /// Only call when <see cref="CanMirrorLockup"/> is <see langword="true"/>.
    /// </summary>
    ValueTask<bool> GetMirrorLockupAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(false);

    /// <summary>
    /// Enables or disables mirror lockup. Equivalent to the camera menu setting.
    /// Only call when <see cref="CanMirrorLockup"/> is <see langword="true"/>.
    /// </summary>
    ValueTask SetMirrorLockupAsync(bool value, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    ValueTask<DateTimeOffset> StartExposureAsync(TimeSpan duration, FrameType frameType = FrameType.Light, CancellationToken cancellationToken = default);

    /// <summary>
    /// Should only be called when <see cref="CanStopExposure"/> is <see langword="true"/>.
    /// </summary>
    ValueTask StopExposureAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Should only be called when <see cref="CanAbortExposure"/> is <see langword="true"/>.
    /// </summary>
    ValueTask AbortExposureAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// STARTS an ST-4 relay pulse and returns once the hardware has been commanded, NOT once the
    /// pulse has finished. Should only be called when <see cref="CanPulseGuide"/> is
    /// <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Same contract as <see cref="IMountDriver.StartPulseGuideAsync(GuideDirection, TimeSpan, CancellationToken)"/>,
    /// which states it in full: the pulse continues after this returns and
    /// <see cref="IsPulseGuidingAsync(CancellationToken)"/> must already answer
    /// <see langword="true"/> by then. Note a camera's ST-4 port drives the MOUNT, so a fake or
    /// coupled camera that delegates to a mount driver inherits whatever that mount does -- it does
    /// not get to have a contract of its own.
    /// </remarks>
    ValueTask StartPulseGuideAsync(GuideDirection direction, TimeSpan duration, CancellationToken cancellationToken = default);

    /// <summary>
    /// The full scale a frame of <paramref name="bitDepth"/> may declare (<see cref="ImageMeta.SensorFullScaleAdu"/>)
    /// from a driver's <paramref name="maxAdu"/>, or null to fall back on the peak observed: for a single exposure's
    /// frame and a video frame alike.
    /// </summary>
    /// <remarks>
    /// Distrusts a contradictory claim: an 8-bit-or-less full scale is only plausible when the container itself is
    /// 8-bit; otherwise stamping it would make the normalisation divide a genuinely near-black dark or bias frame by
    /// 255 and stretch it to near-white. <c>AscomCameraDriver.MaxADU</c> corrects the known ASCOM QHYCCD 255-misreport
    /// at the source (the SharpCap-ported FullWellCapacity workaround), so this is the generic backstop for paths
    /// without such a correction, e.g. an Alpaca server wrapping that same QHY ASCOM driver reports the raw 255.
    /// </remarks>
    internal static float? DeclarableFullScale(int maxAdu, BitDepth bitDepth)
        => maxAdu > 0 && (bitDepth.BitSize <= 8 || maxAdu > byte.MaxValue) ? maxAdu : null;

    /// <summary>
    /// The exposure just taken, as an <see cref="Image"/> whose channels carry the driver's recycled
    /// buffer, or null while no complete frame is available.
    /// </summary>
    /// <remarks>
    /// <b>Frame ownership: convention 1, DRIVER-OWNED and recycled.</b> The caller owns the returned
    /// frame and must <see cref="Image.Release"/> it exactly once, must not read it afterwards, and
    /// must not hold it across an <c>await</c> without <see cref="Image.TryLease"/> -- releasing hands
    /// the pixel array straight back to the camera. See the frame-ownership notes on
    /// <see cref="Image"/>.
    /// </remarks>
    async ValueTask<Image?> GetImageAsync(CancellationToken cancellationToken = default)
    {
        if (!Connected) return null;
        if (!await GetImageReadyAsync(cancellationToken)) return null;
        if (ImageData is not { } channel || channel.Length == 0) return null;
        if (await GetBitDepthAsync(cancellationToken) is not { } bitDepth || !bitDepth.IsIntegral) return null;
        if (LastExposureStartTime is not { } startTime) return null;

        // A read the camera did not answer throws; the frame is worth more than the card it then lacks.
        var ccdTemp = await Logger.CatchAsync(GetCCDTemperatureAsync, cancellationToken, double.NaN);
        var offset = await Logger.CatchAsync(GetOffsetAsync, cancellationToken, int.MinValue);
        var gain = await Logger.CatchAsync(GetGainAsync, cancellationToken, short.MinValue);
        // Only a camera with a choice says which: READOUTM on a single-mode body would name nothing.
        string? readoutMode = null;
        if (ReadoutModes.Count > 1)
        {
            try { readoutMode = await GetReadoutModeAsync(cancellationToken); }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested) { Logger.LogWarning(ex, "Could not read the readout mode of {Camera}", Name); }
        }
        var setCCDTemp = CanSetCCDTemperature ? (float)await Logger.CatchAsync(GetSetCCDTemperatureAsync, cancellationToken, double.NaN) : float.NaN;
        float egain;
        try { egain = (float)ElectronsPerADU; } catch { egain = float.NaN; }
        float? sensorFullScaleAdu;
        try
        {
            sensorFullScaleAdu = DeclarableFullScale(MaxADU, bitDepth);
        }
        catch { sensorFullScaleAdu = null; }

        // Single typed hand-off: the driver's Channel travels whole (per-channel min/max, filter,
        // and, for buffer-recycling drivers, its ref-counted ChannelBuffer) into the Image,
        // whose constructor harvests the buffer ref. No destructure + attach-after-construct.
        var image = new Image(
            [channel],
            bitDepth,
            pedestal: 0f,
            new ImageMeta(
                Name,
                startTime,
                LastExposureDuration ?? TimeSpan.Zero,
                LastExposureFrameType,
                Telescope ?? "",
                (float)PixelSizeX,
                (float)PixelSizeY,
                FocalLength,
                FocusPosition,
                Filter,
                BinX,
                BinY,
                (float)ccdTemp,
                SensorType,
                SensorType == SensorType.RGGB ? BayerOffsetX : 0,
                SensorType == SensorType.RGGB ? BayerOffsetY : 0,
                RowOrder.TopDown,
                (float)(Latitude ?? double.NaN),
                (float)(Longitude ?? double.NaN),
                ObjectName: Target?.Name ?? "",
                Gain: gain,
                Offset: offset,
                SetCCDTemperature: setCCDTemp,
                TargetRA: Target?.RA ?? double.NaN,
                TargetDec: Target?.Dec ?? double.NaN,
                ElectronsPerADU: egain,
                SWCreator: External.SWCreator,
                Aperture: Aperture ?? -1,
                SensorModel: SensorModelName ?? "",
                SensorFullScaleAdu: sensorFullScaleAdu,
                SiteElevation: (float)(SiteElevation ?? double.NaN),
                Guiding: GuideStats
            )
            {
                // Stamped in the ONE place every driver's ImageMeta is built, so a driver that
                // tracks the count gets it recorded without each having to remember. The source
                // travels with the number because a gap only means a dropped frame for one of them.
                FrameSequence = FrameSequence,
                FrameCounterSource = FrameCounterSource,
                DataSection = DataSection,
                BiasSection = BiasSection,
                ReadoutMode = readoutMode,
            }
        );

        // Ownership of the channel buffer transferred to the consumer (no AddRef, the camera's
        // single ref now lives in the Image). When the consumer calls image.Release(), onRelease
        // fires → camera gets the buffer back. Drivers without a buffer keep their ImageData
        // (legacy semantics: e.g. Canon re-wraps on a second call).
        if (channel.Buffer is not null)
        {
            ReleaseImageData(); // camera drops its state; the buffer ref lives in the Image only
        }

        return image;
    }

    #region Image metadata
    string? Telescope { get; set; }

    int FocalLength { get; set; }

    /// <summary>
    /// Effective objective aperture diameter in mm. Denormalised onto the
    /// camera so FITS writers and synthetic-frame renderers don't have to walk
    /// back to the OTA. <c>null</c> = unknown.
    /// </summary>
    int? Aperture { get; set; }

    double? Latitude { get; set; }

    double? Longitude { get; set; }

    /// <summary>
    /// Observatory elevation above mean sea level in metres, denormalised onto the camera from the
    /// mount like <see cref="Latitude"/> and <see cref="Longitude"/>, and written as FITS
    /// <c>SITEELEV</c>. <c>null</c> = unknown.
    ///
    /// <para>Named for the SITE rather than bare <c>Elevation</c> because that word is already taken:
    /// in this codebase elevation also means altitude above the horizon (<c>ElevationTopocentric</c>),
    /// which is a different quantity that varies per target per instant.</para>
    ///
    /// <para>It exists because a TOPOCENTRIC ephemeris is stated for a place. Comet-aligned
    /// registration asks JPL Horizons from the site the frames record, so a frame that omits this
    /// card is answered at sea level -- harmless here (120 m moves a ~3 px diurnal parallax by under
    /// a thousandth of a pixel) but there is no reason to discard a number the mount already knows.</para>
    /// </summary>
    double? SiteElevation { get; set; }

    Filter Filter { get; set; }

    /// <summary>
    /// The focuser's position for the next frame's header (<c>FOCUSPOS</c>), <see cref="FocuserPositions.None"/> when the
    /// camera has no focuser or its read failed: a position can be negative, so no other value says "none" (#1764).
    /// </summary>
    int FocusPosition { get; set; }

    Target? Target { get; set; }

    /// <summary>
    /// How well the just-finished exposure was guided, for the frame's FITS header. Set by the session
    /// immediately before <see cref="GetImageAsync"/>, since the statistic is only complete once the
    /// shutter has closed; <see langword="null"/> (the default) means unguided or unknown and writes no
    /// guiding cards at all.
    /// </summary>
    /// <remarks>
    /// A guiding concept on a camera interface is not where it would go if this were being designed from
    /// nothing. It sits here because this is the established seam for exactly this job: <see cref="Telescope"/>,
    /// <see cref="FocalLength"/>, <see cref="Latitude"/>, <see cref="Filter"/>, <see cref="FocusPosition"/>
    /// and <see cref="Target"/> are all session-stamped facts ABOUT THE FRAME that the camera itself has
    /// no opinion on, and they are here so that <see cref="GetImageAsync"/> -- the one place an
    /// <see cref="Imaging.ImageMeta"/> is built -- can see them. Routing this one somewhere else would buy
    /// a tidier interface at the cost of a second way to get a card into a header, which is the more
    /// expensive mistake.
    /// </remarks>
    Imaging.GuidingStats? GuideStats { get; set; }

    /// <summary>
    /// Which frame this is since the camera was opened, 0 for the first, or -1 when this driver does
    /// not track one. Stamped onto every frame as <see cref="Imaging.ImageMeta.FrameSequence"/>.
    /// </summary>
    /// <remarks>
    /// Default -1 rather than 0 so a driver that never implements this is DISTINGUISHABLE from one
    /// reporting its first frame, which is exactly the frame a consumer most wants to find.
    /// </remarks>
    long FrameSequence => -1;

    /// <summary>
    /// Whether <see cref="FrameSequence"/> is the driver's own count or the camera's, which is what
    /// decides whether a gap in it means a dropped frame. See <see cref="Imaging.FrameCounterSource"/>.
    /// </summary>
    Imaging.FrameCounterSource FrameCounterSource => Imaging.FrameCounterSource.None;

    /// <summary>
    /// The lit sub-raster of the frames this camera is currently producing, in the STORED frame's own
    /// 0-based coordinates, or null when the whole raster is the picture. Stamped as
    /// <see cref="Imaging.ImageMeta.DataSection"/> and written as the IRAF <c>DATASEC</c> card.
    /// </summary>
    /// <remarks>
    /// Null is the common and correct answer: most sensors read out nothing but picture, and an
    /// absent card means "the whole raster", so declaring the full frame on every file would turn a
    /// fact into noise and destroy the one distinction the card exists to make.
    /// </remarks>
    Geometry.PixelRect? DataSection => null;

    /// <summary>
    /// The shielded strip of the frames this camera is currently producing, in the stored frame's own
    /// coordinates, or null when it exposes none. Written as the IRAF <c>BIASSEC</c> card.
    /// </summary>
    /// <remarks>
    /// This is the per-frame black reference, the only part of a frame that says what the bias was
    /// during THAT exposure. It is not necessarily outside <see cref="DataSection"/>.
    /// </remarks>
    Geometry.PixelRect? BiasSection => null;
    #endregion

    /// <summary>
    /// A coolable camera is a camera that is:
    /// <list type="bullet">
    ///   <item>connected</item>
    ///   <item>can get/set cooler power state</item>
    ///   <item>can get either heat-sink or CCD temperature</item>
    /// </list>
    /// Should not throw an exception.
    /// </summary>
    /// <returns>true if camera is a coolable camera</returns>
    bool IsCoolable =>
        Logger.Catch(() => Connected)
        && CanSetCCDTemperature
        && CanGetCoolerOn
        && CanSetCoolerOn
        && (CanGetHeatsinkTemperature || CanGetCCDTemperature);

    /// <summary>
    /// The finest setpoint this camera takes, degrees C: 0 for a continuous one (ASCOM, Alpaca, the fake), 1 for a camera
    /// whose SDK takes whole degrees (every <c>DALCameraDriver</c>), which a fractional setpoint is rounded for.
    /// The cooling ramp holds such a camera to its rate ceiling by timing whole-degree steps, never by a fractional setpoint,
    /// and less tightly than a continuous one: its next setpoint is rounded from the sensor's reading, so a sensor half a degree
    /// behind is given one up to 1.5 C past it for a setpoint's hold (up to 3 C/min over that hold at the 2 C/min default).
    /// ASCOM and Alpaca answer 0 unchecked: one over a whole-degree SDK that truncates would stall at 0 C as the DAL did, and
    /// nothing here detects it (#1921).
    /// </summary>
    double SetpointResolutionC => 0d;

    /// <summary>
    /// The coldest and the warmest setpoint this camera takes, degrees C, or null where it does not say (ASCOM and Alpaca have
    /// no such property: their driver refuses a setpoint itself). Asked through
    /// <see cref="CameraSetpointExtensions"/>, so every caller has the same answer (#426).
    /// </summary>
    (double MinC, double MaxC)? SetpointRangeC => null;

    /// <summary>
    /// How many setpoints in a row a camera may fail to take, or fail to say its temperature for, before the cooling ramp gives up on it; one
    /// transient is tolerated.
    /// </summary>
    const int MaxRefusedSetpoints = 3;

    /// <param name="maxStepC">How far one step moves the setpoint past the sensor's own reading, degrees C (a ramp's rate
    /// ceiling times its step interval); a whole degree, the ramp's step before a ceiling, when not given.</param>
    async ValueTask<CameraCoolingState> CoolToSetpointAsync(SetpointTemp desiredSetpointTemp, double thresPower, SetupointDirection direction, CameraCoolingState coolingState, double maxStepC = 1d, CancellationToken cancellationToken = default)
    {
        if (IsCoolable)
        {
            double ccdTemp;
            try
            {
                ccdTemp = await this.ReadStatusAsync(GetCCDTemperatureAsync, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Which way to step, and whether the target is reached, is not known without a temperature. Taken as NaN it read as reached,
                // and a warm-up ended on a cold sensor.
                var missed = WithStepMissed(coolingState);
                if (missed.IsRamping)
                {
                    Logger.LogWarning(ex, "Camera {Name} does not say its sensor's temperature; it is asked again at the next setpoint step: {LastError}",
                        Name, ex.Message);
                }
                else
                {
                    Logger.LogWarning(ex, "Camera {Name} did not say its sensor's temperature {Refused} times in a row; giving up on it: {LastError}",
                        Name, missed.RefusedSetpoints, ex.Message);
                }
                return missed;
            }
            var hasCCDTemp = !double.IsNaN(ccdTemp) && ccdTemp is >= -40 and <= 50;
            // The heat sink only helps to choose a warm-up's target, so one that does not answer is one the camera does not have.
            var heatSinkTemp = await Logger.CatchAsync(ct => this.ReadStatusAsync(GetHeatSinkTemperatureAsync, ct), cancellationToken, double.NaN);
            var hasHeatSinkTemp = !double.IsNaN(heatSinkTemp) && heatSinkTemp is >= -40 and <= 50;

            var coolerPower = await Logger.CatchAsyncIf(CanGetCoolerPower, GetCoolerPowerAsync, cancellationToken, double.NaN);
            // TODO: when no heatsink temp, use external temp sensor (e.g. Pegasus Astro) or IWeatherDriver.Temperature as ambient fallback
            var heatSinkOrCCDTemp = hasHeatSinkTemp ? heatSinkTemp : ccdTemp;
            var setpointTemp = desiredSetpointTemp.Kind switch
            {
                SetpointTempKind.Normal => desiredSetpointTemp.TempC,
                SetpointTempKind.CCD when hasCCDTemp && hasHeatSinkTemp => Math.Min(ccdTemp, heatSinkOrCCDTemp),
                SetpointTempKind.CCD when hasCCDTemp && !hasHeatSinkTemp => ccdTemp,
                SetpointTempKind.Ambient => hasHeatSinkTemp ? heatSinkTemp : CameraReading.WarmUpFallbackTargetC,
                _ => double.NaN
            };

            if (double.IsNaN(setpointTemp))
            {
                return new CameraCoolingState(false, 0, false, true);
            }

            // A heat sink warmer than the camera's warmest setpoint (a hot night) is warmed to that setpoint and is done there.
            // A cool-down asked for below its coldest one goes to the coldest and says it did not get there.
            var askedTemp = setpointTemp;
            setpointTemp = this.WithinSetpointRange(setpointTemp);

            CameraCoolingState newState;
            var needsFurtherRamping = direction.NeedsFurtherRamping(ccdTemp, setpointTemp);
            var targetReached = !needsFurtherRamping && (direction is SetupointDirection.Up || !direction.NeedsFurtherRamping(ccdTemp, askedTemp));

            var warmedUp = desiredSetpointTemp.Kind is SetpointTempKind.Ambient && direction is SetupointDirection.Up
                && ccdTemp >= setpointTemp - CameraReading.WarmUpToleranceC;

            if (warmedUp)
            {
                // A warm-up to ambient whose sensor is within CameraReading's tolerance of its target is done, the same line a
                // client's quit question draws between "warm up" and "nothing to warm": the confirmations below exist for a power
                // threshold, and a sensor at ambient has nothing left to mitigate. Confirming it three more steps cost every
                // warm-up 45 s on a warm sensor, which a client's quit waits out.
                newState = coolingState with
                {
                    RefusedSetpoints = 0,
                    IsRamping = false,
                    TargetSetpointReached = true,
                    IsCoolable = true
                };

                Logger.LogInformation("Camera {Name} warmed to its setpoint {SetpointTemp:0.00} °C. Heatsink={HeatSinkTemp:0.00} °C, CCD={CCDTemp:0.00} °C, Power={CoolerPower:0.00}%.",
                    Name, setpointTemp, heatSinkTemp, ccdTemp, coolerPower);
            }
            else if (needsFurtherRamping
                && (double.IsNaN(coolerPower) || !await Logger.CatchAsyncIf(CanGetCoolerOn, GetCoolerOnAsync, cancellationToken) || !direction.ThresholdPowerReached(coolerPower, thresPower))
            )
            {
                // Kept in the range as well as the target: a sensor above the warmest setpoint is one step under itself still above it.
                var actualSetpointTemp = this.WithinSetpointRange(direction.SetpointTemp(ccdTemp, setpointTemp, maxStepC, SetpointResolutionC >= 1d));
                try
                {
                    await SetSetCCDTemperatureAsync(actualSetpointTemp, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One refused write is not the end of a warm-up: said, and tried again at the ramp's next setpoint step. A camera
                    // that refuses MaxRefusedSetpoints in a row is not going to take it: it is let go (not ramping, target not reached) and the
                    // ramp goes on with the others. Nothing is thrown; a set that works resets the count.
                    // The cooler is not switched on for it, which would drive the sensor to whatever setpoint the camera still holds.
                    var missed = WithStepMissed(coolingState);
                    if (missed.IsRamping)
                    {
                        Logger.LogWarning(ex, "Camera {Name} did not take the setpoint {ActualSetpointTemp:0.00} °C (CCD={CCDTemp:0.00} °C); it is asked again at the next setpoint step.",
                            Name, actualSetpointTemp, ccdTemp);
                    }
                    else
                    {
                        Logger.LogWarning(ex, "Camera {Name} did not take the setpoint {ActualSetpointTemp:0.00} °C {Refused} times in a row (CCD={CCDTemp:0.00} °C); giving up on it: {LastError}",
                            Name, actualSetpointTemp, missed.RefusedSetpoints, ccdTemp, ex.Message);
                    }
                    return missed;
                }

                // turn cooler on if required
                string coolerPrev;
                if (await Logger.CatchAsyncIf(CanGetCoolerOn, GetCoolerOnAsync, cancellationToken))
                {
                    coolerPrev = "";
                }
                else
                {
                    coolerPrev = "off -> ";
                    await SetCoolerOnAsync(true, cancellationToken);
                }

                newState = coolingState with
                {
                    RefusedSetpoints = 0,
                    IsRamping = true,
                    ThresholdReachedConsecutiveCounts = 0,
                    TargetSetpointReached = !needsFurtherRamping,
                    IsCoolable = true
                };

                Logger.LogInformation("Camera {Name} setpoint temperature {SetpointTemp:0.00} °C not yet reached, " +
                    "cooling {Direction} stepwise, currently at {ActualSetpointTemp:0.00} °C. " +
                    "Heatsink={HeatSinkTemp:0.00} °C, CCD={CCDTemp:0.00} °C, Power={CoolerPower:0.00}%, Cooler={CoolerStateChange}.",
                    Name, setpointTemp, direction.ToString().ToLowerInvariant(), actualSetpointTemp, heatSinkTemp, ccdTemp, await Logger.CatchAsyncIf(CanGetCoolerPower, GetCoolerPowerAsync, cancellationToken, double.NaN), coolerPrev + (await Logger.CatchAsyncIf(CanGetCoolerOn, GetCoolerOnAsync, cancellationToken) ? "on" : "off")

                );
            }
            else if (coolingState.ThresholdReachedConsecutiveCounts < 3)
            {
                newState = coolingState with
                {
                    RefusedSetpoints = 0,
                    IsRamping = true,
                    ThresholdReachedConsecutiveCounts = coolingState.ThresholdReachedConsecutiveCounts + 1,
                    TargetSetpointReached = targetReached,
                    IsCoolable = true
                };

                Logger.LogInformation("Camera {Name} setpoint temperature {SetpointTemp:0.00} °C or {ThresPower:0.00} % power reached. Heatsink={HeatSinkTemp:0.00} °C, CCD={CCDTemp:0.00} °C, Power={CoolerPower:0.00}%, Cooler={CoolerState}.",
                    Name, setpointTemp, thresPower, heatSinkTemp, ccdTemp, await Logger.CatchAsyncIf(CanGetCoolerPower, GetCoolerPowerAsync, cancellationToken, double.NaN), await Logger.CatchAsyncIf(CanGetCoolerOn, GetCoolerOnAsync, cancellationToken) ? "on" : "off");
            }
            else
            {
                newState = coolingState with
                {
                    RefusedSetpoints = 0,
                    IsRamping = false,
                    TargetSetpointReached = targetReached,
                    IsCoolable = true
                };

                Logger.LogInformation("Camera {Name} setpoint temperature {SetpointTemp:0.00} °C or {ThresPower:0.00} % power reached twice in a row. Heatsink={HeatSinkTemp:0.00} °C, CCD={CCDTemp:0.00} °C, Power={CoolerPower:0.00}%, Cooler={CoolerState}.",
                    Name, setpointTemp, thresPower, heatSinkTemp, ccdTemp, await Logger.CatchAsyncIf(CanGetCoolerPower, GetCoolerPowerAsync, cancellationToken, double.NaN), await Logger.CatchAsyncIf(CanGetCoolerOn, GetCoolerOnAsync, cancellationToken) ? "on" : "off");
            }

            return newState;
        }
        else
        {
            var setpointTemp = desiredSetpointTemp.Kind switch
            {
                SetpointTempKind.Ambient => "ambient",
                SetpointTempKind.CCD => "current sensor",
                _ => $"{desiredSetpointTemp.TempC:0.00} °C"
            };
            Logger.LogWarning("Skipping camera {Name} setpoint temperature {setpointTemp} as we cannot get the current CCD temperature or cooling is not supported. Power={CoolerPower:0.00}%, Cooler={CoolerState}.",
                Name, setpointTemp, await Logger.CatchAsyncIf(CanGetCoolerPower, GetCoolerPowerAsync, cancellationToken, double.NaN), await Logger.CatchAsyncIf(CanGetCoolerOn, GetCoolerOnAsync, cancellationToken) ? "on" : "off");

            return new CameraCoolingState(false, 0, false, false);
        }

    }

    /// <summary>
    /// A cooling state after a step that did not happen, since the camera did not say its temperature or did not take the setpoint: neither reached nor
    /// confirming, and no longer ramping once <see cref="MaxRefusedSetpoints"/> steps in a row were lost.
    /// </summary>
    private static CameraCoolingState WithStepMissed(CameraCoolingState before) => before with
    {
        RefusedSetpoints = before.RefusedSetpoints + 1,
        IsRamping = before.RefusedSetpoints + 1 < MaxRefusedSetpoints,
        ThresholdReachedConsecutiveCounts = 0,
        TargetSetpointReached = false,
        IsCoolable = true
    };
}
/// <param name="RefusedSetpoints">How many steps in a row were lost, the camera not taking the setpoint or not saying its temperature; a ramp gives up on the camera at
/// <see cref="ICameraDriver.MaxRefusedSetpoints"/> (#426).</param>
public record struct CameraCoolingState(bool IsRamping, int ThresholdReachedConsecutiveCounts, bool? TargetSetpointReached, bool? IsCoolable, int RefusedSetpoints = 0);

public enum SetpointTempKind : byte
{
    Normal,
    CCD,
    Ambient
}

public record struct SetpointTemp(sbyte TempC, SetpointTempKind Kind);
