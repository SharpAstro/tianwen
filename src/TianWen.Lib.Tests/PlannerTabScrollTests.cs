using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// Surface-side wiring tests for the Planner target list after its migration onto the DIR.Lib
    /// <c>ListScrollController</c> (atom model). The atom math itself is exhaustively pinned in DIR.Lib's
    /// <c>ListScrollControllerTests</c>; these prove <see cref="PlannerTab{TSurface}"/> is wired to it
    /// correctly over the CPU <see cref="RgbaImageRenderer"/> -- input is fed exactly as the GUI/web hosts
    /// feed it, through an <see cref="InputRouter"/>, so tap-on-release selection, drag scrolling,
    /// sub-unit wheel accumulation, and pin-button coexistence are exercised end-to-end.
    /// </summary>
    [Collection("UI")]
    public class PlannerTabScrollTests
    {
        private static readonly DateTimeOffset NightStart = new(2025, 12, 15, 18, 0, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset NightEnd = new(2025, 12, 16, 6, 0, 0, TimeSpan.Zero);

        /// <summary>A planner state with <paramref name="count"/> selectable, unpinned targets.</summary>
        private static PlannerState BuildState(int count)
        {
            var state = new PlannerState
            {
                AstroDark = NightStart,
                AstroTwilight = NightEnd,
                MinHeightAboveHorizon = 0,
                SelectedTargetIndex = 0,
            };

            var scored = ImmutableDictionary.CreateBuilder<Target, ScoredTarget>();
            var profiles = ImmutableDictionary.CreateBuilder<Target, List<(DateTimeOffset Time, double Alt)>>();
            var tonights = ImmutableArray.CreateBuilder<ScoredTarget>();
            for (var i = 0; i < count; i++)
            {
                var target = new Target((i * 0.5) % 24.0, 30 + i % 30, $"T{i}", null);
                var st = new ScoredTarget(target, (Half)1.0, (Half)1.0,
                    new Dictionary<RaDecEventTime, RaDecEventInfo>(),
                    OptimalStart: NightStart + TimeSpan.FromHours(1), OptimalDuration: TimeSpan.FromHours(1),
                    OptimalAltitude: 60.0);
                scored[target] = st;
                profiles[target] = [(NightStart, 0), (NightStart + TimeSpan.FromHours(3), 80), (NightEnd, 0)];
                tonights.Add(st);
            }

            state.ScoredTargets = scored.ToImmutable();
            state.AltitudeProfiles = profiles.ToImmutable();
            state.TonightsBest = tonights.ToImmutable();
            return state;
        }

        private static void RenderInto(PlannerTab<RgbaImage> tab, RgbaImageRenderer r, PlannerState state)
        {
            // Font is a widget-owned property now (host-set), not a Render argument.
            tab.FontPath = AppFace.Text;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero));
            tab.Render(state, new RectF32(0, 0, r.Width, r.Height), time);
        }

        // Mirror the GUI/web host, which is now one line: the router walks the registered regions and
        // offers what none of them claimed to the tab's own HandleInput. This used to be written out here
        // -- dispatch first, forward on a miss -- which is the host press walk DIR.Lib 10.0 retired, and a
        // hand-written copy of it is exactly what stops a test seeing a divergence in the real one.
        // Move/Up still go straight to HandleInput, as both hosts forward them.
        private static void HostPress(PlannerTab<RgbaImage> tab, float x, float y)
            => UiRouting.RoutePress(tab, x, y);

        // A point on the top visible row: on its name, which is a region of its own for its hover text, or on its body
        // (just left of its pin button), derived from the registered pin-button region so no private geometry is needed.
        private static (float X, float Y) TopRowPoint(PlannerTab<RgbaImage> tab, bool onTheName)
        {
            var pin = tab.GetRegisteredRegions()
                .Where(r => r.Result is HitResult.ButtonHit { Action: "AddProposal" or "RemoveProposal" })
                .OrderBy(r => r.Y)
                .First();
            var y = pin.Y + pin.Height / 2f;
            if (!onTheName)
            {
                return (pin.X - 5f, y);
            }

            var name = tab.GetRegisteredRegions().Single(r => r.Tooltip is { Length: > 0 } && r.X < pin.X && r.Y <= y && y < r.Y + r.Height);
            return (name.X + 5f, y);
        }

        [Fact]
        public void Wheel_SubUnitDeltas_Accumulate_ScrollTheList()
        {
            // A 400px-tall window shows ~15 rows of 40 -> the list overflows and can scroll.
            using var r = new RgbaImageRenderer(1600, 400);
            var state = BuildState(40);
            var tab = new PlannerTab<RgbaImage>(r);
            RenderInto(tab, r, state);
            tab.ScrollOffset.ShouldBe(0);

            var cx = tab.TargetListRect.X + tab.TargetListRect.Width * 0.5f;
            var cy = tab.TargetListRect.Y + tab.TargetListRect.Height * 0.5f;
            // Three sub-unit (|delta| < 1) wheel events, the precision-trackpad / browser-bridge shape the
            // old (int)scrollY*step truncated to zero. They must accumulate into a real scroll.
            for (var i = 0; i < 3; i++)
            {
                tab.HandleInput(new InputEvent.Scroll(-0.3f, cx, cy));
            }

            tab.ScrollOffset.ShouldBeGreaterThan(0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Tap_SelectsRowUnderPress_WithoutScrolling(bool onTheName)
        {
            using var r = new RgbaImageRenderer(1600, 400);
            var state = BuildState(40);
            var tab = new PlannerTab<RgbaImage>(r);
            RenderInto(tab, r, state);

            // Scroll down a notch first, then re-render so the regions reflect the new offset. The top
            // visible row is now index == ScrollOffset, proving the tap maps to the actual row, not slot 0.
            var cx = tab.TargetListRect.X + tab.TargetListRect.Width * 0.5f;
            var cy = tab.TargetListRect.Y + tab.TargetListRect.Height * 0.5f;
            tab.HandleInput(new InputEvent.Scroll(-1f, cx, cy));
            RenderInto(tab, r, state);
            var offset = tab.ScrollOffset;
            offset.ShouldBeGreaterThan(0);

            var (px, py) = TopRowPoint(tab, onTheName);
            HostPress(tab, px, py);                              // unclaimed body press -> controller arms
            tab.HandleInput(new InputEvent.MouseUp(px, py));     // release without moving -> tap

            state.SelectedTargetIndex.ShouldBe(offset);          // selected the tapped (top visible) row
            tab.ScrollOffset.ShouldBe(offset);                   // a tap never scrolls
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Drag_ScrollsList_WithoutSelecting(bool onTheName)
        {
            using var r = new RgbaImageRenderer(1600, 400);
            var state = BuildState(40);
            var tab = new PlannerTab<RgbaImage>(r);
            RenderInto(tab, r, state);
            state.SelectedTargetIndex = 0;

            var (px, py) = TopRowPoint(tab, onTheName);
            HostPress(tab, px, py);                                    // arm
            tab.HandleInput(new InputEvent.MouseMove(px, py - 132f));  // drag up well past the 4px slop
            tab.HandleInput(new InputEvent.MouseUp(px, py - 132f));

            tab.ScrollOffset.ShouldBeGreaterThan(0);  // dragging up revealed later rows
            state.SelectedTargetIndex.ShouldBe(0);    // a drag never selects
        }

        [Fact]
        public void RowBodyIsUnclaimed_ButPinButtonStaysRegistered()
        {
            // The structural change behind tap-on-release: the row-select ListItemHit is gone (so a body
            // press falls through to the controller), while the per-row pin button stays a clickable the
            // router claims first.
            using var r = new RgbaImageRenderer(1600, 400);
            var state = BuildState(40);
            var tab = new PlannerTab<RgbaImage>(r);
            RenderInto(tab, r, state);

            var regions = tab.GetRegisteredRegions();
            regions.Any(x => x.Result is HitResult.ListItemHit { ListId: "TargetList" }).ShouldBeFalse();
            regions.Any(x => x.Result is HitResult.ButtonHit { Action: "AddProposal" }).ShouldBeTrue();
        }

        /// <summary>
        /// The keyboard walk down the target list, end to end: two Downs move the selection two rows and
        /// Enter pins whatever is under it.
        /// <para>
        /// Asserted on the OBJECT, never on the index, because Enter re-orders the list under the cursor:
        /// <c>ToggleProposal(followPinnedSelection: true)</c> moves the pinned target up into the pinned
        /// section and the selection follows it there, so an index assertion would pass just as happily on
        /// a walk that pinned the wrong row. Both ends are checked -- which object got pinned, and that the
        /// selection is still sitting on it afterwards.
        /// </para>
        /// </summary>
        [Fact]
        public void KeyboardDownDownEnter_PinsTheTargetTwoRowsDown()
        {
            using var r = new RgbaImageRenderer(1600, 1000);
            var state = BuildState(6);
            var tab = new PlannerTab<RgbaImage>(r);
            RenderInto(tab, r, state);

            // The list the tab navigates is the one it last rendered, so read the expected object from it.
            var expected = tab.FilteredTargets[2].Target;

            tab.HandleInput(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
            tab.HandleInput(new InputEvent.KeyDown(InputKey.Down)).ShouldBeTrue();
            state.SelectedTargetIndex.ShouldBe(2);

            tab.HandleInput(new InputEvent.KeyDown(InputKey.Enter)).ShouldBeTrue();

            state.Proposals.Length.ShouldBe(1);
            state.Proposals[0].Target.ShouldBe(expected);

            // ...and the cursor followed it into the pinned section rather than staying at row 2, where an
            // unrelated target has since slid underneath.
            PlannerActions.GetFilteredTargets(state)[state.SelectedTargetIndex].Target.ShouldBe(expected);
        }
    }
}
