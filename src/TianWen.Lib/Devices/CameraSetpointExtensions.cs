using System;
using System.Globalization;

namespace TianWen.Lib.Devices;

/// <summary>
/// What a camera takes as its cooling setpoint (<see cref="ICameraDriver.SetpointRangeC"/>), asked in one place: by the driver that
/// refuses a setpoint, by every endpoint that answers a client, and by the cooling ramp, which never asks for one outside it (#426).
/// </summary>
public static class CameraSetpointExtensions
{
    extension(ICameraDriver camera)
    {
        /// <summary>
        /// Why this camera does not take <paramref name="valueC"/> as its setpoint, in words; null where it does, or where it does
        /// not say what it takes.
        /// </summary>
        public string? SetpointRefusal(double valueC)
        {
            if (!double.IsFinite(valueC))
            {
                return "A setpoint must be a temperature";
            }
            return camera.SetpointRangeC is var (minC, maxC) && (valueC < minC || valueC > maxC)
                ? string.Create(CultureInfo.InvariantCulture, $"{camera.Name} takes a setpoint from {minC:0.#} to {maxC:0.#} °C, not {valueC:0.#} °C")
                : null;
        }

        /// <summary>The nearest setpoint to <paramref name="valueC"/> this camera takes; the value itself where it does not say what it takes.</summary>
        public double WithinSetpointRange(double valueC)
            => camera.SetpointRangeC is var (minC, maxC) ? Math.Clamp(valueC, minC, maxC) : valueC;
    }
}
