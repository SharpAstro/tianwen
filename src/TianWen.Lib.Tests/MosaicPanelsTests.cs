using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Made-up mosaics whose panels and places are known: which lights show the same panel, which panel is the middle one, and how the others hang on it.
/// </summary>
public class MosaicPanelsTests
{
    private const int Side = 3000;
    private const int StarsPerLight = 1200;

    private static readonly (float X, float Y)[] Ring = [(0f, 0f), (0.75f, 0f), (0.375f, 0.72f), (-0.375f, 0.72f), (-0.75f, 0f), (-0.375f, -0.72f), (0.375f, -0.72f)];
    private static readonly (float X, float Y)[] Strip = [(0f, 0f), (0.8f, 0f), (1.6f, 0f), (2.4f, 0f), (3.2f, 0f)];
    private static readonly (float X, float Y)[] Grid = [.. Enumerable.Range(0, 20).Select(static i => (0.8f * (i % 5), 0.8f * (i / 5)))];

    /// <summary>A panel in the middle that all the others touch, which is how the owner's Vela mosaic lies: it is found wherever it stands in the night, and each of the others is placed on it.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    public async Task WhatTouchesTheMiddlePanelIsPlacedOnIt(int seed, bool panelAfterPanel)
    {
        var night = new Night(seed, Ring);
        night.Take(8, panelAfterPanel);

        var layout = await night.FindAsync();

        night.ShouldHaveFoundItsPanels(layout);
        night.PanelOf(layout, layout.Centre).ShouldBe(0);
        layout.Panels.ShouldAllBe(panel => panel.Through == layout.Centre);
        night.ShouldLieWhereTheyLie(layout);
    }

    /// <summary>In a strip the middle is the panel with as many on either side, and the ends lie on their neighbours.</summary>
    [Fact]
    public async Task TheEndsOfAStripLieOnTheirNeighbours()
    {
        var night = new Night(seed: 4, Strip);
        night.Take(6, panelAfterPanel: true);

        var layout = await night.FindAsync();

        night.ShouldHaveFoundItsPanels(layout);
        night.PanelOf(layout, layout.Centre).ShouldBe(2);
        foreach (var panel in layout.Panels)
        {
            var (at, through) = (night.TruthOf(panel), night.PanelOf(layout, panel.Through));
            through.ShouldBe(at switch { 0 => 1, 4 => 3, _ => 2 });
        }
        night.ShouldLieWhereTheyLie(layout);
    }

    /// <summary>Two hundred lights in twenty panels: little more than one match a light and one for every two panels, where each light against each would take 19,900.</summary>
    [Fact]
    public async Task ManyPanelsTakeFewMatches()
    {
        var night = new Night(seed: 5, Grid);
        night.Take(10, panelAfterPanel: true);

        var layout = await night.FindAsync();

        night.ShouldHaveFoundItsPanels(layout);
        night.ShouldLieWhereTheyLie(layout);
        layout.Matches.ShouldBeLessThanOrEqualTo(180 + 190, "a light for each that did not start a panel, and each panel against those before it");
    }

    /// <summary>Taking turns, a light mostly touches the panel of the one before it, and which panel it shows follows from there: two matches a light.</summary>
    [Fact]
    public async Task PanelsThatTakeTurnsTakeFewMatchesToo()
    {
        var night = new Night(seed: 6, Grid);
        night.Take(10, panelAfterPanel: false);

        var layout = await night.FindAsync();

        night.ShouldHaveFoundItsPanels(layout);
        layout.Matches.ShouldBeLessThanOrEqualTo((2 * 180) + 190 + 40);
    }

