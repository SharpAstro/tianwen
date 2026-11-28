using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>How the workbench words an exposure and a temperature (#2572): once, for every screen that shows them.</summary>
public sealed class CaptureWordsTests
{
    [Theory]
    [InlineData(60.0, "60 s")]
    [InlineData(2.5, "2.5 s")]
    [InlineData(0.25, "0.25 s")]
    [InlineData(0.00025, "1/4000 s")]
    [InlineData(0.008, "1/125 s")]
    [InlineData(0.0, "")]
    [InlineData(-1.0, "")]
    public void AnExposureReadsAsSecondsOrAsAFractionWhenShort(double seconds, string words)
        => CaptureWords.Seconds(seconds).ShouldBe(words);

    [Theory]
    [InlineData(-5.0, "−5 °C")]
    [InlineData(-2.0, "−2 °C")]
    [InlineData(-10.5, "−10.5 °C")]
    [InlineData(12.0, "12 °C")]
    [InlineData(0.0, "0 °C")]
    [InlineData(-0.01, "0 °C")]
    [InlineData(double.NaN, "")]
    public void ATemperatureCarriesATrueMinusNotAHyphen(double celsius, string words)
    {
        CaptureWords.Temperature(celsius).ShouldBe(words);
        words.ShouldNotContain("-");
    }
}
