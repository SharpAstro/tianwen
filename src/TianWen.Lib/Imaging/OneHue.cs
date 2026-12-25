using SharpAstro.Raster;

namespace TianWen.Lib.Imaging;

/// <summary>
/// A colour as its own light in one hue, for a screen that spends no other: the night's. What draws on the CPU asks here; the sky map's shaders do the same on the
/// GPU, by the same Rec. 709 weights.
/// </summary>
public static class OneHue
{
    /// <summary>The light of a colour, drawn in <paramref name="hue"/>; every value goes from 0 to 1.</summary>
    public static (float R, float G, float B) Of(float r, float g, float b, RGBAColor32 hue)
    {
        var light = (0.2126f * r) + (0.7152f * g) + (0.0722f * b);
        return (light * hue.RedF, light * hue.GreenF, light * hue.BlueF);
    }

    extension(RGBAColor32 color)
    {
        /// <summary>The colour as its own light in <paramref name="hue"/>, its alpha as it was.</summary>
        public RGBAColor32 InHue(RGBAColor32 hue)
        {
            var (r, g, b) = Of(color.RedF, color.GreenF, color.BlueF, hue);
            return RGBAColor32.FromFloat(r, g, b, color.AlphaF);
        }
    }
}
