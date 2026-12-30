using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The shader language's names for what <see cref="DrizzleMath"/> uses, for C#. The shaders have the same few that GLSL has no word for (<c>product</c>, <c>both</c>, <c>toInt</c>,
/// <c>toFloat</c>) from tools/BakeShaders.
/// </summary>
/// <remarks>None of them is asked about a NaN: a photosite without a value is passed over before.</remarks>
internal static class ShaderWords
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float product(float a, float b) => a * b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 product(Vector2 a, float b) => a * b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 product(Vector2 a, Vector2 b) => a * b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 both(float value) => new(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float min(float a, float b) => float.MinNative(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float max(float a, float b) => float.MaxNative(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 max(Vector2 a, Vector2 b) => Vector2.MaxNative(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 clamp(Vector2 value, Vector2 from, Vector2 to) => Vector2.ClampNative(value, from, to);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float floor(float value) => MathF.Floor(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 floor(Vector2 value) => Vector128.Floor(value.AsVector128()).AsVector2();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ceil(float value) => MathF.Ceiling(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int toInt(float value) => (int)value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float toFloat(int value) => value;
}
