using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SockTuner.Views.Controls;

/// <summary>A small trend line over the same geometry the dashboard charts use; gaps stay gaps.</summary>
public sealed class LiveSparkline : Shape
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double?>), typeof(LiveSparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public IReadOnlyList<double?>? Values { get => (IReadOnlyList<double?>?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

    // The line is drawn in the space it was given, so a resize has to redraw it.
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    protected override Geometry DefiningGeometry
    {
        get
        {
            var width = double.IsNaN(Width) ? Math.Max(ActualWidth, 1) : Width;
            var height = double.IsNaN(Height) ? Math.Max(ActualHeight, 1) : Height;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                foreach (var segment in SparklineGeometry.Build(Values ?? [], width, height, padding: 2))
                {
                    context.BeginFigure(segment[0], isFilled: false, isClosed: false);
                    context.PolyLineTo([.. segment.Skip(1)], isStroked: true, isSmoothJoin: true);
                }
            }

            geometry.Freeze();
            return geometry;
        }
    }
}
