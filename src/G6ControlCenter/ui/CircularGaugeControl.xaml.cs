using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace G6ControlCenter.UI;

/// <summary>
/// Lightweight pure-WPF 240-degree circular arc gauge for live dashboard telemetry.
/// </summary>
public partial class CircularGaugeControl : UserControl
{
    private const double StartAngleDeg = -210.0;
    private const double SweepAngleDeg = 240.0;

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(CircularGaugeControl),
        new PropertyMetadata(0.0, OnGeometryChanged));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(CircularGaugeControl),
        new PropertyMetadata(0.0, OnGeometryChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(CircularGaugeControl),
        new PropertyMetadata(100.0, OnGeometryChanged));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(CircularGaugeControl),
        new PropertyMetadata(7.5, OnGeometryChanged));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(CircularGaugeControl),
        new PropertyMetadata(96.0, OnGeometryChanged));

    private static readonly SolidColorBrush DefaultTrackBrush = CreateFrozenBrush(0x1E, 0x29, 0x3B);
    private static readonly SolidColorBrush DefaultArcBrush = CreateFrozenBrush(0x10, 0xB9, 0x81);
    private double _lastTrackSize = double.NaN;
    private double _lastTrackThickness = double.NaN;
    private double _lastArcRatio = double.NaN;

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(CircularGaugeControl),
        new PropertyMetadata(DefaultTrackBrush));

    public static readonly DependencyProperty ArcBrushProperty = DependencyProperty.Register(
        nameof(ArcBrush), typeof(Brush), typeof(CircularGaugeControl),
        new PropertyMetadata(DefaultArcBrush));

    public static readonly DependencyProperty PrimaryTextProperty = DependencyProperty.Register(
        nameof(PrimaryText), typeof(string), typeof(CircularGaugeControl),
        new PropertyMetadata("—"));

    public static readonly DependencyProperty SecondaryTextProperty = DependencyProperty.Register(
        nameof(SecondaryText), typeof(string), typeof(CircularGaugeControl),
        new PropertyMetadata(string.Empty));

    public CircularGaugeControl()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateGeometry(force: true);
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) UpdateGeometry(force: true); };
    }

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush ArcBrush { get => (Brush)GetValue(ArcBrushProperty); set => SetValue(ArcBrushProperty, value); }
    public string PrimaryText { get => (string)GetValue(PrimaryTextProperty); set => SetValue(PrimaryTextProperty, value); }
    public string SecondaryText { get => (string)GetValue(SecondaryTextProperty); set => SetValue(SecondaryTextProperty, value); }

    private static void OnGeometryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CircularGaugeControl gauge)
            gauge.UpdateGeometry(force: false);
    }

    private void UpdateGeometry(bool force)
    {
        if (!force && !IsVisible)
            return;

        var size = Math.Max(24.0, Size);
        var radius = Math.Max(8.0, (size - StrokeThickness) / 2.0 - 1.0);
        var center = new Point(size / 2.0, size / 2.0);

        if (force || Math.Abs(_lastTrackSize - size) > 0.01 || Math.Abs(_lastTrackThickness - StrokeThickness) > 0.01)
        {
            TrackPath.Data = BuildArc(center, radius, StartAngleDeg, SweepAngleDeg);
            _lastTrackSize = size;
            _lastTrackThickness = StrokeThickness;
        }

        var range = Maximum - Minimum;
        var ratio = range > 0 ? Math.Clamp((Value - Minimum) / range, 0.0, 1.0) : 0.0;
        if (!force && !double.IsNaN(_lastArcRatio) && Math.Abs(_lastArcRatio - ratio) < 0.0025)
            return;

        _lastArcRatio = ratio;
        var sweep = ratio * SweepAngleDeg;
        ArcPath.Data = sweep > 0.5 ? BuildArc(center, radius, StartAngleDeg, sweep) : Geometry.Empty;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Geometry BuildArc(Point center, double radius, double startAngleDeg, double sweepAngleDeg)
    {
        var startRad = startAngleDeg * Math.PI / 180.0;
        var endRad = (startAngleDeg + sweepAngleDeg) * Math.PI / 180.0;

        var startPt = new Point(center.X + radius * Math.Cos(startRad), center.Y + radius * Math.Sin(startRad));
        var endPt = new Point(center.X + radius * Math.Cos(endRad), center.Y + radius * Math.Sin(endRad));

        var figure = new PathFigure { StartPoint = startPt, IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(radius, radius),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = sweepAngleDeg > 180.0
        });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }
}
