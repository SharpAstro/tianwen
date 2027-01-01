using System;
using System.Linq;
using System.Threading;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Imaging.Stacking
{
    /// <summary>
    /// What a coverage plane IS, in one place: a single-channel image whose pixel is how many frames
    /// put a finite sample there, averaged over the channels, on a scale whose maximum is the frame
    /// count. Every strategy that can answer that question answers it through here.
    /// </summary>
    /// <remarks>
    /// <para>It exists because the alternative is each strategy finalising its own, which is four
    /// copies of the same four arguments and no file to review when one of them drifts. The scale
    /// matters and is easy to get wrong in a copy: <c>maxValue</c> is the FRAME COUNT, not 1, so the
    /// exact crop tier can tell a pixel eleven frames reached from one that two did, and a plane
    /// written with <c>maxValue: 1</c> reads as fully covered everywhere.</para>
    ///
    /// <para>A drizzle strategy's coverage is its accumulated WEIGHT, not a count, so it comes through
    /// <see cref="FromDrizzleWeights"/>, which labels the plane with the weight it actually reached.</para>
    /// </remarks>
    internal static class CoveragePlane
    {
        /// <summary>
        /// Says by NaN which pixels of <paramref name="stack"/> no light gave a colour, as a drizzle does; an integration of warped lights wrote 0 there. Returns how many pixels lack a colour.
        /// </summary>
        /// <param name="stack">The stack, whose own planes are written to.</param>
        /// <param name="but">Pixels that are neither asked nor counted: the ring round the picture, which a master holds as zeros (<see cref="Image.AbsentPixels"/>). What is left are holes inside it, such as a droplet of dew
        /// leaves (<see cref="Calibration.SensorDroplets"/>), and a hole is filled only where it is NaN (<see cref="Image.FillInteriorHolesInPlace"/>).</param>
        internal static int MarkWhereNoLightReached(IntegrationResult stack, BitMatrix? but = null)
        {
            var (master, lacking) = (stack.Master, 0);
            float[][,] planes = [.. Enumerable.Range(0, master.ChannelCount).Select(master.GetChannelArray)];
            float[][,]? counts = stack.Coverage is { } coverage ? [.. planes.Select((_, channel) => coverage.GetChannelArray(Math.Min(channel, coverage.ChannelCount - 1)))] : null;
            // One plane of counts for all colours holds their mean. Where no light has one of them, that is at most every light in each of the others.
            var lacksOne = planes.Length > 1 && stack.Coverage is { ChannelCount: 1 } shared ? ((shared.MaxValue * (planes.Length - 1)) + 0.5f) / planes.Length : 0f;
            ParallelFor.RunBands(master.Height, (from, to) =>
            {
                var its = 0;
                for (var y = from; y < to; y++)
                {
                    for (var x = 0; x < master.Width; x++)
                    {
                        if (but is { } ring && ring[y, x])
                        {
                            continue;
                        }
                        var lacks = false;
                        for (var channel = 0; channel < planes.Length; channel++)
                        {
                            var plane = planes[channel];
                            // At a light's very edge, and at that of a hole, a pixel can have one colour and not the others. Where nobody counted, what the stack holds has to say it.
                            if (counts is null ? plane[y, x] == 0f : counts[channel][y, x] <= 0f || (counts[channel][y, x] < lacksOne && plane[y, x] == 0f))
                            {
                                plane[y, x] = float.NaN;
                            }
                            lacks |= float.IsNaN(plane[y, x]);
                        }
                        its += lacks ? 1 : 0;
                    }
                }
                Interlocked.Add(ref lacking, its);
            });
            return lacking;
        }

        /// <summary>The per-pixel counts a sink accumulated, as a coverage image.</summary>
        internal static Image Finalise(IIntegrationSink sink, int frameCount, in ImageMeta meta)
            => sink.FinaliseAsImage(
                BitDepth.Float32,
                maxValue: frameCount,
                minValue: 0f,
                pedestal: 0f,
                meta: meta);

        /// <summary>The same, for a strategy that assembled the plane itself from per-strip
        /// coverage it already had.</summary>
        internal static Image FromPlane(float[][,] data, int frameCount, in ImageMeta meta)
            => new Image(
                data: data,
                bitDepth: BitDepth.Float32,
                maxValue: frameCount,
                minValue: 0f,
                pedestal: 0f,
                imageMeta: meta);

        /// <summary>
        /// The same, for a strategy that already holds each colour's counts as plain arrays. Nothing is
        /// recounted: a two-pass strategy tallies contributing samples to compute its mean and can
        /// simply hand that tally over.
        /// </summary>
        internal static Image FromCounts(uint[][,] counts, int frameCount, in ImageMeta meta)
        {
            var height = counts[0].GetLength(0);
            var width = counts[0].GetLength(1);
            var data = Image.CreateChannelData(1, height, width);
            var plane = data[0];
            var inv = 1f / counts.Length;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var total = 0L;
                    foreach (var colour in counts)
                    {
                        total += colour[y, x];
                    }
                    plane[y, x] = total * inv;
                }
            }

            return new Image(
                data: data,
                bitDepth: BitDepth.Float32,
                maxValue: frameCount,
                minValue: 0f,
                pedestal: 0f,
                imageMeta: meta);
        }

        /// <summary>
        /// A drizzle's per-channel accumulated weight as its coverage image, labelled with the OBSERVED
        /// peak weight. Both drizzle strategies finalise through here.
        /// </summary>
        /// <remarks>
        /// A weight is not bounded by anything the strategy knows up front: it is roughly N/4 per red or
        /// blue photosite and N/2 per green one over N RGGB frames, times the drop's overlap. Both
        /// strategies used to label it <c>maxValue: 1</c>, so every sidecar they wrote said
        /// <c>DATAMAX = 1</c> over weights up to 69 on a 135-frame stack. A reader that believed it saw
        /// a unit-scaled image, every sample past its histogram, and no median (#804). The label is
        /// what <c>WriteToFitsFile</c> writes as <c>DATAMAX</c>, so it must be a peak the samples keep to.
        /// </remarks>
        internal static Image FromDrizzleWeights(float[][,] weights, in ImageMeta meta)
        {
            var (_, peak) = Image.ObservedRange(weights);
            return new Image(
                data: weights,
                bitDepth: BitDepth.Float32,
                // No finite weight at all (or none above zero) keeps the old label: DATAMAX = 1 over
                // zeros states a range the samples keep to, where 0 or NaN would state none.
                maxValue: peak > 0f ? peak : 1f,
                minValue: 0f,
                pedestal: 0f,
                imageMeta: meta);
        }
    }
}
