using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Devices;

/// <summary>
/// A camera's gain and its offset, asked in one place: whether it has one, which values it takes, and what it reads, where an unknown is
/// null and never a number. A run asks before it sets one (<c>Session.CameraSettings.cs</c>), and so does every endpoint that changes or
/// shows one. Each is a number out of the camera's range or the place of a name in its list (a Canon's ISO), and a camera can have neither.
/// </summary>
public static class CameraGainExtensions
{
    extension(ICameraDriver camera)
    {
        /// <summary>Whether the camera has a gain to set, as a number or out of a list of names.</summary>
        public bool HasGain => camera.UsesGainValue || camera.UsesGainMode;

        /// <summary>Whether the camera has an offset to set, as a number or out of a list of names.</summary>
        public bool HasOffset => camera.UsesOffsetValue || camera.UsesOffsetMode;

        /// <summary>
        /// Why the camera does not take <paramref name="gain"/>, in words that call it <paramref name="name"/>, or by its own name where that
        /// is null; null where it does take it.
        /// </summary>
        public string? GainRefusal(int gain, string? name = null)
        {
            name ??= camera.Name;
            if (camera.UsesGainValue)
            {
                return gain < camera.GainMin || gain > camera.GainMax ? $"{name} takes a gain between {camera.GainMin} and {camera.GainMax}" : null;
            }
            if (camera.UsesGainMode)
            {
                return gain < 0 || gain >= camera.Gains.Count ? $"{name} takes a gain mode between 0 and {camera.Gains.Count - 1}" : null;
            }
            return $"{name} has no gain to set";
        }

        /// <summary>
        /// Why the camera does not take <paramref name="offset"/>, in words that call it <paramref name="name"/>, or by its own name where
        /// that is null; null where it does take it.
        /// </summary>
        public string? OffsetRefusal(int offset, string? name = null)
        {
            name ??= camera.Name;
            if (camera.UsesOffsetValue)
            {
                return offset < camera.OffsetMin || offset > camera.OffsetMax ? $"{name} takes an offset between {camera.OffsetMin} and {camera.OffsetMax}" : null;
            }
            if (camera.UsesOffsetMode)
            {
                return offset < 0 || offset >= camera.Offsets.Count ? $"{name} takes an offset mode between 0 and {camera.Offsets.Count - 1}" : null;
            }
            return $"{name} has no offset to set";
        }

        /// <summary>The gain the camera reads; null where it has none, or cannot say.</summary>
        public async ValueTask<int?> ReadGainAsync(CancellationToken cancellationToken)
            => camera.HasGain && await camera.GetGainAsync(cancellationToken).ConfigureAwait(false) is var gain && gain != short.MinValue ? gain : null;

        /// <summary>The offset the camera reads; null where it has none, or cannot say.</summary>
        public async ValueTask<int?> ReadOffsetAsync(CancellationToken cancellationToken)
            => camera.HasOffset && await camera.GetOffsetAsync(cancellationToken).ConfigureAwait(false) is var offset && offset != int.MinValue ? offset : null;
    }

    extension(ICameraDriver camera)
    {
        /// <summary>As <c>ReadGainAsync</c>, for a place that only shows the gain: a read the camera does not answer is null and a log line.</summary>
        public async ValueTask<int?> TryReadGainAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await camera.ReadGainAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                camera.Logger.LogWarning(ex, "Could not read the gain of {Camera}", camera.Name);
                return null;
            }
        }

        /// <summary>As <c>TryReadGainAsync</c>, for the offset.</summary>
        public async ValueTask<int?> TryReadOffsetAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await camera.ReadOffsetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                camera.Logger.LogWarning(ex, "Could not read the offset of {Camera}", camera.Name);
                return null;
            }
        }
    }

    extension(Uri cameraAddress)
    {
        /// <summary>
        /// The gain the profile keeps for a camera, on the camera's own address (<c>tianwen profile set-camera-defaults</c>); null where it
        /// keeps none.
        /// </summary>
        public int? ProfileGain => WholeNumber(cameraAddress.QueryValue(DeviceQueryKey.Gain));

        /// <summary>The offset the profile keeps for a camera, as <c>ProfileGain</c> its gain; null where it keeps none.</summary>
        public int? ProfileOffset => WholeNumber(cameraAddress.QueryValue(DeviceQueryKey.Offset));
    }

    private static int? WholeNumber(string? text)
        => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
}
