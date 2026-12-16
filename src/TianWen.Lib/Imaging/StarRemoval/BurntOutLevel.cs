using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>What <see cref="BurntOutLevel.Clear"/> read and changed.</summary>
/// <param name="Catalogue">The catalogue, its falsely flagged stars unsaturated; the one given where nothing was cleared.</param>
/// <param name="Flagged">The subtracted stars it found flagged saturated, with an amplitude per channel.</param>
/// <param name="Cleared">Of those, the ones whose core never comes near the level.</param>
/// <param name="Levels">Per channel, the burnt-out level above the frame's sky, in the master's stored units; empty where the
/// frame holds too few flagged stars to read one, and then nothing is cleared.</param>
public readonly record struct BurntOutReading(ImmutableArray<FittedStar> Catalogue, int Flagged, int Cleared, ImmutableArray<double> Levels);

/// <summary>
/// Which of a plate catalogue's saturated stars are burnt out (#1241). The plate builder flags a star by its shape (five pixels
/// within 2 % of its peak, or a core lower than its wings say), which is right for a fit that must leave the core out, and wrong as
/// a statement about brightness: on 13 masters (2026-12-16) up to 97 % of a session's flagged stars have a core under half the
/// photo's real burnt-out level. Those are ordinary bright stars, a little softer than most (median significance 106 to 215, the
/// unflagged bright ones 153 to 234), and drawn as burnt out each is a flat grey disc no photo holds. A photo has one burnt-out
/// level, so it is read off the photo and asked of every flagged star.
/// </summary>
public static class BurntOutLevel
{
    /// <summary>The level is this rank among the flagged stars' cores, from the brightest: past a few odd ones (a star on a bright
    /// nebula, a blend), and still one of the surely burnt out.</summary>
    public const int LevelRank = 5;

    /// <summary>A star is burnt out where a channel's core reaches this fraction of the level. Half, because a star that clips in
    /// some of a stack's subs and not in others averages to a core anywhere under the level.</summary>
    public const double LevelFraction = 0.5;

    private const double CoreRadiusPx = 3.0;

    // The frame's sky is read on every seventh pixel of both axes.
    private const int SkyStride = 7;

    /// <summary>
    /// Reads the level off <paramref name="master"/> and gives back <paramref name="catalogue"/> with every flagged star that never
    /// comes near it unsaturated. Such a star's catalogued amplitude was fitted on its wings alone and is mostly a fifth to two
    /// fifths over what its core shows, so each channel is held to the amplitude at which <paramref name="drawn"/> (the profile the injector draws it with)
    /// peaks at the star's own brightest pixel above <paramref name="plate"/>. <paramref name="absent"/> is the frame's absent
    /// canvas, which is no sky. A star with no amplitude per channel is left as it is. A cleared star the builder fitted with a
    /// profile of its own counts as one fitted with the field's from here on: its amplitude is now its core's on the drawn profile,
    /// and the pools draw no star of another model, so it would have left them altogether.
    /// </summary>
    public static BurntOutReading Clear(ImmutableArray<FittedStar> catalogue, Image master, Image plate, IReadOnlyList<StarProfile> drawn, BitMatrix? absent)
    {
        var (channels, width, height) = (master.ChannelCount, master.Width, master.Height);
        if (drawn.Count != channels)
        {
            throw new ArgumentException($"{drawn.Count} drawn profiles for a {channels}-channel master", nameof(drawn));
        }
        var flagged = Enumerable.Range(0, catalogue.Length)
            .Where(k => catalogue[k] is { Outcome: StarFitOutcome.Subtracted, Saturated: true } s && s.ChannelAmplitudes.Length == channels
                && s.ChannelAmplitudes.All(float.IsFinite) && float.IsFinite(s.X) && float.IsFinite(s.Y))
            .ToArray();
        if (flagged.Length < LevelRank)
        {
            return new BurntOutReading(catalogue, flagged.Length, 0, []);
        }

        // Per channel and flagged star, its brightest pixel, as stored.
        var cores = new double[channels][];
        var skies = new double[channels];
        var levels = ImmutableArray.CreateBuilder<double>(channels);
        for (var c = 0; c < channels; c++)
        {
            var plane = master.GetChannelSpan(c);
            var sky = SkyOf(plane, width, height, absent);
            var row = new double[flagged.Length];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = InjectionPopulation.CoreMax(plane, width, height, catalogue[flagged[i]].X, catalogue[flagged[i]].Y, CoreRadiusPx);
            }
            var level = row.OrderDescending().ElementAt(LevelRank - 1) - sky;
            if (!double.IsFinite(level) || level <= 0)
            {
                return new BurntOutReading(catalogue, flagged.Length, 0, []);
            }
            (cores[c], skies[c]) = (row, sky);
            levels.Add(level);
        }

        var stars = catalogue.ToBuilder();
        var cleared = 0;
        for (var i = 0; i < flagged.Length; i++)
        {
            if (Enumerable.Range(0, channels).Any(c => cores[c][i] - skies[c] >= LevelFraction * levels[c]))
            {
                continue;
            }
            var s = catalogue[flagged[i]];
            var held = Enumerable.Range(0, channels).Select(c => HeldToCore(s, s.ChannelAmplitudes[c], cores[c][i], plate.GetChannelSpan(c), width, height, drawn[c])).ToImmutableArray();
            var before = s.ChannelAmplitudes.Sum();
            stars[flagged[i]] = s with { Saturated = false, Model = StarFitModel.Moffat, ChannelAmplitudes = held, Amplitude = before > 0 ? s.Amplitude * held.Sum() / before : s.Amplitude };
            cleared++;
        }
        return new BurntOutReading(cleared > 0 ? stars.ToImmutable() : catalogue, flagged.Length, cleared, levels.MoveToImmutable());
    }

    // The amplitude at which the drawn profile's centre pixel is the star's brightest one above the plate, never more than the catalogued.
    private static float HeldToCore(FittedStar s, float amplitude, double core, ReadOnlySpan<float> plate, int width, int height, StarProfile drawn)
    {
        var x = Math.Clamp((int)Math.Round(s.X), 0, width - 1);
        var y = Math.Clamp((int)Math.Round(s.Y), 0, height - 1);
        var above = core - plate[(y * width) + x];
        var share = drawn.PixelMean(x, y, s.X, s.Y);
        return double.IsFinite(above) && share > 0 ? (float)Math.Min(amplitude, Math.Max(0.0, above) / share) : amplitude;
    }

    private static double SkyOf(ReadOnlySpan<float> plane, int width, int height, BitMatrix? absent)
    {
        var sky = new List<float>(((width / SkyStride) + 1) * ((height / SkyStride) + 1));
        for (var y = 0; y < height; y += SkyStride)
        {
            for (var x = 0; x < width; x += SkyStride)
            {
                var v = plane[(y * width) + x];
                if (float.IsFinite(v) && !(absent is { } a && a[y, x]))
                {
                    sky.Add(v);
                }
            }
        }
        return sky.Count > 0 ? StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(sky)) : double.NaN;
    }
}
