using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class RollingHistoryBufferTests
{
    [Fact]
    public void Add_KeepsOnlyTheNewestSamplesUpToCapacity()
    {
        var history = new RollingHistoryBuffer(capacity: 3);

        Assert.True(history.Add(10));
        Assert.True(history.Add(20));
        Assert.True(history.Add(30));
        Assert.True(history.Add(40));

        Assert.Equal(3, history.Capacity);
        Assert.Equal(3, history.Count);
        Assert.Equal([20, 30, 40], history.GetValues());
    }

    [Fact]
    public void GetNormalizedPoints_ScalesValuesToCanvasBounds()
    {
        var history = new RollingHistoryBuffer();
        history.Add(0);
        history.Add(50);
        history.Add(100);

        Assert.Equal(
            [new SparklinePoint(0, 20), new SparklinePoint(50, 10), new SparklinePoint(100, 0)],
            history.GetNormalizedPoints(100, 20));
    }

    [Fact]
    public void Add_SkipsUnavailableAndNonFiniteValuesWithoutCreatingPoints()
    {
        var history = new RollingHistoryBuffer();

        Assert.False(history.Add(null));
        Assert.False(history.Add(double.NaN));
        Assert.False(history.Add(double.PositiveInfinity));
        Assert.Empty(history.GetNormalizedPoints(100, 20));

        Assert.True(history.Add(-12));
        Assert.Empty(history.GetNormalizedPoints(100, 20));
        Assert.True(history.Add(0));
        Assert.Equal(2, history.GetNormalizedPoints(100, 20).Count);
    }

    [Fact]
    public void GetNormalizedPoints_ReturnsNoPointsForInvalidCanvasSizeOrConstantRange()
    {
        var history = new RollingHistoryBuffer();
        history.Add(5);
        history.Add(5);

        Assert.Empty(history.GetNormalizedPoints(0, 20));
        Assert.Empty(history.GetNormalizedPoints(100, double.NaN));
        Assert.Equal(
            [new SparklinePoint(0, 10), new SparklinePoint(100, 10)],
            history.GetNormalizedPoints(100, 20));
    }

    [Fact]
    public void GetNormalizedPoints_StaysFiniteAcrossLargeSignedValues()
    {
        var history = new RollingHistoryBuffer();
        history.Add(-double.MaxValue);
        history.Add(double.MaxValue);

        var points = history.GetNormalizedPoints(100, 20);

        Assert.All(points, point =>
        {
            Assert.True(double.IsFinite(point.X));
            Assert.True(double.IsFinite(point.Y));
        });
        Assert.Equal(20, points[0].Y);
        Assert.Equal(0, points[1].Y);
    }
}
