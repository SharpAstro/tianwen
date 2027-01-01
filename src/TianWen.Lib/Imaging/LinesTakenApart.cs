namespace TianWen.Lib.Imaging;

/// <summary>
/// What takes the two lines of a linear colour picture apart (<see cref="LineLeak"/>), as numbers that a stretch carries to each pixel
/// (<see cref="StretchUniforms.Lines"/>): each colour times a factor, less a share of the colour that holds the other line, and a constant that leaves its sky
/// where it is. The <c>default</c> takes nothing apart.
/// </summary>
/// <param name="Own">What each colour is multiplied by.</param>
/// <param name="Other">What is added of the colour that holds the other line, a negative number: of green to red, of red to green and to blue.</param>
/// <param name="Rest">What is added to each colour, whatever it holds.</param>
public readonly record struct LinesTakenApart((float R, float G, float B) Own, (float R, float G, float B) Other, (float R, float G, float B) Rest)
{
    /// <summary>Whether there is nothing to take apart.</summary>
    public bool IsNone => Own.R == 0f;

    /// <summary>One pixel with its lines apart. The shader's <c>linesApart</c> is the same arithmetic.</summary>
    /// <remarks>Three exact zeros are a place no frame reached, and stay that.</remarks>
    public (float R, float G, float B) Of(float r, float g, float b)
        => IsNone || (r == 0f && g == 0f && b == 0f)
            ? (r, g, b)
            : ((Own.R * r) + (Other.R * g) + Rest.R, (Own.G * g) + (Other.G * r) + Rest.G, (Own.B * b) + (Other.B * r) + Rest.B);
}
