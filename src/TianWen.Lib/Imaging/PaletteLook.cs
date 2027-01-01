using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging;

/// <summary>
/// How a palette for two lines (<see cref="LinePalette"/>) shows a linear picture taken through a filter for hydrogen and oxygen, in one go: its lines taken apart
/// (<see cref="LineLeak"/>), each colour stretched by itself, the oxygen lifted to the brightness of the hydrogen (<see cref="Image.WithLinesEquallyBright"/>) and the
/// palette laid on (<see cref="Image.LayPalette"/>). What the steps <c>image separate-lines</c>, <c>stretch</c>, <c>normalize-lines</c> and <c>palette</c> write, as
/// numbers in the stretch of a picture that is only drawn. It is the same for every palette, so a picture is read once and shown in any of them.
/// </summary>
/// <remarks>
/// <para><b>It holds no pixels</b>: what the stretch has to know of the picture with its lines apart (<see cref="Stats"/>) and the levels of its blocks, half a
/// megabyte for nine megapixels. The oxygen's curve goes by the stretched picture, so it changes with the stretch, and <see cref="On"/> works it out from the
/// blocks alone, in a few milliseconds.</para>
/// <para>Where it is not known what the camera's colours see of each other's line (<see cref="Words"/> says what is missing), they stay as they are and the rest is
/// done.</para>
/// </remarks>
internal sealed class PaletteLook
{
    private readonly PictureBlocks _blocks;
    private Drawn? _last;

    private readonly (float R, float G, float B) _skyShift;

    private PaletteLook(LinesTakenApart lines, ChannelStretchStats[] stats, PictureBlocks blocks, string words, float zero, string? leftMixed = null)
        => (Lines, Stats, _blocks, Words, LeftMixed, _skyShift) = (lines, stats, blocks, words, leftMixed, (zero - stats[0].Pedestal, zero - stats[1].Pedestal, zero - stats[2].Pedestal));

    /// <summary>What takes the lines apart; none where that is not known.</summary>
    public LinesTakenApart Lines { get; }

    /// <summary>The statistics of each colour once its line is alone in it: what the stretch is solved from in place of the picture's own.</summary>
    public ChannelStretchStats[] Stats { get; }

    /// <summary>What was done to the lines, or why not, for a log and a person.</summary>
    public string Words { get; }

    /// <summary>Why the lines were left as the camera mixed them, as the end of a sentence that begins with that; null where they were taken apart.</summary>
    public string? LeftMixed { get; }

    /// <summary>
    /// Reads the look off a picture's pixels: some hundred milliseconds for nine megapixels, so off the thread that draws.
    /// </summary>
    /// <param name="picture">A linear picture of three colours, in the units and with the pedestal the stretch will find it in.</param>
    /// <param name="meta">What is known of it: its camera, its filter and the balance measured on its stars, which says how strongly its colours stand beside each other.</param>
    /// <param name="cancellationToken">Cancels the wait for the curves of cameras and filters.</param>
    /// <param name="darkest">The value that whoever draws the picture measures its sky above: the picture's own darkest, unless <paramref name="picture"/> was
    /// made from the one that is drawn, as a raw mosaic's colours are.</param>
    public static async ValueTask<PaletteLook> OfAsync(Image picture, ImageMeta meta, CancellationToken cancellationToken = default, float? darkest = null)
    {
        var zero = picture.AsPedestal(darkest ?? picture.MinValue);
        var (leak, why) = await LineLeak.OfAsync(meta, picture.ChannelCount, cancellationToken);
        if (leak is not { } curves)
        {
            return new PaletteLook(default, StretchSolver.CollectPerChannelStats(picture, PictureBlocks.Colours), new PictureBlocks(picture), $"lines left as they are: {why}", zero, why);
        }

        var taken = curves.NoMoreThanIn(picture);
        var lines = picture.LinesApartBy(taken);
        var (stats, blocks) = (new ChannelStretchStats[PictureBlocks.Colours], new PictureBlocks());
        // One colour after the other in the one plane, never a second picture beside the one that is drawn.
        var plane = Array2DPool<float>.Rent(picture.Height, picture.Width);
        try
        {
            // The stretch takes a picture's darkest value off every colour first, or nothing where the picture says so (Image.WithZeroPedestal): the same with the lines apart.
            var least = picture.MinValue == 0f ? 0f : picture.LeastWithLinesApart(lines, plane);
            for (var c = 0; c < stats.Length; c++)
            {
                var apart = picture.LineApart(lines, c, plane, least);
                stats[c] = StretchSolver.CollectPerChannelStats(apart, 1)[0];
                blocks.Read(c, apart, 0);
            }
        }
        finally
        {
            Array2DPool<float>.Return(plane);
        }

        return new PaletteLook(lines, stats, blocks, taken.Words, zero);
    }

    /// <summary>
    /// <paramref name="stretch"/>, every colour by itself, solved from <see cref="Stats"/> and with the palette it was asked for, with this look: the lines taken
    /// apart before it, and the oxygen's curve between it and the palette.
    /// </summary>
    public StretchUniforms On(StretchUniforms stretch)
    {
        // A viewer asks in every frame, and the stretch is mostly the last one's. The look is the same for every palette, and while they are chosen from it is asked for two.
        if (_last is { } last && last.Stretch with { Palette = stretch.Palette } == stretch)
        {
            return last.Look with { Palette = stretch.Palette };
        }

        var look = Worked(stretch);
        _last = new Drawn(stretch, look);
        return look;
    }

    private StretchUniforms Worked(StretchUniforms stretch)
    {
        var drawn = _blocks.Stretched(stretch);
        var curve = Image.MidtonesToMatch(drawn, Image.Hydrogen, Image.OneOxygen, strength: 1) is { } lift
            ? new OxygenCurve(((float)drawn.Sky(1), (float)drawn.Sky(2)), ((float)(Image.GentleStart * drawn.Noise(1)), (float)(Image.GentleStart * drawn.Noise(2))), (float)lift.Midtones)
            : default;
        return stretch with { Lines = Lines, Oxygen = curve, SkyShift = _skyShift };
    }

    private sealed record Drawn(StretchUniforms Stretch, StretchUniforms Look);
}
