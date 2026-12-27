using System;
using System.Buffers;
using System.Globalization;

namespace TianWen.Lib.Devices.Skywatcher;

/// <summary>
/// Skywatcher mount model IDs as reported by the :e firmware response.
/// Values from GSServer's McModel enum (SharedResources.cs).
/// </summary>
internal enum SkywatcherMountModel
{
    Eq6 = 0x00,
    Heq5 = 0x01,
    Eq5 = 0x02,
    Eq3 = 0x03,
    Eq8 = 0x04,
    AzEq6 = 0x05,
    AzEq5 = 0x06,
    StarAdventurer = 0x07,
    StarAdventurerMini = 0x08,
    StarAdventurerGTi = 0x0C,
    Eqm35 = 0x1A,
    Eq8R = 0x20,
    AzEq6R = 0x22,
    Eq6R = 0x23,
    Neq6Pro = 0x24,
    Heq5R = 0x26,
    Eq3Gti = 0x30,
    Eq5Gti = 0x31,
    Heq5A = 0x38,
    A80Gt = 0x80,
    A114Gt = 0x82,
    StarDiscovery = 0xA2,
    AzGTi = 0xA5,
}

/// <summary>
/// Firmware info parsed from the :e response.
/// IntVersion = (major &lt;&lt; 16) | (minor &lt;&lt; 8) | mountCode (GSServer's MCVersion).
/// </summary>
internal readonly record struct SkywatcherFirmwareInfo(SkywatcherMountModel MountModel, int IntVersion, string VersionString);

/// <summary>
/// Motion-mode function for the first data char of the :G command.
/// Values match the real motor-controller wire format (reference: GSServer
/// <c>Commands.SetMotionMode</c>). Note the speed bit INVERTS meaning between
/// GOTO and slew modes: 0 is the high-speed GOTO but 3 is the high-speed slew.
/// </summary>
internal enum SkywatcherMotionFunc
{
    HighSpeedGoto = 0,
    LowSpeedSlew = 1,
    LowSpeedGoto = 2,
    HighSpeedSlew = 3,
}

internal static class SkywatcherMotionFuncExtensions
{
    extension(SkywatcherMotionFunc func)
    {
        /// <summary>True for the two GOTO funcs (move to :H/:S target, decelerate, stop).</summary>
        public bool IsGoto => func is SkywatcherMotionFunc.HighSpeedGoto or SkywatcherMotionFunc.LowSpeedGoto;

        /// <summary>True when the :I T1 preset is interpreted at the high-speed
        /// (1/highSpeedRatio) timer scale: pair with <c>ComputeT1Preset(highSpeed: true)</c>.</summary>
        public bool IsHighSpeed => func is SkywatcherMotionFunc.HighSpeedGoto or SkywatcherMotionFunc.HighSpeedSlew;
    }
}

/// <summary>
/// Capability flags parsed from the :q1 010000 response.
/// </summary>
internal readonly record struct SkywatcherCapabilities(
    bool IsPPecTraining,
    bool IsPPecOn,
    bool CanDualEncoders,
    bool CanPPec,
    bool CanHomeSensors,
    bool CanAzEq,
    bool CanPolarLed,
    bool CanAxisSlewsIndependent,
    bool CanHalfCurrentTracking,
    bool CanWifi);

/// <summary>
/// Pure static helpers for the Skywatcher motor controller protocol.
/// Wire format: ASCII, commands ":CMD AXIS [DATA]\r", responses "=DATA\r" or "!ERR\r".
/// Data is hex ASCII, little-endian byte order. 24-bit positions offset by 0x800000.
/// </summary>
internal static class SkywatcherProtocol
{
    internal const int POSITION_OFFSET = 0x800000;
    internal const int DEFAULT_LEGACY_BAUD = 9600;
    internal const int DEFAULT_USB_BAUD = 115200;
    internal const int WIFI_PORT = 11880;

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789ABCDEFabcdef");

