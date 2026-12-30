using System.Runtime.CompilerServices;

/// <summary>The shader language's names for the functions that DrizzleMath uses, for C#.</summary>
static class Glsl
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float floor(float x) => MathF.Floor(x);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float ceil(float x) => MathF.Ceiling(x);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float min(float a, float b) => b < a ? b : a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float max(float a, float b) => a < b ? b : a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float clamp(float x, float lo, float hi) => min(max(x, lo), hi);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int clamp(int x, int lo, int hi) => Math.Min(Math.Max(x, lo), hi);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float product(float a, float b) => a * b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int toInt(float x) => (int)x;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float toFloat(int x) => x;
}
