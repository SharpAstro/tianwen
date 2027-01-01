using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using DIR.Lib;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Astrometry.MeteorShowers;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Pure helpers for the F3 sky-map search modal. Renderer-agnostic; 
/// shared by <c>SkyMapTab</c> (CPU fallback + TUI) and <c>VkSkyMapTab</c> (GPU).
/// </summary>
public static class SkyMapSearchActions
{
    /// <summary>Max rows shown in the Object-tab results list.</summary>
    public const int MaxResults = 30;

    /// <summary>Whether enough is typed to be looked for: two letters, an apostrophe not counted.</summary>
    internal static bool IsEnoughToLookFor(string typed)
        => !string.IsNullOrWhiteSpace(typed) && WithoutApostrophes(WithStraightApostrophes(typed)).Length >= 2;

    // Pixel distance (screen-space) within which a click on the sky map snaps
    // to a nearby catalog object. 20 px matches Stellarium's default feel; 
    // precise enough for stars, forgiving enough for DSO clicks.
    private const float ClickToleranceScreenPx = 20f;

    /// <summary>
    /// How far from its centre the pointer is ON a small object's marker: the 8 px circle the overlay
    /// draws a shapeless object with (<c>OverlayCandidateMarker.Circle</c>), plus 4 px of slop. Also the
    /// floor for a shaped object whose drawn ellipse is smaller than that, which at a wide field is most
    /// of them. In the same unscaled screen pixels as <see cref="ClickToleranceScreenPx"/>.
    /// </summary>
    private const float MarkerHitRadiusPx = 12f;

    /// <summary>
    /// Open the modal and lazily build the search index from the loaded catalog, merged with the comet set
    /// (designations + common names). Idempotent: repeat opens just re-focus the search box, but the index
    /// is rebuilt if the comet repository has since loaded (it loads in the background after startup, so the
    /// first open may predate it).
    /// </summary>
    /// <param name="focus">
    /// Who has the keyboard. Taken as a parameter rather than left to the caller to arrange afterwards,
    /// because "open the search box" and "the search box has the keyboard" are one act: this used to
    /// <c>Activate()</c> the field by hand here and leave each host to move focus separately, which is the
    /// second answer to "which field is live" that <see cref="TextInputFocus"/> exists to prevent.
    /// </param>
    public static void OpenSearch(
        SkyMapSearchState search, ICelestialObjectDB db, TextInputFocus focus, ICometRepository? comets = null)
    {
        search.IsOpen = true;
        EnsureSearchIndex(search, db, comets);

        // Seeded with the box's own value, which is what selects it: opening a search means "search for
        // something else", so the first keystroke should replace what is in there rather than append to
        // it. One call, because seeding and selecting are one act -- this used to be a Focus followed by
        // the caller's own SelectAll, which is the arrangement DIR.Lib 9.2 closed.
        focus.Focus(search.SearchInput, search.SearchInput.Text);
    }

    // Build the index once per catalog load. The autocomplete list is canonical + common names
    // (~200 K entries); comets add a few thousand more. Rebuild if comets arrived after the first open.
    // Never from a catalog that is still loading (ICelestialObjectDB.IsInitialized says why): the window can be
    // open by then, and an index of the few entries there were would have stayed for the whole session. So the
    // first letter after the load asks here too.
    private static void EnsureSearchIndex(SkyMapSearchState search, ICelestialObjectDB db, ICometRepository? comets)
    {
        var cometsPending = comets is { All.Length: > 0 } && search.CometEntries.Count == 0;
        if (db.IsInitialized && (search.SearchIndex.IsDefaultOrEmpty || cometsPending))
        {
            search.SearchIndex = BuildSearchIndex(search, db, comets);
        }
    }

    // Merge the catalog autocomplete list with comet designations + common names, keeping the result sorted
    // ordinal-ignore-case (FilterResults binary-searches it). Each comet contributes up to two searchable
    // keys (canonical + common name), both routed to its index via SkyMapSearchState.CometEntries.
    private static ImmutableArray<string> BuildSearchIndex(SkyMapSearchState search, ICelestialObjectDB db, ICometRepository? comets)
    {
        var entries = new List<string>();
        search.CometEntries.Clear();

        // Register a searchable comet key -> (index, full display label). Deduped, appended to the sorted
        // index. The display is always the "designation (common name)" form whichever key matched.
        void AddCometKey(string key, CatalogIndex idx, string display)
        {
            if (search.CometEntries.TryAdd(key, (idx, display)))
            {
                entries.Add(key);
            }
        }

        // Only the spellings that identify ONE comet go in the 1:1 map. A bare common name is SBDB's
        // discoverer field, shared by 3,563 of 4,069 comets ("Tempel" is eight, "SOHO" is 1,465), so
        // putting it here meant TryAdd kept the first and silently swallowed the rest -- searching
        // "Tempel" offered exactly one comet and 10P was reachable only by typing its designation.
        // Ambiguous names are matched by ShortlistComets below instead, which can return all of them.
        var aliases = ImmutableArray.CreateBuilder<(string Alias, CatalogIndex Index, string Display)>();
        foreach (var el in comets?.All ?? [])
        {
            if (el.CatalogIndex is not { } idx)
            {
                continue;
            }

            var canonical = el.Designation.ToCanonical();
            var display = el.DisplayName;
            AddCometKey(canonical, idx, display);
            if (el.CommonName is { Length: > 0 } commonName)
            {
                AddCometKey($"{canonical} ({commonName})", idx, display);
                AddCometKey($"{canonical}/{commonName}", idx, display);
                aliases.Add((WithoutApostrophes(commonName), idx, display));
            }
        }
        search.CometAliases = aliases.DrainToImmutable();

        var names = ImmutableArray.CreateBuilder<(string Bare, string Name)>();
        foreach (var name in db.CommonNames)
        {
            names.Add((WithoutApostrophes(name), name));
        }

        // Meteor showers are events in a static table, not in the DB: their names go in the index and resolve through
        // MeteorShowerIdentity (a real catalogue entry of the same spelling still wins, as for a comet).
        foreach (var shower in MeteorShowerTable.All)
        {
            entries.Add(shower.Name);
            names.Add((WithoutApostrophes(shower.Name), shower.Name));
        }

        search.Names = names.DrainToImmutable();
        return ImmutableCollectionsMarshal.AsImmutableArray(SortedNames.With(db.CreateAutoCompleteList(), entries));
    }

    /// <summary>
    /// What was typed, with every kind of apostrophe as the straight one the names are stored with: a tablet's keyboard types the
    /// curly one by itself.
    /// </summary>
    private static string WithStraightApostrophes(string typed)
        => typed.Replace('\u2019', '\'').Replace('\u2018', '\'').Replace('\u02BC', '\'').Replace('\u00B4', '\'').Replace('`', '\'');

    // A person leaves the sign out as often as not, so the names are compared without it on both sides.
    private static string WithoutApostrophes(string name) => name.Replace("'", "");

    /// <summary>Close the modal. Keeps the info panel so the user still sees the selection.</summary>
    /// <param name="focus">
    /// Who has the keyboard, for the same reason <see cref="OpenSearch"/> takes it: closing the search
    /// box and the search box giving up the keyboard are one act. This used to <c>Deactivate()</c> the
    /// field directly and leave each host to blur separately afterwards -- two answers to "which field
    /// is live", which is what <see cref="TextInputFocus"/> exists to prevent, and both hosts really did
    /// carry the second one.
    /// <para>
    /// <see cref="TextInputFocus.BlurIfFocused"/> rather than <c>Blur()</c>, because this is reachable
    /// from a DEEP LINK (<see cref="TrySelectByToken"/>) where the modal was never opened and some other
    /// field may hold the keyboard. An unconditional blur would take it away from them.
    /// </para>
    /// </param>
    public static void CloseSearch(SkyMapSearchState search, TextInputFocus focus)
    {
        search.IsOpen = false;
        focus.BlurIfFocused(search.SearchInput);
    }

