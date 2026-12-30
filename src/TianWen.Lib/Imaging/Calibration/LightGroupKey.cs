using System;
using System.Collections.Generic;
using System.Linq;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// Equality-able key partitioning a folder of light frames into independently
/// stackable sets. A folder may mix multiple targets (NINA writes all lights
/// to a single LIGHT directory regardless of target), and frames of different
/// targets never register against each other: they look at different sky.
///
/// <para>The key wraps a <see cref="MasterGroupKey"/> (which encodes the
/// sensor configuration, exposure, temperature, filter, dimensions, gain, and
/// offset) plus the FITS <c>OBJECT</c> header value. When <see cref="ObjectName"/>
/// is empty, two frames group together iff their calibration keys match; 
/// identical to the legacy behavior. When set, frames of different targets
/// are forced into separate groups even when otherwise identical.</para>
///
/// <para>Calibration master grouping continues to use <see cref="MasterGroupKey"/>
/// directly: bias / dark / flat masters are sky-independent and should be
/// shared across all targets imaged with the same sensor configuration.</para>
/// </summary>
/// <param name="CalibrationKey">The sensor / exposure / filter signature used
/// to find the matching calibration masters for this light group.</param>
/// <param name="ObjectName">FITS <c>OBJECT</c> header value, empty when unset.</param>
public sealed record LightGroupKey(MasterGroupKey CalibrationKey, string ObjectName)
{
    /// <summary>Derives the light-group key from a single frame's parsed header.</summary>
    public static LightGroupKey FromFrame(FrameInfo frame)
        => new(MasterGroupKey.FromFrame(frame), frame.Meta.ObjectName);

    /// <summary>
    /// A light-group key for every frame, with frames of one target whose sensor temperatures differ
    /// by no more than <paramref name="temperatureToleranceC"/> between neighbours placed in ONE group.
    /// </summary>
    /// <remarks>
    /// <see cref="FromFrame"/> carries <see cref="MasterGroupKey.TemperatureC"/> rounded to the degree,
    /// so a cooler that drifts across a degree boundary during one night splits that night into as many
    /// masters as degrees it crossed, each with its own reference and canvas (a 2025-10-15 SV605CC
    /// session read 13.7 to 12.1 C and stacked as 49, 18 and 4 frames). With a positive tolerance the
    /// frames that agree on everything BUT temperature are sorted by it and cut only where two
    /// consecutive readings are further apart than the tolerance: a drift is one cluster, a different
    /// night's 8 C is another. Each cluster's key carries the rounded MEDIAN of its temperatures, which
    /// is what the dark match and the slug then see. A tolerance of zero (or less) returns exactly
    /// <see cref="FromFrame"/> for every frame, so the default path is unchanged; a frame without a
    /// temperature keeps its null and is never merged with one that has one.
    /// </remarks>
    /// <param name="lights">All the lights.</param>
    /// <param name="temperatureToleranceC">How far apart two neighbours may be, in degrees; 0 for the rounded degree of each.</param>
    /// <param name="mosaic">Whether the lights are the panels of one mosaic (<see cref="Stacking.StackingOptions.Mosaic"/>, <see cref="AssignMosaic"/>).</param>
    public static IReadOnlyDictionary<FrameInfo, LightGroupKey> Assign(IReadOnlyList<FrameInfo> lights, double temperatureToleranceC, bool mosaic = false)
        => mosaic ? AssignMosaic(lights, temperatureToleranceC) : Assign(lights, temperatureToleranceC, FromFrame);

    /// <summary>
    /// The calibration key of every light whatever it shows, with a run whose temperature drifts by no more than <paramref name="temperatureToleranceC"/> between neighbours under one
    /// (<see cref="Assign(IReadOnlyList{FrameInfo}, double, bool)"/>): by what a light is calibrated, of a mosaic's too.
    /// </summary>
    internal static IReadOnlyDictionary<FrameInfo, MasterGroupKey> CalibrationKeys(IReadOnlyList<FrameInfo> lights, double temperatureToleranceC)
        => Assign(lights, temperatureToleranceC, static light => new LightGroupKey(MasterGroupKey.FromFrame(light), string.Empty)).ToDictionary(static each => each.Key, static each => each.Value.CalibrationKey);

    /// <summary>
    /// One group of all lights of one camera, frame size and filter. A panel is often filed under a name of its own, and taken on another night with another gain, exposure or temperature: none of
    /// that parts it from the others, for each is calibrated by its own masters and brought to its neighbours' brightness. The group is named by what the panels' names have in common, and keyed by
    /// what most of its lights are.
    /// </summary>
    private static Dictionary<FrameInfo, LightGroupKey> AssignMosaic(IReadOnlyList<FrameInfo> lights, double temperatureToleranceC)
    {
        var name = InCommon(lights.Select(static light => light.Meta.ObjectName)) is { } common ? $"{common}_mosaic" : "mosaic";
        var own = CalibrationKeys(lights, temperatureToleranceC);
        var keys = new Dictionary<FrameInfo, LightGroupKey>(lights.Count);
        foreach (var mosaic in lights.GroupBy(light => own[light] with { Exposure = TimeSpan.Zero, TemperatureC = null, Gain = -1, Offset = -1, ReadoutMode = null }))
        {
            var key = new LightGroupKey(mosaic.CountBy(light => own[light]).MaxBy(static each => each.Value).Key, name);
            foreach (var light in mosaic)
            {
                keys[light] = key;
            }
        }

        return keys;
    }

