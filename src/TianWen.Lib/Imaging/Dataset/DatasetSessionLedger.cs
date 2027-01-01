using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Hashing;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Calibration;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// What a bake KNOWS it has done for each session, and on what: the ledger a resume reads instead
/// of asking whether files happen to be there.
/// </summary>
/// <remarks>
/// <para><b>"Are the files there" is the wrong question, and it answered wrong in both directions.</b>
/// A resume used to count a session done when its tiles were still on disk and its PSF record
/// existed. That says nothing about whether the INPUTS still match (a light added to the folder, a
/// dark library refreshed, a frame re-typed by a curation pass) or whether the RECIPE that made the
/// outputs is the one that would make them today (a strategy that now writes a coverage sidecar, a
/// drizzle that now shifts every frame onto one sky). Both happened on the 2026-09-19 store: 37
/// staged masters lack the coverage plane every staged master now carries, and nothing short of
/// deleting their files by hand could make a re-bake touch only them.</para>
/// <para>An entry is appended when a session COMPLETES (tiles written, manifest rows appended, PSF
/// record persisted), keyed on the session id with the last record winning like the other stores.
/// It records the <see cref="SessionLedgerEntry.Fingerprint"/> the session was built from; a resume
/// recomputes it from the archive and the options and re-does the session when it differs. The
/// fingerprint is cheap on purpose (one <c>stat</c> per light, never a read): the archive digest
/// store skips re-hashing a file whose size and mtime are unchanged, and this uses the same rule.</para>
/// <para>What the fingerprint covers, and why each: the RECIPE version (bumped by hand when the bake's
/// outputs change for identical inputs; the <c>SimbadMergeSnapshot.AlgorithmVersion</c> precedent);
/// the options that shape a session's outputs; a digest of the calibration the session CHOSE
/// (<see cref="CalibrationDigest"/>: a set it would now choose changes it, another camera's library
/// does not); and every light's path, size and mtime.
/// What it deliberately does NOT cover is the outputs: <c>RetainedMasterStore</c> answers whether a
/// master's sidecars are complete from the files, so a master baked before a strategy learned to
/// write coverage reads as stale by data, with no version bump.</para>
/// </remarks>
public static class DatasetSessionLedger
{
    /// <summary>The store, under the bake's <c>stats/</c>.</summary>
    public const string FileName = "sessions.jsonl";

