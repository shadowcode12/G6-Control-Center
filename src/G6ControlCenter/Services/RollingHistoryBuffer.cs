namespace G6ControlCenter.Services;

public readonly record struct SparklinePoint(double X, double Y);

public sealed class RollingHistoryBuffer
{
    private readonly double[] _values;
    private int _nextIndex;

    public RollingHistoryBuffer(int capacity = 60)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _values = new double[capacity];
    }

    public int Capacity => _values.Length;
    public int Count { get; private set; }

    public bool Add(double? value)
    {
        if (value is not double sample || !double.IsFinite(sample))
            return false;

        _values[_nextIndex] = sample;
        _nextIndex = (_nextIndex + 1) % Capacity;
        Count = Math.Min(Count + 1, Capacity);
        return true;
    }

    public IReadOnlyList<double> GetValues()
    {
        var values = new double[Count];
        var startIndex = (_nextIndex - Count + Capacity) % Capacity;
        for (var index = 0; index < Count; index++)
            values[index] = _values[(startIndex + index) % Capacity];

        return values;
    }

    public IReadOnlyList<SparklinePoint> GetNormalizedPoints(
        double width,
        double height,
        double? fixedMin = null,
        double? fixedMax = null)
    {
        if (Count < 2 ||
            !double.IsFinite(width) ||
            !double.IsFinite(height) ||
            width <= 0 ||
            height <= 0)
        {
            return [];
        }

        var values = GetValues();
        var points = new SparklinePoint[values.Count];

        if (fixedMin is double min && fixedMax is double max && max > min)
        {
            var fixedRange = max - min;
            for (var index = 0; index < values.Count; index++)
            {
                var x = width * ((double)index / (values.Count - 1));
                var clamped = Math.Clamp(values[index], min, max);
                var y = height - ((clamped - min) * height / fixedRange);
                points[index] = new SparklinePoint(x, y);
            }

            return points;
        }

        var minimum = values.Min();
        var maximum = values.Max();
        var scale = Math.Max(Math.Abs(minimum), Math.Abs(maximum));
        var scaledMinimum = scale == 0 ? 0 : minimum / scale;
        var scaledMaximum = scale == 0 ? 0 : maximum / scale;
        var range = scaledMaximum - scaledMinimum;

        for (var index = 0; index < values.Count; index++)
        {
            var x = width * ((double)index / (values.Count - 1));
            var y = range == 0
                ? height / 2
                : height - (values[index] / scale - scaledMinimum) * height / range;
            points[index] = new SparklinePoint(x, y);
        }

        return points;
    }
}
