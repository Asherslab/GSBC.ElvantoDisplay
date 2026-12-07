using System.Globalization;

namespace GSBC.ElvantoDisplay.Web.Services;

/// <summary>A station's glass colour as CSS: the colour itself, and the text colour that reads on it at full strength.</summary>
public static class Glass
{
    const string Bone = "#ece8df", Lead = "#0a0b0d";

    /// <summary>Custom properties for an element painted in this glass: <c>--glass</c> and <c>--on-glass</c>.</summary>
    public static string Style(string? colour) =>
        colour is null ? "" : $"--glass:{colour};--on-glass:{On(colour)}";

    /// <summary>Bone where it clears 4.5:1 on the glass, else lead: cobalt takes bone, emerald and amethyst take lead.</summary>
    public static string On(string colour) => Contrast(Luminance(colour), Luminance(Bone)) >= 4.5 ? Bone : Lead;

    static double Contrast(double a, double b) => (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);

    static double Luminance(string hex)
    {
        if (hex.Length != 7 || hex[0] != '#') return 0;
        double Channel(int i)
        {
            double c = int.Parse(hex.AsSpan(i, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }
}
