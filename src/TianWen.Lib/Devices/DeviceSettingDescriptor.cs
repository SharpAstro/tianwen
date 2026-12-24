using SharpAstro.AppShell;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Web;

namespace TianWen.Lib.Devices;

/// <summary>
/// Kind of UI control to render for a device setting.
/// </summary>
public enum DeviceSettingKind
{
    BoolToggle,
    EnumCycle,
    IntStepper,
    FloatStepper,
    PercentStepper,
    StringEditor,
}

/// <summary>
/// Describes a single configurable property on a <see cref="DeviceBase"/> subclass.
/// The equipment tab iterates these descriptors to render settings generically.
/// All state is carried in the device URI query parameters.
/// </summary>
/// <param name="Key">URI query parameter key.</param>
/// <param name="Label">Human-readable label shown in the UI.</param>
/// <param name="Kind">UI control type.</param>
/// <param name="FormatValue">Formats the current value from the device URI for display.</param>
/// <param name="Increment">Returns a new URI with the value incremented (for steppers/cycles).</param>
/// <param name="Decrement">Returns a new URI with the value decremented (for steppers). Null for toggles/cycles.</param>
/// <param name="IsVisible">Optional predicate to conditionally hide this row (e.g. blend% only when neural=true).</param>
/// <param name="Placeholder">Placeholder text for <see cref="DeviceSettingKind.StringEditor"/> fields.</param>
/// <param name="Mask">When true, the displayed value is masked (e.g. for API keys). Only used by <see cref="DeviceSettingKind.StringEditor"/>.</param>
/// <param name="IsAdvanced">When true, the row is grouped under a collapsed-by-default "Advanced" sub-section
/// (expert knobs with sensible defaults that most users never touch).</param>
public readonly record struct DeviceSettingDescriptor(
    string Key,
    string Label,
    DeviceSettingKind Kind,
    Func<Uri, string> FormatValue,
    Func<Uri, Uri> Increment,
    Func<Uri, Uri>? Decrement = null,
    Func<Uri, bool>? IsVisible = null,
    string? Placeholder = null,
    bool Mask = false,
    bool IsAdvanced = false);

/// <summary>Whether a committed device setting was stored as a secret or must be applied to the URI.</summary>
public enum DeviceSettingCommitKind
{
    /// <summary>A masked setting (e.g. an API key) was written to the credential store; the URI is unchanged.</summary>
    StoredSecret,
    /// <summary>A non-secret setting; <see cref="DeviceSettingCommitResult.NewUri"/> carries the updated device URI.</summary>
    UriParam
}

/// <summary>Outcome of <see cref="DeviceSettingHelper.Commit"/>.</summary>
public readonly record struct DeviceSettingCommitResult(DeviceSettingCommitKind Kind, Uri? NewUri, bool IsWeatherSecret);

public static class DeviceSettingHelper
{
    /// <summary>
    /// Commits a device string setting, the one rule for the GUI and the node (P3 part 4 of
    /// docs/plans/hardware-in-the-server.md, #930). A masked setting (a secret, e.g. an API key) is persisted to the
    /// credential store keyed by device, NEVER onto the device URI or the profile JSON, which would leak it into
    /// plaintext config AND lose it when the URI is replaced on a provider switch; the key derives from the device id, so
    /// it stays stable across URI changes and is shared across profiles. Any other setting is returned as a new URI
    /// carrying the value as a query parameter, for the profile's writer to place.
    /// </summary>
    /// <param name="device">The device the URI names, or null when it names none this host can build, which has no
    /// masked settings.</param>
    public static DeviceSettingCommitResult Commit(DeviceBase? device, Uri editUri, string key, string value, ICredentialStore credentialStore)
    {
        if (IsSecret(device, key))
        {
            credentialStore.Set(ICredentialStore.KeyFor(device.DeviceId, key), value);
            var isWeather = DeviceTypeHelper.TryParseDeviceType(editUri.Scheme) is DeviceType.Weather;
            return new DeviceSettingCommitResult(DeviceSettingCommitKind.StoredSecret, null, isWeather);
        }

        return new DeviceSettingCommitResult(DeviceSettingCommitKind.UriParam, WithQueryParam(editUri, key, value), false);
    }

    /// <summary>Whether <paramref name="key"/> is one of <paramref name="device"/>'s masked settings, kept in the credential store.</summary>
    public static bool IsSecret([NotNullWhen(true)] DeviceBase? device, string key)
        => device is not null && device.Settings.Any(s => s.Key == key && s.Mask);

