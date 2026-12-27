using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Skywatcher;
using Xunit;
using Rig = TianWen.Lib.Tests.LossySkywatcherRig;

namespace TianWen.Lib.Tests;

/// <summary>
/// Two callers at once. What a mount is told takes several commands, and while they go out somebody else lets go of a button, turns tracking off, aborts, or presses the next
/// button. It ends up as if that had been given once the first was out, wherever it comes: the rest of a jog went out behind the release of its button, and the axis ran on with
/// nobody holding it.
/// </summary>
/// <remarks>
/// The newer order is given before each exchange of the older one in turn, on a mount of its own each time (<see cref="LossySkywatcherLink.DoBeforeTheNext"/>), and where it
/// waits, the older one goes on (<see cref="HeldClock"/>), so no thread's luck decides anything. An axis takes two looks to come to a stop.
/// </remarks>
[Collection("Skywatcher")]
public sealed partial class SkywatcherOrderTests(ITestOutputHelper output) : IDisposable
{
    private const double Sidereal = Rig.SiderealDegPerSec;

    /// <summary>A speed that needs the high-speed mode, and so a stop of the axis before it, in degrees per second.</summary>
    private const double Fast = 2.0;

    private readonly TempFolders _temp = new();
    private DirectoryInfo? _folder;

    public void Dispose() => _temp.Dispose();

    private delegate ValueTask Order(Rig rig, CancellationToken cancellationToken);

