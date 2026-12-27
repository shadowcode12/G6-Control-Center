using System.Windows;
using System.Windows.Media;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public sealed class SparklineSeriesViewModel : ObservableObject
{
    private const double Width = 360;
    private const double Height = 52;
    private readonly RollingHistoryBuffer _history;
    private readonly double? _fixedMin;
    private readonly double? _fixedMax;
    private PointCollection _points = [];
    private string _valueText = "N/A";
    private string _statusText = "Collecting samples...";

    public SparklineSeriesViewModel(int capacity = 60, double? fixedMin = null, double? fixedMax = null)
    {
        _history = new RollingHistoryBuffer(capacity);
        _fixedMin = fixedMin;
        _fixedMax = fixedMax;
    }

    public PointCollection Points
    {
        get => _points;
        private set => SetProperty(ref _points, value);
    }

    public string ValueText
    {
        get => _valueText;
        private set => SetProperty(ref _valueText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public int SampleCount => _history.Count;

    public void Record(double? value, string displayValue, bool rebuildPoints = true)
    {
        var isAvailable = value is double sample && double.IsFinite(sample) && _history.Add(sample);
        if (!isAvailable)
        {
            ValueText = "N/A";
            StatusText = "N/A";
        }
        else
        {
            ValueText = displayValue;
            StatusText = _history.Count < 2 ? "Collecting samples..." : $"{_history.Count} samples";
        }

        if (rebuildPoints)
            FlushPoints();
        OnPropertyChanged(nameof(SampleCount));
    }

    public void FlushPoints()
    {
        var points = new PointCollection(_history.GetNormalizedPoints(Width, Height, _fixedMin, _fixedMax)
            .Select(point => new Point(point.X, point.Y)));
        points.Freeze();
        Points = points;
    }
}
