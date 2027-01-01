using System;

namespace TianWen.Lib.Imaging;

/// <summary>
/// The curve that makes the oxygen of a stretched colour picture as bright as its hydrogen (<see cref="Image.WithLinesEquallyBright"/>), as numbers that a stretch
/// carries to each pixel (<see cref="StretchUniforms.Oxygen"/>): one midtones balance for green and blue, each above its own sky. The <c>default</c> lifts nothing.
/// </summary>
/// <param name="Sky">The stretched sky of green and of blue, which stays where it is.</param>
/// <param name="Gently">How far above its sky each comes in slowly.</param>
/// <param name="Midtones">The midtones balance; 0 for none.</param>
public readonly record struct OxygenCurve((float G, float B) Sky, (float G, float B) Gently, float Midtones)
{
    /// <summary>Whether there is nothing to lift.</summary>
    public bool IsNone => Midtones == 0f;

    /// <summary>What it does to the oxygen, for a log and a person.</summary>
    public string Words => IsNone
        ? "hardly any oxygen beside the hydrogen: left as bright as it is"
        : FormattableString.Invariant($"oxygen made as bright as hydrogen, lifted {(1 - Midtones) / Midtones:0.0} times at its sky");

    /// <summary>Green and blue of one stretched pixel, lifted. The shader's <c>oxygenLifted</c> is the same arithmetic.</summary>
    public (float G, float B) Of(float g, float b)
        => IsNone ? (g, b) : (Image.LineLifted(g, Sky.G, Gently.G, Midtones), Image.LineLifted(b, Sky.B, Gently.B, Midtones));
}
