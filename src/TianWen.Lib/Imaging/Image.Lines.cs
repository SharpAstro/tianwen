using System;
using System.Collections.Immutable;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging;

// A colour picture taken through a filter that passes emission lines: its lines taken apart, and made equally bright (docs/plans/narrowband-colour.md).
public partial class Image
{
    /// <summary>
    /// This linear colour picture with each colour holding its own line alone: out of green and blue comes what they saw of the red line, out of red what
    /// it saw of oxygen, each about its sky. A white star stays as white and as bright as it was, and so does the sky.
    /// </summary>
    /// <remarks>
    /// Pure hydrogen is <c>(1, u, v)</c> beside a white star's <c>(1, 1, 1)</c>, and pure oxygen <c>(w, 1, ..)</c>, so <c>(g - u r) / (1 - u)</c> holds none
    /// of the first and all of a white star's light. The blue of oxygen beside its green is the camera's own and stays, for the palettes weigh the two. A pixel
    /// that one of the two colours is missing from has none.
    /// </remarks>
    /// <param name="leak">What the colours see of each other's line (<see cref="LineLeak.OfAsync"/>).</param>
    public Image WithLinesApart(LineLeak leak)
    {
        if (ChannelCount < 3)
        {
            throw new ArgumentException($"Lines are taken apart in a colour picture; this one has {ChannelCount} channel(s).", nameof(leak));
        }

        var (skies, _) = ScanBackgroundRegion(new float[ChannelCount]);
        var planes = CreateChannelData(ChannelCount, Height, Width);
        TakeOut(own: 0, other: 1, leak.OxygenInRed, leak.Gains.G / leak.Gains.R);
        TakeOut(own: 1, other: 0, leak.InGreen, leak.Gains.R / leak.Gains.G);
        TakeOut(own: 2, other: 0, leak.InBlue, leak.Gains.R / leak.Gains.B);
        for (var c = 3; c < ChannelCount; c++)
        {
            GetChannelSpan(c).CopyTo(MemoryMarshal.CreateSpan(ref planes[c][0, 0], planes[c].Length));
        }

        return new Image(planes, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta with { LinesApart = true }, SamplesAreUnitReferred).WithObservedRange();

        // own' = sky + ((own - sky) - share * unit * (other - its sky)) / (1 - share), as one line in the two.
        void TakeOut(int own, int other, double share, double unit)
        {
            var (ofOwn, ofOther) = ((float)(1 / (1 - share)), (float)(-share * unit / (1 - share)));
            var rest = Finite(skies[own]) - (ofOwn * Finite(skies[own])) - (ofOther * Finite(skies[other]));
            Parallel.For(0, Height, y =>
            {
                var to = MemoryMarshal.CreateSpan(ref planes[own][y, 0], Width);
                TensorPrimitives.Multiply(GetChannelSpan(own).Slice(y * Width, Width), ofOwn, to);
                TensorPrimitives.Add(to, rest, to);
                TensorPrimitives.MultiplyAdd(GetChannelSpan(other).Slice(y * Width, Width), ofOther, to, to);
            });
        }

        static float Finite(float sky) => float.IsFinite(sky) ? sky : 0f;
    }

    /// <summary>The most a line is lifted at its own sky by <see cref="WithLinesEquallyBright"/>: its noise there grows as much.</summary>
    internal const double MostLift = 4;

    /// <summary>A line less than this part as bright as the yardstick is taken for one that is not there: the light of the stars would be all there is to lift.</summary>
    private const double LeastLight = 0.1;

    /// <summary>What <see cref="WithLinesEquallyBright"/> did to one colour: how many times its light is lifted at its sky, 1 for a colour that has hardly any and stayed
    /// as it was; and whether the lift was held at <see cref="MostLift"/>.</summary>
    internal readonly record struct LineLift(ColourChannel Colour, double Lift, bool Held);