    /// <summary>
    /// Resolve the search results for <paramref name="typed"/> from the catalog + comet index. With
    /// Tycho-2 in the catalog the index is ~2.5M entries; we exploit the fact that
    /// <see cref="ICelestialObjectDB.CreateAutoCompleteList"/> returns its entries sorted
    /// ordinal-ignore-case to binary-search the prefix range in O(log N), then scan the contiguous prefix
    /// run for matches. A substring fallback runs only when the prefix scan returns nothing, keeping the
    /// steady-state hot path off the full-array scan. Pure with respect to <paramref name="search"/> (reads
    /// its index + comet map, returns the array) so it can back
    /// <see cref="SkyMapSearchInteraction.Query"/>; the shared <see cref="DIR.Lib.SearchInteraction{TResult}"/>
    /// owns the result list, selected index, and scroll reset.
    /// </summary>
    public static ImmutableArray<SkyMapSearchResult> FilterResults(SkyMapSearchState search, ICelestialObjectDB db, string typed)
    {
        if (!IsEnoughToLookFor(typed))
        {
            return [];
        }

        var query = WithStraightApostrophes(typed);
        var bare = WithoutApostrophes(query);

        // Virtual TYC path: the ~2.5M Tycho-2 stars deliberately don't appear in
        // the autocomplete list (would balloon the sort to ~5M entries with ~120MB
        // of string allocations). Instead, queries that look like "TYC <digits>..."
        // are served by a direct byte[] walk over the catalogue, which decodes a
        // small destination buffer on-the-fly without materialising any noise stars.
        if (TryHandleTycPrefix(db, query, out var tycResults))
        {
            return tycResults;
        }

        EnsureSearchIndex(search, db, comets: null);
        var index = search.SearchIndex;
        var candidates = new List<(string Entry, int Score)>(capacity: MaxResults * 2);

        // 1. Binary-search to find the first entry >= query, then iterate forward
        //    while StartsWith(query) holds. The sorted array means this prefix
        //    range is contiguous -- a couple log2(N) ~ 22 string compares followed
        //    by O(matches) of linear scan.
        ScanPrefix(index, query, candidates);

        // 1a. The index stores each designation in the catalog's OWN canonical spelling, and this
        //     scan is ORDINAL, so a query typed with different separators cannot prefix-match:
        //     "NGC7000" never reaches the stored "NGC 7000", and the substring fallback at step 2
        //     cannot rescue it either, since neither string contains the other. Re-scan using the
        //     canonical spellings of whatever the query parses to.
        //
        //     Parse with TryGetCleanedUpCatalogName rather than normalising here, because the
        //     separator is PER CATALOG and not guessable from the string: ToCanonical gives NGC a
        //     space ("NGC 7000"), Messier none ("M31"), Sharpless a hyphen ("Sh2-155"). Anything
        //     hand-rolled here would re-encode those rules and drift from the parser the moment one
        //     changed. It is also the same method the commit and deep-link paths already resolve
        //     through, which is why THEY always accepted "NGC7000" while the list did not; the two
        //     now agree by construction.
        //
        //     Partial numbers keep working: "NGC700" parses to NGC 700, whose canonical prefix-matches
        //     NGC 700, NGC 7000, NGC 7001 and so on. A query that is not a designation at all (a
        //     common name) simply fails to parse and keeps whatever the raw scan found.
        if (CatalogUtils.TryGetCleanedUpCatalogName(query, out var designation))
        {
            var normal = designation.ToCanonical(CanonicalFormat.Normal);
            if (!normal.Equals(query, StringComparison.OrdinalIgnoreCase))
            {
                ScanPrefix(index, normal, candidates);
            }

            var alternative = designation.ToCanonical(CanonicalFormat.Alternative);
            if (!alternative.Equals(query, StringComparison.OrdinalIgnoreCase)
                && !alternative.Equals(normal, StringComparison.Ordinal))
            {
                ScanPrefix(index, alternative, candidates);
            }
        }

        // 1b. Comet common names, ALWAYS, because they cannot be served by the shared index: a name
        //     like "Tempel" belongs to eight comets and the index holds one string per entry. Bounded
        //     by the comet count (~4 K, and only those with a name), so it is nothing against the
        //     2.5 M-entry catalog scan it sits beside -- and it must not be conditional on the prefix
        //     scan coming up empty the way step 2 is, or a single unrelated catalog entry starting
        //     with the same letters would hide every comet the user was actually searching for.
        //     Emits the DISPLAY string, so the resolve below finds it in CometEntries unchanged.
        foreach (var (alias, _, display) in search.CometAliases)
        {
            var score = NameScore(alias, bare);
            if (score > 0)
            {
                candidates.Add((display, score));
            }
        }

        // 1c. All the names there are, ALWAYS too and for the same reason: "The Running Man Nebula" must not stand hidden behind
        //     the "Running Man Cluster" for not beginning with the words. Anywhere in the name, and with no apostrophe on either
        //     side ("thors helmet"), which the scans above, letter by letter, cannot do.
        foreach (var (withoutApostrophes, name) in search.Names)
        {
            var score = NameScore(withoutApostrophes, bare);
            if (score > 0)
            {
                candidates.Add((name, score));
            }
        }

        // 2. Substring fallback: only run when prefix yielded nothing -- with
        //    259,000 entries a Contains scan is 4 to 7 ms on a desktop (2026-12-28), against 2 ms at most for all of the above, so we skip
        //    it when the prefix already produced anything useful. A part of a name, from 1b or 1c, does not count as
        //    that: "1157" is a part of "LDN 1157 IRS", and of a hundred designations.
        if (candidates.TrueForAll(static c => c.Score <= PartOfNameScore))
        {
            for (var i = 0; i < index.Length; i++)
            {
                var entry = index[i];
                if (entry.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((entry, PartOfNameScore));
                    if (candidates.Count >= MaxResults * 2)
                    {
                        break;
                    }
                }
            }
        }

        // Score DESC, then alphabetical ASC as a stable tie-break so the user
        // sees a predictable ordering of equally-scored entries.
        candidates.Sort(static (a, b) =>
        {
            var c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : string.Compare(a.Entry, b.Entry, StringComparison.OrdinalIgnoreCase);
        });

        // Fill up to MaxResults *results*, rather than walking a fixed MaxResults *candidates*:
        // several entries can resolve to one object (a canonical designation, its alternative
        // spelling and a common name all name the same thing, and now the raw and space-inserted
        // scans can each contribute one), and seenIndices drops the repeats. Capping the walk
        // instead of the output let those duplicates eat visible rows.
        var results = ImmutableArray.CreateBuilder<SkyMapSearchResult>(Math.Min(candidates.Count, MaxResults));
        var seenIndices = new HashSet<CatalogIndex>();
        for (var i = 0; i < candidates.Count && results.Count < MaxResults; i++)
        {
            var entry = candidates[i].Entry;
            // A real catalog object wins a name tie; a comet-only string (designation or common name)
            // resolves through the comet map (comets are ephemeris-computed, not in the object DB).
            if (TryResolveToObject(db, entry, out var obj))
            {
                if (!seenIndices.Add(obj.Index)) continue;
                results.Add(new SkyMapSearchResult(
                    Display: obj.CommonNames.Contains(entry) ? entry : OwnNameThatFits(obj, bare, NameScore(WithoutApostrophes(entry), bare)) ?? entry,
                    Index: obj.Index,
                    ObjType: obj.ObjectType,
                    VMag: (float)obj.V_Mag));
            }
            else if (MeteorShowerIdentity.TryResolve(entry, out var showerHit) && !search.CometEntries.ContainsKey(entry))
            {
                var showerIndex = MeteorShowerIdentity.IndexOf(showerHit);
                if (!seenIndices.Add(showerIndex)) continue;
                results.Add(new SkyMapSearchResult(
                    Display: showerHit.Name,
                    Index: showerIndex,
                    ObjType: ObjectType.MeteorShower,
                    VMag: float.NaN));
            }
            else if (search.CometEntries.TryGetValue(entry, out var cometEntry))
            {
                if (!seenIndices.Add(cometEntry.Index)) continue;
                // Show the full "designation (common name)" label whichever key matched; VMag is
                // time-dependent for a comet, so it's left NaN in the list and resolved live on commit.
                results.Add(new SkyMapSearchResult(
                    Display: cometEntry.Display,
                    Index: cometEntry.Index,
                    ObjType: ObjectType.Comet,
                    VMag: float.NaN));
            }
        }

        return results.ToImmutable();
    }

    /// <summary>
    /// Selects the object named by a single token, the way a deep link or a restored session does:
    /// resolve, centre the view on it, and populate the info panel, exactly as if the user had
    /// searched for it and pressed Enter.
    ///
    /// <para>Resolution order matters. A COMET is tried first, through
    /// <see cref="CometSearchKeys.TryResolve"/>, because comets are not in the object DB and a
    /// designation like <c>10P</c> would otherwise fall through to a catalog lookup that answers
    /// nothing. Everything else goes through the same catalog resolve the search list uses, so a
    /// canonical index, a common name and a Messier number all work.</para>
    ///
    /// <para>Deliberately does NOT need the search index built: a deep link arrives before the user
    /// has ever opened the search modal, and building the ~200 K-entry index to resolve one string
    /// would make the first paint wait on it.</para>
    /// </summary>
    public static bool TrySelectByToken(
        SkyMapSearchState search,
        SkyMapState skyMap,
        ICelestialObjectDB db,
        string token,
        TextInputFocus focus,
        double siteLat, double siteLon,
        DateTimeOffset viewingUtc,
        in SiteContext site,
        ICometRepository? comets = null)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var trimmed = WithStraightApostrophes(token.Trim());
        if (CometSearchKeys.TryResolve(comets, trimmed, out var cometIndex, out var cometDisplay))
        {
            return CommitResult(search, skyMap, db,
                new SkyMapSearchResult(cometDisplay, cometIndex, ObjectType.Comet, float.NaN),
                focus, siteLat, siteLon, viewingUtc, site, comets);
        }

        if (TryResolveToObject(db, trimmed, out var obj))
        {
            return CommitResult(search, skyMap, db,
                new SkyMapSearchResult(trimmed, obj.Index, obj.ObjectType, (float)obj.V_Mag),
                focus, siteLat, siteLon, viewingUtc, site, comets);
        }

        // After the catalogue, as in the search list: a real catalogue entry of the same spelling wins over a shower's name or
        // IAU code (several codes are also constellation abbreviations).
        if (MeteorShowerIdentity.TryResolve(trimmed, out var showerToken))
        {
            return CommitResult(search, skyMap, db,
                new SkyMapSearchResult(showerToken.Name, MeteorShowerIdentity.IndexOf(showerToken), ObjectType.MeteorShower, float.NaN),
                focus, siteLat, siteLon, viewingUtc, site, comets);
        }

