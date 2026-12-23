using System;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// When the telescopes of a rig are dithered. One mount carries them all, so a dither waits for every frame under way, and no exposure starts
/// meanwhile. No device I/O: the imaging loop hands over what it knows of each telescope.
/// </summary>
internal static class DitherDecision
{
    /// <summary>What the decision asks of one telescope.</summary>
    /// <param name="FramesSinceDither">The lights it has landed since the last dither.</param>
    /// <param name="LeftToExpose">What its light under way has left to expose, below zero while that is only being read out; null with none under way.</param>
    /// <param name="NextSub">The sub of the light it would start next, which is the next filter's at a step of its ladder.</param>
    internal readonly record struct Telescope(int FramesSinceDither, TimeSpan? LeftToExpose, TimeSpan NextSub);

    /// <summary>
    /// Whether a dither is due, for which every frame under way is waited for: a telescope has landed <paramref name="everyNthFrame"/> lights, and
    /// none is still on its first since the last dither with a third of the next light or more to go. Beside such a one the others start another.
    /// </summary>
    /// <remarks>
    /// Waiting idles the telescopes that have landed for what that first light has left. Starting another leaves the late one idle, once it has
    /// landed, for the rest of the longest light started. The limit is a third of that light and not the half at which either choice idles a camera
    /// for as long: with another light that time falls into a longer cycle with one dither in it, so less of the night is lost. It decides subs of
    /// 2 to 3 (120 and 180 s), where a little under half is left, as a light is noticed as landed a few seconds after its shutter closed.
    /// </remarks>
    internal static bool IsDue(ReadOnlySpan<Telescope> telescopes, int everyNthFrame)
    {
        var most = 0;
        var longestNext = TimeSpan.Zero;
        foreach (var telescope in telescopes)
        {
            most = Math.Max(most, telescope.FramesSinceDither);
            if (telescope is { FramesSinceDither: > 0, LeftToExpose: null } && telescope.NextSub > longestNext)
            {
                longestNext = telescope.NextSub;
            }
        }
        if (most < everyNthFrame)
        {
            return false;
        }

        foreach (var telescope in telescopes)
        {
            if (telescope is { FramesSinceDither: 0, LeftToExpose: { } left } && left >= longestNext / 3)
            {
                return false;
            }
        }
        return true;
    }
}
