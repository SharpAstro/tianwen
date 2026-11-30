using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The worker's NDJSON: each line type survives a round trip, and a reader skips a line it cannot use.</summary>
public sealed class StepWorkerProtocolTests
{
    private static StepLine RoundTrip(StepLine line)
    {
        var text = StepWorkerProtocol.Write(line);
        text.ShouldNotContain("\n", Case.Sensitive, "a line is one line");
        StepWorkerProtocol.TryRead(text, out var read).ShouldBeTrue(text);
        return read;
    }

    [Fact]
    public void AFractionRoundTrips()
    {
        var read = RoundTrip(StepLine.OfFraction(0.25));
        read.Kind.ShouldBe(StepLineKind.Progress);
        read.Fraction.ShouldBe(0.25);
        read.AsProgress.ShouldBeNull("a fraction is no phase");
    }

    [Fact]
    public void APhaseRoundTrips()
    {
        var read = RoundTrip(StepLine.OfProgress(new StepProgress("integrating", "10P (60 s)", 7, 24, "strip")));
        read.Kind.ShouldBe(StepLineKind.Progress);
        read.Fraction.ShouldBeNull();
        read.AsProgress.ShouldBe(new StepProgress("integrating", "10P (60 s)", 7, 24, "strip"));
    }

    [Theory]
    [InlineData(StepLogLevel.Normal)]
    [InlineData(StepLogLevel.Detailed)]
    public void ALogLineRoundTripsWithItsLevel(StepLogLevel level)
    {
        var read = RoundTrip(StepLine.OfLog(level, "Registered lights: 42 of 135 in 3.1 s \"quoted\""));
        read.Kind.ShouldBe(StepLineKind.Log);
        read.Level.ShouldBe(level);
        read.Text.ShouldBe("Registered lights: 42 of 135 in 3.1 s \"quoted\"");
    }

    [Fact]
    public void AResultRoundTripsWithTheResultsARunNamed()
    {
        var read = RoundTrip(StepLine.OfResult([new NamedResult("m31", "/out/m31.fits", ["/out/m31.map", "/out/m31.json"]), new NamedResult("m33", "/out/m33.fits", [])]));
        read.Kind.ShouldBe(StepLineKind.Result);
        read.Results.Count.ShouldBe(2);
        read.Results[0].Name.ShouldBe("m31");
        read.Results[0].Companions.ShouldBe(["/out/m31.map", "/out/m31.json"]);
        read.Results[1].Companions.ShouldBeEmpty();
    }

    [Fact]
    public void AResultWithNoNamedResultsCarriesNone()
        => RoundTrip(StepLine.OfResult()).Results.ShouldBeEmpty();

    [Theory]
    [InlineData(OperationFailure.Input)]
    [InlineData(OperationFailure.Failed)]
    [InlineData(OperationFailure.NotServed)]
    public void ARefusalRoundTripsWithItsFailureAndItsWords(OperationFailure failure)
    {
        var read = RoundTrip(StepLine.OfRefusal(failure, "the fit did not converge"));
        read.Kind.ShouldBe(StepLineKind.Refusal);
        read.Failure.ShouldBe(failure);
        read.Text.ShouldBe("the fit did not converge");
    }

    [Fact]
    public void EnumsCrossAsNumbers()
    {
        var text = StepWorkerProtocol.Write(StepLine.OfRefusal(OperationFailure.Failed, "x"));
        text.ShouldContain("\"kind\":4");
        text.ShouldContain("\"failure\":2");
    }

    [Fact]
    public void ALineOfAKindThisReaderDoesNotKnowIsSkipped()
    {
        StepWorkerProtocol.TryRead("""{"kind":99,"text":"from a newer worker"}""", out _).ShouldBeFalse();
        StepWorkerProtocol.TryRead("""{"text":"no kind"}""", out _).ShouldBeFalse("kind 0 is no kind");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a stray write to stdout")]
    [InlineData("[1,2,3]")]
    [InlineData("null")]
    [InlineData("""{"kind":""")]
    public void ALineThatIsNoLineIsSkippedNotACrash(string text)
        => StepWorkerProtocol.TryRead(text, out _).ShouldBeFalse();

    [Fact]
    public void AMemberThisReaderDoesNotKnowIsIgnored()
    {
        StepWorkerProtocol.TryRead("""{"kind":2,"level":1,"text":"hello","addedLater":{"a":1}}""", out var read).ShouldBeTrue();
        read.Text.ShouldBe("hello");
        read.Level.ShouldBe(StepLogLevel.Detailed);
    }

    [Fact]
    public void ARequestRoundTrips()
    {
        var request = new StepRequest
        {
            Operation = "stack",
            Settings = """{"a":1}""",
            Inputs = ["/in/a.fits", "/in/b.fits"],
            Outputs = [new StepRequestOutput { Path = "/out/a.fits", Extra = new() { ["twin"] = "/out/a-twin.fits" } }],
            LogLevel = StepLogLevel.Detailed,
            MemoryBudgetBytes = 8L << 30,
        };
        var text = StepWorkerProtocol.Write(request);
        text.ShouldContain("\"logLevel\":1");
        StepWorkerProtocol.TryReadRequest(text, out var read, out var refusal).ShouldBeTrue(refusal);
        read.Operation.ShouldBe("stack");
        read.Settings.ShouldBe("""{"a":1}""");
        read.Inputs.ShouldBe(["/in/a.fits", "/in/b.fits"]);
        read.Outputs.Count.ShouldBe(1);
        read.Outputs[0].Extra["twin"].ShouldBe("/out/a-twin.fits");
        read.LogLevel.ShouldBe(StepLogLevel.Detailed);
        read.MemoryBudgetBytes.ShouldBe(8L << 30);
    }

    [Fact]
    public void ARequestWithoutABudgetPlansAgainstTheComputer()
    {
        StepWorkerProtocol.TryReadRequest("""{"operation":"plain"}""", out var read, out _).ShouldBeTrue();
        read.MemoryBudgetBytes.ShouldBeNull();
        read.LogLevel.ShouldBe(StepLogLevel.Normal);
        read.Inputs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(137, "", true)]
    [InlineData(-1073741801, "", true)]
    [InlineData(-1073741523, "", true)]
    [InlineData(-532462766, "System.OutOfMemoryException: x", true)]
    [InlineData(-532462766, "System.InvalidOperationException: x", false)]
    [InlineData(1, "", false)]
    [InlineData(134, "", false)]
    public void AnExitIsTakenForOutOfMemoryByItsCodeAndItsStderr(int code, string stderr, bool expected)
        => new StepWorkerExit(code, stderr.Length == 0 ? [] : [stderr], []).IsOutOfMemory.ShouldBe(expected);

    [Theory]
    [InlineData(2, 50)]
    [InlineData(4, 50)]
    [InlineData(8, 75)]
    [InlineData(16, 87.5)]
    [InlineData(64, 90)]
    public void TheCpuCapLeavesTheUiTwoCores(int cores, double percent)
        => ContainedStepWorkerLauncher.CpuCapPercentFor(cores).ShouldBe(percent);

    [Theory]
    [InlineData(1L << 30, 2L << 30)]
    [InlineData(8L << 30, 10L << 30)]
    public void TheMemoryCeilingIsAboveTheToldBudget(long budget, long ceiling)
        => ContainedStepWorkerLauncher.CeilingFor(budget).ShouldBe(ceiling);

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("")]
    public void AnUnreadableRequestIsRefusedInWords(string text)
    {
        StepWorkerProtocol.TryReadRequest(text, out _, out var refusal).ShouldBeFalse();
        refusal.ShouldNotBeEmpty();
    }
}
