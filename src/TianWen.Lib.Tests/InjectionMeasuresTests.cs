using System;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>#2824: the reference a drawn star is read back against is that of its own drawn width, since under --star-width-spread
/// every star has a FWHM of its own.</summary>
public class InjectionMeasuresTests
{
    [Fact]
    public void TheInjectionReferenceIsKeptPerDrawnWidthAndNotPerChannelAlone()
    {
        var measures = new DatasetDegradationExporter.InjectionMeasures(3);
        var narrow = StarProfile.Round(StarProfileFamily.Field, 2.0, 3.0);
        var wide = StarProfile.Round(StarProfileFamily.Field, 3.0, 3.0);

        var first = measures.ReferenceFor(1, narrow).ShouldNotBeNull();
        var second = measures.ReferenceFor(1, wide).ShouldNotBeNull();

        (second.FwhmPx / first.FwhmPx).ShouldBe(3.0 / 2.0, tolerance: 0.05, "the wider star is read against its own, wider reference");
        measures.ReferenceFor(1, narrow).ShouldBe(first, "the same drawn width answers the same");
        measures.ReferenceFor(1, wide).ShouldBe(second);
    }

    [Fact]
    public void TheInjectionReferenceIsKeptPerWingGainToo()
    {
        var measures = new DatasetDegradationExporter.InjectionMeasures(3);
        var plain = StarProfile.Round(StarProfileFamily.Field, 2.5, 3.0);
        var winged = plain with { HaloLogGain = 0.7 };

        var first = measures.ReferenceFor(0, plain).ShouldNotBeNull();
        var second = measures.ReferenceFor(0, winged).ShouldNotBeNull();

        second.ShouldNotBe(first, "a star drawn with stronger wings is read back against its own reference");
        measures.ReferenceFor(0, winged).ShouldBe(second);
    }

    /// <summary>The over-the-bar refusal of --max-field-swelling names the session and the option.</summary>
    [Fact]
    public void ANightWhoseDrawnStarsAreOverTheBarIsRefusedNamingTheSessionAndTheOption()
    {
        var reading = new FaintStarWidth.Reading([3.0, 3.0, 3.0], [2.0, 2.0, 2.0], [100, 100, 100]);

        DatasetDegradationExporter.RefuseSwollenNight("night-1", reading, 1.6);
        var thrown = Should.Throw<InvalidOperationException>(() => DatasetDegradationExporter.RefuseSwollenNight("night-1", reading, 1.2));
        thrown.Message.ShouldContain("night-1");
        thrown.Message.ShouldContain("--max-field-swelling");
        thrown.Message.ShouldContain("1.50");
    }
}
