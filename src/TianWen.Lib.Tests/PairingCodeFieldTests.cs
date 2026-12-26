using System;
using System.Collections.Generic;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Hosting.Dto;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The keys of the field a pairing code is typed into (#2981), through the real Live Session tab and the real router: what
/// stays typed, what Enter sends, what Escape does, and where the keyboard is before and after.
/// </summary>
[Collection("UI")]
public class PairingCodeFieldTests
{
    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 12, 27, 11, 0, 0, TimeSpan.Zero);

    private sealed record Screen(LiveSessionTab<RgbaImage> Tab, LiveSessionState State, InputRouter Router, SignalBus Bus, List<object> Posted, Action Draw)
    {
        public void Type(string text)
        {
            Router.Handle(new InputEvent.TextInput(text));
            Bus.ProcessPending();
        }

        public void Press(InputKey key)
        {
            Router.Handle(new InputEvent.KeyDown(key));
            Bus.ProcessPending();
        }
    }

    private static Screen Ask(RgbaImageRenderer renderer, TextInputState? focusedBefore = null)
    {
        var bus = new SignalBus();
        var posted = new List<object>();
        bus.Subscribe<TypeControlCodeSignal>(s => posted.Add(s));
        bus.Subscribe<DismissControlRequestSignal>(s => posted.Add(s));
        bus.Subscribe<DeclineControlRequestSignal>(s => posted.Add(s));
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = AppFace.Text, Bus = bus };
        var state = new LiveSessionState { ControlRequest = new PendingControlRequestDto { Id = "request-1", Label = "Tablet", Address = "192.168.1.21" } };
        if (focusedBefore is not null)
        {
            tab.Ui.Focus.Focus(focusedBefore);
        }
        void Draw() => tab.Render(state, new RectF32(0, 0, renderer.Width, renderer.Height), new FakeTimeProviderWrapper(Now));
        Draw();
        var router = new InputRouter(tab.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => [tab] };
        return new Screen(tab, state, router, bus, posted, Draw);
    }

    [Fact]
    public void TheFieldHasTheKeyboardAsTheQuestionOpens()
    {
        using var renderer = new RgbaImageRenderer(1200, 800);
        var screen = Ask(renderer);

        screen.Tab.Ui.Focus.Current.ShouldBeSameAs(screen.State.ControlCode.Input);
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData("123 456", "123456")]
    public void EnterSendsAWholeCodeWithOrWithoutItsSpace(string typed, string sent)
    {
        using var renderer = new RgbaImageRenderer(1200, 800);
        var screen = Ask(renderer);

        screen.Type(typed);
        screen.Press(InputKey.Enter);

        screen.Posted.ShouldHaveSingleItem().ShouldBeOfType<TypeControlCodeSignal>().Code.ShouldBe(sent);
        screen.State.ControlCode.Input.Text.ShouldBeEmpty();
    }

    [Fact]
    public void OnlyDigitsAndOneSpaceStayAndSixOfThemAtMost()
    {
        using var renderer = new RgbaImageRenderer(1200, 800);
        var screen = Ask(renderer);

        screen.Type("a1b2-3  45x6 7 8");

        screen.State.ControlCode.Input.Text.ShouldBe("123 456");
    }

    [Theory]
    [InlineData("")]
    [InlineData("123 45")]
    public void EnterOnAnythingLessThanACodeDoesNothing(string typed)
    {
        using var renderer = new RgbaImageRenderer(1200, 800);
        var screen = Ask(renderer);

        screen.Type(typed);
        screen.Press(InputKey.Enter);

        screen.Posted.ShouldBeEmpty("no key declines by accident");
        screen.State.ControlCode.Input.Text.ShouldBe(typed);
    }

    [Fact]
    public void EscapeAnswersLater()
    {
        using var renderer = new RgbaImageRenderer(1200, 800);
        var screen = Ask(renderer);

        screen.Type("123");
        screen.Press(InputKey.Escape);

        screen.Posted.ShouldHaveSingleItem().ShouldBeOfType<DismissControlRequestSignal>();
    }

    [Fact]
    public void TheKeyboardGoesBackWhereItWasOnceTheCardIsGone()
    {
        using var renderer = new RgbaImageRenderer(1200, 800);
        var elsewhere = new TextInputState();
        var screen = Ask(renderer, elsewhere);
        screen.Tab.Ui.Focus.Current.ShouldBeSameAs(screen.State.ControlCode.Input);

        screen.State.ControlRequest = null;
        screen.Draw();

        screen.Tab.Ui.Focus.Current.ShouldBeSameAs(elsewhere);
    }
}