    /// <summary>A panel that touches no other has no place by its stars. Its plate solution must say where it lies.</summary>
    [Fact]
    public async Task APanelThatStandsAloneHasNoPlace()
    {
        var night = new Night(seed: 7, [(0f, 0f), (0.8f, 0f), (1.6f, 0f), (5f, 0f)]);
        night.Take(5, panelAfterPanel: true);

        var layout = await night.FindAsync();

        night.ShouldHaveFoundItsPanels(layout);
        night.PanelOf(layout, layout.Centre).ShouldBe(1);
        foreach (var panel in layout.Panels)
        {
            var isAlone = night.TruthOf(panel) == 3;
            (panel.ToCentre is null).ShouldBe(isAlone);
            (panel.Through < 0).ShouldBe(isAlone);
        }
    }

    /// <summary>What the lights are called changes nothing: one name for the whole mosaic, a name for each panel, or a wrong one.</summary>
    [Fact]
    public async Task NamesDecideNothing()
    {
        var night = new Night(seed: 8, Ring);
        night.Take(5, panelAfterPanel: false);
        var bare = await night.FindAsync();

        foreach (var name in new Func<int, string>[] { static _ => "Vela SNR", i => $"Panel {night.Truth[i]}", static i => $"HD {i % 3}" })
        {
            var named = await night.FindAsync(name);

            named.Panels.Length.ShouldBe(bare.Panels.Length);
            for (var p = 0; p < bare.Panels.Length; p++)
            {
                named.Panels[p].Lights.Select(static light => light.Index).ShouldBe(bare.Panels[p].Lights.Select(static light => light.Index));
            }
            named.Centre.ShouldBe(bare.Centre);
        }
    }

    /// <summary>
    /// A night often begins badly, so a panel is put onto its best light: every light lies where it lay, each panel's others and its neighbours are placed by that light, and it comes first.
    /// </summary>
    [Fact]
    public async Task APanelCanLieOnItsBestLight()
    {
        var night = new Night(seed: 10, Ring);
        night.Take(5, panelAfterPanel: true);
        var found = await night.FindAsync();

        // The third light of each panel is the best.
        var layout = found.OnTheirBest(static light => light % 5 == 2 ? 2f : 1f, Side, Side);

        night.ShouldHaveFoundItsPanels(layout);
        layout.Centre.ShouldBe(found.Centre);
        layout.Panels.ShouldAllBe(static panel => panel.First % 5 == 2 && panel.Lights.Length == 5 && panel.Lights[0].ToPanel == Matrix3x2.Identity);
        night.ShouldLieWhereTheyLie(layout);
        foreach (var panel in layout.Panels)
        {
            foreach (var (other, place) in panel.Touching)
            {
                night.ShouldLieOn(panel.First, layout.Panels[other].First, place);
            }
        }
    }

    /// <summary>The panels that hang together are one group, the middle one's comes first and begins with it, and what stands alone is a group of its own.</summary>
    [Fact]
    public async Task PanelsThatHangTogetherAreOneGroup()
    {
        var night = new Night(seed: 11, [(0f, 0f), (0.8f, 0f), (1.6f, 0f), (6f, 0f), (6.8f, 0f), (12f, 0f)]);
        night.Take(3, panelAfterPanel: true);

        var layout = await night.FindAsync();

        var groups = layout.Groups();
        groups.Select(group => group.Select(panel => night.PanelOf(layout, panel)).Order().ToArray()).OrderBy(static group => group[0]).ShouldBe([[0, 1, 2], [3, 4], [5]]);
        groups[0][0].ShouldBe(layout.Centre);
        groups[0].Length.ShouldBe(3);
    }

    [Fact]
    public async Task ALightOfTooFewStarsIsNotPlaced()
    {
        var night = new Night(seed: 9, Strip);
        night.Take(3, panelAfterPanel: true);
        night.Lights.Insert(4, new MosaicPanels.Light(new StarList(new ConcurrentBag<ImagedStar>(night.Lights[4].Stars.Take(FrameRegistration.MinStarsForMatch - 1)))));

        var layout = await night.FindAsync();

        layout.TooFewStars.ShouldBe([4]);
        layout.Panels.Sum(static panel => panel.Lights.Length).ShouldBe(15);
    }