        return false;
    }

    /// <summary>
    /// Collect every entry in the sorted <paramref name="index"/> that starts with
    /// <paramref name="query"/>, scored. Binary-searches to the first entry &gt;= the query then walks
    /// the contiguous prefix run, so it is O(log N) plus O(matches). Appends to
    /// <paramref name="candidates"/> rather than returning, because it is run more than once per
    /// query (see the space-inserted second pass in <see cref="FilterResults"/>).
    /// </summary>
    private static void ScanPrefix(ImmutableArray<string> index, string query, List<(string Entry, int Score)> candidates)
    {
        for (var i = LowerBound(index, query); i < index.Length; i++)
        {
            var entry = index[i];
            if (!entry.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                // The sorted order means once StartsWith stops, no later entry
                // can satisfy it either. Stop scanning.
                break;
            }

            // Score the prefix match by whether it covers a complete catalog
            // token (followed by a delimiter or end-of-string) vs sits in the
            // middle of a longer token. The boundary case wins so e.g.
            // "TYC 425" surfaces TYC 425-2502-1 ahead of TYC 4250-1960-1.
            int score;
            if (entry.Length == query.Length)
            {
                score = 100;  // exact
            }
            else
            {
                var next = entry[query.Length];
                score = next is '-' or ' ' or '/' or '.' ? 95 : 80;
            }
            candidates.Add((entry, score));
        }
    }

    /// <summary>How well a name answers a query, in the scale of <see cref="ScanPrefix"/>: the whole name, its beginning, a part of it, or 0.</summary>
    private static int NameScore(string name, string query)
        => name.Length == query.Length && name.Equals(query, StringComparison.OrdinalIgnoreCase) ? 100
            : name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 90
            : name.Contains(query, StringComparison.OrdinalIgnoreCase) ? PartOfNameScore
            : 0;

    /// <summary>The score of an entry that holds the query and does not begin with it.</summary>
    private const int PartOfNameScore = 40;

    /// <summary>
    /// The first of the object's own names that answers the query at least so well, or null. The index holds names an object does not
    /// have itself too (<see cref="ICelestialObjectDB.TryResolveCommonName"/>), and one of those must not stand in the row for the
    /// name everyone knows: "horse" found "Horse head nebula" before "Horsehead Nebula".
    /// </summary>
    private static string? OwnNameThatFits(in CelestialObject obj, string bareQuery, int atLeast)
    {
        string? first = null;
        foreach (var name in obj.CommonNames)
        {
            if (NameScore(WithoutApostrophes(name), bareQuery) is var score && score > 0 && score >= atLeast
                && (first is null || string.Compare(name, first, StringComparison.OrdinalIgnoreCase) < 0))
            {
                first = name;
            }
        }
        return first;
    }

    /// <summary>
    /// Standard lower-bound binary search: returns the index of the first
    /// entry in <paramref name="sorted"/> that is greater-or-equal to
    /// <paramref name="query"/> under <see cref="StringComparison.OrdinalIgnoreCase"/>.
    /// Returns <c>sorted.Length</c> when every entry is strictly less than the
    /// query (i.e. query would insert at the end).
    /// </summary>
    private static int LowerBound(ImmutableArray<string> sorted, string query)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (string.Compare(sorted[mid], query, StringComparison.OrdinalIgnoreCase) < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    /// <summary>
    /// Detect a "TYC ..." (or "TYC..." / "TYC-...") query, strip the catalog tag,
    /// and route to <see cref="ICelestialObjectDB.FindTycho2ByCanonicalPrefix"/>.
    /// Returns true when the query was TYC-shaped (results in <paramref name="results"/>);
    /// false (with empty <paramref name="results"/>) to let the caller continue with the
    /// general autocomplete-list scan.
    /// </summary>
    private static bool TryHandleTycPrefix(ICelestialObjectDB db, string query, out ImmutableArray<SkyMapSearchResult> results)
    {
        results = [];
        var trimmed = query.AsSpan().Trim();
        if (trimmed.Length < 4) return false;  // need at least "TYC" + 1 digit
        if (!trimmed.StartsWith("TYC", StringComparison.OrdinalIgnoreCase)) return false;

        // Allow either whitespace or a stray "-" between TYC and the first
        // digit so "TYC 425", "TYC-425", "TYC425" all work.
        var rest = trimmed[3..].TrimStart();
        if (!rest.IsEmpty && rest[0] == '-')
        {
            rest = rest[1..].TrimStart();
        }
        if (rest.IsEmpty) return false;

        // Allocate a scratch span on the stack -- MaxResults * 2 gives the dedupe
        // step downstream some slack. ~30 records * 16 bytes = ~480 B, well below
        // any stackalloc limit.
        Span<Tycho2PrefixMatch> buf = stackalloc Tycho2PrefixMatch[MaxResults * 2];
        var count = db.FindTycho2ByCanonicalPrefix(rest, buf);

        var take = Math.Min(count, MaxResults);
        var builder = ImmutableArray.CreateBuilder<SkyMapSearchResult>(take);
        for (var i = 0; i < take; i++)
        {
            var m = buf[i];
            // Format canonical display directly from the triple -- one InvariantCulture
            // string interpolation, no Base91 work. The CatalogIndex round-trip via
            // EncodeTyc2CatalogIndex + AbbreviationToCatalogIndex is still needed because
            // SkyMapSearchResult.Index is what the commit handler hands to
            // db.TryLookupByIndex; only the (up to MaxResults) records that actually
            // make it to the UI pay this cost, never the scanned-but-overflowed records.
            var display = string.Create(CultureInfo.InvariantCulture, $"TYC {m.Tyc1}-{m.Tyc2}-{m.Tyc3}");
            var encoded = CatalogUtils.EncodeTyc2CatalogIndex(Catalog.Tycho2, m.Tyc1, m.Tyc2, m.Tyc3);
            var idx = CatalogUtils.AbbreviationToCatalogIndex(encoded, isBase91Encoded: true);
            builder.Add(new SkyMapSearchResult(
                Display: display,
                Index: idx,
                ObjType: ObjectType.Star,
                VMag: m.VMag));
        }

        results = builder.ToImmutable();
        return true;
    }

    /// <summary>
    /// Commit a chosen <paramref name="result"/>: slew the sky map to the object, populate the info panel,
    /// and close the modal. Returns true on success. The caller (the commit-signal handler) resolves the
    /// result from the search interaction's highlighted row; taking it explicitly keeps this helper
    /// directly testable without an interaction.
    /// </summary>
    public static bool CommitResult(
        SkyMapSearchState search,
        SkyMapState skyMap,
        ICelestialObjectDB db,
        SkyMapSearchResult result,
        TextInputFocus focus,
        double siteLat, double siteLon,
        DateTimeOffset viewingUtc,
        in SiteContext site,
        ICometRepository? comets = null)
    {
        if (result.Index is not { } catIdx) return false;

        // Meteor shower: the radiant for the viewing night, from the table (it is not in the object DB). Centred even
        // outside the activity window, where the radiant is the window's nearer end; the panel says it is not active.
        if (catIdx.IsMeteorShower && MeteorShowerIdentity.TryGet(catIdx, out var shower))
        {
            var showerNight = MeteorShowerNights.NightInstant(viewingUtc, siteLon);
            var radiant = MeteorShowerNights.RadiantAt(shower, showerNight);
            SlewTo(skyMap, radiant.RaHours, radiant.DecDeg);
            search.InfoPanel = MeteorShowerInfoPanel(shower, catIdx, radiant, siteLat, siteLon, showerNight, site)
                .WithLiveHorizontal(site);
            CloseSearch(search, focus);
            return true;
        }

        // Comet: resolve the LIVE ephemeris position + magnitude (it is not in the object DB), slew there,
        // and build the comet info panel (the sparkline is drawn from the state cache in the panel).
        if (catIdx.ToCatalog() == Catalog.Comet && comets is not null)
        {
            if (!comets.TryGetPosition(catIdx, viewingUtc, out var cometRa, out var cometDec, out var cometMag))
            {
                return false;
            }
            SlewTo(skyMap, cometRa, cometDec);
            search.InfoPanel = CometInfoPanel(comets, catIdx, cometRa, cometDec, cometMag, siteLat, siteLon, viewingUtc, site);
            CloseSearch(search, focus);
            return true;
        }

        if (!db.TryLookupByIndex(catIdx, out var obj)) return false;

        if (double.IsNaN(obj.RA) || double.IsNaN(obj.Dec))
        {
            // Solar-system bodies (Sun / Moon / planets) carry NaN catalog coords -- their position
            // is ephemeris-computed. Resolve the LIVE position from the planet cache (the same source
            // the sky map renders from, keyed on the same viewing time) and commit to that, so e.g.
            // searching "Jupiter" + Enter actually slews there instead of doing nothing. Bodies not in
            // the cache (VSOP87a reduction failed for this instant) still can't commit.
            if (skyMap.TryGetPlanetCached(catIdx, viewingUtc, out var planet))
            {
                SlewTo(skyMap, planet.RA, planet.Dec);
                search.InfoPanel = PlanetInfoPanel(db, planet, siteLat, siteLon, viewingUtc, site);
                CloseSearch(search, focus);
                return true;
            }
            return false;
        }

        SlewTo(skyMap, obj.RA, obj.Dec);
        search.InfoPanel = SkyMapInfoPanelData.FromCatalogObject(
            obj, siteLat, siteLon, viewingUtc, site,
            ResolveShape(db, catIdx), db);

        CloseSearch(search, focus);
        return true;
    }

    /// <summary>
    /// Selects a planner target in the atlas: centred, its info panel open, as if it had been searched
    /// for. What the planner's Show in atlas does (<see cref="ViewInSkyMapSignal"/>), on every host.
    /// </summary>
    /// <remarks>
    /// A catalogued object goes through <see cref="CommitResult"/>, which places a comet and a planet at
    /// the viewing instant rather than where the pin was made. A bare position, or an object the catalogue
    /// cannot place, is centred at the target's own coordinates under a position panel. A view the atlas
    /// has not homed yet is marked as placed (<see cref="SkyMapState.ExternalViewPending"/>), or its first
    /// frame would turn it to the pole.
    /// </remarks>
    public static bool SelectTarget(
        SkyMapSearchState search,
        SkyMapState skyMap,
        ICelestialObjectDB db,
        string name, double raHours, double decDeg,
        CatalogIndex? index, ObjectType objectType,
        TextInputFocus focus,
        double siteLat, double siteLon,
        DateTimeOffset viewingUtc,
        in SiteContext site,
        ICometRepository? comets = null)
    {
        var selected = index is { } idx
            && CommitResult(search, skyMap, db, new SkyMapSearchResult(name, idx, objectType, float.NaN),
                focus, siteLat, siteLon, viewingUtc, site, comets);
        if (!selected)
        {
            if (double.IsNaN(raHours) || double.IsNaN(decDeg))
            {
                return false;
            }
            SlewTo(skyMap, raHours, decDeg);
            search.InfoPanel = SkyMapInfoPanelData.FromPosition(name, raHours, decDeg, siteLat, siteLon, viewingUtc, site);
            CloseSearch(search, focus);
        }

        if (!skyMap.Initialized)
        {
            skyMap.ExternalViewPending = true;
        }
        skyMap.NeedsRedraw = true;
        return true;
    }

    /// <summary>
    /// Resolve a sky-map click at a screen pixel to the nearest catalog object / planet / comet and
    /// populate <see cref="SkyMapSearchState.InfoPanel"/>, deriving the viewport projection
    /// (pixels-per-radian, centre) from the tab's <see cref="SkyMapState.LastContentRect"/> and the
    /// pinned-target set from the planner proposals. This is the boilerplate the desktop
    /// <c>AppSignalHandler</c> and the browser <c>Planner</c> both need around
    /// <see cref="SelectObjectByClick"/>: hoisted here so the two go through ONE path (the caller
    /// supplies only <paramref name="viewingUtc"/>, computed identically on both as
    /// <c>(PlanningDate ?? now) + sky-map scrub offset</c>). Ctrl in <paramref name="modifiers"/>
    /// forces a point-source pick (a star under an enclosing DSO ellipse). Returns true when
    /// something was selected.
    /// </summary>
    /// <param name="named">The object of the written name that was clicked (<see cref="SkyMapClickSelectSignal.Named"/>), which is
    /// opened as it is; null for a click on the map, which is resolved by its place.</param>
    public static bool SelectAtScreenPoint(
        SkyMapState skyMap,
        ICelestialObjectDB db,
        double siteLat, double siteLon,
        DateTimeOffset viewingUtc,
        float screenX, float screenY,
        InputModifier modifiers,
        ImmutableArray<ProposedObservation> proposals,
        ICometRepository? comets = null,
        CatalogIndex? named = null)
    {
        var rect = skyMap.LastContentRect;
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return false;
        }

        var ppr = SkyMapProjection.PixelsPerRadian(rect.Height, skyMap.FieldOfViewDeg);
        var cx = rect.X + rect.Width * 0.5f;
        var cy = rect.Y + rect.Height * 0.5f;
        var site = SiteContext.Create(siteLat, siteLon, viewingUtc);

        if (named is { } index && TryOpenCatalogObject(skyMap.Search, db, index, siteLat, siteLon, viewingUtc, site))
        {
            return true;
        }

        return SelectObjectByClick(
            skyMap.Search, skyMap, db,
            siteLat, siteLon, viewingUtc, site,
            screenX, screenY,
            skyMap.CurrentViewMatrix, ppr, cx, cy,
            preferPointSource: (modifiers & InputModifier.Ctrl) != 0,
            pinnedCatalogIndices: PlannerActions.GetPinnedCatalogIndices(proposals),
            comets: comets);
    }

    /// <summary>
    /// What kind of thing a resolved sky-map hit is, which decides how the info panel is built:
    /// a catalogue entry is looked up, a planet and a comet are ephemeris positions at the
    /// viewing instant and carry their own coordinates.
    /// </summary>
    internal enum SkyMapHitKind
    {
        Catalog,
        Planet,
        Comet,
        Shower,
    }

    /// <summary>
    /// One resolved hit: which object the pointer is over, where it is, and the screen radius that
    /// claimed it. The intermediate form <see cref="SelectObjectByClick"/> turns into an info panel
    /// and <see cref="ResolveHoverAtScreenPoint"/> turns into a highlight.
    /// </summary>
    /// <remarks>
    /// It exists so the highlight and the click cannot disagree about what is under the cursor.
    /// They are two consumers of one search rather than two hit tests that happen to be written the
    /// same way, which is the failure the hover highlight would otherwise introduce: a wash over one
    /// object and a panel about another is worse than no wash at all.
    /// </remarks>
    internal readonly record struct ResolvedHit(
        SkyMapHitKind Kind, CatalogIndex Index, double RA, double Dec, float HitRadiusPx, double VMag);

    /// <summary>
    /// Click on the sky map: project the click back to RA/Dec, find the nearest
    /// catalog object within <see cref="ClickToleranceScreenPx"/>, populate the
    /// info panel. Returns true when an object was matched. DSOs are preferred
    /// over stars at equal distance (so clicking M31's halo picks the galaxy,
    /// not the nearest faint Tycho-2 star).
    /// <para>When <paramref name="preferPointSource"/> is set (Ctrl+click), the
    /// preference inverts: the enclosing extended-object ellipse no longer expands
    /// its hit radius, and the star pass always runs and wins over a co-located DSO.
    /// This lets a click inside a large IC/nebula shape select a star underneath it
    /// instead of being swallowed by the shape. A DSO is still returned as a fallback
    /// when its centroid is the only thing within tolerance and no star is hit.</para>
    /// </summary>
    public static bool SelectObjectByClick(
        SkyMapSearchState search,
        SkyMapState skyMap,
        ICelestialObjectDB db,
        double siteLat, double siteLon,
        DateTimeOffset viewingUtc,
        in SiteContext site,
        float clickScreenX, float clickScreenY,
        in Matrix4x4 viewMatrix,
        double pixelsPerRadian, float centerX, float centerY,
        bool preferPointSource = false,
        IReadOnlySet<CatalogIndex>? pinnedCatalogIndices = null,
        ICometRepository? comets = null)
    {
        if (!TryResolveHit(skyMap, db, viewingUtc, clickScreenX, clickScreenY, viewMatrix,
                pixelsPerRadian, centerX, centerY, preferPointSource, pinnedCatalogIndices, comets,
                out var resolved))
        {
            return false;
        }

        switch (resolved.Kind)
        {
            case SkyMapHitKind.Comet when comets is not null:
                search.InfoPanel = CometInfoPanel(
                    comets, resolved.Index, resolved.RA, resolved.Dec, (float)resolved.VMag,
                    siteLat, siteLon, viewingUtc, site);
                return true;

            case SkyMapHitKind.Shower when MeteorShowerIdentity.TryGet(resolved.Index, out var shower):
                var hitNight = MeteorShowerNights.NightInstant(viewingUtc, siteLon);
                search.InfoPanel = MeteorShowerInfoPanel(shower, resolved.Index,
                    MeteorShowerNights.RadiantAt(shower, hitNight), siteLat, siteLon, hitNight, site)
                    .WithLiveHorizontal(site);
                return true;

            case SkyMapHitKind.Planet:
                // The resolver hit-tested the same cache entry, keyed on the same instant.
                var planet = skyMap.TryGetPlanetCached(resolved.Index, viewingUtc, out var marker)
                    ? marker
                    : new SkyMapState.PlanetMarker(resolved.Index, resolved.RA, resolved.Dec, null, float.NaN);
                search.InfoPanel = PlanetInfoPanel(db, planet, siteLat, siteLon, viewingUtc, site);
                return true;

            default:
                return TryOpenCatalogObject(search, db, resolved.Index, siteLat, siteLon, viewingUtc, site);
        }
    }

    private static bool TryOpenCatalogObject(
        SkyMapSearchState search, ICelestialObjectDB db, CatalogIndex index,
        double siteLat, double siteLon, DateTimeOffset viewingUtc, in SiteContext site)
    {
        if (!db.TryLookupByIndex(index, out var obj))
        {
            return false;
        }

        search.InfoPanel = SkyMapInfoPanelData.FromCatalogObject(
            obj, siteLat, siteLon, viewingUtc, site, ResolveShape(db, index), db);
        return true;
    }

    /// <summary>
    /// What a click at <paramref name="screenX"/> / <paramref name="screenY"/> would select, or null
    /// over empty sky. The hover highlight's whole implementation: it runs
    /// <see cref="TryResolveHit"/> -- the identical search a click runs -- and keeps the geometry
    /// rather than opening a panel.
    /// </summary>
    /// <remarks>
    /// Ctrl is deliberately NOT honoured here. The modifier is read at the moment of the click and a
    /// hover carries no press, so a highlight that guessed at it would be wrong exactly when the
    /// user is holding Ctrl to pick a star out of a nebula -- the one case where knowing what the
    /// click will take matters most. The plain answer is the honest one to show.
    /// </remarks>
    /// <param name="pinnedCatalogIndices">The caller's CACHED pinned set. Taken rather than derived
    /// because this runs once per painted frame while the pointer moves, and
    /// <see cref="PlannerActions.GetPinnedCatalogIndices"/> builds a fresh set every call: the click
    /// path paid that once per press, and hover would have paid it 60 times a second.
    /// <c>SkyMapTab.PinnedCatalogIndices</c> already caches on the proposals array's identity.</param>
    public static SkyMapHoverTarget? ResolveHoverAtScreenPoint(
        SkyMapState skyMap,
        ICelestialObjectDB db,
        DateTimeOffset viewingUtc,
        float screenX, float screenY,
        IReadOnlySet<CatalogIndex>? pinnedCatalogIndices,
        ICometRepository? comets = null)
    {
        var rect = skyMap.LastContentRect;
        if (rect.Width <= 0 || rect.Height <= 0
            || screenX < rect.X || screenX >= rect.X + rect.Width
            || screenY < rect.Y || screenY >= rect.Y + rect.Height)
        {
            return null;
        }

        var ppr = SkyMapProjection.PixelsPerRadian(rect.Height, skyMap.FieldOfViewDeg);
        var cx = rect.X + rect.Width * 0.5f;
        var cy = rect.Y + rect.Height * 0.5f;

        if (!TryResolveHit(skyMap, db, viewingUtc, screenX, screenY, skyMap.CurrentViewMatrix,
                ppr, cx, cy, preferPointSource: false, pinnedCatalogIndices, comets, out var hit))
        {
            return null;
        }

        // The type and shape ride on the target so the wash can be the object's own ellipse. One
        // lookup per RESOLVE, which is at most once per painted frame and only when the pointer
        // moved onto something; the wash itself then reads them off the target every frame.
        var objType = default(ObjectType);
        CelestialObjectShape? shape = null;
        if (hit.Kind == SkyMapHitKind.Catalog && db.TryLookupByIndex(hit.Index, out var hitObject))
        {
            objType = hitObject.ObjectType;
            shape = ResolveShape(db, hit.Index);
        }

        return new SkyMapHoverTarget(
            hit.Index, hit.RA, hit.Dec, hit.HitRadiusPx, hit.Kind != SkyMapHitKind.Catalog, objType, shape);
    }

    /// <inheritdoc cref="SelectObjectByClick"/>
    private static bool TryResolveHit(
        SkyMapState skyMap,
        ICelestialObjectDB db,
        DateTimeOffset viewingUtc,
        float clickScreenX, float clickScreenY,
        in Matrix4x4 viewMatrix,
        double pixelsPerRadian, float centerX, float centerY,
        bool preferPointSource,
        IReadOnlySet<CatalogIndex>? pinnedCatalogIndices,
        ICometRepository? comets,
        out ResolvedHit resolved)
    {
        resolved = default;
        var (clickRa, clickDec) = SkyMapProjection.UnprojectWithMatrix(
            clickScreenX, clickScreenY, viewMatrix, pixelsPerRadian, centerX, centerY);

        // The ground is opaque while the horizon is drawn: nothing under it is drawn, so nothing under it answers a click
        // or a hover (the owner, 2026-11-25). Asked of each OBJECT, never of the pointer: an object just above the horizon
        // is drawn whole, the half of its marker that hangs below the line included, and a pointer there is on it. The
        // zenith is the one the last frame was drawn with; there is no ground with no usable site, nor in a backdrop view
        // (the orrery's stars at infinity), which is the rule the draw clips by (SkyMapUbo's horizonClip).
        Vector3? groundZenith = skyMap is { ShowHorizon: true, Backdrop: null, Zenith: { } lastZenith } ? lastZenith : null;

        bool UnderTheGround(double ra, double dec)
        {
            if (groundZenith is not { } up)
            {
                return false;
            }

            var (ux, uy, uz) = SkyMapState.RaDecToUnitVec(ra, dec);
            return Vector3.Dot(new Vector3(ux, uy, uz), up) < 0f;
        }

        // Walk a 3x3 window of spatial-index cells around the click. The index
        // cells are ~1 deg squares; at mid-FOV the click tolerance can span up
        // to ~1.5 cells, so a single-cell lookup misses objects one cell over.
        // RA wraps 0..24h; Dec clamps to poles (handled by the index itself).
        const double CellRaHours = 1.0 / 15.0;   // 4 min of RA = ~1 deg at equator
        const double CellDecDeg = 1.0;
        Span<(double Ra, double Dec)> probes = stackalloc (double, double)[9];
        var k = 0;
        for (var di = -1; di <= 1; di++)
        {
            for (var dj = -1; dj <= 1; dj++)
            {
                var probeRa = (clickRa + di * CellRaHours + 24.0) % 24.0;
                var probeDec = Math.Clamp(clickDec + dj * CellDecDeg, -90.0, 90.0);
                probes[k++] = (probeRa, probeDec);
            }
        }

        // DSOs first, in two tiers (2026-09-28). An object CONTAINS the pointer when the pointer is on
        // what the overlay draws for it: inside its ellipse, or within MarkerHitRadiusPx of a small
        // marker. Among those the SMALLEST drawn footprint wins, so a cluster's ring beats the galaxy it
        // sits in exactly where the ring is, and M42 beats the Orion Molecular Cloud. Only when nothing
        // contains the pointer does the forgiving 20 px tolerance apply, nearest centre first, for an
        // isolated object the pointer is merely near.
        //
        // It used to be one tier: anything within 20 px of its centre was a hit and the nearest centre
        // won. Inside the LMC every cluster then claimed a 20 px disc of the galaxy around it, and a
        // pointer crossing it flipped LMC, NGC 1850, LMC at every one; a 120 ms settle hid that by
        // delaying every answer, which made the whole atlas feel sluggish (reported 2026-09-28).
        CatalogIndex? bestDsoIdx = null;
        var bestDsoDistSq = double.MaxValue;
        // The radius that CLAIMED the winner, carried out with it so the hover wash can be drawn at
        // the size of the region that actually resolves to this object rather than at a constant.
        var bestRadiusPx = (float)ClickToleranceScreenPx;
        // The containing tier's best, and the near tier's; merged into the three above after the pass.
        CatalogIndex? containedIdx = null;
        var containedFootprint = double.MaxValue;
        var containedDistSq = double.MaxValue;
        var containedRadiusPx = (float)ClickToleranceScreenPx;
        CatalogIndex? nearIdx = null;
        var nearDistSq = double.MaxValue;
        // The object whose marker or label the pointer is on, as the map draws it: not a star, its centre within the marker's
        // reach, one with a drawn shape before one without, then the nearest. It takes the place of a star or a cross-linked
        // entry that lies on the same spot (see after the tiers).
        CatalogIndex? markerIdx = null;
        var markerShaped = false;
        var markerDistSq = double.MaxValue;
        var markerRadiusPx = (float)ClickToleranceScreenPx;

        // NO dedupe set, and that is a measured removal rather than an oversight. Two facts make one
        // unnecessary. An object is filed in exactly ONE cell (RaDecIndex.Add writes a single
        // raIdx/decIdx), and the probe step below is the cell size (1 degree in Dec, 1/15 h in RA),
        // so the nine probes are nine DISTINCT cells except where the pole clamp or the RA wrap
        // collapses two onto one. And on that collapse, re-testing an object is IDEMPOTENT: the
        // distance is the same, so `distSq < best` is false the second time and nothing moves.
        //
        // The set it replaces cost 360 KB per resolve on a dense field at a deep zoom -- about 22
        // MB/s at 60 fps -- to deduplicate a handful of objects in the rare collapsed-cell case.
        // Measured by SkyMapHoverResolveBenchmarks; the click has always paid this too.
        //
        // Both grids are hoisted out of the probe loop. The composite one (the star pass below) used
        // to be a PROPERTY returning `new CompositeRaDecIndex(...)` on every read, so reading it per
        // probe built one per cell; measured at no significant change at the time (293.5 KB against
        // 293.9), because one small wrapper was nothing against the per-candidate lookups the star
        // pass paid 1094 times. Since 2026-09-21 the database caches the composite and both passes
        // walk their cells through EnumerateCell, and a resolve allocates nothing at all (the
        // benchmark's Allocated column reads "-" on every row). SkyMapHoverResolveCostProbe has the
        // split.
        // What the overlay pass would DRAW at this field, asked here too: an object under the
        // field's magnitude cutoff is not on screen, and an object that is not on screen must not
        // take the hover or the click. NGC 256, 265 and 269, clusters inside the SMC that the pass
        // stops drawing past a few degrees of field, went on winning the pointer over the galaxy
        // around them: the wash flashed between the SMC and a spot as the pointer crossed them,
        // and a click there selected a cluster nobody could see. A pinned target is drawn whatever
        // its magnitude (a planned landmark) and stays clickable the same way.
        var magCutoff = OverlayEngine.GetExtendedMagCutoff(skyMap.FieldOfViewDeg * 60.0);
        var starMagCutoff = OverlayEngine.GetStarMagCutoff(skyMap.FieldOfViewDeg * 60.0);

        // A copy for the local function below: an `in` parameter cannot be captured.
        var view = viewMatrix;

        void Consider(CatalogIndex idx)
        {
            if (!db.TryLookupByIndex(idx, out var o)) return;
            if (double.IsNaN(o.RA) || double.IsNaN(o.Dec)) return;
            if (UnderTheGround(o.RA, o.Dec)) return;

            // Honour the same per-layer visibility the rendered overlay uses (mirrors
            // OverlayEngine.GatherSkyMapOverlayCandidates): dark nebulae follow the [D]
            // layer, all other catalog objects follow the [O] layer, and pinned planner
            // targets stay clickable as landmarks regardless of layer state. Without this a
            // hidden object stays selectable by a click on apparently-empty sky.
            if (!IsDsoLayerClickable(o.ObjectType, o.Index, idx, skyMap, db, pinnedCatalogIndices))
            {
                return;
            }

            if (!OverlayEngine.PassesMagnitudeCutoff(in o, OverlayEngine.IsFaintStarWithoutMagnitude(in o) ? starMagCutoff : magCutoff)
                && !IsPinned(o.Index, idx, pinnedCatalogIndices))
            {
                return;
            }

            if (!SkyMapProjection.ProjectWithMatrix(o.RA, o.Dec, in view, pixelsPerRadian, centerX, centerY,
                    out var sx, out var sy))
            {
                return;
            }

            var dx = clickScreenX - sx;
            var dy = clickScreenY - sy;
            var distSq = dx * dx + dy * dy;

            // ON the marker: within MarkerHitRadiusPx of the centre, whatever the object's size. Beyond
            // that, an extended object contains the pointer inside its DRAWN ellipse -- the axes the
            // marker is drawn with -- rather than inside a circle of its major radius, which for the SMC
            // (300 by 180 arcmin at 45 degrees) claimed a band of empty sky beside the galaxy and lit
            // the ellipse from outside it. Ctrl+click (preferPointSource) skips the shape entirely so
            // the ellipse no longer swallows clicks meant for stars inside it; the DSO then only matches
            // on or near its centroid.
            const double MarkerSq = (double)MarkerHitRadiusPx * MarkerHitRadiusPx;
            var hitRadiusPx = (double)ClickToleranceScreenPx;
            var footprint = MarkerSq;
            var hit = distSq <= MarkerSq;
            var shaped = false;
            if (!preferPointSource && db.TryGetShape(idx, out var shape)
                && (double)shape.MajorAxis > 0)
            {
                shaped = true;
                const double ArcminToRad = Math.PI / (180.0 * 60.0);
                var semiMajorPx = (double)shape.MajorAxis * 0.5 * ArcminToRad * pixelsPerRadian;
                var minorArcmin = (double)shape.MinorAxis;
                var semiMinorPx = double.IsNaN(minorArcmin) || minorArcmin <= 0
                    ? semiMajorPx
                    : minorArcmin * 0.5 * ArcminToRad * pixelsPerRadian;

                // The drawn footprint, as the tier compares it: the ellipse's area over pi, floored at
                // the marker's, so a galaxy drawn a pixel across is as easy to be on as a circle marker.
                footprint = Math.Max(semiMajorPx * semiMinorPx, MarkerSq);
                hitRadiusPx = Math.Max(hitRadiusPx, semiMajorPx);

                if (!hit && distSq <= semiMajorPx * semiMajorPx)
                {
                    // The screen direction of north at the object, as the marker finds its axes.
                    var paDeg = (double)shape.PositionAngle;
                    if (semiMinorPx >= semiMajorPx || double.IsNaN(paDeg)
                        || !SkyMapProjection.ProjectWithMatrix(o.RA, o.Dec + (1.0 / 60.0), in view, pixelsPerRadian,
                            centerX, centerY, out var nx, out var ny))
                    {
                        hit = true;
                    }
                    else
                    {
                        var (majorX, majorY, minorX, minorY) = OverlayEngine.ComputeEllipseScreenAxes(
                            nx - sx, ny - sy, (float)double.DegreesToRadians(paDeg), skyMap.MirrorView);
                        var along = ((dx * majorX) + (dy * majorY)) / semiMajorPx;
                        var across = ((dx * minorX) + (dy * minorY)) / semiMinorPx;
                        hit = (along * along) + (across * across) <= 1.0;
                    }
                }
            }

            if (!preferPointSource && distSq <= MarkerSq && !o.ObjectType.IsStar
                && (markerIdx is null || (shaped && !markerShaped) || (shaped == markerShaped && distSq < markerDistSq)))
            {
                markerIdx = idx;
                markerShaped = shaped;
                markerDistSq = distSq;
                markerRadiusPx = (float)hitRadiusPx;
            }

            if (hit)
            {
                // Contained: the smaller drawn footprint wins, the nearer centre between equals.
                if (footprint < containedFootprint || (footprint == containedFootprint && distSq < containedDistSq))
                {
                    containedFootprint = footprint;
                    containedDistSq = distSq;
                    containedIdx = idx;
                    containedRadiusPx = (float)hitRadiusPx;
                }
            }
            else if (distSq <= (double)ClickToleranceScreenPx * ClickToleranceScreenPx && distSq < nearDistSq)
            {
                nearDistSq = distSq;
                nearIdx = idx;
            }
        }

        var dsoGrid = db.DeepSkyCoordinateGrid;
        foreach (var (probeRa, probeDec) in probes)
        {
            // EnumerateCell, not the indexer: the indexer's foreach boxes an array enumerator per
            // cell, which was the whole 288 B of a resolve over an object.
            foreach (var idx in dsoGrid.EnumerateCell(probeRa, probeDec))
            {
                Consider(idx);
            }
        }

        // The window above finds an object by where its CENTRE is, so an object whose drawn shape
        // reaches further than a cell or two -- the SMC's ellipse reaches 2.5 degrees out, the
        // LMC's over 5 -- was a candidate only near its centre, with a band inside its own outline
        // where neither a hover nor a click found it. The few objects that large are asked on
        // every resolve; re-asking one the window already found changes nothing (same distance,
        // not closer).
        foreach (var idx in LargeShapedObjects(db))
        {
            Consider(idx);
        }

        // A containing object beats one the pointer is merely near, whatever their distances.
        if (containedIdx is { } contained)
        {
            bestDsoIdx = contained;
            bestDsoDistSq = containedDistSq;
            bestRadiusPx = containedRadiusPx;
        }
        else if (nearIdx is { } near)
        {
            bestDsoIdx = near;
            bestDsoDistSq = nearDistSq;
            bestRadiusPx = ClickToleranceScreenPx;
        }

        // A catalogue can hold one place twice: HIP 1902 and HD 2051 lie on 47 Tucanae (NGC 104), HIP 82936 inside the Prawn's
        // marker. Neither is what the map drew and named there, yet with no shape of their own they have the smaller footprint.
        // So the marker's object wins over an entry cross-linked to it that has no shape, and over a star no nearer than it.
        // Ctrl+click still reaches the star.
        if (markerIdx is { } marked && bestDsoIdx is { } winner && winner != marked && db.TryLookupByIndex(winner, out var won)
            && ((won.ObjectType.IsStar && markerDistSq <= bestDsoDistSq)
                || (markerShaped && !db.TryGetShape(winner, out _)
                    && db.TryGetCrossIndices(winner, out var linked) && linked.Contains(marked))))
        {
            bestDsoIdx = marked;
            bestDsoDistSq = markerDistSq;
            bestRadiusPx = markerRadiusPx;
        }

        CatalogIndex? bestIdx = bestDsoIdx;
        var bestDistSq = bestDsoDistSq;

        // Stars, when no DSO matched, OR when the caller forced a point-source pick
        // (Ctrl+click). Filter by the current visible-magnitude cutoff so we never
        // "select" a Tycho star that isn't drawn on screen. Hit radius scales with the
        // rendered star size: brighter stars draw bigger sprites (Stellarium-style
        // pow10 curve) and should be proportionally easier to click. 1.5x the visual
        // radius is slop room, floored at 20 px.
        // Note: the star pass resets bestDistSq but not bestIdx, so when
        // preferPointSource finds no star it falls back to the (tight-radius) DSO hit.
        if (bestDsoIdx is null || preferPointSource)
        {
            var magLimit = skyMap.EffectiveMagnitudeLimit;
            var fovDeg = skyMap.FieldOfViewDeg;
            bestDistSq = double.MaxValue;
            // No dedupe set here either, for the reason given at the DSO pass above -- and this is
            // the one that cost: the composite grid is where Tycho-2 lives, so this set was the 360 KB.
            // One composite index for the whole pass, not one per probe (the property used to
            // allocate; it is cached now). And EnumerateCell rather than the indexer: the indexer
            // built a List of the cell's Tycho-2 stars, a wrapper and an iterator per cell, the
            // 27.6 KB that was left of this resolve's allocation once the per-candidate lookups
            // went. The struct scans the same regions with the same cell-box test as the caller
            // advances, and allocates nothing.
            var starGrid = db.CoordinateGrid;
            foreach (var (probeRa, probeDec) in probes)
            {
                foreach (var idx in starGrid.EnumerateCell(probeRa, probeDec))
                {
                    double ra, dec;
                    float vMag;
                    if (db.TryGetTycho2Star(idx, out var tyc))
                    {
                        // A Tycho-2 candidate is read as the 17-byte entry it is, not built into a
                        // CelestialObject: the full lookup names the star's constellation by
                        // precessing it to B1875, which a hit test never reads, and that was 174 of
                        // a 389 us resolve and 120 of its 225 KB over the ~1,100 candidates a dense
                        // field puts in the nine cells (SkyMapHoverResolveCostProbe). Only the
                        // WINNER is looked up in full, once, at the end. Same entry, same RA/Dec;
                        // the magnitude is the entry's float rather than the object's Half.
                        // EveryTycho2CandidateReadsTheSameEitherWay pins that the two agree.
                        ra = tyc.RaHours;
                        dec = tyc.DecDeg;
                        vMag = tyc.VMag;
                        if (!float.IsNaN(vMag) && vMag > magLimit) continue;
                    }
                    else
                    {
                        if (!db.TryLookupByIndex(idx, out var o)) continue;
                        if (double.IsNaN(o.RA) || double.IsNaN(o.Dec)) continue;
                        // Stars follow the visible magnitude cutoff (same rule the GPU uses; NaN
                        // V_Mag falls through as visible) and are never layer-gated -- the star
                        // field is always drawn. But CoordinateGrid is the COMPOSITE index
                        // (deep-sky + Tycho-2), so a layer-hidden deep-sky object (e.g. a dark
                        // nebula with [D] off) can surface here too; gate any non-star by the same
                        // per-layer visibility as the DSO pass so it can't be selected through the
                        // star pass after the DSO pass already skipped it.
                        ra = o.RA;
                        dec = o.Dec;
                        vMag = (float)o.V_Mag;
                        if (o.ObjectType.IsStar)
                        {
                            // One that only a catalogue of nebulae lists is no star of the field: the overlay draws it, by its own rule.
                            if (!OverlayEngine.PassesMagnitudeCutoff(in o, OverlayEngine.IsFaintStarWithoutMagnitude(in o) ? starMagCutoff : magLimit)) continue;
                        }
                        else if (!IsDsoLayerClickable(o.ObjectType, o.Index, idx, skyMap, db, pinnedCatalogIndices))
                        {
                            continue;
                        }
                    }
                    if (UnderTheGround(ra, dec))
                    {
                        continue;
                    }
                    if (!SkyMapProjection.ProjectWithMatrix(ra, dec, viewMatrix, pixelsPerRadian, centerX, centerY,
                            out var sx, out var sy))
                    {
                        continue;
                    }

                    var dx = sx - clickScreenX;
                    var dy = sy - clickScreenY;
                    var distSq = dx * dx + dy * dy;

                    var starRadius = float.IsNaN(vMag)
                        ? ClickToleranceScreenPx
                        : SkyMapProjection.StarRadius(vMag, fovDeg) * 1.5f;
                    var hitRadius = Math.Max(starRadius, ClickToleranceScreenPx);
                    if (distSq <= hitRadius * hitRadius && distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestIdx = idx;
                        bestRadiusPx = hitRadius;
                    }
                }
            }
        }

        // Planets (Sun / Moon / major planets) are ephemeris-computed, so they are NOT in the
        // fixed-position DSO/star spatial grids the passes above search. Hit-test the live planet
        // positions directly -- the same cache the renderer's DrawPlanetLabels draws from, keyed on
        // the same viewing time -- so a click on a planet dot resolves to it. A planet wins when it
        // is the closest hit within tolerance: it is a prominent target and its live position is
        // exactly what the user clicked. Built via FromPosition because the catalog entry's stored
        // RA/Dec is not the live ephemeris position.
        var bestPlanetDistSq = double.MaxValue;
        CatalogIndex? bestPlanetIdx = null;
        double bestPlanetRa = 0.0, bestPlanetDec = 0.0;
        var bestPlanetRadiusPx = ClickToleranceScreenPx;
        foreach (var marker in skyMap.GetPlanetPositionsCached(viewingUtc))
        {
            var (planetIdx, pRa, pDec) = marker;
            if (UnderTheGround(pRa, pDec))
            {
                continue;
            }
            if (!SkyMapProjection.ProjectWithMatrix(pRa, pDec, viewMatrix, pixelsPerRadian, centerX, centerY,
                    out var sx, out var sy))
            {
                continue;
            }

            var dx = sx - clickScreenX;
            var dy = sy - clickScreenY;
            var distSq = (double)(dx * dx + dy * dy);
            // A planet drawn as its disc (A4) is hit anywhere on the disc, and a click on it is the planet, whatever star or
            // galaxy lies behind: the Moon covers them. The globe, not Saturn's rings, is the hit area. Only a disc the last frame
            // PAINTED counts (SkyMapState.PlanetDiscsDrawn): a planet whose texture has not landed is still the dot.
            var discRadius = marker.Aspect is { } aspect && skyMap.PlanetDiscsDrawn.Contains(planetIdx)
                ? PlanetSpriteCache.DiscDiameterPx(aspect, pixelsPerRadian) / 2
                : 0;
            if (discRadius > ClickToleranceScreenPx && distSq <= discRadius * discRadius)
            {
                distSq = 0;
            }
            if (distSq <= ClickToleranceScreenPx * ClickToleranceScreenPx && distSq < bestPlanetDistSq)
            {
                bestPlanetDistSq = distSq;
                bestPlanetIdx = planetIdx;
                bestPlanetRa = pRa;
                bestPlanetDec = pDec;
                // The hover wash is the object's own footprint: the disc where one is hit, never smaller than the dot's tolerance.
                bestPlanetRadiusPx = (float)Math.Max(ClickToleranceScreenPx, discRadius);
            }
        }

        // Comets (also ephemeris-computed, not in the spatial grids); same hit-test as planets, over the
        // live comet marker cache, admitting exactly the markers the renderer DRAWS.
        //
        // That is SkyMapState.ShouldDrawCometMarker -- the [E] layer and the zoom-aware magnitude
        // limit, both bypassed by a pin -- asked here as the one rule rather than restated. This pass
        // has been wrong both ways: first gated on nothing, so a switched-off comet stayed selectable
        // through apparently-empty sky (the sentence IsDsoLayerClickable's doc states, left unapplied
        // one paragraph down), which the hover wash would have lit up; then gated on the layer and the
        // limit with no pinned exception, so a pinned comet drawn as a landmark with [E] off, or fainter
        // than the limit, answered nothing to a click and took no wash. A rule the draw and the resolve
        // each write out is how the two come to disagree; pinned by
        // APinnedCometResolvesWhereAnUnpinnedOneIsNotDrawn.
        var bestCometDistSq = double.MaxValue;
        SkyMapState.CometMarker? bestComet = null;
        if (comets is not null)
        {
            var cometLimit = Math.Max(SkyMapState.CometBaseMagnitudeLimit, skyMap.EffectiveMagnitudeLimit);
            foreach (var m in skyMap.GetCometPositionsCached(comets, viewingUtc))
            {
                var isPinned = pinnedCatalogIndices is not null && pinnedCatalogIndices.Contains(m.Index);
                if (!SkyMapState.ShouldDrawCometMarker(skyMap.ShowComets, isPinned, m.VMag, cometLimit)) continue;
                if (UnderTheGround(m.RA, m.Dec)) continue;
                if (!SkyMapProjection.ProjectWithMatrix(m.RA, m.Dec, viewMatrix, pixelsPerRadian, centerX, centerY,
                        out var sx, out var sy))
                {
                    continue;
                }
                var dx = sx - clickScreenX;
                var dy = sy - clickScreenY;
                var distSq = dx * dx + dy * dy;
                if (distSq <= ClickToleranceScreenPx * ClickToleranceScreenPx && distSq < bestCometDistSq)
                {
                    bestCometDistSq = distSq;
                    bestComet = m;
                }
            }
        }

        // Meteor shower radiants (an event, never in the object DB): same hit test, over the viewing night's cached set and
        // admitting exactly the radiants the renderer DRAWS (SkyMapState.ShouldDrawShowerRadiant).
        var bestShowerDistSq = double.MaxValue;
        SkyMapState.ShowerRadiantMarker? bestShower = null;
        foreach (var m in skyMap.GetShowerRadiantsCached(viewingUtc))
        {
            var isPinned = pinnedCatalogIndices is not null && pinnedCatalogIndices.Contains(m.Index);
            if (!skyMap.ShouldDrawShowerRadiant(isPinned)) continue;
            if (UnderTheGround(m.RA, m.Dec)) continue;
            if (!SkyMapProjection.ProjectWithMatrix(m.RA, m.Dec, viewMatrix, pixelsPerRadian, centerX, centerY,
                    out var sx, out var sy))
            {
                continue;
            }
            var dx = sx - clickScreenX;
            var dy = sy - clickScreenY;
            var distSq = dx * dx + dy * dy;
            if (distSq <= ClickToleranceScreenPx * ClickToleranceScreenPx && distSq < bestShowerDistSq)
            {
                bestShowerDistSq = distSq;
                bestShower = m;
            }
        }

        // Resolve the nearest hit across catalog objects, planets, and comets. A planet / comet wins on a
        // tie so a prominent moving body under a faint field star is preferred (matches its own dot being
        // exactly what the user clicked).
        var catalogDistSq = bestIdx is null ? double.MaxValue : bestDistSq;

        if (bestShower is { } sh && bestShowerDistSq <= catalogDistSq && bestShowerDistSq <= bestPlanetDistSq
            && bestShowerDistSq <= bestCometDistSq)
        {
            resolved = new ResolvedHit(
                SkyMapHitKind.Shower, sh.Index, sh.RA, sh.Dec, ClickToleranceScreenPx, double.NaN);
            return true;
        }

        if (bestComet is { } cm && bestCometDistSq <= catalogDistSq && bestCometDistSq <= bestPlanetDistSq && comets is not null)
        {
            resolved = new ResolvedHit(
                SkyMapHitKind.Comet, cm.Index, cm.RA, cm.Dec, ClickToleranceScreenPx, cm.VMag);
            return true;
        }

        if (bestPlanetIdx is { } pIdx && bestPlanetDistSq <= catalogDistSq)
        {
            resolved = new ResolvedHit(
                SkyMapHitKind.Planet, pIdx, bestPlanetRa, bestPlanetDec, bestPlanetRadiusPx, double.NaN);
            return true;
        }

        if (bestIdx is not { } hit || !db.TryLookupByIndex(hit, out var hitObj))
        {
            return false;
        }

        resolved = new ResolvedHit(
            SkyMapHitKind.Catalog, hit, hitObj.RA, hitObj.Dec, bestRadiusPx, (double)hitObj.V_Mag);
        return true;
    }

    /// <summary>
    /// Whether a deep-sky object is currently selectable by a sky-map click, given the per-layer
    /// visibility toggles. It asks <see cref="OverlayEngine.PassesLayerFilter"/> -- the same
    /// predicate the render-side gather applies -- so a hidden object can never stay selectable
    /// through apparently-empty sky, and a filter added to one side cannot be forgotten on the
    /// other. All this adds is resolving the two inputs the predicate cannot see from here: whether
    /// the object is pinned (under its own index, the grid key we entered on, or a cross-index) and
    /// whether the bake verified a picture for it.
    /// </summary>
    /// <summary>Whether an object, under either of the indices it is reached by, is a pinned target.</summary>
    private static bool IsPinned(CatalogIndex objIndex, CatalogIndex gridIndex, IReadOnlySet<CatalogIndex>? pinnedCatalogIndices)
        => pinnedCatalogIndices is not null
            && ((objIndex != default && pinnedCatalogIndices.Contains(objIndex))
                || pinnedCatalogIndices.Contains(gridIndex));

    /// <summary>Semi-major axis, in arcminutes, from which an object is asked on every resolve.</summary>
    /// <remarks>
    /// Three quarters of a degree: half a cell beyond the one-cell window, which is where the
    /// window's own reach ends. Objects this large are few (measured 2026-09-22: a few hundred of
    /// the deep-sky catalogue), so asking all of them per resolve costs less than one extra cell.
    /// </remarks>
    private const double LargeShapeSemiMajorArcmin = 45.0;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ICelestialObjectDB, CatalogIndex[]> LargeShapes = new();

    /// <summary>
    /// The objects whose drawn shape reaches further than the resolver's cell window, found once per
    /// catalogue and kept for its lifetime.
    /// </summary>
    internal static CatalogIndex[] LargeShapedObjects(ICelestialObjectDB db)
    {
        if (LargeShapes.TryGetValue(db, out var cached))
        {
            return cached;
        }

        var builder = ImmutableArray.CreateBuilder<CatalogIndex>();
        foreach (var idx in db.AllObjectIndices)
        {
            if (db.TryGetShape(idx, out var shape) && (double)shape.MajorAxis * 0.5 >= LargeShapeSemiMajorArcmin)
            {
                builder.Add(idx);
            }
        }

        var built = builder.ToArray();
        LargeShapes.AddOrUpdate(db, built);
        return built;
    }

    private static bool IsDsoLayerClickable(
        ObjectType objectType, CatalogIndex objIndex, CatalogIndex gridIndex,
        SkyMapState skyMap, ICelestialObjectDB db, IReadOnlySet<CatalogIndex>? pinnedCatalogIndices)
    {
        var isPinned = IsPinned(objIndex, gridIndex, pinnedCatalogIndices);

        // Asked only when it can change the answer: the picture table is a dictionary lookup, but
        // this runs for every object in a 3x3 cell window on every pointer move once hover is live.
        var hasPicture = !isPinned && skyMap.ShowOnlyObjectsWithPicture
            && (OverlayEngine.HasVerifiedPicture(db, gridIndex)
                || (objIndex != default && OverlayEngine.HasVerifiedPicture(db, objIndex)));

        return OverlayEngine.PassesLayerFilter(
            objectType, isPinned, hasPicture,
            skyMap.ShowObjectOverlay, skyMap.ShowDarkNebulae, skyMap.ShowOnlyObjectsWithPicture);
    }

    /// <summary>
    /// Clear the selected object (e.g. on right-click or dedicated "clear" key).
    /// </summary>
    public static void ClearSelection(SkyMapSearchState search)
    {
        search.InfoPanel = null;
    }

    // -----------------------------------------------------------------
    // Private helpers
    // -----------------------------------------------------------------

    private static bool TryResolveToObject(
        ICelestialObjectDB db, string entry, out CelestialObject obj)
    {
        if (db.TryResolveCommonName(entry, out var matches) && matches.Count > 0
            && db.TryLookupByIndex(matches[0], out obj))
        {
            return true;
        }
        if (db.TryLookupByIndex(entry, out obj))
        {
            return true;
        }
        obj = default;
        return false;
    }

    /// <summary>
    /// Builds an info panel for a solar-system body from its entry in the atlas's planet cache: the LIVE
    /// ephemeris RA/Dec, the LIVE apparent magnitude and physical aspect at the viewing instant (so a time
    /// scrub moves the magnitude as it moves the dot; the catalogue's single reference magnitude was off by
    /// magnitudes for most of Mars's synodic cycle), the planet's catalog metadata (<see cref="ObjectType.Planet"/>,
    /// B-V, name), and the constellation it is CURRENTLY in -- computed from the live position via
    /// <see cref="ConstellationBoundary.TryFindConstellation(double, double, out Constellation)"/>,
    /// since planets wander and have no fixed constellation in the catalog. Falls back to a bare named
    /// position when the catalog has no entry for the index (e.g. a minimal test DB).
    /// </summary>
    // internal (not private) so the per-frame info-panel redraw can rebuild a selected planet's
    // panel from its LIVE position as the viewing time advances -- see SkyMapTab.DrawSearchAndInfoPanel.
    internal static SkyMapInfoPanelData PlanetInfoPanel(
        ICelestialObjectDB db, in SkyMapState.PlanetMarker planet,
        double siteLat, double siteLon, DateTimeOffset viewingUtc, in SiteContext site)
    {
        var (planetIdx, raHours, decDeg) = planet;
        var constellation = ConstellationBoundary.TryFindConstellation(raHours, decDeg, out var c)
            ? c
            : default;

        if (db.TryLookupByIndex(planetIdx, out var obj))
        {
            // The catalogue calls the Sun "Sol" and the Moon "Luna"; the map's labels and the orrery's say Sun and Moon, and so does
            // their panel (GetPlanetLabel).
            var title = planetIdx == CatalogIndex.Sol ? "Sun" : planetIdx == CatalogIndex.Moon ? "Moon" : obj.DisplayName;
            return SkyMapInfoPanelData.FromPosition(
                title, raHours, decDeg, siteLat, siteLon, viewingUtc, site)
                with
                {
                    ObjType = obj.ObjectType,
                    VMag = float.IsNaN(planet.VMag) ? (float)obj.V_Mag : planet.VMag,
                    BMinusV = (float)obj.BMinusV,
                    Constellation = constellation,
                    Index = planetIdx,
                    Aspect = planet.Aspect,
                };
        }

        // No catalog entry (minimal DB / tests): a bare named position, still tagged with the
        // current constellation and carrying the live magnitude and aspect.
        var name = planetIdx == CatalogIndex.Moon ? "Moon"
            : planetIdx == CatalogIndex.Sol ? "Sun"
            : planetIdx.ToCanonical();
        return SkyMapInfoPanelData.FromPosition(name, raHours, decDeg, siteLat, siteLon, viewingUtc, site)
            with { Constellation = constellation, VMag = planet.VMag, Aspect = planet.Aspect };
    }

    /// <summary>
    /// Builds an info panel for a comet: its LIVE ephemeris RA/Dec + predicted magnitude, the
    /// <see cref="ObjectType.Comet"/> tag, the canonical designation, the common name (folded into the
    /// display title when SBDB has one), and the constellation the comet is CURRENTLY in (comets wander,
    /// so the constellation is computed from the live position, exactly like a planet). The vmag sparkline
    /// is drawn separately from the state-cached curve, so it is not carried on the panel struct.
    /// </summary>
    // internal so the per-frame info-panel redraw can rebuild a selected comet's panel from its LIVE
    // position as the viewing time advances -- see SkyMapTab.DrawSearchAndInfoPanel.
    internal static SkyMapInfoPanelData CometInfoPanel(
        ICometRepository comets, CatalogIndex idx,
        double raHours, double decDeg, double mag,
        double siteLat, double siteLon, DateTimeOffset viewingUtc, in SiteContext site)
    {
        var canonical = idx.ToCanonical();
        var name = comets.TryGet(idx, out var el) ? el.DisplayName : canonical;
        var constellation = ConstellationBoundary.TryFindConstellation(raHours, decDeg, out var c) ? c : default;

        return SkyMapInfoPanelData.FromPosition(name, raHours, decDeg, siteLat, siteLon, viewingUtc, site)
            with
            {
                Canonical = canonical,
                ObjType = ObjectType.Comet,
                VMag = (float)mag,
                Constellation = constellation,
                Index = idx,
            };
    }

    /// <summary>
    /// Builds an info panel for a meteor shower: its radiant for the viewing night, the
    /// <see cref="ObjectType.MeteorShower"/> tag and the constellation the radiant is in. A shower outside its activity
    /// window says so in its title, since there is no radiant to watch that night.
    /// </summary>
    internal static SkyMapInfoPanelData MeteorShowerInfoPanel(
        MeteorShower shower, CatalogIndex idx, MeteorShowerRadiant radiant,
        double siteLat, double siteLon, DateTimeOffset viewingUtc, in SiteContext site)
    {
        var constellation = ConstellationBoundary.TryFindConstellation(radiant.RaHours, radiant.DecDeg, out var c) ? c : default;
        var name = radiant.Active ? shower.Name : shower.Name + " (not active)";

        // The rate at the site is the night calendar's own (MeteorShowerNights.ForShowerAt), so the two say the same number.
        var detail = MeteorShowerText.Zhr(shower);
        // Only on the peak night: off it the table gives an upper bound, not a rate (MeteorShowerNight.ExpectedRate).
        if (radiant.Active && MeteorShowerNights.ForShowerAt(shower, siteLat, siteLon, viewingUtc) is { IsPeakNight: true } tonight)
        {
            detail += "   " + MeteorShowerText.Rate(tonight);
        }

        return SkyMapInfoPanelData.FromPosition(name, radiant.RaHours, radiant.DecDeg, siteLat, siteLon, viewingUtc, site)
            with
            {
                Detail = detail,
                DetailNote = MeteorShowerText.Peak(shower, viewingUtc, siteLat, siteLon),
                Canonical = shower.Code,
                ObjType = ObjectType.MeteorShower,
                VMag = float.NaN,
                Constellation = constellation,
                Index = idx,
            };
    }

    private static CelestialObjectShape? ResolveShape(ICelestialObjectDB db, CatalogIndex idx)
        => db.TryGetShape(idx, out var shape) ? shape : null;

    private static void SlewTo(SkyMapState skyMap, double raHours, double decDeg)
        => SkyMapViewActions.CenterOn(skyMap, raHours, decDeg);
}