    private static Dictionary<FrameInfo, LightGroupKey> Assign(IReadOnlyList<FrameInfo> lights, double temperatureToleranceC, Func<FrameInfo, LightGroupKey> keyOf)
    {
        var keys = new Dictionary<FrameInfo, LightGroupKey>(lights.Count);
        if (!(temperatureToleranceC > 0))
        {
            foreach (var light in lights)
            {
                keys[light] = keyOf(light);
            }

            return keys;
        }

        // Everything but temperature first, then temperature within each of those.
        var byBase = new Dictionary<LightGroupKey, List<FrameInfo>>();
        foreach (var light in lights)
        {
            var exact = keyOf(light);
            var baseKey = exact with { CalibrationKey = exact.CalibrationKey with { TemperatureC = null } };
            if (!byBase.TryGetValue(baseKey, out var list))
            {
                byBase[baseKey] = list = [];
            }

            list.Add(light);
        }

        foreach (var (baseKey, members) in byBase)
        {
            // No temperature is not "any temperature": that run keeps a null, as FromFrame has it.
            foreach (var cluster in TemperatureClusters.Split(members, temperatureToleranceC))
            {
                var clusterKey = baseKey with { CalibrationKey = baseKey.CalibrationKey with { TemperatureC = cluster.TemperatureC } };
                foreach (var frame in cluster.Frames)
                {
                    keys[frame] = clusterKey;
                }
            }
        }

        return keys;
    }

    /// <summary>
    /// What the names of a mosaic's panels have in common: the one name, or what all of them begin with, up to a whole word and without the word that counts the panels ("Vela SNR" of "Vela SNR
    /// panel 1" and "Vela SNR panel 2"). Null where that says nothing: fewer than three characters, as for panels that are named after a star each, or no more than a catalogue ("NGC").
    /// </summary>
    internal static string? InCommon(IEnumerable<string?> names)
    {
        var each = names.Select(static name => name?.Trim() ?? string.Empty).Where(static name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (each.Length < 2)
        {
            return each.FirstOrDefault();
        }
        var same = each[0].Length;
        foreach (var name in each)
        {
            var length = 0;
            while (length < Math.Min(same, name.Length) && char.ToUpperInvariant(name[length]) == char.ToUpperInvariant(each[0][length]))
            {
                length++;
            }
            same = length;
        }
        // Not into the middle of a word: what follows is a part of it in one of the names.
        while (same > 0 && each.Any(name => name.Length > same && char.IsLetterOrDigit(name[same]) && char.IsLetterOrDigit(name[same - 1])))
        {
            same--;
        }
        var words = each[0][..same].TrimEnd(Between);
        foreach (var counter in (ReadOnlySpan<string>)["panel", "pane", "tile", "part", "frame", "mosaic"])
        {
            if (words.EndsWith(counter, StringComparison.OrdinalIgnoreCase) && (words.Length == counter.Length || !char.IsLetterOrDigit(words[^(counter.Length + 1)])))
            {
                words = words[..^counter.Length].TrimEnd(Between);
            }
        }
        return words.Length < 3 || Enum.GetValues<Catalog>().Any(NamesNoMoreThan) ? null : words;

        bool NamesNoMoreThan(Catalog catalogue) => words.Equals(catalogue.ToString(), StringComparison.OrdinalIgnoreCase) || words.Equals(catalogue.ToCanonical(), StringComparison.OrdinalIgnoreCase)
            || words.Equals(catalogue.ToCanonical(CanonicalFormat.Alternative), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly char[] Between = [' ', '_', '-', '.', ',', '(', '#', ':', '/'];

    /// <summary>
    /// Filename-safe slug for the group, of the form
    /// <c>&lt;object&gt;_&lt;calibration-slug&gt;</c>. Falls back to just the
    /// calibration slug when <see cref="ObjectName"/> is empty.
    /// </summary>
    public string Slug()
    {
        var calSlug = CalibrationKey.Slug();
        if (string.IsNullOrEmpty(ObjectName))
        {
            return calSlug;
        }
        return SanitizeForFilename(ObjectName) + "_" + calSlug;
    }

    private static string SanitizeForFilename(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            else if (c is '+' or '-' or '_') sb.Append(c);
            // skip everything else (spaces, slashes, unicode glyphs)
        }
        return sb.Length > 0 ? sb.ToString() : "object";
    }
}