    /// <summary>
    /// Encode a 24-bit unsigned value to 6-char hex string in little-endian byte order.
    /// Example: 0x800000 → "000080"
    /// </summary>
    internal static string EncodeUInt24(uint value)
    {
        var b0 = (byte)(value & 0xFF);
        var b1 = (byte)((value >> 8) & 0xFF);
        var b2 = (byte)((value >> 16) & 0xFF);
        return $"{b0:X2}{b1:X2}{b2:X2}";
    }

    /// <summary>
    /// Decode a 6-char hex string in little-endian byte order to a 24-bit unsigned value.
    /// Example: "000080" → 0x800000
    /// </summary>
    internal static uint DecodeUInt24(ReadOnlySpan<char> hex)
    {
        if (hex.Length < 6)
        {
            throw new ArgumentException("Expected 6 hex characters", nameof(hex));
        }

        var b0 = byte.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var b1 = byte.Parse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var b2 = byte.Parse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (uint)(b0 | (b1 << 8) | (b2 << 16));
    }

    /// <summary>
    /// Encode a signed position to 6-char hex string.
    /// Position is offset by 0x800000 (home = 0x800000).
    /// </summary>
    internal static string EncodePosition(int steps)
    {
        return EncodeUInt24((uint)(steps + POSITION_OFFSET));
    }

    /// <summary>
    /// Decode a 6-char hex string to a signed position.
    /// </summary>
    internal static int DecodePosition(ReadOnlySpan<char> hex)
    {
        return (int)DecodeUInt24(hex) - POSITION_OFFSET;
    }

    /// <summary>
    /// Encode the 2-char data payload of the :G (set motion mode) command:
    /// <c>&lt;func&gt;&lt;dir&gt;</c>. The dir char is a bit field: bit 0 = reverse
    /// (0 = forward/CW, 1 = reverse), bit 1 = southern hemisphere. Matches the real
    /// motor-controller firmware and GSServer <c>Commands.SetMotionMode</c>; any
    /// other payload shape (notably the former 3-char "hex mode byte + dir" dialect)
    /// is misparsed by real hardware.
    /// </summary>
    internal static string EncodeMotionMode(SkywatcherMotionFunc func, bool forward, bool southernHemisphere)
    {
        var dir = (forward ? 0 : 1) | (southernHemisphere ? 2 : 0);
        return $"{(int)func}{dir}";
    }

    /// <summary>
    /// Decode a 2-char :G payload produced by <see cref="EncodeMotionMode"/>.
    /// Mirrored decoder for the fake motor controller and tests.
    /// </summary>
    internal static bool TryDecodeMotionMode(ReadOnlySpan<char> payload, out SkywatcherMotionFunc func, out bool forward, out bool southernHemisphere)
    {
        func = default;
        forward = false;
        southernHemisphere = false;
        if (payload.Length < 2)
        {
            return false;
        }
        var f = payload[0] - '0';
        var d = payload[1] - '0';
        if (f is < 0 or > 3 || d is < 0 or > 3)
        {
            return false;
        }
        func = (SkywatcherMotionFunc)f;
        forward = (d & 0x1) == 0;
        southernHemisphere = (d & 0x2) != 0;
        return true;
    }

    /// <summary>
    /// Compute T1 preset for a given speed.
    /// T1_Preset = [N ×] TMR_Freq × 360 / SpeedDegPerSec / CPR
    /// When highSpeed is true, multiply by highSpeedRatio (N).
    /// </summary>
    /// <remarks>
    /// No longer than the 24 bits it is sent in, which is as slow as a board turns. A longer one lost its upper bits on the way and turned the axis at any rate: the
    /// thousandth of sidereal that is to hold RA still, on a board whose timer is fast for its steps per turn.
    /// </remarks>
    internal static uint ComputeT1Preset(uint tmrFreq, uint cpr, double speedDegPerSec, bool highSpeed, uint highSpeedRatio)
    {
        var preset = (double)tmrFreq * 360.0 / speedDegPerSec / cpr;
        if (highSpeed)
        {
            preset *= highSpeedRatio;
        }
        return (uint)Math.Min(Math.Round(preset), 0xFFFFFF);
    }

