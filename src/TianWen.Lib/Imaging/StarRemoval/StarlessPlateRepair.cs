using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>What a training plate's repair did about its cores (<see cref="StarlessPlateRepair"/>).</summary>
public enum PlateCoreDecision
{
    /// <summary>The cores were put back, the catalogued stars inside them left removed.</summary>
    Protected,

    /// <summary>The master carries no plate solution: the plate's cores are left as they were.</summary>
    NoSolution,

    /// <summary>The master is solved but no catalogue answered for it: the plate's cores are left as they were.</summary>
    NoCatalogue,

    /// <summary>The master has no extended source bright enough to protect.</summary>
    NoCore,

    /// <summary>The master has cores but no catalogued galaxy in any of them (a cluster's, a nebula's): the plate's cores are
    /// left as they were.</summary>
    NoGalaxy,

    /// <summary>No zero point could be read off the catalogued stars, so nothing tells a catalogued star inside a core from a
    /// nucleus: the plate's cores are left as they were.</summary>
    NoZeroPoint,
}

/// <summary>
/// A training plate repaired (the owner, 2026-12-10: "why don't we use the core protection to prevent the core from being taken
/// as this large star? That way we might have a better training plate"; "some have small black spots"): the two steps
/// <c>image remove-stars</c> runs after its remover, on a plate a builder wrote or a teacher combined, so a galaxy's core the
/// plate took for a star is the input's again and a pit dug under a removed star is filled.
/// </summary>
/// <remarks>
/// <para><b>Cores, only where the catalogue answers.</b> <see cref="ExtendedCoreMask"/> with the catalogued stars inside a
/// core left removed (<see cref="CoreStars"/>, #2242), the master's own plate solution placing them. A plate is a target the
/// model is taught towards, so a star put back with a core teaches keeping stars: where the master has no solution, no
/// catalogue answers, or no zero point can be read off the catalogued stars to tell one from a nucleus, the plate's cores are
/// left exactly as they were. The teacher's first build learned that on eta Carinae, whose
/// master carries no solution, where protection alone put the stars back inside its core
/// (docs/plans/star-remover-training.md, "The teacher").</para>
/// <para><b>A galaxy's core and no other.</b> Only a core with a catalogued galaxy (<see cref="GalaxyNuclei.InFrame"/>) within
/// <see cref="GalaxyReachPx"/> or the core's own radius of its peak is put back (<see cref="ExtendedCoreMask.Keeping"/>). A
/// globular cluster's core is all stars the catalogue does not hold (omega Centauri's: 71 of 162 compact peaks), and a bright
/// nebula's holds the faint stars on bright ground the training has struggled to remove (R9c); the input there would teach
/// keeping them. The plate's own handling of those stands.</para>
/// <para><b>Then the digs</b> (<see cref="NarrowbandCombination.FillDigsAlone"/>, <see cref="DigFill"/>, #2204): where a star
/// was taken, a hole dug under it is filled to the sky around it and light left standing is lowered a little, each bounded
/// by what was taken there; then the plate is held at or under the input (#2433), or at or under the sky where the master
/// is itself a hole: a clipped core's own hole is not copied into the target (#2701 R1.7).</para>
/// <para>A core comes back round: a galaxy's arms and knots the plate took stay taken, and the training's loss mask and
/// synthetic galaxies are what teach those. <see cref="ExtendedCoreMask.Options.MinPeakSigma"/> (50 sky sigma) refuses a
/// small faint nucleus (task 23, NGC 1365's), which this repair therefore leaves as the plate had it.</para>
/// </remarks>
public static class StarlessPlateRepair
{
    /// <summary>How far from a core's peak a catalogued galaxy may lie, at the least, for the core to be its nucleus: two of the
    /// large-scale map's blocks, about how far that map's peak (a median over 8 px blocks) can stand off the nucleus.</summary>
    public const int GalaxyReachPx = 2 * ExtendedCoreMask.BlockPx;

