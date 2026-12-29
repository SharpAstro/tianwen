using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A pin keeps the name it was saved with, also when the catalogue has another name for the object by now. A frame folder is named
/// after it (<c>{index}_{name}</c>), so a rename on reload sent the next night's frames to a second folder.
/// </summary>
public class PlannerPinNameTests
{
    private const string Saved = "IC 2177";
    private const string Current = "Seagull Nebula";

    private static readonly DateTimeOffset NightStart = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
    private static readonly CatalogIndex Index = CatalogUtils.TryGetCleanedUpCatalogName(Saved, out var index)
        ? index
        : throw new InvalidOperationException($"{Saved} is no catalogue designation");

    private static readonly Target Listed = new(7.07, -10.7, Current, Index);

    private static ScoredTarget Score(Target target) => new(
        target, (Half)1.0, (Half)1.0, new Dictionary<RaDecEventTime, RaDecEventInfo>(),
        OptimalStart: NightStart + TimeSpan.FromHours(1), OptimalDuration: TimeSpan.FromHours(2), OptimalAltitude: 60,
        ObjectType: ObjectType.HIIReg);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APinRestoredOffTonightsListGetsItsCurveWhenItIsSearchedFor(bool fromTheAtlas)
    {
        var db = new FakeCelestialObjectDB(new CelestialObject(Index, ObjectType.HIIReg, Listed.RA, Listed.Dec,
            Constellation.Monoceros, Half.NaN, Half.NaN, Half.NaN, new HashSet<string> { Current }));
        var state = new PlannerState
        {
            AstroDark = NightStart,
            AstroTwilight = NightStart + TimeSpan.FromHours(8),
            MinHeightAboveHorizon = 0,
            SiteLatitude = -37.8,
            SiteLongitude = 145.0,
            ObjectDb = db,
        };
        PlannerPersistence.TryRestoreFromDto(state, SavedPin(), NullLogger.Instance).ShouldBeTrue();
        var pinned = state.Proposals.ShouldHaveSingleItem().Target;
        state.AltitudeProfiles.ContainsKey(pinned).ShouldBeFalse("nothing has scored it yet");

        var transform = new Transform(SystemTimeProvider.Instance)
        {
            SiteLatitude = -37.8,
            SiteLongitude = 145.0,
            SiteElevation = 100,
            SiteTemperature = 10,
            DateTimeOffset = NightStart,
        };
        var row = fromTheAtlas
            ? PlannerActions.CommitSuggestion(state, db, transform, Index.ToCanonical())
            : PlannerActions.SearchTargets(state, db, transform, Index.ToCanonical());

        row.ShouldBe(0);
        var rows = PlannerActions.GetFilteredTargets(state);
        rows.ShouldHaveSingleItem().Target.ShouldBe(pinned);
        state.AltitudeProfiles.ContainsKey(pinned).ShouldBeTrue("the chart and the handoff windows look the curve up by the pin");
        state.ScoredTargets.ContainsKey(pinned).ShouldBeTrue();
        // "View in Planner" from the atlas asks with the current name.
        PlannerActions.IndexOfRow(rows, pinned with { Name = Current }).ShouldBe(0);
    }

    private static PlannerSessionDto SavedPin() => new(
        Proposals:
        [
            new ProposalDto(RA: Listed.RA, Dec: Listed.Dec, Name: Saved, CatalogIndex: (ulong)Index,
                Priority: ObservationPriority.Normal,
                SubExposureSeconds: null, ObservationTimeMinutes: null, MosaicGroupId: null),
        ],
        Sliders: [],
        MinHeightAboveHorizon: 0,
        MinRatingFilter: 0f,
        SiteLatitude: -37.8,
        SiteLongitude: 145.0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARestoredPinKeepsItsSavedNameAndIsOneRow(bool fromTheSearch)
    {
        var state = new PlannerState
        {
            AstroDark = NightStart,
            AstroTwilight = NightStart + TimeSpan.FromHours(8),
            SiteLatitude = -37.8,
            SiteLongitude = 145.0,
            TonightsBest = fromTheSearch ? [] : [Score(Listed)],
            SearchResults = fromTheSearch ? [Score(Listed)] : [],
            ScoredTargets = ImmutableDictionary<Target, ScoredTarget>.Empty.Add(Listed, Score(Listed)),
            AltitudeProfiles = ImmutableDictionary<Target, List<(DateTimeOffset, double)>>.Empty.Add(Listed, [(NightStart, 40.0)]),
        };
        PlannerPersistence.TryRestoreFromDto(state, SavedPin(), NullLogger.Instance).ShouldBeTrue();

        var pinned = state.Proposals.ShouldHaveSingleItem().Target;
        pinned.Name.ShouldBe(Saved);
        var row = PlannerActions.GetFilteredTargets(state).ShouldHaveSingleItem();
        state.PinnedCount.ShouldBe(1);
        row.Target.ShouldBe(pinned);
        state.AltitudeProfiles.ContainsKey(pinned).ShouldBeTrue("the chart and the handoff windows look the curve up by the pin");
        state.ScoredTargets.ContainsKey(pinned).ShouldBeTrue();

        // The atlas pins with the object's current name: that is the same pin, so it comes off and no second one goes on.
        PlannerActions.IsProposed(state.Proposals, Listed).ShouldBeTrue();
    }
}
