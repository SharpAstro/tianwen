using System;
using System.Collections.Immutable;
using System.Threading;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    // By the one delegate every pooled plane goes back by, such a plane is known.
    private static readonly Action<float[,]> ToThePool = static plane => Array2DPool<float>.Return(plane);

    /// <summary>
    /// Whether every plane of this picture is the pool's (convention 3 above). Then it is its owner's alone: what a step makes of it can be the pool's too, and be made in its own planes.
    /// </summary>
    internal bool IsPooled => _channelBuffers is { } buffers && Array.TrueForAll(buffers, static buffer => buffer?.GoesBackBy(ToThePool) is true);

    /// <summary>Planes of the pool, each as its last user left it.</summary>
    private static float[][,] RentPlanes(int count, int height, int width)
    {
        var planes = new float[count][,];
        for (var c = 0; c < count; c++)
        {
            planes[c] = Array2DPool<float>.Rent(height, width);
        }
        return planes;
    }

    /// <summary>A picture of <paramref name="planes"/> that were rented for it, every sample of which has been written: a rented one comes as its last user left it.</summary>
    internal static Image OfRented(float[][,] planes, BitDepth bitDepth, float maxValue, float minValue, float pedestal, ImageMeta imageMeta)
    {
        var rented = new bool[planes.Length];
        Array.Fill(rented, true);
        return new Image(WrapPooledPlanes(planes, rented, minValue, maxValue), bitDepth, pedestal, imageMeta);
    }

    /// <summary>
    /// This picture's planes under another header, for a step that has changed them in place. What is owed for them goes with them: this picture is spent, as by <see cref="Release"/>, and
    /// no plane has gone back.
    /// </summary>
    /// <param name="asDepth">What the samples are now.</param>
    /// <param name="minValue">Under which none of them lies.</param>
    /// <param name="addedPedestal">What the step has added to each of them.</param>
    internal Image HandOver(BitDepth asDepth, float minValue, float addedPedestal = 0f)
    {
        var channels = Planes;
        // In the order of a release, for the same two readers.
        _released = true;
        var buffers = Interlocked.Exchange(ref _channelBuffers, null);
        _recycled = buffers is not null;
        var handed = ImmutableArray.CreateBuilder<Channel>(channels.Length);
        for (var c = 0; c < channels.Length; c++)
        {
            handed.Add(channels[c] with { MinValue = minValue, MaxValue = MaxValue, Buffer = buffers?[c] });
        }
        return new Image(handed.MoveToImmutable(), asDepth, pedestal + addedPedestal, imageMeta, samplesAreUnitReferred);
    }
}