    /// <summary>
    /// The version of the bake's recipe. <b>Bump it when a bake's outputs change for identical inputs</b>
    /// (a new sidecar, a different default, a normalisation the strategy did not do before), and only
    /// then. A session older than <see cref="OldestKeptRecipe"/> reads as stale on the next resume and is made again, which is the point, and
    /// the cost; a later one is kept, so a bump alone re-does no session of <see cref="OldestKeptRecipe"/> or later. Started at 1 on 2026-09-20 with the ledger itself. 2 (2026-09-28): every tile carries a noise
    /// plane and its manifest row the frame's own stretch and noise calibration. 3 (2026-09-28): that calibration is
    /// per channel, so a plane is each channel's own noise and the row's background and sigma are arrays. 4 (2026-10-05,
    /// E16c step 2): a master and its halves carry their MEASURED standard error (the <c>.stderr</c> sidecar), and
    /// their tiles' planes are cut from it (the row's <c>PlaneMeasured</c>). 5 (2026-12-16, #2785): VNG's noise floor is on the frame's
    /// own scale, so a colour master built through it is less noisy in red and blue, and every colour light's stars are measured on such a plane.
    /// 6 (2026-12-24, #2815): each frame's sky is levelled place by place before a drizzle's deposit and before a clip, so a colour master has no
    /// stripe from one pixel row to the next; sessions of recipe 5 are kept (<see cref="OldestKeptRecipe"/>). 7 (2026-12-25, #2922): the two greens of
    /// a camera that reads them at two levels are brought to one as a light is calibrated, with or without masters, so such a camera's master
    /// and tiles have no fine rows in green; sessions of recipes 5 and 6 are kept. 8 (2026-12-27, #453): a stack that demosaics repairs the
    /// sensor's known defects in every frame first, and a warm dark masks its hottest photosites instead of none, so such a master has no
    /// coloured dots; sessions of recipes 5 to 7 are kept, save one that has no dark of its own while its camera has another: that dark now says which
    /// photosites are hot, so it is in the session's <see cref="CalibrationDigest"/> and a resume reads its inputs as changed and makes it again, tiles and all.
    /// 9 (2026-12-27, #2980): the tile grid is laid out in the rectangle every sub reaches (<c>ReachedRect</c>); sessions of recipes below 9 were
    /// tiled over the box around it (<c>StatsRect</c>), whose corners not every turned sub reaches and where such a pixel was written as 0; sessions of
    /// recipes 5 to 8 are kept, on the same terms as 8 keeps them. 10 (2026-12-28, #2573): photosites that a droplet of dew lay over have no data in
    /// the lights that show it, and a place without data stays one under the warp; with #3012, whose change of the sky that goes back into a master
    /// came a day before and took no number. Sessions of recipes 5 to 9 are kept: of the 138 photos that one training set was made from one has such
    /// droplets, and four had a sky to be seen jumping. 11 (2026-12-28, #455): a light loses as much of its dark's unevenness as it has (<see cref="Calibration.DarkWarmth"/>),
    /// so a night colder or warmer than its dark has no pits or dots of it and every master less of the dark's own noise; sessions of recipes 5 to 10 are kept.
    /// 12 (2026-12-30): a drizzle's arithmetic is the one a graphics card repeats to the bit (<see cref="Stacking.DrizzleMath"/>), which moves last digits and one contribution in a hundred million over the
    /// line between left out and kept; sessions of recipes 5 to 11 are kept. 13 (2026-12-30): a sub that its brightest stars did not place is tried again with more of them, and taken where it shares a
    /// third of its picture with the reference (<see cref="Stacking.FrameRegistration.MoreQuadStars"/>); sessions of recipes 5 to 12 are kept.
    /// 14 (2026-12-31): a sub's own sky is fitted in two steps a block (<see cref="Stacking.RobustPlane"/>), which moves it by about two thousandths of the sub's noise; sessions of recipes 5 to 13 are kept.
    /// 15 (2026-12-31): the master of a night whose lights do not say where they
    /// point has a plate solution too, by its stars alone (<see cref="Astrometry.PlateSolve.StarPatternFinder"/>); sessions of recipes 5 to 14 are kept.
    /// 16 (2026-12-31): past the place where some subs end the sky of a master goes on as all of them together would have it (<see cref="Stacking.SharedSky"/>); a session's tiles lie where every sub reaches, so sessions of recipes 5 to 15 are kept.
    /// 17 (2026-12-31): a pixel of a sub beside a place without data takes its colour from those of its neighbours that have some (<see cref="AhdTiles"/>), where it could lose it; sessions of recipes 5 to 16 are kept.
    /// 18 (2026-12-31): the mean of a pixel that is not drizzled is summed in double (<see cref="Stacking.MeanCombiner"/>), which moves last digits; sessions of recipes 5 to 17 are kept.
    /// 19 (2026-12-31): every sub of a master that is staged in half precision is rounded to it, where those that the memory took were not (<see cref="Stacking.StagedStrategy"/>), which moves last digits; sessions of recipes 5 to 18 are kept.
    /// 20 (2027-01-01, #2787): a colour session is drizzled from 5 subs on where they were moved enough to feed every cell (<see cref="Stacking.DrizzleCoverage"/>), where it took 60 and at most 0.4 of them in one place, and
    /// of fewer than 30 subs a cell is judged together with its neighbours (<see cref="Stacking.DrizzleClip.WithNeighbours"/>); sessions of recipes 5 to 19 are kept.
    /// 21 (2027-01-01, #2573): one sub that shows the sky a droplet of dew lay over is enough to take it from, where the shadow stayed unless two did (<see cref="Calibration.SensorDroplets"/>); sessions of
    /// recipes 5 to 20 are kept.
    /// 22 (2027-01-02, #2787): a drizzled master's pixel shows how bright it is at its middle, where it was how bright it is where its light came from (<see cref="Stacking.DrizzlePlaces"/>); sessions of recipes
    /// 5 to 21 are kept.
    /// 23 (2027-01-02, #2573): a droplet of dew goes whether another sub shows the sky under it or not, and a hole it leaves is filled smoothly; the smallest are found as they dry
    /// (<see cref="Calibration.SensorDroplets"/>); sessions of recipes 5 to 22 are kept.
    /// 24 (2027-01-02): a sub is not left out for stars that are less than a tenth wider than its session's usual ones, or longer (<see cref="Stacking.FrameQualityFilter.LeastSpread"/>); sessions of
    /// recipes 5 to 23 are kept.
    /// An entry adopted from a PSF record says 5 whatever recipe made its session.
    /// </summary>
    // The issue that took this number stays on the line: two branches that both take the next one then conflict here instead of merging silently.
    public const int RecipeVersion = 24; // the gate keeps a sub that is hardly worse than the others

