using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Nox.Desktop.Controls;

public sealed class MotionTextBlock : TextBlock
{
    private readonly TranslateTransform offset = new();
    static MotionTextBlock()
    {
        TextProperty.OverrideMetadata(typeof(MotionTextBlock), new FrameworkPropertyMetadata("", (target, e) =>
        {
            if (!Equals(e.OldValue, e.NewValue)) ((MotionTextBlock)target).AnimateText();
        }));
        static void Availability(DependencyObject target, DependencyPropertyChangedEventArgs e)
        {
            if (!Motion.Allowed(target)) ((MotionTextBlock)target).Reset();
        }
        Motion.EnabledProperty.OverrideMetadata(typeof(MotionTextBlock),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits, Availability));
        Motion.ActiveProperty.OverrideMetadata(typeof(MotionTextBlock),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits, Availability));
    }
    public MotionTextBlock()
    {
        RenderTransform = offset;
        Unloaded += (_, _) => Reset();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Reset(); };
    }
    private void AnimateText()
    {
        if (!IsLoaded || !IsVisible || !Motion.Allowed(this)) return;
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        BeginAnimation(OpacityProperty, new DoubleAnimation(.78, 1, TimeSpan.FromMilliseconds(160))
        { FillBehavior = FillBehavior.Stop });
        offset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(3, 0, TimeSpan.FromMilliseconds(210))
            { FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
    private void Reset()
    {
        // The text always changes immediately; only its presentation is animated.
        BeginAnimation(OpacityProperty, null);
        offset?.BeginAnimation(TranslateTransform.YProperty, null);
        Opacity = 1;
    }
}
