using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Console.Lib;
using DIR.Lib;
using NSubstitute;
using Shouldly;
using TianWen.Cli.Tui;
using TianWen.Hosting.Dto;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The terminal's Home screen takes the two codes of a pairing (#2981): the field of an asking card holds the keyboard as
/// it appears, as in the window, and a click on either field gives it the keyboard. Through the real tab, on a substitute terminal.
/// </summary>
[Collection("UI")]
public class TuiHomeTabCodeFieldTests
{
    private const int Columns = 200;
    private const int Rows = 80;
    private static readonly Guid Observatory = Guid.Parse("7b3ae2c4-19e0-4e0c-a9a5-3c1d1b6e2f10");

    private static RigCard Card(string title, bool local, bool viewed, RigSharing sharing, Guid? binding = null) =>
        new RigCard(title, "Test", IsLocal: local, IsOnline: true, SessionPhase.NotStarted, "Idle", null, 0, null, null, null,
            IsViewed: viewed, BindingId: binding, Sharing: sharing);

    private static (TuiHomeTab Tab, List<object> Posted, SignalBus Bus) Render(params RigCard[] cards)
    {
        var bus = new SignalBus();
        var posted = new List<object>();
        bus.Subscribe<TypeSecondCodeSignal>(signal => posted.Add(signal));
        bus.Subscribe<TypeControlCodeSignal>(signal => posted.Add(signal));
        var terminal = Substitute.For<IVirtualTerminal>();
        terminal.Size.Returns((Columns, Rows));
        terminal.CellSize.Returns(new TermCell(1, 1));
        var time = new FakeTimeProviderWrapper();
        var tab = new TuiHomeTab(new GuiAppState(), new ViewContexts(), new RemoteRigRegistry(), time, bus)
        {
            Cards = () => [.. cards],
        };
        tab.Attach(terminal);
        tab.Render();
        return (tab, posted, bus);
    }

    private static void Type(TuiHomeTab tab, SignalBus bus, string digits)
    {
        foreach (var digit in digits)
        {
            tab.HandleInput(new InputEvent.KeyDown(InputKey.D0 + (digit - '0')));
        }
        tab.HandleInput(new InputEvent.KeyDown(InputKey.Enter));
        bus.ProcessPending();
    }

    /// <summary>Releases the mouse on the middle of the drawn field, as a terminal reports a click.</summary>
    private static void Click(TuiHomeTab tab, TextInputState field)
    {
        var cells = new List<(int Column, int Row)>();
        for (var row = 0; row < Rows; row++)
        {
            for (var column = 0; column < Columns; column++)
            {
                if (ReferenceEquals(tab.TextInputAt(column, row), field))
                {
                    cells.Add((column, row));
                }
            }
        }
        cells.ShouldNotBeEmpty("the field is drawn");
        var (x, y) = cells[cells.Count / 2];
        tab.HandleInput(new InputEvent.MouseUp(x, y, MouseButton.Left));
    }

    private static RigCard Asking(PairingCodeField field) =>
        Card("Observatory", local: false, viewed: true,
            new RigSharing(false, new ControlAsk(ControlAskState.AwaitingSecondCode, null, "482 915", 3, "OBSERVATORY-PC"), null,
                SecondCode: field), Observatory);

    private static readonly NodeAccessDto Requested = new NodeAccessDto
    {
        Shared = true,
        Listening = true,
        Pending = new PendingControlRequestDto { Id = "request-1", Label = "Tablet", Address = "192.168.1.21" },
    };

    [Fact]
    public void TheAskingCardsFieldHoldsTheKeyboardAsItAppears()
    {
        var field = new PairingCodeField();
        var (tab, posted, bus) = Render(Asking(field));

        Type(tab, bus, "814207");

        posted.ShouldBe([new TypeSecondCodeSignal("814207", Observatory)]);
    }

    [Fact]
    public void AClickOnTheAskingCardsFieldGivesItTheKeyboard()
    {
        var field = new PairingCodeField();
        var (tab, posted, bus) = Render(Asking(field));
        // Escape takes the keyboard off the field, so only the click can give it back.
        tab.HandleInput(new InputEvent.KeyDown(InputKey.Escape));

        Click(tab, field.Input);
        Type(tab, bus, "814207");

        posted.ShouldBe([new TypeSecondCodeSignal("814207", Observatory)]);
    }

    [Fact]
    public void AClickOnTheRigsFieldTakesTheAskingWindowsCode()
    {
        var field = new PairingCodeField();
        var (tab, posted, bus) = Render(
            Card("This computer", local: true, viewed: true, new RigSharing(true, ControlAsk.None, Requested, RequestCode: field)));

        Click(tab, field.Input);
        Type(tab, bus, "482915");

        posted.ShouldBe([new TypeControlCodeSignal("request-1", "482915", null)]);
    }

    [Fact]
    public void CtrlCIsLeftToTheAppWhileAFieldHoldsTheKeyboard()
    {
        var (tab, _, _) = Render(Asking(new PairingCodeField()));

        tab.HandleInput(new InputEvent.KeyDown(InputKey.C, InputModifier.Ctrl));

        tab.NeedsRedraw.ShouldBeFalse("a key the tab took sets it, and the app's loop then does not quit");
    }
}
