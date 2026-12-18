using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Nox.Domain;

namespace Nox.Desktop.Controls;

public sealed class RouteTrace : FrameworkElement
{
    private DrawingGroup? artwork;
    private (double Width, double Height, Color Accent, Color Muted, double A, double M,
        TunnelPhase Phase, string Core, string Endpoint, double Dpi) artworkKey;
    private Point[] points = [];
    private double[] lengths = [];
    private double distance;
    private readonly TextLayoutCache text = new();
    private readonly SolidColorBrush labelInk = new();
    private static readonly FontFamily Mono = new("Consolas");
    internal int TextLayoutBuilds => text.Builds;
    internal int ArtworkBuilds { get; private set; }
    internal bool HasPendingAnimation { get; private set; }

    public RouteTrace()
    {
        IsVisibleChanged += (_, _) => Animate();
        Loaded += (_, _) => Animate();
        Unloaded += (_, _) => Stop();
    }
    public static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(nameof(Phase), typeof(TunnelPhase),
        typeof(RouteTrace), new FrameworkPropertyMetadata(TunnelPhase.Idle, FrameworkPropertyMetadataOptions.AffectsRender,
            (o, _) => ((RouteTrace)o).Animate()));
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(nameof(Progress), typeof(double),
        typeof(RouteTrace), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(nameof(Accent), typeof(Brush),
        typeof(RouteTrace), new FrameworkPropertyMetadata(Brushes.Coral, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MutedProperty = DependencyProperty.Register(nameof(Muted), typeof(Brush),
        typeof(RouteTrace), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CoreProperty = DependencyProperty.Register(nameof(Core), typeof(string),
        typeof(RouteTrace), new FrameworkPropertyMetadata("Xray", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty EndpointProperty = DependencyProperty.Register(nameof(Endpoint), typeof(string),
        typeof(RouteTrace), new FrameworkPropertyMetadata("—", FrameworkPropertyMetadataOptions.AffectsRender));
    public TunnelPhase Phase { get => (TunnelPhase)GetValue(PhaseProperty); set => SetValue(PhaseProperty, value); }
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public Brush Muted { get => (Brush)GetValue(MutedProperty); set => SetValue(MutedProperty, value); }
    public string Core { get => (string)GetValue(CoreProperty); set => SetValue(CoreProperty, value); }
    public string Endpoint { get => (string)GetValue(EndpointProperty); set => SetValue(EndpointProperty, value); }
    private bool Pending => Phase is TunnelPhase.Preparing or TunnelPhase.Connecting or TunnelPhase.Stopping;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == Motion.EnabledProperty || e.Property == Motion.ActiveProperty) Animate();
    }
    private void Animate()
    {
        if (IsLoaded && IsVisible && Motion.Allowed(this) && Pending)
        {
            if (HasPendingAnimation) return;
            BeginAnimation(ProgressProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(1.8))
            { RepeatBehavior = RepeatBehavior.Forever });
            HasPendingAnimation = true;
        }
        else Stop();
    }
    private void Stop() { BeginAnimation(ProgressProperty, null); HasPendingAnimation = false; }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        if (w < 10 || h < 10) return;
        var key = (w, h, (Accent as SolidColorBrush)?.Color ?? Colors.Coral,
            (Muted as SolidColorBrush)?.Color ?? Colors.Gray, Accent.Opacity, Muted.Opacity,
            Phase, Core, Endpoint, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (artwork is null || artworkKey != key)
        {
            artworkKey = key;
            ArtworkBuilds++;
            points = [new(w * .08, h * .49), new(w * .28, h * .49),
                new(w * .39, h * .23), new(w * .61, h * .23),
                new(w * .72, h * .49), new(w * .92, h * .49)];
            lengths = new double[points.Length - 1];
            distance = 0;
            for (var i = 0; i < lengths.Length; i++) distance += lengths[i] = (points[i + 1] - points[i]).Length;
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open()) { ctx.BeginFigure(points[0], false, false); ctx.PolyLineTo(points[1..], true, false); }
            geometry.Freeze();
            labelInk.Color = (Muted as SolidColorBrush)?.Color ?? Colors.Gray;
            labelInk.Opacity = Muted.Opacity;
            artwork = new DrawingGroup();
            using var background = artwork.Open();
            var grid = Muted.CloneCurrentValue(); grid.Opacity *= .18; grid.Freeze();
            for (var x = 0; x <= 30; x++) for (var y = 0; y <= 5; y++)
                background.DrawEllipse(grid, null, new(w * x / 30, (h - 25) * y / 5), .7, .7);
            var dim = Muted.CloneCurrentValue(); dim.Opacity *= .45; dim.Freeze();
            background.DrawGeometry(null, new Pen(Phase == TunnelPhase.Connected ? Accent : dim, 1.5), geometry);
            var nodePen = new Pen(Phase == TunnelPhase.Connected ? Accent : Muted, 1.5);
            foreach (var point in new[] { points[0], new Point(w * .5, h * .23), points[^1] })
            {
                background.DrawEllipse(null, nodePen, point, 6, 6);
                if (Phase == TunnelPhase.Connected) background.DrawEllipse(Accent, null, point, 2.5, 2.5);
            }
            Label(background, "Устройство", 12, h - 24);
            Label(background, Core, w * .46, h - 24);
            Label(background, Endpoint, w - 45, h - 24);
        }
        dc.DrawDrawing(artwork);
        if (Pending) dc.DrawEllipse(Accent, null, PointAt(Progress), 4, 4);
    }
    private Point PointAt(double progress)
    {
        var remaining = Math.Clamp(progress, 0, 1) * distance;
        for (var i = 0; i < lengths.Length; i++)
        {
            if (remaining <= lengths[i] || i == lengths.Length - 1)
            {
                var fraction = lengths[i] > 0 ? remaining / lengths[i] : 0;
                return points[i] + (points[i + 1] - points[i]) * fraction;
            }
            remaining -= lengths[i];
        }
        return points.Length > 0 ? points[0] : new();
    }
    private void Label(DrawingContext dc, string value, double x, double y) => dc.DrawText(
        text.Get(value, 10, Mono, FontWeights.Normal, labelInk, VisualTreeHelper.GetDpi(this).PixelsPerDip), new(x, y));
}