    private static Order MoveRa(double degPerSec) => (rig, ct) => rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, degPerSec, ct);

    private static Order MoveDec(double degPerSec) => (rig, ct) => rig.Mount.MoveAxisAsync(TelescopeAxis.Seconary, degPerSec, ct);

    private static Order Tracking(bool isOn) => (rig, ct) => rig.Mount.SetTrackingAsync(isOn, ct);

    private const double GotoDec = 10;

    private static async ValueTask GotoAsync(Rig rig, CancellationToken cancellationToken)
        => await rig.Mount.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(cancellationToken) - 1), GotoDec, cancellationToken);

    private static async ValueTask PollAsync(Rig rig, CancellationToken cancellationToken) => await rig.Mount.IsSlewingAsync(cancellationToken);

    /// <summary>Everything that starts an axis or stops one.</summary>
    private static readonly Dictionary<string, Order> Orders = new()
    {
        ["a fast jog in RA"] = MoveRa(Fast),
        ["a jog back in RA"] = MoveRa(-8 * Sidereal),
        ["a slow jog in RA"] = MoveRa(Sidereal),
        ["RA let go of"] = MoveRa(0),
        ["a jog in Dec"] = MoveDec(Fast),
        ["Dec let go of"] = MoveDec(0),
        ["tracking on"] = Tracking(true),
        ["tracking off"] = Tracking(false),
        ["an abort"] = static (rig, ct) => rig.Mount.AbortSlewAsync(ct),
        ["a goto"] = GotoAsync,
        ["a flip"] = static (rig, ct) => rig.Mount.SetSideOfPierAsync(PointingState.ThroughThePole, ct),
        ["a park"] = static (rig, ct) => rig.Mount.ParkAsync(ct),
        ["going home"] = static (rig, ct) => rig.Mount.FindHomeAsync(ct),
        ["a sync"] = static (rig, ct) => rig.Mount.SyncRaDecAsync(3, 41, ct),
        ["a poll"] = PollAsync,
        ["unparking"] = static (rig, ct) => rig.Mount.UnparkAsync(ct),
    };

    /// <summary>A goto whose axes have come to their ends, which nobody has looked at yet: the next look corrects it, and the last one has the mount track again.</summary>
    private static async ValueTask GotoThatIsThereAsync(Rig rig, CancellationToken cancellationToken)
    {
        await GotoAsync(rig, cancellationToken);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
    }

    /// <summary>One that has been corrected: once, and it is where it should be, or as often as it may be. The next look has the mount track either way.</summary>
    private static Order GotoThatIsCorrected(int corrections, TimeSpan each) => async (rig, ct) =>
    {
        await GotoThatIsThereAsync(rig, ct);
        for (var correction = 1; correction <= corrections; correction++)
        {
            await PollAsync(rig, ct);
            rig.Board.RaMotion.Running.ShouldBeTrue("premise: it is corrected");
            rig.Clock.Advance(each);
        }
    };

    /// <summary>One that something stopped in RA half way.</summary>
    private static async ValueTask ParkThatFellShortAsync(Rig rig, CancellationToken cancellationToken)
    {
        await rig.Mount.ParkAsync(cancellationToken);
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        await rig.Mount.SetTrackingAsync(false, cancellationToken);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
    }

    /// <summary>One that stands, and is set to do a guide pulse in Dec as a short goto.</summary>
    private const string PulsesByGoto = "stands and pulses Dec by a goto";

    /// <summary>What the mount was told before either order.</summary>
    private static readonly Dictionary<string, (bool IsTracking, Order? Before)> Mounts = new()
    {
        ["stands"] = (false, null),
        [PulsesByGoto] = (false, null),
        ["tracks"] = (true, null),
        ["RA held"] = (false, MoveRa(Fast)),
        ["RA held slowly"] = (false, MoveRa(Sidereal)), // which a board does not tell from tracking
        ["RA held over tracking"] = (true, MoveRa(Fast)),
        ["RA held slowly over tracking"] = (true, MoveRa(Sidereal)),
        ["Dec held"] = (true, MoveDec(Fast)),
        ["tracking just turned off"] = (true, Tracking(false)),
        ["on its way"] = (true, GotoAsync),
        ["at the end of a goto"] = (true, GotoThatIsThereAsync),
        ["at its target"] = (true, GotoThatIsCorrected(1, TimeSpan.FromSeconds(2))), // any later, and it is corrected again
        ["at the end of its corrections"] = (true, GotoThatIsCorrected(2, TimeSpan.FromMinutes(1))),
        ["on its way to its park"] = (true, static (rig, ct) => rig.Mount.ParkAsync(ct)),
        ["short of its park"] = (true, ParkThatFellShortAsync),
        ["parked"] = (true, static async (rig, ct) =>
        {
            await rig.Mount.ParkAsync(ct);
            await ArriveAsync(rig, ct);
        }),
    };

    private static async Task ArriveAsync(Rig rig, CancellationToken cancellationToken)
    {
        for (var second = 0; await rig.Mount.IsSlewingAsync(cancellationToken); second++)
        {
            second.ShouldBeLessThan(600, "it slews for ever");
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>
    /// What a mount comes to: how its axes turn once it does not slew any more, before and after both buttons are let go of, and where that is: parked, at home with one axis or both,
    /// or at the target of a goto.
    /// </summary>
    private static async Task<string> OutcomeAsync(Rig rig, CancellationToken cancellationToken)
    {
        rig.Link.Watch();
        await ArriveAsync(rig, cancellationToken);
        var held = await TurnsAsync();
        // Whoever holds a button lets go of it some time.
        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, cancellationToken);
        await rig.Mount.MoveAxisAsync(TelescopeAxis.Seconary, 0, cancellationToken);
        await ArriveAsync(rig, cancellationToken);
        var letGoOf = await TurnsAsync();
        var isAtTarget = Math.Abs(await rig.Mount.GetDeclinationAsync(cancellationToken) - GotoDec) < 0.1;
        return $"{held}, then {letGoOf}{(await rig.Mount.AtParkAsync(cancellationToken), rig.Board.Steps) switch
        {
            (true, _) => ", parked",
            (_, (0, 0)) => ", at home",
            (_, (0, _)) => ", RA at home",
            (_, (_, 0)) => ", Dec at home",
            _ => isAtTarget ? ", at its target" : "",
        }}";

        async Task<string> TurnsAsync()
        {
            var (ra, dec) = await rig.DegPerSecAsync(cancellationToken);
            return $"RA {Times(ra)}, Dec {Times(dec)}";
        }

        // In multiples of sidereal, of which a step more or less in a second is one per cent, or in degrees per second.
        static string Times(double degPerSec) => Math.Abs(degPerSec) > 1 ? $"{degPerSec:F1} deg/s" : Math.Round(degPerSec / Sidereal, 1) is var times and not 0 ? $"{times}x" : "stands";
    }

    /// <param name="looksUntilItStands">See <see cref="LossySkywatcherLink.LooksUntilItStands"/>.</param>
    private async Task<Rig> MountAsync(string mount, CancellationToken cancellationToken, int looksUntilItStands = 2)
    {
        var (isTracking, before) = Mounts[mount];
        var rig = await Rig.ConnectAsync(output, _folder ??= _temp.Create("orders"), isTracking, cancellationToken, mount is PulsesByGoto ? "&decPulseGoto=true" : "");
        rig.Link.LooksUntilItStands = looksUntilItStands;
        if (before is not null)
        {
            await before(rig, cancellationToken);
        }
        return rig;
    }

    /// <summary>The older orders, on which mount, and the first command of which kind is lost and sent again, if any.</summary>
    public static TheoryData<string, string, char?> OlderOrders => new()
    {
        { "tracks", "a fast jog in RA", null },
        { "tracks", "a fast jog in RA", 'J' },
        { "tracks", "a jog back in RA", null },
        { "tracks", "a slow jog in RA", null },
        { "tracks", "a jog in Dec", 'J' },
        { "tracks", "tracking off", 'K' },
        { "tracks", "an abort", 'L' },
        { "tracks", "a goto", null },
        { "tracks", "a flip", null },
        { "tracks", "a park", null },
        { "tracks", "a sync", null },
        { "stands", "a fast jog in RA", null },
        { "stands", "tracking on", null },
        { "stands", "tracking on", 'J' },
        { "RA held", "RA let go of", 'K' },
        { "RA held", "a sync", null },
        { "RA held slowly", "tracking on", null },
        { "RA held over tracking", "RA let go of", null },
        { "RA held over tracking", "RA let go of", 'J' },
        { "RA held over tracking", "a goto", null },
        { "RA held over tracking", "a sync", null },
        { "Dec held", "Dec let go of", 'K' },
        { "tracking just turned off", "a fast jog in RA", null },
        { "tracking just turned off", "tracking on", null },
        { "tracking just turned off", "a sync", null },
        { "at the end of a goto", "a fast jog in RA", null },
        { "at the end of a goto", "a jog in Dec", null },
        { "at the end of a goto", "a jog in Dec", 'K' },
        { "at the end of its corrections", "tracking off", 'K' },
        { "on its way to its park", "a jog in Dec", null },
        { "on its way to its park", "tracking on", null },
        { "on its way to its park", "unparking", null },
        { "short of its park", "a sync", null },
    };

    [Theory(Timeout = 60_000)]
    [MemberData(nameof(OlderOrders))]
    public async Task AnOrderEndsUpAsIfTheOneBeforeWereOut(string mount, string older, char? isLost)
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var newer in Orders.Keys)
        {
            var oneAfterTheOther = await MountAsync(mount, ct);
            await Orders[older](oneAfterTheOther, ct);
            await Orders[newer](oneAfterTheOther, ct);
            var expected = await OutcomeAsync(oneAfterTheOther, ct);

            await AtEachPlaceAsync(mount, Orders[older], isLost, Orders[newer], async rig => await OutcomeAsync(rig, ct) is var outcome && outcome != expected
                ? $"{outcome}, and not: {expected}, with {newer} given"
                : null, ct);
        }
    }

    /// <summary>What the two come to, which the test above takes from the driver.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData("tracks", "a fast jog in RA", "RA let go of", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "a fast jog in RA", "a slow jog in RA", "RA 2x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "a fast jog in RA", "a jog back in RA", "RA -7x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "a fast jog in RA", "tracking on", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "a fast jog in RA", "tracking off", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("tracks", "a fast jog in RA", "a sync", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "a fast jog in RA", "an abort", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("tracks", "a fast jog in RA", "a goto", "RA 1x, Dec stands, then RA 1x, Dec stands, at its target")]
    [InlineData("tracks", "a fast jog in RA", "a park", "RA stands, Dec stands, then RA stands, Dec stands, parked")]
    [InlineData("tracks", "a jog in Dec", "a fast jog in RA", "RA 2.0 deg/s, Dec 2.0 deg/s, then RA 1x, Dec stands")]
    [InlineData("tracks", "tracking off", "a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA stands, Dec stands")]
    [InlineData("tracks", "tracking off", "tracking on", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "an abort", "a jog in Dec", "RA stands, Dec 2.0 deg/s, then RA stands, Dec stands")]
    [InlineData("tracks", "an abort", "a sync", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("stands", "a fast jog in RA", "RA let go of", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("stands", "tracking on", "a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA 1x, Dec stands")]
    [InlineData("stands", "tracking on", "RA let go of", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "a goto", "a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "a goto", "a jog in Dec", "RA 1x, Dec 2.0 deg/s, then RA 1x, Dec stands")]
    [InlineData("tracks", "a goto", "tracking on", "RA 1x, Dec stands, then RA 1x, Dec stands, at its target")]
    [InlineData("at the end of a goto", "a jog in Dec", "tracking off", "RA stands, Dec 2.0 deg/s, then RA stands, Dec stands")]
    [InlineData("parked", "going home", "Dec let go of", "RA stands, Dec stands, then RA stands, Dec stands, parked")]
    [InlineData("tracks", "a park", "unparking", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("parked", "unparking", "a poll", "RA stands, Dec stands, then RA stands, Dec stands, at home")]
    [InlineData("tracks", "a park", "a jog in Dec", "RA stands, Dec 2.0 deg/s, then RA stands, Dec stands")]
    [InlineData("tracks", "a park", "a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA stands, Dec stands")]
    [InlineData("tracks", "a park", "tracking on", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "a sync", "a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA 1x, Dec stands")]
    [InlineData("tracks", "a sync", "a park", "RA stands, Dec stands, then RA stands, Dec stands, parked")]
    [InlineData("tracks", "a goto", "an abort", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("tracks", "a goto", "a park", "RA stands, Dec stands, then RA stands, Dec stands, parked")]
    [InlineData("tracks", "a goto", "going home", "RA stands, Dec stands, then RA stands, Dec stands, at home")]
    [InlineData("at the end of a goto", "a park", "a poll", "RA stands, Dec stands, then RA stands, Dec stands, parked")]
    [InlineData("on its way to its park", "a jog in Dec", "Dec let go of", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("tracks", "going home", "a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA stands, Dec stands, Dec at home")]
    [InlineData("at the end of its corrections", "a fast jog in RA", "a poll", "RA 2.0 deg/s, Dec stands, then RA 1x, Dec stands, at its target")]
    [InlineData("at the end of its corrections", "a poll", "a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA 1x, Dec stands, at its target")]
    public async Task TwoOrdersOneAfterTheOther(string mount, string first, string second, string outcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync(mount, ct);
        await Orders[first](rig, ct);
        await Orders[second](rig, ct);

        (await OutcomeAsync(rig, ct)).ShouldBe(outcome);
    }

    /// <summary>A poll that corrects a goto, has the mount track after it, or sends it on to its park. It is nobody's order, so it may as well have come after the other one.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("at the end of a goto")]
    [InlineData("at its target")]
    [InlineData("at the end of its corrections")]
    [InlineData("short of its park")]
    public async Task APollThatSendsAMountOnGivesWay(string mount)
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var newer in Orders.Keys)
        {
            var expected = new HashSet<string>();
            foreach (var isPollFirst in (bool[])[true, false])
            {
                var oneAfterTheOther = await MountAsync(mount, ct);
                await (isPollFirst ? PollAsync(oneAfterTheOther, ct) : Orders[newer](oneAfterTheOther, ct));
                await (isPollFirst ? Orders[newer](oneAfterTheOther, ct) : PollAsync(oneAfterTheOther, ct));
                expected.Add(await OutcomeAsync(oneAfterTheOther, ct));
            }

            await AtEachPlaceAsync(mount, PollAsync, isLost: null, Orders[newer], async rig => await OutcomeAsync(rig, ct) is var outcome && !expected.Contains(outcome)
                ? $"{outcome}, and not: {string.Join(" nor: ", expected)}, with {newer} given"
                : null, ct);
        }
    }

    /// <summary>
    /// A start waits for its turn, and where its caller gives up on it meanwhile, it leaves no trace: the older order goes on. It had ended that as it was given, with nothing in its
    /// place: after a sync, a mount that tracked stood, and RA ran on at the speed of a button that somebody had let go of.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [MemberData(nameof(OlderOrders))]
    public async Task AStartThatIsGivenUpOnBeforeItsTurnLeavesNoTrace(string mount, string older, char? isLost)
    {
        var ct = TestContext.Current.CancellationToken;
        var alone = await MountAsync(mount, ct);
        await Orders[older](alone, ct);
        var expected = await OutcomeAsync(alone, ct);
        foreach (var newer in WaitForTheirTurn)
        {
            var (hasWaited, placesItWaitedAt) = (false, 0);
            await AtEachPlaceAsync(mount, Orders[older], isLost, async (rig, ct) =>
            {
                using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var before = rig.Link.Sent.Count;
                var isOut = Orders[newer](rig, caller.Token).AsTask();
                hasWaited = !isOut.IsCompleted && rig.Link.Sent.Skip(before).All(IsQuestion);
                await caller.CancelAsync();
                var failure = await Record.ExceptionAsync(() => isOut);
                if (hasWaited)
                {
                    failure.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
                }
            }, async rig =>
            {
                if (!hasWaited)
                {
                    return null; // the older one had not begun, and let this one of its axis go first
                }
                placesItWaitedAt++;
                return await OutcomeAsync(rig, ct) is var outcome && outcome != expected ? $"{outcome}, and not: {expected}, with {newer} given up on" : null;
            }, ct, isAwaited: true);
            placesItWaitedAt.ShouldBeGreaterThan(0, $"premise: {newer} waits for its turn");
        }
    }

    /// <summary>
    /// While a start waits for its turn, something else may be given. That is the newer of the two, however late the other one begins, and is not ended by it: an unpark that had waited
    /// ended the goto behind it.
    /// </summary>
    /// <param name="first">What has its turn meanwhile.</param>
    [Theory(Timeout = 60_000)]
    [InlineData("short of its park", "a poll")]
    [InlineData("tracks", "a park")]
    [InlineData("tracks", "a goto")]
    public async Task AStartThatHasWaitedEndsNothingNewer(string mount, string first)
    {
        var ct = TestContext.Current.CancellationToken;
        var wrongs = new List<string>();
        foreach (var second in WaitForTheirTurn)
        {
            foreach (var third in WaitForTheirTurn)
            {
                if (second.Contains(" jog ", StringComparison.Ordinal) && third.Contains(" jog ", StringComparison.Ordinal) && second[^3..] == third[^3..])
                {
                    continue; // it lets the newer one of its axis go first (AMoveLetsANewerOneOfItsAxisGoFirst)
                }

                var oneAfterTheOther = await MountAsync(mount, ct, looksUntilItStands: 0);
                foreach (var order in (string[])[first, second, third])
                {
                    await Orders[order](oneAfterTheOther, ct);
                }
                var expected = await OutcomeAsync(oneAfterTheOther, ct);

                var rig = await MountAsync(mount, ct, looksUntilItStands: 0); // so that nobody waits for an axis, but for a turn
                var (isFirstOver, isSecondOver) = (new TaskCompletionSource(), new TaskCompletionSource());
                var (isSecondGiven, theSecond, theThird) = (false, Task.CompletedTask, Task.CompletedTask);
                rig.Link.Watch();
                rig.Link.BeforeEach = () =>
                {
                    if (!isSecondGiven && !rig.Link.Sent.All(IsQuestion)) // the first one has begun
                    {
                        isSecondGiven = true;
                        theSecond = GiveAsync(second, isFirstOver.Task, asItWaits: () => theThird = GiveAsync(third, isSecondOver.Task));
                    }
                    return Task.CompletedTask;
                };

                await Orders[first](rig, ct);
                rig.Link.BeforeEach = null;
                (theSecond.IsCompleted, theThird.IsCompleted).ShouldBe((false, false), $"premise: {second} waits, and {third} behind it");
                isFirstOver.SetResult();
                var failure = await Record.ExceptionAsync(() => theSecond);
                isSecondOver.SetResult();
                failure ??= await Record.ExceptionAsync(() => theThird);

                var actual = failure?.Message ?? await OutcomeAsync(rig, ct);
                if (WithoutOneAxisAtHome(actual) != WithoutOneAxisAtHome(expected))
                {
                    wrongs.Add($"{second}, then {third}: {actual}, and not: {expected}");
                }

                // Whether an axis has left home by the time that its slew is ended is a matter of milliseconds.
                static string WithoutOneAxisAtHome(string outcome)
                    => outcome.Replace(", RA at home", "", StringComparison.Ordinal).Replace(", Dec at home", "", StringComparison.Ordinal);

                // Its first wait is for its turn, and lasts until what is before it is over.
                async Task GiveAsync(string order, Task isItsTurn, Action? asItWaits = null)
                {
                    rig.Waits.BeforeEach = () =>
                    {
                        rig.Waits.BeforeEach = null;
                        asItWaits?.Invoke();
                        rig.Waits.HoldTheNextWait(isItsTurn);
                        return Task.CompletedTask;
                    };
                    await Orders[order](rig, ct);
                }
            }
        }

        wrongs.ShouldBeEmpty();
    }

    /// <summary>Nor does one that is given up on while it asks the board what it goes by: it ends what is older with its first command.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("tracks")]
    [InlineData("RA held")]
    [InlineData("RA held over tracking")]
    [InlineData("Dec held")]
    [InlineData("tracking just turned off")]
    [InlineData("at the end of a goto")]
    [InlineData("on its way to its park")]
    [InlineData("parked")]
    public async Task AStartThatIsGivenUpOnAtItsQuestionsLeavesNoTrace(string mount)
    {
        var ct = TestContext.Current.CancellationToken;
        var expected = await OutcomeAsync(await MountAsync(mount, ct), ct);
        var wrongs = new List<string>();
        foreach (var start in Starts)
        {
            for (var place = 0; ; place++)
            {
                var rig = await MountAsync(mount, ct);
                await GiveUpAtAsync(rig, place, LinkFault.None, Orders[start], ct);
                var sent = rig.Link.Sent.ToArray();
                if (sent.Length <= place || !sent[..(place + 1)].All(IsQuestion))
                {
                    place.ShouldBeGreaterThan(0, $"premise: {start} asks something first, and not: {string.Join(' ', sent)}");
                    break; // it had begun by then, or it asked no more and had nothing to do
                }
                if (Array.Find(sent, static sent => !IsQuestion(sent)) is { } command)
                {
                    wrongs.Add($"{start}, given up on behind {string.Join(' ', sent[..(place + 1)])}, sends {command}");
                }
                else if (await OutcomeAsync(rig, ct) is var outcome && outcome != expected)
                {
                    wrongs.Add($"{start}, given up on behind {string.Join(' ', sent)}: {outcome}, and not: {expected}");
                }
            }
        }

        wrongs.ShouldBeEmpty();
    }

    /// <summary>A poll is nobody's order. One that is given up on, wherever it is, leaves the rest to the next.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("at the end of a goto")]
    [InlineData("at its target")]
    [InlineData("at the end of its corrections")]
    [InlineData("on its way to its park")]
    [InlineData("short of its park")]
    public async Task APollThatIsGivenUpOnLeavesTheRestToTheNext(string mount)
    {
        var ct = TestContext.Current.CancellationToken;
        var expected = await OutcomeAsync(await MountAsync(mount, ct), ct);
        var wrongs = new List<string>();
        for (var place = 0; ; place++)
        {
            var rig = await MountAsync(mount, ct);
            await GiveUpAtAsync(rig, place, LinkFault.None, PollAsync, ct);
            if (rig.Link.Sent.Count <= place)
            {
                break; // it was all out before that place
            }
            var at = rig.Link.Sent[place];
            if (await OutcomeAsync(rig, ct) is var outcome && outcome != expected)
            {
                wrongs.Add($"behind {at}, the {place + 1}. exchange: {outcome}, and not: {expected}");
            }
        }

        wrongs.ShouldBeEmpty();
    }

    /// <summary>A goto may be corrected twice, however often the one before it was.</summary>
    [Fact(Timeout = 30_000)]
    public async Task EachGotoHasCorrectionsOfItsOwn()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        foreach (var goTo in (string[])["the first goto", "the second goto"])
        {
            await GotoThatIsThereAsync(rig, ct);
            foreach (var isCorrected in (bool[])[true, true, false])
            {
                (await rig.Mount.IsSlewingAsync(ct)).ShouldBe(isCorrected, goTo);
                rig.Clock.Advance(TimeSpan.FromMinutes(1));
            }
        }
    }

    /// <summary>What sets an axis going, or needs both to stand.</summary>
    private static readonly string[] Starts = ["a fast jog in RA", "a jog back in RA", "a jog in Dec", "tracking on", "a goto", "a flip", "a park", "going home", "a sync"];

    /// <summary>What waits for its turn. Unparking stops a mount that is on its way to its park, and tells any other nothing.</summary>
    private static readonly string[] WaitForTheirTurn = [.. Starts, "unparking"];

    private static bool IsQuestion(string sent) => sent[1] is 'f' or 'g' or 'i' or 'j';

    /// <summary>A button whose speed changes quickly: the axis does not go through every speed that is out of date by the time it has its turn.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMoveLetsANewerOneOfItsAxisGoFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        var (decIsOut, newestIsOut) = (new TaskCompletionSource(), new TaskCompletionSource());
        var (overtaken, newest) = (Task.CompletedTask, Task.CompletedTask);
        rig.Link.DoBeforeTheNext(() =>
        {
            rig.Waits.HoldTheNextWait(newestIsOut.Task);
            overtaken = rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, Sidereal, ct).AsTask();
            rig.Waits.HoldTheNextWait(decIsOut.Task);
            newest = rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 2 * Sidereal, ct).AsTask();
            return Task.CompletedTask;
        });
        await rig.Mount.MoveAxisAsync(TelescopeAxis.Seconary, Fast, ct);
        var (before, since) = (rig.Link.Sent.Count, rig.Clock.GetUtcNow());

        decIsOut.SetResult();
        await newest;
        var waited = rig.Clock.GetUtcNow() - since;
        newestIsOut.SetResult();
        await overtaken;

        waited.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        rig.Link.Sent.Skip(before).Count(static sent => sent.StartsWith(":I1", StringComparison.Ordinal)).ShouldBe(1);
        (await rig.DegPerSecAsync(ct)).Ra.ShouldBe(3 * Sidereal, 0.01 * Sidereal);
    }

    /// <summary>An abort waits for nobody: nothing more goes out of what it ends.</summary>
    [Fact(Timeout = 60_000)]
    public async Task NothingMoreGoesOutBehindAnAbort()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var (mount, older) in ((string, string)[])
        [
            ("tracks", "a fast jog in RA"), ("Dec held", "a jog in Dec"), ("stands", "tracking on"), ("tracks", "a goto"), ("tracks", "a park"), ("tracks", "going home"),
            ("at the end of a goto", "a poll"), ("short of its park", "a poll"), ("stands", "a guide pulse in RA"), ("tracks", "a guide pulse in Dec"),
        ])
        {
            var given = 0;
            var behind = Array.Empty<string>();
            await AtEachPlaceAsync(mount, async (rig, ct) =>
            {
                try
                {
                    await (older switch
                    {
                        "a guide pulse in RA" => Pulse(GuideDirection.West),
                        "a guide pulse in Dec" => Pulse(GuideDirection.North),
                        _ => Orders[older],
                    })(rig, ct);
                }
                finally
                {
                    behind = [.. rig.Link.Sent.Skip(given).Where(static sent => !IsQuestion(sent))];
                }
            }, isLost: null, async (rig, ct) =>
            {
                await rig.Mount.AbortSlewAsync(ct);
                given = rig.Link.Sent.Count;
            }, _ => Task.FromResult(behind.Length > 0 ? $"{string.Join(' ', behind)} of {older}" : null), ct);
        }
    }

    /// <summary>
    /// A button ends a slew: it went on to where it was sent, and took the axis back from under the finger. Both axes stop, since a park and a going home had the one without a button
    /// go on. The button may only be tapped, and the press be over before it has had its turn. Tracking that is turned on ends a park and a going home, too, and unparking a park.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("a goto", "a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA 1x, Dec stands")]
    [InlineData("a goto", "a jog in Dec", "RA 1x, Dec 2.0 deg/s, then RA 1x, Dec stands")]
    [InlineData("a goto", "a tap in RA", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("a goto", "a tap in Dec", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("a park", "a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA stands, Dec stands")]
    [InlineData("a park", "a jog in Dec", "RA stands, Dec 2.0 deg/s, then RA stands, Dec stands")]
    [InlineData("a park", "a tap in RA", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("a park", "a tap in Dec", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("a park", "tracking on", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("a park", "unparking", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("going home", "a jog in Dec", "RA stands, Dec 2.0 deg/s, then RA stands, Dec stands")]
    [InlineData("going home", "a tap in RA", "RA stands, Dec stands, then RA stands, Dec stands")]
    [InlineData("going home", "tracking on", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    public async Task AButtonEndsASlew(string slew, string button, string outcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var (press, release) = button switch
        {
            "a tap in RA" => (MoveRa(Fast), MoveRa(0)),
            "a tap in Dec" => (MoveDec(Fast), MoveDec(0)),
            _ => (Orders[button], (Order?)null),
        };
        var wrongs = new List<string>();
        var places = 0;
        await Task.Run(() =>
        {
            using var thread = new OneThread();
            for (; ; places++)
            {
                var (isHome, isRaHome) = (false, false);
                var (actual, made, trace) = TakeTurns(thread, "tracks", looks: 2, async (rig, ct) =>
                {
                    try
                    {
                        await Orders[slew](rig, ct);
                    }
                    catch (InvalidOperationException ex) when (ex.Message.EndsWith("was aborted", StringComparison.Ordinal))
                    {
                        return; // as going home says to whoever waits for it
                    }
                    isHome = slew is "going home"; // the others are on their way
                    rig.Clock.Advance(TimeSpan.FromSeconds(1));
                    await PollAsync(rig, ct);
                }, async (rig, ct) =>
                {
                    isHome = rig.Board.Steps is (0, 0); // and going home has not looked yet
                    isRaHome = rig.Board.Steps.Ra is 0; // which has the shorter way
                    await press(rig, ct);
                }, NothingIsLost, isStoppedBeforeAnswers: false, turns: 1, (_, step, _) => step < places, ct, release);
                if (made is 0)
                {
                    break; // it was over before that place
                }
                if (!isHome && actual != (isRaHome && outcome.StartsWith("RA stands", StringComparison.Ordinal) ? $"{outcome}, RA at home" : outcome))
                {
                    wrongs.Add($"{actual}: {trace}");
                }
            }
        }, ct);

        places.ShouldBeGreaterThan(20, "premise");
        wrongs.Take(5).ShouldBeEmpty($"at {wrongs.Count} of {places} places, the slew's commands, and in brackets those of the button");
    }

    /// <summary>Unparking says nothing to a mount that is parked, nor to one that is not: that tracks on.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("parked")]
    [InlineData("tracks")]
    public async Task UnparkingTellsAMountNothing(string mount)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync(mount, ct);
        rig.Link.Watch();

        await rig.Mount.UnparkAsync(ct);

        rig.Link.Sent.ShouldBeEmpty();
        (await rig.Mount.AtParkAsync(ct)).ShouldBeFalse();
    }

    /// <summary>
    /// Whoever has the mount slew may give up on that, too. Before its first command that leaves no trace. From then on both axes stop, or they would slew on with nobody who knows
    /// of it.
    /// </summary>
    /// <param name="exchanges">How many it takes at least.</param>
    [Theory(Timeout = 60_000)]
    [InlineData("a goto", 15)]
    [InlineData("a flip", 15)]
    [InlineData("a park", 15)]
    [InlineData("going home", 100)]
    public async Task ASlewThatIsGivenUpOnIsOver(string slew, int exchanges)
    {
        var ct = TestContext.Current.CancellationToken;
        var untouched = await OutcomeAsync(await MountAsync("tracks", ct), ct);
        var wrongs = new List<string>();
        var places = 0;
        for (; ; places++)
        {
            var rig = await MountAsync("tracks", ct);
            var failure = await GiveUpAtAsync(rig, places, LinkFault.None, Orders[slew], ct);
            if (failure is null)
            {
                break; // it was over before that place
            }
            var stoodAt = rig.Board.Steps;
            var expected = rig.Link.Sent.All(IsQuestion) ? untouched
                : $"RA stands, Dec stands, then RA stands, Dec stands{(stoodAt is (0, 0) ? ", at home" : stoodAt is (0, _) ? ", RA at home" : "")}";
            var outcome = await OutcomeAsync(rig, ct);
            if (failure is not OperationCanceledException || outcome != expected || (expected != untouched && rig.Board.Steps != stoodAt))
            {
                wrongs.Add($"exchange {places}: {outcome} at {rig.Board.Steps}, and not: {expected} at {stoodAt}; it says {failure.GetType().Name}");
            }
        }

        places.ShouldBeGreaterThan(exchanges, "it was given up on at each of them");
        wrongs.Take(5).ShouldBeEmpty($"at {wrongs.Count} of {places} places");
    }

    /// <summary>
    /// Something newer may be setting out as the way home is given up on. That has the mount then, and is told no stop by the one that went home. Where it fails before it has begun, the
    /// way home ends after all.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("a jog in Dec", "RA stands, Dec 2.0 deg/s, then RA stands, Dec stands")]
    [InlineData("a goto", "RA 1x, Dec stands, then RA 1x, Dec stands, at its target")]
    [InlineData("tracking on", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    public async Task AWayHomeThatIsGivenUpOnLeavesTheMountToWhatIsNewer(string newer, string outcome)
    {
        var ct = TestContext.Current.CancellationToken;
        await Task.Run(() =>
        {
            using var thread = new OneThread();
            for (var steps = 0; steps < 5; steps++)
            {
                foreach (var isLost in new[] { false, true })
                {
                    using var caller = new CancellationTokenSource();
                    // It has set out, the other one makes its first steps, and then it hears that it is given up on, and goes on at once.
                    var (actual, _, trace) = TakeTurns(thread, "tracks", looks: 2, (rig, _) => rig.Mount.FindHomeAsync(caller.Token), Orders[newer],
                        (isNewer, _) => isNewer && isLost ? LinkFault.CommandLost : LinkFault.None, isStoppedBeforeAnswers: false, turns: 3, (turn, step, last) =>
                        {
                            if (turn is 2)
                            {
                                caller.Cancel();
                            }
                            return turn is 0 ? last is not ":J2" : step < (turn is 1 ? steps : 4);
                        }, ct);

                    var when = $"given up on after {steps} steps of the other: {trace}";
                    var stops = trace.Split(' ').Count(static command => command is ":K1" or ":K2");
                    if (isLost)
                    {
                        actual.ShouldStartWith("RA stands, Dec stands, then RA stands, Dec stands", customMessage: when);
                        stops.ShouldBe(4, $"those that it began with, and those of its end, {when}");
                    }
                    else
                    {
                        actual.ShouldStartWith(outcome, customMessage: when);
                        stops.ShouldBe(2, $"those that it began with, {when}");
                    }
                }
            }
        }, ct);
    }

    /// <summary>An abort ends the way home for whoever looks next, though the one who waits for that has not noticed yet.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatWasStoppedOnItsWayHomeDoesNotSlew()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct, looksUntilItStands: 0);
        rig.Link.Watch();
        bool? slews = null;
        rig.Waits.BeforeEach = async () =>
        {
            if (slews is null && rig.Link.Sent.Any(static sent => sent.StartsWith(":J2", StringComparison.Ordinal)))
            {
                slews = await rig.Mount.IsSlewingAsync(ct);
                slews.ShouldBe(true, "premise");
                await rig.Mount.AbortSlewAsync(ct);
                slews = await rig.Mount.IsSlewingAsync(ct);
            }
        };

        (await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Mount.FindHomeAsync(ct))).Message.ShouldEndWith("was aborted");

        slews.ShouldBe(false);
    }

    /// <summary>A mount that is sent home twice goes there for the newer of the two, whatever becomes of the older. A button ends that still, and stops both axes.</summary>
    [Fact(Timeout = 30_000)]
    public async Task TheEndOfAWayHomeLeavesANewerOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct, looksUntilItStands: 0); // so that nobody waits before the mount is on its way
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var isOver = new TaskCompletionSource();
        rig.Waits.HoldTheNextWait(isOver.Task);
        var older = rig.Mount.FindHomeAsync(caller.Token).AsTask();
        rig.Waits.HoldTheNextWait(isOver.Task);
        var newer = rig.Mount.FindHomeAsync(ct).AsTask();

        await caller.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(older);
        await rig.Mount.MoveAxisAsync(TelescopeAxis.Seconary, Fast, ct);

        (await OutcomeAsync(rig, ct)).ShouldBe("RA stands, Dec 2.0 deg/s, then RA stands, Dec stands");
        isOver.SetResult();
        (await Should.ThrowAsync<InvalidOperationException>(newer)).Message.ShouldEndWith("was aborted");
    }

    /// <summary>
    /// A poll that goes on with a park lets whoever waits go first. A park that is asked for sets out all the same: the one that waits may give up on that, and nobody else would have
    /// the mount set out where none polls it.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AParkSetsOutThoughSomebodyWaitsBehindIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waits = Task.CompletedTask;
        rig.Link.Watch();
        rig.Link.DoBeforeTheNext(() =>
        {
            rig.Waits.HoldTheNextWait(new TaskCompletionSource().Task); // for its turn, until it is given up on
            waits = rig.Mount.SetTrackingAsync(true, caller.Token).AsTask();
            return Task.CompletedTask;
        });

        await rig.Mount.ParkAsync(ct);

        rig.Link.Sent.Where(static sent => sent[1] is 'J').ShouldBe([":J1", ":J2"]);
        waits.IsCompleted.ShouldBeFalse("premise");
        await caller.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(waits);
        (await OutcomeAsync(rig, ct)).ShouldEndWith(", parked");
    }

    /// <summary>
    /// A mount that goes home slews until it is there: also where its axes stand, before they set out and once they have come to their ends, and though a guide pulse is in flight that
    /// began before. Whoever waits for the end of the slew took it to be over.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMountSlewsUntilItIsHome(bool isPulseInFlight)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        var isPulseOver = new TaskCompletionSource();
        if (isPulseInFlight)
        {
            rig.Waits.HoldTheNextWait(isPulseOver.Task);
            await rig.Mount.StartPulseGuideAsync(GuideDirection.North, TimeSpan.FromSeconds(5), ct);
        }
        rig.Link.Watch();
        var wrongs = new List<string>();
        var (isPolled, polls) = (false, 0);
        rig.Link.BeforeEach = async () =>
        {
            if (isPolled || rig.Link.Sent.All(IsQuestion))
            {
                return; // it is the poll that asks, or going home has not begun
            }
            isPolled = true;
            var behind = $"{string.Join(' ', rig.Link.Sent.TakeLast(3))}, the {++polls}. poll";
            if (!await rig.Mount.IsSlewingAsync(ct))
            {
                wrongs.Add(behind);
            }
            isPolled = false;
        };

        await rig.Mount.FindHomeAsync(ct);

        rig.Link.BeforeEach = null;
        polls.ShouldBeGreaterThan(20, "premise");
        wrongs.ShouldBeEmpty("it did not slew behind these");
        (await rig.Mount.IsPulseGuidingAsync(ct)).ShouldBe(isPulseInFlight, "premise");
        (await rig.Mount.IsSlewingAsync(ct)).ShouldBeFalse();
        rig.Board.Steps.ShouldBe((0, 0));
        isPulseOver.SetResult();
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }
    }

    /// <summary>
    /// A guide pulse on a mount that does not track had the driver deny that it tracks until the time of the pulse was up, also where tracking was turned on meanwhile. A sync had RA
    /// stand after that, and so had a button that was let go of.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("a sync", "RA 1x, Dec stands, then RA 1x, Dec stands")]
    [InlineData("a fast jog in RA", "RA 2.0 deg/s, Dec stands, then RA 1x, Dec stands")]
    public async Task TrackingTurnedOnIsNotDeniedForAPulseThatBeganBefore(string order, string outcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("stands", ct);
        var isPulseOver = new TaskCompletionSource();
        rig.Waits.HoldTheNextWait(isPulseOver.Task);
        await rig.Mount.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromSeconds(5), ct);
        (await rig.Mount.IsTrackingAsync(ct)).ShouldBeFalse("premise: it is the pulse that turns RA");

        await rig.Mount.SetTrackingAsync(true, ct);
        (await rig.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
        await Orders[order](rig, ct);
        isPulseOver.SetResult();
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }

        (await OutcomeAsync(rig, ct)).ShouldBe(outcome);
    }

    /// <summary>And one that is over hides nothing any more: its handset may have the mount track after it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TrackingThatAHandsetStartsAfterAPulseIsNotDenied()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("stands", ct);
        await Pulse(GuideDirection.West)(rig, ct);
        await rig.ShouldStandAsync("once the pulse is over", ct);

        await rig.Board.TryWriteAsync(":J1\r"u8.ToArray(), ct); // at the rate of the pulse, which it still has
        await rig.Board.TryReadTerminatedAsync("\r"u8.ToArray(), ct);

        (await rig.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    /// <summary>A guide pulse that began as RA stood stops it at its end. A button that ends the goto has the mount track all the same.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(TelescopeAxis.Primary, "RA 2.0 deg/s, Dec stands, then RA 1x, Dec stands")]
    [InlineData(TelescopeAxis.Seconary, "RA 1x, Dec 2.0 deg/s, then RA 1x, Dec stands")]
    public async Task AButtonEndsAGotoDuringAGuidePulse(TelescopeAxis axis, string outcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("stands", ct);
        var isPulseOver = new TaskCompletionSource();
        rig.Waits.HoldTheNextWait(isPulseOver.Task);
        await rig.Mount.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromSeconds(5), ct);
        await Orders["a goto"](rig, ct);
        (await rig.Mount.IsPulseGuidingAsync(ct)).ShouldBeTrue("premise");

        await rig.Mount.MoveAxisAsync(axis, Fast, ct);
        isPulseOver.SetResult();
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }

        (await OutcomeAsync(rig, ct)).ShouldBe(outcome);
    }

    /// <summary>A park given to a mount that is going home. That looks once more where the axes are, and leaves alone what is newer.</summary>
    [Fact(Timeout = 60_000)]
    public async Task GoingHomeLeavesANewerParkAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        await AtEachPlaceAsync("tracks", Orders["going home"], isLost: null, Orders["a park"],
            async rig => await OutcomeAsync(rig, ct) is var outcome && !outcome.EndsWith("parked", StringComparison.Ordinal) ? outcome : null, ct);
    }

    private static Order Pulse(GuideDirection direction) => async (rig, ct) =>
    {
        await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromMilliseconds(500), ct);
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }
    };

    /// <summary>
    /// A guide pulse that came while a sync had RA stand took the mount for one that does not track, and stopped RA at its end. One that ran as tracking was turned on, or as a goto
    /// ended, stopped that too.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("tracks", "a sync", true)]
    [InlineData("tracks", "RA let go of", true)]
    [InlineData("stands", "tracking on", true)]
    [InlineData("stands", "tracking on", false)]
    [InlineData("at the end of its corrections", "a poll", true)]
    [InlineData("at the end of its corrections", "a poll", false)]
    public async Task AGuidePulseLeavesAMountTracking(string mount, string order, bool isPulseNewer)
    {
        var ct = TestContext.Current.CancellationToken;
        var pulse = Pulse(GuideDirection.West);
        await AtEachPlaceAsync(mount, isPulseNewer ? Orders[order] : pulse, isLost: null, isPulseNewer ? pulse : Orders[order],
            rig => Task.FromResult(rig.IsTrackingAtSidereal ? null : $"RA: {rig.Board.RaMotion}"), ct);
    }

    /// <summary>
    /// A guide pulse in Dec, and one in RA on a mount that does not track, starts the axis, and gives way to whatever is given to that after it: its end stopped Dec under a button
    /// that was held. It says nothing then: a guider counts a pulse that failed. And a button that is let go of ends it, since nobody else would where that ended the pulse's own
    /// stop. Nor does it wait for an axis that is no longer its own, which a guider would wait for as well. One on a mount that tracks set RA back to the rate of that under a button.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("stands", GuideDirection.West, "a goto")]
    [InlineData("stands", GuideDirection.West, "a flip")]
    [InlineData("stands", GuideDirection.West, "a park")]
    [InlineData("stands", GuideDirection.West, "RA let go of")]
    [InlineData("tracks", GuideDirection.West, "a fast jog in RA")]
    [InlineData("tracks", GuideDirection.West, "a slow jog in RA")]
    [InlineData("tracks", GuideDirection.West, "RA let go of")]
    [InlineData("stands", GuideDirection.North, "a jog in Dec")]
    [InlineData("stands", GuideDirection.North, "a goto")]
    [InlineData("stands", GuideDirection.North, "a park")]
    [InlineData("stands", GuideDirection.North, "Dec let go of")]
    [InlineData(PulsesByGoto, GuideDirection.North, "a jog in Dec")]
    [InlineData(PulsesByGoto, GuideDirection.North, "a goto")]
    [InlineData(PulsesByGoto, GuideDirection.North, "a park")]
    [InlineData(PulsesByGoto, GuideDirection.North, "Dec let go of")]
    public async Task AGuidePulseThatStartsItsAxisGivesWay(string mount, GuideDirection direction, string newer)
    {
        var ct = TestContext.Current.CancellationToken;
        var oneAfterTheOther = await MountAsync(mount, ct);
        await Pulse(direction)(oneAfterTheOther, ct);
        await Orders[newer](oneAfterTheOther, ct);
        var expected = await OutcomeAsync(oneAfterTheOther, ct);

        var lasted = TimeSpan.Zero;
        await AtEachPlaceAsync(mount, async (rig, ct) =>
        {
            var since = rig.Clock.GetUtcNow();
            await Pulse(direction)(rig, ct);
            lasted = rig.Clock.GetUtcNow() - since;
        }, isLost: null, Orders[newer], async rig => lasted > TimeSpan.FromSeconds(1)
            ? $"the pulse lasted {lasted}"
            : await OutcomeAsync(rig, ct) is var outcome && outcome != expected ? $"{outcome}, and not: {expected}" : null, ct);
    }

    /// <summary>
    /// What is newer than a guide pulse ends it with its first command, which is for RA. Where that failed behind it, or its caller gave up on it, nobody stopped Dec, which turned
    /// on at the rate of the pulse. So did RA, where the board had not heard that command.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("stands", GuideDirection.North, "a goto")]
    [InlineData("stands", GuideDirection.North, "a flip")]
    [InlineData("stands", GuideDirection.North, "a park")]
    [InlineData("stands", GuideDirection.North, "going home")]
    [InlineData("stands", GuideDirection.North, "a sync")]
    [InlineData("stands", GuideDirection.North, "an abort")]
    [InlineData("tracks", GuideDirection.North, "a sync")]
    [InlineData("tracks", GuideDirection.North, "a park")]
    [InlineData("tracks", GuideDirection.West, "a park")]
    [InlineData("tracks", GuideDirection.West, "going home")]
    [InlineData("tracks", GuideDirection.West, "tracking off")]
    [InlineData("tracks", GuideDirection.West, "an abort")]
    [InlineData("stands", GuideDirection.West, "a park")]
    [InlineData("stands", GuideDirection.West, "a sync")]
    [InlineData("stands", GuideDirection.West, "tracking on")]
    [InlineData("stands", GuideDirection.West, "tracking off")]
    [InlineData("stands", GuideDirection.West, "RA let go of")]
    public async Task AGuidePulseStopsItsAxisThoughWhatEndedItFailed(string mount, GuideDirection direction, string newer)
    {
        var ct = TestContext.Current.CancellationToken;
        var wrongs = new List<string>();
        foreach (var isBoardDeaf in (bool[])[false, true])
        {
            for (var place = 0; ; place++)
            {
                var rig = await MountAsync(mount, ct);
                var isPulseOver = new TaskCompletionSource();
                rig.Waits.HoldTheNextWait(isPulseOver.Task);
                await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromSeconds(2), ct);

                using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var isReached = false;
                var isOver = false;
                rig.Link.Watch(exchange =>
                {
                    if (exchange < place || isOver)
                    {
                        return LinkFault.None;
                    }
                    isReached = true;
                    if (!isBoardDeaf)
                    {
                        caller.Cancel();
                    }
                    return isBoardDeaf ? LinkFault.CommandLost : LinkFault.None;
                });
                var failure = await Record.ExceptionAsync(async () => await Orders[newer](rig, caller.Token));
                isOver = true;
                if (!isReached)
                {
                    break; // it was all out before that place
                }

                isPulseOver.SetResult();
                while (await rig.Mount.IsPulseGuidingAsync(ct))
                {
                    await Task.Delay(1, ct);
                }
                await ArriveAsync(rig, ct);
                var (ra, dec) = await rig.DegPerSecAsync(ct);
                if ((Math.Abs(ra) > 0.1 * Sidereal && Math.Abs(ra - Sidereal) > 0.1 * Sidereal) || Math.Abs(dec) > 0.1 * Sidereal)
                {
                    wrongs.Add($"exchange {place}{(isBoardDeaf ? ", deaf from there on" : "")} ({failure?.GetType().Name ?? "no failure"}): RA turns at {ra / Sidereal:F1}x, Dec at {dec / Sidereal:F1}x");
                }
            }
        }

        wrongs.ShouldBeEmpty();
    }

    /// <summary>Nor does it matter to a start of which nobody knows whether it was taken: here a sync ends the pulse, and is given up on before it comes to Dec.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGuidePulseOfWhichNobodyKnowsWhetherItStartedIsStoppedThoughItWasEnded()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("stands", ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var looks = -1;
        rig.Link.WatchCommands(sent =>
        {
            if (sent.StartsWith(":J2", StringComparison.Ordinal))
            {
                looks = 0;
                rig.Link.DoBeforeTheNext(() => Record.ExceptionAsync(async () => await Orders["a sync"](rig, caller.Token)).AsTask());
                return LinkFault.ReplyLost;
            }
            if (sent.StartsWith(":K1", StringComparison.Ordinal))
            {
                caller.Cancel();
            }
            return sent.StartsWith(":f2", StringComparison.Ordinal) && looks is >= 0 and < 3 && looks++ < 3 ? LinkFault.CommandLost : LinkFault.None;
        });

        await Record.ExceptionAsync(async () => await rig.Mount.StartPulseGuideAsync(GuideDirection.North, TimeSpan.FromSeconds(2), ct));

        caller.IsCancellationRequested.ShouldBeTrue("premise: the sync got as far as RA");
        looks.ShouldBe(3, "premise: the board does not say whether Dec turns");
        await rig.ShouldStandAsync("once the pulse has failed", ct);
    }

    /// <summary>
    /// A move of which nobody knows whether it started is stopped at once, too, where the board never heard what had ended it: here an abort. The move has its turn itself, and does not
    /// wait for that.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AMoveOfWhichNobodyKnowsWhetherItStartedIsStoppedAtOnceThoughItWasEnded()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("stands", ct);
        Exception? abort = null;
        var looks = -1;
        var lastLook = DateTimeOffset.MaxValue;
        var stop = DateTimeOffset.MaxValue;
        rig.Link.WatchCommands(sent =>
        {
            switch (sent)
            {
                case ":J2":
                    looks = 0;
                    rig.Link.DoBeforeTheNext(async () => abort = await Record.ExceptionAsync(async () => await rig.Mount.AbortSlewAsync(ct)));
                    return LinkFault.ReplyLost;
                case ":L1" or ":L2":
                    return LinkFault.CommandLost;
                case ":f2" when looks is >= 0 and < 3:
                    looks++;
                    lastLook = rig.Clock.GetUtcNow();
                    return LinkFault.CommandLost;
                case ":K2" when looks == 3:
                    stop = rig.Clock.GetUtcNow();
                    return LinkFault.None;
                default:
                    return LinkFault.None;
            }
        });

        await Record.ExceptionAsync(async () => await Orders["a jog in Dec"](rig, ct));

        abort.ShouldNotBeNull("premise: the board has not heard of it");
        looks.ShouldBe(3, "premise: the board does not say whether Dec turns");
        (stop - lastLook).ShouldBeLessThan(TimeSpan.FromSeconds(5));
        await rig.ShouldStandAsync("once the move has failed", ct);
    }

    /// <summary>A move that fails behind its release has not failed for anybody: its button is let go of, and the axis stands.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMoveThatFailsBehindItsReleaseSaysNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("stands", ct);
        var tries = 0;
        rig.Link.WatchCommands(sent =>
        {
            if (sent is not ":J2")
            {
                return LinkFault.None;
            }
            if (++tries == 3)
            {
                rig.Link.DoBeforeTheNext(() => Orders["Dec let go of"](rig, ct).AsTask());
            }
            return LinkFault.CommandLost;
        });

        await Orders["a jog in Dec"](rig, ct);

        tries.ShouldBe(3, "premise: it was the last try");
        await rig.ShouldStandAsync("once the button is let go of", ct);
    }

    /// <summary>A button that is let go of before its axis has started leaves nothing to stop but for the release, which waits for no more than what was on its way.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AButtonThatIsLetGoOfBeforeItsAxisStartsIsStoppedOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("stands", ct);
        var isPressOver = new TaskCompletionSource();
        Task? release = null;
        rig.Link.WatchCommands(sent =>
        {
            if (sent.StartsWith(":I2", StringComparison.Ordinal))
            {
                rig.Link.DoBeforeTheNext(() =>
                {
                    rig.Link.BeforeEach = () => isPressOver.Task; // the release has been given, and the press has the port next
                    release = Orders["Dec let go of"](rig, ct).AsTask();
                    rig.Link.BeforeEach = null;
                    return Task.CompletedTask;
                });
            }
            return LinkFault.None;
        });

        await Orders["a jog in Dec"](rig, ct);
        isPressOver.SetResult();
        await release.ShouldNotBeNull();

        rig.Link.Sent.Count(static sent => sent.StartsWith(":K2", StringComparison.Ordinal)).ShouldBe(1);
        rig.Link.Sent.ShouldNotContain(static sent => sent.StartsWith(":J2", StringComparison.Ordinal));
    }

    /// <summary>
    /// What is newer than a button ends its move with its first command. Where the board never heard that, RA turned on for the button. The release left it alone then, since a
    /// button at the rate of tracking looks like that.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("a goto")]
    [InlineData("a flip")]
    [InlineData("a park")]
    [InlineData("going home")]
    [InlineData("a sync")]
    [InlineData("tracking on")]
    [InlineData("tracking off")]
    [InlineData("an abort")]
    public async Task AButtonThatIsLetGoOfStopsRaThoughWhatEndedItFailed(string newer)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("RA held slowly", ct);
        rig.Link.WatchCommands(static sent => sent[1] is 'f' or 'j' ? LinkFault.None : LinkFault.CommandLost);
        (await Record.ExceptionAsync(async () => await Orders[newer](rig, ct))).ShouldNotBeNull("premise: the board has not heard of it");

        rig.Link.Watch();
        await Orders["RA let go of"](rig, ct);

        await rig.ShouldStandAsync("once the button is let go of", ct);
    }

    /// <summary>
    /// A release stops RA before it asks whether the mount may track again. Where that may not, since its power went, or does not say, RA ran on at the rate of the button.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("a fast jog in RA", false)]
    [InlineData("a jog back in RA", false)]
    [InlineData("a fast jog in RA", true)]
    [InlineData("a jog back in RA", true)]
    public async Task AButtonThatIsLetGoOfStopsRaThoughTheMountMayNotTrack(string press, bool isPowerGone)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        rig.Link.WatchCommands(sent => isPowerGone && sent.StartsWith(":G1", StringComparison.Ordinal) ? LinkFault.PowerCut : LinkFault.None);
        await Orders[press](rig, ct);
        rig.Board.RaMotion.Running.ShouldBeTrue("premise");

        rig.Link.WatchCommands(sent => !isPowerGone && sent is ":f2" ? LinkFault.CommandLost : LinkFault.None);
        (await Record.ExceptionAsync(async () => await Orders["RA let go of"](rig, ct))).ShouldNotBeNull("premise: it does not track again");

        await rig.ShouldStandAsync("once the button is let go of", ct);
    }

    /// <summary>
    /// Nor does it matter that the release came first: what has RA from then on may fail as well. After that nobody turns RA for the button, so the next release, which may be that of a
    /// button in Dec, leaves the tracking of a handset alone.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("RA held slowly", "tracking on")]
    [InlineData("RA held over tracking", "tracking on")]
    [InlineData("RA held", "a park")]
    public async Task AButtonThatIsLetGoOfStopsRaThoughWhatOvertookTheReleaseFailed(string mount, string newer)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync(mount, ct, looksUntilItStands: 0);
        var isStartOver = new TaskCompletionSource();
        Task? release = null;
        rig.Link.WatchCommands(sent =>
        {
            if (release is null)
            {
                rig.Link.DoBeforeTheNext(() =>
                {
                    rig.Link.BeforeEach = () => isStartOver.Task; // the release has been given, and the start has the port next
                    release = Orders["RA let go of"](rig, ct).AsTask();
                    rig.Link.BeforeEach = null;
                    return Task.CompletedTask;
                });
            }
            return sent[1] is 'f' or 'j' ? LinkFault.None : LinkFault.CommandLost;
        });
        (await Record.ExceptionAsync(async () => await Orders[newer](rig, ct))).ShouldNotBeNull("premise: the board has not heard of it");

        rig.Link.Watch();
        isStartOver.SetResult();
        await release.ShouldNotBeNull();

        await rig.ShouldStandAsync("once the button is let go of", ct);

        (await rig.Mount.IsTrackingAsync(ct)).ShouldBeFalse(); // which has seen RA stand
        foreach (var command in (string[])[":G110\r", ":I1F23700\r", ":J1\r"])
        {
            await rig.Board.TryWriteAsync(Encoding.ASCII.GetBytes(command), ct);
            (await rig.Board.TryReadTerminatedAsync("\r"u8.ToArray(), ct)).ShouldBe("=", command);
        }
        rig.IsTrackingAtSidereal.ShouldBeTrue("premise: its handset has it track");
        await Orders["RA let go of"](rig, ct);
        rig.IsTrackingAtSidereal.ShouldBeTrue("a button was let go of that nobody held any more");
    }

    /// <summary>
    /// A button whose move something has ended is let go of: RA is stopped at once, unless a start has its turn that may take RA. Only that is waited for, and not for ever. The board
    /// never heard here of what had ended the move.
    /// </summary>
    /// <param name="stuck">What has its turn, and does not go on.</param>
    /// <param name="waiting">What waits for that one, and so for its turn.</param>
    [Theory(Timeout = 60_000)]
    [InlineData("tracking on", null, 10)]
    [InlineData("a jog in Dec", null, 0)]
    [InlineData("a jog in Dec", "tracking on", 0)]
    public async Task AButtonThatIsLetGoOfWaitsOnlyForWhatMayTakeRa(string stuck, string? waiting, int seconds)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("RA held slowly", ct);
        rig.Link.WatchCommands(static sent => sent[1] is 'f' or 'j' ? LinkFault.None : LinkFault.CommandLost);
        (await Record.ExceptionAsync(async () => await Orders["a goto"](rig, ct))).ShouldNotBeNull("premise: the board has not heard of it");
        var isFree = new TaskCompletionSource();
        List<Task> starts = [GiveAndHold(rig, stuck, isFree.Task, ct)];
        if (waiting is not null)
        {
            rig.Waits.HoldTheNextWait(isFree.Task);
            starts.Add(Orders[waiting](rig, ct).AsTask());
        }
        var since = rig.Clock.GetUtcNow();

        await Orders["RA let go of"](rig, ct);

        (rig.Clock.GetUtcNow() - since).ShouldBe(TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(0.5));
        await rig.ShouldStandAsync("once the button is let go of", ct);
        starts.ShouldAllBe(static start => !start.IsCompleted, "premise");
        isFree.SetResult();
        await Task.WhenAll(starts);
    }

    /// <summary>Gives a start that gets its turn, and is held there before it has the board do anything.</summary>
    private static Task GiveAndHold(Rig rig, string order, Task until, CancellationToken cancellationToken)
    {
        rig.Link.Watch(exchange =>
        {
            if (exchange == 1) // two of them ask whether the mount still knows where it points, and then it has its turn
            {
                rig.Link.DoBeforeTheNext(() => until);
            }
            return LinkFault.None;
        });
        var given = Orders[order](rig, cancellationToken).AsTask();
        rig.Link.Watch();
        return given;
    }

    /// <summary>Nor does a guide pulse go on for longer because of a start that has its turn, and has not ended the pulse yet.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGuidePulseIsNoLongerForAParkThatStillAsks()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        var isParkAsking = new TaskCompletionSource();
        rig.Waits.HoldTheNextWait(isParkAsking.Task);
        await rig.Mount.StartPulseGuideAsync(GuideDirection.North, TimeSpan.FromSeconds(2), ct);
        var isFree = new TaskCompletionSource();
        var park = GiveAndHold(rig, "a park", isFree.Task, ct);
        var since = rig.Clock.GetUtcNow();

        isParkAsking.SetResult();
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }

        (rig.Clock.GetUtcNow() - since).ShouldBe(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(0.1));
        (await rig.Link.IsRunningAsync('2', ct)).ShouldBeFalse("the pulse is over");
        park.IsCompleted.ShouldBeFalse("premise");
        isFree.SetResult();
        await park;
    }

    /// <summary>The speed of the autoguide port says nothing of how the axis turns, so the pulse that turns it still has to stop it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGuideRateThatIsSetDuringAPulseLeavesTheEndOfItAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("stands", ct);
        var isPulseOver = new TaskCompletionSource();
        rig.Waits.HoldTheNextWait(isPulseOver.Task);
        await rig.Mount.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromSeconds(2), ct);

        await rig.Mount.SetGuideRateRightAscensionAsync(0.75 * Sidereal, ct);
        isPulseOver.SetResult();
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }

        await rig.ShouldStandAsync("once the pulse is over", ct);
    }

    /// <summary>
    /// A guide pulse does nothing in an axis in which a button is held, and says nothing of that either. One in RA had the axis turn at the rate of tracking after it, or 16 times
    /// as fast under a fast button, and one in Dec stopped it. Once the button is let go of, there are pulses again.
    /// </summary>
    /// <param name="failed">What ended the move of the button, and never got to the board: the axis turns on for the button.</param>
    [Theory(Timeout = 60_000)]
    [InlineData("stands", "a slow jog in RA", GuideDirection.East, "a goto")]
    [InlineData("tracks", "a slow jog in RA", GuideDirection.East, "a park")]
    [InlineData("tracks", "a jog in Dec", GuideDirection.North, "a goto")]
    [InlineData("stands", "a fast jog in RA", GuideDirection.West)]
    [InlineData("stands", "a slow jog in RA", GuideDirection.East)]
    [InlineData("tracks", "a fast jog in RA", GuideDirection.West)]
    [InlineData("tracks", "a slow jog in RA", GuideDirection.East)]
    [InlineData("tracks", "a jog in Dec", GuideDirection.North)]
    [InlineData(PulsesByGoto, "a jog in Dec", GuideDirection.North)]
    public async Task AGuidePulseLeavesAHeldButtonAlone(string mount, string button, GuideDirection direction, string? failed = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var withoutPulse = await MountAsync(mount, ct);
        await PressAsync(withoutPulse);
        var rig = await MountAsync(mount, ct);
        await PressAsync(rig);

        rig.Link.Watch();
        await Pulse(direction)(rig, ct);

        rig.Link.Sent.ShouldAllBe(static sent => sent[1] == 'f');
        (await OutcomeAsync(rig, ct)).ShouldBe(await OutcomeAsync(withoutPulse, ct));

        rig.Link.Watch();
        await Pulse(direction)(rig, ct);
        rig.Link.Sent.ShouldContain(static sent => sent[1] == 'I' || sent[1] == 'J');

        async Task PressAsync(Rig onto)
        {
            await Orders[button](onto, ct);
            if (failed is not null)
            {
                onto.Link.WatchCommands(static sent => sent[1] is 'f' or 'j' ? LinkFault.None : LinkFault.CommandLost);
                (await Record.ExceptionAsync(async () => await Orders[failed](onto, ct))).ShouldNotBeNull("premise: the board has not heard of it");
            }
        }
    }

    /// <summary>A board takes no new mode for an axis that is still coming to a stop, so a guide pulse in Dec waits until the axis stands from the one before it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGuidePulseInDecWaitsUntilTheAxisStands()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct, looksUntilItStands: 4);
        await Pulse(GuideDirection.North)(rig, ct);

        rig.Link.Watch();
        await Pulse(GuideDirection.South)(rig, ct);

        rig.Link.Sent.TakeWhile(static sent => !sent.StartsWith(":G2", StringComparison.Ordinal)).Count(static sent => sent is ":f2").ShouldBe(5, "four that say as before, and one that says it stands");
        rig.Link.Sent.ShouldContain(":J2");
    }

    /// <summary>A press that failed holds nothing: there are pulses in Dec, and the second of two finds it still on, as it comes to a stop from the first.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AButtonThatFailedLeavesDecToThePulses()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        rig.Link.WatchCommands(static sent => sent.StartsWith(":G2", StringComparison.Ordinal) ? LinkFault.CommandLost : LinkFault.None);
        await Should.ThrowAsync<SkywatcherDriverException>(async () => await Orders["a jog in Dec"](rig, ct));

        rig.Link.Watch();
        await Pulse(GuideDirection.North)(rig, ct);
        await Pulse(GuideDirection.North)(rig, ct);

        rig.Link.Sent.Count(static sent => sent.StartsWith(":J2", StringComparison.Ordinal)).ShouldBe(2);
    }

    /// <summary>A guide pulse that is given up on before the board was told any of it says so, and not that it was carried out.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("tracks", GuideDirection.West, ":f1")]
    [InlineData("tracks", GuideDirection.North, ":f2")]
    [InlineData("stands", GuideDirection.West, ":f1")]
    public async Task AGuidePulseThatIsGivenUpOnBeforeItsFirstCommandSaysSo(string mount, GuideDirection direction, string lastQuestion)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync(mount, ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        rig.Link.WatchCommands(sent =>
        {
            if (sent == lastQuestion)
            {
                rig.Link.DoBeforeTheNext(caller.CancelAsync);
            }
            return LinkFault.None;
        });

        await Should.ThrowAsync<OperationCanceledException>(async () => await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromSeconds(2), caller.Token));

        rig.Link.Sent.ShouldAllBe(static sent => sent[1] == 'f');
    }

    /// <summary>A guide pulse that the board does as a short goto says of its axis what a slew does. A poll meanwhile takes it for a pulse all the same.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGuidePulseByAGotoIsNoSlew()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync(PulsesByGoto, ct);
        var isPulseOver = new TaskCompletionSource();
        rig.Waits.HoldTheNextWait(isPulseOver.Task);
        var pulse = rig.Mount.StartPulseGuideAsync(GuideDirection.North, TimeSpan.FromSeconds(2), ct).AsTask();

        (await rig.Link.IsRunningAsync('2', ct)).ShouldBeTrue("premise");
        (await rig.Mount.IsSlewingAsync(ct)).ShouldBeFalse();
        (await rig.Mount.IsPulseGuidingAsync(ct)).ShouldBeTrue();

        isPulseOver.SetResult();
        await pulse;
    }

    /// <summary>
    /// RA turns at a guide pulse's rate while that lasts, and not at that of tracking, but it is no move that a release has to end. The end of the pulse only sets the rate again,
    /// so RA stood still from there on. Nor is the board asked anything then: a pulse is timed, and one that sets out between two questions has the second answered with its rate.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AButtonThatIsLetGoOfDuringAPulseSaysNothingToRa(bool isAsItSetsOut)
    {
        var ct = TestContext.Current.CancellationToken;
        var pulse = TimeSpan.FromMilliseconds(500);
        var rig = await MountAsync("tracks", ct);
        rig.Clock.ExternalTimePump = true; // the pulse lasts until the test says so
        string[]? said = null;
        if (isAsItSetsOut)
        {
            rig.Link.DoBeforeTheNext(LetGoAsync); // before its first question to the board
        }
        await rig.Mount.StartPulseGuideAsync(GuideDirection.East, pulse, ct);
        rig.IsTrackingAtSidereal.ShouldBeFalse("premise");
        if (!isAsItSetsOut)
        {
            await LetGoAsync();
        }

        said.ShouldNotBeNull().ShouldBeEmpty();
        rig.Clock.Advance(pulse);
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }
        rig.IsTrackingAtSidereal.ShouldBeTrue();

        async Task LetGoAsync()
        {
            var before = rig.Link.Sent.Count;
            await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct);
            said = [.. rig.Link.Sent.Skip(before)];
        }
    }

    /// <summary>
    /// A guide pulse hides whether the axes slew. A goto or park that a poll went on with then was stopped half way and sent again, and after three polls a goto was taken to have
    /// arrived, degrees from its target. Nor does the end of the pulse say anything to an axis that slews by then: a board supports no new step period at high speed.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("a goto", GuideDirection.West, "RA 1x, Dec stands, then RA 1x, Dec stands, at its target")]
    [InlineData("a goto", GuideDirection.North, "RA 1x, Dec stands, then RA 1x, Dec stands, at its target")]
    [InlineData("a park", GuideDirection.West, "RA stands, Dec stands, then RA stands, Dec stands, parked")]
    [InlineData("a park", GuideDirection.North, "RA stands, Dec stands, then RA stands, Dec stands, parked")]
    public async Task ASlewIsLeftAloneDuringAPulse(string slew, GuideDirection direction, string outcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        var isPulseOver = new TaskCompletionSource();
        rig.Waits.HoldTheNextWait(isPulseOver.Task);
        await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromSeconds(5), ct);
        await Orders[slew](rig, ct);

        rig.Link.Watch();
        for (var second = 1; second <= 4; second++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
            (await rig.Mount.IsPulseGuidingAsync(ct)).ShouldBeTrue("premise");
            (await rig.Mount.IsSlewingAsync(ct)).ShouldBeTrue();
        }
        isPulseOver.SetResult();
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }

        rig.Link.Sent.ShouldAllBe(static sent => sent[1] == 'f');
        (await OutcomeAsync(rig, ct)).ShouldBe(outcome);
    }

    /// <summary>Nor does a pulse that had only asked whether the mount tracks as RA was given something else to do. Under a fast button its rate had RA turn 16 times as fast.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("a goto")]
    [InlineData("a park")]
    [InlineData("a fast jog in RA")]
    public async Task AGuidePulseThatIsOvertakenSaysNothingToRa(string newer)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        int? sentBefore = null;
        rig.Link.WatchCommands(_ =>
        {
            if (sentBefore is null)
            {
                sentBefore = 0;
                rig.Link.DoBeforeTheNext(async () =>
                {
                    await Orders[newer](rig, ct);
                    sentBefore = rig.Link.Sent.Count;
                });
            }
            return LinkFault.None;
        });

        await rig.Mount.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromSeconds(1), ct);

        rig.Link.Sent[0].ShouldBe(":f1", "premise: the pulse asks");
        rig.Link.Sent.ShouldContain(":J1", "premise: RA was started");
        rig.Link.Sent.Skip(sentBefore.ShouldNotBeNull()).ShouldAllBe(static sent => sent[1] == 'f');
    }

    /// <summary>
    /// As ASCOM has it. A pulse in Dec stopped the axis on its way, and after a few of them the goto was taken to have arrived, far from its target. One that finds the axes at the
    /// end of a goto has them looked at, as a poll does, since nobody else may.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("on its way", GuideDirection.North)]
    [InlineData("on its way", GuideDirection.West)]
    [InlineData("at the end of a goto", GuideDirection.North)] // which has to be corrected
    [InlineData("on its way to its park", GuideDirection.North)]
    [InlineData("on its way to its park", GuideDirection.West)]
    [InlineData("short of its park", GuideDirection.North)]
    public async Task AGuidePulseIsRefusedWhileTheMountSlews(string mount, GuideDirection direction)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync(mount, ct);

        for (var second = 1; second <= 3; second++)
        {
            var refusal = await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromMilliseconds(500), ct));
            refusal.Message.ShouldContain("slewing");
            (await rig.Mount.IsPulseGuidingAsync(ct)).ShouldBeFalse();
        }

        await ArriveAsync(rig, ct);
        if (mount.EndsWith("park", StringComparison.Ordinal))
        {
            (await rig.Mount.AtParkAsync(ct)).ShouldBeTrue();
        }
        else
        {
            (await rig.Mount.GetDeclinationAsync(ct)).ShouldBe(10, 0.01);
            await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromMilliseconds(500), ct);
        }
    }

    /// <summary>Nor on its way home, which lasts as long as the call for it.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(GuideDirection.North)]
    [InlineData(GuideDirection.West)]
    public async Task AGuidePulseIsRefusedOnTheWayHome(GuideDirection direction)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        rig.Link.Watch();
        var isGiven = false;
        Exception? refusal = null;
        rig.Waits.BeforeEach = async () =>
        {
            if (!isGiven && rig.Link.Sent.Any(static sent => sent.StartsWith(":J2", StringComparison.Ordinal)))
            {
                isGiven = true;
                refusal = await Record.ExceptionAsync(async () => await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromMilliseconds(500), ct));
            }
        };

        await rig.Mount.FindHomeAsync(ct);

        refusal.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("slewing");
        rig.Board.Steps.ShouldBe((0, 0));
        await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromMilliseconds(500), ct);
    }

    /// <summary>
    /// Whoever asks for something may give up on it at any point: before a command, or while its answer is awaited. A start leaves the mount as it was then. A stop is carried out
    /// all the same: a client that was gone in the middle of an abort left Dec slewing.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("stands", "a fast jog in RA", false)]
    [InlineData("tracks", "a fast jog in RA", false)]
    [InlineData("tracks", "a jog back in RA", false)]
    [InlineData("tracks", "a slow jog in RA", false)]
    [InlineData("tracks", "a jog in Dec", false)]
    [InlineData("stands", "tracking on", false)]
    [InlineData("tracks", "a sync", false)]
    [InlineData("at the end of a goto", "a fast jog in RA", false)]
    [InlineData("at the end of a goto", "a jog in Dec", false)]
    [InlineData("RA held", "RA let go of", true)]
    [InlineData("RA held over tracking", "RA let go of", true)]
    [InlineData("Dec held", "Dec let go of", true)]
    [InlineData("RA held", "an abort", true)]
    [InlineData("Dec held", "an abort", true)]
    [InlineData("tracks", "tracking off", true)]
    public async Task ACallerMayGiveUpAtAnyPoint(string mount, string order, bool isCarriedOut)
    {
        var ct = TestContext.Current.CancellationToken;
        var untouched = await MountAsync(mount, ct);
        if (isCarriedOut)
        {
            await Orders[order](untouched, ct);
        }
        var expected = await OutcomeAsync(untouched, ct);
        var wrongs = new List<string>();
        foreach (var fault in AsItIsGivenUpOn)
        {
            for (var place = 0; ; place++)
            {
                var rig = await MountAsync(mount, ct);
                var failure = await GiveUpAtAsync(rig, place, fault, Orders[order], ct);
                if (rig.Link.Sent.Count <= place || (failure is null && !isCarriedOut))
                {
                    break; // it was all out before that place
                }

                if (failure is not (null or OperationCanceledException))
                {
                    wrongs.Add($"exchange {place}, {fault}: {failure}");
                }
                else if (await OutcomeAsync(rig, ct) is var outcome && outcome != expected)
                {
                    wrongs.Add($"exchange {place}, {fault}: {outcome}, and not: {expected}");
                }
            }
        }

        wrongs.ShouldBeEmpty();
    }

    /// <summary>What becomes of the exchange at which somebody gives up: it is over by then, or the answer is awaited that does not come.</summary>
    private static readonly LinkFault[] AsItIsGivenUpOn = [LinkFault.None, LinkFault.ReplyLost, LinkFault.CommandLost];

    /// <summary>Has the caller of an order give up on it at one of its exchanges (<see cref="AsItIsGivenUpOn"/>).</summary>
    private static async Task<Exception?> GiveUpAtAsync(Rig rig, int place, LinkFault fault, Order order, CancellationToken cancellationToken)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        rig.Link.Watch(exchange =>
        {
            if (exchange != place)
            {
                return LinkFault.None;
            }
            if (fault is LinkFault.None)
            {
                rig.Link.DoBeforeTheNext(caller.CancelAsync);
            }
            else
            {
                caller.Cancel();
            }
            return fault;
        });
        var failure = await Record.ExceptionAsync(async () => await order(rig, caller.Token));
        rig.Link.DoBeforeTheNext(static () => Task.CompletedTask); // it may have been the last one
        return failure;
    }

    /// <summary>A sync that is given up on is written whole or not at all.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ASyncThatIsGivenUpOnIsNotHalfDone()
    {
        var ct = TestContext.Current.CancellationToken;
        var givenUpOnAt = new HashSet<string>();
        foreach (var fault in AsItIsGivenUpOn)
        {
            for (var place = 0; ; place++)
            {
                var rig = await MountAsync("stands", ct);
                var (ra, dec) = rig.Board.Steps;
                await GiveUpAtAsync(rig, place, fault, Orders["a sync"], ct);
                if (rig.Link.Sent.Count <= place)
                {
                    break; // it was all out before that place
                }

                (rig.Board.Steps.Dec != dec).ShouldBe(rig.Board.Steps.Ra != ra, $"Dec is written where RA is, given up on at exchange {place}, {fault}");
                givenUpOnAt.Add(rig.Link.Sent[place][..3]);
            }
        }
        givenUpOnAt.IsSupersetOf([":E1", ":E2"]).ShouldBeTrue("premise");
    }

    /// <summary>A move over tracking that did not come about is no move. A button that is let go of after somebody stopped RA at the handset does not have it track again.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMoveThatWasGivenUpOnIsForgotten()
    {
        var ct = TestContext.Current.CancellationToken;
        var place = 0;
        for (; ; place++)
        {
            var rig = await MountAsync("tracks", ct);
            if (await GiveUpAtAsync(rig, place, LinkFault.None, MoveRa(Sidereal), ct) is not OperationCanceledException)
            {
                break; // it was all out before that place
            }
            rig.IsTrackingAtSidereal.ShouldBeTrue("premise");
            await rig.Board.TryWriteAsync(":K1\r"u8.ToArray(), ct);
            await rig.Board.TryReadTerminatedAsync("\r"u8.ToArray(), ct);

            await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct);

            await rig.ShouldStandAsync($"after the release of what was given up on behind exchange {place}", ct);
        }
        place.ShouldBeGreaterThan(1, "premise: the caller gave up on it");
    }

    /// <summary>Nobody waits for ever: where a start does not get out, the next one goes out beside it.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AStartThatIsStuckKeepsTheNextForTenSeconds()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        var isFree = new TaskCompletionSource();
        rig.Link.DoBeforeTheNext(() => isFree.Task);
        var stuck = rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, Fast, ct).AsTask();
        var since = rig.Clock.GetUtcNow();

        await rig.Mount.MoveAxisAsync(TelescopeAxis.Seconary, Fast, ct);

        (rig.Clock.GetUtcNow() - since).ShouldBeInRange(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(11));
        (await rig.DegPerSecAsync(ct)).Dec.ShouldBe(Fast, 0.01);
        isFree.SetResult();
        await stuck;
        (await rig.DegPerSecAsync(ct)).Ra.ShouldBe(Fast + Sidereal, 0.01);
    }

    /// <summary>It may be out of date once it goes on, and then it leaves alone what went out beside it.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMoveThatWasStuckEndsNoNewerPark()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        var isFree = new TaskCompletionSource();
        rig.Link.DoBeforeTheNext(() => isFree.Task);
        var stuck = MoveDec(Fast)(rig, ct).AsTask();
        await rig.Mount.ParkAsync(ct);

        isFree.SetResult();
        await stuck;

        (await OutcomeAsync(rig, ct)).ShouldEndWith(", parked");
    }

    [Fact(Timeout = 30_000)]
    public async Task AMoveThatWasStuckEndsNoNewerGoto()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await MountAsync("tracks", ct);
        var isFree = new TaskCompletionSource();
        rig.Link.DoBeforeTheNext(() => isFree.Task);
        var stuck = MoveDec(Fast)(rig, ct).AsTask();
        await GotoAsync(rig, ct);

        isFree.SetResult();
        await stuck;

        await ArriveAsync(rig, ct);
        (await rig.Mount.GetDeclinationAsync(ct)).ShouldBe(10, 0.1);
    }

    /// <summary>
    /// Gives <paramref name="newer"/> before each exchange of <paramref name="older"/> in turn, and looks at the mount once both are over. Where it waits for its turn, the older one
    /// goes on. Where it has that already, it is out before the older one goes on.
    /// </summary>
    /// <param name="isLost">The kind of command of <paramref name="older"/> whose first one the board does not get, or null.</param>
    /// <param name="wrong">What is not as it should be, or null.</param>
    /// <param name="isAwaited">The older one goes on once the newer one is over.</param>
    private async Task AtEachPlaceAsync(
        string mount, Order older, char? isLost, Order newer, Func<Rig, Task<string?>> wrong, CancellationToken cancellationToken, bool isAwaited = false)
    {
        var wrongs = new List<string>();
        for (var place = 0; ; place++)
        {
            var rig = await MountAsync(mount, cancellationToken);
            var olderIsOver = new TaskCompletionSource();
            Task? given = null;
            var exchange = 0;
            var toLose = isLost;
            string? behind = null;
            if (place == 0)
            {
                rig.Link.DoBeforeTheNext(GiveAsync);
            }
            rig.Link.WatchCommands(sent =>
            {
                if (given is null && ++exchange == place)
                {
                    behind = sent;
                    rig.Link.DoBeforeTheNext(GiveAsync);
                }
                if (given is null && sent[1] == toLose)
                {
                    toLose = null;
                    return LinkFault.CommandLost;
                }
                return LinkFault.None;
            });

            var failure = await Record.ExceptionAsync(async () => await older(rig, cancellationToken));
            if (given is null)
            {
                failure.ShouldBeNull();
                break; // it was all out before that place
            }
            olderIsOver.SetResult();
            await given;

            var at = $"behind {behind ?? "nothing"}, the {place}. exchange";
            if (failure is not null && !failure.Message.EndsWith("was aborted", StringComparison.Ordinal)) // as a goto and the like say to whoever waits for them
            {
                wrongs.Add($"{at}: {failure}");
            }
            else if (await wrong(rig) is { } what)
            {
                wrongs.Add($"{at}: {what}");
            }

            Task GiveAsync()
            {
                var before = rig.Link.Sent.Count;
                var waitsForItsTurn = false;
                rig.Waits.BeforeEach = () =>
                {
                    rig.Waits.BeforeEach = null; // its first wait says it
                    // One that has told the mount something waits for an axis to stand, and a stop waits for nothing else.
                    if (newer != Orders["RA let go of"] && rig.Link.Sent.Skip(before).All(IsQuestion))
                    {
                        waitsForItsTurn = true;
                        rig.Waits.HoldTheNextWait(olderIsOver.Task);
                    }
                    return Task.CompletedTask;
                };
                given = newer(rig, cancellationToken).AsTask();
                rig.Waits.BeforeEach = null;
                return isAwaited || !waitsForItsTurn ? given : Task.CompletedTask;
            }
        }

        wrongs.ShouldBeEmpty();
    }
}
