using System;
using System.Linq;
using System.Numerics;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A lens that draws one colour larger than another (#2916): what a run says of it from its frames' readings, and that a colour is put back by it to
/// the same place whether its plane is warped or its photosites are drizzled.
/// </summary>
public class ColourMagnificationTests
{
    private static readonly Vector2 Middle = new(1929f, 1092.5f);

    private static ChannelOffsetsResult Frame(double redLarger, double error, double blueLarger = 0)
        => new(CfaChannel.Green, new ChannelOffset(.3, .1, 200, .2, .2, redLarger, error), new ChannelOffset(0, 0, 200, 0, 0, 0, 0),
            new ChannelOffset(-.1, 0, 200, .2, .2, blueLarger, error), 300, new Vector2(1800f, 1000f), Middle);

    [Fact]
    public void ARunsShareIsItsFramesMiddleOne()
    {
        var larger = ColourMagnification.OfRun([Frame(.00121, 2e-5), Frame(.00123, 2e-5), Frame(.00122, 2e-5), Frame(.009, 2e-5), Frame(.00121, 2e-5)]);

        ((double)larger.X).ShouldBe(.00122, 1e-7);
        (larger.Y, larger.Z).ShouldBe((0f, 0f));
    }

    [Theory]
    [InlineData(.00002, 1e-7)] // sure, and .04 px in the corner
    [InlineData(.0004, 2e-4)] // .9 px, and as likely as not nothing
    public void AShareThatMovesNothingOrIsNotSureIsNone(double share, double error)
        => ColourMagnification.OfRun([Frame(share, error)]).ShouldBe(Vector3.Zero);

    [Fact]
    public void FramesThatDisagreeSayNothingThoughEachIsSure()
        => ColourMagnification.OfRun([Frame(.003, 1e-6), Frame(-.003, 1e-6), Frame(.001, 1e-6), Frame(-.002, 1e-6)]).ShouldBe(Vector3.Zero);

    [Fact]
    public void AFrameWithTooFewStarsHasTheRunsShareToo()
    {
        var shifts = ChannelShifts.From(ChannelOffsetsResult.Unmeasured(CfaChannel.Green, 3, Middle), new Vector3(.00122f, 0f, 0f));

        shifts.IsZero.ShouldBeFalse();
        shifts.At(0, Middle).ShouldBe(Vector2.Zero);
        shifts.At(0, Vector2.Zero).X.ShouldBe(-2.353f, .001f);
        ChannelShifts.From(ChannelOffsetsResult.Unmeasured(CfaChannel.Green, 3, Middle)).IsZero.ShouldBeTrue();
    }

    // A debayered stack takes out what the demosaic left, which is less than the mosaic's share: the run says both.
    [Fact]
    public void TheRunSaysTheMosaicsShareAndTheDemosaicedOne()
    {
        var logger = new RecordingLogger();

        ColourAlignmentReport.Log(logger, [Frame(.00122, 2e-5)], 0, new Vector3(.00122f, 0f, 0f), new Vector3(.0007f, 0f, 0f));

        logger.Messages.ShouldContain(m => m.Contains("on the raw mosaic") && m.Contains("+0.122 %") && m.Contains("drizzled"));
        logger.Messages.ShouldContain(m => m.Contains("demosaiced planes") && m.Contains("+0.070 %") && m.Contains("debayered"));
    }

    // The canvas place of a star is its place in green, and red's light, further out, has to come to it: by the warp's matrix and by the deposit alike.
    [Theory]
    [InlineData(0f, 0f, 0f)]
    [InlineData(.0122f, 40f, -15f)]
    [InlineData(3.1315f, 3900f, 2210f)] // the other side of the pier
    public void WarpAndDrizzlePutAColourOnGreenEverywhere(float turn, float atX, float atY)
    {
        var transform = Matrix3x2.CreateRotation(turn) * Matrix3x2.CreateTranslation(atX, atY);
        var shifts = new ChannelShifts(new Vector2(.32f, .09f), Vector2.Zero, new Vector2(-.05f, .02f), new Vector3(.00122f, 0f, -.0003f), Middle);
        var deltas = ChannelDeltas.For(shifts, transform);
        foreach (var star in (ReadOnlySpan<Vector2>)[new(0f, 0f), new(3858f, 2185f), new(3858f, 0f), new(12f, 2100f), Middle])
        {
            var onCanvas = Vector2.Transform(star, transform);
            for (var channel = 0; channel < 3; channel++)
            {
                var drawn = star + shifts.At(channel, star);
                Vector2.Distance(Vector2.Transform(drawn, shifts.Compose(channel, transform)), onCanvas).ShouldBeLessThan(.003f);
                Vector2.Distance(deltas.Place(channel, Vector2.Transform(drawn, transform)), onCanvas).ShouldBeLessThan(.003f);
                shifts.At(channel, star).Length().ShouldBeLessThanOrEqualTo(shifts.MaxLength + 1e-4f);
            }
        }
        Vector2.Distance(shifts.At(0, Vector2.Zero), Vector2.Zero).ShouldBeGreaterThan(2f, "or this says nothing");
    }

    [Fact]
    public void AColourThatIsNoLargerIsPlacedBitForBitByItsShiftAlone()
    {
        var transform = Matrix3x2.CreateRotation(.31f) * Matrix3x2.CreateTranslation(12.3f, -4.5f);
        var shifts = new ChannelShifts(new Vector2(.28f, .15f), Vector2.Zero, new Vector2(-.15f, -.08f));
        var deltas = ChannelDeltas.For(shifts, transform);
        foreach (var p in Enumerable.Range(0, 50).Select(i => new Vector2(i * 71.3f, i * 43.7f)))
        {
            for (var channel = 0; channel < 3; channel++)
            {
                deltas.Place(channel, p).ShouldBe(p + Vector2.TransformNormal(-shifts[channel], transform));
                default(ChannelDeltas).Place(channel, p).ShouldBe(p);
            }
        }
    }
}
