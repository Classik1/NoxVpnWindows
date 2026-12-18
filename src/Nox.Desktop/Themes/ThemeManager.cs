using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using Nox.Domain;
using ThemeMode = Nox.Domain.ThemeMode;

namespace Nox.Desktop.Themes;

public static class ThemeManager
{
    public static void Apply(ThemeMode mode, bool animate = true)
    {
        animate &= SystemParameters.ClientAreaAnimation;
        if (mode == ThemeMode.System)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                mode = (int?)key?.GetValue("AppsUseLightTheme") == 1 ? ThemeMode.Light : ThemeMode.Dark;
            }
            catch { mode = ThemeMode.Dark; }
        }
        var colors = mode switch
        {
            ThemeMode.Light => new[] { "#EAECE5", "#F8F9F1", "#DDE3D8", "#1B211F", "#626C64", "#C4CDC2", "#FF6544", "#306546", "#291B14", "#FFFFFF" },
            ThemeMode.Midnight => new[] { "#0D1021", "#171D34", "#232B46", "#F0EEFF", "#A3ADC9", "#303951", "#A9BBFF", "#9BE5CE", "#101A3A", "#112B25" },
            _ => new[] { "#101416", "#1B2124", "#252D31", "#F5F2EB", "#ADB4B4", "#343E42", "#FF896C", "#B9E6A7", "#2C1710", "#1B2C15" }
        };
        var keys = new[] { "BackgroundBrush", "SurfaceBrush", "SoftBrush", "TextBrush", "MutedBrush", "LineBrush", "AccentBrush", "PositiveBrush", "OnAccentBrush", "OnPositiveBrush" };
        for (var i = 0; i < keys.Length; i++)
        {
            var color = (Color)ColorConverter.ConvertFromString(colors[i]);
            if (Application.Current.Resources[keys[i]] is SolidColorBrush brush && !brush.IsFrozen)
            {
                var previous = brush.Color;
                brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                brush.Color = color;
                if (animate) brush.BeginAnimation(SolidColorBrush.ColorProperty,
                    new ColorAnimation(previous, color, TimeSpan.FromMilliseconds(280)) { FillBehavior = FillBehavior.Stop });
                else brush.Color = color;
            }
            else Application.Current.Resources[keys[i]] = new SolidColorBrush(color);
        }
    }
}
