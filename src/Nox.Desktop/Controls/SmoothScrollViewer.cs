using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace Nox.Desktop.Controls;

public sealed class SmoothScrollViewer : ScrollViewer
{
    private static readonly DependencyProperty OffsetProperty = DependencyProperty.Register(nameof(AnimatedOffset),
        typeof(double), typeof(SmoothScrollViewer), new PropertyMetadata(0d, (o, e) =>
        {
            var viewer = (SmoothScrollViewer)o;
            if (!viewer.settingDestination)
                viewer.ScrollToVerticalOffset(Math.Clamp((double)e.NewValue, 0, viewer.ScrollableHeight));
        }));
    private double AnimatedOffset { get => (double)GetValue(OffsetProperty); set => SetValue(OffsetProperty, value); }
    private double destination;
    private bool moving;
    private bool settingDestination;
    private int generation;

    public SmoothScrollViewer()
    {
        Unloaded += (_, _) => Stop();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Stop(); };
    }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!Motion.Allowed(this) || Keyboard.Modifiers != ModifierKeys.None || ScrollableHeight <= 0 ||
            SystemParameters.WheelScrollLines == 0)
        {
            Stop();
            base.OnMouseWheel(e);
            return;
        }
        var step = SystemParameters.WheelScrollLines < 0 ? ViewportHeight : SystemParameters.WheelScrollLines * 18d;
        var target = Math.Clamp((moving ? destination : VerticalOffset) - e.Delta / 120d * step, 0, ScrollableHeight);
        if (Math.Abs(target - VerticalOffset) < .1) { base.OnMouseWheel(e); return; }
        var current = VerticalOffset;
        settingDestination = true;
        try
        {
            BeginAnimation(OffsetProperty, null);
            destination = target;
            AnimatedOffset = target;
        }
        finally { settingDestination = false; }
        var animation = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(165))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        moving = true;
        var revision = ++generation;
        animation.Completed += (_, _) => { if (revision == generation) moving = false; };
        BeginAnimation(OffsetProperty, animation, HandoffBehavior.SnapshotAndReplace);
        e.Handled = true;
    }
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e) { Stop(); base.OnPreviewMouseDown(e); }
    protected override void OnPreviewKeyDown(KeyEventArgs e) { Stop(); base.OnPreviewKeyDown(e); }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if ((e.Property == Motion.EnabledProperty || e.Property == Motion.ActiveProperty) && !Motion.Allowed(this)) Stop();
    }
    private void Stop()
    {
        if (!moving) return;
        var current = VerticalOffset;
        generation++;
        moving = false;
        settingDestination = true;
        try
        {
            BeginAnimation(OffsetProperty, null);
            destination = current;
            AnimatedOffset = current;
        }
        finally { settingDestination = false; }
        ScrollToVerticalOffset(current);
    }
}