    /// <summary>
    /// Returns a new URI with the specified query parameter set to the given value. Another serial port set this way is a person's
    /// choice and is marked as one (<see cref="DeviceQueryKey.PortTyped"/>): a connect looks for the device by the key a discovery
    /// noted first (<see cref="Discovery.StoredSerialPort"/>) and would open the old port again, whatever was typed.
    /// </summary>
    public static Uri WithQueryParam(Uri uri, string key, string value)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (string.Equals(key, DeviceQueryKey.Port.Key, StringComparison.OrdinalIgnoreCase)
            && query.QueryValue(DeviceQueryKey.PortKey) is { Length: > 0 }
            && !Discovery.StoredSerialPort.IsSamePort(query[key], value))
        {
            query[DeviceQueryKey.PortTyped.Key] = "true";
        }

        query[key] = value;
        var builder = new UriBuilder(uri) { Query = query.ToString() };
        return builder.Uri;
    }

    /// <summary>
    /// Returns a new URI with the specified query parameter removed.
    /// </summary>
    public static Uri WithoutQueryParam(Uri uri, string key)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        query.Remove(key);
        var builder = new UriBuilder(uri) { Query = query.ToString() };
        return builder.Uri;
    }

    /// <summary>
    /// Creates a <see cref="DeviceSettingDescriptor"/> for a bool toggle stored as a query param.
    /// </summary>
    public static DeviceSettingDescriptor BoolSetting(
        string key, string label,
        bool defaultValue = true,
        string trueLabel = "Yes", string falseLabel = "No",
        Func<Uri, bool>? isVisible = null,
        bool isAdvanced = false)
    {
        return new DeviceSettingDescriptor(
            key, label, DeviceSettingKind.BoolToggle,
            FormatValue: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var current = val is null || !bool.TryParse(val, out var b) ? defaultValue : b;
                return current ? trueLabel : falseLabel;
            },
            Increment: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var current = val is null || !bool.TryParse(val, out var b) ? defaultValue : b;
                return WithQueryParam(uri, key, (!current).ToString());
            },
            IsVisible: isVisible,
            IsAdvanced: isAdvanced);
    }

    /// <summary>
    /// Creates a <see cref="DeviceSettingDescriptor"/> for an enum cycle stored as a query param.
    /// </summary>
    public static DeviceSettingDescriptor EnumSetting<TEnum>(
        string key, string label,
        TEnum defaultValue,
        Func<Uri, bool>? isVisible = null,
        bool isAdvanced = false) where TEnum : struct, Enum
    {
        var values = Enum.GetValues<TEnum>();
        return new DeviceSettingDescriptor(
            key, label, DeviceSettingKind.EnumCycle,
            FormatValue: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                return val is not null && Enum.TryParse<TEnum>(val, ignoreCase: true, out var e)
                    ? e.ToString()
                    : defaultValue.ToString();
            },
            Increment: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var current = val is not null && Enum.TryParse<TEnum>(val, ignoreCase: true, out var e) ? e : defaultValue;
                var idx = Array.IndexOf(values, current);
                var next = values[(idx + 1) % values.Length];
                return WithQueryParam(uri, key, next.ToString());
            },
            IsVisible: isVisible,
            IsAdvanced: isAdvanced);
    }

    /// <summary>
    /// Creates a <see cref="DeviceSettingDescriptor"/> for an integer stepper stored as a query param.
    /// </summary>
    public static DeviceSettingDescriptor IntSetting(
        string key, string label,
        int defaultValue, int min, int max, int step,
        string? suffix = null,
        Func<Uri, bool>? isVisible = null,
        bool isAdvanced = false)
    {
        return new DeviceSettingDescriptor(
            key, label, DeviceSettingKind.IntStepper,
            FormatValue: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var current = val is not null && int.TryParse(val, CultureInfo.InvariantCulture, out var i) ? i : defaultValue;
                return suffix is not null ? $"{current}{suffix}" : current.ToString(CultureInfo.InvariantCulture);
            },
            Increment: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var current = val is not null && int.TryParse(val, CultureInfo.InvariantCulture, out var i) ? i : defaultValue;
                return WithQueryParam(uri, key, Math.Min(max, current + step).ToString(CultureInfo.InvariantCulture));
            },
            Decrement: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var current = val is not null && int.TryParse(val, CultureInfo.InvariantCulture, out var i) ? i : defaultValue;
                return WithQueryParam(uri, key, Math.Max(min, current - step).ToString(CultureInfo.InvariantCulture));
            },
            IsVisible: isVisible,
            IsAdvanced: isAdvanced);
    }

    /// <summary>
    /// Creates a <see cref="DeviceSettingDescriptor"/> for a float stepper stored as a query param.
    /// </summary>
    public static DeviceSettingDescriptor FloatSetting(
        string key, string label,
        double defaultValue, double min, double max, double step,
        string format = "F1", string? suffix = null,
        Func<Uri, bool>? isVisible = null,
        bool isAdvanced = false)
    {
        return new DeviceSettingDescriptor(
            key, label, DeviceSettingKind.FloatStepper,
            FormatValue: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var current = val is not null && double.TryParse(val, CultureInfo.InvariantCulture, out var d) ? d : defaultValue;
                return suffix is not null
                    ? $"{current.ToString(format, CultureInfo.InvariantCulture)}{suffix}"
                    : current.ToString(format, CultureInfo.InvariantCulture);
            },
            Increment: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var current = val is not null && double.TryParse(val, CultureInfo.InvariantCulture, out var d) ? d : defaultValue;
                return WithQueryParam(uri, key, Math.Min(max, current + step).ToString(CultureInfo.InvariantCulture));
            },
            Decrement: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var current = val is not null && double.TryParse(val, CultureInfo.InvariantCulture, out var d) ? d : defaultValue;
                return WithQueryParam(uri, key, Math.Max(min, current - step).ToString(CultureInfo.InvariantCulture));
            },
            IsVisible: isVisible,
            IsAdvanced: isAdvanced);
    }

    /// <summary>
    /// Creates a <see cref="DeviceSettingDescriptor"/> for a percentage stepper (0–100) stored as a 0.0–1.0 float.
    /// </summary>
    public static DeviceSettingDescriptor PercentSetting(
        string key, string label,
        int defaultPercent, int stepPercent = 5,
        Func<Uri, bool>? isVisible = null,
        bool isAdvanced = false)
    {
        return new DeviceSettingDescriptor(
            key, label, DeviceSettingKind.PercentStepper,
            FormatValue: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var pct = val is not null && double.TryParse(val, CultureInfo.InvariantCulture, out var d)
                    ? (int)Math.Round(d * 100.0)
                    : defaultPercent;
                return $"{pct}%";
            },
            Increment: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var pct = val is not null && double.TryParse(val, CultureInfo.InvariantCulture, out var d)
                    ? (int)Math.Round(d * 100.0)
                    : defaultPercent;
                var newPct = Math.Min(100, pct + stepPercent);
                return WithQueryParam(uri, key, (newPct / 100.0).ToString(CultureInfo.InvariantCulture));
            },
            Decrement: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                var pct = val is not null && double.TryParse(val, CultureInfo.InvariantCulture, out var d)
                    ? (int)Math.Round(d * 100.0)
                    : defaultPercent;
                var newPct = Math.Max(0, pct - stepPercent);
                return WithQueryParam(uri, key, (newPct / 100.0).ToString(CultureInfo.InvariantCulture));
            },
            IsVisible: isVisible,
            IsAdvanced: isAdvanced);
    }

    /// <summary>
    /// Creates a <see cref="DeviceSettingDescriptor"/> for a free-text string stored as a query param.
    /// The UI renders a text input field; <see cref="DeviceSettingDescriptor.Increment"/> and
    /// <see cref="DeviceSettingDescriptor.Decrement"/> are no-ops (text is set directly by the UI).
    /// </summary>
    /// <param name="placeholder">Placeholder text shown when the value is empty.</param>
    /// <param name="mask">When true, the displayed value is masked (e.g. for API keys).</param>
    public static DeviceSettingDescriptor StringSetting(
        string key, string label,
        string defaultValue = "",
        string? placeholder = null,
        bool mask = false,
        Func<Uri, bool>? isVisible = null,
        bool isAdvanced = false)
    {
        return new DeviceSettingDescriptor(
            key, label, DeviceSettingKind.StringEditor,
            FormatValue: uri =>
            {
                var val = HttpUtility.ParseQueryString(uri.Query)[key];
                return val ?? defaultValue;
            },
            // Increment/Decrement are no-ops: the UI sets the value directly via WithQueryParam
            Increment: uri => uri,
            Decrement: uri => uri,
            IsVisible: isVisible,
            Placeholder: placeholder,
            Mask: mask,
            IsAdvanced: isAdvanced);
    }
}
