using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using SockTuner.Models;

namespace SockTuner.Views.Controls;

/// <summary>
/// Cached beacons of one band drawn across the frequencies they really occupy, so overlapping
/// networks are visible at a glance. Height is the signal strength; nothing here triggers a scan.
/// </summary>
public sealed class WifiSpectrum : FrameworkElement
{
    // Plots read left to right in every language; without this WPF mirrors them in RTL.
    public WifiSpectrum() => FlowDirection = FlowDirection.LeftToRight;

    public const int FloorDbm = -95, CeilingDbm = -20;
    private const double AxisHeight = 18, LabelWidth = 34;
    private const int MaxLabels = 6;

    private IReadOnlyList<WifiBssInfo> _networks = [];
    private WifiBand _band = WifiBand.FiveGhz;
    private string? _connectedBssid;

    /// <summary>What Narrator reads for the drawn chart.</summary>
    public string Summary { get; set; } = string.Empty;

    public void Show(IReadOnlyList<WifiBssInfo> networks, WifiBand band, string? connectedBssid)
    {
        _networks = networks.Where(network => network.Band == band).ToArray();
        _band = band;
        _connectedBssid = connectedBssid;
        InvalidateVisual();
    }

    /// <summary>Frequency range drawn for a band, in MHz.</summary>
    public static (int Low, int High) Range(WifiBand band) => band switch
    {
        WifiBand.TwoPointFourGhz => (2400, 2495),
        WifiBand.SixGhz => (5925, 7125),
        _ => (5150, 5895)
    };

    /// <summary>Channels labelled on the axis: the usual non-overlapping or block-start channels.</summary>
    public static IReadOnlyList<int> AxisChannels(WifiBand band) => band switch
    {
        WifiBand.TwoPointFourGhz => [1, 3, 5, 7, 9, 11, 13],
        WifiBand.SixGhz => [1, 33, 65, 97, 129, 161, 193, 225],
        _ => [36, 52, 64, 100, 116, 132, 149, 165]
    };

    /// <summary>Horizontal share (0..1) of a frequency within the band's drawn range.</summary>
    public static double Share(WifiBand band, double megahertz)
    {
        var (low, high) = Range(band);
        return Math.Clamp((megahertz - low) / (high - low), 0, 1);
    }

    /// <summary>Vertical share (0 at the floor, 1 at the ceiling) of a signal strength.</summary>
    public static double SignalShare(int rssiDbm) =>
        Math.Clamp((rssiDbm - FloorDbm) / (double)(CeilingDbm - FloorDbm), 0, 1);

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width, 220);

    protected override AutomationPeer OnCreateAutomationPeer() => new SummaryAutomationPeer(
        this, () => string.Join(" ", new[] { System.Windows.Automation.AutomationProperties.GetName(this), Summary }
            .Where(part => !string.IsNullOrWhiteSpace(part))));

    protected override void OnRender(DrawingContext context)
    {
        var width = ActualWidth - LabelWidth;
        var plotHeight = ActualHeight - AxisHeight;
        if (width <= 0 || plotHeight <= 0) return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface("Segoe UI Variable Text, Segoe UI");
        var text = TryFindResource("TextFillColorSecondaryBrush") as Brush ?? Brushes.Gray;
        var primary = TryFindResource("TextFillColorPrimaryBrush") as Brush ?? Brushes.Black;
        var grid = new Pen(TryFindResource("DividerStrokeColorDefaultBrush") as Brush ?? Brushes.LightGray, 1);
        var accent = ResourceColor("AccentFillColorDefaultBrush", Colors.DodgerBlue);
        var caution = ResourceColor("SystemFillColorCautionBrush", Colors.Orange);
        var neutral = ResourceColor("TextFillColorSecondaryBrush", Colors.Gray);

        double X(double megahertz) => LabelWidth + Share(_band, megahertz) * width;
        double Y(int rssi) => plotHeight - SignalShare(rssi) * plotHeight;

        foreach (var dbm in new[] { -90, -70, -50, -30 })
        {
            context.DrawLine(grid, new Point(LabelWidth, Y(dbm)), new Point(ActualWidth, Y(dbm)));
            var label = new FormattedText(dbm.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentUICulture, FlowDirection, typeface, 10, text, dpi);
            context.DrawText(label, new Point(0, Y(dbm) - label.Height / 2));
        }

        foreach (var channel in AxisChannels(_band))
        {
            var x = X(WifiBssInfo.FrequencyFor(_band, channel));
            context.DrawLine(grid, new Point(x, plotHeight), new Point(x, plotHeight + 4));
            var label = new FormattedText(channel.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentUICulture, FlowDirection, typeface, 10, text, dpi);
            context.DrawText(label, new Point(x - label.Width / 2, plotHeight + 4));
        }

        var connected = _networks.FirstOrDefault(IsConnected);
        // The connected network is drawn last so it stays on top.
        foreach (var network in _networks.OrderBy(IsConnected).ThenBy(network => network.RssiDbm))
        {
            var colour = IsConnected(network) ? accent
                : connected is not null && connected.Overlaps(network) ? caution
                : neutral;
            var (left, right, top) = (X(network.SpanLowMhz), X(network.SpanHighMhz), Y(network.RssiDbm));
            // Control points with both handles at the same height peak at three quarters of the way up.
            var controlY = plotHeight - (plotHeight - top) / 0.75;
            var inset = (right - left) * 0.15;
            var geometry = new StreamGeometry();
            using (var shape = geometry.Open())
            {
                shape.BeginFigure(new Point(left, plotHeight), true, true);
                shape.BezierTo(new Point(left + inset, controlY), new Point(right - inset, controlY), new Point(right, plotHeight), true, false);
            }
            geometry.Freeze();
            context.DrawGeometry(
                new SolidColorBrush(Color.FromArgb(IsConnected(network) ? (byte)0x55 : (byte)0x22, colour.R, colour.G, colour.B)),
                new Pen(new SolidColorBrush(colour), IsConnected(network) ? 2 : 1),
                geometry);
        }

        foreach (var network in _networks.OrderByDescending(IsConnected).ThenByDescending(network => network.RssiDbm).Take(MaxLabels))
        {
            var label = new FormattedText(network.SsidDisplay, CultureInfo.CurrentUICulture, FlowDirection, typeface, 10,
                IsConnected(network) ? primary : text, dpi);
            label.MaxTextWidth = Math.Max(40, X(network.SpanHighMhz) - X(network.SpanLowMhz));
            label.MaxLineCount = 1;
            label.Trimming = TextTrimming.CharacterEllipsis;
            var centre = (X(network.SpanLowMhz) + X(network.SpanHighMhz)) / 2;
            context.DrawText(label, new Point(centre - label.Width / 2, Math.Max(0, Y(network.RssiDbm) - label.Height - 2)));
        }
    }

    private bool IsConnected(WifiBssInfo network) =>
        string.Equals(network.Bssid, _connectedBssid, StringComparison.OrdinalIgnoreCase);

    private Color ResourceColor(string key, Color fallback) => TryFindResource(key) is SolidColorBrush brush ? brush.Color : fallback;
}
