using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;
using SockTuner.Views;

namespace SockTuner;

/// <summary>The continuous latency monitor.</summary>
public partial class MainWindow
{
    private async void StartMonitor_Click(object sender, RoutedEventArgs e)
    {
        var target = DiagnosticTargetText.Text.Trim();
        if (string.IsNullOrWhiteSpace(target)
            || !int.TryParse(MonitorDurationText.Text, out var durationSeconds) || durationSeconds is < 1 or > 3600
            || !int.TryParse(MonitorIntervalText.Text, out var intervalMilliseconds) || intervalMilliseconds is < 100 or > 60_000)
        {
            SetMonitorStatus(Loc.T("Enter a target, duration 1–3600 seconds, and interval 100–60000 ms."));
            return;
        }

        _monitorCancellation?.Dispose();
        _monitorCancellation = new CancellationTokenSource();
        MonitorStartButton.IsEnabled = false;
        MonitorStopButton.IsEnabled = true;
        MonitorEvidenceCheck.IsEnabled = false;
        _monitorSamples.Clear();
        var alarms = new ObservableCollection<string>();
        MonitorAlarmsList.ItemsSource = alarms;
        // Null unless asked for: without the checkbox the monitor only pings, as before.
        var recorder = MonitorEvidenceCheck.IsChecked == true ? new AlarmRecorder() : null;
        using var recording = CancellationTokenSource.CreateLinkedTokenSource(_monitorCancellation.Token);
        SetMonitorStatus(Loc.T("Monitoring…"));
        try
        {
            if (_snapshot is null)
            {
                _snapshot = await Task.Run(_inventory.Capture, _monitorCancellation.Token);
                ShowSnapshot(_snapshot);
            }
            var gateway = await _routeGatewayResolver.ResolveAsync(target, _snapshot, _monitorCancellation.Token);
            var resolvedTarget = IPAddress.TryParse(target, out _)
                ? target
                : (await Dns.GetHostAddressesAsync(target, _monitorCancellation.Token)).First().ToString();
            var targets = new List<MonitorTarget>
            {
                new("Reference", "1.1.1.1"),
                new("Game endpoint", resolvedTarget)
            };
            if (!string.IsNullOrWhiteSpace(gateway)) targets.Insert(0, new("Gateway", gateway));
            // Judged on a rolling window, not on single samples: one lost probe is not an outage,
            // and a user alerted on every one of them stops reading the alerts.
            var watchdog = new Watchdog(new WatchdogThresholds());
            if (recorder is not null)
            {
                var unavailable = await StartRecordingAsync(recorder, durationSeconds, recording.Token);
                if (unavailable is not null) alarms.Add(unavailable);
                SetMonitorStatus(Loc.T("Monitoring…"));
            }

            var progress = new Progress<MonitorSample>(sample =>
            {
                if (_monitorSamples.Count == MonitorMaximumSamples) _monitorSamples.RemoveAt(0);
                _monitorSamples.Add(sample);
                if (watchdog.Observe(sample) is { } alert)
                {
                    SetMonitorStatus(alert.Summary);
                    WriteLog(alert.Open ? "watchdog.opened" : "watchdog.closed", alert.ToString());
                    if (alert.Open && recorder is not null) _ = AddEvidenceAsync(recorder, alert, alarms);
                }
            });
            var report = await _monitor.RunAsync(
                targets,
                TimeSpan.FromSeconds(durationSeconds),
                TimeSpan.FromMilliseconds(intervalMilliseconds),
                TimeSpan.FromSeconds(1),
                MonitorMaximumSamples,
                progress,
                _monitorCancellation.Token);
            var window = report.SamplesTruncated ? Loc.F($"Newest {report.Samples.Count}/{report.TotalSampleCount} samples:") + " " : string.Empty;
            // A run that averages well can still have dropped out entirely for two seconds, which is
            // what a player actually feels. The episode list is the part worth reading.
            var stability = StabilityAnalyzer.Analyze(report);
            if (watchdog.Alerts.Count > 0)
            {
                WriteLog("watchdog.summary", $"{watchdog.Alerts.Count} alert(s); {watchdog.OpenAlerts.Count} still open at the end of the run.");
            }
            SetMonitorStatus(
                window
                + string.Join(" · ", report.Summaries.Select(summary => $"{Loc.T(summary.Label)}: {summary.Summary}"))
                + Environment.NewLine + stability.Verdict
                + Environment.NewLine + PlayabilityAnalyzer.Availability(stability)
                + (stability.Episodes.Count == 0
                    ? string.Empty
                    : Environment.NewLine + string.Join(Environment.NewLine, stability.Episodes.Select(episode => "• " + episode.Summary))));
            WriteLog("monitor.completed", $"Target={target}; Duration={report.Duration.TotalSeconds:0.0}s; Samples={report.Samples.Count}; Episodes={stability.Episodes.Count}.");
        }
        catch (OperationCanceledException)
        {
            SetMonitorStatus(Loc.F($"Stopped; {_monitorSamples.Count} visible sample(s) retained."));
            WriteLog("monitor.canceled", $"Target={target}; Samples={_monitorSamples.Count}.");
        }
        catch (Exception exception)
        {
            SetMonitorStatus(Loc.F($"Monitoring failed: {exception.Message}"));
            WriteLog("monitor.failed", exception.Message);
        }
        finally
        {
            recording.Cancel();
            MonitorEvidenceCheck.IsEnabled = true;
            MonitorStartButton.IsEnabled = true;
            MonitorStopButton.IsEnabled = false;
        }
    }

