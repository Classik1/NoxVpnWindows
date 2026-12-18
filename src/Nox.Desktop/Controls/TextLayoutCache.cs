using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Nox.Desktop.Controls;

internal sealed class TextLayoutCache
{
    private readonly Dictionary<Key, FormattedText> cache = [];
    internal int Builds { get; private set; }
    private readonly record struct Key(string Text, double Size, string Family, FontWeight Weight,
        Brush Ink, double Width, int Lines, double Dpi, string Culture);

    public FormattedText Get(string text, double size, FontFamily family, FontWeight weight,
        Brush ink, double dpi, double width = double.PositiveInfinity, int lines = 1)
    {
        var key = new Key(text, size, family.Source, weight, ink, width, lines, dpi, CultureInfo.CurrentUICulture.Name);
        if (cache.TryGetValue(key, out var value)) return value;
        if (cache.Count >= 48) cache.Clear(); // Resize/DPI/theme changes cannot grow the cache indefinitely.
        value = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal), size, ink, dpi)
        { MaxLineCount = lines };
        if (double.IsFinite(width)) value.MaxTextWidth = width;
        cache.Add(key, value);
        Builds++;
        return value;
    }
}
