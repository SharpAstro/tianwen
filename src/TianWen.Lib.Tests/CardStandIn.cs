using System;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;

namespace TianWen.Lib.Tests;

/// <summary>A CPU surface that remembers the clip a widget applied, as a graphics card has it for its scissor: already cut by its parents.</summary>
internal sealed class ClipRecordingRenderer(uint width, uint height) : RgbaImageRenderer(width, height)
{
    public RectInt? CurrentClip { get; private set; }

    protected override void ApplyClip(in RectInt rect)
    {
        CurrentClip = rect;
        base.ApplyClip(rect);
    }

    protected override void ClearClip()
    {
        CurrentClip = null;
        base.ClearClip();
    }
}

/// <summary>
/// The graphics card's share of the viewer, in memory: it holds the planes it is given as <c>VkFitsImagePipeline</c> does (the picture's, the
/// split's before set, the stars), moves and frees them by the same calls, and draws them by the shader's twin
/// (<see cref="Image.RenderStretchedRgba"/>).
/// </summary>
/// <remarks>
/// It draws what was uploaded, laid out as the viewer says, and never looks at the source for pixels. The two stand-ins before it drew the source
/// on show for both halves of a split, so no test and no capture could see that the left half showed the wrong picture.
/// </remarks>
internal sealed class CardStandIn
{
    private sealed record Plane(float[] Samples, int Width, int Height);

    private sealed record Drawn(Plane?[] Planes, TextureLayout Layout, DisplayRendition Rendition, byte[] Rgba);

    private readonly Plane?[] _live = new Plane?[3];
    private readonly Plane?[] _before = new Plane?[3];
    private readonly Plane?[] _stars = new Plane?[3];
    private readonly Drawn?[] _drawn = new Drawn?[2];
    private bool _beforeIsUploaded;

    /// <summary>True to play a card with no memory left for a second picture: it neither keeps one nor takes one.</summary>
    internal bool HasNoRoom { get; set; }

    /// <summary>How often the picture's planes were moved aside to be the before set.</summary>
    internal int Retentions { get; private set; }

    /// <summary>How many planes were uploaded into the before set.</summary>
    internal int BeforeUploads { get; private set; }

    internal bool HasBefore => _before.Any(static plane => plane is not null);

    internal (int Width, int Height) BeforeSize => (_before[0]?.Width ?? 0, _before[0]?.Height ?? 0);

    /// <summary>The bytes of every plane held, by what it is for.</summary>
    internal (long Picture, long Before, long Stars) Bytes => (BytesOf(_live), BytesOf(_before), BytesOf(_stars));

    private static long BytesOf(Plane?[] planes) => planes.Sum(static plane => plane is null ? 0L : plane.Samples.Length * (long)sizeof(float));

    internal void Upload(ReadOnlySpan<float> samples, int slot, int width, int height) => _live[slot] = new Plane(samples.ToArray(), width, height);

    internal void UploadStars(ReadOnlySpan<float> samples, int slot, int width, int height) => _stars[slot] = new Plane(samples.ToArray(), width, height);

    /// <summary>Frees the picture's slots from <paramref name="used"/> on.</summary>
    internal void ReleaseUnused(int used) => _live.AsSpan(Math.Min(used, _live.Length)).Clear();

    internal void ReleaseStars() => Array.Clear(_stars);

    /// <summary>Moves the picture's planes into the before set, as the pipeline does: nothing is copied, and the picture has none left.</summary>
    internal bool TryRetainAsBefore()
    {
        if (HasNoRoom || _live[0] is null)
        {
            return false;
        }

        _live.CopyTo(_before, 0);
        Array.Clear(_live);
        _beforeIsUploaded = false;
        Retentions++;
        return true;
    }

    /// <summary>Takes one plane for the before set; the first one of a set takes the place of planes that were moved there.</summary>
    internal bool TryUploadBefore(ReadOnlySpan<float> samples, int slot, int width, int height)
    {
        if (HasNoRoom)
        {
            return false;
        }

        if (!_beforeIsUploaded)
        {
            ReleaseBefore();
        }

        _before[slot] = new Plane(samples.ToArray(), width, height);
        _beforeIsUploaded = true;
        BeforeUploads++;
        return true;
    }

    internal void ReleaseBefore()
    {
        Array.Clear(_before);
        _beforeIsUploaded = false;
    }

    private (DustMap? Shown, DustMap? Compared) _dust;

    /// <summary>Holds the maps that the next frame makes dust lanes darker by, and no others.</summary>
    internal void KeepDust(DustMap? shown, DustMap? compared) => _dust = (shown, compared);

