using System;
using System.Collections.Generic;
using Console.Lib;
using DIR.Lib;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Cli.Tui;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A TUI tab rebuilds its lists on every <see cref="TuiTabBase.Attach"/>, which runs on each tab switch
/// (and resize). The cursor is the user's place in the list, so it has to come back: before
/// <c>TuiTabBase.HostList</c> it reset to row 0, and switching away from the Equipment tab and back lost
/// the selected <c>Mount</c> row (issue #599).
/// </summary>
public class TuiListCursorTests
{
    private static IVirtualTerminal Terminal()
    {
        var terminal = Substitute.For<IVirtualTerminal>();
        terminal.Size.Returns((80, 40));
        return terminal;
    }

    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 9, 26, 22, 0, 0, TimeSpan.Zero);

    private static void Press(TuiTabBase tab, InputKey key, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            tab.HandleInput(new InputEvent.KeyDown(key, InputModifier.None));
        }
    }

    /// <summary>What the TUI loop does on a switch: the other tab is attached, then this one again.</summary>
    private static void SwitchAwayAndBack(TuiTabBase tab, TuiTabBase other, IVirtualTerminal terminal)
    {
        other.Attach(terminal);
        other.Render();
        tab.Attach(terminal);
        tab.Render();
    }

    private static TuiEquipmentTab EquipmentTab(GuiAppState appState)
    {
        return new TuiEquipmentTab(appState, new EquipmentTabState(), new EquipmentContent());
    }

    private static GuiAppState WithProfile()
    {
        var none = NoneDevice.Instance.DeviceUri;
        var appState = new GuiAppState();
        appState.ActiveProfile = new Profile(Guid.NewGuid(), "Rig", new ProfileData(
            Mount: none, Guider: none,
            OTAs: [new OTAData("OTA 1", 1000, Camera: none, Cover: null, Focuser: null, FilterWheel: null,
                PreferOutwardFocus: null, OutwardIsPositive: null)]));
        return appState;
    }

    [Fact]
    public void TheEquipmentSettingsRowSurvivesATabSwitch()
    {
        var terminal = Terminal();
        var appState = WithProfile();
        var tab = EquipmentTab(appState);
        var other = new TuiNotificationsTab(appState, new ViewContexts());

        tab.Attach(terminal);
        tab.Render();
        // Row 0 is the "Profile Devices" header, so the first build lands on row 1; two Downs reach row 3.
        tab.ListCursorIndex(TuiEquipmentTab.SettingsKey).ShouldBe(1);
        Press(tab, InputKey.Down, 2);
        tab.Render();
        tab.ListCursorIndex(TuiEquipmentTab.SettingsKey).ShouldBe(3);

        SwitchAwayAndBack(tab, other, terminal);

        tab.ListCursorIndex(TuiEquipmentTab.SettingsKey).ShouldBe(3);
    }

    private static GuiAppState WithNotes(int count)
    {
        var appState = new GuiAppState();
        for (var i = 0; i < count; i++)
        {
            appState.AppendNotification(Now.AddMinutes(i), NotificationSeverity.Info, $"note {i}");
        }

        return appState;
    }

    /// <summary>A terminal short enough that twenty notes overflow the list, so it has a scroll position to keep.</summary>
    private static IVirtualTerminal ShortTerminal()
    {
        var terminal = Substitute.For<IVirtualTerminal>();
        terminal.Size.Returns((80, 8));
        return terminal;
    }

    /// <summary>The notifications list has no cursor now (#2230): its place is the scroll, which a tab switch keeps.</summary>
    [Fact]
    public void TheNotificationsScrollSurvivesATabSwitch()
    {
        var terminal = ShortTerminal();
        var appState = WithNotes(20);
        var tab = new TuiNotificationsTab(appState, new ViewContexts());
        tab.Attach(terminal);
        tab.Render();
        Press(tab, InputKey.Down, 3);
        tab.Render();
        tab.ListScrollOffset.ShouldBe(3);

        SwitchAwayAndBack(tab, EquipmentTab(appState), terminal);

        tab.ListScrollOffset.ShouldBe(3);
    }

    /// <summary>A resize re-attaches without a render in between; the place must outlive that.</summary>
    [Fact]
    public void TwoAttachesBeforeARenderKeepTheScroll()
    {
        var terminal = ShortTerminal();
        var tab = new TuiNotificationsTab(WithNotes(20), new ViewContexts());
        tab.Attach(terminal);
        tab.Render();
        Press(tab, InputKey.Down, 3);
        tab.Render();

        tab.Attach(terminal);
        tab.Attach(terminal);
        tab.Render();

        tab.ListScrollOffset.ShouldBe(3);
    }

    [Fact]
    public void AClearFollowedByNewNotesStartsAtTheTop()
    {
        var terminal = ShortTerminal();
        var appState = WithNotes(20);
        var tab = new TuiNotificationsTab(appState, new ViewContexts());
        tab.Attach(terminal);
        tab.Render();
        Press(tab, InputKey.End);
        tab.Render();
        tab.ListScrollOffset.ShouldBeGreaterThan(0);

        Press(tab, InputKey.C);
        tab.Render();
        for (var i = 0; i < 20; i++)
        {
            appState.AppendNotification(Now.AddHours(1).AddMinutes(i), NotificationSeverity.Info, $"later {i}");
        }

        tab.Render();

        tab.ListScrollOffset.ShouldBe(0);
    }
}
