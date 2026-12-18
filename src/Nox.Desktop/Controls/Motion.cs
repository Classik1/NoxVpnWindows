using System.Windows;
using System.Windows.Media.Animation;

namespace Nox.Desktop.Controls;

public static class Motion
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached("Enabled",
        typeof(bool), typeof(Motion), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));
    public static readonly DependencyProperty ActiveProperty = DependencyProperty.RegisterAttached("Active",
        typeof(bool), typeof(Motion), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);
    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);
    public static void SetActive(DependencyObject target, bool value) => target.SetValue(ActiveProperty, value);
    public static bool GetActive(DependencyObject target) => (bool)target.GetValue(ActiveProperty);
    public static bool Allowed(DependencyObject target) =>
        GetEnabled(target) && GetActive(target) && SystemParameters.ClientAreaAnimation;

    public static void To(Animatable target, DependencyProperty property, double value, int milliseconds, bool animate)
    {
        var current = (double)target.GetValue(property);
        target.BeginAnimation(property, null);
        // These are owned presentation transforms, not bound model properties.
        // SetCurrentValue's override is lost when the animation storage is reevaluated.
        target.SetValue(property, value);
        if (animate && Math.Abs(current - value) > .0001)
            target.BeginAnimation(property, new DoubleAnimation(current, value, TimeSpan.FromMilliseconds(milliseconds))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            }, HandoffBehavior.SnapshotAndReplace);
    }
}