    /// <summary>
    /// Draws one of the two sets over <paramref name="quad"/>, inside <paramref name="clip"/>. Each screen pixel takes the mean of the picture's
    /// pixels under it, so a fitted frame keeps its faint stars. Dust lanes are made darker by a map that is held and by no other, as on a card.
    /// </summary>
    internal void Draw(RgbaImage surface, RectInt clip, IPreviewSource source, in TextureLayout layout, in DisplayRendition rendition, RectF32 quad, bool before, ScreenedStars? stars)
    {
        var planes = before && HasBefore ? _before : _live;
        if (planes[0] is not { } first || quad.Width <= 0f || quad.Height <= 0f)
        {
            return;
        }

        ref var kept = ref _drawn[before ? 1 : 0];
        var stretch = rendition.Stretch.Dust is { } dust && !ReferenceEquals(dust, _dust.Shown) && !ReferenceEquals(dust, _dust.Compared) ? rendition.Stretch with { Dust = null } : rendition.Stretch;
        var drawn = rendition with { Stretch = stretch };
        if (kept is null || !kept.Planes.AsSpan().SequenceEqual(planes) || kept.Layout != layout || !Same(kept.Rendition, drawn))
        {
            var background = stretch.ComputePostStretchBackground(source.PerChannelBackground, source.LumaBackground);
            var rgba = new byte[first.Width * first.Height * 4];
            PictureOf(planes, first, layout).RenderStretchedRgba(stretch, rgba, rendition.CurvesBoost, rendition.CurveSpan.IsEmpty ? 0 : rendition.CurvesMode,
                rendition.CurveSpan, background, rendition.HdrAmount, rendition.HdrKnee, stars);
            kept = new Drawn([.. planes], layout, drawn, rgba);
        }

        var (sx, sy) = (first.Width / quad.Width, first.Height / quad.Height);
        var (x0, x1) = (Math.Max(Math.Max((int)quad.X, clip.UpperLeft.X), 0), MathF.Min(MathF.Min(quad.X + quad.Width, clip.LowerRight.X), surface.Width));
        var (y0, y1) = (Math.Max(Math.Max((int)quad.Y, clip.UpperLeft.Y), 0), MathF.Min(MathF.Min(quad.Y + quad.Height, clip.LowerRight.Y), surface.Height));
        for (var y = y0; y < y1; y++)
        {
            var top = Math.Clamp((int)((y - quad.Y) * sy), 0, first.Height - 1);
            var bottom = Math.Clamp((int)((y + 1 - quad.Y) * sy), top + 1, first.Height);
            for (var x = x0; x < x1; x++)
            {
                var left = Math.Clamp((int)((x - quad.X) * sx), 0, first.Width - 1);
                var right = Math.Clamp((int)((x + 1 - quad.X) * sx), left + 1, first.Width);
                var to = ((y * surface.Width) + x) * 4;
                for (var c = 0; c < 3; c++)
                {
                    var sum = 0;
                    for (var row = top; row < bottom; row++)
                    {
                        for (var column = left; column < right; column++)
                        {
                            sum += kept.Rgba[(((row * first.Width) + column) * 4) + c];
                        }
                    }
                    surface.Pixels[to + c] = (byte)(sum / ((right - left) * (bottom - top)));
                }
                surface.Pixels[to + 3] = byte.MaxValue;
            }
        }
    }

    // The curve is an array, which a record compares by reference.
    private static bool Same(in DisplayRendition a, in DisplayRendition b)
        => a.CurveSpan.SequenceEqual(b.CurveSpan) && a with { CurveData = default } == b with { CurveData = default };

    private static Image PictureOf(Plane?[] planes, Plane first, in TextureLayout layout)
    {
        var channels = Image.CreateChannelData(layout.ChannelCount, first.Height, first.Width);
        for (var c = 0; c < channels.Length; c++)
        {
            if (layout.SourceMode == 2)
            {
                Demosaic(first, layout, c, channels[c]);
            }
            else if (planes[c] is { } plane)
            {
                Buffer.BlockCopy(plane.Samples, 0, channels[c], 0, plane.Samples.Length * sizeof(float));
            }
        }
        return new Image(channels, BitDepth.Float32, 1f, 0f, 0f, default);
    }

    // The mean of a colour's photosites among a pixel and the eight round it: enough to see whether a mosaic is read as one, and where it begins.
    private static void Demosaic(Plane mosaic, in TextureLayout layout, int colour, float[,] to)
    {
        for (var y = 0; y < mosaic.Height; y++)
        {
            for (var x = 0; x < mosaic.Width; x++)
            {
                var (sum, count) = (0f, 0);
                for (var row = Math.Max(0, y - 1); row <= Math.Min(mosaic.Height - 1, y + 1); row++)
                {
                    for (var column = Math.Max(0, x - 1); column <= Math.Min(mosaic.Width - 1, x + 1); column++)
                    {
                        if (((row + layout.BayerOffsetY) & 1) + ((column + layout.BayerOffsetX) & 1) == colour)
                        {
                            sum += mosaic.Samples[(row * mosaic.Width) + column];
                            count++;
                        }
                    }
                }
                to[y, x] = sum / count;
            }
        }
    }
}

