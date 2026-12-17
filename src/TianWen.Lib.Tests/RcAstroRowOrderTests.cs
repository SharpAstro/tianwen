using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.AI.Imaging.RcAstro;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// An RC-Astro result is the same way up as its photo (#2820). The CLI turns a plate over when its <c>ROWORDER</c> card says
/// <c>BOTTOM-UP</c> or is missing, so a photo marked so came back upside down and nothing noticed: the plate is handed over as
/// <c>TOP-DOWN</c> always, the result carries the photo's own order, and an answer that is upside down all the same is refused.
/// </summary>
[Collection("Imaging")]
public class RcAstroRowOrderTests(ITestOutputHelper output)
{
    private const int Width = 96;
    private const int Height = 80;

    /// <summary>What a stand-in CLI does to the rows it was handed.</summary>
    private enum Rows
    {
        /// <summary>As the CLI does: turned over unless the card says TOP-DOWN, and answered as TOP-DOWN.</summary>
        AsTheCliDoes,

        /// <summary>Always turned over: what a later CLI with another rule could do.</summary>
        AlwaysTurned,
    }

    private sealed class FakeCli(Rows rows, Func<float, float>? change = null) : IRcAstroCli
    {
        public string? ExecutablePath => "/fake/rc-astro";
        public bool IsAvailable => true;
        public bool IsLicensed(string productKey) => true;

        public string? HandedCard { get; private set; }
        public byte[] HandedBytes { get; private set; } = [];

        public Task<RcAstroRunResult> RunAsync(
            string productKey, string inputPath, string outputPath,
            IReadOnlyList<string> extraArgs, IProgress<RcAstroProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            HandedBytes = File.ReadAllBytes(inputPath);
            HandedCard = RowOrderCard(HandedBytes);
            Image.TryReadFitsFile(inputPath, out var handed).ShouldBeTrue();

            var turn = rows is Rows.AlwaysTurned || HandedCard != "TOP-DOWN";
            Redrawn(handed, (c, y, x) => handed.GetChannelSpan(c)[((turn ? handed.Height - 1 - y : y) * handed.Width) + x], change)
                .WithRowOrder(RowOrder.TopDown)
                .WriteToFitsFile(outputPath);
            return Task.FromResult(new RcAstroRunResult("cpu", "Fake", new RcAstroProgress(100, 1, 0)));
        }
    }

    [Theory]
    [InlineData(RowOrder.TopDown, 0f, 1f)]
    [InlineData(RowOrder.BottomUp, 0f, 1f)]
    [InlineData(RowOrder.TopDown, -0.05f, 1.2f)]
    [InlineData(RowOrder.BottomUp, -0.05f, 1.2f)]
    public async Task APhotoIsHandedOverTopDownAndItsResultIsItsOwnWayUpAndSaysSo(RowOrder order, float low, float high)
    {
        var cli = new FakeCli(Rows.AsTheCliDoes);
        var photo = Grain(low, high).WithRowOrder(order);

        var result = await new RcAstroDeblurrer(cli).EnhanceAsync(photo, TestContext.Current.CancellationToken);

        cli.HandedCard.ShouldBe("TOP-DOWN");
        result.ImageMeta.RowOrder.ShouldBe(order);
        photo.ImageMeta.RowOrder.ShouldBe(order, "the caller's photo keeps its own label");
        for (var c = 0; c < photo.ChannelCount; c++)
        {
            var expected = photo.GetChannelSpan(c);
            var actual = result.GetChannelSpan(c);
            for (var i = 0; i < expected.Length; i++)
            {
                actual[i].ShouldBe(expected[i], 1e-6f);
            }
        }
    }

