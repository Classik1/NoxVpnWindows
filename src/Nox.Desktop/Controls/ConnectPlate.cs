using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Nox.Domain;

namespace Nox.Desktop.Controls;

/// <summary>Vector control; no timers/rendering loops while idle. Keyboard and UI Automation remain native Button.</summary>
public sealed class ConnectPlate : Button
{
    private readonly TextLayoutCache text = new();
    private readonly SolidColorBrush fill = new(), ink = new(), ink70 = new() { Opacity = .7 },
        ink65 = new() { Opacity = .65 }, ink45 = new() { Opacity = .45 },
        ink30 = new() { Opacity = .3 }, ink07 = new() { Opacity = .07 };
    private readonly Pen hatchPen, ringPen, tickPen, powerPen, routePen;
    private readonly DashStyle routeDash = new([5, 5], 0);
    private static readonly FontFamily MonoFamily = new("Consolas");
    private static readonly Brush Wash = CreateWash();
    private static readonly Geometry Power = CreatePower();
    private readonly LinearGradientBrush sheen = new(new GradientStopCollection {
        new(Colors.Transparent, 0), new(Color.FromArgb(60, 255, 255, 255), .5), new(Colors.Transparent, 1) },
        new Point(-.8, 0), new Point(-.4, 1));
    private readonly RotateTransform rotation = new();
    private readonly TranslateTransform travel = new(), shadow = new(5, 8), powerPosition = new();
    private readonly ScaleTransform scale = new();
    private Geometry? plateShape, hatch, ticks;
    private DrawingGroup? face;
    private (Rect Bounds, double Cut, bool Connected, bool Pending, bool Proxy, string Label, string Font, double Dpi) faceKey;
    private Rect shapeRect;
    private double shapeCut = double.NaN, artworkHeight = double.NaN, artworkWidth = double.NaN;
    internal int TextLayoutBuilds => text.Builds;
    internal int ShapeBuilds { get; private set; }
    internal int ArtworkBuilds { get; private set; }
    public static readonly DependencyProperty ProxyModeProperty = DependencyProperty.Register(nameof(ProxyMode), typeof(bool),
        typeof(ConnectPlate), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public bool ProxyMode { get => (bool)GetValue(ProxyModeProperty); set => SetValue(ProxyModeProperty, value); }
    public static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(nameof(Phase), typeof(TunnelPhase),
        typeof(ConnectPlate), new FrameworkPropertyMetadata(TunnelPhase.Idle, FrameworkPropertyMetadataOptions.AffectsRender, PhaseChanged));
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string),
        typeof(ConnectPlate), new FrameworkPropertyMetadata("Подключить", FrameworkPropertyMetadataOptions.AffectsRender,
            (o, e) => AutomationProperties.SetName(o, (string)e.NewValue)));
    public static readonly DependencyProperty AccentProperty = PaintProperty(nameof(Accent), "#FF896C");
    public static readonly DependencyProperty PositiveProperty = PaintProperty(nameof(Positive), "#B9E6A7");
    public static readonly DependencyProperty InkProperty = PaintProperty(nameof(Ink), "#182019");
    public static readonly DependencyProperty PositiveInkProperty = PaintProperty(nameof(PositiveInk), "#1B2C15");
    public static readonly DependencyProperty BaseInkProperty = PaintProperty(nameof(BaseInk), "#F5F2EB");
    public static readonly DependencyProperty TravelProperty = MotionProperty(nameof(Travel), 0);
    public static readonly DependencyProperty AngleProperty = MotionProperty(nameof(Angle), -1.6);
    public static readonly DependencyProperty PhaseMixProperty = MotionProperty(nameof(PhaseMix), 0);
    public static readonly DependencyProperty SweepProperty = MotionProperty(nameof(Sweep), 0);
    public static readonly DependencyProperty ShineProperty = MotionProperty(nameof(Shine), 1.8);
    public TunnelPhase Phase { get => (TunnelPhase)GetValue(PhaseProperty); set => SetValue(PhaseProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public Brush Positive { get => (Brush)GetValue(PositiveProperty); set => SetValue(PositiveProperty, value); }
    public Brush Ink { get => (Brush)GetValue(InkProperty); set => SetValue(InkProperty, value); }
    public Brush PositiveInk { get => (Brush)GetValue(PositiveInkProperty); set => SetValue(PositiveInkProperty, value); }
    public Brush BaseInk { get => (Brush)GetValue(BaseInkProperty); set => SetValue(BaseInkProperty, value); }
    public double Travel { get => (double)GetValue(TravelProperty); set => SetValue(TravelProperty, value); }
    public double Angle { get => (double)GetValue(AngleProperty); set => SetValue(AngleProperty, value); }
    public double PhaseMix { get => (double)GetValue(PhaseMixProperty); set => SetValue(PhaseMixProperty, value); }
    public double Sweep { get => (double)GetValue(SweepProperty); set => SetValue(SweepProperty, value); }
    public double Shine { get => (double)GetValue(ShineProperty); set => SetValue(ShineProperty, value); }
    private bool Pending => Phase is TunnelPhase.Preparing or TunnelPhase.Connecting or TunnelPhase.Stopping;
    public ConnectPlate()
    {
        MinHeight = 210;
        var hitSurface = new FrameworkElementFactory(typeof(Border));
        hitSurface.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        Template = new ControlTemplate(typeof(Button)) { VisualTree = hitSurface };
        Background = Brushes.Transparent;
        Cursor = System.Windows.Input.Cursors.Hand;
        hatchPen = new Pen(ink07, .8);
        ringPen = new Pen(ink30, 1);
        tickPen = new Pen(ink65, 1);
        powerPen = new Pen(fill, 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        routePen = new Pen(ink45, 1) { DashStyle = routeDash };
        IsVisibleChanged += (_, _) => RefreshMotion();
        Loaded += (_, _) => RefreshMotion();
        Unloaded += (_, _) => StopMotion();
    }
    private static DependencyProperty PaintProperty(string name, string color) => DependencyProperty.Register(name, typeof(Brush),
        typeof(ConnectPlate), new FrameworkPropertyMetadata(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)),
            FrameworkPropertyMetadataOptions.AffectsRender));
    private static DependencyProperty MotionProperty(string name, double value) => DependencyProperty.Register(name, typeof(double),
        typeof(ConnectPlate), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));
    private static void PhaseChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var plate = (ConnectPlate)target;
        plate.AnimateTo(PhaseMixProperty, plate.Phase == TunnelPhase.Connected ? 1 : 0, 360);
        plate.AnimateTo(AngleProperty, plate.Phase == TunnelPhase.Connected ? .8 : -1.6, 420);
        plate.AnimatePending();
    }
    private void AnimatePending()
    {
        if (IsLoaded && IsVisible && Motion.Allowed(this) && Pending)
        {
            var sweep = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.9)) { RepeatBehavior = RepeatBehavior.Forever };
            if (!HasPendingAnimation) BeginAnimation(SweepProperty, sweep);
            HasPendingAnimation = true;
        }
        else
        {
            BeginAnimation(SweepProperty, null);
            HasPendingAnimation = false;
        }
    }
    internal bool HasPendingAnimation { get; private set; }
    private void AnimateTo(DependencyProperty property, double value, int milliseconds)
    {
        var previous = (double)GetValue(property);
        BeginAnimation(property, null);
        SetValue(property, value);
        if (IsLoaded && IsVisible && Motion.Allowed(this) && Math.Abs(previous - value) > .0001)
            BeginAnimation(property, new DoubleAnimation(previous, value, TimeSpan.FromMilliseconds(milliseconds))
            { FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
    private void RefreshMotion()
    {
        if (!IsVisible || !Motion.Allowed(this)) StopMotion();
        else AnimatePending();
    }
    private void StopMotion()
    {
        BeginAnimation(SweepProperty, null); HasPendingAnimation = false;
        BeginAnimation(TravelProperty, null); SetValue(TravelProperty, 0d);
        BeginAnimation(ShineProperty, null); SetValue(ShineProperty, 1.8d);
        BeginAnimation(PhaseMixProperty, null); SetValue(PhaseMixProperty, Phase == TunnelPhase.Connected ? 1d : 0d);
        BeginAnimation(AngleProperty, null); SetValue(AngleProperty, Phase == TunnelPhase.Connected ? .8 : -1.6);
    }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == Motion.EnabledProperty || e.Property == Motion.ActiveProperty) RefreshMotion();
        if (e.Property == IsPressedProperty)
        {
            AnimateTo(TravelProperty, IsPressed ? 1 : 0, IsPressed ? 85 : 260);
            if (!IsPressed) ShineOnce();
        }
        if (e.Property == IsMouseOverProperty && IsMouseOver) ShineOnce();
    }
    private void ShineOnce()
    {
        if (IsLoaded && IsVisible && Motion.Allowed(this))
            BeginAnimation(ShineProperty, new DoubleAnimation(-.6, 1.8, TimeSpan.FromMilliseconds(650))
            { FillBehavior = FillBehavior.Stop, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 100 || ActualHeight < 100) return;
        var rect = new Rect(8, 15, ActualWidth - 24, ActualHeight - 33);
        var cut = 36 - PhaseMix * 10;
        fill.Color = Mix(Accent, Positive, PhaseMix);
        var color = Mix(Ink, PositiveInk, PhaseMix);
        ink.Color = ink70.Color = ink65.Color = ink45.Color = ink30.Color = ink07.Color = color;
        rotation.Angle = Angle; rotation.CenterX = ActualWidth / 2; rotation.CenterY = ActualHeight / 2;
        travel.X = 4 * Travel; travel.Y = 7 * Travel;
        scale.ScaleX = scale.ScaleY = 1 - .018 * Travel;
        scale.CenterX = rect.Width / 2; scale.CenterY = rect.Height / 2;
        if (plateShape is null || shapeRect != rect || shapeCut != cut)
        {
            plateShape = Plate(rect, cut); shapeRect = rect; shapeCut = cut; ShapeBuilds++;
        }
        var center = new Point(84, rect.Top + rect.Height * .49);
        if (hatch is null || artworkHeight != rect.Height || artworkWidth != rect.Width)
        {
            artworkHeight = rect.Height; artworkWidth = rect.Width;
            hatch = Lines(ctx => {
                for (var i = 0; i < 24; i++) {
                    var x = rect.Width * .66 + i * 10;
                    ctx.BeginFigure(new(x, rect.Top), false, false);
                    ctx.LineTo(new(x - rect.Height * .5, rect.Bottom), true, false);
                }
            });
            ticks = Lines(ctx => {
                for (var i = 0; i < 32; i++) {
                    var a = i * Math.PI / 16;
                    ctx.BeginFigure(Polar(center, 43, a), false, false);
                    ctx.LineTo(Polar(center, i % 4 == 0 ? 39 : 41, a), true, false);
                }
            });
        }
        dc.PushTransform(rotation);
        dc.PushTransform(shadow);
        dc.DrawGeometry(BaseInk, null, plateShape);
        dc.Pop();
        dc.PushTransform(travel);
        dc.PushTransform(scale);
        var shape = plateShape;
        dc.PushClip(shape);
        sheen.StartPoint = new Point(Shine - .2, 0); sheen.EndPoint = new Point(Shine + .2, 1);
        routeDash.Offset = Pending ? Sweep / 20 : 0;
        var key = (rect, cut, Phase == TunnelPhase.Connected, Pending, ProxyMode, Label, FontFamily.Source,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (face is null || faceKey != key)
        {
            faceKey = key;
            ArtworkBuilds++;
            face = BuildFace(rect, center, shape);
        }
        dc.DrawDrawing(face);
        if (Pending)
        {
            for (var i = 0; i < 4; i++)
            {
                var height = 8 + (Math.Sin(Sweep * Math.PI / 180 + i * .8) + 1) * 9;
                dc.DrawRoundedRectangle(fill, null, new Rect(center.X - 17 + i * 10, center.Y - height / 2, 5, height), 2, 2);
            }
        }
        dc.Pop(); dc.Pop(); dc.Pop(); dc.Pop();
    }
    private DrawingGroup BuildFace(Rect rect, Point center, Geometry shape)
    {
        var drawing = new DrawingGroup();
        using var dc = drawing.Open();
        dc.DrawGeometry(fill, null, shape);
        dc.DrawRectangle(Wash, null, rect);
        dc.DrawGeometry(null, hatchPen, hatch);
        dc.DrawRectangle(sheen, null, rect);
        Text(dc, ProxyMode ? "NOX / PROXY" : "NOX / TUNNEL", 10, ink70, new(32, 34), true);
        Text(dc, Phase == TunnelPhase.Connected ? "✓" : "↗", 22, ink, new(rect.Right - 54, 29));
        dc.DrawEllipse(null, ringPen, center, 48, 48);
        dc.DrawGeometry(null, tickPen, ticks);
        dc.DrawEllipse(ink, null, center, 34, 34);
        if (!Pending)
        {
            powerPosition.X = center.X; powerPosition.Y = center.Y;
            dc.PushTransform(powerPosition);
            dc.DrawGeometry(null, powerPen, Power);
            dc.DrawLine(powerPen, new(0, -17), new(0, -2));
            dc.Pop();
        }
        var label = text.Get(Label, 25, FontFamily, FontWeights.ExtraBold, ink, VisualTreeHelper.GetDpi(this).PixelsPerDip,
            Math.Max(60, rect.Width - 175), 2);
        dc.DrawText(label, new(153, center.Y - label.Height / 2));
        dc.DrawLine(routePen,
            new(34, rect.Bottom - 37), new(rect.Right - 28, rect.Bottom - 37));
        var prefix = ProxyMode ? "PROXY" : "TUN";
        Text(dc, prefix + (Phase == TunnelPhase.Connected ? " / ACTIVE" : Pending ? " / WAIT" : " / STANDBY"),
             9, ink65, new(38, rect.Bottom - 25), true);
        return drawing;
    }
    private void Text(DrawingContext dc, string value, double size, Brush brush, Point point, bool mono = false) =>
        dc.DrawText(text.Get(value, size, mono ? MonoFamily : FontFamily, FontWeights.Medium, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip), point);
    private static Point Polar(Point center, double radius, double angle) => new(center.X + Math.Cos(angle) * radius, center.Y + Math.Sin(angle) * radius);
    private static Color Mix(Brush a, Brush b, double fraction)
    {
        var x = (a as SolidColorBrush)?.Color ?? Colors.Coral;
        var y = (b as SolidColorBrush)?.Color ?? Colors.LightGreen;
        byte Blend(byte first, byte second) => (byte)Math.Clamp(first + (second - first) * fraction, 0, 255);
        return Color.FromRgb(Blend(x.R, y.R), Blend(x.G, y.G), Blend(x.B, y.B));
    }
    private static Geometry Lines(Action<StreamGeometryContext> draw)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open()) draw(context);
        geometry.Freeze();
        return geometry;
    }
    private static Geometry CreatePower() => Lines(ctx =>
    {
        ctx.BeginFigure(Polar(new(), 14, -.95), false, false);
        ctx.ArcTo(Polar(new(), 14, -2.19), new Size(14, 14), 0, true, SweepDirection.Clockwise, true, false);
    });
    private static Brush CreateWash()
    {
        var brush = new LinearGradientBrush(new GradientStopCollection {
            new(Color.FromArgb(30,255,255,255), 0), new(Colors.Transparent,.5), new(Color.FromArgb(18,0,0,0),1) }, 45);
        brush.Freeze();
        return brush;
    }
    private static Geometry Plate(Rect r, double cut)
    {
        var shape = new StreamGeometry();
        using (var ctx = shape.Open())
        {
            ctx.BeginFigure(new(r.Left + 8, r.Top), true, true);
            ctx.PolyLineTo([new(r.Right - cut, r.Top), new(r.Right, r.Top + cut), new(r.Right, r.Bottom - 8),
                new(r.Right - 8, r.Bottom), new(r.Left + cut, r.Bottom), new(r.Left, r.Bottom - cut), new(r.Left, r.Top + 8)], true, false);
        }
        shape.Freeze();
        return shape;
    }
}