    /// <summary>
    /// This stretched colour picture with the other lines made as bright as the one in <paramref name="yardstick"/>: each gets a midtones curve of its own above its sky, so
    /// the sky stays where it is and white stays white.
    /// </summary>
    /// <remarks>
    /// <para>The way of Bill Blanshan's and Mike Cranfield's NarrowbandNormalization for PixInsight, written from what it does (docs/plans/narrowband-colour.md, technique F).
    /// Two things are done otherwise. How bright a line is they read off all pixels, their noise and the stars with them; here it is read off blocks a star hardly
    /// changes, where one of the two lines stands out (<see cref="PictureBlocks.Lights"/>), so the same nebula gets the same curve in a rich field and in a poor one,
    /// and a line that is not there is not lifted. And their curve starts at the middle of the picture; here it starts at the sky and gently, over three times the
    /// noise, or a grainy sky would take on the line's colour.</para>
    /// <para>A look and no measurement: a picture with twice the oxygen comes out no bluer.</para>
    /// </remarks>
    /// <param name="yardstick">The colour that holds hydrogen, which stays as it is.</param>
    /// <param name="strength">How far the others are brought to its brightness: 1 all the way, 0 not at all.</param>
    /// <param name="oneOxygen">Green and blue hold one line, as a colour camera's do behind a filter for two: they get one curve, told by both.</param>
    /// <param name="lifts">What was done to each of the other colours.</param>
    internal Image WithLinesEquallyBright(ColourChannel yardstick, double strength, bool oneOxygen, out ImmutableArray<LineLift> lifts)
    {
        if (ChannelCount < 3)
        {
            throw new ArgumentException($"Lines are made equally bright in a colour picture; this one has {ChannelCount} channel(s).", nameof(yardstick));
        }

        var blocks = new PictureBlocks(this);
        var planes = CopyChannelData();
        var done = ImmutableArray.CreateBuilder<LineLift>(2);
        foreach (var colour in Enum.GetValues<ColourChannel>())
        {
            if (colour == yardstick)
            {
                continue;
            }

            // Oxygen in one: two parts green and one part blue, as the palettes weigh them.
            var told = oneOxygen && yardstick is ColourChannel.Red ? (0, 2 / 3.0, 1 / 3.0) : Only(colour);
            if (blocks.Lights(Only(yardstick), told) is not { First: > 0 } light || light.Second < LeastLight * light.First)
            {
                done.Add(new LineLift(colour, 1, Held: false));
                continue;
            }

            // Both as a part of the way from the sky to white; the midtones balance that takes the one to where it is wanted, and the lift it gives at the sky.
            var (aim, own) = (Math.Min(light.First / (1 - SkyOf(Only(yardstick))), 0.95), Math.Min(light.Second / (1 - SkyOf(told)), 0.95));
            var wanted = own + (strength * (aim - own));
            var midtones = own * (1 - wanted) / (own + wanted - (2 * own * wanted));
            var held = midtones < 1 / (1 + MostLift);
            midtones = Math.Max(midtones, 1 / (1 + MostLift));
            done.Add(new LineLift(colour, (1 - midtones) / midtones, held));
            Lift(planes[(int)colour], (float)blocks.Sky((int)colour), (float)(3 * blocks.Noise((int)colour)), (float)midtones);
        }

        lifts = done.ToImmutable();
        return new Image(planes, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta, SamplesAreUnitReferred).WithObservedRange();

        static (double R, double G, double B) Only(ColourChannel colour)
            => (colour is ColourChannel.Red ? 1 : 0, colour is ColourChannel.Green ? 1 : 0, colour is ColourChannel.Blue ? 1 : 0);

        double SkyOf((double R, double G, double B) weights) => (weights.R * blocks.Sky(0)) + (weights.G * blocks.Sky(1)) + (weights.B * blocks.Sky(2));

        void Lift(float[,] plane, float sky, float gently, float midtones) => Parallel.For(0, Height, y =>
        {
            foreach (ref var value in MemoryMarshal.CreateSpan(ref plane[y, 0], Width))
            {
                // The sky and what lies below it stay, and so does what is white or above it (a deblurred star). Not a number is neither.
                if (value > sky && value < 1f)
                {
                    var above = (value - sky) / (1f - sky);
                    var lifted = 1f - ((1f - (((midtones - 1f) * above) / ((((2f * midtones) - 1f) * above) - midtones))) * (1f - sky));
                    var share = value - sky < gently ? (value - sky) / gently : 1f;
                    value += share * share * (3f - (2f * share)) * (lifted - value);
                }
            }
        });
    }
}
