using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;
using SockTuner.Services.Remediation;

namespace SockTuner.Views;

/// <summary>
/// Loaded latency, throughput and imported online bufferbloat results. The results it holds feed
/// the window's recommendations, router guidance and checklist.
/// </summary>
public partial class ThroughputView : UserControl
{
    private readonly ThroughputProbe _throughput = new();
    private readonly SystemInventoryService _inventory = new();
    private CancellationTokenSource? _throughputCancellation;
    private SqmRun? _lastSqmRun;
    private SqmRun? _sqmBaseline;

    private sealed record SqmRun(LoadedLatencyResult Result, DiagnosticInterface Route, DiagnosticInterface TransferRoute,
        Uri TransferUri, string LatencyAddress, int Seconds);
    private IReadOnlyList<AdapterInfo> _adapters = [];

    public ThroughputView()
    {
        InitializeComponent();
        ThroughputDirectionComboBox.ItemsSource = Enum.GetValues<TransferDirection>();
        ThroughputDirectionComboBox.SelectedIndex = 0;
    }

    /// <summary>A line for the window's status bar.</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>True while a transfer runs, for the window's activity bar.</summary>
    public event EventHandler<bool>? BusyChanged;

    /// <summary>The user asked for recommendations built from an imported result.</summary>
    public event EventHandler? RecommendationsRequested;

    /// <summary>The game the diagnostics tab is set to; a grade is judged against its tick rate.</summary>
    public Func<GameProfile?> CurrentGame { get; set; } = () => null;

    public LoadedLatencyResult? LastDownload { get; private set; }
    public LoadedLatencyResult? LastUpload { get; private set; }
    public ImportedBufferbloatReport? ImportedReport { get; private set; }

    /// <summary>Link speeds from the latest inventory, so counter deltas become utilization.</summary>
    public void SetAdapters(IReadOnlyList<AdapterInfo> adapters) => _adapters = adapters;

    public void UseLatencyTarget(string target) => LoadedLatencyTargetText.Text = target;

    public void CancelActiveWork() => _throughputCancellation?.Cancel();

    private void SetStatus(string text) => StatusChanged?.Invoke(this, text);

    private void CancelThroughput_Click(object sender, RoutedEventArgs e)
    {
        _throughputCancellation?.Cancel();
        SetStatus(Loc.T("Stopping the transfer…"));
    }

    private async void RunThroughput_Click(object sender, RoutedEventArgs e) => await RunThroughputAsync();

    /// <summary>Speed and bufferbloat for Home's single check, both directions on a public speed-test host
    /// unless the user entered a host of their own; true when every run completed.</summary>
    public async Task<bool> RunFullCheckAsync(string latencyTarget)
    {
        if (string.IsNullOrWhiteSpace(LoadedLatencyTargetText.Text)) LoadedLatencyTargetText.Text = latencyTarget;
        if (!string.IsNullOrWhiteSpace(ThroughputEndpointText.Text)) return await RunThroughputAsync();
        // shortcut: one GET per stream and Cloudflare caps a GET near 100 MB, so 8 streams for 10 s
        // read at most ~630 Mbps; looping the GET in ThroughputProbe would lift the cap.
        ThroughputStreamsText.Text = ThroughputProbe.MaximumStreams.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ThroughputEndpointText.Text = PublicDownloadUrl;
        ThroughputDirectionComboBox.SelectedItem = TransferDirection.Download;
        if (!await RunThroughputAsync()) return false;
        ThroughputEndpointText.Text = PublicUploadUrl;
        ThroughputDirectionComboBox.SelectedItem = TransferDirection.Upload;
        return await RunThroughputAsync();
    }

    internal const string PublicDownloadUrl = "https://speed.cloudflare.com/__down?bytes=99000000";
    internal const string PublicUploadUrl = "https://speed.cloudflare.com/__up";

    private async Task<bool> RunThroughputAsync(SqmRun? baseline = null)
    {
        if (!RunThroughputButton.IsEnabled) return false;
        var completed = false;
        var endpoint = ThroughputEndpointText.Text.Trim();
        var latencyTarget = LoadedLatencyTargetText.Text.Trim();
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(latencyTarget))
        {
            SetStatus(Loc.T("Enter both a throughput endpoint and a latency target."));
            return false;
        }

