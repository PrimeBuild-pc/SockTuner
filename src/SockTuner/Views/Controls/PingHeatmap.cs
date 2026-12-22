using System.Globalization;
using System.Windows;
using System.Windows.Media;
using SockTuner.Persistence;

namespace SockTuner.Views.Controls;

/// <summary>
/// Average session ping by weekday (rows, Monday first) and local hour (columns), from the saved
/// game sessions: when in the week the provider's network tends to be slow.
/// </summary>
public sealed class PingHeatmap : FrameworkElement
{
    // Plots read left to right in every language; without this WPF mirrors them in RTL.
    public PingHeatmap() => FlowDirection = FlowDirection.LeftToRight;

    private const double LabelWidth = 44, HeaderHeight = 18, CellHeight = 20;

    public static readonly DependencyProperty CellsProperty = DependencyProperty.Register(
        nameof(Cells), typeof(double?[,]), typeof(PingHeatmap),
        new FrameworkPropertyMetadata(new double?[7, 24], FrameworkPropertyMetadataOptions.AffectsRender));

    public double?[,] Cells
    {
        get => (double?[,])GetValue(CellsProperty);
        set => SetValue(CellsProperty, value);
    }

    /// <summary>Mean of the sessions' average ping per (weekday, start hour); null where nothing was played.</summary>
    public static double?[,] Build(IEnumerable<GameSession> sessions)
    {
        var sums = new double[7, 24];
        var counts = new int[7, 24];
        foreach (var session in sessions)
        {
            if (session.AverageMs is not { } ping) continue;
            var local = session.Started.ToLocalTime();
            var day = ((int)local.DayOfWeek + 6) % 7;
            sums[day, local.Hour] += ping;
            counts[day, local.Hour]++;
        }

        var cells = new double?[7, 24];
        for (var day = 0; day < 7; day++)
            for (var hour = 0; hour < 24; hour++)
                cells[day, hour] = counts[day, hour] == 0 ? null : sums[day, hour] / counts[day, hour];
        return cells;
    }

    /// <summary>The slowest and fastest filled cells; null with fewer than two filled cells.</summary>
    public static ((int Day, int Hour, double Ms) Worst, (int Day, int Hour, double Ms) Best)? Extremes(double?[,] cells)
    {
        var filled = new List<(int Day, int Hour, double Ms)>();
        for (var day = 0; day < 7; day++)
            for (var hour = 0; hour < 24; hour++)
                if (cells[day, hour] is { } value) filled.Add((day, hour, value));
        if (filled.Count < 2) return null;
        return (filled.MaxBy(cell => cell.Ms), filled.MinBy(cell => cell.Ms));
    }

    /// <summary>Monday-first weekday name in the UI culture.</summary>
    public static string DayName(int day) => CultureInfo.CurrentUICulture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)((day + 1) % 7));

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width, HeaderHeight + CellHeight * 7);

    private Color ResourceColor(string key, Color fallback) => TryFindResource(key) is SolidColorBrush brush ? brush.Color : fallback;

    protected override void OnRender(DrawingContext context)
    {
        var cells = Cells;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var cellWidth = Math.Max(4, (ActualWidth - LabelWidth) / 24);
        var text = TryFindResource("TextFillColorSecondaryBrush") as Brush ?? Brushes.Gray;
        var empty = TryFindResource("SubtleFillColorSecondaryBrush") as Brush ?? Brushes.Transparent;
        var good = ResourceColor("SystemFillColorSuccessBrush", Colors.SeaGreen);
        var bad = ResourceColor("SystemFillColorCriticalBrush", Colors.IndianRed);
        var typeface = new Typeface("Segoe UI Variable Text, Segoe UI");

        var values = cells.Cast<double?>().OfType<double>().ToArray();
        var (low, high) = values.Length == 0 ? (0d, 1d) : (values.Min(), values.Max());

        for (var hour = 0; hour < 24; hour += 3)
        {
            var label = new FormattedText(hour.ToString("00", CultureInfo.InvariantCulture), CultureInfo.CurrentUICulture, FlowDirection, typeface, 10, text, dpi);
            context.DrawText(label, new Point(LabelWidth + hour * cellWidth, 0));
        }

        for (var day = 0; day < 7; day++)
        {
            var top = HeaderHeight + day * CellHeight;
            var name = new FormattedText(DayName(day), CultureInfo.CurrentUICulture, FlowDirection, typeface, 11, text, dpi);
            context.DrawText(name, new Point(0, top + (CellHeight - name.Height) / 2));
            for (var hour = 0; hour < 24; hour++)
            {
                var rect = new Rect(LabelWidth + hour * cellWidth, top, cellWidth - 2, CellHeight - 2);
                Brush fill = empty;
                if (cells[day, hour] is { } value)
                {
                    var share = high > low ? (value - low) / (high - low) : 0;
                    fill = new SolidColorBrush(Color.FromRgb(
                        (byte)(good.R + (bad.R - good.R) * share), (byte)(good.G + (bad.G - good.G) * share), (byte)(good.B + (bad.B - good.B) * share)));
                }
                context.DrawRoundedRectangle(fill, null, rect, 2, 2);
            }
        }
    }
}
