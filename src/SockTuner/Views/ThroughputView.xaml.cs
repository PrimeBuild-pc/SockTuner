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
        ThroughputDirectionComboBox.ItemsSource = Enum.GetNames<TransferDirection>().Select(Loc.T).ToArray();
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

    private BufferbloatMeasurement _measurement = new();
    private ImportedBufferbloatReport? _lastImport;

    public LoadedLatencyResult? LastDownload => _measurement.Download;
    public LoadedLatencyResult? LastUpload => _measurement.Upload;
    public ImportedBufferbloatReport? ImportedReport => _measurement.Imported;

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

    /// <summary>Runs both directions using the destination and volume shown on Home.</summary>
    public async Task<bool> RunFullCheckAsync(string latencyTarget, CancellationToken token)
    {
        const int seconds = 10;
        using var cancelTransfer = token.Register(CancelActiveWork);
        token.ThrowIfCancellationRequested();
        var download = await RunThroughputAsync(new Uri(PublicDownloadUrl), latencyTarget, TransferDirection.Download,
            ThroughputProbe.MaximumStreams, seconds);
        token.ThrowIfCancellationRequested();
        var upload = await RunThroughputAsync(new Uri(PublicUploadUrl), latencyTarget, TransferDirection.Upload,
            ThroughputProbe.MaximumStreams, seconds);
        return download && upload;
    }

    internal const string PublicDownloadUrl = "https://speed.cloudflare.com/__down?bytes=99000000";
    internal const string PublicUploadUrl = "https://speed.cloudflare.com/__up";

    private async Task<bool> RunThroughputAsync(SqmRun? baseline = null)
    {
        if (!RunThroughputButton.IsEnabled) return false;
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

        if (ThroughputDirectionComboBox.SelectedIndex < 0)
        {
            SetStatus(Loc.T("Select a transfer direction."));
            return false;
        }
        var direction = (TransferDirection)ThroughputDirectionComboBox.SelectedIndex;

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var transferUri) || transferUri.Scheme is not ("http" or "https"))
        {
            SetStatus(Loc.T("Enter an HTTP or HTTPS throughput URL."));
            return false;
        }

        return await RunThroughputAsync(transferUri, latencyTarget, direction, streams, seconds, baseline);
    }

    private async Task<bool> RunThroughputAsync(Uri transferUri, string latencyTarget, TransferDirection direction,
        int streams, int seconds, SqmRun? baseline = null)
    {
        if (!RunThroughputButton.IsEnabled) return false;
        var endpoint = transferUri.OriginalString;
        var completed = false;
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
                _measurement = _measurement.With(result);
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

        if (ThroughputDirectionComboBox.SelectedIndex < 0)
        {
            SetStatus(Loc.T("Select a transfer direction."));
            return;
        }
        var direction = (TransferDirection)ThroughputDirectionComboBox.SelectedIndex;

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
        if (AppMessageBox.Show(Window.GetWindow(this),
                Loc.T("Keep the same network, router uplink, Wi-Fi position and background traffic. Repeat the transfer now?"),
                Loc.T("Repeat under the same conditions"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        ThroughputEndpointText.Text = baseline.TransferUri.AbsoluteUri;
        LoadedLatencyTargetText.Text = baseline.LatencyAddress;
        ThroughputDirectionComboBox.SelectedIndex = Array.IndexOf(Enum.GetValues<TransferDirection>(), baseline.Result.Direction);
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
            Title = Loc.T("Import an online test"),
            Filter = Loc.T("Bufferbloat results (*.csv;*.json)|*.csv;*.json|All files (*.*)|*.*"),
            CheckFileExists = true
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) == true) ImportReport(dialog.FileName);
    }

    internal void ImportReport(string path)
    {
        try
        {
            var report = BufferbloatReportImporter.Load(path);
            ImportComparisonText.Text = _lastImport is null ? string.Empty : DescribeImportComparison(_lastImport, report);
            _lastImport = report;
            _measurement = BufferbloatMeasurement.From(report);

            ShowImportedBufferbloat(report);
            ImportedReportRecommendButton.IsEnabled = true;
            SetStatus(Loc.F($"Imported a {Loc.T(report.SourceDisplay)} result."));
            AppLog.Write("bufferbloat.imported",
                $"Source={report.Source}; Test={report.TestId}; Derived={report.DerivedGrade}; Reported={report.ReportedGrade}.");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
                                          or ArgumentException or UnauthorizedAccessException)
        {
            // The card now talks about the refused file, so nothing may still be built from the import before it.
            if (_measurement.Imported is not null)
            {
                _measurement = new BufferbloatMeasurement();
                ShowActivityMatrix(null, null);
                BufferbloatGradeText.Text = "—";
                BufferbloatSummaryText.Text = Loc.T("How much ping grows while the line is full.");
            }

            ImportedResultGrid.Visibility = ImportedTimelinePanel.Visibility = Visibility.Collapsed;
            ImportComparisonText.Text = string.Empty;
            ImportedBufferbloatText.Text = Loc.F($"Import refused: {Loc.T(exception.Message)}");
            ImportedReportRecommendButton.IsEnabled = false;
            SetStatus(Loc.T("Bufferbloat import failed."));
            AppLog.Write("bufferbloat.import_failed", exception.Message);
        }
    }

    private void ShowImportedBufferbloat(ImportedBufferbloatReport report)
    {
        var missing = Loc.T("Not in report");
        string Milliseconds(double? value) => value is { } ms ? $"{ms:0.0} ms" : missing;
        ImportedResultGrid.ItemsSource = new[]
        {
            (Direction: TransferDirection.Download, Result: report.Download, Mbps: report.DownloadMbps, Site: report.ReportedDownloadGrade),
            (Direction: TransferDirection.Upload, Result: report.Upload, Mbps: report.UploadMbps, Site: report.ReportedUploadGrade)
        }.Select(item => new
        {
            Direction = Loc.T(item.Direction.ToString()),
            Idle = Milliseconds((report.Download ?? report.Upload)?.Idle.MedianMs),
            Loaded = Milliseconds(item.Result?.Loaded.MedianMs),
            Increase = item.Result?.LatencyIncreaseMs is { } increase ? $"{increase:+0.0;-0.0;0.0} ms" : missing,
            Speed = item.Mbps is { } mbps ? $"{mbps:0.0} Mbps" : missing,
            Lost = report.RecordsLoss && item.Result is { } result ? $"{result.Loaded.Lost} / {result.Loaded.Sent}" : missing,
            Grade = item.Result?.LatencyIncreaseMs is { } graded ? LoadedLatencyAnalyzer.Display(LoadedLatencyAnalyzer.Grade(graded)) : missing,
            SiteGrade = item.Site ?? missing
        }).ToArray();
        ImportedResultGrid.Visibility = Visibility.Visible;

        // The two grades are shown together on purpose. They are computed differently — this app
        // takes the median increase, the sites quote a mean — so agreement is worth seeing, and a
        // disagreement is worth investigating rather than papering over.
        var derived = report.DerivedGrade is { } grade ? LoadedLatencyAnalyzer.Display(grade) : "—";
        var lines = new List<string>
        {
            string.Join(" · ", new[] { Loc.T(report.SourceDisplay), $"{report.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm}", report.Provider, report.TestId }.OfType<string>()),
            Loc.F($"Overall grade: SockTuner {derived}, website {report.ReportedGrade ?? missing}."),
            Loc.T("SockTuner compares the median ping of each phase and grades the worst direction. The website uses its own calculation, so the two grades can differ.")
        };
        if (report.BidirectionalMedianMs is { } both)
        {
            lines.Add(Loc.F($"With download and upload together, ping is {both:0.0} ms. This is shown for reference and not graded."));
        }

        if (report.InvalidSamples > 0)
        {
            lines.Add(Loc.F($"{report.InvalidSamples} unreadable sample(s) were ignored. They are not counted as lost pings."));
        }

        if (report.Timeline is null) lines.Add(Loc.T("This file has no timestamps, so only the summary of each phase is shown."));
        ImportedBufferbloatText.Text = string.Join(Environment.NewLine, lines);
        ShowImportedTimeline(report.Timeline);
        BufferbloatGradeText.Text = derived;
        ShowActivityMatrix(report.Download, report.Upload);
        BufferbloatSummaryText.Text =
            Loc.F($"Imported from {Loc.T(report.SourceDisplay)}. Latency increase under load is graded on the Waveform scale; "
            + $"it describes queue growth in front of the slowest link, not link speed.");
    }

    internal static string PeakPing(IReadOnlyList<BufferbloatTimelinePoint> timeline)
    {
        var lost = timeline.Sum(point => point.Lost);
        return timeline.Max(point => point.RoundTripMs) is { } peak
            ? Loc.F($"Ping: up to {peak:0} ms, {lost} lost")
            : Loc.F($"Ping: no replies in this timeline, {lost} lost");
    }

    private void ShowImportedTimeline(IReadOnlyList<BufferbloatTimelinePoint>? timeline)
    {
        ImportedTimelinePanel.Visibility = timeline is null ? Visibility.Collapsed : Visibility.Visible;
        if (timeline is null) return;

        TimelineLatency.Values = timeline.Select(point => point.RoundTripMs).ToArray();
        TimelineDownload.Values = timeline.Select(point => point.DownloadMbps).ToArray();
        TimelineUpload.Values = timeline.Select(point => point.UploadMbps).ToArray();
        TimelineLatencyLabel.Text = PeakPing(timeline);
        TimelineDownloadLabel.Text = PeakRate(Loc.T("Download"), timeline.Max(point => point.DownloadMbps));
        TimelineUploadLabel.Text = PeakRate(Loc.T("Upload"), timeline.Max(point => point.UploadMbps));

        // One band per run of slices in the same phase, as wide as the time it lasted.
        TimelinePhases.ColumnDefinitions.Clear();
        TimelinePhases.Children.Clear();
        for (var start = 0; start < timeline.Count;)
        {
            var end = start;
            while (end < timeline.Count && PhaseName(timeline[end].Phase) == PhaseName(timeline[start].Phase)) end++;
            var name = PhaseName(timeline[start].Phase);
            var band = new Border
            {
                BorderThickness = new Thickness(1, 0, 0, 0),
                Padding = new Thickness(4, 0, 0, 0),
                ToolTip = $"{name} · {timeline[start].Elapsed.TotalSeconds:0.0}–{timeline[end - 1].Elapsed.TotalSeconds + 0.5:0.0} s",
                Child = new TextBlock { Text = name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis }
            };
            band.SetResourceReference(Border.BorderBrushProperty, "TextFillColorSecondaryBrush");
            Grid.SetColumn(band, TimelinePhases.ColumnDefinitions.Count);
            TimelinePhases.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(end - start, GridUnitType.Star) });
            TimelinePhases.Children.Add(band);
            start = end;
        }

        static string PeakRate(string direction, double? peak) => peak is { } mbps
            ? Loc.F($"{direction}: up to {mbps:0.0} Mbps")
            : Loc.F($"{direction}: no speed samples in this report");

        static string PhaseName(string? phase) => phase?.ToLowerInvariant() switch
        {
            "baseline" => Loc.T("Idle"),
            "downloadwarmup" or "uploadwarmup" => Loc.T("Warm-up"),
            "download" => Loc.T("Download"),
            "upload" => Loc.T("Upload"),
            "bidirectional" => Loc.T("Both"),
            "recovery" => Loc.T("Recovery"),
            _ => phase ?? "—"
        };
    }

    private static string DescribeImportComparison(ImportedBufferbloatReport previous, ImportedBufferbloatReport current)
    {
        if (ImportedBufferbloatReport.Pair(previous, current) is not var (before, after))
        {
            return Loc.T("No before/after comparison: import two different runs of the same website on the same connection.");
        }

        string Change(double? old, double? now, string unit) => old is { } from && now is { } to
            ? $"{from:0.0} → {to:0.0} {unit} ({to - from:+0.0;-0.0;0.0})"
            : Loc.T("Not in report");
        return string.Join(Environment.NewLine,
            Loc.F($"Compared with the test of {before.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm}:"),
            Loc.F($"Download: ping under load {Change(before.Download?.Loaded.MedianMs, after.Download?.Loaded.MedianMs, "ms")}, speed {Change(before.DownloadMbps, after.DownloadMbps, "Mbps")}."),
            Loc.F($"Upload: ping under load {Change(before.Upload?.Loaded.MedianMs, after.Upload?.Loaded.MedianMs, "ms")}, speed {Change(before.UploadMbps, after.UploadMbps, "Mbps")}."),
            Loc.T("The comparison is meaningful only on the same network, with the same device and no other traffic."));
    }

    private void ShowActivityMatrix(LoadedLatencyResult? download, LoadedLatencyResult? upload)
    {
        var rows = ActivityMatrix.Assess(download, upload).Select(row => row with { Activity = Loc.T(row.Activity) }).ToList();
        ActivityMatrixGrid.ItemsSource = rows;
        ActivityMatrixEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The addresses are fixed in the XAML, so nothing imported can reach the shell.</summary>
    private void OnlineTest_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            SetStatus(Loc.F($"Could not open the link: {exception.Message}"));
        }
    }

    private void RecommendFromImport_Click(object sender, RoutedEventArgs e)
    {
        // A local run since the import took its place; this button is about the import.
        if (_lastImport is { } report && ImportedReport is null)
        {
            _measurement = BufferbloatMeasurement.From(report);
            ShowImportedBufferbloat(report);
        }

        RecommendationsRequested?.Invoke(this, EventArgs.Empty);
    }
}
