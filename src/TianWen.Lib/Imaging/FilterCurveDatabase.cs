using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Loads filter transmission curves (<c>filter_curves.gs.gz</c>) and sensor QE
/// curves (<c>sensor_qe.gs.gz</c>) from embedded resources. Provides fuzzy
/// name-based lookup for both. Use <see cref="LoadAsync"/> once at startup.
/// </summary>
public static class FilterCurveDatabase
{
    private static readonly ConcurrentDictionary<string, FilterCurve> _filtersByNormalizedName = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, FilterCurve> _sensorsByNormalizedName = new(StringComparer.Ordinal);
    private static ImmutableArray<FilterCurve> _allFilters = ImmutableArray<FilterCurve>.Empty;
    // How many filter names each token appears in. Lets the matcher ask whether an unmatched token
    // is a generic qualifier or the word that makes one curve specific, WITHOUT a hand-kept
    // stop-list -- the answer is a property of the catalogue, so it stays right as curves are added.
    private static FrozenDictionary<string, int> _filterTokenFrequency =
        FrozenDictionary<string, int>.Empty;
    private static ImmutableArray<FilterCurve> _allSensors = ImmutableArray<FilterCurve>.Empty;
    private static ImmutableArray<FilterCurve> _allSeds = ImmutableArray<FilterCurve>.Empty;
    // Sorted by B-V for the binary search of TryGetSedByBv
    private static ImmutableArray<(double Bv, FilterCurve Sed)> _sedsByBv = ImmutableArray<(double, FilterCurve)>.Empty;
    // The one load, shared by every caller (SharedLoad): no caller can cancel it, and a failed one is not kept.
    private static readonly SharedLoad _load = new(DoLoadAsync);

    public static bool IsLoaded => _load.IsDone;

    /// <summary>All loaded filter curves in insertion order.</summary>
    public static ImmutableArray<FilterCurve> AllFilters => _allFilters;

    /// <summary>All loaded sensor QE curves in insertion order.</summary>
    public static ImmutableArray<FilterCurve> AllSensors => _allSensors;

    /// <summary>All loaded Pickles stellar SEDs.</summary>
    public static ImmutableArray<FilterCurve> AllSeds => _allSeds;

    /// <summary>Backward-compat alias for <see cref="AllFilters"/>.</summary>
    public static ImmutableArray<FilterCurve> AllCurves => _allFilters;

    /// <summary>
    /// Loads <c>filter_curves.gs.gz</c>, <c>sensor_qe.gs.gz</c>, and
    /// <c>pickles_sed.gs.gz</c> from embedded resources.
    /// Idempotent: subsequent calls are no-ops.
    /// </summary>
    public static ValueTask LoadAsync(CancellationToken ct = default) => _load.RunAsync();

    private static async Task DoLoadAsync()
    {
        // The three files come from the process's data file source (#2161): embedded, or supplied by a host
        // whose build switched TianWen.Lib.EmbeddedData.Imaging off. One that is nowhere loads as empty.
        var dataFiles = DataFiles.Source;

        // The load is the process's, shared by every caller, so it is no caller's to cancel: SharedLoad hands
        // it no token, and under the first caller's a cancelled session or render would fail it for everyone
        // waiting on it.
        var ct = CancellationToken.None;

        using var filterStream = await dataFiles.OpenAsync("filter_curves.gs.gz", ct);
        LoadResource(filterStream, _filtersByNormalizedName, indexOriginStems: true, out var filters);
        ImmutableInterlocked.Update(ref _allFilters, (_, incoming) => incoming, filters);

        var freq = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in _allFilters)
        {
            foreach (var t in TokenizeFromUnderscores(f.Name).Distinct(StringComparer.Ordinal))
            {
                freq[t] = freq.TryGetValue(t, out var n) ? n + 1 : 1;
            }
        }
        _filterTokenFrequency = freq.ToFrozenDictionary(StringComparer.Ordinal);

        using var sensorStream = await dataFiles.OpenAsync("sensor_qe.gs.gz", ct);
        LoadResource(sensorStream, _sensorsByNormalizedName, indexOriginStems: false, out var sensors);
        ImmutableInterlocked.Update(ref _allSensors, (_, incoming) => incoming, sensors);

        // Sensor model names are short and unambiguous (e.g. "IMX533"); 
        // index by un-normalised upper-case EXTNAME for exact case-insensitive lookup.
        foreach (var s in _allSensors)
            _sensorsByNormalizedName.TryAdd(s.Name.ToUpperInvariant(), s);

