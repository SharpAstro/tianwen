using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// A photo whose red or blue does not lie where its green does, for a step that takes a star out of all colours at one place (#2926). The step is
/// given the photo with those colours laid on its green (<see cref="Laid"/>), and what it took is then taken out of the photo itself, each colour
/// where it lies (<see cref="Back"/>). So nothing but star light is resampled: away from the stars every pixel is the photo's own.
/// </summary>
/// <remarks>
/// A lens draws each colour a little larger or to one side, and a stack made without an alignment keeps that. Six stored photos have red 0.6 to 1.7 px
/// off green towards their corners, and with one place for all three colours the builder of the truth plates left a light and a dark side in red
/// at small stars, filled 64 to 88 in 100 of them over, and left an orange and a green side at the brightest (docs/plans/star-remover-training.md, "Each
/// colour of a star where it lies").
/// </remarks>
internal sealed class ColoursOnGreen
{
    // A colour lies apart where its distance stands so many times over the error it was read with.
    private const double SureFrom = 3;

    // Of a filled place the level is taken, the mean of the filled pixels so near it, weighed by a Gaussian so wide, px. Its grain is the laid photo's,
    // which the resampling smoothed (red had 0.78 of the sky's round it on the 24 mm photo), so it is drawn anew.
    private const int LevelReach = 4;
    private const double LevelSigma = 1.5;

    private readonly Image _photo;
    private readonly BitMatrix? _absent;

