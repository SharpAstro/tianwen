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
    public Image WithLinesApart(LineLeak leak) => WithLinesApart(LinesApartBy(leak)).WithObservedRange();

    /// <summary>What takes <paramref name="leak"/> out of this picture (<see cref="WithLinesApart(LineLeak)"/>), as numbers about its skies.</summary>
    internal LinesTakenApart LinesApartBy(LineLeak leak)
    {
        if (ChannelCount < 3)
        {
            throw new ArgumentException($"Lines are taken apart in a colour picture; this one has {ChannelCount} channel(s).", nameof(leak));
        }

        return leak.From(ScanBackgroundRegion(new float[ChannelCount]).PerChannel);
    }

    /// <summary><paramref name="value"/>, in this picture's units, as a stretch's statistics hold a pedestal (<see cref="ChannelStretchStats.Pedestal"/>).</summary>
    internal float AsPedestal(float value) => IsUnitScaledFloat ? value : value / MaxValue;

    /// <summary>This picture with its lines taken apart by <paramref name="lines"/>.</summary>
    private Image WithLinesApart(LinesTakenApart lines)
    {
        var planes = CreateChannelData(ChannelCount, Height, Width);
        for (var c = 0; c < 3; c++)
        {
            TakeLinesApart(lines, c, planes[c]);
        }

        for (var c = 3; c < ChannelCount; c++)
        {
            GetChannelSpan(c).CopyTo(MemoryMarshal.CreateSpan(ref planes[c][0, 0], planes[c].Length));
        }

        return new Image(planes, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta with { LinesApart = true }, SamplesAreUnitReferred);
    }

    /// <summary>
    /// One colour of this picture with its lines taken apart by <paramref name="lines"/>, in <paramref name="plane"/>, as a grey picture that says it is as bright as this
    /// one and as dark as <paramref name="least"/>: what is measured on it is in the units this one is stretched in.
    /// </summary>
    internal Image LineApart(LinesTakenApart lines, int colour, float[,] plane, float least)
    {
        TakeLinesApart(lines, colour, plane);
        return new Image([plane], BitDepth.Float32, MaxValue, least, pedestal, imageMeta with { LinesApart = true, SensorType = SensorType.Monochrome }, SamplesAreUnitReferred);
    }

    /// <summary>The darkest value this picture has in any colour once its lines are taken apart by <paramref name="lines"/>, one colour after the other in <paramref name="plane"/>.</summary>
    internal float LeastWithLinesApart(LinesTakenApart lines, float[,] plane)
    {
        var least = float.PositiveInfinity;
        for (var c = 0; c < 3; c++)
        {
            TakeLinesApart(lines, c, plane);
            // No number where the colour holds none, and then the other one's counts.
            least = float.MinNumber(least, ObservedRange([plane]).Min);
        }
        return float.IsFinite(least) ? least : MinValue;
    }

    private void TakeLinesApart(LinesTakenApart lines, int colour, float[,] plane)
    {
        // Red holds the one line; green and blue hold the other.
        var other = colour == 0 ? 1 : 0;
        var (ofOwn, ofOther, rest) = (PickChannel(lines.Own, colour), PickChannel(lines.Other, colour), PickChannel(lines.Rest, colour));
        Parallel.For(0, Height, y =>
        {
            var to = MemoryMarshal.CreateSpan(ref plane[y, 0], Width);
            var own = GetChannelSpan(colour).Slice(y * Width, Width);
            var others = GetChannelSpan(other).Slice(y * Width, Width);
            TensorPrimitives.Multiply(own, ofOwn, to);
            TensorPrimitives.Add(to, rest, to);
            TensorPrimitives.MultiplyAdd(others, ofOther, to, to);
            // An exact zero in both is a place no frame reached, and stays one (LinesTakenApart.Of).
            for (var x = 0; x < to.Length; x++)
            {
                if (own[x] == 0f && others[x] == 0f)
                {
                    to[x] = 0f;
                }
            }
        });
    }

    /// <summary>The most a line is lifted at its own sky by <see cref="WithLinesEquallyBright"/>: its noise there grows as much.</summary>
    internal const double MostLift = 4;

    /// <summary>A line less than this part as bright as the yardstick is taken for one that is not there: the light of the stars would be all there is to lift.</summary>
    private const double LeastLight = 0.1;

    /// <summary>How far above its sky a lifted line comes in slowly, in its noise: a grainy sky would take on the line's colour.</summary>
    internal const double GentleStart = 3;

    /// <summary>Hydrogen, which a colour camera's red holds.</summary>
    internal static (double R, double G, double B) Hydrogen => (1, 0, 0);

    /// <summary>The oxygen of a colour camera in one: two parts green and one part blue, as the palettes weigh them.</summary>
    internal static (double R, double G, double B) OneOxygen => (0, 2 / 3.0, 1 / 3.0);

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

            if (MidtonesToMatch(blocks, Only(yardstick), oneOxygen && yardstick is ColourChannel.Red ? OneOxygen : Only(colour), strength) is not { } match)
            {
                done.Add(new LineLift(colour, 1, Held: false));
                continue;
            }

            done.Add(new LineLift(colour, (1 - match.Midtones) / match.Midtones, match.Held));
            Lift(planes[(int)colour], (float)blocks.Sky((int)colour), (float)(GentleStart * blocks.Noise((int)colour)), (float)match.Midtones);
        }

        lifts = done.ToImmutable();
        return new Image(planes, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta, SamplesAreUnitReferred).WithObservedRange();

        static (double R, double G, double B) Only(ColourChannel colour)
            => (colour is ColourChannel.Red ? 1 : 0, colour is ColourChannel.Green ? 1 : 0, colour is ColourChannel.Blue ? 1 : 0);

        void Lift(float[,] plane, float sky, float gently, float midtones) => Parallel.For(0, Height, y =>
        {
            foreach (ref var value in MemoryMarshal.CreateSpan(ref plane[y, 0], Width))
            {
                value = LineLifted(value, sky, gently, midtones);
            }
        });
    }

    /// <summary>
    /// The midtones balance that brings the line told by <paramref name="told"/> to the brightness of the one told by <paramref name="yardstick"/>, as far as
    /// <paramref name="strength"/> says, and whether it was held at <see cref="MostLift"/>. Null where hardly any of the line is there.
    /// </summary>
    internal static (double Midtones, bool Held)? MidtonesToMatch(
        PictureBlocks blocks, (double R, double G, double B) yardstick, (double R, double G, double B) told, double strength)
    {
        if (blocks.Lights(yardstick, told) is not { First: > 0 } light || light.Second < LeastLight * light.First)
        {
            return null;
        }

        // Both as a part of the way from the sky to white; the balance that takes the one to where it is wanted.
        var (aim, own) = (Math.Min(light.First / (1 - SkyOf(yardstick)), 0.95), Math.Min(light.Second / (1 - SkyOf(told)), 0.95));
        var wanted = own + (strength * (aim - own));
        var midtones = own * (1 - wanted) / (own + wanted - (2 * own * wanted));
        return (Math.Max(midtones, 1 / (1 + MostLift)), midtones < 1 / (1 + MostLift));

        double SkyOf((double R, double G, double B) weights) => (weights.R * blocks.Sky(0)) + (weights.G * blocks.Sky(1)) + (weights.B * blocks.Sky(2));
    }

    /// <summary>
    /// One stretched value of a line through a midtones curve of its own above its sky, which comes in slowly over <paramref name="gently"/>. The sky and what lies below it
    /// stay, and so does what is white or above it (a deblurred star). Not a number is neither. The shader's <c>lineLifted</c> is the same arithmetic.
    /// </summary>
    internal static float LineLifted(float value, float sky, float gently, float midtones)
    {
        if (!(value > sky && value < 1f))
        {
            return value;
        }

        var above = (value - sky) / (1f - sky);
        var lifted = 1f - ((1f - (((midtones - 1f) * above) / ((((2f * midtones) - 1f) * above) - midtones))) * (1f - sky));
        var share = value - sky < gently ? (value - sky) / gently : 1f;
        return value + (share * share * (3f - (2f * share)) * (lifted - value));
    }
}
