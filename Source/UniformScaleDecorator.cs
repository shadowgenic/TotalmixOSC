using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace TotalmixOSC;

/// <summary>
/// Measures a complete UI scene at its design size and applies one uniform
/// render scale to the finished scene. Width is not used to shrink the scene;
/// horizontally scrolling children keep their own fixed design widths.
/// </summary>
internal sealed class UniformScaleDecorator : Decorator
{
    private double scale = 1d;

    public UniformScaleDecorator(double designHeight)
    {
        if (designHeight <= 0) throw new ArgumentOutOfRangeException(nameof(designHeight));
        DesignHeight = designHeight;
        ClipToBounds = true;
    }

    public double DesignHeight { get; }
    public double Scale => scale;
    public double MinimumScale { get; set; } = .35d;
    public event EventHandler<double> ScaleChanged;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child == null) return new Size(0, 0);
        UpdateScale(availableSize.Height);
        double designWidth = double.IsInfinity(availableSize.Width)
            ? double.PositiveInfinity
            : Math.Max(0, availableSize.Width / scale);
        Child.Measure(new Size(designWidth, DesignHeight));
        return new Size(Child.DesiredSize.Width * scale, DesignHeight * scale);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child == null) return arrangeSize;
        UpdateScale(arrangeSize.Height);
        Child.RenderTransformOrigin = new Point(0, 0);
        Child.RenderTransform = new ScaleTransform(scale, scale);
        Child.Arrange(new Rect(0, 0, Math.Max(0, arrangeSize.Width / scale), DesignHeight));
        return arrangeSize;
    }

    private void UpdateScale(double availableHeight)
    {
        if (double.IsInfinity(availableHeight) || availableHeight <= 0) return;
        double next = Math.Clamp(availableHeight / DesignHeight, MinimumScale, 1d);
        if (Math.Abs(next - scale) < .0001) return;
        scale = next;
        ScaleChanged?.Invoke(this, scale);
    }
}
