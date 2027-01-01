using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.Extensions.Logging;

namespace TianWen.Lib.Imaging.Stacking;

public sealed partial class StackingPipeline
{
    /// <summary>
    /// How much of the light of its stars each of the registered lights shows beside the others (<see cref="SharedContrast.Starlight"/>), by its path. Of all that have a place, before any is
    /// judged, for the manifest records it for a run that takes its lights from there.
    /// </summary>
    private static void CompareStarlight(IReadOnlyList<MatchedLight> matched, IReadOnlyDictionary<string, FrameBrightness> brightness, int width, int height, Dictionary<string, Vector3> starlight)
    {
        // The stars stand still by StarTransform, on a comet's grid they do not.
        var shares = SharedContrast.Starlight([.. matched.Select(light => (
            brightness.TryGetValue(light.Light.Path, out var shown) ? shown.Stars : [],
            light.Place ?? LightPatches.InOnePiece(width, height, light.StarTransform)))]);
        for (var i = 0; i < shares.Length; i++)
        {
            if (shares[i] is { } share)
            {
                starlight[matched[i].Light.Path] = share;
            }
        }
    }

    /// <summary>What brings each of a layer's lights to the contrast of the others in a drizzle, and what it counts there (<see cref="SharedContrast.Of"/>).</summary>
    private static FrameContrast?[] ContrastsOf(IReadOnlyList<MatchedLight> lights, IReadOnlyDictionary<string, FrameBrightness> brightness, IReadOnlyDictionary<string, Vector3> starlight)
        => SharedContrast.Of([.. lights.Select(light => brightness.TryGetValue(light.Light.Path, out var shown)
            ? (shown.Sky, shown.Noise, starlight.TryGetValue(light.Light.Path, out var share) ? share : (Vector3?)null)
            : ((Vector3, Vector3, Vector3?)?)null)]);

    /// <summary>Says how far the lights of a drizzled layer lay apart, in green: what they are brought to one contrast by is in no file but the manifest, and a night whose sky changed looks like any other.</summary>
    private void SayContrasts(IReadOnlyList<MatchedLight> lights, IReadOnlyList<FrameContrast?> contrasts, IReadOnlyDictionary<string, FrameBrightness> brightness, IReadOnlyDictionary<string, Vector3> starlight, bool fromManifest)
    {
        var stars = lights.Where(light => starlight.ContainsKey(light.Light.Path)).Select(light => (double)starlight[light.Light.Path].Y).Order().ToArray();
        if (stars.Length == 0 || !contrasts.Any(static contrast => contrast is not null))
        {
            // A run from a manifest compares nothing: it has what the manifest records, and one written before that was recorded has none.
            logger.LogInformation("  [contrast] {Why}: each one's contrast goes by its sky",
                fromManifest && stars.Length == 0 ? "the manifest records no starlight for these lights" : "the lights have too few stars in common to be compared");
            return;
        }

        var skies = lights.Where(light => brightness.ContainsKey(light.Light.Path)).Select(light => (double)brightness[light.Light.Path].Sky.Y).Order().ToArray();
        var counts = contrasts.OfType<FrameContrast>().Select(static contrast => (double)contrast.Counts.Y).Order().ToArray();
        logger.LogInformation(
            "  [contrast] {Count} lights go by their stars: beside the middle one they show {LeastStars:0.00} to {MostStars:0.00} of the starlight and {LeastSky:0.00} to {MostSky:0.00} of the sky (green), and count {LeastCount:0.00} to {MostCount:0.00}{BySky}",
            stars.Length, stars[0] / Middle(stars), stars[^1] / Middle(stars), skies[0] / Middle(skies), skies[^1] / Middle(skies), counts[0], counts[^1],
            stars.Length < lights.Count ? $"; {lights.Count - stars.Length} go by their sky, for they have too few stars in common with the others" : "");

        static double Middle(double[] sorted) => sorted[sorted.Length / 2];
    }
}
