using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using SockTuner.Services;
using SockTuner.Services.Collection;

namespace SockTuner.Views;

/// <summary>Games › Routes: the same server measured through every path already on this PC.</summary>
public partial class PathsView : UserControl
{
    private const int Rounds = 30;

    private static readonly string[] Guides =
    [
        "https://one.one.one.one/",
        "https://tailscale.com/kb/1103/exit-nodes",
        "https://www.oracle.com/cloud/free/",
        "https://www.wireguard.com/quickstart/"
    ];

    private string? _place;
    private string? _filled;
    private bool _busy;

    public PathsView() => InitializeComponent();

    /// <summary>The server Play found, offered as the target; a server the user typed is kept.</summary>
    public void SetServer(IPAddress address, string? place)
    {
        if (!string.IsNullOrWhiteSpace(PathTargetText.Text) && PathTargetText.Text.Trim() != _filled) return;
        PathTargetText.Text = _filled = address.ToString();
        _place = place;
    }

    private async void ComparePaths_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var text = PathTargetText.Text.Trim();
        if (text.Length == 0)
        {
            PathStatusText.Text = Loc.T("Enter a server address, or find the game server in Play first.");
            return;
        }

        _busy = true;
        ComparePathsButton.IsEnabled = false;
        try
        {
            var target = IPAddress.TryParse(text, out var parsed) ? parsed
                : (await Dns.GetHostAddressesAsync(text)).FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork);
            if (target?.AddressFamily != AddressFamily.InterNetwork)
            {
                PathStatusText.Text = Loc.T("Routes can be compared to an IPv4 server only.");
                return;
            }

            var paths = AlternatePaths.Detect(target);
            if (paths.Count == 0)
            {
                PathVerdictText.Text = Loc.T("No connection found.");
                return;
            }

            PathVerdictText.Text = paths.Count == 1
                ? Loc.T("Only your normal connection is up: nothing to compare yet.")
                : Loc.T("Comparing…");
            var progress = new Progress<int>(round => PathStatusText.Text = Loc.F($"Round {round} of {Rounds}…"));
            var measurements = await AlternatePaths.MeasureAsync(paths, target, Rounds, progress, CancellationToken.None);
            PathsGrid.ItemsSource = measurements.Select(item => item with { Path = item.Path with { Name = Loc.T(item.Path.Name) } }).ToList();
            PathStatusText.Text = Loc.F($"{Rounds} pings per route to {target}, taking turns.");

            var place = text == _filled && _place is not null ? _place : target.ToString();
            var (winner, gain) = PathComparison.Best(measurements);
            if (paths.Count == 1) return;
            PathVerdictText.Text = winner is null
                ? Loc.T("No route is better than your normal connection today.")
                : (gain > 0
                    ? Loc.F($"Today {Loc.T(winner.Name)} is {gain:0} ms faster towards {place}.")
                    : Loc.F($"Your normal connection did not answer; {Loc.T(winner.Name)} did."))
                  + (winner.Path.Kind == PathKind.Line && paths.FirstOrDefault(path => path.Kind == PathKind.Direct) is { } direct
                    ? " " + Loc.F($"Windows sends games over the line with the lowest interface metric: to use {winner.Interface}, give it a lower metric than {direct.Interface} (Interfaces page, or the adapter's IPv4 properties).")
                    : "");
        }
        catch (SocketException)
        {
            PathStatusText.Text = Loc.T("That host name could not be found.");
        }
        finally
        {
            _busy = false;
            ComparePathsButton.IsEnabled = true;
        }
    }

    private void OpenGuide_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out var index) || index < 0 || index >= Guides.Length) return;
        var url = Guides[index];
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            PathStatusText.Text = Loc.F($"Could not open the link: {exception.Message}");
        }
    }
}