        if (!int.TryParse(ThroughputStreamsText.Text.Trim(), out var streams)
            || streams < 1 || streams > ThroughputProbe.MaximumStreams)
        {
            SetStatus(Loc.F($"Streams must be between 1 and {ThroughputProbe.MaximumStreams}."));
            return false;
        }

        if (!int.TryParse(ThroughputSecondsText.Text.Trim(), out var seconds)
            || seconds < 1 || seconds > ThroughputProbe.MaximumDuration.TotalSeconds)
        {
            SetStatus(Loc.F($"Seconds per phase must be between 1 and {ThroughputProbe.MaximumDuration.TotalSeconds:0}."));
            return false;
        }

        if (ThroughputDirectionComboBox.SelectedItem is not TransferDirection direction)
        {
            SetStatus(Loc.T("Select a transfer direction."));
            return false;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var transferUri) || transferUri.Scheme is not ("http" or "https"))
        {
            SetStatus(Loc.T("Enter an HTTP or HTTPS throughput URL."));
            return false;
        }

        _lastSqmRun = null;
        SqmComparisonText.Text = string.Empty;
        SqmGuidanceText.Text = string.Empty;
        SqmDetails.Visibility = Visibility.Collapsed;
        _throughputCancellation?.Dispose();
        _throughputCancellation = new CancellationTokenSource();
        SetThroughputBusy(true);
        BufferbloatGradeText.Text = Loc.T("Measuring…");
        ThroughputResultText.Text = Loc.T("Running…");
        LoadedLatencyResultText.Text = Loc.T("Running…");
        BufferbloatAssessmentText.Text = Loc.T("Running…");
        SetStatus(Loc.F($"Measuring {direction.ToString().ToLowerInvariant()} throughput and loaded latency…"));
        AppLog.Write("throughput.started", $"Endpoint={endpoint}; Latency={latencyTarget}; Direction={direction}; Streams={streams}; Seconds={seconds}.");

        try
        {
            var token = _throughputCancellation.Token;
            var addresses = IPAddress.TryParse(latencyTarget, out var literal)
                ? [literal] : await Dns.GetHostAddressesAsync(latencyTarget, token);
            var address = addresses.FirstOrDefault()?.ToString()
                ?? throw new InvalidOperationException(Loc.T("The latency target did not resolve."));
            var (route, transferRoute) = await ReadRoutesAsync(address, transferUri.DnsSafeHost, token);
            IReadOnlyList<LinkUtilization> utilization = [];
            var idlePhase = true;

            var profile = new DiagnosticProfile(
                "loaded-latency", "Loaded latency", Math.Max(seconds * 2, 10),
                TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1));

            var probe = LoadedLatencyProbe.For(address, endpoint, streams, async (label, target, phase, ct) =>
            {
                if (!idlePhase) return await NetworkDiagnosticService.ProbeAsync(label, target, phase, ct);
                idlePhase = false;
                var before = await Task.Run(_inventory.CaptureCounters, ct);
                var startedAt = DateTimeOffset.UtcNow;
                var measured = await NetworkDiagnosticService.ProbeAsync(label, target, phase, ct);
                var elapsed = DateTimeOffset.UtcNow - startedAt;
                var after = await Task.Run(_inventory.CaptureCounters, ct);
                utilization = BuildUtilization(before, after, elapsed).Where(item => item.AdapterId == route.AdapterId).ToArray();
                return measured;
            }, _throughput);

            var result = await probe.RunAsync(direction, profile, LoadedLatencyProbe.DefaultWarmUp, token);
            var routeStable = route.AdapterId is not null && route.AdapterId == transferRoute.AdapterId
                && (route, transferRoute) == await ReadRoutesAsync(address, transferUri.DnsSafeHost, token);
            var idleWasBusy = LoadedLatencyAnalyzer.LocalSaturation(utilization, result.Load.BitsPerSecond) is not null;
            var repeated = new SqmRun(result, route, transferRoute, transferUri, address, seconds);
            if (routeStable && utilization.Count > 0 && !idleWasBusy && LoadedLatencyAnalyzer.CanComparePhases(result))
            {
                _lastSqmRun = repeated;
                if (result.Direction == TransferDirection.Download) LastDownload = result;
                else LastUpload = result;
            }

            ShowLoadedLatency(result, utilization, _lastSqmRun is not null);
            ShowActivityMatrix(LastDownload, LastUpload);
            ShowSqmGuidance(result);
            if (baseline is not null) ShowSqmComparison(baseline, repeated);
            SetStatus(Loc.T("Measurement complete."));
            LastCheckedText.Text = Loc.F($"Last checked at {DateTime.Now:HH:mm}.");
            completed = result.Load.Error is null && result.Load.Bytes > 0;
            AppLog.Write("throughput.completed", result.Summary);
        }
        catch (OperationCanceledException)
        {
            BufferbloatGradeText.Text = Loc.T("Cancelled");
            BufferbloatAssessmentText.Text = Loc.T("The run was cancelled before it could be graded.");
            SetStatus(Loc.T("Measurement cancelled."));
            AppLog.Write("throughput.cancelled", "Cancelled by the operator.");
        }
        catch (Exception exception)
        {
            BufferbloatGradeText.Text = Loc.T("Failed");
            BufferbloatAssessmentText.Text = exception.Message;
            SetStatus(Loc.T("Measurement failed."));
            AppLog.Write("throughput.failed", exception.Message);
        }
        finally
        {
            SetThroughputBusy(false);
        }

        return completed;
    }

    private async void CompareStreams_Click(object sender, RoutedEventArgs e)
    {
        if (!CompareStreamsButton.IsEnabled) return;
        if (!Uri.TryCreate(ThroughputEndpointText.Text.Trim(), UriKind.Absolute, out var transferUri)
            || transferUri.Scheme is not ("http" or "https"))
        {
            SetStatus(Loc.T("Enter an HTTP or HTTPS throughput URL."));
            return;
        }

        if (!int.TryParse(ThroughputSecondsText.Text.Trim(), out var seconds)
            || seconds < 1 || seconds > ThroughputProbe.MaximumDuration.TotalSeconds)
        {
            SetStatus(Loc.F($"Seconds per phase must be between 1 and {ThroughputProbe.MaximumDuration.TotalSeconds:0}."));
            return;
        }

        if (ThroughputDirectionComboBox.SelectedItem is not TransferDirection direction)
        {
            SetStatus(Loc.T("Select a transfer direction."));
            return;
        }

        _throughputCancellation?.Dispose();
        _throughputCancellation = new CancellationTokenSource();
        var token = _throughputCancellation.Token;
        SetThroughputBusy(true);
        StreamScalingText.Text = Loc.T("Running…");
        AppLog.Write("throughput.streams_started", $"Endpoint={transferUri}; Direction={direction}; Seconds={seconds}.");
        try
        {
            var duration = TimeSpan.FromSeconds(seconds);
            var endpoint = transferUri.AbsoluteUri;
            SetStatus(Loc.T("Measuring with one connection…"));
            var single = await _throughput.RunAsync(endpoint, direction, 1, duration, token);
            SetStatus(Loc.F($"Measuring with {ThroughputProbe.MaximumStreams} connections…"));
            var several = await _throughput.RunAsync(endpoint, direction, ThroughputProbe.MaximumStreams, duration, token);
            // An idle round trip to the same host turns the single rate into bytes in flight.
            var ping = await NetworkDiagnosticService.ProbeAsync("Stream comparison", transferUri.DnsSafeHost,
                new DiagnosticProfile("streams", "Stream comparison", 5, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1)), token);
            var scaling = StreamScalingAnalyzer.Analyze(single, several, ping.MedianMs);
            StreamScalingText.Text = DescribeScaling(scaling, single, several);
            SetStatus(Loc.T("Measurement complete."));
            AppLog.Write("throughput.streams_completed", $"{scaling.Verdict}; ratio {scaling.Ratio:0.00}; {single.Summary}; {several.Summary}.");
        }
        catch (OperationCanceledException)
        {
            StreamScalingText.Text = Loc.T("The run was cancelled before it could be graded.");
            SetStatus(Loc.T("Measurement cancelled."));
        }
        catch (Exception exception) when (exception is System.Net.Sockets.SocketException or HttpRequestException
            or IOException or InvalidOperationException)
        {
            StreamScalingText.Text = exception.Message;
            SetStatus(Loc.T("Measurement failed."));
            AppLog.Write("throughput.streams_failed", exception.Message);
        }
        finally
        {
            SetThroughputBusy(false);
        }
    }

    internal static string DescribeScaling(StreamScaling scaling, ThroughputResult single, ThroughputResult several)
    {
        var one = ThroughputResult.FormatRate(single.BitsPerSecond);
        var many = ThroughputResult.FormatRate(several.BitsPerSecond);
        return scaling.Verdict switch
        {
            StreamScalingVerdict.OneConnectionFillsTheLine =>
                Loc.F($"One connection reaches {one} and {several.Streams} reach {many}: a single download already gets the whole line."),
            StreamScalingVerdict.WindowLimited =>
                Loc.F($"One connection stops at {one} while {several.Streams} reach {many}. Each round trip carried about {scaling.InFlightBytes / 1024:0} KB, the size of an unscaled TCP window: check that Windows receive-window auto-tuning is Normal (netsh interface tcp show global)."),
            StreamScalingVerdict.PerConnectionLimit =>
                Loc.F($"One connection reaches {one} while {several.Streams} reach {many} ({scaling.Ratio:0.0}×). The server or the provider limits each connection: apps that open several (Steam, browsers, download managers) get the full line, and nothing on this PC changes that."),
            _ => Loc.T("The two runs cannot be compared: both must move data for the whole time. Try a larger file or another endpoint.")
        };
    }

    private IReadOnlyList<LinkUtilization> BuildUtilization(
        IReadOnlyList<AdapterCounterSample> before, IReadOnlyList<AdapterCounterSample> after, TimeSpan elapsed)
    {
        var speeds = _adapters
            .ToDictionary(adapter => adapter.Id, adapter => adapter.SpeedBitsPerSecond, StringComparer.OrdinalIgnoreCase);
        return AdapterCounterDeltaCalculator.Calculate(before, after)
            .Select(delta => LinkUtilization.Calculate(
                delta, elapsed, speeds.TryGetValue(delta.AdapterId, out var speed) && speed > 0 ? speed : 0))
            .ToArray();
    }

    private void ShowLoadedLatency(LoadedLatencyResult result, IReadOnlyList<LinkUtilization> utilization, bool comparable)
    {
        ThroughputResultText.Text = result.LoadSummary;
        LoadedLatencyResultText.Text = comparable ? result.Summary + Environment.NewLine
            + Loc.F($"P95 idle {result.Idle.P95Ms:0.0} ms · P95 under load {result.Loaded.P95Ms:0.0} ms")
            : Loc.T("The idle and loaded phases could not be compared.");

        BufferbloatGradeText.Text = comparable && result.LatencyIncreaseMs is { } increase
            ? LoadedLatencyAnalyzer.Display(LoadedLatencyAnalyzer.Grade(increase))
            : Loc.T("Not gradable");

        if (!comparable)
        {
            BufferbloatAssessmentText.Text = Loc.T("Repeat on the same connection with a quiet baseline, a responsive latency target and a sustained transfer.");
            return;
        }

        var assessment = LoadedLatencyAnalyzer.Analyze(result, utilization);
        var lines = new List<string> { assessment.Title, $"Confidence: {assessment.Confidence}. Owner: {assessment.Owner}." };
        lines.AddRange(assessment.Supporting.Select(item => $"• {item}"));
        if (assessment.Contradicting.Count > 0)
        {
            lines.Add("Against this reading:");
            lines.AddRange(assessment.Contradicting.Select(item => $"• {item}"));
        }

        // A letter grade says how far the queue grew. It does not say whether the game survives it,
        // and that answer depends on the tick rate the diagnostics tab is already set to.
        if (CurrentGame() is { } game)
        {
            var idle = PlayabilityAnalyzer.Judge(result.Idle, game);
            var loaded = PlayabilityAnalyzer.Judge(result.Loaded, game);
            lines.Add(idle.Grade == loaded.Grade
                ? $"For {game.DisplayName}: {loaded.GradeDisplay.ToLowerInvariant()} both idle and under load."
                : $"For {game.DisplayName}: {idle.GradeDisplay.ToLowerInvariant()} idle, "
                    + $"{loaded.GradeDisplay.ToLowerInvariant()} under load — decided by {loaded.DecidedBy}. "
                    + "A game that only breaks while something else is downloading is a queue, and the queue is the "
                    + "router's to fix.");
        }

        BufferbloatAssessmentText.Text = string.Join(Environment.NewLine, lines);
    }

    private void SetThroughputBusy(bool isBusy)
    {
        BusyChanged?.Invoke(this, isBusy);
        RunThroughputButton.IsEnabled = !isBusy;
        CompareStreamsButton.IsEnabled = !isBusy;
        CancelThroughputButton.IsEnabled = isBusy;
        SaveSqmBaselineButton.IsEnabled = !isBusy && _lastSqmRun is not null;
        RepeatSqmButton.IsEnabled = !isBusy && _sqmBaseline is not null;
    }

    private async Task<(DiagnosticInterface Probe, DiagnosticInterface Transfer)> ReadRoutesAsync(
        string target, string transferHost, CancellationToken token)
    {
        var snapshot = await Task.Run(_inventory.Capture, token);
        var resolver = new RouteGatewayResolver();
        var probe = await resolver.SelectAsync(target, snapshot, token);
        var transfer = await resolver.SelectAsync(transferHost, snapshot, token);
        var radios = await Task.Run(() => WindowsWifiInventory.Read().Radios, token);
        string? Bssid(string? id) => Guid.TryParse(id, out var guid)
            ? radios.FirstOrDefault(radio => radio.Connected && Guid.TryParse(radio.InterfaceId, out var wifi) && wifi == guid)?.Bssid
            : null;
        return (probe with { WifiBssid = Bssid(probe.AdapterId) }, transfer with { WifiBssid = Bssid(transfer.AdapterId) });
    }

    private void SaveSqmBaseline_Click(object sender, RoutedEventArgs e)
    {
        _sqmBaseline = _lastSqmRun;
        RepeatSqmButton.IsEnabled = _sqmBaseline is not null;
        SqmComparisonText.Text = Loc.T("Baseline saved. After changing SQM, repeat in the same direction with the same network and background traffic.");
    }

    private async void RepeatSqm_Click(object sender, RoutedEventArgs e)
    {
        if (_sqmBaseline is not { } baseline) return;
        if (MessageBox.Show(Window.GetWindow(this),
                Loc.T("Keep the same network, router uplink, Wi-Fi position and background traffic. Repeat the transfer now?"),
                Loc.T("Repeat under the same conditions"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        ThroughputEndpointText.Text = baseline.TransferUri.AbsoluteUri;
        LoadedLatencyTargetText.Text = baseline.LatencyAddress;
        ThroughputDirectionComboBox.SelectedItem = baseline.Result.Direction;
        ThroughputStreamsText.Text = baseline.Result.Load.Streams.ToString();
        ThroughputSecondsText.Text = baseline.Seconds.ToString();
        await RunThroughputAsync(baseline);
    }

    private void ShowSqmGuidance(LoadedLatencyResult result)
    {
        if (_lastSqmRun is null)
        {
            SqmGuidanceText.Text = Loc.T("Repeat on the same connection with a quiet baseline, a responsive latency target and a sustained transfer.");
            return;
        }

        var advice = RouterGuidance.For(result.Direction == TransferDirection.Download ? new(Download: result) : new(Upload: result))
            .FirstOrDefault();
        SqmGuidanceText.Text = advice is null
            ? Loc.T("Try the other direction if lag persists. Save this result if you want to test a router change.")
            : Loc.T("Check for Smart Queue Management on the router that handles the bottleneck. Save the baseline, record the old router settings and change one setting at a time.");
        SqmDetails.Visibility = advice is null ? Visibility.Collapsed : Visibility.Visible;
        if (advice is not null)
        {
            var limit = advice.Instructions.First(item =>
                item.UciPath is "sqm.@queue[0].download" or "sqm.@queue[0].upload").Value;
            SqmInstructionsText.Text = Loc.F($"On routers that offer CAKE, use {limit} as a starting limit for the measured direction.")
                + Environment.NewLine + Loc.T("With OpenWrt, select CAKE and piece_of_cake.qos on the WAN interface. Configure overhead for your access technology.")
                + Environment.NewLine + Loc.T("Repeat the test. If p95 under load stays high, lower the limit in small steps and check the throughput each time.");
        }
    }

    private void ShowSqmComparison(SqmRun baseline, SqmRun repeated)
    {
        if (_lastSqmRun is null || baseline.Route != repeated.Route || baseline.TransferRoute != repeated.TransferRoute)
        {
            SqmComparisonText.Text = Loc.T("Comparison unavailable. Both runs need usable samples, the same network route and a sustained transfer.");
            return;
        }

        var before = baseline.Result;
        var after = repeated.Result;
        var idleDelta = after.Idle.P95Ms - before.Idle.P95Ms;
        var loadedDelta = after.Loaded.P95Ms - before.Loaded.P95Ms;
        SqmComparisonText.Text = Loc.F($"P95 idle: {before.Idle.P95Ms:0.0} → {after.Idle.P95Ms:0.0} ms ({idleDelta:+0.0;-0.0;0.0} ms).")
            + Environment.NewLine + Loc.F($"P95 under load: {before.Loaded.P95Ms:0.0} → {after.Loaded.P95Ms:0.0} ms ({loadedDelta:+0.0;-0.0;0.0} ms).")
            + Environment.NewLine + Loc.F($"Throughput: {ThroughputResult.FormatRate(before.Load.BitsPerSecond)} → {ThroughputResult.FormatRate(after.Load.BitsPerSecond)}.")
            + Environment.NewLine + Loc.T("Repeat before keeping the change. Check whether loaded latency fell and whether the throughput trade-off is acceptable.");
    }

    /// <summary>
    /// Reads an online bufferbloat export and restates it as this app's own measurement, so a
    /// result measured from outside the machine drives the same recommendations as a local run.
    /// </summary>
    private void ImportBufferbloatReport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Import an online bufferbloat result"),
            Filter = Loc.T("Bufferbloat results (*.csv;*.json)|*.csv;*.json|All files (*.*)|*.*"),
            CheckFileExists = true
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            var report = BufferbloatReportImporter.Load(dialog.FileName);
            ImportedReport = report;
            LastDownload = report.Download ?? LastDownload;
            LastUpload = report.Upload ?? LastUpload;

            ShowImportedBufferbloat(report);
            ImportedReportRecommendButton.IsEnabled = true;
            SetStatus(Loc.F($"Imported a {report.SourceDisplay} result."));
            AppLog.Write("bufferbloat.imported",
                $"Source={report.Source}; Test={report.TestId}; Derived={report.DerivedGrade}; Reported={report.ReportedGrade}.");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
                                          or ArgumentException or JsonException or UnauthorizedAccessException)
        {
            ImportedBufferbloatText.Text = Loc.F($"Import refused: {exception.Message}");
            ImportedReportRecommendButton.IsEnabled = false;
            SetStatus(Loc.T("Bufferbloat import failed."));
            AppLog.Write("bufferbloat.import_failed", exception.Message);
        }
    }

    private void ShowImportedBufferbloat(ImportedBufferbloatReport report)
    {
        var lines = new List<string>
        {
            $"{report.SourceDisplay} · test {report.TestId} · captured {report.CapturedAt:yyyy-MM-dd HH:mm}"
                + (report.Provider is null ? string.Empty : $" · {report.Provider}")
        };

        foreach (var direction in new[] { report.Download, report.Upload })
        {
            if (direction is null) continue;
            lines.Add($"• {direction.Summary}");
        }

        // The two grades are shown together on purpose. They are computed differently — this app
        // takes the median increase, the sites quote a mean — so agreement is worth seeing, and a
        // disagreement is worth investigating rather than papering over.
        var derived = report.DerivedGrade is { } grade ? LoadedLatencyAnalyzer.Display(grade) : "not graded";
        lines.Add(report.ReportedGrade is { } reported
            ? $"• Grade: {derived} derived here from the file's own samples; the test itself reported {reported}."
            : $"• Grade: {derived}, derived here from the file's own samples.");

        lines.AddRange(report.Notes.Select(note => $"• {note}"));
        ImportedBufferbloatText.Text = string.Join(Environment.NewLine, lines);
        BufferbloatGradeText.Text = derived;
        ShowActivityMatrix(report.Download, report.Upload);
        BufferbloatSummaryText.Text =
            Loc.F($"Imported from {report.SourceDisplay}. Latency increase under load is graded on the Waveform scale; "
            + $"it describes queue growth in front of the slowest link, not link speed.");
    }

    private void ShowActivityMatrix(LoadedLatencyResult? download, LoadedLatencyResult? upload)
    {
        var rows = ActivityMatrix.Assess(download, upload).Select(row => row with { Activity = Loc.T(row.Activity) }).ToList();
        ActivityMatrixGrid.ItemsSource = rows;
        ActivityMatrixEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RecommendFromImport_Click(object sender, RoutedEventArgs e) =>
        RecommendationsRequested?.Invoke(this, EventArgs.Empty);
}
