using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Comets;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A comet that broke up, and the replies that hold no orbit (#3037). Every reply here is a frozen real one,
/// fetched on 2026-12-29: Horizons says all of this with HTTP 200, so the words are the only thing to go by.
/// </summary>
public class HorizonsCometTests
{
    private const string SeveralMatches = "horizons-332p-several-matches-2026-12-29.txt";
    private const string NoMatch = "horizons-d1993f2p1-no-match-2026-12-29.txt";
    private const string NoEphemeris = "horizons-d1993f2q2-no-ephemeris-2026-12-29.txt";

    private static string Frozen(string file)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(file, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name).ShouldNotBeNull();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static CometDesignation Parse(string designation)
    {
        CometDesignation.TryParse(designation, out var parsed).ShouldBeTrue();
        return parsed;
    }

    /// <summary>332P with an old orbit; only its identity matters here.</summary>
    private static CometElements Bulk332P()
        => new(Parse("332P"), "Ikeya-Murakami", 1.57, 0.49, 9.4, 3.8, 152.0,
            PerihelionJdTt: 2455482.0, EpochJdTt: 2455500.5, AbsoluteMagnitudeM1: double.NaN, SlopeK1: double.NaN);

    /// <summary>Without NOFRAG 332P is this list of ten records, and no reader finds an orbit or a track in it.</summary>
    [Fact]
    public void AListOfMatchesIsNoEphemerisAndSaysHowManyMatched()
    {
        var reply = Frozen(SeveralMatches);

        HorizonsCometSource.TryParse(reply, Bulk332P(), out _).ShouldBeFalse();
        HorizonsObserverSource.TryParse(reply, out _).ShouldBeFalse();

        var refusal = HorizonsComet.ReadRefusal(reply);
        refusal.Kind.ShouldBe(HorizonsRefusalKind.SeveralMatches);
        refusal.Reason.ShouldContain("10 records");
        refusal.IsSettled.ShouldBeFalse("our request is what is wrong, so it has to stay a failure someone sees");
    }

    [Theory]
    [InlineData(NoMatch, nameof(HorizonsRefusalKind.NoRecord), "no record")]
    [InlineData(NoEphemeris, nameof(HorizonsRefusalKind.EphemerisEnded), "1994-JUL-21")]
    public void ACometHorizonsHasNothingForIsASettledAnswer(string file, string kind, string inWords)
    {
        var refusal = HorizonsComet.ReadRefusal(Frozen(file));

        refusal.Kind.ToString().ShouldBe(kind);
        refusal.Reason.ShouldContain(inWords);
        refusal.IsSettled.ShouldBeTrue();
    }

    /// <summary>What nobody recognises is asked again: an outage must never be remembered as "no such comet".</summary>
    [Theory]
    [InlineData("")]
    [InlineData("<html><body>503 Service Unavailable</body></html>")]
    [InlineData("No ephemeris for target \"X (C/2026 X2)\" prior to A.D. 2027-JAN-01 00:00:00.0000 TDB")]
    public void AnUnknownReplyIsNotSettled(string reply)
    {
        var refusal = HorizonsComet.ReadRefusal(reply);

        refusal.Kind.ShouldBe(HorizonsRefusalKind.Unreadable);
        refusal.IsSettled.ShouldBeFalse();
    }

    /// <summary>
    /// The whole fetch against a stand-in that answers as Horizons does: the list unless the request says NOFRAG.
    /// The perihelion is the one of 2027-01-10; the old record carried forward put it 12.1 days off.
    /// </summary>
    [Fact]
    public async Task ACometThatBrokeUpGetsItsCurrentOrbit()
    {
        using var http = new HttpClient(new AnswersAsHorizons(command =>
            Frozen(command.Contains("NOFRAG;", StringComparison.Ordinal) ? "horizons-332p-elements-2026-12-29.txt" : SeveralMatches)));
        var source = new HorizonsCometSource(http, new Uri("https://example.test/api"), NullLogger.Instance);

        var (elements, refusal) = await source.FetchCurrentApparitionAsync(
            Bulk332P(), new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero), TestContext.Current.CancellationToken);

        refusal.ShouldBeNull();
        var refined = elements.ShouldNotBeNull();
        refined.Designation.ShouldBe(Parse("332P"));
        refined.EpochJdTt.ShouldBe(2461403.5, tolerance: 1e-9);
        refined.PerihelionJdTt.ShouldBe(2461415.749, tolerance: 1e-3);
    }

    [Fact]
    public async Task AFetchWithNoRecordSaysWhy()
    {
        using var http = new HttpClient(new AnswersAsHorizons(_ => Frozen(NoMatch)));
        var source = new HorizonsCometSource(http, new Uri("https://example.test/api"), NullLogger.Instance);

        var (elements, refusal) = await source.FetchCurrentApparitionAsync(
            Bulk332P(), new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero), TestContext.Current.CancellationToken);

        elements.ShouldBeNull();
        refusal.ShouldNotBeNull().Kind.ShouldBe(HorizonsRefusalKind.NoRecord);
    }

    /// <summary>The deployed file is the bake's only memory, so a refusal has to survive it; one from before the
    /// property existed has none.</summary>
    [Fact]
    public void TheBakedFileKeepsItsRefusals()
    {
        var asked = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var file = new ApparitionCacheFile([]) { NoRemoteRefresh = true, Refusals = [new(asked, Parse("D/1993 F2-P1"), "Horizons has no record of it")] };

        var json = JsonSerializer.Serialize(file, SbdbJsonContext.Default.ApparitionCacheFile);
        var read = JsonSerializer.Deserialize(json, SbdbJsonContext.Default.ApparitionCacheFile).ShouldNotBeNull();

        read.Refusals.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(file.Refusals[0]);
        read.Refusals[0].Designation.TryToCatalogIndex(out _).ShouldBeTrue("the bake looks a refusal up by its catalogue index");

        JsonSerializer.Deserialize("""{"entries":[],"noRemoteRefresh":true}""", SbdbJsonContext.Default.ApparitionCacheFile)
            .ShouldNotBeNull().Refusals.ShouldBeNull();
    }

    private sealed class AnswersAsHorizons(Func<string, string> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer(Uri.UnescapeDataString(request.RequestUri!.Query))),
            });
    }
}