    /// <summary>
    /// Starts the adapter readings and the one elevated app-traffic capture that serves the whole run.
    /// Returns why apps will be missing from the evidence, or null once their totals are arriving.
    /// </summary>
    private async Task<string?> StartRecordingAsync(AlarmRecorder recorder, int durationSeconds, CancellationToken cancellationToken)
    {
        _ = ReadAdaptersAsync(recorder, cancellationToken);
        SetMonitorStatus(Loc.T("Waiting for administrator approval…"));

        var ready = new TaskCompletionSource<string?>();
        var traffic = (IProgress<HostActionResponse>)new Progress<HostActionResponse>(response =>
        {
            if (response.Success) recorder.AddTraffic(DateTimeOffset.Now, response.Apps ?? [], response.LostEvents);
            else WriteLog("monitor.traffic", response.Error ?? "The network trace failed.");
            ready.TrySetResult(response.Success ? null : Loc.F($"App traffic cannot be recorded: {response.Error}"));
        });
        _ = Task.Run(async () =>
        {
            try
            {
                // Longer than the monitor, which also waits out its last probe; Stop closes the pipe first.
                await new HostActionClient().StreamAsync(
                    new HostActionRequest(Guid.NewGuid(), HostActionKind.MonitorAppTraffic, durationSeconds + 60),
                    traffic.Report, cancellationToken);
                ready.TrySetResult(Loc.T("App traffic was not recorded."));
            }
            catch (ElevatedWorkerDeclinedException)
            {
                ready.TrySetResult(Loc.T("Administrator rights were declined; alarms will not list apps."));
            }
            catch (OperationCanceledException)
            {
                ready.TrySetResult(null);
            }
            catch (Exception exception) when (exception is TimeoutException or IOException
                or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
            {
                ready.TrySetResult(Loc.F($"App traffic cannot be recorded: {exception.Message}"));
            }
        }, CancellationToken.None);

        return await ready.Task.WaitAsync(cancellationToken);
    }

    private async Task ReadAdaptersAsync(AlarmRecorder recorder, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                recorder.AddReading(DateTimeOffset.Now, await Task.Run(_inventory.CaptureCounters, cancellationToken));
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
        }
        catch (System.Net.NetworkInformation.NetworkInformationException exception)
        {
            WriteLog("monitor.counters", exception.Message);
        }
    }

    private static async Task AddEvidenceAsync(AlarmRecorder recorder, WatchdogAlert alert, ObservableCollection<string> alarms)
    {
        // The trace delivers its events with a second or so of delay.
        await Task.Delay(TimeSpan.FromSeconds(2));
        var evidence = recorder.Around(alert.StartedAt.AddSeconds(-2), DateTimeOffset.Now);
        // App names stay on screen only: they are never written to the log on disk.
        alarms.Add(evidence.Describe(alert.Summary));
    }

    private void SetMonitorStatus(string value)
    {
        MonitorStatusText.Text = value;
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(MonitorStatusText)
            ?? new System.Windows.Automation.Peers.FrameworkElementAutomationPeer(MonitorStatusText);
        peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }

    private void StopMonitor_Click(object sender, RoutedEventArgs e) => _monitorCancellation?.Cancel();
}
