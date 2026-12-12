using DIR.Lib;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// The sky map's layer table and the adapter that renders it as DIR.Lib's
    /// <see cref="FloatingPalette"/>.
    ///
    /// <para><b>Scope, deliberately.</b> The palette's own behaviour -- the idle fade, the grip drag,
    /// the double-click collapse, the clamp reconciliation, an unavailable row being drawn and dimmed
    /// -- is pinned in DIR.Lib's <c>FloatingPaletteTests</c>, where it was hoisted after two apps had
    /// each built the same panel. What is left here is what is actually TianWen's: the table, and
    /// whether this map's rows reach the right layers.</para>
    ///
    /// <para>The table is where this can go wrong invisibly: ten entries, each naming a property twice
    /// (a getter and a setter lambda), which is exactly the shape a copy-paste survives. Two entries
    /// pointing at one flag would look right in every screenshot -- the palette would draw ten rows,
    /// nine of which behaved -- so <see cref="EachLayerTogglesItsOwnFlagAndNothingElse"/> snapshots
    /// every flag around each toggle and insists that precisely one moved.</para>
    /// </summary>
    public class SkyMapLayerPaletteTests
    {
        private static bool[] Snapshot(SkyMapState state)
            => [.. SkyMapLayers.All.Select(l => l.IsOn(state))];

        /// <summary>
        /// A state in which every layer is AVAILABLE: the three conditional ones each need something
        /// the map only sometimes has -- a decoded milky-way texture, a site, a mount reporting where
        /// it points -- and a layer that is unavailable is drawn dimmed and refuses its toggle, which
        /// would otherwise silently gut the tests below.
        /// </summary>
        private static SkyMapState FullyAvailable(bool milkyWay = true)
            => new SkyMapState
            {
                MilkyWayAvailable = milkyWay,
                SiteAvailable = true,
                // The parent of the "Only with photo" sub-setting: with it off, that row has
                // nothing to narrow and is deliberately unavailable.
                ShowObjectOverlay = true,
                MountOverlay = new SkyMapMountOverlay(5.0, -25.0, "Mount", IsSlewing: false, IsTracking: true),
            };

        [Fact]
        public void EachLayerTogglesItsOwnFlagAndNothingElse()
        {
            var state = FullyAvailable();

            for (var i = 0; i < SkyMapLayers.All.Length; i++)
            {
                // SETUP, taken before the snapshot so it is not counted as a move: the object
                // overlay is a PARENT layer, and the iteration before "Only with photo" is the one
                // that turns it off -- which is exactly what makes that row unavailable.
                state.ShowObjectOverlay = true;

                var before = Snapshot(state);
                SkyMapLayers.All[i].Toggle(state).ShouldBeTrue();
                var after = Snapshot(state);

                var moved = Enumerable.Range(0, before.Length).Where(j => before[j] != after[j]).ToArray();
                moved.ShouldBe([i], $"toggling {SkyMapLayers.All[i].Label} moved the wrong flag(s)");
            }
        }

        [Fact]
        public void NoTwoLayersShareAKeyOrALabel()
        {
            SkyMapLayers.All.Select(l => l.Key).Distinct().Count().ShouldBe(SkyMapLayers.All.Length);
            SkyMapLayers.All.Select(l => l.KeyLabel).Distinct().Count().ShouldBe(SkyMapLayers.All.Length);
            SkyMapLayers.All.Select(l => l.Label).Distinct().Count().ShouldBe(SkyMapLayers.All.Length);
        }

        [Fact]
        public void EveryKeyLabelIsTheKeyItActuallyBinds()
        {
            // The palette prints KeyLabel and the handler dispatches on Key, so a mismatch is a panel
            // that teaches the wrong shortcut -- readable to nobody, since both halves work.
            foreach (var layer in SkyMapLayers.All)
            {
                layer.KeyLabel.ShouldBe(layer.Key.ToString(), $"{layer.Label} prints a key it does not bind");
            }
        }

        [Fact]
        public void AKeyNoLayerClaimsIsNotHandled()
            => SkyMapLayers.TryToggleByKey(FullyAvailable(), InputKey.Q).ShouldBeFalse();

        [Fact]
        public void TheMilkyWayKeyIsUnhandledWithNoTexture()
        {
            // The behaviour the old `case InputKey.S when State.MilkyWayAvailable` had: with no texture
            // the press must fall THROUGH, so a host binding S to something else still gets it.
            var state = FullyAvailable(milkyWay: false);
            var before = state.ShowMilkyWay;

            SkyMapLayers.TryToggleByKey(state, InputKey.S).ShouldBeFalse();

            state.ShowMilkyWay.ShouldBe(before);
        }

        [Fact]
        public void EveryRowActionResolvesBackToItsLayer()
        {
            // The adapter's whole job: a click arrives as an action string, and a wrong mapping would
            // toggle a different layer than the row that was pressed.
            foreach (var layer in SkyMapLayers.All)
            {
                var resolved = SkyMapLayerPalette.LayerForAction(SkyMapLayerPalette.RowAction(in layer));

                resolved.ShouldNotBeNull();
                resolved.Value.Key.ShouldBe(layer.Key);
            }

            SkyMapLayerPalette.LayerForAction("SkyMapLayer:not-a-key").ShouldBeNull();
        }

        [Fact]
        public void TheItemsMirrorTheTableAndItsAvailability()
        {
            var state = FullyAvailable(milkyWay: false);
            state.ShowGrid = true;

            var items = SkyMapLayerPalette.ItemsFor(state);

            items.Length.ShouldBe(SkyMapLayers.All.Length);
            items.Select(i => i.Label).ShouldBe(SkyMapLayers.All.Select(l => l.Label));
            items.Select(i => i.KeyHint).ShouldBe(SkyMapLayers.All.Select(l => (string?)l.KeyLabel));

            items.Single(i => i.KeyHint == "S").IsAvailable.ShouldBeFalse("no texture, no milky way");
            items.Single(i => i.KeyHint == "G").IsOn.ShouldBeTrue();
        }

        [Fact]
        public void ThePaletteBindsTheGripAndOneRowPerAvailableLayer()
        {
            var tree = SkyMapLayerPalette.Build(
                FullyAvailable(milkyWay: false), 12f, _ => { }, DesignScale.One);

            var actions = ClickActions(tree);

            PressActions(tree).ShouldContain(SkyMapLayerPalette.GripAction, "the grip declares its press, which begins the drag");
            foreach (var layer in SkyMapLayers.All)
            {
                var action = SkyMapLayerPalette.RowAction(in layer);
                if (layer.Key == InputKey.S)
                {
                    actions.ShouldNotContainKey(action, "an unavailable layer is drawn but not clickable");
                }
                else
                {
                    actions.ShouldContainKey(action);
                }
            }
        }

        /// <summary>
        /// The three layers whose subject can be MISSING say so rather than answering a key with
        /// nothing. Each is a different absence, and all three are the FITS viewer's normal state: a
        /// host with no milky-way texture beside its executable, a photograph whose header does not
        /// say where it was taken, and any host at all with no mount reporting.
        /// <para>"Only with photo" is unavailable here for a fourth reason, and it is the one that
        /// is not about the world: it is a sub-setting of the object overlay, which a bare state has
        /// off, so there is nothing for it to narrow.</para>
        /// </summary>
        [Fact]
        public void ALayerWithNothingToDraw_IsUnavailableAndLeavesItsKeyAlone()
        {
            var bare = new SkyMapState();

            var unavailable = SkyMapLayers.All.Where(l => !l.Available(bare)).Select(l => l.Label).ToArray();
            unavailable.ShouldBe(
                ["Alt/Az grid", "Horizon", "Milky Way", "  Only with photo", "Mount"], ignoreOrder: true);

            foreach (var layer in SkyMapLayers.All.Where(l => !l.Available(bare)))
            {
                // False, so the press falls through to whatever else wants the key rather than being
                // swallowed by a layer that cannot draw.
                SkyMapLayers.TryToggleByKey(bare, layer.Key).ShouldBeFalse();
                layer.IsOn(bare).ShouldBe(layer.IsOn(new SkyMapState()));
            }
        }

        /// <summary>
        /// A host drawing the grid ITSELF suppresses this map's, without taking the row away: the row
        /// is the switch either way, and which grid it lights is the host's business.
        /// </summary>
        /// <remarks>
        /// Both halves matter. Two grids at once is what the FITS viewer produced while it had a
        /// second checkbox -- turning "grid" off showed MORE grid, the fine one going away and the
        /// coarse one appearing behind it. And removing the row instead left a layer that answered its
        /// key but appeared nowhere, on the panel whose whole purpose is to make the layers visible.
        /// </remarks>
        [Fact]
        public void AHostDrawingTheGrid_SuppressesTheMapsOwnWithoutHidingTheRow()
        {
            var state = FullyAvailable();
            state.ShowGrid = true;

            state.SuppressOwnGrid = true;
            state.DrawOwnGrid.ShouldBeFalse();
            SkyMapLayerPalette.ItemsFor(state).ShouldContain(i => i.Label == "Grid");
            SkyMapLayers.TryToggleByKey(state, InputKey.G).ShouldBeTrue("the row is still the switch");

            // And once the host stops drawing it -- the view outgrows a tangent plane -- the same
            // switch turns this map's own grid on, so the reader never loses it entirely.
            state.ShowGrid = true;
            state.SuppressOwnGrid = false;
            state.DrawOwnGrid.ShouldBeTrue();
        }

        [Fact]
        public void ClickingARowTogglesThatLayerAndNoOther()
        {
            var state = FullyAvailable();
            var toggled = new List<string>();
            var tree = SkyMapLayerPalette.Build(state, 12f, layer =>
            {
                toggled.Add(layer.Label);
                layer.Toggle(state);
            }, DesignScale.One);

            var grid = SkyMapLayers.All.Single(l => l.Key == InputKey.G);
            var before = Snapshot(state);

            ClickActions(tree)[SkyMapLayerPalette.RowAction(in grid)].Invoke(InputModifier.None);

            toggled.ShouldBe(["Grid"]);
            var after = Snapshot(state);
            Enumerable.Range(0, before.Length).Where(j => before[j] != after[j])
                .ShouldBe([SkyMapLayers.All.IndexOf(grid)]);
        }

        /// <summary>
        /// The grip's drag is DIR.Lib's declaration (11.28, #1513): its press begins the drag where it landed and a
        /// double press collapses, so no host routes either by hand, and the panel claims the pointer over its padding.
        /// </summary>
        [Fact]
        public void TheGripDeclaresItsDragAndItsCollapseAndThePanelClaimsThePointer()
        {
            var state = FullyAvailable();
            var changed = 0;
            var tree = SkyMapLayerPalette.Build(state, 12f, _ => { }, DesignScale.One, () => changed++);

            Layout.Node? grip = null;
            var panelClaims = false;
            Walk(tree, n =>
            {
                if (n.Hit is HitResult.ButtonHit { Action: var a } && a == SkyMapLayerPalette.GripAction)
                {
                    grip = n;
                }
                panelClaims |= n.Hit is HitResult.ButtonHit { Action: var p } && p == SkyMapLayerPalette.GripAction + ":Panel";
            });

            grip.ShouldNotBeNull();
            var capture = grip.OnPress.ShouldNotBeNull()(new PointerPress(10f, 10f, MouseButton.Left, InputModifier.None, 1));
            capture.ShouldNotBeNull("a single press claims the drag");
            state.LayerPalette.IsDragging.ShouldBeTrue();
            capture.Release(new PointerMove(10f, 10f, MouseButton.Left, InputModifier.None));
            state.LayerPalette.IsDragging.ShouldBeFalse();
            changed.ShouldBeGreaterThan(0, "the host is asked for a frame");

            grip.OnDoubleClick.ShouldNotBeNull()(InputModifier.None);
            state.LayerPalette.Collapsed.ShouldBeTrue("a double press collapses");
            panelClaims.ShouldBeTrue("the panel's padding takes the pointer from what is behind it");
        }

        private static List<string> PressActions(Layout.Node root)
        {
            var found = new List<string>();
            Walk(root, n =>
            {
                if (n is { Hit: HitResult.ButtonHit button, OnPress: not null })
                {
                    found.Add(button.Action);
                }
            });
            return found;
        }

        private static Dictionary<string, Action<InputModifier>> ClickActions(Layout.Node root)
        {
            var found = new Dictionary<string, Action<InputModifier>>();
            Walk(root, n =>
            {
                if (n is { Hit: HitResult.ButtonHit button, OnClick: { } click })
                {
                    found[button.Action] = click;
                }
            });
            return found;
        }

        private static void Walk(Layout.Node node, Action<Layout.Node> visit)
        {
            visit(node);
            switch (node)
            {
                case Layout.Node.Stack stack:
                    foreach (var child in stack.Children) Walk(child, visit);
                    break;
                case Layout.Node.Wrap wrap:
                    foreach (var child in wrap.Children) Walk(child, visit);
                    break;
                case Layout.Node.Anchored anchored:
                    Walk(anchored.Child, visit);
                    break;
            }
        }
    }
}