        // The spectra, and the stars among them by colour.
        using var sedStream = await dataFiles.OpenAsync("pickles_sed.gs.gz", ct);
        LoadResource(sedStream, new ConcurrentDictionary<string, FilterCurve>(StringComparer.Ordinal),
            indexOriginStems: false, out var seds);
        ImmutableInterlocked.Update(ref _allSeds, (_, incoming) => incoming, seds);
        IndexStarsByColour();
    }

    /// <summary>
    /// The kinds of star whose spectra a star can be given by its colour: for every B-V the kind that a catalogue limited by brightness holds most
    /// of, dwarfs up to K0 and giants beyond.
    /// </summary>
    /// <remarks>
    /// <para><b>Every spectrum of a kind, each by the colour it shows itself.</b> The library holds up to three under one name, the ordinary star's and
    /// its metal-poor and metal-rich ones', and their B-V lie up to 0.17 apart. So the colour is read off the spectrum
    /// (<see cref="InstrumentalColour"/>) and written down nowhere: a table of names and colours gave one spectrum the colour of its namesake.</para>
    /// <para><b>A K5 giant is the last.</b> From there to M6 the B-V of a giant stays at 1.5 to 1.6 while its green falls to a third of its red, so
    /// the colour of a redder star no longer says which it is, and reddened ones stand there too. Of K5, M0, M1 and M2 as the last one, K5 agrees
    /// best with the other stars, in 30 stacks through a 3 nm filter with 47,788 stars, and in 25 through wide filters with 28,845 no other does
    /// better (2026-12-31).</para>
    /// <para><b>The colour is not looked up by type any more</b> (until 2026-12-31). That table held the M giants 0.16 to 0.32 too blue, so an
    /// orange giant, the most common red star, was given an M giant's spectrum, with nearly twice the red through a 3 nm filter; and it read the
    /// name of the average galaxy's spectrum as an A star's, and gave it to some of those.</para>
    /// </remarks>
    private static readonly FrozenSet<string> StarsByColour = new[]
    {
        "O5V", "O9V", "B0V", "B1V", "B3V", "B57V", "B8V", "B9V", "A0V", "A2V", "A3V", "A5V", "A7V", "F0V", "F2V", "F5V", "F6V", "F8V",
        "G0V", "G2V", "G5V", "G8V", "K0V",
        "K0III", "K1III", "K2III", "K3III", "K4III", "K5III",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Bessell's B and V (1990, PASP 102, 1181), which define the B-V a catalogue states: how much of the light passes, every 100 Angstrom from 3600 and from 4700.
    private static ReadOnlySpan<double> BessellB =>
        [0, .03, .134, .567, .92, .978, 1, .978, .935, .853, .74, .64, .536, .424, .325, .235, .15, .095, .043, .009, 0];
    private static ReadOnlySpan<double> BessellV =>
        [0, .03, .163, .458, .78, .967, 1, .973, .898, .792, .684, .574, .461, .359, .27, .197, .135, .081, .045, .025, .017, .013, .009, 0];

    private static void IndexStarsByColour()
    {
        // A B-V of zero is an A0 dwarf's, by definition. The spectra are looked through as read so far: the lookups by name answer only once the load
        // that runs this is done.
        if (!TryFindSed("A0V", out var white))
        {
            return;
        }

        var zero = InstrumentalColour(white);
        _sedsByBv = [.. _allSeds.Where(static sed => StarsByColour.Contains(sed.Name))
            .Select(sed => (Bv: InstrumentalColour(sed) - zero, Sed: sed))
            .OrderBy(static star => star.Bv)];
    }

    /// <summary>How much fainter a spectrum is in B than in V, in magnitudes, without the constant that makes an A0 dwarf's zero.</summary>
    private static double InstrumentalColour(FilterCurve sed)
    {
        return -2.5 * Math.Log10(Through(sed, 3600, BessellB) / Through(sed, 4700, BessellV));

        // Both bands begin and end at nothing, so the plain sum is the trapezoidal one.
        static double Through(FilterCurve sed, double from, ReadOnlySpan<double> passes)
        {
            const int Steps = 10;
            var sum = 0.0;
            for (var i = 0; i < (passes.Length - 1) * Steps; i++)
            {
                var (at, part) = (i / Steps, (double)(i % Steps) / Steps);
                sum += sed.Interpolate(from + (100.0 / Steps * i)) * (passes[at] + (part * (passes[at + 1] - passes[at])));
            }

            return sum;
        }
    }

    private static bool TryFindSed(string name, out FilterCurve sed)
    {
        foreach (var s in _allSeds)
        {
            if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                sed = s;
                return true;
            }
        }

        sed = default;
        return false;
    }

    private static void LoadResource(
        Stream? stream,
        ConcurrentDictionary<string, FilterCurve> dict, bool indexOriginStems,
        out ImmutableArray<FilterCurve> curves)
    {
        curves = ImmutableArray<FilterCurve>.Empty;

        if (stream is null) return;

        byte[] decompressed;
        using (var gz = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true))
        using (var ms = new MemoryStream())
        {
            gz.CopyTo(ms);
            decompressed = ms.ToArray();
        }

        var builder = ImmutableArray.CreateBuilder<FilterCurve>();
        foreach (var recMem in AsciiRecordReader.EnumerateRecords(decompressed))
        {
            var rec = recMem.Span;
            if (rec.IsEmpty) continue;

            var name     = AsciiRecordReader.ReadString(AsciiRecordReader.TakeField(ref rec));
            var origin   = AsciiRecordReader.ReadString(AsciiRecordReader.TakeField(ref rec));
            var nPoints  = (int)AsciiRecordReader.ReadDouble(AsciiRecordReader.TakeField(ref rec));
            var wlBytes  = AsciiRecordReader.TakeField(ref rec);
            var tpBytes  = AsciiRecordReader.TakeField(ref rec); // last field

            var wavelengths = AsciiRecordReader.ReadDoubleArray(wlBytes);
            var throughputs = AsciiRecordReader.ReadDoubleArray(tpBytes);

            var curve = new FilterCurve(
                name,
                origin,
                ImmutableArray.Create(wavelengths),
                ImmutableArray.Create(throughputs));

            builder.Add(curve);
            dict[NormalizeName(name)] = curve;

            // For filters: also index by origin filename stem (without extension)
            // to help match user-provided names. Sensors don't need this.
            if (indexOriginStems)
            {
                var originStem = Path.GetFileNameWithoutExtension(origin);
                if (originStem.Length > 0)
                    dict.TryAdd(NormalizeName(originStem), curve);
            }
        }

        curves = builder.ToImmutable();
    }

    // ------------------------------------------------------------------ Filters

    /// <summary>
    /// Looks up the exact filter curve by SASP internal name (EXTNAME).
    /// </summary>
    public static bool TryGetFilter(string filterName, [NotNullWhen(true)] out FilterCurve curve)
    {
        curve = default;
        if (!IsLoaded) return false;
        return _filtersByNormalizedName.TryGetValue(NormalizeName(filterName), out curve);
    }

    /// <summary>
    /// Finds the best-matching filter curve for a user-provided filter name via
    /// token overlap. See <see cref="Tokenize"/> and <see cref="TokenizeFromUnderscores"/>.
    /// </summary>
    public static bool TryMatchFilter(string userFilterName, [NotNullWhen(true)] out FilterCurve curve)
    {
        curve = default;
        if (!IsLoaded || string.IsNullOrWhiteSpace(userFilterName)) return false;

        var needle = NormalizeName(userFilterName);
        if (needle.Length == 0) return false;

        if (_filtersByNormalizedName.TryGetValue(needle, out curve))
            return true;

        var needleTokens = Tokenize(userFilterName);
        if (needleTokens.Count == 0) return false;

        FilterCurve? best = null;
        var bestScore = int.MinValue;

        foreach (var entry in _allFilters)
        {
            var keyTokens = TokenizeFromUnderscores(entry.Name);
            var shared = 0;
            foreach (var nt in needleTokens)
                foreach (var kt in keyTokens)
                    if (string.Equals(nt, kt, StringComparison.Ordinal))
                        shared++;

            // A single one- or two-character needle is a bare channel letter ('R', 'Ha'), which
            // shares no token with any key but does end one. Kept deliberately, and flagged,
            // because it is the ONE case a partial match of a short key is still informative.
            var viaSuffix = false;
            if (shared == 0)
            {
                if (needleTokens.Count == 1 && needleTokens[0].Length <= 2 &&
                    NormalizeName(entry.Name).EndsWith(needleTokens[0], StringComparison.Ordinal))
                {
                    shared = 1;
                    viaSuffix = true;
                }
                else continue;
            }

            // Gate: at least half the key's tokens must be covered
            if (shared * 2 < keyTokens.Count) continue;

            // A two-token key is BRAND + CHANNEL ("OPTOLONG_B", "BAADER_R"), so the half-coverage
            // gate above is satisfied by the brand alone -- and a brand is not a filter. That is a
            // confidently WRONG answer rather than a missing one, and it has cost this code three
            // separate bugs: "Optolong L-eNhance" resolved to OPTOLONG_B (a broadband blue dichroic
            // standing in for a dual-band Ha+OIII), a bare "IDAS" resolved to IDAS_NBZ, and
            // "CFA_R" resolved to BAADER_R and put a mono dichroic into a modelled OSC throughput.
            // So a short key must be covered in FULL. The suffix path is exempt: it never had more
            // than one token to offer.
            if (!viaSuffix && keyTokens.Count <= 2 && shared < keyTokens.Count) continue;

            // An unmatched key token that appears in NO OTHER filter name is the word that makes
            // this curve specific, and the written name did not use it -- so this is a more specific
            // product than the card names, not a match for it. Adding OPTOLONG_L_QUAD_ENHANCE made
            // four other Optolong names resolve to it (L-eNhance, L-eXtreme, L-Ultimate, and the
            // bare forms), because "optolong" plus the single letter "l" already covers half a
            // four-token key. The discriminating word is "quad", and it is unmatched in every one.
            //
            // Frequency rather than a stop-list, because the distinction is not lexical: "idas" is
            // unmatched by "LPS-D3" and must be ALLOWED (it names three curves, so it is a brand),
            // "light" and "pollution" are unmatched by "IDAS LPS P3" and must be allowed (two curves
            // each, a series suffix), while "quad" names exactly one. Nothing here is hand-listed,
            // so a curve added later cannot silently invalidate it.
            if (!viaSuffix)
            {
                var tooSpecific = false;
                foreach (var kt in keyTokens)
                {
                    if (needleTokens.Contains(kt, StringComparer.Ordinal)) continue;
                    if (_filterTokenFrequency.TryGetValue(kt, out var df) && df <= 1)
                    {
                        tooSpecific = true;
                        break;
                    }
                }
                if (tooSpecific) continue;
            }

            // And the general form, which is what document frequency cannot reach: if the written
            // name carries a token the curve's name lacks AND the curve's name carries one the
            // written name lacks, the two are naming DIFFERENT products. Neither is a more specific
            // version of the other; they diverge.
            //
            // This is the collision that adding OPTOLONG_L_ULTIMATE creates and the frequency gate
            // sleeps through: "ultimate" appears in seven names (the six pre-convolved Canon/Sony
            // combos plus the standalone), so it is not rare, while "optolong" plus the single
            // letter "l" already clears the half-coverage bar on a three-token key -- so L-eNhance
            // and L-eXtreme both landed on the L-Ultimate curve. Here {enhance} against {ultimate}
            // is a two-sided difference and the match is refused.
            //
            // It is strictly narrower than it looks, because a needle that merely says LESS than the
            // key still matches: "LPS-D3" leaves {idas} unmatched on the key side only, "IDAS LPS P3"
            // leaves {light, pollution}, "Askar D1" leaves {colourmagic}, and a verbose card like
            // "Baader R CCD 31mm" leaves {ccd, 31, mm} on the needle side only. All still resolve.
            // A tokenisation artifact cannot trigger it either: "Askar Colour Magic D1" normalises
            // to the curve's own name and returns on the exact path above, never reaching here.
            //
            // Single-character tokens deliberately COUNT: "Baader B" against BAADER_R is {b} versus
            // {r}, which is exactly the two-sided difference this rejects, and must be.
            if (!viaSuffix)
            {
                var needleHasOwn = false;
                foreach (var nt in needleTokens)
                {
                    if (!keyTokens.Contains(nt, StringComparer.Ordinal))
                    {
                        needleHasOwn = true;
                        break;
                    }
                }
                if (needleHasOwn)
                {
                    var keyHasOwn = false;
                    foreach (var kt in keyTokens)
                    {
                        if (!needleTokens.Contains(kt, StringComparer.Ordinal))
                        {
                            keyHasOwn = true;
                            break;
                        }
                    }
                    if (keyHasOwn) continue;
                }
            }

            var extraTokens = keyTokens.Count - shared;
            var score = shared * 10 - extraTokens;
            if (score > bestScore)
            {
                bestScore = score;
                best = entry;
            }
        }

        if (bestScore > 0 && best is { } bestMatch)
        {
            curve = bestMatch;
            return true;
        }
        return false;
    }

    // Keep backward compat aliases
    public static bool TryGetCurve(string filterName, [NotNullWhen(true)] out FilterCurve curve)
        => TryGetFilter(filterName, out curve);
    public static bool TryMatchCurve(string userFilterName, [NotNullWhen(true)] out FilterCurve curve)
        => TryMatchFilter(userFilterName, out curve);

    // ------------------------------------------------------------------ Sensors

    /// <summary>
    /// Looks up a sensor QE curve by sensor die model, e.g. "IMX533" or "imx533".
    /// Matching is case-insensitive; returns false if not loaded or unknown.
    /// </summary>
    public static bool TryGetSensor(string sensorModel, [NotNullWhen(true)] out FilterCurve curve)
    {
        curve = default;
        if (!IsLoaded || string.IsNullOrWhiteSpace(sensorModel)) return false;
        return _sensorsByNormalizedName.TryGetValue(sensorModel.ToUpperInvariant(), out curve);
    }

    /// <summary>
    /// Sensor dies whose QE curve in <c>sensor_qe.gs.gz</c> is not named by the bare die.
    /// </summary>
    private static readonly FrozenDictionary<string, string> _dieToCurve =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["IMX462"] = "IMX462_SEESTAR",
            ["MN34230"] = "PANASONIC_MN34230",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static bool TryGetCurveForDie(string die, [NotNullWhen(true)] out FilterCurve curve)
    {
        if (TryGetSensor(die, out curve)) return true;
        if (_dieToCurve.TryGetValue(die.ToUpperInvariant(), out var name)) return TryGetSensor(name, out curve);
        curve = default;
        return false;
    }

    /// <summary>
    /// Tries to find a sensor QE curve from a camera product name (e.g. "ZWO ASI533MC Pro").
    /// Order: (1) the input itself as a curve name or a die, through the die-to-curve table;
    /// (2) <see cref="TianWen.DAL.SensorModelNames"/>, and when it names a die that die's answer
    /// is final, true or false, because a heuristic could only guess a different die; (3) for
    /// names DAL does not know, a normalised substring match and then a digit heuristic.
    /// </summary>
    public static bool TryMatchSensor(string productName, [NotNullWhen(true)] out FilterCurve curve)
    {
        curve = default;
        if (!IsLoaded || string.IsNullOrWhiteSpace(productName)) return false;

        if (TryGetCurveForDie(productName.Trim(), out curve))
            return true;

        // The product-name-to-die table, and the rules for a key (longest key wins, no bare word inside
        // another product's name, the not-keyed lines such as Player One Apollo), are TianWen.DAL's
        // SensorModelNames; a new camera is keyed there (a TianWen.DAL flight), never here.
        if (TianWen.DAL.SensorModelNames.TryGetSensorModel(productName, out var die))
            return TryGetCurveForDie(die, out curve);

        var needle = NormalizeName(productName);

        // Try normalized substring match (handles "IMX533" in "ZWO ASI533MC Pro"
        // only if the product name happens to contain the sensor prefix)
        foreach (var (key, c) in _sensorsByNormalizedName)
        {
            if (key.Length >= 4 && needle.Contains(key, StringComparison.Ordinal))
            {
                curve = c;
                return true;
            }
        }

        // Extract numeric model from product name (e.g. "533" from "ASI533MC")
        // and match against sensor names: prefer shorter matching keys
        var numbers = ExtractNumbers(needle);
        FilterCurve? bestByNumber = null;
        var bestKeyLength = int.MaxValue;
        foreach (var num in numbers)
        {
            if (num.Length < 3) continue;
            foreach (var (key, c) in _sensorsByNormalizedName)
            {
                if (key.Contains(num, StringComparison.Ordinal) && key.Length < bestKeyLength)
                {
                    bestKeyLength = key.Length;
                    bestByNumber = c;
                }
            }
        }
        if (bestByNumber is { } bbn)
        {
            curve = bbn;
            return true;
        }

        return false;
    }

    /// <summary>Extracts contiguous digit sequences from a normalised string.</summary>
    private static List<string> ExtractNumbers(string normalised)
    {
        var results = new List<string>(2);
        var start = -1;
        for (var i = 0; i <= normalised.Length; i++)
        {
            if (i < normalised.Length && char.IsDigit(normalised[i]))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                results.Add(normalised[start..i]);
                start = -1;
            }
        }
        return results;
    }

    // ------------------------------------------------------------------ System throughput

    /// <summary>
    /// Computes the combined system throughput for a given sensor and set of
    /// optical filters: T_sys(λ) = QE(λ) × filter₁(λ) × filter₂(λ) × …
    /// Returns null if the sensor model or any filter name cannot be resolved.
    /// </summary>
    /// <summary>
    /// Widest total passband, in nanometres, that still counts as LINE-SELECTIVE: a filter that passes
    /// emission lines rather than a stellar continuum.
    /// </summary>
    /// <remarks>
    /// <b>Measured over all 183 shipped curves rather than chosen</b>, and there is a real gap to put it
    /// in. Summing each curve's width above half peak (<see cref="FilterCurve.PassbandWidthNm"/>): true
    /// dual-band filters land at 3 to 8 nm (L-Ultimate, Antlia ALP-T, L-eXtreme), the tri-band and
    /// duo-narrowband family at 24 to 34 nm (IDAS NBZ, L-eNhance, Antlia Triband), and then nothing at all
    /// until 42 nm, where the UHC-style light-pollution filters begin and run into the broadband camera
    /// channels (Nikon R at 50 to 60 nm, Johnson U at 53, Canon R at 68 to 70). 38 sits in that gap.
    /// <para>
    /// UHC and broader therefore count as broadband here. That is deliberate: those overlap a genuine
    /// broadband R channel in width, so no threshold can separate them, and calling a real R filter
    /// narrowband would be the worse error.
    /// </para>
    /// </remarks>
    public const double LineSelectiveMaxWidthNm = 38.0;

    /// <summary>
    /// Whether every channel of a system throughput is line-selective, i.e. the frame was taken through a
    /// filter that passes emission lines instead of a continuum.
    /// </summary>
    /// <remarks>
    /// Asked of the throughputs a caller already has rather than of a filter NAME, so it cannot disagree
    /// with what those throughputs were used for: <see cref="BuildChannelThroughputs"/> is what SPCC
    /// integrates its SEDs against, and this is a property of that same product of sensor and filter. A
    /// name would have to go back through the matcher and could answer differently.
    /// </remarks>
    public static bool IsLineSelective(in FilterCurve r, in FilterCurve g, in FilterCurve b)
        => r.PassbandWidthNm() is > 0 and <= LineSelectiveMaxWidthNm
        && g.PassbandWidthNm() is > 0 and <= LineSelectiveMaxWidthNm
        && b.PassbandWidthNm() is > 0 and <= LineSelectiveMaxWidthNm;

    /// <summary>
    /// How strongly a colour camera's red, green and blue see each wavelength with no filter before them: the camera's own three curves where the
    /// data has them (a Canon), else those of Sony's colour sensors, which the astronomical cameras hold. False for a picture of no colour camera.
    /// </summary>
    /// <remarks>
    /// Nothing goes on top for the sensor: the three curves hold its sensitivity already. <see cref="BuildChannelThroughputs"/> counts it a second
    /// time, which hardly moves a balance but moves the white between two lines far apart by an eighth, so what the colours see of each other's
    /// line (<see cref="LineLeak"/>) is read off these.
    /// </remarks>
    internal static bool TryGetColourCurves(ImageMeta meta, out (FilterCurve R, FilterCurve G, FilterCurve B) curves)
    {
        curves = default;
        if (!IsLoaded || meta.SensorType is not (SensorType.RGGB or SensorType.Color))
        {
            return false;
        }

        foreach (var model in (ReadOnlySpan<string?>)[meta.SensorModel, meta.Instrument])
        {
            if (model is { Length: > 0 } && TryGetTriple(NormaliseModelForFilterLookup(model), out curves))
            {
                return true;
            }
        }

        return TryGetTriple("SONY_COLOR_SENSOR", out curves);

        static bool TryGetTriple(string camera, out (FilterCurve R, FilterCurve G, FilterCurve B) three)
        {
            three = default;
            if (camera.Length == 0 || !TryGetFilter($"{camera}_R", out var r) || !TryGetFilter($"{camera}_G", out var g) || !TryGetFilter($"{camera}_B", out var b))
            {
                return false;
            }

            three = (r, g, b);
            return true;
        }
    }

    public static FilterCurve? ComputeSystemThroughput(string sensorModel, params string[] filterNames)
    {
        if (!TryGetSensor(sensorModel, out var qe))
            return null;

        var curves = new List<FilterCurve>(filterNames.Length + 1) { qe };
        foreach (var fn in filterNames)
        {
            if (TryMatchFilter(fn, out var fc))
                curves.Add(fc);
            else
                return null;
        }

        var sensorName = sensorModel.Length > 0 ? sensorModel : "UnknownSensor";
        return FilterCurve.Combine($"{sensorName}+{string.Join("+", filterNames)}",
            curves.ToArray().AsSpan());
    }

    /// <summary>
    /// Builds per-channel system throughput curves from image metadata.
    /// For colour cameras, includes Sony colour sensor CFA curves.
    /// For mono cameras, <paramref name="redFilter"/>/<paramref name="greenFilter"/>/
    /// <paramref name="blueFilter"/> must be provided per channel.
    /// The additional optical filter from the image (e.g. LP, UV/IR cut) is included
    /// in all channels when its name can be resolved.
    /// <para>
    /// "Colour" here means <see cref="SensorType.RGGB"/> OR <see cref="SensorType.Color"/>:
    /// a debayered OSC integration has exactly the spectral response of the mosaic it came
    /// from, and its planes are R/G/B in that order, so the CFA curves apply unchanged. Gating
    /// on RGGB alone returned <c>null</c> for every already-debayered colour master (a 3-plane
    /// image classifies as Color -- see <c>SensorTypeEx.FromFITSValue</c>), which silently
    /// disabled SPCC on exactly the files a user opens in the viewer to colour-calibrate.
    /// </para>
    /// </summary>
    public static (FilterCurve R, FilterCurve G, FilterCurve B)? BuildChannelThroughputs(
        ImageMeta meta,
        string? redFilter = null,
        string? greenFilter = null,
        string? blueFilter = null)
    {
        if (!IsLoaded) return null;

        var sensorModel = meta.SensorModel is { Length: > 0 } sm ? sm
            : meta.Instrument; // fall back to instrument name

        // Try to find a sensor QE curve; non-Sony/IMX sensors (Canon, etc.) won't match.
        TryGetSensor(sensorModel, out var qe);
        if (qe.Name is null) TryMatchSensor(sensorModel, out qe);
        var hasQe = qe.Name is not null;

        // Additional optical filter (LP, UV/IR cut, etc.)
        var opticalFilterName = meta.Filter.FilterNameForFits;
        var hasOpticalFilter = opticalFilterName is { Length: > 0 }
            && opticalFilterName != meta.Filter.DisplayName; // skip bare coarse name

        // A colour image, whether still a mosaic or already debayered. See the remark on this
        // method: debayering does not change the per-channel spectral response, so the CFA
        // curves are the right model for both.
        var isColour = meta.SensorType is SensorType.RGGB or SensorType.Color;

        // For OSC, look up the per-channel CFA curves.
        // Canon/Nikon/Sony CFA curves are in the database keyed by brand.
        FilterCurve? cfaR = null, cfaG = null, cfaB = null;
        if (isColour)
        {
            TryMatchFilter("SONY_COLOR_SENSOR_R", out var cr);
            TryMatchFilter("SONY_COLOR_SENSOR_G", out var cg);
            TryMatchFilter("SONY_COLOR_SENSOR_B", out var cb);
            cfaR = cr; cfaG = cg; cfaB = cb;
        }

        // Build per-channel curves: QE × CFA × filter × optical
        var curvesR = new List<FilterCurve>(4);
        var curvesG = new List<FilterCurve>(4);
        var curvesB = new List<FilterCurve>(4);

        if (hasQe)
        {
            curvesR.Add(qe); curvesG.Add(qe); curvesB.Add(qe);
        }
        if (cfaR is { } cr2) curvesR.Add(cr2);
        if (cfaG is { } cg2) curvesG.Add(cg2);
        if (cfaB is { } cb2) curvesB.Add(cb2);

        // Only the caller's explicit per-channel filters go on top; a colour sensor's own CFA
        // response is already in via SONY_COLOR_SENSOR_* above. These three used to fall back to
        // "CFA_R" / "CFA_G" / "CFA_B" for a colour sensor, and NO SUCH CURVE EXISTS in
        // filter_curves.gs.gz -- the fuzzy TryMatchFilter then scored the two-token needle
        // ["cfa","r"] against ["baader","r"] and returned BAADER_R, so every OSC throughput was
        // silently QE x SonyCFA x a MONO dichroic RGB filter that is not in the light path. That
        // narrows each band well below the CFA's real passband and skews the SED integration SPCC
        // is built on. Measured on an SMC OSC master (QHY294C, 221x60s): dropping the phantom
        // filter moved the fit from (R 0.461, B 0.927) to (R 0.411, B 0.695).
        if (redFilter is { Length: > 0 } && TryMatchFilter(redFilter, out var rf)) curvesR.Add(rf);
        if (greenFilter is { Length: > 0 } && TryMatchFilter(greenFilter, out var gf)) curvesG.Add(gf);
        if (blueFilter is { Length: > 0 } && TryMatchFilter(blueFilter, out var bf)) curvesB.Add(bf);

        if (hasOpticalFilter && TryMatchFilter(opticalFilterName, out var ofc2))
        {
            curvesR.Add(ofc2);
            curvesG.Add(ofc2);
            curvesB.Add(ofc2);
        }

        if (curvesR.Count == 0 || curvesG.Count == 0 || curvesB.Count == 0)
            return null;

        var tsysR = curvesR.Count == 1 ? curvesR[0] : FilterCurve.Combine("tsysR", curvesR.ToArray().AsSpan());
        var tsysG = curvesG.Count == 1 ? curvesG[0] : FilterCurve.Combine("tsysG", curvesG.ToArray().AsSpan());
        var tsysB = curvesB.Count == 1 ? curvesB[0] : FilterCurve.Combine("tsysB", curvesB.ToArray().AsSpan());

        return (tsysR, tsysG, tsysB);
    }

    /// <summary>
    /// Derives a Luma stretch weight triple from the per-channel system throughput
    /// (<see cref="BuildChannelThroughputs"/>) by integrating each channel over its
    /// wavelength range and normalising the result to sum to 1. Captures the sensor's
    /// broadband response: an OSC IMX571 with a wide-bandpass green CFA will yield a
    /// different luma vector than a mono camera with narrowband Astrodon RGB filters.
    /// Returns <c>false</c> when the database is not loaded, the sensor cannot be
    /// resolved, or any channel integrates to zero (caller should fall back to a
    /// standard photometric profile in that case).
    /// </summary>
    /// <remarks>
    /// This is an unweighted broadband integral: no photopic V(<i>λ</i>) convolution,
    /// because the database does not ship the CIE 1931 luminosity function. The result
    /// is therefore "what fraction of the broadband photon flux lands in each channel"
    /// rather than "what fraction of perceived brightness." For typical OSC sensors the
    /// outcome lies near (1/3, 1/3, 1/3); for narrowband mono setups the dominant
    /// channel reflects the widest filter bandpass.
    /// </remarks>
    public static bool TryComputeSensorLumaWeights(ImageMeta meta, out (float R, float G, float B) weights)
    {
        weights = default;
        if (!IsLoaded) return false;

        // Require a recognised sensor model first -- "sensor-matched" weights must actually
        // include the sensor's QE curve. Without that we'd be returning CFA-only weights
        // dressed up as sensor-derived, which would silently mask SensorModel typos.
        var sensorModel = meta.SensorModel is { Length: > 0 } sm ? sm : meta.Instrument;
        if (sensorModel is null || sensorModel.Length == 0) return false;
        if (!TryGetSensor(sensorModel, out _) && !TryMatchSensor(sensorModel, out _)) return false;

        // Resolve a usable per-channel triple. If the natural lookup is degenerate (e.g. the
        // image was debayered downstream so SensorType is no longer RGGB), retry by forcing
        // the RGGB CFA path -- the user wants the OSC sensor's CFA distribution regardless
        // of whether pixel data is still Bayer-packed.
        if (!TryIntegrate(meta, out weights))
        {
            var oscMeta = meta with { SensorType = SensorType.RGGB };
            if (!TryIntegrate(oscMeta, out weights)) return false;
        }
        return true;

        static bool TryIntegrate(ImageMeta m, out (float R, float G, float B) result)
        {
            result = default;
            var throughputs = BuildChannelThroughputs(m);
            if (throughputs is not { } tsys) return false;

            var r = IntegrateThroughput(tsys.R);
            var g = IntegrateThroughput(tsys.G);
            var b = IntegrateThroughput(tsys.B);

            // Reject identical channels (mono+single-filter setup) -- those produce a
            // (1/3,1/3,1/3) triple that conveys nothing about the sensor's response.
            const double IdenticalChannelEpsilon = 1e-9;
            if (Math.Abs(r - g) < IdenticalChannelEpsilon
                && Math.Abs(g - b) < IdenticalChannelEpsilon)
            {
                return false;
            }

            var sum = r + g + b;
            if (sum <= 0 || double.IsNaN(sum) || double.IsInfinity(sum)) return false;

            result = ((float)(r / sum), (float)(g / sum), (float)(b / sum));
            return true;
        }

        static double IntegrateThroughput(FilterCurve curve)
        {
            if (curve.Count < 2) return 0;
            var wl = curve.Wavelengths;
            var tp = curve.Throughputs;
            var sum = 0.0;
            for (var i = 0; i < curve.Count - 1; i++)
            {
                var dx = wl[i + 1] - wl[i];
                sum += (tp[i] + tp[i + 1]) * 0.5 * dx;
            }
            return sum;
        }
    }

    // ------------------------------------------------------------------ SEDs (Pickles)

    /// <summary>
    /// The spectrum of a star of the Johnson colour <paramref name="bv"/>: the closest one of <see cref="StarsByColour"/>, the first or the
    /// last for a colour beyond them. False where the spectra are not loaded, or the colour is not known.
    /// </summary>
    public static bool TryGetSedByBv(double bv, [NotNullWhen(true)] out FilterCurve sed)
    {
        sed = default;
        if (_sedsByBv.Length == 0 || double.IsNaN(bv)) return false;

        // Binary search for closest B-V
        var seds = _sedsByBv;
        var lo = 0;
        var hi = seds.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (seds[mid].Bv < bv) lo = mid + 1;
            else hi = mid;
        }

        // Check neighbours for closest match
        var bestIdx = lo;
        var bestDist = Math.Abs(seds[lo].Bv - bv);
        if (lo > 0 && Math.Abs(seds[lo - 1].Bv - bv) < bestDist)
        {
            bestIdx = lo - 1;
            bestDist = Math.Abs(seds[lo - 1].Bv - bv);
        }
        if (lo < seds.Length - 1 && Math.Abs(seds[lo + 1].Bv - bv) < bestDist)
            bestIdx = lo + 1;

        sed = seds[bestIdx].Sed;
        return true;
    }

    /// <summary>
    /// Looks up a Pickles SED by exact spectral type name (EXTNAME), e.g. "G2V" or "M5III".
    /// Case-insensitive.
    /// </summary>
    public static bool TryGetSedByName(string spectralType, [NotNullWhen(true)] out FilterCurve sed)
    {
        sed = default;
        return IsLoaded && !string.IsNullOrWhiteSpace(spectralType) && TryFindSed(spectralType, out sed);
    }

    /// <summary>
    /// Computes expected per-channel flux ratios (R/G, B/G) for a given stellar
    /// SED viewed through per-channel system throughput curves.
    /// The G channel is the reference (ratio = 1.0).
    /// </summary>
    public static (double RG, double BG)? ComputeExpectedRatios(
        FilterCurve sed, FilterCurve tsysR, FilterCurve tsysG, FilterCurve tsysB)
    {
        var fluxR = FilterCurve.IntegrateSedThroughput(sed, tsysR);
        var fluxG = FilterCurve.IntegrateSedThroughput(sed, tsysG);
        var fluxB = FilterCurve.IntegrateSedThroughput(sed, tsysB);
        if (fluxG <= 0) return null;
        return (fluxR / fluxG, fluxB / fluxG);
    }

    /// <summary>
    /// Derives the camera-RGB to sRGB 3x3 colour matrix for the given camera
    /// model from the per-model spectral curves shipped in <c>filter_curves.gs.gz</c>
    /// (originating from SETI Astro's SASP_data.fits). Two dispatch strategies:
    ///
    /// <list type="number">
    /// <item><b>Canon-style (DSLR / mirrorless)</b>: look up
    /// <c>&lt;model&gt;_R/G/B</c> filter triples (e.g. <c>CANON_EOS_5D_MARK_II_R</c>).
    /// These SASP curves are end-to-end measurements that already incorporate
    /// the sensor's QE response, so no separate QE curve is folded in.</item>
    /// <item><b>Sony-style (ZWO / QHY / OSC astro)</b>: fall back to the
    /// generic <c>SONY_COLOR_SENSOR_R/G/B</c> CFA triple combined with a
    /// model-keyed sensor QE curve (e.g. <c>IMX571</c>).</item>
    /// </list>
    ///
    /// Returns the same 9-float row-major shape the dcraw factory matrix in
    /// <see cref="FC.SDK.Raw.CanonCameraProfile.ComputeRgbCam"/> produces, so
    /// callers can use either source interchangeably.
    /// </summary>
    /// <param name="cameraModel">EXIF model string (Canon) or sensor model
    /// (OSC astro). Free-form: the implementation normalises to the SASP
    /// filter-name convention (uppercase, runs of non-alphanumerics collapsed
    /// to single underscores).</param>
    /// <param name="matrix">9 floats, row-major camera-RGB to sRGB.</param>
    public static bool TryComputeCameraToSrgbMatrix(
        string cameraModel,
        [NotNullWhen(true)] out float[]? matrix)
    {
        matrix = null;
        if (string.IsNullOrEmpty(cameraModel) || !IsLoaded) return false;

        var key = NormaliseModelForFilterLookup(cameraModel);
        if (key.Length == 0) return false;

        // Strategy 1: per-camera CFA triple (Canon / Nikon / Pentax DSLRs in SASP).
        if (TryGetFilter($"{key}_R", out var camR)
            && TryGetFilter($"{key}_G", out var camG)
            && TryGetFilter($"{key}_B", out var camB))
        {
            var camXyz = CameraColorMatrix.ComputeCamXyz(camR, camG, camB);
            matrix = CameraColorMatrix.CamXyzToRgbCam(camXyz);
            return true;
        }

        // Strategy 2: sensor QE + generic Sony CFA (IMX OSC astro cameras).
        if ((TryGetSensor(cameraModel, out var qe) || TryMatchSensor(cameraModel, out qe))
            && TryGetFilter("SONY_COLOR_SENSOR_R", out var sonyR)
            && TryGetFilter("SONY_COLOR_SENSOR_G", out var sonyG)
            && TryGetFilter("SONY_COLOR_SENSOR_B", out var sonyB))
        {
            var camXyz = CameraColorMatrix.ComputeCamXyz(qe, sonyR, sonyG, sonyB);
            matrix = CameraColorMatrix.CamXyzToRgbCam(camXyz);
            return true;
        }

        return false;
    }

    /// <summary>Map a free-form camera model string to the SASP filter-name
    /// convention: uppercase ASCII, every run of non-alphanumeric characters
    /// collapsed to a single underscore. Leading/trailing underscores trimmed.
    /// <c>"Canon EOS 5D Mark II"</c> -> <c>"CANON_EOS_5D_MARK_II"</c>.</summary>
    private static string NormaliseModelForFilterLookup(string model)
    {
        Span<char> buffer = stackalloc char[model.Length];
        var w = 0;
        var lastWasUnderscore = true; // treat leading non-alnums as already-emitted underscore
        foreach (var c in model)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                buffer[w++] = char.ToUpperInvariant(c);
                lastWasUnderscore = false;
            }
            else if (!lastWasUnderscore)
            {
                buffer[w++] = '_';
                lastWasUnderscore = true;
            }
        }
        // Trim trailing underscore.
        if (w > 0 && buffer[w - 1] == '_') w--;
        return new string(buffer[..w]);
    }

    // ------------------------------------------------------------------ Token helpers

    internal static string NormalizeName(string name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        Span<char> buffer = stackalloc char[name.Length];
        var w = 0;
        foreach (var c in name)
            if (char.IsAsciiLetterOrDigit(c))
                buffer[w++] = char.ToLowerInvariant(c);
        return new string(buffer[..w]);
    }

    private static List<string> Tokenize(string name)
    {
        var tokens = new List<string>(6);
        var span = name.AsSpan();
        var start = -1;
        for (var i = 0; i <= span.Length; i++)
        {
            if (i < span.Length && char.IsAsciiLetterOrDigit(span[i]))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                var token = span[start..i].ToString();
                tokens.Add(token.ToLowerInvariant());
                start = -1;
            }
        }
        return tokens;
    }

    /// <summary>
    /// Splits a CURVE's own name into the tokens the matcher compares. Internal rather than private
    /// so a test can group the embedded curves the same way the matcher reads them: a probe that
    /// substring-matched instead reported <c>OPTOLONG_L_ENHANCE</c> under "Ha", because "enHAnce"
    /// contains it.
    /// </summary>
    internal static List<string> TokenizeFromUnderscores(string name)
    {
        var parts = name.Split(['_', '/'], StringSplitOptions.RemoveEmptyEntries);
        var tokens = new List<string>(parts.Length * 2);
        foreach (var part in parts)
        {
            var subTokens = Tokenize(part);
            tokens.AddRange(subTokens);
        }
        return tokens;
    }
}
