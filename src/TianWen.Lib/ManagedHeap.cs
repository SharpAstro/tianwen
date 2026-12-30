using System;
using System.Threading;

namespace TianWen.Lib;

/// <summary>
/// Gives memory that the program no longer uses back to the system, for another program that needs it.
/// </summary>
/// <remarks>
/// <para>.NET collects old pictures only where the computer is short of memory, and keeps the room of those that it did collect for the next ones. That serves this program and not one that it starts: while a mosaic
/// of 0.93 GB was enhanced, the program held up to 33 pictures of that size, 31 GB, of which 9 were in use, and in two other runs RC-Astro was refused the memory that it asked for (2026-12-31).</para>
/// <para>Only <see cref="GCCollectionMode.Aggressive"/> gives memory back. A program that held 579 MB for 160 MB of pictures held 578 after a forced collection, compacting or not, and 172 after this one, for which it
/// stood still 31 ms.</para>
/// </remarks>
internal static class ManagedHeap
{
    /// <summary>So much has to have been made since the last time that it is worth standing still for.</summary>
    internal const long Worthwhile = 2L << 30;

    private static long _madeUntilLast;

    /// <summary>Collects all that is no longer used, with the pictures that are kept for the next ones, and gives its memory back. The program stands still meanwhile.</summary>
    public static void GiveBack()
    {
        Interlocked.Exchange(ref _madeUntilLast, GC.GetTotalAllocatedBytes());
        Array2DPool<float>.Clear();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        // How much is free is read when a collection begins (GCMemoryInfo.MemoryLoadBytes, by which MemoryBudget plans), so what this one gave back would show at the next one only: a small one, at once.
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
    }

    /// <summary>
    /// <see cref="GiveBack"/> before another program starts that wants much memory for itself. Nothing where this one has made less than <see cref="Worthwhile"/> since the last time: there is little to give then, and
    /// a program that is started for each small picture does not stand still for each.
    /// </summary>
    /// <returns>Whether anything was given back.</returns>
    public static bool GiveBackForAnother()
    {
        if (GC.GetTotalAllocatedBytes() - Interlocked.Read(ref _madeUntilLast) < Worthwhile)
        {
            return false;
        }
        GiveBack();
        return true;
    }
}
