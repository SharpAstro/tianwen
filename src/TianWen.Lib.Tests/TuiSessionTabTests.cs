using System;
using System.Linq;
using Console.Lib;
using DIR.Lib;
using Shouldly;
using TianWen.Cli.Tui;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The terminal's Session tab steps a camera's settings by the rules of the window's (<see cref="CameraSettingsForm"/>), says which keys do it,
/// and locks them while a session runs. Read off the painted screen, at the 80 columns of a terminal nobody has widened.
/// </summary>
[Collection("UI")]
public class TuiSessionTabTests
{
    /// <summary>The columns of the settings' list in 80: the panel beside it says the same settings again.</summary>
    private const int ListColumns = 80 - 44;

    private sealed class Screen
    {
        private readonly BufferTerminal _terminal = new BufferTerminal(80, 24, ColorMode.TrueColor);
        private readonly TuiSessionTab _tab;

        public Screen(string cameraQuery)
        {
            var none = NoneDevice.Instance.DeviceUri;
            var profile = new Profile(Guid.Parse("00000000-0000-0000-0000-000000000443"), "One telescope", new ProfileData(Mount: none, Guider: none,
                OTAs: [new OTAData("Esprit", 550, Camera: new Uri($"Camera://FakeDevice/FakeCamera1{cameraQuery}"), Cover: null, Focuser: null, FilterWheel: null,
                    PreferOutwardFocus: null, OutwardIsPositive: null)]));
            _tab = new TuiSessionTab(new GuiAppState { ActiveProfile = profile }, Session, new PlannerState(), Contexts, new SignalBus());
            _tab.Attach(_terminal);
            _tab.Render();
        }

        public SessionTabState Session { get; } = new SessionTabState();

        public ViewContexts Contexts { get; } = new ViewContexts();

        /// <summary>The row of the settings' list whose name is <paramref name="label"/>.</summary>
        public string Row(string label) => _terminal.Rows().Select(static row => row.Length > ListColumns ? row[..ListColumns] : row)
            .Single(row => row.TrimStart().StartsWith(label + " ", StringComparison.Ordinal));

        /// <summary>The bottom row, which names the keys.</summary>
        public string Keys => _terminal.Rows().Last(static row => row.Length > 0);

        /// <summary>Puts the cursor on a camera's setting, the last rows of the list, as Down would.</summary>
        public void Select(CameraSettingKind kind)
        {
            Session.SelectedFieldIndex = Session.FieldCount - CameraSettingsForm.Kinds.Length + CameraSettingsForm.Kinds.IndexOf(kind);
            _tab.Render();
        }

        public void Press(InputKey key, InputModifier modifiers = default)
        {
            _tab.HandleInput(new InputEvent.KeyDown(key, modifiers));
            _tab.Render();
        }

        public void Paint() => _tab.Render();
    }

    [Theory]
    [InlineData(CameraSettingKind.Gain, "?gain=100", "(100)", "110", "111")]
    [InlineData(CameraSettingKind.Offset, "?offset=30", "(30)", "40", "41")]
    public void TheArrowsStepAGainAndDeleteGivesItBackToTheCamera(CameraSettingKind kind, string cameraQuery, string found, string stepped, string byOne)
    {
        var screen = new Screen(cameraQuery);
        screen.Select(kind);

        screen.Row($"{kind}").ShouldContain($"[←] {found} [→]", customMessage: "in brackets, since it is the profile's and nobody set one here");
        screen.Keys.ShouldContain("←→:by 10  Shift+←→:by 1  Del:camera's own");
        screen.Keys.ShouldContain("Q:quit", customMessage: "all the keys stand in 80 columns");

        screen.Press(InputKey.Right);
        screen.Row($"{kind}").ShouldContain($"[←] {stepped} [→]");
        screen.Press(InputKey.Right, InputModifier.Shift);
        screen.Row($"{kind}").ShouldContain($"[←] {byOne} [→]", customMessage: "the darks a rig has are at gains no step of ten reaches");
        CameraSettingsForm.ValueOf(screen.Session.CameraSettings[0], kind).ShouldBe(int.Parse(byOne));

        screen.Press(InputKey.Delete);
        screen.Row($"{kind}").ShouldContain($"[←] {found} [→]");
        CameraSettingsForm.ValueOf(screen.Session.CameraSettings[0], kind).ShouldBeNull();
    }

    [Fact]
    public void AGainNobodySetIsSaidInWordsThatFitTheNarrowList()
    {
        var screen = new Screen("");
        // The cameras' rows are the last of the list, and 24 rows show its end only with the cursor there.
        screen.Select(CameraSettingKind.Offset);

        screen.Row("Gain").ShouldContain("[←] Camera's own [→]");
        screen.Row("Offset").ShouldContain("[←] Camera's own [→]");
    }

    [Fact]
    public void ARunningSessionLocksTheCamerasSettings()
    {
        var screen = new Screen("?gain=100");
        screen.Select(CameraSettingKind.Gain);
        screen.Press(InputKey.Right);

        screen.Contexts.Local.LiveSession.IsRunning = true;
        screen.Paint();
        foreach (var key in (InputKey[])[InputKey.Left, InputKey.Right, InputKey.Enter, InputKey.Delete, InputKey.Backspace])
        {
            screen.Press(key);
        }

        screen.Session.CameraSettings[0].Gain.ShouldBe(110, "the run took its settings when it started");
        screen.Keys.ShouldContain("The session is running: its settings are locked until it stops.");

        screen.Contexts.Local.LiveSession.IsRunning = false;
        screen.Paint();
        screen.Press(InputKey.Right);
        screen.Session.CameraSettings[0].Gain.ShouldBe(120);
    }
}
