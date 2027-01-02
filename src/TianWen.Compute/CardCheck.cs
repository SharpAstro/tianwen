using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using TianWen.Lib;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Vortice.Vulkan;

namespace TianWen.Compute;

/// <summary>
/// Whether a card adds up as the processor does: a few small frames through both, and every number of every sum compared. A driver is not taken at its word, for what one does with a product that is
/// added to is not in any of its promises (<c>Shaders/drizzle.glsl</c>).
/// </summary>
internal static class CardCheck
{
    // The fourth one is bent and goes to the card by itself: three go together before it, then as many as ever do (CardDrizzle.MostAtOnce), and one is left over.
    private const int Width = 132, Height = 98, CanvasWidth = 150, CanvasHeight = 112, Frames = 4 + CardDrizzle.MostAtOnce + 1;

    /// <summary>Why <paramref name="info"/> will not do; null where every number is the processor's.</summary>
    public static string? Fails(VulkanCards cards, CardInfo info)
    {
        DrizzleClip?[] clips = [new DrizzleClip(2f, 2.5f, MinOtherWeight: 1f), null];
        try
        {
            using var processor = new ProcessorDrizzle(CanvasWidth, CanvasHeight, 0.5f, clips);
            using var card = Open(cards.Open(info), clips);
            var frames = Make();
            AddUp(processor, frames);
            AddUp(card, frames);
            var apart = clips.Select((_, target) => Apart(processor.End(target), card.End(target))).Sum();
            return apart == 0 ? null : $"{apart} numbers of its check are not the processor's";
        }
        catch (Exception ex) when (ex is VkException or DrizzleAdderException)
        {
            return $"it fails its check: {ex.Message}";
        }
    }

    private static CardDrizzle Open(Card card, DrizzleClip?[] clips)
    {
        // Lets go of the card itself where it fails.
        return new CardDrizzle(card, CanvasWidth, CanvasHeight, 0.5f, clips);
    }

    private static void AddUp(IDrizzleAdder adder, IReadOnlyList<(DrizzleFrame Frame, BitMatrix Bad)> frames)
    {
        foreach (var (frame, bad) in frames)
        {
            adder.Add(frame, [new DrizzleShare(0, DrizzleSums.Moments, bad), new DrizzleShare(1, DrizzleSums.Everything, null)]);
        }
        adder.EndMoments();
        foreach (var (frame, bad) in frames)
        {
            adder.Add(frame, [new DrizzleShare(0, DrizzleSums.Clipped, bad)]);
        }
    }

    /// <summary>Frames with all that a real one has: a sky that slopes, noise, stars and photosites that are far off, some without a value and some masked; each turned and moved, one right round
    /// and one bent, in every other one red and blue beside green, and every third at the contrast its stars say, each colour counting by itself.</summary>
    internal static (DrizzleFrame Frame, BitMatrix Bad)[] Make()
    {
        int[,] pattern = { { 0, 1 }, { 1, 2 } };
        float[] level = [510f, 690f, 690f, 605f];
        var stats = new Normalizer.CfaNormalizationStats(new([64f], [510f]), new([64f], [690f]), new([64f], [605f]));
        var (bySky, byStars) = (CfaLevel.Normalised(stats, 0.5f, pattern),
            CfaLevel.AtContrast(stats, new FrameContrast(new Vector3(0.0021f, 0.0017f, 0.0019f), new Vector3(1.31f, 0.83f, 0.67f)), 0.5f, pattern));
        var steep = new LocalSky.SteepBlocks();
        var frames = new (DrizzleFrame, BitMatrix)[Frames];
        for (var f = 0; f < Frames; f++)
        {
            var random = new Random(f);
            var plane = new float[Height, Width];
            var bad = new BitMatrix(Height, Width);
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var noise = 40f * (float)(random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5);
                    plane[y, x] = random.Next(500) == 0 ? float.NaN : level[((y & 1) << 1) | (x & 1)] + (0.11f * x) + (0.07f * y) + noise + (random.Next(60) == 0 ? 900f : 0f);
                    bad[y, x] = random.Next(200) == 0;
                }
            }
            var raw = new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta());
            var whole = f % 3 == 1 ? byStars : bySky;
            var middle = new Vector2(Width / 2f, Height / 2f);
            var map = Matrix3x2.CreateRotation((f == 2 ? MathF.PI : 0f) + (0.013f * (f - 2)), middle) * Matrix3x2.CreateTranslation(8.3f + (0.37f * f), 7.1f - (0.21f * f));
            var shifts = (f & 1) == 0 ? default : new ChannelShifts(new Vector2(0.7f, -0.4f), default, new Vector2(-1.3f, 0.6f), new Vector3(0.0004f, 0f, -0.0003f), middle);
            var place = f == 3 && LightPatches.Bent(Width, Height, (x, y) => Bent(x, y, map), side: 32) is { } patches ? patches : LightPatches.InOnePiece(Width, Height, map);
            var sky = LocalSky.Of(LocalSky.Read(raw, whole, pattern, place, shifts, CanvasWidth, CanvasHeight), steep);
            frames[f] = (new DrizzleFrame(raw, new OntoTheLevel(whole, sky), place, pattern, shifts), bad);
        }
        return frames;

        // Its corners two pixels farther out than the rest of it says.
        static (double X, double Y)? Bent(double x, double y, Matrix3x2 map)
        {
            var from = new Vector2((float)x - (Width / 2f), (float)y - (Height / 2f));
            var at = Vector2.Transform(new Vector2(Width / 2f, Height / 2f) + (from * (1f + (0.024f * from.LengthSquared() / ((Width * Width / 4f) + (Height * Height / 4f))))), map);
            return (at.X, at.Y);
        }
    }

    /// <summary>How many numbers of <paramref name="a"/> and <paramref name="b"/> are not the same to the bit.</summary>
    internal static long Apart(DrizzlePlanes a, DrizzlePlanes b)
    {
        var apart = Planes(a.Flux, b.Flux) + Planes(a.Weight, b.Weight) + Planes(a.Places.Across, b.Places.Across) + Planes(a.Places.Down, b.Places.Down);
        if (a is { Moments: { } moments, Scatter: { } scatter } && b is { Moments: { } others, Scatter: { } spread })
        {
            apart += Planes(moments.Sum, others.Sum) + Planes(moments.Weight, others.Weight) + Planes(moments.Squares, others.Squares)
                + Planes(scatter.AreaSquares, spread.AreaSquares) + Planes(scatter.CentredSums, spread.CentredSums) + Planes(scatter.CentredSquares, spread.CentredSquares);
        }
        return apart + Math.Abs(a.LeftOut - b.LeftOut) + Math.Abs(a.Judged - b.Judged);

        static long Planes(float[][,] one, float[][,] other) => one.Zip(other, static (p, q) =>
        {
            var bits = MemoryMarshal.Cast<float, int>(MemoryMarshal.CreateReadOnlySpan(ref p[0, 0], p.Length));
            var others = MemoryMarshal.Cast<float, int>(MemoryMarshal.CreateReadOnlySpan(ref q[0, 0], q.Length));
            var count = 0L;
            for (var i = 0; i < bits.Length; i++)
            {
                count += bits[i] == others[i] ? 0 : 1;
            }
            return count;
        }).Sum();
    }
}