    private ColoursOnGreen(Image photo, ChannelShifts shifts, CancellationToken ct)
    {
        (_photo, Shifts, _absent) = (photo, shifts, photo.AbsentPixels());
        var own = photo.ResidentPlanes();
        var planes = new float[own.Length][,];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = Moves(c) ? OntoGreen(c, ct) : own[c];
        }
        Laid = WithPlanes(planes);
    }

    /// <summary>Where red and blue lie from green. None for a colour that lies on it.</summary>
    public ChannelShifts Shifts { get; }

    /// <summary>The photo with its red and blue on its green. A colour that lies there already is the photo's own plane.</summary>
    public Image Laid { get; }

    /// <summary>
    /// Lays the colours of <paramref name="photo"/> on its green, by its stars. Null where neither red nor blue surely lies
    /// <paramref name="fromPx"/> px off or more in the corner where it lies furthest, or the photo is not three colours.
    /// </summary>
    public static async Task<ColoursOnGreen?> LayAsync(Image photo, float fromPx, CancellationToken cancellationToken)
    {
        if (photo.ChannelCount != 3 || !(fromPx > 0f))
        {
            return null;
        }
        var stars = await photo.FindStarsAsync((int)CfaChannel.Green, snrMin: 20f, maxStars: 1000, minStars: 300, cancellationToken: cancellationToken);
        var shifts = Apart(photo.ChannelOffsets(stars), fromPx);
        return shifts.IsZero ? null : await Task.Run(() => Lay(photo, shifts, cancellationToken), cancellationToken);
    }

    /// <summary>Lays the colours of <paramref name="photo"/>, which lie off green by <paramref name="shifts"/>, on its green.</summary>
    internal static ColoursOnGreen Lay(Image photo, ChannelShifts shifts, CancellationToken cancellationToken) => new(photo, shifts, cancellationToken);

    private static ChannelShifts Apart(ChannelOffsetsResult read, float fromPx)
    {
        var all = ChannelShifts.From(read, ColourMagnification.OfRun([read]));
        var (red, blue) = (IsApart(CfaChannel.Red), IsApart(CfaChannel.Blue));
        return new ChannelShifts(red ? all.Red : Vector2.Zero, Vector2.Zero, blue ? all.Blue : Vector2.Zero,
            new Vector3(red ? all.Larger.X : 0f, 0f, blue ? all.Larger.Z : 0f), all.About);

        bool IsApart(CfaChannel channel)
        {
            var (offset, furthest) = (read[channel], Furthest(all, (int)channel));
            return offset.IsMeasured && furthest >= fromPx
                && furthest >= SureFrom * Math.Sqrt((offset.ErrorX * offset.ErrorX) + (offset.ErrorY * offset.ErrorY));
        }
    }

    // In the corner where the shift and what the lens draws larger go the same way.
    private static float Furthest(ChannelShifts shifts, int channel) => shifts[channel].Length() + (MathF.Abs(shifts.Larger[channel]) * shifts.About.Length());

    private bool Moves(int channel) => Shifts[channel] != Vector2.Zero || Shifts.Larger[channel] != 0f;

    /// <summary>How far the colours lie off, in words for a person.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"red up to {Furthest(Shifts, 0):0.00} and blue up to {Furthest(Shifts, 2):0.00} px from green in the corners");

    // Every place of green's grid holds the colour from where that place's light lies on the photo.
    private float[,] OntoGreen(int channel, CancellationToken ct)
    {
        var (_, width, height) = _photo.Shape;
        using var source = ScratchMemory.Rent<float>(width * height);
        _photo.GetChannelSpan(channel).CopyTo(source.AsSpan());
        SetAbsent(source.AsSpan(), float.NaN);
        var from = source.AsMemory();
        var laid = new float[height, width];
        if (!Matrix3x2.Invert(Shifts.Compose(channel, Matrix3x2.Identity), out var toPhoto))
        {
            throw new InvalidOperationException($"The place of colour {channel} has no inverse: {Shifts}.");
        }
        Parallel.For(0, height, new ParallelOptions { CancellationToken = ct }, y =>
        {
            ReadOnlySpan<float> values = from.Span;
            var own = _photo.GetChannelSpan(channel).Slice(y * width, width);
            var row = MemoryMarshal.CreateSpan(ref laid[y, 0], width);
            for (var x = 0; x < width; x++)
            {
                var value = IsAbsent(x, y) ? float.NaN : At(values, width, height, Vector2.Transform(new Vector2(x, y), toPhoto), Image.LanczosClampingThreshold);
                row[x] = float.IsFinite(value) ? value : own[x];
            }
        });
        return laid;
    }

    /// <summary>
    /// What the step made of <see cref="Laid"/>, for the photo itself: the star light it took goes from each colour where that colour lies, and a
    /// place it filled over takes the filling, whose grain is drawn anew as the photo has it there. A pixel is marked where any colour's was.
    /// </summary>
    /// <param name="laid">The plate of <see cref="Laid"/>. Its stars, its profile and what was measured on it stay as they are.</param>
    /// <param name="seed">The grain's.</param>
    /// <param name="ct">Ends the work.</param>
    public StarlessPlate Back(StarlessPlate laid, int seed, CancellationToken ct)
    {
        var (_, width, height) = _photo.Shape;
        var planes = laid.Plate.ResidentPlanes();
        var (subtracted, inpainted, guessed) = (new BitMatrix(height, width), new BitMatrix(height, width), new BitMatrix(height, width));
        for (var c = 0; c < planes.Length; c++)
        {
            ct.ThrowIfCancellationRequested();
            var toLaid = Shifts.Compose(c, Matrix3x2.Identity);
            var holes = new BitMatrix(height, width);
            Parallel.For(0, height, new ParallelOptions { CancellationToken = ct }, y =>
            {
                for (var x = 0; x < width; x++)
                {
                    var (atX, atY) = Nearest(Vector2.Transform(new Vector2(x, y), toLaid), width, height);
                    if (IsAbsent(x, y))
                    {
                        continue;
                    }
                    var (wasTaken, wasFilled) = (laid.Subtracted[atY, atX], laid.Inpainted[atY, atX]);
                    if (wasTaken)
                    {
                        subtracted[y, x] = true;
                    }
                    if (wasFilled)
                    {
                        (inpainted[y, x], holes[y, x]) = (true, true);
                    }
                    if (wasFilled && !wasTaken)
                    {
                        guessed[y, x] = true;
                    }
                }
            });
            if (Moves(c))
            {
                planes[c] = WhereItLies(c, planes[c], laid, holes, toLaid, seed, ct);
            }
        }
        // The filled middle of a giant is a guess, and not marked as subtracted; it is one in every colour.
        for (var y = 0; y < height; y++)
        {
            var taken = subtracted.RowWords(y);
            var guess = guessed.RowWords(y);
            for (var i = 0; i < taken.Length; i++)
            {
                taken[i] &= ~guess[i];
            }
        }
        var present = (width * (long)height) - (_absent?.PopCount() ?? 0);
        return laid with
        {
            Plate = WithPlanes(planes),
            Subtracted = subtracted,
            Inpainted = inpainted,
            Statistics = laid.Statistics with { InpaintFraction = present > 0 ? (float)(inpainted.PopCount() / (double)present) : 0f },
            Colours = Shifts,
        };
    }

    private float[,] WhereItLies(int channel, float[,] left, StarlessPlate laid, BitMatrix holes, Matrix3x2 toLaid, int seed, CancellationToken ct)
    {
        var (_, width, height) = _photo.Shape;
        using var lightOf = ScratchMemory.Rent<float>(width * height);
        using var plateOf = ScratchMemory.Rent<float>(width * height);
        var (light, plate) = (lightOf.AsMemory(), plateOf.AsMemory());
        var rows = new ParallelOptions { CancellationToken = ct };
        Parallel.For(0, height, rows, y =>
        {
            var with = Laid.GetChannelSpan(channel).Slice(y * width, width);
            var without = MemoryMarshal.CreateReadOnlySpan(ref left[y, 0], width);
            var row = light.Span.Slice(y * width, width);
            for (var x = 0; x < width; x++)
            {
                var taken = with[x] - without[x];
                row[x] = float.IsFinite(taken) ? taken : 0f;
            }
        });
        Parallel.For(0, height, rows, y =>
        {
            var filling = MemoryMarshal.CreateReadOnlySpan(ref left[0, 0], left.Length);
            var own = _photo.GetChannelSpan(channel).Slice(y * width, width);
            var row = plate.Span.Slice(y * width, width);
            for (var x = 0; x < width; x++)
            {
                var at = Vector2.Transform(new Vector2(x, y), toLaid);
                // The light under the plain kernel, a sum that is exactly 0 where there is none.
                row[x] = IsAbsent(x, y) ? own[x]
                    : holes[y, x] ? LevelAt(filling, laid.Inpainted, width, height, at)
                    : own[x] - At(light.Span, width, height, at, clampThreshold: 1f);
            }
        });
        HoleFill.AddGrain(plate, width, height, holes, _absent, laid.Statistics.FwhmPx[^1], seed, channel, ct);
        var lies = new float[height, width];
        plate.Span.CopyTo(MemoryMarshal.CreateSpan(ref lies[0, 0], lies.Length));
        return lies;
    }

    // The filling's level about a place whose nearest pixel is filled.
    private static float LevelAt(ReadOnlySpan<float> filling, BitMatrix filled, int width, int height, Vector2 at)
    {
        var (nearX, nearY) = Nearest(at, width, height);
        Span<double> alongX = stackalloc double[(2 * LevelReach) + 1];
        for (var i = 0; i < alongX.Length; i++)
        {
            alongX[i] = Weight(nearX - LevelReach + i - at.X);
        }
        var (sum, weights) = (0.0, 0.0);
        for (var y = Math.Max(0, nearY - LevelReach); y <= Math.Min(height - 1, nearY + LevelReach); y++)
        {
            var alongY = Weight(y - at.Y);
            for (var x = Math.Max(0, nearX - LevelReach); x <= Math.Min(width - 1, nearX + LevelReach); x++)
            {
                if (filled[y, x] && filling[(y * width) + x] is var level && float.IsFinite(level))
                {
                    var weight = alongX[x - nearX + LevelReach] * alongY;
                    sum += weight * level;
                    weights += weight;
                }
            }
        }
        return weights > 0 ? (float)(sum / weights) : filling[(nearY * width) + nearX];

        static double Weight(double off) => Math.Exp(-(off * off) / (2 * LevelSigma * LevelSigma));
    }

    // Past the frame's edge, where a colour has no light of its own, stands what is at the edge.
    private static float At(ReadOnlySpan<float> plane, int width, int height, Vector2 at, float clampThreshold)
        => Image.Lanczos3Value(plane, width, height, Math.Clamp(at.X, 0f, width - 1), Math.Clamp(at.Y, 0f, height - 1), clampThreshold);

    private static (int X, int Y) Nearest(Vector2 at, int width, int height)
        => (Math.Clamp((int)MathF.Round(at.X), 0, width - 1), Math.Clamp((int)MathF.Round(at.Y), 0, height - 1));

    private bool IsAbsent(int x, int y) => _absent is { } absent && absent[y, x];

    private void SetAbsent(Span<float> plane, float value)
    {
        if (_absent is not { } absent)
        {
            return;
        }
        for (var y = 0; y < absent.Rows; y++)
        {
            for (var x = absent.NextSetBit(y, 0); x >= 0; x = absent.NextSetBit(y, x + 1))
            {
                plane[(y * absent.Columns) + x] = value;
            }
        }
    }

    // The photo's units, pedestal and metadata over other planes.
    private Image WithPlanes(float[][,] planes)
    {
        var (min, max) = (float.PositiveInfinity, float.NegativeInfinity);
        foreach (var plane in planes)
        {
            foreach (var value in MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length))
            {
                if (float.IsFinite(value))
                {
                    (min, max) = (Math.Min(min, value), Math.Max(max, value));
                }
            }
        }
        return new Image(planes, BitDepth.Float32, max < min ? 0f : max, max < min ? 0f : min, _photo.Pedestal, _photo.ImageMeta);
    }
}
