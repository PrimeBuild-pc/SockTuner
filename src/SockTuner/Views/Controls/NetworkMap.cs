using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SockTuner.Views.Controls;

/// <summary>One device drawn under the router: a name, a second line (model, maker or address) and an optional Segoe Fluent glyph.</summary>
public sealed record NetworkMapNode(string Label, string Detail, bool IsSelf, string? Glyph = null);

/// <summary>
/// The home network as a tree: the Internet, the router under it, and every device found under the
/// router. Drawn, not interactive; the device list next to it carries the same data for keyboard
/// and screen-reader users.
/// </summary>
public sealed class NetworkMap : FrameworkElement
{
    // Plots read left to right in every language; without this WPF mirrors them in RTL.
    public NetworkMap() => FlowDirection = FlowDirection.LeftToRight;

    private const double NodeWidth = 150, NodeHeight = 44, Gap = 14, RowHeight = 76, Top = 8;

    public static readonly DependencyProperty NodesProperty = DependencyProperty.Register(
        nameof(Nodes), typeof(IReadOnlyList<NetworkMapNode>), typeof(NetworkMap),
        new FrameworkPropertyMetadata(Array.Empty<NetworkMapNode>(), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RouterLabelProperty = DependencyProperty.Register(
        nameof(RouterLabel), typeof(string), typeof(NetworkMap),
        new FrameworkPropertyMetadata("Router", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty InternetLabelProperty = DependencyProperty.Register(
        nameof(InternetLabel), typeof(string), typeof(NetworkMap),
        new FrameworkPropertyMetadata("Internet", FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<NetworkMapNode> Nodes
    {
        get => (IReadOnlyList<NetworkMapNode>)GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }

    public string RouterLabel
    {
        get => (string)GetValue(RouterLabelProperty);
        set => SetValue(RouterLabelProperty, value);
    }

    public string InternetLabel
    {
        get => (string)GetValue(InternetLabelProperty);
        set => SetValue(InternetLabelProperty, value);
    }

    private static int PerRow(double width) => Math.Max(1, (int)((width + Gap) / (NodeWidth + Gap)));

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        var rows = (Nodes.Count + PerRow(width) - 1) / PerRow(width);
        return new Size(width, Top + RowHeight * (2 + rows));
    }

    private Brush Resource(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    protected override void OnRender(DrawingContext context)
    {
        var width = ActualWidth;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var card = Resource("CardBackgroundFillColorDefaultBrush", Brushes.White);
        var stroke = new Pen(Resource("ControlStrokeColorDefaultBrush", Brushes.Gray), 1);
        var accent = Resource("AccentFillColorDefaultBrush", Brushes.SteelBlue);
        var text = Resource("TextFillColorPrimaryBrush", Brushes.Black);
        var secondary = Resource("TextFillColorSecondaryBrush", Brushes.DimGray);
        var line = new Pen(Resource("ControlStrokeColorDefaultBrush", Brushes.Gray), 1.2);

        void Node(Point center, string label, string? detail, bool highlighted, string? glyph = null)
        {
            var rect = new Rect(center.X - NodeWidth / 2, center.Y - NodeHeight / 2, NodeWidth, NodeHeight);
            context.DrawRoundedRectangle(card, highlighted ? new Pen(accent, 2) : stroke, rect, 6, 6);
            var inset = 0.0;
            if (glyph is not null)
            {
                var icon = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection,
                    new Typeface(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 18, text, dpi);
                context.DrawText(icon, new Point(rect.Left + 8, center.Y - icon.Height / 2));
                inset = 28;
            }

            var middle = center.X + inset / 2;
            var title = Text(label, 12, text, dpi, FontWeights.SemiBold, inset);
            var top = detail is null ? center.Y - title.Height / 2 : rect.Top + 5;
            context.DrawText(title, new Point(middle - title.Width / 2, top));
            if (detail is null) return;
            var second = Text(detail, 11, secondary, dpi, FontWeights.Normal, inset);
            context.DrawText(second, new Point(middle - second.Width / 2, top + title.Height));
        }

        var internet = new Point(width / 2, Top + NodeHeight / 2);
        var router = new Point(width / 2, Top + RowHeight + NodeHeight / 2);
        context.DrawLine(line, internet, router);

        var perRow = PerRow(width);
        var centres = new List<Point>();
        for (var index = 0; index < Nodes.Count; index++)
        {
            var row = index / perRow;
            var inRow = Math.Min(perRow, Nodes.Count - row * perRow);
            var rowWidth = inRow * NodeWidth + (inRow - 1) * Gap;
            var x = (width - rowWidth) / 2 + NodeWidth / 2 + index % perRow * (NodeWidth + Gap);
            var centre = new Point(x, Top + RowHeight * (2 + row) + NodeHeight / 2);
            centres.Add(centre);
            context.DrawLine(line, new Point(router.X, router.Y + NodeHeight / 2), new Point(centre.X, centre.Y - NodeHeight / 2));
        }

        Node(internet, InternetLabel, null, false, "\uE774");
        Node(router, RouterLabel, null, false, "\uE968");
        for (var index = 0; index < Nodes.Count; index++)
            Node(centres[index], Nodes[index].Label, Nodes[index].Detail, Nodes[index].IsSelf, Nodes[index].Glyph);
    }

    private FormattedText Text(string value, double size, Brush brush, double dpi, FontWeight weight, double inset = 0)
    {
        var formatted = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection,
            new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal), size, brush, dpi)
        {
            MaxTextWidth = NodeWidth - 10 - inset,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        return formatted;
    }
}