    /// <summary>
    /// The oldest recipe whose sessions a resume leaves as they are. A later one that betters some sessions and spoils none need not cost
    /// every store a bake: the build says how many are kept, and one is made again by its name (<c>--rebuild-session</c>). One that a
    /// resume would register again anyway (its retained master missing, a PSF record to measure from the lights) is made again whole, never
    /// given a later recipe's stack beside its own tiles. Raise it to <see cref="RecipeVersion"/> with a change that every store has to take.
    /// </summary>
    public const int OldestKeptRecipe = 5;

    /// <summary>The first recipe whose VNG has its noise floor on the frame's own scale (#2785). In a session of an earlier one the sky's
    /// noise picked the demosaic's directions, which is the grain <see cref="Degradation.SensorNoise"/> draws.</summary>
    public const int VngFloorOnFrameScaleRecipe = 5;

    /// <summary>One completed session.</summary>
    /// <param name="Fingerprint">What the session was built from; see the class remarks.</param>
    /// <param name="TileCount">Tiles exported, for the summary a resumed session contributes.</param>
    /// <param name="TileDirRelative">The session's tile directory relative to the output root.</param>
    /// <param name="Program">The version and commit of the program that built it (<see cref="BuildInfo.Program"/>, #3017); null for a session from before it was
    /// written down, and for one that was adopted by its record. It says what made a session and is no part of the fingerprint: whether one is made again is the
    /// recipe's to say.</param>
    public sealed record SessionLedgerEntry(
        string SessionId,
        string Fingerprint,
        int RecipeVersion,
        DateTimeOffset CompletedUtc,
        int TileCount,
        string TileDirRelative,
        string? Program = null);

    public static Task<Dictionary<string, SessionLedgerEntry>> ReadAsync(
        string path, ILogger? logger = null, CancellationToken cancellationToken = default) =>
        JsonLinesFile.ReadLastPerKeyAsync(
            path, DatasetSessionLedgerJsonContext.Default.SessionLedgerEntry, static e => e.SessionId,
            "session ledger", logger, cancellationToken);

    public static Task AppendAsync(string path, SessionLedgerEntry entry, CancellationToken cancellationToken = default) =>
        JsonLinesFile.AppendRecordAsync(path, entry, DatasetSessionLedgerJsonContext.Default.SessionLedgerEntry, cancellationToken);

    /// <summary>Appends an entry and logs rather than throws on failure: a missing entry costs a
    /// future resume its shortcut for that session, never the session itself.</summary>
    public static Task RecordBestEffortAsync(string path, SessionLedgerEntry entry, ILogger? logger = null, CancellationToken cancellationToken = default) =>
        JsonLinesFile.RecordBestEffortAsync(
            path, entry, DatasetSessionLedgerJsonContext.Default.SessionLedgerEntry, "session ledger", logger, cancellationToken);