    /// <summary>
    /// Build a Skywatcher protocol command: :CMD AXIS [DATA]\r
    /// </summary>
    internal static byte[] BuildCommand(char cmd, char axis, string? data = null)
    {
        if (data is null)
        {
            // :<cmd><axis>\r  = 3 bytes
            return [(byte)':', (byte)cmd, (byte)axis, (byte)'\r'];
        }
        else
        {
            // :<cmd><axis><data>\r
            var result = new byte[3 + data.Length + 1];
            result[0] = (byte)':';
            result[1] = (byte)cmd;
            result[2] = (byte)axis;
            for (var i = 0; i < data.Length; i++)
            {
                result[3 + i] = (byte)data[i];
            }
            result[^1] = (byte)'\r';
            return result;
        }
    }

    /// <summary>
    /// Try to parse a Skywatcher response. Valid responses start with '=' (ok) or '!' (error).
    /// Returns the data portion (after '=' and before '\r' if present).
    /// </summary>
    internal static bool TryParseResponse(string? response, out string data)
    {
        if (response is { Length: > 0 } && response[0] == '=')
        {
            data = response[1..];
            return true;
        }
        data = string.Empty;
        return false;
    }

    /// <summary>
    /// Parse firmware response from :e command.
    /// Response data: 6 hex chars, 3 bytes in wire order [major, minor, mount code], as GSServer and INDI read them: a
    /// real AZ-GTi answers <c>=0328A5</c>, firmware 3.40, mount code 0xA5 (on the bench, 2026-10-31; the order this
    /// replaced read it as an EQ3 with firmware 165.40).
    /// IntVersion = (major &lt;&lt; 16) | (minor &lt;&lt; 8) | mountCode, the number GSServer's MCVersion holds.
    /// </summary>
    internal static bool TryParseFirmwareResponse(string responseData, out SkywatcherFirmwareInfo info)
    {
        // Six hex digits, or it is no mount's answer: a search of the network is told whatever somebody sends there.
        if (responseData.Length >= 6 && responseData.AsSpan(0, 6).IndexOfAnyExcept(HexDigits) < 0)
        {
            var raw = DecodeUInt24(responseData.AsSpan(0, 6));
            // raw bytes in wire order (little-endian decode): b0 = major, b1 = minor, b2 = the mount code
            var major = (int)(raw & 0xFF);
            var minor = (int)((raw >> 8) & 0xFF);
            var mountCode = (int)((raw >> 16) & 0xFF);

            var mountModel = (SkywatcherMountModel)mountCode;
            var intVersion = (major << 16) | (minor << 8) | mountCode;
            var versionString = $"{major}.{minor:D2}";

            info = new SkywatcherFirmwareInfo(mountModel, intVersion, versionString);
            return true;
        }

        info = default;
        return false;
    }

    /// <summary>
    /// Parse capability flags from :q1 010000 response.
    /// Response data: 6 hex chars, each nibble = 4 flag bits.
    /// </summary>
    internal static SkywatcherCapabilities ParseCapabilities(string responseData)
    {
        if (responseData.Length < 6)
        {
            return default;
        }

        var raw = DecodeUInt24(responseData.AsSpan(0, 6));
        // raw bytes: b0 (nibble0 low, nibble1 high), b1 (nibble2 low, nibble3 high), b2 (nibble4 low, nibble5 high)
        // But we decode as 6 hex chars = 3 bytes LE.
        // hex[0..2] = b0 (least significant byte), hex[2..4] = b1, hex[4..6] = b2
        // Each byte has two nibbles, but the protocol doc says 6 nibbles from left to right
        // So let's just parse nibbles directly from the hex string
        var n0 = ParseHexNibble(responseData[0]);
        var n1 = ParseHexNibble(responseData[1]);
        var n2 = ParseHexNibble(responseData[2]);
        var n3 = ParseHexNibble(responseData[3]);
        var n4 = ParseHexNibble(responseData[4]);
        var n5 = ParseHexNibble(responseData[5]);

        // Per plan: nibble 0 = runtime PEC state, nibble 1 = hardware caps, nibble 2 = more caps
        // But the wire format is little-endian bytes, so the first two hex chars = byte0 (LE)
        // The response data from :q is actually the 6-char hex in the order the mount sends them
        // Looking at GSServer: the response is parsed as 6 hex chars directly, not LE-decoded.
        // So we parse the chars in order:
        return new SkywatcherCapabilities(
            IsPPecTraining: (n0 & 0x1) != 0,
            IsPPecOn: (n0 & 0x2) != 0,
            CanDualEncoders: (n1 & 0x1) != 0,
            CanPPec: (n1 & 0x2) != 0,
            CanHomeSensors: (n1 & 0x4) != 0,
            CanAzEq: (n1 & 0x8) != 0,
            CanPolarLed: (n2 & 0x1) != 0,
            CanAxisSlewsIndependent: (n2 & 0x2) != 0,
            CanHalfCurrentTracking: (n2 & 0x4) != 0,
            CanWifi: (n2 & 0x8) != 0
        );
    }