    /// <summary>A light that shows its stars twice is like no other one, and would be a panel of its own.</summary>
    [Fact]
    public async Task ALightThatShowsItsStarsTwiceIsNoPanel()
    {
        var night = new Night(seed: 9, Strip);
        night.Take(3, panelAfterPanel: true);
        foreach (var at in (int[])[0, 8])
        {
            night.Lights.Insert(at, new MosaicPanels.Light(FrameThatShowsItsStarsTwiceTests.Twice(night.Lights[at].Stars, new Vector2(2.4f, -2.6f))));
        }

        var layout = await night.FindAsync();

        layout.StarsTwice.ShouldBe([0, 8]);
        layout.Panels.Length.ShouldBe(Strip.Length);
        layout.Panels.Sum(static panel => panel.Lights.Length).ShouldBe(15);
    }

    /// <summary>With a faint second image it lies on the others of its panel, those that come after it too.</summary>
    [Fact]
    public async Task ALightWithAFaintSecondImageIsPlacedThoughItComesFirst()
    {
        var night = new Night(seed: 9, Strip);
        night.Take(3, panelAfterPanel: true);
        night.Lights[0] = new MosaicPanels.Light(FrameThatShowsItsStarsTwiceTests.Twice(night.Lights[0].Stars, new Vector2(4.6f, -2.9f), share: 0.95f));

        var layout = await night.FindAsync();

        layout.StarsTwice.ShouldBeEmpty();
        night.ShouldHaveFoundItsPanels(layout);
    }

    [Fact]
    public async Task WithoutLightsThereIsNothing()
    {
        var layout = await MosaicPanels.FindAsync([], Side, Side, TestContext.Current.CancellationToken);

        (layout.Panels.Length, layout.Centre, layout.Matches).ShouldBe((0, -1, 0));
    }

    /// <summary>A sky, the panels of a mosaic of it, and the lights that were taken.</summary>
    /// <param name="seed">Of the sky and of what is by chance.</param>
    /// <param name="panels">Where each panel's middle lies, in sides of a light.</param>
    private sealed class Night(int seed, (float X, float Y)[] panels)
    {
        private readonly Random _random = new Random(seed);
        private readonly List<Matrix3x2> _toSky = [];
        private readonly (Vector2 At, float Flux)[] _sky = MakeSky(new Random(1000 + seed), panels);

        public List<MosaicPanels.Light> Lights { get; } = [];

        /// <summary>The panel each light shows.</summary>
        public List<int> Truth { get; } = [];

        /// <summary>Some lights of every panel, dithered, a third of them on the other side of the meridian.</summary>
        public void Take(int each, bool panelAfterPanel)
        {
            for (var i = 0; i < each * panels.Length; i++)
            {
                var panel = panelAfterPanel ? i / each : i % panels.Length;
                var turn = (_random.Next(3) == 0 ? MathF.PI : 0f) + (0.01f * Around(1f));
                var toSky = Matrix3x2.CreateTranslation(-Side / 2f, -Side / 2f) * Matrix3x2.CreateRotation(turn)
                    * Matrix3x2.CreateTranslation((panels[panel].X * Side) + Around(40f), (panels[panel].Y * Side) + Around(40f));
                Matrix3x2.Invert(toSky, out var toLight).ShouldBeTrue();
                var seen = new ConcurrentBag<ImagedStar>();
                foreach (var (at, flux) in _sky)
                {
                    var pixel = Vector2.Transform(at, toLight) + new Vector2(Around(0.2f), Around(0.2f));
                    // One in five of the faint stars is missed.
                    if (pixel.X >= 0f && pixel.Y >= 0f && pixel.X < Side && pixel.Y < Side && (flux > 600f || _random.Next(5) > 0))
                    {
                        seen.Add(new ImagedStar(2f, 2f, 20f, flux * (1f + Around(0.1f)), pixel.X, pixel.Y, 0.1f));
                    }
                }
                _toSky.Add(toSky);
                Truth.Add(panel);
                Lights.Add(new MosaicPanels.Light(new StarList(seen)));
            }
        }

