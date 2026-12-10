using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using SockTuner.Models;
using SockTuner.Services;

namespace SockTuner;

public partial class MainWindow
{
    private bool _throughputRunning;
    private BottleneckAssessment? _guidedAssessment;
    private string? _matchPort;
    private string? _matchRegion;

    private sealed record MatchConnection(string Process, IPEndPoint Endpoint)
    {
        public override string ToString() => $"{Process} · {Endpoint}";
    }

    private async void FindMatchConnections_Click(object sender, RoutedEventArgs e)
    {
        if (!RunDiagnosticButton.IsEnabled) return;
        FindMatchButton.IsEnabled = false;
        try
        {
            var result = await Task.Run(WindowsProcessConnectionInventory.Read);
            var candidates = result.Connections
                .Where(connection => connection.State == TcpConnectionState.Established && connection.RemotePort > 0)
                .Select(connection => new MatchConnection(connection.ProcessName,
                    new IPEndPoint(IPAddress.Parse(connection.RemoteAddress), connection.RemotePort)))
                .Where(connection => !IPAddress.IsLoopback(connection.Endpoint.Address))
                .Distinct()
                .OrderBy(connection => connection.Process, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            if (!RunDiagnosticButton.IsEnabled || !IsVisible) return;
            MatchConnections.ItemsSource = candidates;
            MatchCandidates.IsExpanded = true;
            if (candidates.Length > 0) MatchConnections.Focus();
            MatchSearchText.Text = result.Error is not null
                ? Loc.T("The Windows connection inventory is incomplete.")
                : candidates.Length == 0 ? Loc.T("No remote TCP connections detected.") : Loc.T("Select the connection used by the match.");
        }
        catch (Exception exception)
        {
            MatchSearchText.Text = Loc.T("The Windows connection inventory is incomplete.");
            WriteLog("match.inventory_failed", exception.Message);
        }
        finally
        {
            FindMatchButton.IsEnabled = RunDiagnosticButton.IsEnabled;
        }
    }

    private void UseMatchConnection_Click(object sender, RoutedEventArgs e)
    {
        if (MatchConnections.SelectedItem is not MatchConnection connection) return;

        var target = connection.Endpoint.Address.ToString();
        DiagnosticTargetText.Text = target;
        DiagnosticPortText.Text = string.Empty;
        ShowMatchTarget(target, connection.Endpoint.Port.ToString(), region: null);
        RunDiagnosticButton.Focus();
    }

    private void ImportMatch_Click(object sender, RoutedEventArgs e)
    {
        var before = _importedReport;
        ImportGameReport_Click(sender, e);
        if (ReferenceEquals(before, _importedReport)) return;
        if (_importedReport?.DiagnosticTarget is null)
        {
            MatchSearchText.Text = Loc.T("No match server was found in the capture.");
            return;
        }

        UseReportTarget_Click(sender, e);
        RunDiagnosticButton.Focus();
    }

    private void DiagnosticTarget_Changed(object sender, TextChangedEventArgs e)
    {
        if (MatchStateText is null || MatchMetricsText is null || MatchRegionText is null) return;
        _matchPort = _matchRegion = null;
        MatchRegionText.Text = MatchMetricsText.Text = string.Empty;
        MatchStateText.Text = string.IsNullOrWhiteSpace(DiagnosticTargetText.Text)
            ? Loc.T("No match server yet. Join a match, import a capture or enter one below.")
            : Loc.F($"Target entered: {DiagnosticTargetText.Text.Trim()}. Measure to check reachability.");
    }

    private void ShowMatchTarget(string target, string? port, string? region)
    {
        MatchSearchText.Text = string.Empty;
        _matchPort = int.TryParse(port, out var value) && value is > 0 and <= 65535 ? value.ToString() : null;
        _matchRegion = string.IsNullOrWhiteSpace(region) ? null : region;
        MatchMetricsText.Text = string.Empty;
        MatchStateText.Text = Loc.F($"Selected connection: {DisplayMatchEndpoint(target)}");
        ShowMatchRegion();
    }

    private string DisplayMatchEndpoint(string target) => _matchPort is null ? target
        : target.Contains(':') ? $"[{target}]:{_matchPort}" : $"{target}:{_matchPort}";

    private void ShowMatchRegion() => MatchRegionText.Text = _matchRegion is { } region
        ? Loc.F($"Estimated region (from capture): {region}") : Loc.T("Estimated region unavailable.");

    private void ShowMatchResult(GamingDiagnosticReport report)
    {
        var probe = report.GameTarget;
        var endpoint = DisplayMatchEndpoint(probe.Target);
        var offline = report.Interface?.AdapterId is null && !NetworkInterface.GetIsNetworkAvailable();
        MatchStateText.Text = offline ? Loc.T("No active network detected.")
            : report.Dns.Error is not null ? Loc.F($"Could not resolve {endpoint}.")
            : probe.Received == 0 ? Loc.F($"No ICMP reply from {endpoint}.")
            : Loc.F($"Measured endpoint: {endpoint}");
        ShowMatchRegion();
        if (offline || report.Dns.Error is not null || probe.Sent == 0) return;

        var rtt = FormatMatchLatency(probe.MedianMs);
        var jitter = FormatMatchLatency(probe.JitterMs);
        MatchMetricsText.Text = Loc.F($"Median RTT {rtt} · Jitter {jitter} · Probe loss {probe.LossPercent:0.#}%");
    }

    private static string FormatMatchLatency(double? value) => value is { } ms
        ? Loc.F($"{ms:0.0} ms") : Loc.T("Unavailable");

    private void ShowGuidedDiagnosis(GamingDiagnosticReport report)
    {
        var segment = _guidedAssessment?.Segment ?? NetworkSegment.Unknown;
        GuidedLocationText.Text = segment == NetworkSegment.Unknown
            ? Loc.T("This run did not isolate a location for the lag.")
            : Loc.F($"Likely location: {Loc.T(segment switch
            {
                NetworkSegment.LocalNicDriver => "This PC or network adapter",
                NetworkSegment.HostDriver => "A driver on this PC",
                NetworkSegment.Lan => "Local network",
                NetworkSegment.RouterOrAccess => "Router or access link",
                NetworkSegment.IspAccess or NetworkSegment.IspCore => "Provider network",
                NetworkSegment.ExternalHop => "Upstream network path",
                _ => "Remote endpoint or region"
            })}");
        GuidedNextText.Text = segment switch
        {
            NetworkSegment.LocalNicDriver or NetworkSegment.HostDriver or NetworkSegment.Lan =>
                Loc.T("Review the recommendations. After a local change, repeat the check to measure its effect. Use Tuning plan to roll back."),
            NetworkSegment.IspAccess or NetworkSegment.IspCore or NetworkSegment.ExternalHop or NetworkSegment.RemoteEndpoint =>
                Loc.T("Compare another endpoint or network and repeat at the same time of day before escalating."),
            _ => report.GameTarget.Received == 0
                ? Loc.T("Check the endpoint and try another reachable target to distinguish an offline network from ICMP silence.")
                : Loc.T("If lag appears during downloads or uploads, check latency under load.")
        };
    }

    private void OpenLagRecommendations_Click(object sender, RoutedEventArgs e) => SelectTab(Sections.Recommendations);

    private void OpenLagLoad_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(DiagnosticTargetText.Text))
            Throughput.UseLatencyTarget(DiagnosticTargetText.Text.Trim());
        SelectTab("Throughput");
    }

    private void OpenLagComparison_Click(object sender, RoutedEventArgs e)
    {
        MoreDiagnosticTools.IsExpanded = true;
        VerificationActions.BringIntoView();
        if (ReRunDiagnosticButton.IsEnabled) ReRunDiagnosticButton.Focus();
        else CollectBaselineButton.Focus();
    }
}
