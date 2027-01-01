using System.Numerics;
using System.Runtime.CompilerServices;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// What of a photosite's value a drizzle deposits. A struct, so that the JIT builds <see cref="DrizzleKernel"/>'s loop for each of them with no call for every photosite.
/// </summary>
internal interface IDropLevel
{
    /// <summary>
    /// What is deposited of <paramref name="value"/>, which the photosite at <paramref name="place"/> of the 2 by 2 pattern holds (2 times its row's parity and its column's) and which lands at
    /// <paramref name="at"/> on the canvas.
    /// </summary>
    float Of(float value, int place, Vector2 at);

    /// <summary>
    /// The same for as many photosites of one place as there are lanes (<see cref="DrizzleLanes"/>), to the bit. False where it has no quick answer for all of them together, and then they are
    /// asked for one by one.
    /// </summary>
    bool TryOf(Vector<float> values, int place, Vector<float> x, Vector<float> y, out Vector<float> deposited);

    /// <summary>What a drop of the photosite at <paramref name="place"/> counts beside one as large from another frame.</summary>
    float Counts(int place);
}

/// <summary>All of it: the frame was put on its stack's level before, by <paramref name="by"/>, which still says what it counts; null for one that counts like any other.</summary>
internal readonly struct AlreadyLevel(CfaLevel? by) : IDropLevel
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Counts(int place) => by is null ? 1f : by.Counts[place];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Of(float value, int place, Vector2 at) => value;

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryOf(Vector<float> values, int place, Vector<float> x, Vector<float> y, out Vector<float> deposited)
    {
        deposited = values;
        return true;
    }
}

/// <summary>
/// The value on its stack's level (<paramref name="whole"/>), less the frame's own sky where the photosite lands (<paramref name="sky"/>; null takes off none).
/// </summary>
/// <remarks>
/// <b>Worked out as the photosite is deposited</b>, for the deposit has just found where that is, which is most of what taking the sky off costs. To write the levelled frame down first
/// took two more ways through all of its photosites, and a plane. The float operations and their order are those of <see cref="Normalizer.ApplyCfa"/> and
/// <see cref="LocalSky.TakeOffInPlace"/>, so the sums are the same to the bit whichever way a frame was levelled.
/// </remarks>
internal readonly struct OntoTheLevel(CfaLevel whole, LocalSky? sky) : IDropLevel
{
    /// <summary>What puts the whole frame's colours on the stack's level.</summary>
    public CfaLevel Whole => whole;

    /// <summary>The frame's own sky, taken off place by place; null takes off none.</summary>
    public LocalSky? Sky => sky;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Counts(int place) => whole.Counts[place];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Of(float value, int place, Vector2 at) => sky is null ? whole.Of(value, place) : whole.Of(value, place, sky.At(place, at));

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryOf(Vector<float> values, int place, Vector<float> x, Vector<float> y, out Vector<float> deposited)
    {
        deposited = whole.Of(values, place);
        if (sky is null)
        {
            return true;
        }
        var known = sky.TryAt(place, x, y, out var there);
        deposited -= there;
        return known;
    }
}
