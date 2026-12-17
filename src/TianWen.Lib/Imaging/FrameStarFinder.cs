using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Every star a frame shows, for the overlay that says so (#2206): the star remover's finder
/// (<see cref="PointSourceFinder"/>), which sees the saturated, the faint and those at the edge, over the frame's
/// luminance.
/// </summary>
/// <remarks>
/// <para><see cref="Image.FindStarsAsync"/> answers another question, which stars the frame can be MEASURED by: it stops at
/// 2,000, skips 15 px at every edge and refuses an HFD over 28. Its callers (the grade, HFD, the solver) keep it as it is.</para>
/// <para><b>In tiles</b>, since the finder holds five planes of floats beside the frame: whole, a 60 megapixel frame would
/// need 1.2 GB. Each tile takes its own noise too, so a vignetted corner is judged by its own sky.</para>
/// <para><b>A mosaic is read through a running 2 by 2 mean</b>: any such square holds one red, two green and one blue
/// photosite, so the mean has no colour pattern for the finder to take for stars. It lies half a pixel on, which the
/// answer takes back.</para>
/// <para><b>A warm pixel is no star.</b> The matched filter makes a star of any lone bright photosite, and an uncalibrated
/// light has thousands. A pixel that stands alone, its eight neighbours in any colour at the sky, is put back to the sky
/// first. The sharpest star an optic draws still lights a neighbour.</para>
/// </remarks>
public static class FrameStarFinder
{
    /// <summary>The finder's threshold, the star remover's own for a star.</summary>
    public const float DefaultThresholdSigma = 5f;

    /// <summary>The star size taken where the frame has none measured.</summary>
    private const float DefaultFwhm = 3f;

    private const int TileCore = 1536;

    // Two of the finder's largest sky blocks, so a star on a tile's edge has its own sky on both sides.
    private const int TileMargin = 128;

    /// <summary>The share of a lone pixel's height its brightest neighbour stays under.</summary>
    private const float LoneNeighbourShare = 0.12f;

    /// <summary>
    /// The stars of <paramref name="image"/>, the most significant first. Reads the planes, so a caller whose image can
    /// give them up holds it meanwhile. Off the render thread: seconds on a full frame.
    /// </summary>
    /// <param name="fwhm">The frame's star size in pixels (<see cref="FrameFindings.MedianFwhm"/>); NaN for not measured.</param>
    public static ImmutableArray<StarMark> Find(Image image, float fwhm, float thresholdSigma = DefaultThresholdSigma, CancellationToken cancellationToken = default)
    {
        var (width, height) = (image.Width, image.Height);
        var size = float.IsFinite(fwhm) && fwhm > 0f ? fwhm : DefaultFwhm;
        var absent = image.AbsentPixels();

        var tiles = new List<(int X, int Y)>();
        for (var y = 0; y < height; y += TileCore)
        {
            for (var x = 0; x < width; x += TileCore)
            {
                tiles.Add((x, y));
            }
        }

        var found = new ConcurrentBag<StarMark>();
        Parallel.ForEach(tiles,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), CancellationToken = cancellationToken },
            tile => FindInTile(image, tile.X, tile.Y, absent, size, thresholdSigma, found));

        var stars = found.ToArray();
        // The place settles a tie, so the order does not depend on which tile ended first.
        Array.Sort(stars, static (a, b) => b.Significance.CompareTo(a.Significance) is var bySignificance && bySignificance != 0
            ? bySignificance
            : (a.Y, a.X).CompareTo((b.Y, b.X)));
        return ImmutableArray.Create(stars);
    }

    private static void FindInTile(Image image, int coreX, int coreY, BitMatrix? absent, float fwhm, float thresholdSigma, ConcurrentBag<StarMark> found)
    {
        var left = Math.Max(0, coreX - TileMargin);
        var top = Math.Max(0, coreY - TileMargin);
        var right = Math.Min(image.Width, coreX + TileCore + TileMargin);
        var bottom = Math.Min(image.Height, coreY + TileCore + TileMargin);
        var (width, height) = (right - left, bottom - top);

        var plane = Luminance(image, left, top, width, height);
        var mosaic = image.IsCfaMosaic;
        FlattenLonePixels(plane, width, height, mosaic);
        if (mosaic)
        {
            plane = RunningSquareMean(plane, width, height);
        }

        var missing = new BitMatrix(height, width);
        var any = false;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (!float.IsFinite(plane[(y * width) + x]) || (absent is { } ring && ring[y + top, x + left]))
                {
                    missing[y, x] = true;
                    any = true;
                }
            }
        }

        var offset = mosaic ? 0.5f : 0f;
        var (sources, _) = PointSourceFinder.Find(plane, width, height, any ? missing : null, fwhm, thresholdSigma);
        foreach (var source in sources)
        {
            var (x, y) = (source.X + left + offset, source.Y + top + offset);
            // Each star is its core tile's, so the margins two tiles share give it once.
            if (x >= coreX && x < coreX + TileCore && y >= coreY && y < coreY + TileCore)
            {
                found.Add(new StarMark(x, y, source.Significance, Catalogue: null));
            }
        }
    }

    /// <summary>The mean of the image's channels over one tile; NaN where any has none.</summary>
    private static float[] Luminance(Image image, int left, int top, int width, int height)
    {
        var plane = new float[width * height];
        for (var c = 0; c < image.ChannelCount; c++)
        {
            var channel = image.GetChannelSpan(c);
            for (var y = 0; y < height; y++)
            {
                var row = channel.Slice(((y + top) * image.Width) + left, width);
                var into = plane.AsSpan(y * width, width);
                for (var x = 0; x < width; x++)
                {
                    into[x] += row[x];
                }
            }
        }

        if (image.ChannelCount > 1)
        {
            var share = 1f / image.ChannelCount;
            for (var i = 0; i < plane.Length; i++)
            {
                plane[i] *= share;
            }
        }
        return plane;
    }

    /// <summary>
    /// Puts every pixel that stands alone back to the sky of its colour. On a mosaic the four photosites of a square have
    /// skies of their own, so each is compared above its own.
    /// </summary>
    private static void FlattenLonePixels(float[] plane, int width, int height, bool mosaic)
    {
        Span<float> sky = stackalloc float[4];
        Span<float> noise = stackalloc float[4];
        for (var site = 0; site < (mosaic ? 4 : 1); site++)
        {
            (sky[site], noise[site]) = SkyOf(plane, width, height, mosaic ? site : null);
        }
        if (!mosaic)
        {
            sky.Fill(sky[0]);
            noise.Fill(noise[0]);
        }

        for (var y = 1; y < height - 1; y++)
        {
            for (var x = 1; x < width - 1; x++)
            {
                var i = (y * width) + x;
                var own = SiteOf(x, y);
                var above = plane[i] - sky[own];
                if (!(above > 5f * noise[own]))
                {
                    continue;
                }

                var alone = true;
                for (var dy = -1; alone && dy <= 1; dy++)
                {
                    for (var dx = -1; alone && dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0)
                        {
                            continue;
                        }
                        var site = SiteOf(x + dx, y + dy);
                        alone = plane[i + (dy * width) + dx] - sky[site] <= Math.Max(LoneNeighbourShare * above, 2.5f * noise[site]);
                    }
                }
                if (alone)
                {
                    plane[i] = sky[own];
                }
            }
        }
    }

    /// <summary>Which photosite of a 2 by 2 square a tile's pixel is. Which colour that is does not matter here.</summary>
    private static int SiteOf(int x, int y) => ((y & 1) << 1) | (x & 1);

    /// <summary>The median of a tile, or of one photosite of its squares, and the spread about it as a standard deviation.</summary>
    private static (float Sky, float Noise) SkyOf(float[] plane, int width, int height, int? site)
    {
        // Every eighth square or pixel: a sky and a spread need thousands of samples, not millions.
        var samples = new List<float>(width * height / 32);
        for (var y = site is { } sy ? sy >> 1 : 0; y < height; y += 8)
        {
            for (var x = site is { } sx ? sx & 1 : 0; x < width; x += 4)
            {
                if (plane[(y * width) + x] is var v && float.IsFinite(v))
                {
                    samples.Add(v);
                }
            }
        }
        if (samples.Count == 0)
        {
            return (0f, float.PositiveInfinity);
        }

        var (sky, spread) = StatisticsHelper.UpperMedianAndMad(CollectionsMarshal.AsSpan(samples));
        return (sky, 1.4826f * spread);
    }

    /// <summary>
    /// The mean of each pixel with its right, lower and lower right neighbours. NaN, so absent, in the last row and column: they
    /// have no whole square, and half of one has a colour of its own, which stands out from the rest like a line of stars.
    /// </summary>
    private static float[] RunningSquareMean(float[] plane, int width, int height)
    {
        var mean = new float[plane.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width) + x;
                mean[i] = y + 1 < height && x + 1 < width
                    ? 0.25f * (plane[i] + plane[i + 1] + plane[i + width] + plane[i + width + 1])
                    : float.NaN;
            }
        }
        return mean;
    }
}
