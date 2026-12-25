using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry.Lunar;
using TianWen.Lib.Devices.Weather;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The planner's chart at night. Its curves went on in the day's blue, purple and teal there: a target has no role for the palette to look up, so they were left as
/// they were, for want of six colours without blue that can be told apart. There are six, and these hold what they were searched for.
/// </summary>
[Collection(ThemeCollection.Name)]
public class AltitudeChartNightTests
{
    private const int Width = 1500, Height = 700;

    private static void InTheTheme(UiThemeState state, Action check)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: true);
            check();
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    private static double ClosestTwo(IReadOnlyList<RGBAColor32> colors)
        => colors.SelectMany((a, i) => colors.Skip(i + 1).Select(b => ColorDistance.Between(a, b))).Min();

    [Fact]
    public void TheCurvesAreToldApartBetterThanByDay()
    {
        var (day, night) = (AltitudeChartRenderer.DayTargetColors, AltitudeChartRenderer.NightTargetColors);
        night.Length.ShouldBe(day.Length);
        ClosestTwo(night).ShouldBeGreaterThan(20);
        ClosestTwo(night).ShouldBeGreaterThan(ClosestTwo(day));
        ClosestTwo(night[..3]).ShouldBeGreaterThan(34, "most nights have three targets or fewer");

        // An eye that is used to the dark loses hue first, and how light a line is last.
        var light = night.Select(static c => ColorDistance.LabOf(c).L).Order().ToArray();
        light.Zip(light.Skip(1), static (a, b) => b - a).Min().ShouldBeGreaterThan(3);
    }

    [Fact]
    public void EveryCurveIsSeenOnEveryTwilightAndItsNameIsRead()
        => InTheTheme(UiThemeState.Night, static () =>
        {
            foreach (var color in AltitudeChartRenderer.NightTargetColors)
            {
                color.Blue.ShouldBe((byte)0);
                // The grounds of the chart, from the plot's own to civil twilight.
                foreach (var ground in new[] { 0.09f, 0.13f, 0.19f, 0.26f })
                {
                    ((double)RGBAColor32.ContrastRatio(color, GuiTheme.SkyBand(ground))).ShouldBeGreaterThanOrEqualTo(GuiTheme.MarkContrast, $"{color} on {ground}");
                }

                ((double)RGBAColor32.ContrastRatio(color, GuiTheme.SkyBand(0.09f))).ShouldBeGreaterThanOrEqualTo(GuiTheme.WordContrast, $"a name in {color}");
            }
        });

    /// <summary>Every target there is room for with one of them selected, every kind of weather, the Moon, and the hour under the pointer.</summary>
    private static byte[] Draw()
    {
        var state = PlannerNight.Build(targets: 9);
        (int Code, double Cloud)[] weather = [(95, 100), (73, 100), (61, 100), (45, 100), (3, 90), (2, 60), (2, 30), (0, 5)];
        state.WeatherForecast = [.. (state.WeatherForecast ?? []).Select((hour, i) => hour with { WeatherCode = weather[i % 8].Code, CloudCover = weather[i % 8].Cloud })];
        state.MoonPhaseEmoji = "\U0001F315";
        state.MoonAltitudeProfile = [.. Enumerable.Range(0, 50).Select(static i => (PlannerNight.CivilDusk.AddMinutes(10 * i), 55.0 - Math.Abs(i - 25)))];

        using var renderer = new RgbaImageRenderer(Width, Height);
        // The host hands over the palette, which is what tints the glyphs of the weather and the Moon.
        renderer.UsePalette(GuiTheme.Palette);
        var (x, y, width, _) = AltitudeChartRenderer.GetWeatherBandLayout(state, 0, 0, Width, Height).ShouldNotBeNull("the forecast has a band");
        AltitudeChartRenderer.Render(renderer, state, AppFace.Text, 0, 0, Width, Height, state.SelectedTargetIndex, PlannerNight.Now, (x + (width / 2), y + 2f), AppFace.Emoji);
        return [.. renderer.Surface.Pixels];
    }

    [Fact]
    public void NothingOfTheChartHasBlue()
    {
        static Dictionary<string, int> BlueOf(byte[] rgba)
        {
            var blue = new Dictionary<string, int>();
            for (var at = 0; at < rgba.Length; at += 4)
            {
                if (rgba[at + 2] > 0)
                {
                    var color = $"#{rgba[at]:x2}{rgba[at + 1]:x2}{rgba[at + 2]:x2}";
                    blue[color] = blue.GetValueOrDefault(color) + 1;
                }
            }

            return blue;
        }

        BlueOf(Draw()).Values.Sum().ShouldBeGreaterThan(Width * Height / 2, "by day the sky of the chart itself has blue");
        InTheTheme(UiThemeState.Night, static () => BlueOf(Draw()).OrderByDescending(static b => b.Value).Take(8).ShouldBeEmpty());
    }

    /// <summary>
    /// The Moon's phase at the top of its curve says how much of it is lit, at night too. The tint makes a glyph as bright as its own brightest pixels, so the emoji of a
    /// new Moon was a full one; the phase is drawn there, and a new Moon is a ring that is still seen.
    /// </summary>
    [Fact]
    public void AtNightTheMoonIsAsBrightAsItsPhase()
        => InTheTheme(UiThemeState.Night, static () =>
        {
            (double Light, double LitTo, int Seen) MoonOf(double illumination, bool waxing, double latitude = 48)
            {
                var (ground, chart) = (Paint(null, illumination, waxing, latitude), Paint(MeeusMoon.GetPhaseEmoji(illumination, waxing, latitude < 0), illumination, waxing, latitude));
                double light = 0, across = 0, all = 0, acrossAll = 0;
                var seen = 0;
                for (var at = 0; at < chart.Length; at += 4)
                {
                    if (chart.AsSpan(at, 4).SequenceEqual(ground.AsSpan(at, 4)))
                    {
                        continue;
                    }

                    var color = new RGBAColor32(chart[at], chart[at + 1], chart[at + 2], 0xff);
                    var luminance = (double)RGBAColor32.ContrastRatio(color, new RGBAColor32(0, 0, 0, 0xff)) - 1;
                    var x = at / 4 % Width;
                    (light, across) = (light + luminance, across + (luminance * x));
                    (all, acrossAll) = (all + 1, acrossAll + x);
                    if ((double)RGBAColor32.ContrastRatio(color, GuiTheme.SkyBand(0.09f)) >= GuiTheme.MarkContrast)
                    {
                        seen++;
                    }
                }

                return (light, (across / light) - (acrossAll / all), seen);
            }

            var (full, half, young) = (MoonOf(1, false), MoonOf(0.5, true), MoonOf(0, true));
            full.Seen.ShouldBeGreaterThan(150, "a full Moon is a disc");
            half.Light.ShouldBeInRange(0.5 * full.Light, 0.75 * full.Light);
            young.Light.ShouldBeLessThan(0.45 * full.Light, "a new Moon is not lit");
            young.Seen.ShouldBeGreaterThan(20, "and is seen by its edge");

            // Waxing, it is lit on the right as the north sees it and on the left as the south does.
            half.LitTo.ShouldBeGreaterThan(1);
            MoonOf(0.5, false).LitTo.ShouldBeLessThan(-1);
            MoonOf(0.5, true, latitude: -38).LitTo.ShouldBeLessThan(-1);

            static byte[] Paint(string? phase, double illumination, bool waxing, double latitude)
            {
                var state = PlannerNight.Build(targets: 1);
                (state.MoonPhaseEmoji, state.MoonIllumination, state.MoonWaxing, state.SiteLatitude) = (phase, illumination, waxing, latitude);
                state.MoonAltitudeProfile = [.. Enumerable.Range(0, 50).Select(static i => (PlannerNight.CivilDusk.AddMinutes(10 * i), 75.0 - Math.Abs(i - 25)))];
                using var renderer = new RgbaImageRenderer(Width, Height);
                renderer.UsePalette(GuiTheme.Palette);
                AltitudeChartRenderer.Render(renderer, state, AppFace.Text, 0, 0, Width, Height, emojiFontPath: AppFace.Emoji);
                return [.. renderer.Surface.Pixels];
            }
        });

    /// <summary>
    /// By day the selected curve is wider and a step brighter. At night a step brighter is the next target's colour (the olive one's was 5 from the dim yellow), so it is
    /// twice as wide as the others in the colour it has, and its name with it.
    /// </summary>
    [Fact]
    public void AtNightTheSelectedCurveIsToldByItsWidth()
    {
        static (RGBAColor32 Color, int Thickness)[] Curves()
        {
            var state = PlannerNight.Build(targets: 6);
            using var renderer = new CurveRecorder(Width, Height);
            AltitudeChartRenderer.Render(renderer, state, AppFace.Text, 0, 0, Width, Height, state.SelectedTargetIndex);
            return [.. renderer.Curves];
        }

        const int Selected = 2;
        var day = Curves();
        day.Select(static c => c.Thickness).ShouldBe([2, 2, 3, 2, 2, 2]);
        day[Selected].Color.ShouldNotBe(AltitudeChartRenderer.DayTargetColors[Selected]);

        InTheTheme(UiThemeState.Night, static () =>
        {
            var night = Curves();
            night.Select(static c => c.Thickness).ShouldBe([2, 2, 4, 2, 2, 2]);
            night.Select(static c => c.Color).ShouldBe(AltitudeChartRenderer.NightTargetColors);
        });
    }

    private sealed class CurveRecorder(uint width, uint height) : RgbaImageRenderer(width, height)
    {
        public List<(RGBAColor32 Color, int Thickness)> Curves { get; } = [];

        public override void DrawPolyline(ReadOnlySpan<(float X, float Y)> points, RGBAColor32 color, int thickness = 1) => Curves.Add((color, thickness));
    }
}
