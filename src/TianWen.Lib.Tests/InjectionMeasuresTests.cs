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
}
