using System.Threading;
using DIR.Lib;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What <see cref="GuiEventHandlerBase"/> hands the host to state to SdlVulkan.Renderer's frame schedule (#2838): the
/// rectangle a pointer move changed (<see cref="GuiEventHandlerBase.TakeMoveStated"/>), unioned over the moves of one
/// dispatch and taken once, and what the tab's settle changed (<see cref="GuiEventHandlerBase.SettlePointer"/>). The host
/// passes the first to the loop inside the move's dispatch and the second from its redraw check; a null means a full frame.
/// </summary>
public class GuiPointerMoveStatedTests
{
    private sealed class Rig
    {
        public GuiAppState App { get; } = new();
        public PlannerState Planner { get; } = new();
        public SignalBus Bus { get; } = new();
        public BackgroundTaskTracker Tracker { get; } = new();
        public GuiEventHandlerBase Handler { get; }

        public Rig(IPixelWidget? activeTab)
        {
            var sp = new ServiceCollection()
                .AddLogging()
                .AddSingleton<ITimeProvider>(SystemTimeProvider.Instance)
                .AddSingleton(Substitute.For<ICelestialObjectDB>())
                .AddSingleton<LiveViewController>()
                .AddSingleton<GuideLoopController>()
                .AddSingleton<ViewerState>()
                .AddSingleton<PlanetaryCaptureController>()
                .BuildServiceProvider();

            var chrome = Substitute.For<IGuiChrome>();
            chrome.Ui.Returns(new WindowUiSettings());
            chrome.Bus.Returns(Bus);
            chrome.SessionState.Returns(new SessionTabState());
            chrome.EquipmentState.Returns(new EquipmentTabState());
            chrome.ViewContexts.Returns(new ViewContexts());
            chrome.SkyMapState.Returns(new SkyMapState());
            chrome.ActiveTab.Returns(activeTab);

            var cts = new CancellationTokenSource();
            Handler = new GuiEventHandlerBase(sp, App, Planner, chrome, cts, cts.Token,
                Substitute.For<IExternal>(), Tracker);
        }

        // Well right of the navigation rail, so the rail's own hover repaint plays no part.
        public bool Move(float x = 400f, float y = 300f) => Handler.HandleInput(new InputEvent.MouseMove(x, y));
    }

    private static IPixelWidget StatingTab() => Substitute.For<IPixelWidget, IPointerMoveChange>();

    private static IPointerMoveChange Stating(IPixelWidget tab) =>
        tab as IPointerMoveChange ?? throw new System.InvalidOperationException("The fake tab must state its move's change.");

    [Fact]
    public void AStatedRectangleIsTakenOnce()
    {
        var tab = StatingTab();
        var a = new RectF32(10f, 20f, 30f, 40f);
        Stating(tab).TakePointerMoveChanged().Returns(a);
        tab.HandleInput(Arg.Any<InputEvent>()).Returns(true);
        var rig = new Rig(tab);

        rig.Move().ShouldBeTrue();

        rig.Handler.TakeMoveStated().ShouldBe(a);
        rig.Handler.TakeMoveStated().ShouldBeNull();
    }

    [Fact]
    public void WhatAMoveStatesIsThatDispatchsOwn()
    {
        // The loop narrows a move's frame only to a rectangle stated while that move dispatches, so a rectangle the host did
        // not take in its own dispatch must not ride on the next move: the next one states what IT changed, alone.
        var tab = StatingTab();
        var a = new RectF32(10f, 20f, 30f, 40f);
        var b = new RectF32(100f, 5f, 20f, 10f);
        Stating(tab).TakePointerMoveChanged().Returns(a, b);
        tab.HandleInput(Arg.Any<InputEvent>()).Returns(true);
        var rig = new Rig(tab);

        rig.Move().ShouldBeTrue();
        rig.Move(410f, 310f).ShouldBeTrue();

        rig.Handler.TakeMoveStated().ShouldBe(b);
    }

    [Fact]
    public void AMoveThatStatesNothingDropsTheLastDispatchsRectangle()
    {
        var tab = StatingTab();
        var a = new RectF32(10f, 20f, 30f, 40f);
        // Typed: a bare null would bind as the params array itself, and the fake would keep answering A.
        Stating(tab).TakePointerMoveChanged().Returns(a, (RectF32?)null);
        tab.HandleInput(Arg.Any<InputEvent>()).Returns(true);
        var rig = new Rig(tab);

        rig.Move().ShouldBeTrue();
        rig.Move(410f, 310f).ShouldBeTrue();

        rig.Handler.TakeMoveStated().ShouldBeNull();
    }

    [Fact]
    public void ATabThatTakesTheMoveAndStatesNothingGivesNull()
    {
        var tab = StatingTab();
        Stating(tab).TakePointerMoveChanged().Returns((RectF32?)null);
        tab.HandleInput(Arg.Any<InputEvent>()).Returns(true);
        var rig = new Rig(tab);

        rig.Move().ShouldBeTrue();

        rig.Handler.TakeMoveStated().ShouldBeNull();
    }

    [Fact]
    public void AMoveTheTabDidNotTakeStillStatesWhatItChanged()
    {
        var tab = StatingTab();
        var changed = new RectF32(50f, 60f, 70f, 80f);
        Stating(tab).TakePointerMoveChanged().Returns(changed);
        tab.HandleInput(Arg.Any<InputEvent>()).Returns(false);
        var rig = new Rig(tab);

        rig.Move().ShouldBeTrue();

        rig.Handler.TakeMoveStated().ShouldBe(changed);
    }

    [Fact]
    public void SettlePointerSettlesTheTabBeforeTakingItsChange()
    {
        var tab = StatingTab();
        var changed = new RectF32(1f, 2f, 3f, 4f);
        Stating(tab).TakePointerMoveChanged().Returns(changed);
        var rig = new Rig(tab);

        rig.Handler.SettlePointer().ShouldBe(changed);

        Received.InOrder(() =>
        {
            Stating(tab).SettlePointer();
            Stating(tab).TakePointerMoveChanged();
        });
    }

    [Fact]
    public void SettlePointerWithNoActiveTabGivesNull()
    {
        var rig = new Rig(activeTab: null);

        rig.Handler.SettlePointer().ShouldBeNull();
    }

    [Fact]
    public void SettlePointerOnATabThatCannotStateGivesNull()
    {
        var rig = new Rig(Substitute.For<IPixelWidget>());

        rig.Handler.SettlePointer().ShouldBeNull();
    }
}