/// <summary>Two looks at one window, held against each other pixel by pixel.</summary>
internal static class Looks
{
    /// <summary>
    /// The pane's pixels between two places across it that differ: how many, by how much at most, and out of how many. Left out are the divider's
    /// own width, the strip at the top where the halves' names stand, and one at the foot for what a host writes there.
    /// </summary>
    internal static (int Count, int Most, int Asked) Differing(byte[] a, byte[] b, int width, ViewerE2E.Surface viewer, float from, float to)
    {
        var (pane, dpi) = (viewer.ImageArea, viewer.DpiScale);
        var (left, right) = ((int)MathF.Ceiling(MathF.Max(pane.X, from + (12f * dpi))), (int)MathF.Min(pane.X + pane.Width, to - (12f * dpi)));
        var (count, most, asked) = (0, 0, 0);
        for (var y = (int)MathF.Ceiling(pane.Y + (48f * dpi)); y < (int)(pane.Y + pane.Height - (48f * dpi)); y++)
        {
            for (var x = left; x < right; x++)
            {
                var (at, off) = (((y * width) + x) * 4, 0);
                for (var c = 0; c < 3; c++)
                {
                    off = Math.Max(off, Math.Abs(a[at + c] - b[at + c]));
                }
                asked++;
                count += off > 0 ? 1 : 0;
                most = Math.Max(most, off);
            }
        }
        return (count, most, asked);
    }

    internal static void ShouldBeTheSame(byte[] shown, byte[] expected, int width, ViewerE2E.Surface viewer, float from, float to, string what)
    {
        var (count, most, asked) = Differing(shown, expected, width, viewer, from, to);
        asked.ShouldBeGreaterThan(20_000, what);
        count.ShouldBe(0, $"{what}: {count} of {asked} pixels differ, by up to {most} of 255");
    }

    /// <summary>Where a split's divider stood in the last frame, or null where none was drawn.</summary>
    internal static float? Divider(ViewerE2E.Surface viewer) => viewer.LastComparisonHalfClip is { Width: > 0f } half ? half.X + half.Width : null;

    /// <summary>
    /// Takes hold of the divider and moves it three times. Each step repaints one strip of the picture's pane, where the line and the words beside it were and are, and nothing else of the window
    /// would change if all of it were repainted. A fourth step meets a change of something else, and its frame repaints everything. It needs no await, so every frame and every move is on the one
    /// thread, as in the program.
    /// </summary>
    /// <param name="loop">The window's loop.</param>
    /// <param name="pointer">Hands the window an event of the pointer, as the loop does.</param>
    /// <param name="viewer">The viewer in it.</param>
    /// <param name="change">Raises the window's wish for a frame, as whatever changes on another thread does.</param>
    internal static void EachStepOfTheDividerRepaintsItsStripAlone(LoopStandIn loop, Func<InputEvent, bool> pointer, ViewerE2E.Surface viewer, Action change)
    {
        viewer.PaintsPicture = true;
        var (line, area) = (Divider(viewer).ShouldNotBeNull("the two halves are on show"), viewer.ImageArea);
        var y = area.Y + (area.Height / 2f);
        pointer(new InputEvent.MouseDown(line, y)).ShouldBeTrue();
        loop.Settle();
        for (var step = 1; step <= 3; step++)
        {
            pointer(new InputEvent.MouseMove(line + (step * 15f), y, MouseButton.Left)).ShouldBeTrue();
            loop.Ask().ShouldBeTrue("the line has moved");
            loop.Draw();
            var strip = loop.Repainted.ShouldHaveSingleItem("the strip it crossed");
            (strip.Y, strip.Height).ShouldBe((area.Y, area.Height));
            strip.Width.ShouldBeLessThan(area.Width);
            loop.Ask().ShouldBeFalse("nothing else has changed");
        }

        pointer(new InputEvent.MouseMove(line + 60f, y, MouseButton.Left)).ShouldBeTrue();
        loop.Ask().ShouldBeTrue();
        change();
        loop.Draw();
        loop.Repainted.ShouldBeEmpty("it changed after the loop had decided on the strip, and nobody has said where");
        loop.Ask().ShouldBeFalse("both are on show");

        pointer(new InputEvent.MouseUp(line + 60f, y));
        loop.Settle();
        Divider(viewer).ShouldNotBeNull().ShouldBe(line + 60f, 1f, "it stands where it was let go of");
        viewer.PaintsPicture = false;
    }
}
