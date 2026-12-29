using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Astrometry.MeteorShowers;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Astrometry.Lunar;
using TianWen.Lib.Astrometry.VSOP87;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Actions for the observation planner. Shared between TUI and GUI.
/// </summary>
public static class PlannerActions
{
    /// <summary>
    /// Extracts the catalog-index set of the planner's currently-proposed (pinned) targets --
    /// the CatalogIndex-bearing ones (manually-typed RA/Dec targets carry none). Returns null
    /// when nothing is pinned. One source of truth for "is this object pinned", shared by the
    /// sky-map overlay gather (pinned targets render as landmarks even with their layer off)
    /// and the click resolver (so they stay clickable under the same conditions).
    /// </summary>
    public static IReadOnlySet<CatalogIndex>? GetPinnedCatalogIndices(ImmutableArray<ProposedObservation> proposals)
    {
        if (proposals.Length == 0)
        {
            return null;
        }

        HashSet<CatalogIndex>? set = null;
        foreach (var p in proposals)
        {
            if (p.Target.CatalogIndex is { } idx)
            {
                (set ??= []).Add(idx);
            }
        }

        return set;
    }

    /// <summary>
    /// Shifts the planning date by the given number of days (+1 = tomorrow, -1 = yesterday).
    /// Sets <see cref="PlannerState.PlanningDate"/> and flags for recomputation.
    /// </summary>
    /// <param name="skyMap">
    /// Optional sky-map state. When supplied, any visual scrub offset
    /// (<see cref="SkyMapState.TimeOffset"/>) is folded into the new planning date and cleared, so the
    /// planner "catches up" to the scrubbed view (an auto-reset) and the sky map and planner panel stay
    /// on the SAME night. Without it, scrub +2d then date +1d would show the sky at +3d while the panel
    /// computed +1d. Pass null (or a zero offset) for a plain date shift.
    /// </param>
    public static void ShiftPlanningDate(PlannerState state, ITimeProvider timeProvider, int days, SkyMapState? skyMap = null)
    {
        // Default "tonight" in the site's timezone, not the machine's, so the calendar date we
        // step from matches the observing night the user sees on the chart.
        var current = state.PlanningDate ?? timeProvider.GetUtcNow().ToOffset(state.SiteTimeZone);
        var scrub = skyMap?.TimeOffset ?? TimeSpan.Zero;
        state.PlanningDate = current.AddDays(days) + scrub;
        if (skyMap is not null)
        {
            skyMap.TimeOffset = TimeSpan.Zero;
        }
        state.NeedsRecompute = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Shifts the planning time by the given number of hours.
    /// Sets <see cref="PlannerState.PlanningDate"/> and flags for recomputation.
    /// </summary>
    public static void ShiftPlanningHours(PlannerState state, ITimeProvider timeProvider, int hours)
    {
        var current = state.PlanningDate ?? timeProvider.GetUtcNow().ToOffset(state.SiteTimeZone);
        state.PlanningDate = current.AddHours(hours);
        state.NeedsRecompute = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Resets planning to tonight (current date).
    /// </summary>
    public static void ResetPlanningDate(PlannerState state)
    {
        state.PlanningDate = null;
        state.NeedsRecompute = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Fast path: recomputes only the night window, twilight boundaries, altitude profiles,
    /// and scores for the existing target list. Does NOT rescan the catalog.
    /// Used when changing the planning date.
    /// </summary>
    public static void RecomputeForDate(PlannerState state, Transform transform)
    {
        var (astroDark, astroTwilight) = ObservationScheduler.CalculateNightWindow(transform);
        state.AstroDark = astroDark;
        state.AstroTwilight = astroTwilight;

        ComputeTwilightBoundaries(state, transform, astroDark, astroTwilight);

        // Invalidate cached grid (date changed) and recompute
        state.CachedAstromGrid = null;
        var (astroms, times) = EnsureAstromGrid(state, transform);

        // Moon-avoidance context for this night, shared across every rescored target so the
        // batch path matches the per-target transform overload (which applies it by default).
        var moonGrid = ObservationScheduler.PrecomputeMoonGrid(
            times, astroms, ObservationScheduler.DefaultMoonAvoidanceRadiusDeg);

        // Build new scored / profile dicts locally, then swap atomically at the end
        // so readers on the render thread never observe a partially-cleared or
        // partially-populated Dictionary (classic "Collection was modified" race).
        // Seed ScoredTargets from the existing snapshot so cached entries for
        // off-list targets (e.g. externally pinned) survive the date shift.
        var scoredBuilder = state.ScoredTargets.ToBuilder();
        var profilesBuilder = ImmutableDictionary.CreateBuilder<Target, List<(DateTimeOffset Time, double Alt)>>();
        var rescored = new List<ScoredTarget>();

        foreach (var old in state.TonightsBest)
        {
            var scored = ObservationScheduler.ScoreTarget(old.Target, astroms, times,
                astroDark, astroTwilight, state.MinHeightAboveHorizon, transform.SiteLongitude,
                old.ObjectType, moonGrid: moonGrid);
            rescored.Add(scored);
            scoredBuilder[old.Target] = scored;
            profilesBuilder[old.Target] = ComputeFineAltitudeProfileFast(
                old.Target, astroms, times, transform.SiteLatitude, transform.SiteLongitude);
        }

        // Also recompute profiles for search results / proposals not in TonightsBest
        foreach (var s in state.SearchResults)
        {
            if (!profilesBuilder.ContainsKey(s.Target))
            {
                var scored = ObservationScheduler.ScoreTarget(s.Target, astroms, times,
                    astroDark, astroTwilight, state.MinHeightAboveHorizon, transform.SiteLongitude,
                    s.ObjectType, moonGrid: moonGrid);
                scoredBuilder[s.Target] = scored;
                profilesBuilder[s.Target] = ComputeFineAltitudeProfileFast(
                    s.Target, astroms, times, transform.SiteLatitude, transform.SiteLongitude);
            }
        }

        // Atomic reference swap: readers either see the old dict or the new one.
        state.ScoredTargets = scoredBuilder.ToImmutable();
        state.AltitudeProfiles = profilesBuilder.ToImmutable();

        // Sort by score descending (same as TonightsBest ordering) and replace the
        // TonightsBest reference atomically: readers on the render thread either see
        // the old array or the new one, never a partially-mutated list.
        rescored.Sort((a, b) => b.TotalScore.CompareTo(a.TotalScore));
        state.TonightsBest = rescored.ToImmutableArray();

        KeyPinsUnderTheirOwnNames(state);
        RecomputeHandoffSliders(state);
        ComputeMoonData(state, transform);
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Computes tonight's best targets and populates the planner state with
    /// ranked targets, night window, twilight boundaries, and altitude profiles.
    /// </summary>
    public static async Task ComputeTonightsBestAsync(
        PlannerState state,
        ICelestialObjectDB objectDb,
        Transform transform,
        byte minHeightAboveHorizon,
        CancellationToken ct,
        Action<string>? onProgress = null,
        ICometRepository? comets = null)
    {
        void Report(string msg)
        {
            state.StatusMessage = msg;
            state.NeedsRedraw = true;
            onProgress?.Invoke(msg);
        }

        Report("Computing night window...");

        var (astroDark, astroTwilight) = ObservationScheduler.CalculateNightWindow(transform);
        state.AstroDark = astroDark;
        state.AstroTwilight = astroTwilight;
        state.MinHeightAboveHorizon = minHeightAboveHorizon;

        // Compute twilight boundaries
        ComputeTwilightBoundaries(state, transform, astroDark, astroTwilight);

        Report("Scanning catalog for tonight's best targets...");

        await objectDb.InitDBAsync(cancellationToken: ct);

        // Ensure the comet set is loaded so bright comets can be offered as planner targets alongside the
        // catalog. Null when no repository is wired (older callers / tests) -- the plan is then DSO-only.
        if (comets is not null)
        {
            await comets.EnsureLoadedAsync(ct);
        }

        var tonightsBest = ObservationScheduler.TonightsBest(objectDb, transform, minHeightAboveHorizon, comets: comets)
            .Take(100)
            .ToImmutableArray();

        state.TonightsBest = tonightsBest;

        // Score all targets for elevation profiles: build into a local builder then
        // swap the state reference atomically so render-thread readers never see a
        // cleared-then-rebuilding Dictionary.
        var scoredBuilder = ImmutableDictionary.CreateBuilder<Target, ScoredTarget>();
        foreach (var scored in tonightsBest)
        {
            scoredBuilder[scored.Target] = scored;
        }
        state.ScoredTargets = scoredBuilder.ToImmutable();

        // Compute fine altitude profiles and cross-index aliases for the top targets
        Report("Computing altitude profiles...");

        // Invalidate cached grid (site or date may have changed)
        state.CachedAstromGrid = null;
        var (gridAstroms, gridTimes) = EnsureAstromGrid(state, transform);

        var profilesBuilder = ImmutableDictionary.CreateBuilder<Target, List<(DateTimeOffset Time, double Alt)>>();
        // Reset aliases atomically before the loop; PopulateTargetAlias does per-entry
        // SetItem swaps (fine at this frequency, ~100 targets, O(log n) per set).
        state.TargetAliases = ImmutableDictionary<Target, string>.Empty;
        foreach (var scored in tonightsBest)
        {
            profilesBuilder[scored.Target] = ComputeFineAltitudeProfileFast(
                scored.Target, gridAstroms, gridTimes,
                transform.SiteLatitude, transform.SiteLongitude);
            PopulateTargetAlias(state, objectDb, scored.Target);
        }
        state.AltitudeProfiles = profilesBuilder.ToImmutable();

        // Recompute handoff sliders for any existing proposals
        KeyPinsUnderTheirOwnNames(state);
        RecomputeHandoffSliders(state);
        ComputeMoonData(state, transform);

        Report("");
        state.StatusMessage = null;
    }

    /// <summary>
    /// Returns the filtered target list: applies the star rating filter but always
    /// includes proposed targets regardless of rating.
    /// </summary>
    public static IReadOnlyList<ScoredTarget> GetFilteredTargets(PlannerState state)
    {
        // Snapshot the three immutable-array fields into locals so any concurrent
        // writer that swaps the property mid-method doesn't change what we see.
        // Because the fields are ImmutableArray<T>, a writer can atomically replace
        // the reference but cannot mutate a snapshot we already captured.
        var proposalsSnap = state.Proposals;
        var searchResultsSnap = state.SearchResults;
        var tonightsBestSnap = state.TonightsBest;

        var searchTargets = new HashSet<Target>(searchResultsSnap.Select(s => s.Target));

        var maxScore = tonightsBestSnap.Length > 0 ? tonightsBestSnap[0].CombinedScore : 1.0;

        var result = new List<ScoredTarget>();
        var seen = new HashSet<Target>();

        // Pinned targets first, sorted by peak time ascending. EVERY proposal yields exactly one row --
        // see ResolveProposalScore for why an unresolvable one must not be dropped.
        var pinnedScored = new List<ScoredTarget>();
        foreach (var p in proposalsSnap)
        {
            pinnedScored.Add(ResolveProposalScore(state, p, tonightsBestSnap, searchResultsSnap));
        }

        // Sort pinned by actual peak altitude time (not OptimalStart, which is the
        // start of the viable window: misleading for circumpolar targets)
        pinnedScored.Sort((a, b) =>
        {
            var peakA = state.AltitudeProfiles.TryGetValue(a.Target, out var profA) && profA.Count > 0
                ? profA.MaxBy(p => p.Alt).Time : a.OptimalStart;
            var peakB = state.AltitudeProfiles.TryGetValue(b.Target, out var profB) && profB.Count > 0
                ? profB.MaxBy(p => p.Alt).Time : b.OptimalStart;
            return peakA.CompareTo(peakB);
        });

        // Added unconditionally, NOT gated on `seen`: the pinned section is a projection of
        // Proposals, so PinnedCount == Proposals.Length by construction (which is also what the
        // N-1 HandoffSliders indexing assumes). Were two proposals ever to resolve to the same
        // object, dedup here would silently swallow one of them -- the same unremovable-pin
        // failure this method used to have. Two identical rows are self-healing: the user can
        // remove both. `seen` still records them so the unpinned passes below skip them.
        foreach (var s in pinnedScored)
        {
            result.Add(s);
            seen.Add(s.Target);
        }

        // Track where pinned section ends (for rendering separator)
        state.PinnedCount = result.Count;

        // "Already pinned" is an OBJECT test, not a value test: a pinned planet resolved to its own
        // stale-position target must still suppress tonight's freshly-computed row for the same body,
        // or the object appears twice (once pinned, once not).
        bool AlreadyPinned(Target t)
        {
            if (seen.Contains(t))
            {
                return true;
            }
            for (var i = 0; i < pinnedScored.Count; i++)
            {
                if (IsSameObject(pinnedScored[i].Target, t)) return true;
            }
            return false;
        }

        // Unpinned: tonight's best filtered by rating, excluding already-pinned
        foreach (var s in tonightsBestSnap)
        {
            if (AlreadyPinned(s.Target))
            {
                continue;
            }

            var passesFilter = state.MinRatingFilter <= 0f
                || searchTargets.Contains(s.Target)
                || ScoreToRating(s.CombinedScore, maxScore) >= state.MinRatingFilter;

            if (passesFilter && seen.Add(s.Target))
            {
                result.Add(s);
            }
        }

        // Append search results that aren't already shown
        foreach (var s in searchResultsSnap)
        {
            if (!AlreadyPinned(s.Target) && seen.Add(s.Target))
            {
                result.Add(s);
            }
        }

        return result;
    }

    /// <summary>
    /// The instant the planner's night is judged at for a shower: <see cref="MeteorShowerNights.NightInstant"/>, the night
    /// calendar's and the atlas's own, so a night the calendar names a shower on is a night it can be pinned on. Before the
    /// planner has computed its first night (<see cref="PlannerState.AstroDark"/> is default while the site may already be
    /// set) there is no night to judge: the default instant is answered as it is, at which no shower is active.
    /// </summary>
    internal static DateTimeOffset ShowerNightInstant(PlannerState state)
        => state.AstroDark == default ? default : MeteorShowerNights.NightInstant(state.AstroDark, state.SiteLongitude);

    /// <summary>
    /// Whether <paramref name="target"/> may be pinned on the planner's night. Everything may, but a meteor shower: it is an
    /// event, so it is pinnable only on a night inside its activity window (judged at <see cref="ShowerNightInstant"/>).
    /// </summary>
    public static bool CanPin(PlannerState state, Target target)
        => target.CatalogIndex is not { } idx
            || !idx.IsMeteorShower
            || (MeteorShowerIdentity.TryGet(idx, out var shower)
                && MeteorShowerNights.RadiantAt(shower, ShowerNightInstant(state)).Active);

    /// <summary>
    /// Re-places every pinned METEOR SHOWER at its radiant for the planner's night, from the table (the drift), the way
    /// <see cref="RefreshCometProposalPositions"/> does a comet: a pin made one night is the same pin the next, and its stored
    /// position is only what it was when pinned. A saved plan whose position is not a number is repaired the same way.
    /// </summary>
    internal static void RefreshMeteorShowerProposalPositions(PlannerState state)
    {
        if (state.Proposals.IsDefaultOrEmpty)
        {
            return;
        }

        var proposals = state.Proposals;
        ImmutableArray<ProposedObservation>.Builder? updated = null;
        for (var i = 0; i < proposals.Length; i++)
        {
            var proposal = proposals[i];
            if (proposal.Target.CatalogIndex is not { } idx || !idx.IsMeteorShower
                || !MeteorShowerIdentity.TryGet(idx, out var shower))
            {
                continue;
            }

            var radiant = MeteorShowerNights.RadiantAt(shower, ShowerNightInstant(state));
            var ra = radiant.RaHours;
            var dec = radiant.DecDeg;
            var moved = double.IsNaN(proposal.Target.RA) || double.IsNaN(proposal.Target.Dec)
                || Math.Max(Math.Abs(ra - proposal.Target.RA) * 15.0, Math.Abs(dec - proposal.Target.Dec)) >= CometPinRefreshDeg;
            if (!moved)
            {
                continue;
            }

            updated ??= proposals.ToBuilder();
            updated[i] = proposal with { Target = proposal.Target with { RA = ra, Dec = dec } };
        }

        if (updated is not null)
        {
            state.Proposals = updated.DrainToImmutable();
        }
    }

    /// <summary>
    /// How far a comet must have moved before its pin is rewritten, in degrees. A pin is compared by
    /// OBJECT (<see cref="IsSameObject"/>) so rewriting the position is safe, but the proposal list is
    /// an <see cref="ImmutableArray{T}"/> that the render thread reads, so it is only replaced when
    /// there is something to see. One arcminute is well under any framing decision and well over the
    /// arcsecond-level jitter of re-resolving the same instant.
    /// </summary>
    private const double CometPinRefreshDeg = 1.0 / 60.0;

    /// <summary>
    /// Re-resolves every pinned COMET's position from <see cref="ICometRepository"/>, because a comet
    /// pin stores a position and a comet moves: a pin made last week points at empty sky, and the
    /// altitude profile scored from it is for a place the comet has left.
    ///
    /// <para>Only comets. A planet's pin has the same property, but the planner already re-resolves
    /// planets through its own sweep, and a DEEP-SKY target genuinely does not move, so rewriting it
    /// would be churn. Identity is untouched either way: <see cref="IsSameObject"/> compares
    /// solar-system bodies by <see cref="CatalogIndex"/> precisely so a position can be refreshed
    /// without the pin becoming a different pin (see the planner-pin-identity rule in CLAUDE.md).</para>
    ///
    /// <para>Resolved at <see cref="PlannerState.AstroDark"/>, the same instant the planner scores
    /// everything else at, so the row's coordinates and its altitude curve describe one moment.</para>
    /// </summary>
    internal static void RefreshCometProposalPositions(PlannerState state)
    {
        if (state.Comets is not { } comets || state.Proposals.IsDefaultOrEmpty)
        {
            return;
        }

        var proposals = state.Proposals;
        ImmutableArray<ProposedObservation>.Builder? updated = null;
        for (var i = 0; i < proposals.Length; i++)
        {
            var proposal = proposals[i];
            if (proposal.Target.CatalogIndex is not { } idx || idx.ToCatalog() != Catalog.Comet)
            {
                continue;
            }

            // A pinned comet is by definition one the user means to point a telescope at, so it is
            // exactly the case worth a network round-trip: upgrade it to the apparition in progress.
            // Fire-and-forget and single-flight, so this is free once it has landed, and the position
            // resolved below picks it up on the next recompute.
            comets.RequestCurrentApparition(idx);

            if (!comets.TryGetPosition(idx, state.AstroDark, out var ra, out var dec, out _)
                || double.IsNaN(ra) || double.IsNaN(dec))
            {
                continue;
            }

            // RA is hours, Dec degrees; 1 hour of RA is 15 degrees of angle at the equator, and the
            // cos(Dec) foreshortening is deliberately ignored -- this is a "has it moved enough to
            // bother" test, not an angular separation.
            var movedDeg = Math.Max(Math.Abs(ra - proposal.Target.RA) * 15.0, Math.Abs(dec - proposal.Target.Dec));
            if (movedDeg < CometPinRefreshDeg)
            {
                continue;
            }

            updated ??= proposals.ToBuilder();
            updated[i] = proposal with { Target = proposal.Target with { RA = ra, Dec = dec } };
        }

        if (updated is not null)
        {
            // One reference write, the shared-UI-state rule: the render thread must never see a
            // half-rewritten proposal list.
            state.Proposals = updated.DrainToImmutable();
        }
    }

    /// <summary>
    /// Resolves the <see cref="ScoredTarget"/> to draw for a pinned proposal, preferring (in order)
    /// tonight's ranked list, the search results, and the per-target score cache -- all matched by
    /// <see cref="IsSameObject"/>, so a pinned planet re-binds to tonight's freshly-computed position
    /// and score instead of orphaning.
    /// <para>
    /// <b>Never returns "not found".</b> The pinned rows are the only unpin affordance in the UI (the
    /// row's [-] button and the keyboard toggle both act on the row), so a proposal that resolves to
    /// nothing and is dropped from the list is a pin the user can neither see nor remove -- it just
    /// keeps being re-saved and re-scheduled. Two ways in were found together: a full recompute
    /// rebuilds <see cref="PlannerState.ScoredTargets"/> from tonight's list alone, dropping the
    /// entries for anything the scheduler does not sweep (planets are only ever added by search or a
    /// sky-map pin), and a restore can rebuild a solar-system target from the object DB's NaN
    /// coordinate sentinel. So when nothing resolves we synthesize a row from the proposal itself:
    /// the object is visible, reports no altitude, and -- the point -- is removable.
    /// </para>
    /// </summary>
    private static ScoredTarget ResolveProposalScore(
        PlannerState state,
        ProposedObservation proposal,
        ImmutableArray<ScoredTarget> tonightsBest,
        ImmutableArray<ScoredTarget> searchResults)
    {
        foreach (var s in tonightsBest)
        {
            if (IsSameObject(s.Target, proposal.Target)) return UnderThePinsName(s, proposal.Target);
        }

        foreach (var s in searchResults)
        {
            if (IsSameObject(s.Target, proposal.Target)) return UnderThePinsName(s, proposal.Target);
        }

        if (state.ScoredTargets.TryGetValue(proposal.Target, out var fromCache))
        {
            return fromCache;
        }

        // The cache is keyed by Target, so a solar-system body whose stored position differs from the
        // proposal's needs the same object-wise scan rather than a hash lookup.
        if (proposal.Target.CatalogIndex is { } idx && (idx.IsSolarSystemObject || idx.IsMeteorShower))
        {
            foreach (var (cached, scored) in state.ScoredTargets)
            {
                if (IsSameObject(cached, proposal.Target)) return scored;
            }
        }

        // Unresolvable: a visible, removable row carrying only what the proposal itself knows.
        return new ScoredTarget(
            proposal.Target,
            (Half)0.0,
            (Half)0.0,
            EmptyElevationProfile,
            OptimalStart: state.AstroDark,
            OptimalDuration: TimeSpan.Zero,
            ObjectType: proposal.ObjectType);
    }

    /// <summary>A pinned row is shown under the pin's name, which for a restored pin is the name it was saved with.</summary>
    private static ScoredTarget UnderThePinsName(ScoredTarget scored, Target pin)
        => scored.Target.Name == pin.Name || scored.Target.CatalogIndex is { } idx && (idx.IsSolarSystemObject || idx.IsMeteorShower)
            ? scored
            : scored with { Target = scored.Target with { Name = pin.Name } };

    /// <summary>
    /// Files tonight's score, altitude curve and alias of a pinned object under the pin's own <see cref="Target"/> too, where
    /// the list has it under another name. Those are looked up by the target's value, which includes its name, and a restored
    /// pin keeps the name it was saved with. To be called wherever the pins or those tables are replaced.
    /// </summary>
    internal static void KeyPinsUnderTheirOwnNames(PlannerState state)
    {
        foreach (var proposal in state.Proposals)
        {
            var pin = proposal.Target;
            foreach (var listed in state.TonightsBest.Concat(state.SearchResults))
            {
                if (listed.Target.Name == pin.Name || listed.Target with { Name = pin.Name } != pin)
                {
                    continue;
                }

                state.ScoredTargets = state.ScoredTargets.SetItem(pin, listed with { Target = pin });
                if (state.AltitudeProfiles.TryGetValue(listed.Target, out var profile))
                {
                    state.AltitudeProfiles = state.AltitudeProfiles.SetItem(pin, profile);
                }

                if (state.TargetAliases.TryGetValue(listed.Target, out var alias))
                {
                    state.TargetAliases = state.TargetAliases.SetItem(pin, alias);
                }

                break;
            }
        }
    }

    private static readonly IReadOnlyDictionary<RaDecEventTime, RaDecEventInfo> EmptyElevationProfile
        = new Dictionary<RaDecEventTime, RaDecEventInfo>();

    /// <summary>
    /// Cycles the rating filter: All → 3★+ → 4★+ → All.
    /// </summary>
    public static void CycleRatingFilter(PlannerState state)
    {
        state.MinRatingFilter = state.MinRatingFilter switch
        {
            0f => 3f,
            3f => 4f,
            _ => 0f
        };
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Steps the currently selected handoff slider by <paramref name="minutesDelta"/> minutes.
    /// Clamps to maintain 15-minute minimum gaps between adjacent sliders (or dark/twilight boundaries).
    /// Returns true if the slider was moved.
    /// </summary>
    public static bool StepSelectedSlider(PlannerState state, int minutesDelta)
    {
        var idx = state.SelectedSliderIndex;
        if (idx < 0 || idx >= state.HandoffSliders.Length)
        {
            return false;
        }

        var newTime = state.HandoffSliders[idx] + TimeSpan.FromMinutes(minutesDelta);
        ClampSlider(state, idx, ref newTime);

        state.HandoffSliders = state.HandoffSliders.SetItem(idx, newTime);
        state.IsDirty = true;
        state.NeedsRedraw = true;
        return true;
    }

    /// <summary>
    /// Moves a handoff slider to an absolute time, clamped to maintain 15-minute gaps.
    /// Used by mouse drag in both GUI and TUI.
    /// </summary>
    public static void MoveSlider(PlannerState state, int idx, DateTimeOffset newTime)
    {
        if (idx < 0 || idx >= state.HandoffSliders.Length)
        {
            return;
        }

        ClampSlider(state, idx, ref newTime);

        state.HandoffSliders = state.HandoffSliders.SetItem(idx, newTime);
        state.IsDirty = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Click-to-place: moves the handoff slider nearest (in time) to <paramref name="time"/>
    /// to that time (clamped to keep 15-minute gaps) and selects it so Left/Right stepping
    /// works. Returns the moved slider's index, or -1 when there are no sliders. Used by the
    /// chart's click-to-place + drag-start interaction.
    /// </summary>
    public static int PlaceNearestSlider(PlannerState state, DateTimeOffset time)
    {
        if (state.HandoffSliders.Length == 0)
        {
            return -1;
        }

        var nearest = 0;
        var bestDelta = (state.HandoffSliders[0] - time).Duration();
        for (var i = 1; i < state.HandoffSliders.Length; i++)
        {
            var delta = (state.HandoffSliders[i] - time).Duration();
            if (delta < bestDelta)
            {
                bestDelta = delta;
                nearest = i;
            }
        }

        SelectSlider(state, nearest);
        MoveSlider(state, nearest, time);
        return nearest;
    }

    /// <summary>
    /// Sets the selected slider index. Pass -1 to deselect (confirms current position).
    /// Saves the original time on selection for Escape-to-revert.
    /// </summary>
    public static void SelectSlider(PlannerState state, int index)
    {
        if (index >= 0 && index < state.HandoffSliders.Length)
        {
            state.SelectedSliderOriginalTime = state.HandoffSliders[index];
        }
        else
        {
            state.SelectedSliderOriginalTime = null;
        }
        state.SelectedSliderIndex = index;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Cycles the selected slider index forward: -1 → 0 → 1 → ... → -1.
    /// Returns true if there are sliders to cycle through.
    /// </summary>
    public static bool CycleSelectedSlider(PlannerState state)
    {
        if (state.HandoffSliders.Length == 0)
        {
            return false;
        }

        state.SelectedSliderIndex =
            state.SelectedSliderIndex < state.HandoffSliders.Length - 1
                ? state.SelectedSliderIndex + 1
                : -1;
        state.NeedsRedraw = true;
        return true;
    }

    /// <summary>
    /// Handles slider-related keyboard input. Returns true if the key was consumed.
    /// Shared between GPU PlannerTab and TUI TuiPlannerTab.
    /// </summary>
    public static bool HandleSliderKeyboard(PlannerState state, InputKey key, InputModifier modifiers = default)
    {
        var fineStep = (modifiers & InputModifier.Shift) != 0;

        switch (key)
        {
            case InputKey.Left when state.SelectedSliderIndex >= 0:
                return StepSelectedSlider(state, fineStep ? -1 : -5);

            case InputKey.Right when state.SelectedSliderIndex >= 0:
                return StepSelectedSlider(state, fineStep ? 1 : 5);

            case InputKey.Enter when state.SelectedSliderIndex >= 0:
                // Confirm current position and deselect
                state.SelectedSliderOriginalTime = null;
                state.SelectedSliderIndex = -1;
                state.NeedsRedraw = true;
                return true;

            case InputKey.Escape when state.SelectedSliderIndex >= 0:
                // Revert to original position and deselect
                if (state.SelectedSliderOriginalTime is { } originalTime)
                {
                    var idx = state.SelectedSliderIndex;
                    if (idx >= 0 && idx < state.HandoffSliders.Length)
                    {
                        state.HandoffSliders = state.HandoffSliders.SetItem(idx, originalTime);
                    }
                }
                state.SelectedSliderOriginalTime = null;
                state.SelectedSliderIndex = -1;
                state.NeedsRedraw = true;
                return true;

            case InputKey.Tab:
                return CycleSelectedSlider(state);

            default:
                return false;
        }
    }

    private static void ClampSlider(PlannerState state, int idx, ref DateTimeOffset newTime)
    {
        var minSlot = TimeSpan.FromMinutes(15);

        var minTime = idx > 0 ? state.HandoffSliders[idx - 1] + minSlot : state.AstroDark + minSlot;
        var maxTime = idx < state.HandoffSliders.Length - 1
            ? state.HandoffSliders[idx + 1] - minSlot
            : state.AstroTwilight - minSlot;

        if (newTime < minTime) newTime = minTime;
        if (newTime > maxTime) newTime = maxTime;
    }

    /// <summary>
    /// Builds the planner autocomplete list: the catalog's
    /// <see cref="ICelestialObjectDB.CreateAutoCompleteList"/> plus ONE entry per comet, its full
    /// <see cref="CometElements.DisplayName"/>, re-sorted ordinal-ignore-case. Comets are not in the DB,
    /// so this is how they reach the planner-tab suggestions; rebuild it once
    /// <see cref="ICometRepository.EnsureLoadedAsync"/> completes (comets load in the background after
    /// the catalog).
    ///
    /// <para><b>Display names, not match keys.</b> This used to add all four key spellings from
    /// <see cref="CometSearchKeys.Enumerate"/>, one of which is the bare common name, and SBDB's common
    /// name is the DISCOVERER: eight comets are called "Tempel", 1,465 are called "SOHO", and 3,563 of
    /// 4,069 share a name with something. So typing "Tempel" produced a dozen rows all reading "Tempel",
    /// no two distinguishable and all but the first unselectable, since
    /// <see cref="CometSearchKeys.TryResolve"/> can only answer a bare shared name with one comet. The
    /// display name embeds the designation, so every row is distinct and every comet is reachable, and
    /// it costs nothing to match on because <see cref="ComputeSuggestions"/> is fuzzy rather than
    /// prefix-anchored: "Tempel" still scores "10P/Tempel".</para>
    /// </summary>
    public static string[] BuildAutoCompleteList(ICelestialObjectDB objectDb, ICometRepository? comets)
    {
        var list = new List<string>(objectDb.CreateAutoCompleteList());
        foreach (var (display, _) in CometSearchKeys.EnumerateSuggestions(comets))
        {
            list.Add(display);
        }
        foreach (var shower in MeteorShowerTable.All)
        {
            list.Add(shower.Name);
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return [.. list];
    }

    /// <summary>
    /// Searches the catalog for targets matching the query and scores them.
    /// Results are stored in state.SearchResults and are exempt from filtering.
    /// </summary>
    /// <summary>
    /// Searches the catalog for targets matching the query. If the target is already
    /// in the list, selects it (resetting filter if needed). Otherwise adds it as a
    /// search result (exempt from rating filter). A comet query resolves via
    /// <paramref name="comets"/> (comets are not in <paramref name="objectDb"/>).
    /// Returns the index in the filtered list to select, or -1.
    /// </summary>
    public static int SearchTargets(
        PlannerState state,
        ICelestialObjectDB objectDb,
        Transform transform,
        string query,
        ICometRepository? comets = null)
    {
        state.SearchResults = [];

        if (string.IsNullOrWhiteSpace(query))
        {
            state.NeedsRedraw = true;
            return -1;
        }

        // Search catalog by fuzzy name match and catalog designation
        var catalogMatches = new List<CatalogIndex>();

        // Try catalog designation first (exact, e.g. "M31", "NGC 3132", "Messier 31")
        if (objectDb.TryLookupByIndex(query, out var directObj))
        {
            catalogMatches.Add(directObj.Index);
        }

        // Fuzzy search: match autocomplete entries by substring, then Levenshtein on common names
        var autoComplete = objectDb.CreateAutoCompleteList();
        var bestMatches = new List<(string Entry, int Score)>();

        foreach (var entry in autoComplete)
        {
            var score = FuzzyMatchScore(query, entry);
            if (score > 0)
            {
                bestMatches.Add((entry, score));
            }
        }

        // Levenshtein fallback on common names if no substring matches
        if (bestMatches.Count == 0)
        {
            foreach (var name in objectDb.CommonNames)
            {
                var dist = LevenshteinDistance(query, name);
                if (dist <= 3 && dist < name.Length / 2)
                {
                    bestMatches.Add((name, 100 - dist * 20));
                }
            }
        }

        bestMatches.Sort((a, b) => b.Score.CompareTo(a.Score));

        foreach (var (entry, _) in bestMatches.Take(10))
        {
            if (objectDb.TryResolveCommonName(entry, out var nameMatches))
            {
                foreach (var match in nameMatches)
                {
                    if (!catalogMatches.Contains(match))
                    {
                        catalogMatches.Add(match);
                    }
                }
            }
            else if (objectDb.TryLookupByIndex(entry, out var entryObj))
            {
                if (!catalogMatches.Contains(entryObj.Index))
                {
                    catalogMatches.Add(entryObj.Index);
                }
            }
        }

        foreach (var match in catalogMatches.Take(5))
        {
            double ra, dec;
            string name;
            var objectType = ObjectType.Unknown;

            if (objectDb.TryLookupByIndex(match, out var obj))
            {
                ra = obj.RA;
                dec = obj.Dec;
                objectType = obj.ObjectType;

                // For solar system objects (NaN coordinates), compute position via VSOP87 ephemeris
                if (double.IsNaN(ra) || double.IsNaN(dec))
                {
                    if (!transform.TryGetOrbitalPositionRaDec(match, state.AstroDark, out ra, out dec))
                    {
                        continue;
                    }
                }

                name = obj.DisplayName;
            }
            else if (transform.TryGetOrbitalPositionRaDec(match, state.AstroDark, out ra, out dec))
            {
                // Planet/solar system object not in main DB: use query as name since
                // it came from the autocomplete list which contains the common name
                name = query;
            }
            else
            {
                continue;
            }

            var target = new Target(ra, dec, name, match);

            // If already in TonightsBest, select it there instead of re-adding
            var existingIdx = -1;
            for (var i = 0; i < state.TonightsBest.Length; i++)
            {
                if (state.TonightsBest[i].Target.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = i;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                state.MinRatingFilter = 0f;
                state.NeedsRedraw = true;
                var filtered = GetFilteredTargets(state);
                for (var j = 0; j < filtered.Count; j++)
                {
                    if (IsSameObject(filtered[j].Target, state.TonightsBest[existingIdx].Target))
                    {
                        return j;
                    }
                }
                continue;
            }

            var scored = ObservationScheduler.ScoreTarget(target, transform,
                state.AstroDark, state.AstroTwilight, state.MinHeightAboveHorizon, objectType);

            if (!state.AltitudeProfiles.ContainsKey(target))
            {
                var (ga, gt) = EnsureAstromGrid(state, transform);
                state.AltitudeProfiles = state.AltitudeProfiles.SetItem(target,
                    ComputeFineAltitudeProfileFast(
                        target, ga, gt, transform.SiteLatitude, transform.SiteLongitude));
            }

            state.ScoredTargets = state.ScoredTargets.SetItem(target, scored);
            state.SearchResults = state.SearchResults.Add(scored);
            PopulateTargetAlias(state, objectDb, target);
            KeyPinsUnderTheirOwnNames(state);
        }

        // Comet result: comets are not in objectDb, so resolve via the repository (same key forms as
        // the sky-map F3 search) and add at the plan-time position. Search results bypass the rating
        // filter, so no vmag bonus is applied here (the Tonight's-Best comet boost is the scheduler's
        // job); an already-proposed comet is selected in place. A real catalog match wins a name tie
        // (it is added first above, so SearchResults[0] stays the catalog object).
        if (CometSearchKeys.TryResolve(comets, query, out var cometIdx, out var cometDisplay)
            && comets.TryGetPosition(cometIdx, state.AstroDark, out var cometRa, out var cometDec, out _))
        {
            var cometExisting = AddCometSearchResult(state, transform, cometIdx, cometDisplay, cometRa, cometDec);
            if (cometExisting >= 0)
            {
                state.NeedsRedraw = true;
                return cometExisting;
            }
        }

        // Meteor shower: not in objectDb either; placed at its radiant for the planner's night. Outside the activity
        // window there is no radiant to pin, so the search offers nothing (CanPin says the same for a pin).
        if (MeteorShowerIdentity.TryResolve(query, out var shower)
            && MeteorShowerNights.RadiantAt(shower, ShowerNightInstant(state)) is { Active: true } radiant)
        {
            var showerExisting = AddCometSearchResult(state, transform, MeteorShowerIdentity.IndexOf(shower), shower.Name,
                radiant.RaHours, radiant.DecDeg, ObjectType.MeteorShower);
            if (showerExisting >= 0)
            {
                state.NeedsRedraw = true;
                return showerExisting;
            }
        }

        state.NeedsRedraw = true;

        // Return index of first search result in filtered list
        if (state.SearchResults.Length > 0)
        {
            var filtered = GetFilteredTargets(state);
            for (var i = 0; i < filtered.Count; i++)
            {
                if (IsSameObject(filtered[i].Target, state.SearchResults[0].Target))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// Resolves a single exact autocomplete entry (common name or catalog designation)
    /// and adds it as a search result, or selects it in TonightsBest if already present.
    /// Unlike <see cref="SearchTargets"/>, this does NOT re-search; it trusts the caller's selection.
    /// </summary>
    public static int CommitSuggestion(
        PlannerState state,
        ICelestialObjectDB objectDb,
        Transform transform,
        string suggestion,
        ICometRepository? comets = null)
    {
        state.SearchResults = [];

        // A comet suggestion resolves via the repository (comets are not in objectDb). Handled first
        // so a comet key never falls through to a spurious DB lookup.
        if (CometSearchKeys.TryResolve(comets, suggestion, out var cometIdx, out var cometDisplay)
            && comets.TryGetPosition(cometIdx, state.AstroDark, out var cometRa, out var cometDec, out _))
        {
            var cometExisting = AddCometSearchResult(state, transform, cometIdx, cometDisplay, cometRa, cometDec);
            state.NeedsRedraw = true;
            if (cometExisting >= 0)
            {
                return cometExisting;
            }
            var cometFiltered = GetFilteredTargets(state);
            for (var i = 0; i < cometFiltered.Count; i++)
            {
                if (cometFiltered[i].Target.Name.Equals(cometDisplay, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        // A meteor shower suggestion resolves from the table, at its radiant for the planner's night.
        if (MeteorShowerIdentity.TryResolve(suggestion, out var shower)
            && MeteorShowerNights.RadiantAt(shower, ShowerNightInstant(state)) is { Active: true } radiant)
        {
            var showerExisting = AddCometSearchResult(state, transform, MeteorShowerIdentity.IndexOf(shower), shower.Name,
                radiant.RaHours, radiant.DecDeg, ObjectType.MeteorShower);
            state.NeedsRedraw = true;
            if (showerExisting >= 0)
            {
                return showerExisting;
            }
            var showerFiltered = GetFilteredTargets(state);
            for (var i = 0; i < showerFiltered.Count; i++)
            {
                if (showerFiltered[i].Target.Name.Equals(shower.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        // Resolve the suggestion to a CatalogIndex
        CatalogIndex? resolved = null;

        if (objectDb.TryResolveCommonName(suggestion, out var nameMatches) && nameMatches.Count > 0)
        {
            resolved = nameMatches[0];
        }
        else if (objectDb.TryLookupByIndex(suggestion, out var directObj))
        {
            resolved = directObj.Index;
        }

        if (resolved is not { } catIdx)
        {
            state.NeedsRedraw = true;
            return -1;
        }

        // Get RA/Dec, from DB or VSOP87 for planets
        double ra, dec;
        string name = suggestion;

        var objectType = ObjectType.Unknown;

        if (objectDb.TryLookupByIndex(catIdx, out var obj))
        {
            ra = obj.RA;
            dec = obj.Dec;
            name = obj.DisplayName;
            objectType = obj.ObjectType;

            if (double.IsNaN(ra) || double.IsNaN(dec))
            {
                if (!transform.TryGetOrbitalPositionRaDec(catIdx, state.AstroDark, out ra, out dec))
                {
                    state.NeedsRedraw = true;
                    return -1;
                }
            }
        }
        else if (transform.TryGetOrbitalPositionRaDec(catIdx, state.AstroDark, out ra, out dec))
        {
            // Planet fallback
        }
        else
        {
            state.NeedsRedraw = true;
            return -1;
        }

        var target = new Target(ra, dec, name, catIdx);

        // Check if already in TonightsBest: select it there
        for (var i = 0; i < state.TonightsBest.Length; i++)
        {
            if (state.TonightsBest[i].Target.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                state.MinRatingFilter = 0f;
                state.NeedsRedraw = true;
                var filtered = GetFilteredTargets(state);
                for (var j = 0; j < filtered.Count; j++)
                {
                    if (IsSameObject(filtered[j].Target, state.TonightsBest[i].Target))
                    {
                        return j;
                    }
                }
            }
        }

        // Not in TonightsBest: add as search result
        var scored = ObservationScheduler.ScoreTarget(target, transform,
            state.AstroDark, state.AstroTwilight, state.MinHeightAboveHorizon, objectType);

        if (!state.AltitudeProfiles.ContainsKey(target))
        {
            var (ga2, gt2) = EnsureAstromGrid(state, transform);
            state.AltitudeProfiles = state.AltitudeProfiles.SetItem(target,
                ComputeFineAltitudeProfileFast(
                    target, ga2, gt2, transform.SiteLatitude, transform.SiteLongitude));
        }

        state.ScoredTargets = state.ScoredTargets.SetItem(target, scored);
        state.SearchResults = state.SearchResults.Add(scored);
        PopulateTargetAlias(state, objectDb, target);
        KeyPinsUnderTheirOwnNames(state);
        state.NeedsRedraw = true;

        return IndexOfRow(GetFilteredTargets(state), target);
    }

    // Materializes a resolved comet as a planner search result at (ra, dec): if it is already a
    // Tonight's-Best proposal (from the scheduler's comet sweep), selects it there and returns its
    // filtered index; otherwise scores it (ObjectType.Comet, no bonus -- search results bypass the
    // rating filter, and the boost is the scheduler's job), computes its altitude profile, and
    // appends it to SearchResults (returns -1 so the caller resolves the new result's index). Comets
    // carry no objectDb alias, so PopulateTargetAlias is skipped.
    private static int AddCometSearchResult(PlannerState state, Transform transform,
        CatalogIndex index, string display, double ra, double dec, ObjectType objectType = ObjectType.Comet)
    {
        for (var i = 0; i < state.TonightsBest.Length; i++)
        {
            if (state.TonightsBest[i].Target.Name.Equals(display, StringComparison.OrdinalIgnoreCase))
            {
                state.MinRatingFilter = 0f;
                var filtered = GetFilteredTargets(state);
                for (var j = 0; j < filtered.Count; j++)
                {
                    if (IsSameObject(filtered[j].Target, state.TonightsBest[i].Target))
                    {
                        return j;
                    }
                }
                return -1;
            }
        }

        var target = new Target(ra, dec, display, index);
        var scored = ObservationScheduler.ScoreTarget(target, transform,
            state.AstroDark, state.AstroTwilight, state.MinHeightAboveHorizon, objectType);

        if (!state.AltitudeProfiles.ContainsKey(target))
        {
            var (ga, gt) = EnsureAstromGrid(state, transform);
            state.AltitudeProfiles = state.AltitudeProfiles.SetItem(target,
                ComputeFineAltitudeProfileFast(target, ga, gt, transform.SiteLatitude, transform.SiteLongitude));
        }

        state.ScoredTargets = state.ScoredTargets.SetItem(target, scored);
        state.SearchResults = state.SearchResults.Add(scored);
        KeyPinsUnderTheirOwnNames(state);
        return -1;
    }

    /// <summary>
    /// Updates the autocomplete suggestions based on the current search query.
    /// Runs synchronously: ~200K string comparisons takes ~2ms.
    /// </summary>
    /// <summary>
    /// Pure autocomplete resolve: fuzzy-scores <paramref name="autoCompleteList"/> against
    /// <paramref name="query"/> and returns up to <see cref="PlannerState.MaxSuggestions"/> best matches,
    /// score DESC. Returns empty for a query under 2 characters. Extracted from the old state-mutating
    /// <c>UpdateSuggestions</c> so it can back <c>PlannerSearchInteraction.Query</c> (the shared
    /// <see cref="DIR.Lib.SearchInteraction{TResult}"/> owns the result list + last-query dedup + redraw).
    /// </summary>
    public static ImmutableArray<string> ComputeSuggestions(string[] autoCompleteList, string query)
    {
        if (query.Length < 2)
        {
            return [];
        }

        var candidates = new List<(string Entry, int Score)>();
        var minScore = 0;

        for (var i = 0; i < autoCompleteList.Length; i++)
        {
            var entry = autoCompleteList[i];
            var score = FuzzyMatchScore(query, entry);
            if (score <= minScore)
            {
                continue;
            }

            candidates.Add((entry, score));

            // Once we have enough candidates, raise the bar to avoid sorting a huge list
            if (candidates.Count >= PlannerState.MaxSuggestions * 4)
            {
                candidates.Sort(static (a, b) => b.Score.CompareTo(a.Score));
                candidates.RemoveRange(PlannerState.MaxSuggestions, candidates.Count - PlannerState.MaxSuggestions);
                minScore = candidates[^1].Score;
            }
        }

        candidates.Sort(static (a, b) => b.Score.CompareTo(a.Score));

        var count = Math.Min(candidates.Count, PlannerState.MaxSuggestions);
        var builder = ImmutableArray.CreateBuilder<string>(count);
        for (var i = 0; i < count; i++)
        {
            builder.Add(candidates[i].Entry);
        }
        return builder.MoveToImmutable();
    }

    private static int FuzzyMatchScore(string query, string entry)
    {
        if (entry.Equals(query, StringComparison.OrdinalIgnoreCase))
        {
            return 100;
        }

        if (entry.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 80;
        }

        if (entry.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 40;
        }

        return 0;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];

        for (var j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            var ca = char.ToLowerInvariant(a[i - 1]);

            for (var j = 1; j <= b.Length; j++)
            {
                var cb = char.ToLowerInvariant(b[j - 1]);
                var cost = ca == cb ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }

    private static void PopulateTargetAlias(PlannerState state, ICelestialObjectDB objectDb, Target target)
    {
        if (state.TargetAliases.ContainsKey(target) || target.CatalogIndex is not { } catIdx)
        {
            return;
        }

        var parts = new List<string>();

        // Add the canonical catalog designation (e.g. "NGC 3372")
        var canonical = catIdx.ToCanonical();
        if (!canonical.Equals(target.Name, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(canonical);
        }

        // Add all other common names
        if (objectDb.TryLookupByIndex(catIdx, out var obj))
        {
            foreach (var cn in obj.CommonNames.OrderByDescending(n => n.Length))
            {
                if (!cn.Equals(target.Name, StringComparison.OrdinalIgnoreCase)
                    && !parts.Contains(cn))
                {
                    parts.Add(cn);
                }
            }
        }

        // Add cross-referenced catalog designations
        if (objectDb.TryGetCrossIndices(catIdx, out var crossIndices))
        {
            foreach (var cross in crossIndices)
            {
                if (cross != catIdx)
                {
                    var crossCanonical = cross.ToCanonical();
                    if (!parts.Contains(crossCanonical))
                    {
                        parts.Add(crossCanonical);
                    }
                }
            }
        }

        if (parts.Count > 0)
        {
            state.TargetAliases = state.TargetAliases.SetItem(target, string.Join(", ", parts.Take(8)));
        }
    }

    /// <summary>
    /// Adds a target from TonightsBest to the proposals list.
    /// </summary>
    /// <summary>
    /// Sorts proposals by peak altitude time so all consumers (session tab, chart,
    /// scheduler) see the same order as the planner target list. Atomic replacement; 
    /// builds a sorted <see cref="ImmutableArray{T}"/> and assigns it in one reference
    /// update, so readers never observe a partially-sorted list.
    /// </summary>
    public static void SortProposalsByPeakTime(PlannerState state)
    {
        state.Proposals = state.Proposals.Sort((a, b) =>
        {
            var peakA = state.AltitudeProfiles.TryGetValue(a.Target, out var profA) && profA.Count > 0
                ? profA.MaxBy(p => p.Alt).Time : DateTimeOffset.MaxValue;
            var peakB = state.AltitudeProfiles.TryGetValue(b.Target, out var profB) && profB.Count > 0
                ? profB.MaxBy(p => p.Alt).Time : DateTimeOffset.MaxValue;
            return peakA.CompareTo(peakB);
        });
    }

    /// <summary>
    /// Index of the first proposal matching <paramref name="target"/>, or -1 if not
    /// present. Replacement for <c>List{T}.FindIndex</c> which <see cref="ImmutableArray{T}"/>
    /// does not expose.
    /// </summary>
    public static int FindProposalIndex(ImmutableArray<ProposedObservation> proposals, Target target)
    {
        for (var i = 0; i < proposals.Length; i++)
        {
            if (IsSameObject(proposals[i].Target, target)) return i;
        }
        return -1;
    }

    /// <summary>
    /// Whether <paramref name="target"/> is pinned. Every "show this as proposed" check goes through
    /// here so none of them can quietly fall back to <see cref="Target"/> value equality and disagree
    /// with the list about what is pinned -- see <see cref="IsSameObject"/>.
    /// </summary>
    public static bool IsProposed(ImmutableArray<ProposedObservation> proposals, Target target)
        => FindProposalIndex(proposals, target) >= 0;

    /// <summary>
    /// Whether two targets denote the same celestial object.
    /// <para>
    /// <b>Why this is not <c>==</c>.</b> <see cref="Target"/> is a positional record, so its equality
    /// includes RA/Dec -- and for a solar-system body those are <i>ephemeris values computed at a
    /// particular instant</i>, not identity. A Venus pinned at last night's <c>AstroDark</c> is a
    /// different <see cref="Target"/> value from the Venus resolved for tonight, so value equality
    /// reports them as unrelated objects. That is what let a pinned planet become a zombie proposal:
    /// it stayed in <see cref="PlannerState.Proposals"/> (and on disk) while matching nothing in the
    /// list, so no row was drawn and there was no way to unpin it.
    /// </para>
    /// <para>
    /// For a solar-system body (<c>CatalogIndex.IsSolarSystemObject</c> -- planets, the Moon, Sol,
    /// comets) identity is therefore the <see cref="Target.CatalogIndex"/> alone, and for a meteor shower
    /// likewise. A fixed object is its index AND its position, whatever it is called: a pin keeps the name
    /// it was saved with while the catalogue may name the object otherwise by now. The position stays part
    /// of it because mosaic panels share a catalog index and differ only by their offset centre.
    /// </para>
    /// </summary>
    public static bool IsSameObject(Target a, Target b)
        => a == b
            || (a.CatalogIndex is { } ai && b.CatalogIndex is { } bi && ai == bi
                && (ai.IsSolarSystemObject || ai.IsMeteorShower || (a.RA == b.RA && a.Dec == b.Dec)));

    /// <summary>
    /// The row of <paramref name="rows"/> that shows <paramref name="target"/> (<see cref="IsSameObject"/>, so a pin under its
    /// saved name is found by the object's current one), or -1.
    /// </summary>
    public static int IndexOfRow(IReadOnlyList<ScoredTarget> rows, Target target)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (IsSameObject(rows[i].Target, target))
            {
                return i;
            }
        }

        return -1;
    }

    public static void AddProposal(PlannerState state, int tonightsBestIndex, ObservationPriority priority = ObservationPriority.Normal)
    {
        if (tonightsBestIndex < 0 || tonightsBestIndex >= state.TonightsBest.Length)
        {
            return;
        }

        var scored = state.TonightsBest[tonightsBestIndex];
        var target = scored.Target;

        // Don't add duplicates. Object-wise (see IsSameObject) so re-pinning a planet whose ephemeris
        // position has since moved is a no-op rather than a second pin for the same body.
        if (IsProposed(state.Proposals, target))
        {
            return;
        }

        if (!CanPin(state, target))
        {
            return;
        }

        state.Proposals = state.Proposals.Add(new ProposedObservation(target, scored.ObjectType, Priority: priority));
        SortProposalsByPeakTime(state);
        RecomputeHandoffSliders(state);
        state.IsDirty = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Removes a proposal by index.
    /// </summary>
    public static void RemoveProposal(PlannerState state, int proposalIndex)
    {
        if (proposalIndex < 0 || proposalIndex >= state.Proposals.Length)
        {
            return;
        }

        state.Proposals = state.Proposals.RemoveAt(proposalIndex);
        // No sort needed after removal: order is preserved
        RecomputeHandoffSliders(state);
        state.IsDirty = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Toggles a target: if already proposed, removes it; otherwise adds it.
    /// </summary>
    /// <param name="followPinnedSelection">
    /// When true and this call PINS the target, moves <see cref="PlannerState.SelectedTargetIndex"/>
    /// to the target's new row in the pinned-first filtered list (i.e. the cursor follows the object
    /// you just pinned into the pinned section at the top). The GUI/TUI planner tabs -- which navigate
    /// the reordered <see cref="GetFilteredTargets"/> list -- pass true so the selection doesn't get
    /// left at the old index with an unrelated target sliding under it. The <c>plan</c> CLI navigates
    /// the un-reordered <see cref="PlannerState.TonightsBest"/> directly (same index keeps the same
    /// object under the cursor), so it leaves this false. Ignored on an unpin.
    /// </param>
    public static void ToggleProposal(PlannerState state, Target target, ObservationPriority priority = ObservationPriority.Normal, bool followPinnedSelection = false)
    {
        var existingIndex = FindProposalIndex(state.Proposals, target);
        if (existingIndex < 0 && !CanPin(state, target))
        {
            return;
        }

        var justPinned = existingIndex < 0;
        if (existingIndex >= 0)
        {
            state.Proposals = state.Proposals.RemoveAt(existingIndex);
        }
        else
        {
            var objType = state.ScoredTargets.TryGetValue(target, out var st) ? st.ObjectType : ObjectType.Unknown;
            state.Proposals = state.Proposals.Add(new ProposedObservation(target, objType, Priority: priority));
            SortProposalsByPeakTime(state);
        }
        RecomputeHandoffSliders(state);

        var filtered = GetFilteredTargets(state);

        // On a pin (when the caller opts in) the cursor follows the target to its slot in the
        // pinned section, rather than staying at the old index where the target that shifted up
        // after the pinned-to-top reorder would appear under it.
        var followed = false;
        if (justPinned && followPinnedSelection)
        {
            for (var i = 0; i < filtered.Count; i++)
            {
                if (IsSameObject(filtered[i].Target, target))
                {
                    state.SelectedTargetIndex = i;
                    followed = true;
                    break;
                }
            }
        }

        // Otherwise clamp selection to valid range: cursor stays put so the next item in the
        // list naturally appears under it (the unpin path, and the no-follow CLI path).
        if (!followed && state.SelectedTargetIndex >= filtered.Count)
        {
            state.SelectedTargetIndex = Math.Max(0, filtered.Count - 1);
        }

        state.IsDirty = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Toggle-pin a target that originated outside the planner (e.g. sky-map
    /// click-to-pin). Unpins if already in <see cref="PlannerState.Proposals"/>;
    /// otherwise scores + profiles it so the planner chart can render its curve,
    /// then pins. The transform may be null (site not yet resolved); the pin
    /// still happens, but without a score the planner falls back to Unknown.
    /// </summary>
    public static void TogglePinFromExternal(
        PlannerState state,
        ICelestialObjectDB db,
        Transform? transform,
        Target target,
        ObjectType objectType,
        ObservationPriority priority = ObservationPriority.Normal)
    {
        var existingIndex = FindProposalIndex(state.Proposals, target);
        if (existingIndex >= 0)
        {
            state.Proposals = state.Proposals.RemoveAt(existingIndex);
            RecomputeHandoffSliders(state);
            state.IsDirty = true;
            state.NeedsRedraw = true;
            return;
        }

        if (!CanPin(state, target))
        {
            return;
        }

        if (transform is not null && !state.ScoredTargets.ContainsKey(target))
        {
            var scored = ObservationScheduler.ScoreTarget(target, transform,
                state.AstroDark, state.AstroTwilight, state.MinHeightAboveHorizon, objectType);
            state.ScoredTargets = state.ScoredTargets.SetItem(target, scored);

            if (!state.AltitudeProfiles.ContainsKey(target))
            {
                var (astroms, times) = EnsureAstromGrid(state, transform);
                state.AltitudeProfiles = state.AltitudeProfiles.SetItem(target,
                    ComputeFineAltitudeProfileFast(
                        target, astroms, times, transform.SiteLatitude, transform.SiteLongitude));
            }
            PopulateTargetAlias(state, db, target);
        }

        state.Proposals = state.Proposals.Add(new ProposedObservation(target, objectType, Priority: priority));
        SortProposalsByPeakTime(state);
        RecomputeHandoffSliders(state);
        state.IsDirty = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Sets the exposure <paramref name="target"/> is taken at, or null for none of its own, and asks for the plan to be saved: an exposure set on
    /// the Session tab used to last until the program closed. Nothing happens where <paramref name="proposalIndex"/> holds another target by now,
    /// since the plan can change under a field that is open on it.
    /// </summary>
    public static void SetSubExposure(PlannerState state, int proposalIndex, Target target, TimeSpan? subExposure)
    {
        var proposals = state.Proposals;
        if (proposalIndex < 0 || proposalIndex >= proposals.Length || !IsSameObject(proposals[proposalIndex].Target, target)
            || proposals[proposalIndex].SubExposure == subExposure)
        {
            return;
        }

        state.Proposals = proposals.SetItem(proposalIndex, proposals[proposalIndex] with { SubExposure = subExposure });
        state.IsDirty = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Cycles the priority of a proposal.
    /// </summary>
    public static void CyclePriority(PlannerState state, int proposalIndex)
    {
        if (proposalIndex < 0 || proposalIndex >= state.Proposals.Length)
        {
            return;
        }

        var p = state.Proposals[proposalIndex];
        var nextPriority = p.Priority switch
        {
            ObservationPriority.High => ObservationPriority.Normal,
            ObservationPriority.Normal => ObservationPriority.Low,
            ObservationPriority.Low => ObservationPriority.Spare,
            _ => ObservationPriority.High
        };
        state.Proposals = state.Proposals.SetItem(proposalIndex, p with { Priority = nextPriority });
        // Schedule (on SessionTabState) becomes stale: rebuilt on demand via "Build Schedule"
        state.IsDirty = true;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Recomputes handoff slider positions between adjacent pinned targets.
    /// Sliders default to where the altitude curves of adjacent targets intersect.
    /// Also computes conflict flags for targets with overlapping peak windows.
    /// </summary>
    public static void RecomputeHandoffSliders(PlannerState state)
    {
        // A comet's pin carries a POSITION resolved when it was pinned, and a comet moves; a pin from
        // last week points at empty sky. Refreshed here rather than at render time because this hook
        // runs on every proposal change and every recompute (bounded), while the row is drawn every
        // frame -- and the sky-map marker is separately live to the second already.
        RefreshCometProposalPositions(state);
        RefreshMeteorShowerProposalPositions(state);

        // Shared post-proposal-change hook (called from every add/remove/toggle/commit/reorder path):
        // re-derive the smart framing groups here too, BEFORE the pinnedCount < 2 early return below --
        // a single pinned target still forms a group when it co-frames a discovered neighbour (M8 -> M20).
        ComputeFramingGroups(state);

        // Get sorted pinned targets (call GetFilteredTargets to update PinnedCount)
        var filtered = GetFilteredTargets(state);
        var pinnedCount = state.PinnedCount;

        state.HandoffSliders = [];
        state.PinnedTargetConflicts = new bool[pinnedCount];

        if (pinnedCount < 2)
        {
            return;
        }

        var minSlot = TimeSpan.FromMinutes(15);

        // Build into a local then publish atomically -- this runs on the background
        // InitializePlannerAsync thread while the render thread reads HandoffSliders, so the
        // collection must never be observed mid-mutation (see CLAUDE.md shared-UI-state rule).
        var slidersBuilder = ImmutableArray.CreateBuilder<DateTimeOffset>(pinnedCount - 1);

        for (var i = 0; i < pinnedCount - 1; i++)
        {
            var targetA = filtered[i].Target;
            var targetB = filtered[i + 1].Target;

            var slider = FindCurveIntersection(state, targetA, targetB);

            // Ensure sliders are monotonically increasing with minimum gap
            var minTime = i > 0 ? slidersBuilder[i - 1] + minSlot : state.AstroDark + minSlot;
            var maxTime = state.AstroTwilight - minSlot * (pinnedCount - 1 - i);
            if (slider < minTime) slider = minTime;
            if (slider > maxTime) slider = maxTime;

            slidersBuilder.Add(slider);

            // Conflict: check if actual peak altitude times are within 1 hour
            var peakTimeA = state.AltitudeProfiles.TryGetValue(filtered[i].Target, out var profA) && profA.Count > 0
                ? profA.MaxBy(p => p.Alt).Time : filtered[i].OptimalStart;
            var peakTimeB = state.AltitudeProfiles.TryGetValue(filtered[i + 1].Target, out var profB) && profB.Count > 0
                ? profB.MaxBy(p => p.Alt).Time : filtered[i + 1].OptimalStart;
            var peakSeparation = Math.Abs((peakTimeB - peakTimeA).TotalHours);

            if (peakSeparation < 1.0)
            {
                state.PinnedTargetConflicts[i] = true;
                state.PinnedTargetConflicts[i + 1] = true;
            }
        }

        state.HandoffSliders = slidersBuilder.ToImmutable();

        // Flag targets whose allocated window is very small (< 1.5 hours)
        for (var i = 0; i < pinnedCount; i++)
        {
            var windowStart = i == 0 ? state.AstroDark
                : i - 1 < state.HandoffSliders.Length ? state.HandoffSliders[i - 1] : state.AstroDark;
            var windowEnd = i >= pinnedCount - 1 || i >= state.HandoffSliders.Length
                ? state.AstroTwilight : state.HandoffSliders[i];
            var allocatedHours = (windowEnd - windowStart).TotalHours;

            if (allocatedHours < 1.5)
            {
                state.PinnedTargetConflicts[i] = true;
            }
        }
    }

    /// <summary>
    /// Finds where two targets' altitude curves intersect during the night.
    /// Falls back to the midpoint between their optimal starts.
    /// </summary>
    private static DateTimeOffset FindCurveIntersection(PlannerState state, Target a, Target b)
    {
        if (state.AltitudeProfiles.TryGetValue(a, out var profileA)
            && state.AltitudeProfiles.TryGetValue(b, out var profileB)
            && profileA.Count >= 2 && profileB.Count >= 2)
        {
            // Both profiles have the same time steps, find where altA - altB changes sign
            var minCount = Math.Min(profileA.Count, profileB.Count);
            for (var k = 0; k < minCount - 1; k++)
            {
                var diffK = profileA[k].Alt - profileB[k].Alt;
                var diffK1 = profileA[k + 1].Alt - profileB[k + 1].Alt;

                // Sign change → curves cross between k and k+1
                if (diffK >= 0 && diffK1 < 0 || diffK <= 0 && diffK1 > 0)
                {
                    // Linear interpolation for exact crossing time
                    var fraction = Math.Abs(diffK) / (Math.Abs(diffK) + Math.Abs(diffK1));
                    var tK = profileA[k].Time;
                    var tK1 = profileA[k + 1].Time;
                    var crossTime = tK + TimeSpan.FromSeconds((tK1 - tK).TotalSeconds * fraction);

                    // Only use if within the dark window
                    if (crossTime >= state.AstroDark && crossTime <= state.AstroTwilight)
                    {
                        return crossTime;
                    }
                }
            }
        }

        // Fallback: midpoint between optimal starts
        var scoredA = state.ScoredTargets.TryGetValue(a, out var sA) ? sA : default;
        var scoredB = state.ScoredTargets.TryGetValue(b, out var sB) ? sB : default;
        if (scoredA.Target != default && scoredB.Target != default)
        {
            var midTicks = (scoredA.OptimalStart.Ticks + scoredB.OptimalStart.Ticks) / 2;
            return new DateTimeOffset(midTicks, scoredA.OptimalStart.Offset);
        }

        // Last resort: midpoint of the dark window
        return state.AstroDark + (state.AstroTwilight - state.AstroDark) / 2;
    }

    /// <summary>
    /// Returns proposals with <see cref="ProposedObservation.ObservationTime"/> populated from
    /// the planner's per-target window: each pinned target's slot between its handoff sliders
    /// (or the dark-window edges for the first/last target), then clipped to when the target
    /// is at or above <see cref="PlannerState.MinHeightAboveHorizon"/> (the horizon-cut slice).
    /// <para>
    /// User-set <c>ObservationTime</c> (non-null) is preserved, only nulls are filled in. So
    /// <c>defaultObservationTime</c> in <see cref="BuildSchedule"/> becomes a true fallback,
    /// only firing when neither the user nor the planner has a window for the target.
    /// </para>
    /// <para>
    /// Slider order matches the peak-time ordering produced by <see cref="GetFilteredTargets"/>,
    /// not the raw <see cref="PlannerState.Proposals"/> order; keep the two in sync.
    /// </para>
    /// </summary>
    public static ImmutableArray<ProposedObservation> ApplyHandoffWindows(PlannerState state)
    {
        var proposals = state.Proposals;
        if (proposals.IsEmpty)
        {
            return proposals;
        }

        // Filtered list is in peak-time order; HandoffSliders[i] is the boundary between
        // filtered[i] and filtered[i+1]. Calling GetFilteredTargets refreshes PinnedCount.
        var filtered = GetFilteredTargets(state);
        var pinnedCount = state.PinnedCount;
        if (pinnedCount == 0)
        {
            return proposals;
        }

        // Per-target window duration map: target → (visible time within slider window)
        var windowByTarget = new Dictionary<Target, TimeSpan>(pinnedCount);
        for (var i = 0; i < pinnedCount; i++)
        {
            var target = filtered[i].Target;

            var windowStart = i == 0
                ? state.AstroDark
                : i - 1 < state.HandoffSliders.Length ? state.HandoffSliders[i - 1] : state.AstroDark;
            var windowEnd = i >= pinnedCount - 1 || i >= state.HandoffSliders.Length
                ? state.AstroTwilight
                : state.HandoffSliders[i];

            windowByTarget[target] = ComputeVisibleTimeInWindow(
                target, windowStart, windowEnd, state.MinHeightAboveHorizon, state.AltitudeProfiles);
        }

        var builder = ImmutableArray.CreateBuilder<ProposedObservation>(proposals.Length);
        foreach (var p in proposals)
        {
            if (p.ObservationTime is null
                && windowByTarget.TryGetValue(p.Target, out var w)
                && w > TimeSpan.Zero)
            {
                builder.Add(p with { ObservationTime = w });
            }
            else
            {
                builder.Add(p);
            }
        }
        return builder.ToImmutable();
    }

    /// <summary>
    /// Sums the time within <c>[windowStart, windowEnd]</c> during which <paramref name="target"/>'s
    /// altitude is at or above <paramref name="minAlt"/>. Walks the sampled altitude profile and
    /// linearly interpolates each segment, including the horizon-crossing point so the result
    /// is correct down to the sample resolution (~15 min) regardless of where the rise/set
    /// transition lands inside a sample interval.
    /// <para>
    /// Returns <c>windowEnd - windowStart</c> when no profile exists for the target; keeps a
    /// freshly-pinned target without a recomputed profile from collapsing to zero allocation.
    /// </para>
    /// </summary>
    public static TimeSpan ComputeVisibleTimeInWindow(
        Target target,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        byte minAlt,
        ImmutableDictionary<Target, List<(DateTimeOffset Time, double Alt)>> profiles)
    {
        if (windowEnd <= windowStart)
        {
            return TimeSpan.Zero;
        }

        if (!profiles.TryGetValue(target, out var profile) || profile.Count < 2)
        {
            return windowEnd - windowStart;
        }

        var total = TimeSpan.Zero;
        for (var k = 0; k < profile.Count - 1; k++)
        {
            var (t0, a0) = profile[k];
            var (t1, a1) = profile[k + 1];

            // Skip segments entirely outside the window
            if (t1 <= windowStart) continue;
            if (t0 >= windowEnd) break;

            // Clip segment to window and interpolate the boundary altitudes
            var clipStart = t0 < windowStart ? windowStart : t0;
            var clipEnd = t1 > windowEnd ? windowEnd : t1;
            var span = (t1 - t0).TotalSeconds;
            if (span <= 0) continue;

            var altStart = a0 + (a1 - a0) * ((clipStart - t0).TotalSeconds / span);
            var altEnd = a0 + (a1 - a0) * ((clipEnd - t0).TotalSeconds / span);

            var clipDuration = clipEnd - clipStart;

            if (altStart >= minAlt && altEnd >= minAlt)
            {
                total += clipDuration;
            }
            else if (altStart >= minAlt && altEnd < minAlt)
            {
                // Setting through the cut: accumulate up to crossing
                var f = (minAlt - altStart) / (altEnd - altStart);
                total += TimeSpan.FromSeconds(clipDuration.TotalSeconds * f);
            }
            else if (altStart < minAlt && altEnd >= minAlt)
            {
                // Rising through the cut: accumulate from crossing to end
                var f = (minAlt - altStart) / (altEnd - altStart);
                total += TimeSpan.FromSeconds(clipDuration.TotalSeconds * (1 - f));
            }
            // else: both below the cut; nothing to add
        }

        return total;
    }

    /// <summary>
    /// Runs the scheduler on current proposals and stores the result on <paramref name="sessionState"/>.
    /// Per-target observation windows come from <see cref="ApplyHandoffWindows"/>;
    /// <paramref name="defaultObservationTime"/> is only the fallback for proposals without a slider window.
    /// </summary>
    /// <summary>
    /// Recomputes <see cref="PlannerState.FramingGroups"/> from the current proposals + sensor FOV:
    /// the pinned targets plus catalogued neighbours that share one sensor frame (e.g. M8 + M20).
    /// Clears the groups (leaving the ungrouped path byte-identical) when the FOV is unknown, the
    /// catalog isn't loaded, or there are no proposals. Grid-local discovery via
    /// <see cref="FramingPlanner.BuildGroups"/>, so it is safe to call on every pin change.
    /// </summary>
    public static void ComputeFramingGroups(PlannerState state)
    {
        if (state.SensorFovDeg is not { WidthDeg: > 0, HeightDeg: > 0 } fov
            || state.ObjectDb is not { } db
            || state.Proposals.Length == 0)
        {
            state.FramingGroups = [];
            return;
        }

        var seeds = new Target[state.Proposals.Length];
        for (var i = 0; i < seeds.Length; i++)
        {
            seeds[i] = state.Proposals[i].Target;
        }

        // EmitSingletons:false -> only genuine multi-target frames surface; ungrouped proposals stay as
        // themselves and schedule unchanged.
        state.FramingGroups = FramingPlanner.BuildGroups(db, fov, seeds, new FramingOptions(EmitSingletons: false));
    }

    public static void BuildSchedule(
        PlannerState state,
        SessionTabState sessionState,
        Transform transform,
        int? defaultGain,
        int? defaultOffset,
        TimeSpan defaultSubExposure,
        TimeSpan defaultObservationTime,
        IReadOnlyList<InstalledFilter>? availableFilters = null,
        OpticalDesign opticalDesign = OpticalDesign.Unknown)
    {
        if (state.Proposals.Length == 0)
        {
            sessionState.Schedule = null;
            state.NeedsRedraw = true;
            return;
        }

        // Refresh framing groups so the schedule reflects the current pins + FOV even if the FOV was
        // captured (camera connected) after the last pin change.
        ComputeFramingGroups(state);

        // Project per-target slider windows into ProposedObservation.ObservationTime so the
        // scheduler honours the handoff layout instead of falling back to defaultObservationTime
        // for every target.
        var proposalsWithWindows = ApplyHandoffWindows(state);

        // Collapse co-framed proposals into one pointing per multi-target group (M8 + M20 -> a single
        // centroid observation). Identity transform when there are no groups, so the ungrouped schedule
        // is unchanged.
        var scheduledProposals = FramingPlanner.CollapseForSchedule(proposalsWithWindows.AsSpan(), state.FramingGroups);

        sessionState.Schedule = ObservationScheduler.Schedule(
            scheduledProposals.AsSpan(),
            transform,
            state.AstroDark,
            state.AstroTwilight,
            state.MinHeightAboveHorizon,
            defaultGain,
            defaultOffset,
            defaultSubExposure,
            defaultObservationTime,
            availableFilters: availableFilters,
            opticalDesign: opticalDesign);

        state.NeedsRedraw = true;
        sessionState.NeedsRedraw = true;
    }

    /// <summary>
    /// Formats the TonightsBest list as lines for non-interactive output.
    /// </summary>
    /// <summary>
    /// Normalizes a score to a 0.5–5.0★ rating using log-scale compression.
    /// Preserves relative differences while compressing the steep drop-off
    /// typical of astronomical target scoring.
    /// </summary>
    public static float ScoreToRating(double score, double maxScore)
    {
        if (maxScore <= 0 || score <= 0) return 0.5f;
        // Log-scale: ratio in log space, mapped to 0.5–5.0
        var logRatio = Math.Log(1 + score) / Math.Log(1 + maxScore);
        return Math.Max(0.5f, (float)(logRatio * 4.5 + 0.5));
    }

    public static IReadOnlyList<string> FormatTonightsBestLines(PlannerState state, int maxLines = 30)
    {
        var maxScore = state.TonightsBest.Length > 0 ? state.TonightsBest[0].CombinedScore : 1.0;

        var lines = new List<string>
        {
            $" # | {"Target",-20} | {"Type",-10} | {"Alt",4} | {"Window",-13} | {"Rating",5}",
            new string('-', 72)
        };

        for (var i = 0; i < Math.Min(state.TonightsBest.Length, maxLines); i++)
        {
            var s = state.TonightsBest[i];
            var proposed = IsProposed(state.Proposals, s.Target) ? "*" : " ";
            var typeName = ColumnText.Of(s.Target.CatalogIndex?.ToCatalog().ToString() ?? "?", 10);

            var window = $"{s.OptimalStart.ToOffset(state.SiteTimeZone):HH:mm}-{(s.OptimalStart + s.OptimalDuration).ToOffset(state.SiteTimeZone):HH:mm}";
            var rating = ScoreToRating(s.CombinedScore, maxScore);

            lines.Add($"{proposed}{i + 1,2} | {s.Target.Name,-20} | {typeName,-10} | {s.OptimalAltitude,3:F0}° | {window,-13} | {rating,4:F1}\u2605");
        }

        return lines;
    }

    /// <summary>
    /// Formats the schedule as lines for non-interactive output.
    /// </summary>
    public static IReadOnlyList<string> FormatScheduleLines(SessionTabState sessionState, TimeSpan siteTimeZone)
    {
        if (sessionState.Schedule is not { Count: > 0 } schedule)
        {
            return ["No schedule computed. Build schedule from the Session tab."];
        }

        var lines = new List<string>
        {
            $"Schedule: {schedule.Count} observations",
            $" # | {"Target",-20} | {"Priority",-8} | {"Start",-5} | {"End",-5} | {"Dur",4} | Flip",
            new string('-', 72)
        };

        for (var i = 0; i < schedule.Count; i++)
        {
            var obs = schedule[i];
            var end = obs.Start + obs.Duration;
            var flip = obs.AcrossMeridian ? "yes" : "no";
            lines.Add($"{i + 1,2} | {obs.Target.Name,-20} | {obs.Priority,-8} | {obs.Start.ToOffset(siteTimeZone):HH:mm} | {end.ToOffset(siteTimeZone):HH:mm} | {obs.Duration.TotalMinutes,3:F0}m | {flip}");

            var spares = schedule.GetSparesForSlot(i);
            if (!spares.IsEmpty)
            {
                foreach (var spare in spares)
                {
                    lines.Add($"   |   spare: {spare.Target.Name}");
                }
            }
        }

        return lines;
    }

    // --- Private helpers ---

    private static void ComputeTwilightBoundaries(
        PlannerState state, Transform transform,
        DateTimeOffset astroDark, DateTimeOffset astroTwilight)
    {
        var eveningDate = astroDark.AddHours(-12);
        var eveningDayStart = new DateTimeOffset(eveningDate.Date, eveningDate.Offset);
        var morningDayStart = new DateTimeOffset(astroTwilight.Date, astroTwilight.Offset);

        // Evening SET events (dusk)
        transform.DateTimeOffset = eveningDayStart;
        var (_, _, civilS) = transform.EventTimes(EventType.CivilTwilight);
        if (civilS is { Count: >= 1 })
        {
            state.CivilSet = eveningDayStart + civilS[0];
        }

        transform.DateTimeOffset = eveningDayStart;
        var (_, _, nautS) = transform.EventTimes(EventType.NauticalTwilight);
        if (nautS is { Count: >= 1 })
        {
            state.NauticalSet = eveningDayStart + nautS[0];
        }

        // Morning RISE events (dawn)
        transform.DateTimeOffset = morningDayStart;
        var (_, civilR, _) = transform.EventTimes(EventType.CivilTwilight);
        if (civilR is { Count: >= 1 })
        {
            state.CivilRise = morningDayStart + civilR[0];
        }

        transform.DateTimeOffset = morningDayStart;
        var (_, nautR, _) = transform.EventTimes(EventType.NauticalTwilight);
        if (nautR is { Count: >= 1 })
        {
            state.NauticalRise = morningDayStart + nautR[0];
        }
    }

    private static (Astrom[] Astroms, DateTimeOffset[] Times) EnsureAstromGrid(PlannerState state, Transform transform)
    {
        return state.CachedAstromGrid ??= ComputeAstromGrid(state, transform);
    }

    private static (Astrom[] Astroms, DateTimeOffset[] Times) ComputeAstromGrid(PlannerState state, Transform transform)
    {
        var start = state.CivilSet ?? state.AstroDark - TimeSpan.FromHours(1);
        var end = state.CivilRise ?? state.AstroTwilight + TimeSpan.FromHours(1);
        start -= TimeSpan.FromMinutes(15);
        end += TimeSpan.FromMinutes(15);
        return ObservationScheduler.PrecomputeAstromGrid(
            start, end, transform.SiteLatitude, transform.SiteLongitude, transform.SiteElevation);
    }

    /// <summary>
    /// Fast altitude profile using precomputed Astrom grid; no per-sample SOFA overhead.
    /// </summary>
    /// <summary>
    /// Computes the Moon's altitude profile and phase for the planning night.
    /// </summary>
    internal static void ComputeMoonData(PlannerState state, Transform transform)
    {
        var tStart = state.CivilSet ?? state.AstroDark - TimeSpan.FromHours(1);
        var tEnd = state.CivilRise ?? state.AstroTwilight + TimeSpan.FromHours(1);

        // Altitude profile: sample every 10 minutes
        var profile = new List<(DateTimeOffset Time, double Alt)>();
        var step = TimeSpan.FromMinutes(10);
        for (var t = tStart; t <= tEnd; t += step)
        {
            if (VSOP87a.Reduce(CatalogIndex.Moon, t, transform.SiteLatitude, transform.SiteLongitude,
                    out _, out _, out _, out var alt, out _))
            {
                profile.Add((t, alt));
            }
        }
        state.MoonAltitudeProfile = profile;

        // Phase: compute at mid-night
        var midNight = state.AstroDark + (state.AstroTwilight - state.AstroDark) / 2;
        var jd = midNight.ToJulian();
        var (illumination, waxing) = MeeusMoon.GetPhase(jd);
        state.MoonIllumination = illumination;
        state.MoonWaxing = waxing;
        state.MoonPhaseEmoji = MeeusMoon.GetPhaseEmoji(illumination, waxing, transform.SiteLatitude < 0);
    }

    private static List<(DateTimeOffset Time, double Alt)> ComputeFineAltitudeProfileFast(
        Target target, Astrom[] astroms, DateTimeOffset[] times,
        double siteLat, double siteLong)
    {
        var profile = new List<(DateTimeOffset Time, double Alt)>(astroms.Length);

        // For planets, fall back to VSOP87 (they move)
        if (target.CatalogIndex is { } catIdx
            && VSOP87a.GetBody(catIdx, 0, stackalloc double[3]))
        {
            foreach (var t in times)
            {
                if (VSOP87a.Reduce(catIdx, t, siteLat, siteLong,
                    out _, out _, out _, out var planetAlt, out _))
                {
                    profile.Add((t, planetAlt));
                }
            }
            return profile;
        }

        // Fixed objects: use precomputed Astrom for fast altitude calculation
        for (var i = 0; i < astroms.Length; i++)
        {
            var alt = SOFAHelpers.AltitudeFromAstrom(target.RA, target.Dec, in astroms[i]);
            profile.Add((times[i], alt));
        }

        return profile;
    }
}
