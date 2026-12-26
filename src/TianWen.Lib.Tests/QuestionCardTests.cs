using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The card a question stands on over everything else (<c>QuestionCard</c>): a run's prompt, the quit's, a request for control and the refused profile
/// switch. Every word on it is read in a wide window and in the narrowest the sweep draws, the sentences above the answers, and nothing under the question
/// can be pressed through it.
/// </summary>
[Collection("UI")]
public class QuestionCardTests
{
    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 12, 23, 11, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> Questions => ["a prompt", "the quit", "the quit with a camera to warm up", "a request for control", "a wrong code", "the second code", "a refused profile switch"];

    /// <summary>Draws <paramref name="question"/> over its tab; what must be read on it, and its answers from left to right.</summary>
    internal static (PixelWidgetBase<RgbaImage> Tab, string[] Sentences, string[] Answers) Ask(string question, WireframeRenderer renderer, float scale)
    {
        var area = new RectF32(0f, 0f, renderer.Width, renderer.Height);
        if (question == "a refused profile switch")
        {
            var verdict = new ProfileSwitchVerdict(ProfileSwitchBlocker.DevicesConnected,
                ["ZWO ASI2600MM Pro (serial 0e2f91b7c4d8a512)", "Sky-Watcher EQ6-R Pro on COM12", "ZWO Electronic Automatic Focuser", "ZWO EFW 7 x 36 mm", "Pegasus Astro Powerbox"]);
            var equipment = new EquipmentTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            equipment.State.ProfileSwitchBlocked = verdict.Describe();
            renderer.Begin();
            equipment.Render(WireframeSweepTests.LongNamedRig(), area);
            return (equipment, ["Cannot switch profile", verdict.Describe()], ["ProfileSwitchBlockedOk"]);
        }

        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text, RemoteRigName = "Observatory on the hill, east pier" };
        LiveSessionState state;
        string[] sentences, answers;
        switch (question)
        {
            case "a prompt":
                var prompt = new SessionPromptEventArgs("Manual flat panel",
                    "Switch on the flat panel for telescope #1 (Takahashi FSQ-106EDX4) and set a comfortable brightness, then Continue.",
                    "Continue", "Skip", new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously), requiresPhysicalPresence: true);
                state = new LiveSessionState { PendingPrompt = prompt };
                (sentences, answers) = ([prompt.Title, prompt.Message, tab.PhysicalPresenceWarning(prompt).ShouldNotBeNull()], ["SessionPromptCancel", "SessionPromptContinue"]);
                break;
            case "the quit":
            case "the quit with a camera to warm up":
                // The second one's answers are the longest there are: they do not fit side by side in the narrowest window.
                var quit = question == "the quit"
                    ? QuitDialog.RunGoingOn(new NodeRunDto { Kind = NodeRunKind.Session, Target = "NGC 7000, the North America Nebula" })
                    : QuitDialog.DevicesConnected(2, aCameraNeedsWarming: true);
                state = new LiveSessionState { QuitDialog = quit };
                (sentences, answers) = ([quit.Title, quit.Message, .. quit.KeyHint.Split("   ")], ["QuitOther", "QuitDefault"]);
                break;
            case "a request for control":
                var request = new PendingControlRequestDto { Id = "1", Label = "SEB-SURFACE-in-the-living-room", Address = "192.168.100.179" };
                state = new LiveSessionState { ControlRequest = request };
                (sentences, answers) = ([ControlRequestQuestion.Title, ControlRequestQuestion.Message(request), .. ControlRequestQuestion.KeyHint.Split("   ")],
                    ["ControlRequestLater", "ControlRequestDecline"]);
                break;
            case "a wrong code":
            case "the second code":
                var asked = new PendingControlRequestDto { Id = "1", Label = "SEB-SURFACE-in-the-living-room", Address = "192.168.100.179" };
                var wrong = question == "a wrong code";
                state = new LiveSessionState
                {
                    ControlRequest = asked,
                    ControlReply = wrong ? new ControlReply("1", "a window", null, null, 2) : new ControlReply("1", "a window", "814 207", "grant-1", 3),
                };
                (sentences, answers) = wrong
                    ? ([ControlRequestQuestion.Message(asked), ControlRequestQuestion.TriesLeft(state.ControlReply).ShouldNotBeNull()],
                        ["ControlRequestLater", "ControlRequestDecline"])
                    : ((string[])[ControlRequestQuestion.SecondCodeMessage, "814 207", ControlRequestQuestion.SecondCodeStays], (string[])["ControlRequestClose"]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(question), question, "no such question");
        }

        renderer.Begin();
        tab.Render(state, area, new FakeTimeProviderWrapper(Now));
        return (tab, sentences, answers);
    }

    [Theory]
    [MemberData(nameof(Questions))]
    public void EverySentenceIsReadWholeInsideTheCardAndAboveItsAnswers(string question)
    {
        foreach (var (width, height, scale) in new[] { (1600u, 900u, 1f), (1600u, 900u, 1.5f), (560u, 520u, 1.5f) })
        {
            using var renderer = new WireframeRenderer(width, height);
            var (_, sentences, answers) = Ask(question, renderer, scale);
            var at = $"{question} at {width}x{height}, {scale}";
            var frame = renderer.Frame;

            // What is drawn after the backdrop is the card's: a text for a word, in the order they are read.
            var backdrop = frame.Regions.Single(static r => r.Result is HitResult.ButtonHit hit && hit.Action.EndsWith("Backdrop", StringComparison.Ordinal));
            var words = frame.Texts.Where(t => t.Order > backdrop.Order).ToImmutableArray();
            var read = string.Join(' ', words.Where(LiveSessionSentencesTests.IsWhole).Select(static t => t.Text));
            foreach (var sentence in sentences)
            {
                read.ShouldContain(sentence, customMessage: at);
            }
            // Nor is an answer cut: two whose words do not fit side by side stand one above the other.
            read.ShouldNotContain("\u2026", customMessage: at);

            var buttons = answers.Select(answer => frame.Regions.Single(r => r.Result is HitResult.ButtonHit hit && hit.Action == answer).Rect).ToArray();
            var (top, right) = (buttons.Min(static b => b.Y), buttons.Max(static b => b.X + b.Width));
            foreach (var word in words.Where(t => !buttons.Any(b => LiveSessionSentencesTests.Meet(t.Ink, b))))
            {
                (word.Ink.Y + word.Ink.Height).ShouldBeLessThanOrEqualTo(top + 0.5f, $"{at}: '{word.Text}' ends above the answers");
                (word.Ink.X + word.Ink.Width).ShouldBeLessThanOrEqualTo(right + 0.5f, $"{at}: '{word.Text}' ends inside the card");
            }

            Wireframe.Check(frame).ShouldBeEmpty(at);
        }
    }

    /// <summary>A label that holds a code is not a computer's name, so the question stands without it (#2981).</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    [InlineData(3)]
    public void NoWordOfTheOtherSideStandsOnTheQuestion(int? triesLeftOrSecondCode)
    {
        var request = new PendingControlRequestDto { Id = "1", Label = "Tablet-771204", Address = "192.168.100.179" };
        var reply = triesLeftOrSecondCode switch
        {
            null => null,
            2 => new ControlReply("1", "Tablet-771204", null, null, 2),
            _ => new ControlReply("1", "Tablet-771204", "814 207", "grant-1", 3),
        };
        using var renderer = new WireframeRenderer(1600, 900);
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = AppFace.Text };

        renderer.Begin();
        tab.Render(new LiveSessionState { ControlRequest = request, ControlReply = reply }, new RectF32(0f, 0f, renderer.Width, renderer.Height),
            new FakeTimeProviderWrapper(Now));

        var read = string.Join(' ', renderer.Frame.Texts.Select(static t => t.Text));
        read.ShouldContain(reply?.SecondCode ?? "192.168.100.179", customMessage: "the question is drawn");
        read.ShouldNotContain("771204");
        ControlRequestQuestion.OneLine(request, reply, "").ShouldNotContain("771204");
    }

    /// <summary>The equipment tab's notice let a press beside its card through to the rows under it, a device's switch among them. The answers are still pressed.</summary>
    [Theory]
    [MemberData(nameof(Questions))]
    public void APressBesideTheCardReachesNothingUnderIt(string question)
    {
        using var renderer = new WireframeRenderer(1600, 900);
        var (tab, _, answers) = Ask(question, renderer, 1f);

        foreach (var (x, y) in new[] { (4f, 4f), (1500f, 60f), (40f, 450f), (800f, 880f) })
        {
            tab.HitTest(x, y).ShouldBeOfType<HitResult.ButtonHit>().Action.ShouldEndWith("Backdrop", customMessage: $"{question}: at {x}, {y}");
        }
        foreach (var answer in answers)
        {
            var button = renderer.Frame.Regions.Single(r => r.Result is HitResult.ButtonHit hit && hit.Action == answer).Rect;
            tab.HitTest(button.X + button.Width / 2f, button.Y + button.Height / 2f).ShouldBeOfType<HitResult.ButtonHit>().Action.ShouldBe(answer);
        }
    }
}
