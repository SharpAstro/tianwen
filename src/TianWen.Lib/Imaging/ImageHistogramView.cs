using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging;

/// <summary>One colour's share of an <see cref="ImageHistogramView"/>.</summary>
/// <param name="Name">The colour, or "mono" for an image of one plane.</param>
/// <param name="Counts">How many pixels fall in each bin of the view.</param>
/// <param name="Counted">The pixels with a value up to <see cref="ImageHistogramView.Top"/>, in the view or not.</param>
/// <param name="Pixels">The colour's pixels, those with no value included.</param>
/// <param name="Median">The median, in the image's own values.</param>
/// <param name="Mad">The median absolute deviation, in the image's own values.</param>
public sealed record ImageHistogramViewChannel(string Name, ImmutableArray<long> Counts, long Counted, long Pixels, float Median, float Mad)
{
    /// <summary>How much of what was counted the view shows, from 0 to 1.</summary>
    public double ShareShown
    {
        get
        {
            var shown = 0L;
            foreach (var count in Counts)
            {
                shown += count;
            }

            return Counted > 0 ? (double)shown / Counted : 0;
        }
    }
}

/// <summary>
/// An image's histogram as a person reads it: every colour over the same values in a few hundred bins, close enough to the
/// sky to see its shape (<c>tianwen image histogram</c>, #514).
/// </summary>
/// <remarks>
/// <para><b>Where it looks.</b> A linear frame has nearly all its pixels in the first hundredth of its range, so a histogram
/// over the whole of it is one bar at the left. By default the view runs from just below the dimmest pixels to where 99 % of
/// them end, and <see cref="ImageHistogramViewChannel.ShareShown"/> says what that leaves out.</para>
/// <para><b>A raw colour mosaic is counted per colour</b> (<see cref="CfaChannel"/>): over the whole mosaic the three colours'
/// levels would show as bumps of one curve. The counts are <see cref="Image.Statistics"/>', as every histogram's are.</para>
/// </remarks>
/// <param name="From">The value the first bin starts at, in the image's own values.</param>
/// <param name="To">The value the last bin ends at.</param>
/// <param name="Top">The highest value that was counted: 1, or the peak of an image in ADU.</param>
/// <param name="Channels">Each colour, red first.</param>
public sealed record ImageHistogramView(double From, double To, double Top, ImmutableArray<ImageHistogramViewChannel> Channels)
{
    // The view starts under this share of a colour's pixels and ends over the second, then opens by the third on each side.
    private const double LowShare = 0.001;
    private const double HighShare = 0.99;
    private const double Opening = 0.1;

    /// <summary>The bins every channel has.</summary>
    public int BinCount => Channels[0].Counts.Length;

    /// <summary>
    /// Counts <paramref name="image"/> into at most <paramref name="bins"/> bins: over the values its pixels crowd in, or with
    /// <paramref name="fullRange"/> from 0 to <see cref="Top"/>. Fewer bins come back where the values are too coarse to fill them.
    /// </summary>
    public static ImageHistogramView Of(Image image, int bins, bool fullRange = false)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentOutOfRangeException.ThrowIfLessThan(bins, 2);

        var channels = new List<(string Name, ImageHistogram Histogram, long Pixels)>();
        if (image.IsCfaMosaic)
        {
            // Red and blue have one photosite in each 2x2 cell, wherever the pattern starts; green has the rest.
            var (ox, oy) = (image.ImageMeta.BayerOffsetX & 1, image.ImageMeta.BayerOffsetY & 1);
            var red = Phase(ox, oy);
            var blue = Phase(ox ^ 1, oy ^ 1);
            channels.Add(("red", image.Statistics(0, cfa: CfaChannel.Red), red));
            channels.Add(("green", image.Statistics(0, cfa: CfaChannel.Green), ((long)image.Width * image.Height) - red - blue));
            channels.Add(("blue", image.Statistics(0, cfa: CfaChannel.Blue), blue));
        }
        else
        {
            var shown = image.ChannelCount >= 3 ? 3 : 1;
            for (var c = 0; c < shown; c++)
            {
                channels.Add((shown == 1 ? "mono" : c switch { 0 => "red", 1 => "green", _ => "blue" }, image.Statistics(c), (long)image.Width * image.Height));
            }
        }

        // The colours of one image are binned alike, so a raw bin is the same value in each; an ADU image's channels may differ in length.
        var rawBins = 0;
        foreach (var (_, histogram, _) in channels)
        {
            rawBins = Math.Max(rawBins, histogram.Histogram.Length);
        }

        var perValue = channels[0].Histogram.RescaledMaxValue ?? 1f;
        var (first, last) = fullRange ? (0, rawBins - 1) : Crowded(channels, rawBins);

        // Whole raw bins to each bin of the view: a fraction would give some one raw bin more than their neighbours, and the
        // picture a comb that is not in the image.
        var step = Math.Max(1, (int)Math.Ceiling((last - first + 1) / (double)bins));
        var count = (int)Math.Ceiling((last - first + 1) / (double)step);

        var view = ImmutableArray.CreateBuilder<ImageHistogramViewChannel>(channels.Count);
        foreach (var (name, histogram, pixels) in channels)
        {
            var counts = new long[count];
            for (var raw = first; raw < Math.Min(first + (count * step), histogram.Histogram.Length); raw++)
            {
                counts[(raw - first) / step] += histogram.Histogram[raw];
            }

            view.Add(new ImageHistogramViewChannel(name, [.. counts], histogram.Total, pixels,
                (histogram.Median ?? float.NaN) / perValue, (histogram.MAD ?? float.NaN) / perValue));
        }

        return new ImageHistogramView((double)first / perValue, (double)(first + (count * step)) / perValue, (rawBins - 1) / (double)perValue, view.MoveToImmutable());

        long Phase(int x, int y) => (long)((image.Width - x + 1) / 2) * ((image.Height - y + 1) / 2);
    }

    // The raw bins from the dimmest colour's low share to the brightest one's high share, opened a little on both sides. Raw bin 0
    // is left out of the shares: an uncovered canvas ring is exact zeros, and would hold the view at 0.
    private static (int First, int Last) Crowded(List<(string Name, ImageHistogram Histogram, long Pixels)> channels, int rawBins)
    {
        var (first, last) = (rawBins - 1, 0);
        foreach (var (_, histogram, _) in channels)
        {
            var bins = histogram.Histogram;
            var total = histogram.Total - bins[0];
            if (total <= 0)
            {
                continue;
            }

            var (below, low, high) = (0L, -1, bins.Length - 1);
            for (var raw = 1; raw < bins.Length; raw++)
            {
                below += bins[raw];
                if (low < 0 && below > total * LowShare)
                {
                    low = raw;
                }
                if (below >= total * HighShare)
                {
                    high = raw;
                    break;
                }
            }

            first = Math.Min(first, Math.Max(low, 0));
            last = Math.Max(last, high);
        }

        if (last < first)
        {
            // Nothing but zeros.
            return (0, rawBins - 1);
        }

        var opening = Math.Max(1, (int)((last - first) * Opening));
        return (Math.Max(0, first - opening), Math.Min(rawBins - 1, last + opening));
    }
}