    /// <summary>
    /// A digest of the calibration a session CHOSE (<see cref="CalibrationResolver.Choose"/>): for each
    /// role (dark, flat, flat pedestal, dark bias, defect dark) the group it resolved to and every frame in it, by
    /// path, size and mtime. So a session is stale when what calibrates it changed, and only then.
    /// </summary>
    /// <remarks>
    /// This used to digest the WHOLE calibration library, which made every session in a store stale
    /// whenever any calibration frame anywhere moved: deleting one camera's damaged 200 s dark on
    /// 2026-09-24 invalidated 58 finished sessions of other cameras for a resume. The resolver's choice
    /// is a pure function of the lights and the library, computed from metadata alone, and it is the
    /// same function <see cref="CalibrationResolver.ResolveAsync"/> builds from, so digesting the choice
    /// is exact where the library digest was only conservative: a new set that would now be CHOSEN for
    /// a session changes its choice and so its fingerprint, and one it would not choose changes nothing.
    /// </remarks>
    public static string CalibrationDigest(CalibrationResolver.CalibrationChoice choice)
    {
        var hash = new XxHash128();
        AppendGroup(hash, "dark", choice.Dark);
        AppendGroup(hash, "flat", choice.Flat);
        AppendGroup(hash, "flat-pedestal", choice.FlatPedestal);
        // A finished pedestal's flat is not the one a session with these files may have been made with.
        if (choice.FlatPedestal is { IsMaster: true })
        {
            Append(hash, "flat-pedestal" + MasterCache.FinishedPedestalRecipe);
        }
        AppendGroup(hash, "dark-bias", choice.DarkBias);
        // Only where there is one, so a session with a dark of its own keeps the digest it had before #453.
        if (choice.DefectDark is { } defects)
        {
            AppendGroup(hash, "defect-dark", defects);
        }
        if (choice.DefectDarkAcross is { } across)
        {
            AppendGroup(hash, "defect-dark-across", across);
        }
        return ContentDigest.Format(hash.GetCurrentHash());

        static void AppendGroup(XxHash128 hash, string role, CalibrationResolver.CalGroup? group)
        {
            if (group is null)
            {
                Append(hash, role + ":none");
                return;
            }

            Append(hash, $"{role}:{group.Key.Slug()}{group.Train.SlugSuffix()}{group.EpochSuffix}|master:{group.IsMaster}");
            var paths = new List<string>(group.Frames.Length);
            foreach (var frame in group.Frames)
            {
                paths.Add(frame.Path);
            }
            paths.Sort(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                AppendFile(hash, path);
            }
        }
    }

    /// <summary>
    /// The fingerprint of one session as it would be built now.
    /// </summary>
    /// <param name="session">The session, whose lights are stat-ed (never read).</param>
    /// <param name="calibrationDigest">From <see cref="CalibrationDigest"/>.</param>
    /// <param name="recipe">The options that shape this session's outputs, already reduced to a
    /// string by the caller (<c>DatasetBuildOptions.RecipeKey()</c>), so this file needs no view of
    /// the options type and a new option that changes outputs has one place to be added.</param>
    /// <param name="recipeVersion">The recipe it is asked for: an entry's own, where that is one a resume keeps.</param>
    public static string FingerprintOf(ImagingSession session, string calibrationDigest, string recipe, int recipeVersion = RecipeVersion)
    {
        var hash = new XxHash128();
        Append(hash, "recipe-version:" + recipeVersion);
        Append(hash, "recipe:" + recipe);
        Append(hash, "calibration:" + calibrationDigest);
        Append(hash, "session:" + session.Id);

        var paths = new List<string>(session.Lights.Length);
        foreach (var light in session.Lights)
        {
            paths.Add(light.Path);
        }
        paths.Sort(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            AppendFile(hash, path);
        }
        return ContentDigest.Format(hash.GetCurrentHash());
    }

    private static void AppendFile(XxHash128 hash, string path)
    {
        // Size and mtime, the archive digest store's own "unchanged" rule; a file that is gone hashes
        // as gone rather than throwing, so a deleted light changes the fingerprint like an added one.
        var info = new FileInfo(path);
        Append(hash, info.Exists
            ? FormattableString.Invariant($"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")
            : path + "|missing");
    }

    private static void Append(XxHash128 hash, string text)
    {
        hash.Append(Encoding.UTF8.GetBytes(text));
        hash.Append("\n"u8);
    }
}

[JsonSerializable(typeof(DatasetSessionLedger.SessionLedgerEntry))]
[JsonSourceGenerationOptions(WriteIndented = false)]
internal partial class DatasetSessionLedgerJsonContext : JsonSerializerContext;
