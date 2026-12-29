using System;
using DIR.Lib;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.UI.Abstractions.Overlays;

/// <summary>
/// How many objects a sky map names in one view, and how large one has to be before its catalogue number is written: what thins the
/// names out as the map is zoomed out (<see cref="OverlayEngine.PlaceMapLabels"/>).
/// </summary>
/// <remarks>
/// <para>Until 2026-12-29 a map drew up to <see cref="OverlayEngine.MaxOverlayLabels"/> names at every zoom: 80 over a quarter of the sky,
/// most of them numbers ("NGC 7082", "MWSC 3171"), on 1,400 by 900 pixels.</para>
/// <para><b>Both limits follow the zoom without a step</b>, so names go one by one, the least important first, and come back in the same
/// order. What is named outright and what is a number is <see cref="CelestialObject.HasProperName"/>'s to say.</para>
/// </remarks>
/// <param name="MaxLabels">The most names in the view. Pinned objects are named beside them.</param>
/// <param name="MinNumberedArcmin">The size from which an object with a number and no name is labelled, in arcminutes.</param>
/// <param name="Pane">Where the map is drawn. Objects beside it are among the items, for what is drawn of them may reach in, and on a
/// phone they are half of all. Those are not named and take no place, and no name is cut off at the pane's edge.</param>
public readonly record struct MapLabelLimits(int MaxLabels, float MinNumberedArcmin, RectF32 Pane)
{
    /// <summary>The widest field, in degrees, that may have all <see cref="OverlayEngine.MaxOverlayLabels"/> names.</summary>
    private const double AllNamesFieldDeg = 10.0;

    /// <summary>How fast they go beyond it: 80 names at 10 degrees, 37 at 30, 17 at 90 and 11 over the whole sky.</summary>
    private const double Falloff = 0.7;

    /// <summary>The pane those numbers are for, in design units. A smaller one has fewer names at every zoom, by the square root of its area: a
    /// name takes the same room on a phone as on a desk. A larger one has no more: <see cref="OverlayEngine.MaxOverlayLabels"/> is the
    /// most.</summary>
    private const double ReferencePane = 1400.0 * 900.0;

    /// <summary>A number is written from this size on the screen, in design units: under it there is nothing to see that it would name.</summary>
    private const float MinNumberedSize = 6f;

    /// <summary>The limits of a view.</summary>
    /// <param name="fieldOfViewDeg">The field from the top of the pane to its bottom.</param>
    /// <param name="pane">The pane, in pixels.</param>
    /// <param name="dpiScale">Pixels to a design unit.</param>
    public static MapLabelLimits For(double fieldOfViewDeg, RectF32 pane, float dpiScale)
    {
        var zoom = Math.Min(1.0, Math.Pow(AllNamesFieldDeg / Math.Max(fieldOfViewDeg, 1e-3), Falloff));
        var room = Math.Clamp(Math.Sqrt(pane.Width * (double)pane.Height / (dpiScale * dpiScale) / ReferencePane), 0.4, 1.0);
        return new(
            Math.Max(1, (int)Math.Round(OverlayEngine.MaxOverlayLabels * zoom * room)),
            MinNumberedSize * dpiScale / OverlayEngine.GetArcminToPixels(pane.Height, fieldOfViewDeg),
            pane);
    }
}