    /// <summary>
    /// Determine whether advanced 32-bit commands are supported based on firmware version and mount model.
    /// </summary>
    internal static bool SupportsAdvancedCommands(int intVersion, SkywatcherMountModel mountModel)
    {
        // Star Adventurer with exact version 0x038207: excluded
        if (intVersion == 0x038207)
        {
            return false;
        }

        // AZ-GTi requires >= 3.40 (IntVersion is major, minor, mount code)
        if (mountModel == SkywatcherMountModel.AzGTi)
        {
            return intVersion >= ((3 << 16) | (40 << 8) | (int)SkywatcherMountModel.AzGTi);
        }

        // General: > 0x032200 (fw > 3.22 on any mount)
        return intVersion > 0x032200;
    }

    /// <summary>
    /// Override gear ratio for 80GT/114GT mounts.
    /// </summary>
    internal static uint OverrideGearRatio(uint rawCpr, SkywatcherMountModel model) => model switch
    {
        SkywatcherMountModel.A80Gt => 78_848,
        SkywatcherMountModel.A114Gt => 78_848,
        _ => rawCpr
    };

    internal static int ParseHexNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'F' => c - 'A' + 10,
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => 0
    };
}

internal static class SkywatcherMountModelExtensions
{
    extension(SkywatcherMountModel model)
    {
        /// <summary>
        /// Display name for the mount model.
        /// </summary>
        public string DisplayName => model switch
        {
            SkywatcherMountModel.Eq6 => "EQ6",
            SkywatcherMountModel.Heq5 => "HEQ5",
            SkywatcherMountModel.Eq5 => "EQ5",
            SkywatcherMountModel.Eq3 => "EQ3",
            SkywatcherMountModel.Eq8 => "EQ8",
            SkywatcherMountModel.AzEq6 => "AZ-EQ6",
            SkywatcherMountModel.AzEq5 => "AZ-EQ5",
            SkywatcherMountModel.StarAdventurer => "Star Adventurer",
            SkywatcherMountModel.StarAdventurerMini => "Star Adventurer Mini",
            SkywatcherMountModel.StarAdventurerGTi => "Star Adventurer GTi",
            SkywatcherMountModel.Eqm35 => "EQM-35",
            SkywatcherMountModel.Eq8R => "EQ8-R",
            SkywatcherMountModel.AzEq6R => "AZ-EQ6",
            SkywatcherMountModel.Eq6R => "EQ6-R",
            SkywatcherMountModel.Neq6Pro => "NEQ6 PRO",
            SkywatcherMountModel.Heq5R => "HEQ5R",
            SkywatcherMountModel.Eq3Gti => "EQ3",
            SkywatcherMountModel.Eq5Gti => "EQ5",
            SkywatcherMountModel.Heq5A => "HEQ5",
            SkywatcherMountModel.A80Gt => "80GT",
            SkywatcherMountModel.A114Gt => "114GT",
            SkywatcherMountModel.StarDiscovery => "Star Discovery",
            SkywatcherMountModel.AzGTi => "AZ-GTi",
            _ => $"Unknown (0x{(int)model:X2})"
        };

        /// <summary>
        /// Adjust goto steps for StarDiscovery small-step workaround.
        /// Steps below 10 are clamped to 10. Other models pass through unchanged.
        /// </summary>
        public int AdjustGotoSteps(int steps) => model == SkywatcherMountModel.StarDiscovery && steps < 10 ? 10 : steps;
    }
}