    /// <summary>What one plate's repair did.</summary>
    /// <param name="Plate">The repaired plate (the caller owns it).</param>
    /// <param name="Cores">What was done about the cores.</param>
    /// <param name="CoreCount">The extended sources found (0 where none was looked for).</param>
    /// <param name="GalaxyCores">Of those, the cores with a catalogued galaxy in them, the ones put back when protected.</param>
    /// <param name="PeaksInCores">The compact peaks inside ALL the cores found (<paramref name="CoreCount"/>), not only the galaxy
    /// cores: the star report is of the whole mask, so a nebula's or a cluster's peaks are in it beside a galaxy's.</param>
    /// <param name="StarsLeftOut">How many of those were catalogued stars and stay removed (over the same cores).</param>
    /// <param name="CorePixels">The pixels the core mask puts the input back in, feather included (0 unless protected).</param>
    /// <param name="DigShare">The share of the frame's pixels the dig fill changed.</param>
    public sealed record Outcome(
        Image Plate, PlateCoreDecision Cores, int CoreCount, int GalaxyCores, int PeaksInCores, int StarsLeftOut, long CorePixels,
        double DigShare);

    /// <summary>Whether a catalogued galaxy lies within <see cref="GalaxyReachPx"/>, or the core's own radius where that is
    /// larger, of <paramref name="core"/>'s peak.</summary>
    public static bool HoldsGalaxy(ExtendedCoreMask.Core core, IReadOnlyList<GalaxyNuclei.Candidate> galaxies)
    {
        var reach = Math.Max(GalaxyReachPx, Math.Sqrt(core.CoreAreaPx / Math.PI));
        foreach (var galaxy in galaxies)
        {
            if (double.Hypot(galaxy.X - core.X, galaxy.Y - core.Y) <= reach)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Repairs <paramref name="plate"/>, the starless plate of <paramref name="master"/>: the catalogued stars of the master's
    /// plate solution (<paramref name="wcs"/>) are read from <paramref name="catalogue"/> (<see cref="CoreCatalogue.ReadAsync"/>)
    /// and its catalogued galaxies from <paramref name="objectDb"/> (<see cref="GalaxyNuclei.InFrame"/>), then
    /// <see cref="Repair"/>.
    /// </summary>
    /// <param name="master">The master the plate was made from, read as a master (its absent ring NaN).</param>
    /// <param name="wcs">The master's plate solution, or null.</param>
    /// <param name="plate">The plate as written.</param>
    /// <param name="catalogue">Which star catalogue to ask.</param>
    /// <param name="objectDb">The object catalogue (the embedded Tycho-2 and the deep sky), or null: without it no galaxy is
    /// known and the cores are left as the plate had them.</param>
    /// <param name="say">Takes a line on what was read and done.</param>
    /// <param name="coreMinPeakSigma">As <see cref="Repair"/>.</param>
    /// <param name="cancellationToken">Ends the catalogue reads.</param>
    public static async Task<Outcome> RepairAsync(Image master, WCS? wcs, Image plate, CoreCatalogueChoice catalogue, ICelestialObjectDB? objectDb,
        Action<string>? say, double? coreMinPeakSigma = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(master);
        IReadOnlyList<FrameStar>? stars = null;
        IReadOnlyList<GalaxyNuclei.Candidate>? galaxies = null;
        if (wcs is { } solution && CatalogFrameStars.IsSolved(solution))
        {
            stars = await CoreCatalogue.ReadAsync(catalogue, solution, master.Width, master.Height, objectDb, say, cancellationToken);
            if (catalogue is CoreCatalogueChoice.None)
            {
                // No star catalogue, so nothing tells a catalogued star in a core from a nucleus: no core is put back, and the
                // galaxy walk would be wasted.
                say?.Invoke("--core-catalogue none: no star catalogue is asked, so the plate's cores are left as they were");
            }
            else if (objectDb is not null)
            {
                await objectDb.InitDBAsync(waitForTycho2BulkLoad: false, cancellationToken);
                galaxies = [.. GalaxyNuclei.InFrame(objectDb, solution, master.Width, master.Height)];
            }
            else
            {
                say?.Invoke("no object catalogue, so no galaxy is known and the plate's cores are left as they were");
            }
            return Repair(master, plate, solved: true, stars, galaxies, coreMinPeakSigma);
        }
        say?.Invoke("the master carries no plate solution, so the plate's cores are left as they were (without the catalogue, "
            + "protection would put the stars inside a bright core back too)");
        return Repair(master, plate, solved: false, stars, galaxies);
    }

    /// <summary>
    /// Repairs <paramref name="plate"/> with the catalogues already read: the galaxies' cores put back where
    /// <paramref name="solved"/>, <paramref name="catalogStars"/> and <paramref name="galaxies"/> allow it
    /// (<see cref="PlateCoreDecision"/>), then the digs filled and the plate held at or under <paramref name="master"/>.
    /// </summary>
    /// <param name="master">The master, read as a master.</param>
    /// <param name="plate">The plate as written.</param>
    /// <param name="solved">Whether the master carries a plate solution the catalogues were placed through.</param>
    /// <param name="catalogStars">The catalogued stars on the frame, or null where no catalogue answered.</param>
    /// <param name="galaxies">The catalogued galaxies on the frame, or null where no object catalogue was read.</param>
    /// <param name="coreMinPeakSigma">The peak a source needs, in per-pixel sky sigmas, to be looked at as a core
    /// (<see cref="ExtendedCoreMask.Options.MinPeakSigma"/>, its default where null). That sigma is read between neighbouring pixels, so
    /// a drizzled master's, whose grain is not smoothed by a demosaic, is about 1.5 times a demosaiced one's and the same galaxy stands
    /// that much lower: M83 at 57 demosaiced and 34 drizzled (#2794). Only a catalogued galaxy's core is put back, whatever the bar.</param>
    public static Outcome Repair(Image master, Image plate, bool solved, IReadOnlyList<FrameStar>? catalogStars,
        IReadOnlyList<GalaxyNuclei.Candidate>? galaxies, double? coreMinPeakSigma = null)
    {
        ArgumentNullException.ThrowIfNull(master);
        ArgumentNullException.ThrowIfNull(plate);
        var protectedPlate = plate;
        var (decision, coreCount, galaxyCores, peaks, starsOut, corePixels) = (PlateCoreDecision.NoSolution, 0, 0, 0, 0, 0L);
        if (!solved)
        {
            decision = PlateCoreDecision.NoSolution;
        }
        else if (catalogStars is null || galaxies is null)
        {
            decision = PlateCoreDecision.NoCatalogue;
        }
        else
        {
            var finder = coreMinPeakSigma is { } bar ? ExtendedCoreMask.Options.Default with { MinPeakSigma = bar } : ExtendedCoreMask.Options.Default;
            var mask = ExtendedCoreMask.Find(master, finder, catalogStars);
            coreCount = mask.Cores.Length;
            peaks = mask.StarsLeftOut?.Peaks ?? 0;
            var kept = mask.Keeping(core => HoldsGalaxy(core, galaxies));
            galaxyCores = kept.Cores.Length;
            if (coreCount == 0)
            {
                decision = PlateCoreDecision.NoCore;
            }
            else if (galaxyCores == 0)
            {
                decision = PlateCoreDecision.NoGalaxy;
            }
            else if (mask.StarsLeftOut is { CalibrationStars: 0 })
            {
                // No zero point: CoreStars could not read one off the catalogued stars, so nothing tells a catalogued star
                // inside a core from a nucleus, and protection would put every star inside a core back.
                decision = PlateCoreDecision.NoZeroPoint;
            }
            else
            {
                decision = PlateCoreDecision.Protected;
                starsOut = mask.StarsLeftOut?.Stars ?? 0;
                foreach (var w in kept.Weight)
                {
                    if (w > 0f)
                    {
                        corePixels++;
                    }
                }
                protectedPlate = kept.Apply(master, plate);
            }
        }
        var (filled, share) = NarrowbandCombination.FillDigsAlone(master, protectedPlate, holdAtOrUnderPlane: true);
        if (!ReferenceEquals(protectedPlate, plate) && !ReferenceEquals(protectedPlate, filled))
        {
            protectedPlate.Release();
        }
        return new Outcome(filled, decision, coreCount, galaxyCores, peaks, starsOut, corePixels, share);
    }
}