    /// <summary>A photo that says TOP-DOWN already is written as it always was, to the byte.</summary>
    [Fact]
    public async Task ATopDownPhotoIsHandedOverByteForByte()
    {
        using var folders = new TempFolders();
        var cli = new FakeCli(Rows.AsTheCliDoes);
        var photo = Grain(0f, 1f);
        var asItIs = Path.Combine(folders.Create("rcastro-row-order").FullName, "as-it-is.fits");
        photo.WriteToFitsFile(asItIs);

        await new RcAstroDeblurrer(cli).EnhanceAsync(photo, TestContext.Current.CancellationToken);

        cli.HandedBytes.ShouldBe(await File.ReadAllBytesAsync(asItIs, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(RowOrder.TopDown, 0f, 1f)]
    [InlineData(RowOrder.BottomUp, 0f, 1f)]
    [InlineData(RowOrder.TopDown, -0.05f, 1.2f)]
    public async Task AnAnswerThatCameBackUpsideDownIsRefused(RowOrder order, float low, float high)
    {
        var photo = Grain(low, high).WithRowOrder(order);

        var refusal = await Should.ThrowAsync<RcAstroCliException>(() =>
            new RcAstroStarRemover(new FakeCli(Rows.AlwaysTurned)).EnhanceAsync(photo, TestContext.Current.CancellationToken));

        output.WriteLine(refusal.Message);
        refusal.Message.ShouldContain("upside down");
    }

    /// <summary>
    /// A right answer passes whatever the photo is like: one that is the same upside down, a flat one, one too small to judge, one
    /// with blank margins, and one whose stars the product took off.
    /// </summary>
    [Theory]
    [InlineData("grain")]
    [InlineData("the same upside down")]
    [InlineData("flat")]
    [InlineData("small")]
    [InlineData("NaN margin")]
    [InlineData("zero margin")]
    [InlineData("stars taken off")]
    public async Task ARightAnswerIsNeverRefused(string kind)
    {
        var photo = Photo(kind);
        var cli = new FakeCli(Rows.AsTheCliDoes, kind == "stars taken off" ? static v => Math.Min(v, 0.35f) : null);

        var result = await new RcAstroStarRemover(cli).EnhanceAsync(photo, TestContext.Current.CancellationToken);

        result.Shape.ShouldBe(photo.Shape);
    }

    /// <summary>Where the two orders cannot be told apart nothing is refused, even when the rows were turned over.</summary>
    [Theory]
    [InlineData("the same upside down")]
    [InlineData("flat")]
    [InlineData("small")]
    public async Task AnAnswerThatCannotBeToldApartIsNotRefused(string kind)
    {
        var photo = Photo(kind);

        var result = await new RcAstroStarRemover(new FakeCli(Rows.AlwaysTurned)).EnhanceAsync(photo, TestContext.Current.CancellationToken);

        result.Shape.ShouldBe(photo.Shape);
    }

    [Fact]
    public void TheGrainSaysWhichWayUpAnAnswerIs()
    {
        var photo = Grain(0f, 1f);
        var turned = Redrawn(photo, (c, y, x) => photo.GetChannelSpan(c)[((Height - 1 - y) * Width) + x]);

        var right = RcAstroRowAgreement.Read(photo, photo);
        right.AsWritten.ShouldBe(1.0);
        right.Flipped.ShouldBe(0.5, 0.03);
        right.IsUpsideDown.ShouldBeFalse();

        var wrong = RcAstroRowAgreement.Read(photo, turned);
        wrong.AsWritten.ShouldBe(0.5, 0.03);
        wrong.Flipped.ShouldBe(1.0);
        wrong.IsUpsideDown.ShouldBeTrue();
    }

    [Fact]
    public void AnAnswerOfAnotherShapeIsNotJudged()
    {
        var photo = Grain(0f, 1f);

        RcAstroRowAgreement.Read(photo, RcAstroTestSupport.BuildNoisyRgb(Width, Height / 2, 0.3f, 0.05f, 3)).Pairs.ShouldBe(0);
    }

    /// <summary>The real CLI, all three products: a photo marked BOTTOM-UP gets the result the same pixels get marked TOP-DOWN.</summary>
    [Theory]
    [InlineData("sxt")]
    [InlineData("bxt")]
    [InlineData("nxt")]
    public async Task ABottomUpPhotoComesBackItsOwnWayUpFromTheRealCli(string product)
    {
        if (!RcAstroTestSupport.ProductAvailable(product, out var skip)) { Assert.Skip(skip); return; }

        var token = TestContext.Current.CancellationToken;
        var grain = RcAstroTestSupport.BuildNoisyRgb(256, 256, bg: 0.1f, noiseSigma: 0.01f, seed: 2820);
        var stars = RcAstroTestSupport.BuildRgbWithStars(256, 256, bg: 0f);
        var photo = Redrawn(grain, (c, y, x) => Math.Min(1f, grain.GetChannelSpan(c)[(y * 256) + x] + (y < 160 ? stars.GetChannelSpan(c)[(y * 256) + x] : 0f)));
        var cli = new RcAstroCli();
        RcAstroEnhancerBase enhancer = product switch
        {
            "sxt" => new RcAstroStarRemover(cli),
            "bxt" => new RcAstroDeblurrer(cli),
            _ => new RcAstroDenoiser(cli),
        };

        var topDown = await enhancer.EnhanceAsync(photo, token);
        var bottomUp = await enhancer.EnhanceAsync(photo.WithRowOrder(RowOrder.BottomUp), token);

        topDown.ImageMeta.RowOrder.ShouldBe(RowOrder.TopDown);
        bottomUp.ImageMeta.RowOrder.ShouldBe(RowOrder.BottomUp);
        var agreement = RcAstroRowAgreement.Read(photo, bottomUp);
        output.WriteLine($"{product}: {agreement}; RMS between the two {RcAstroTestSupport.RmsDifference(topDown, bottomUp):E2}");
        agreement.IsUpsideDown.ShouldBeFalse();
        (agreement.AsWritten - agreement.Flipped).ShouldBeGreaterThan(RcAstroRowAgreement.FlipMargin);
        RcAstroTestSupport.RmsDifference(topDown, bottomUp).ShouldBeLessThan(1e-5);
    }

    private static Image Photo(string kind)
    {
        var grain = Grain(0f, 1f);
        float At(int c, int y, int x) => grain.GetChannelSpan(c)[(y * Width) + x];
        return kind switch
        {
            "grain" => grain,
            "the same upside down" => Redrawn(grain, (c, y, x) => At(c, Math.Min(y, Height - 1 - y), x)),
            "flat" => Redrawn(grain, static (_, _, _) => 0.2f),
            "small" => RcAstroTestSupport.BuildNoisyRgb(12, 10, 0.3f, 0.05f, 5),
            "NaN margin" => Redrawn(grain, (c, y, x) => y < 20 || x < 10 ? float.NaN : At(c, y, x)),
            "zero margin" => Redrawn(grain, (c, y, x) => y < 20 || x < 10 ? 0f : At(c, y, x)),
            "stars taken off" => Redrawn(grain, (c, y, x) => (y * 7) + x is var n && n % 23 < 3 && y < Height / 2 ? 0.9f : At(c, y, x) * 0.5f),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "no such photo"),
        };
    }

    /// <summary>A three-channel photo of grain reaching exactly from <paramref name="low"/> to <paramref name="high"/>.</summary>
    private static Image Grain(float low, float high)
    {
        var random = new Random(2820);
        var planes = new float[3][,];
        for (var c = 0; c < planes.Length; c++)
        {
            var plane = new float[Height, Width];
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    plane[y, x] = low + ((high - low) * random.NextSingle());
                }
            }
            plane[0, 0] = low;
            plane[0, 1] = high;
            planes[c] = plane;
        }
        return new Image(planes, BitDepth.Float32, high, low, 0f, new ImageMeta { SensorType = SensorType.Color });
    }

    private static Image Redrawn(Image source, Func<int, int, int, float> at, Func<float, float>? change = null)
    {
        var (channels, width, height) = source.Shape;
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var plane = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var v = at(c, y, x);
                    plane[y, x] = change is null ? v : change(v);
                }
            }
            planes[c] = plane;
        }
        return new Image(planes, BitDepth.Float32, source.MaxValue, source.MinValue, 0f, source.ImageMeta);
    }

    /// <summary>The <c>ROWORDER</c> card as the file holds it, or null: read from the bytes, since our reader takes a missing card for TOP-DOWN.</summary>
    private static string? RowOrderCard(byte[] file)
    {
        for (var i = 0; i + 80 <= file.Length; i += 80)
        {
            var card = Encoding.ASCII.GetString(file, i, 80);
            if (card.StartsWith("END     ", StringComparison.Ordinal))
            {
                return null;
            }
            if (card.StartsWith("ROWORDER", StringComparison.Ordinal))
            {
                return card[10..].Split('/')[0].Trim().Trim('\'').Trim();
            }
        }
        return null;
    }
}