        public Task<MosaicPanels.Layout> FindAsync(Func<int, string>? name = null)
            => MosaicPanels.FindAsync([.. Lights.Select((light, i) => light with { Name = name?.Invoke(i) })], Side, Side, TestContext.Current.CancellationToken);

        public int TruthOf(MosaicPanels.Panel panel) => Truth[panel.First];

        public int PanelOf(MosaicPanels.Layout layout, int panel) => TruthOf(layout.Panels[panel]);

        /// <summary>One panel for each there is, with its lights and no other's.</summary>
        public void ShouldHaveFoundItsPanels(MosaicPanels.Layout layout)
        {
            layout.TooFewStars.ShouldBeEmpty();
            layout.Panels.Length.ShouldBe(panels.Length);
            foreach (var panel in layout.Panels)
            {
                panel.Lights.Select(light => Truth[light.Index]).Distinct().Count().ShouldBe(1);
            }
            layout.Panels.Sum(static panel => panel.Lights.Length).ShouldBe(Lights.Count);
        }

        /// <summary>Every light's corners, by way of its panel, on the middle panel's first light.</summary>
        public void ShouldLieWhereTheyLie(MosaicPanels.Layout layout)
        {
            var middle = layout.Panels[layout.Centre].First;
            Matrix3x2.Invert(_toSky[middle], out var fromSky).ShouldBeTrue();
            foreach (var panel in layout.Panels)
            {
                var toCentre = panel.ToCentre.ShouldNotBeNull();
                foreach (var (index, toPanel, _) in panel.Lights)
                {
                    var (found, truth) = (toPanel * toCentre, _toSky[index] * fromSky);
                    foreach (var corner in (ReadOnlySpan<Vector2>)[Vector2.Zero, new(Side, 0f), new(0f, Side), new(Side, Side)])
                    {
                        Vector2.Distance(Vector2.Transform(corner, found), Vector2.Transform(corner, truth)).ShouldBeLessThan(1f, $"light {index} of panel {Truth[index]}");
                    }
                }
            }
        }

        /// <summary>One light's corners on another.</summary>
        public void ShouldLieOn(int light, int other, Matrix3x2 place)
        {
            Matrix3x2.Invert(_toSky[other], out var fromSky).ShouldBeTrue();
            var truth = _toSky[light] * fromSky;
            foreach (var corner in (ReadOnlySpan<Vector2>)[Vector2.Zero, new(Side, 0f), new(0f, Side), new(Side, Side)])
            {
                Vector2.Distance(Vector2.Transform(corner, place), Vector2.Transform(corner, truth)).ShouldBeLessThan(1f, $"light {light} on {other}");
            }
        }

        private float Around(float by) => ((2f * _random.NextSingle()) - 1f) * by;

        private static (Vector2 At, float Flux)[] MakeSky(Random random, (float X, float Y)[] panels)
        {
            var (left, right) = ((panels.Min(static p => p.X) - 0.6f) * Side, (panels.Max(static p => p.X) + 0.6f) * Side);
            var (top, bottom) = ((panels.Min(static p => p.Y) - 0.6f) * Side, (panels.Max(static p => p.Y) + 0.6f) * Side);
            var sky = new (Vector2, float)[(int)(StarsPerLight * ((right - left) / Side) * ((bottom - top) / Side))];
            for (var i = 0; i < sky.Length; i++)
            {
                sky[i] = (new Vector2(left + ((right - left) * random.NextSingle()), top + ((bottom - top) * random.NextSingle())), 200f / MathF.Pow(1f - random.NextSingle(), 1f / 1.1f));
            }
            return sky;
        }
    }
}
