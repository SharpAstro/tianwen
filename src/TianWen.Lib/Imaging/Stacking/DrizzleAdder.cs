using System;
using System.Collections.Generic;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>One frame of a drizzle, as it is added up.</summary>
/// <param name="Raw">Its calibrated photosites.</param>
/// <param name="Level">What puts them on the stack's level, the frame's own sky with it.</param>
/// <param name="Place">Where they lie on the canvas, in one piece or bent.</param>
/// <param name="Pattern">Which colour each place of the 2 by 2 pattern has, <c>[row, column]</c>.</param>
/// <param name="Shifts">Where the lens puts each colour, from where it puts green.</param>
internal readonly record struct DrizzleFrame(Image Raw, OntoTheLevel Level, LightPatches Place, int[,] Pattern, ChannelShifts Shifts)
{
    /// <summary>The photosites that no target takes anything from, in either pass; null for none. A share's own (<see cref="DrizzleShare.LeftOut"/>) hold these too.</summary>
    public BitMatrix? Defects { get; init; }
}

/// <summary>What of a target a frame goes into.</summary>
internal enum DrizzleSums
{
    /// <summary>The picture, all of it: a drizzle that leaves no outliers out.</summary>
    Everything,

    /// <summary>What outliers are judged by (<see cref="DrizzleMoments"/>), in the first of two passes.</summary>
    Moments,

    /// <summary>The picture, less the outliers, in the second.</summary>
    Clipped,
}

/// <summary>That a frame goes into the target of number <paramref name="Target"/>, without the photosites that <paramref name="LeftOut"/> marks (null for none).</summary>
internal readonly record struct DrizzleShare(int Target, DrizzleSums Into, BitMatrix? LeftOut);

/// <summary>
/// Who adds the frames of a drizzle up: the processor (<see cref="ProcessorDrizzle"/>) or a graphics card in its place. <b>Whoever does, the sums are the same to the bit</b>, so it is a matter of
/// time alone, and of no step's key.
/// </summary>
/// <remarks>A frame's planes are the caller's again when <see cref="Add"/> returns. The calls come one after the other, in the stack's order: that is the order in which the sums are formed.</remarks>
internal interface IDrizzleAdder : IDisposable
{
    /// <summary>Adds <paramref name="frame"/> to each of <paramref name="shares"/>, which name different targets.</summary>
    void Add(in DrizzleFrame frame, IReadOnlyList<DrizzleShare> shares);

    /// <summary>Between the passes, after the last frame of the first: works out what the second judges by.</summary>
    void EndMoments();

    /// <summary>The planes of <paramref name="target"/> after its last frame, which are the caller's from here on.</summary>
    DrizzlePlanes End(int target);
}

/// <summary>The planes of one target, <c>[colour][y, x]</c>.</summary>
/// <param name="Flux">Value times area, summed over the contributions that stayed.</param>
/// <param name="Weight">Their area.</param>
/// <param name="Moments">What they were judged by; null where nothing was left out.</param>
/// <param name="Scatter">What the master's standard error is made of; null likewise.</param>
/// <param name="Places">Where each cell's light comes from.</param>
/// <param name="LeftOut">How many contributions were outliers.</param>
/// <param name="Judged">Of how many.</param>
internal sealed record DrizzlePlanes(float[][,] Flux, float[][,] Weight, DrizzleMoments? Moments, DrizzleScatter? Scatter, DrizzlePlaces Places, long LeftOut, long Judged);

/// <summary>The processor, on all its cores (<see cref="DrizzleKernel"/>).</summary>
internal sealed class ProcessorDrizzle : IDrizzleAdder
{
    private const int Colours = 3;

    private readonly int _width;
    private readonly int _height;
    private readonly float _halfDrop;
    private readonly DrizzleClip?[] _clips;
    private readonly DrizzlePlanes[] _planes;
    // Of each target of few frames, room for what the frames but the one that is added gave a cell and its neighbours. Null for any other.
    private readonly DrizzleMoments?[] _others;

    /// <param name="clips">Each target's outlier test; null for one that leaves nothing out.</param>
    public ProcessorDrizzle(int canvasWidth, int canvasHeight, float halfDrop, IReadOnlyList<DrizzleClip?> clips)
    {
        (_width, _height, _halfDrop, _clips) = (canvasWidth, canvasHeight, halfDrop, [.. clips]);
        _planes = Array.ConvertAll(_clips, clip => new DrizzlePlanes(Planes(), Planes(), clip is null ? null : new DrizzleMoments(Colours, canvasHeight, canvasWidth),
            clip is null ? null : new DrizzleScatter(Colours, canvasHeight, canvasWidth), new DrizzlePlaces(Colours, canvasHeight, canvasWidth), 0, 0));
        _others = Array.ConvertAll(_planes, static planes => planes.Moments);
        for (var t = 0; t < _others.Length; t++)
        {
            _others[t] = _clips[t] is { WithNeighbours: true } ? _others[t]?.Others() : null;
        }

        float[][,] Planes() => [new float[canvasHeight, canvasWidth], new float[canvasHeight, canvasWidth], new float[canvasHeight, canvasWidth]];
    }

    /// <inheritdoc/>
    public void Add(in DrizzleFrame frame, IReadOnlyList<DrizzleShare> shares)
    {
        foreach (var (target, into, leftOut) in shares)
        {
            var planes = _planes[target];
            var (bad, hasBad) = (leftOut ?? default, leftOut is not null);
            switch (into)
            {
                case DrizzleSums.Everything:
                    DrizzleKernel.IterateAndDepositParallel(frame.Raw, frame.Level, frame.Place, frame.Pattern, _halfDrop, planes.Flux, planes.Weight, _width, _height, bad, hasBad, frame.Shifts,
                        planes.Places);
                    break;

                case DrizzleSums.Moments when planes.Moments is { } moments:
                    DrizzleKernel.IterateAndAccumulateMomentsParallel(frame.Raw, frame.Level, frame.Place, frame.Pattern, _halfDrop, moments, _width, _height, bad, hasBad, frame.Shifts);
                    break;

                case DrizzleSums.Clipped when planes.Moments is { } moments && _clips[target] is { } clip:
                    var others = _others[target];
                    if (others is not null)
                    {
                        // As the first pass deposited the frame, for that is what has to come off again.
                        others.StartFrame();
                        DrizzleKernel.IterateAndAccumulateMomentsParallel(frame.Raw, frame.Level, frame.Place, frame.Pattern, _halfDrop, others, _width, _height, frame.Defects ?? default, frame.Defects is not null,
                            frame.Shifts);
                        others.TakeFrom(moments);
                    }
                    var (rejected, judged) = DrizzleKernel.IterateAndDepositClippedParallel(frame.Raw, frame.Level, frame.Place, frame.Pattern, _halfDrop, moments, clip, planes.Flux, planes.Weight,
                        _width, _height, bad, hasBad, planes.Scatter, frame.Shifts, others, planes.Places);
                    _planes[target] = planes with { LeftOut = planes.LeftOut + rejected, Judged = planes.Judged + judged };
                    break;

                default:
                    throw new InvalidOperationException($"Drizzle target {target} has no outlier test to go into {into} by.");
            }
        }
    }

    /// <inheritdoc/>
    public void EndMoments()
    {
        for (var t = 0; t < _planes.Length; t++)
        {
            if (_planes[t].Moments is { } moments && _clips[t] is { } clip)
            {
                moments.MakeReady(clip);
            }
        }
    }

    /// <inheritdoc/>
    public DrizzlePlanes End(int target) => _planes[target];

    /// <inheritdoc/>
    public void Dispose()
    {
    }
}
