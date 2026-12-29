using System.Diagnostics;
using System.IO;
using System.Management;
using System.Windows;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;
using SockTuner.Views;

namespace SockTuner;

public partial class MainWindow
{
    private const string OnOffReference = "1.1.1.1";
    private readonly OnOffTestStore _onOffStore = new();
    private CancellationTokenSource? _onOffCancellation;

    private async void OnOffTest_Click(object sender, RoutedEventArgs e)
    {
        if (_onOffCancellation is { } running)
        {
            running.Cancel();
            return;
        }

        await RunOnOffAsync();
    }

    /// <summary>The whole comparison, from consent to report. Null when nothing was measured.</summary>
    private async Task<(IReadOnlyList<OnOffResult> Results, IReadOnlyList<OnOffCandidate> Candidates)?> RunOnOffAsync()
    {
        if (!await RestorePendingTestAsync() || _snapshot is not { } snapshot) return null;
        using var cancellation = new CancellationTokenSource();
        try
        {
            var route = await _routeGatewayResolver.SelectAsync(OnOffReference, snapshot, cancellation.Token);
            var adapter = snapshot.Adapters.FirstOrDefault(item => item.Id == route.AdapterId);
            var candidates = Guid.TryParse(route.AdapterId, out var interfaceId) && route.Gateway is not null
                ? OnOffComparison.Candidates(snapshot.AdapterCapabilities ?? [], interfaceId)
                : [];
            if (adapter is null || candidates.Count == 0)
            {
                ShowOnOffStatus(Loc.T("No setting on the adapter in use can be tested."));
                return null;
            }

            if (AppMessageBox.Show(
                    Loc.T("SockTuner will switch one network setting at a time off and on and measure each side three times. The adapter drops for a few seconds at every switch, for several minutes in total, and Windows asks for administrator permission once. Only changes whose improvement repeats are kept. Continue?"),
                    Loc.T("Test settings on and off"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes) return null;
            if (!WriteConsentDialog.Ensure(out var problem))
            {
                if (problem is not null) ShowOnOffStatus(problem);
                return null;
            }

            SetOnOffRunning(cancellation);
            var gateway = route.Gateway!;
            await using var session = new ElevatedWorkerClient.ElevatedWorkerSession();
            var results = await CreateOnOffComparison(session, token => MeasureOnOffAsync(gateway, token)).RunAsync(
                candidates, adapter.Driver?.Version ?? string.Empty,
                (candidate, round) => ShowOnOffStatus(Loc.F($"Testing {candidate.Capability.DisplayName}, round {round} of 3…")),
                cancellation.Token);

            var lines = results.Select(result =>
                $"{candidates.First(item => item.Capability.Keyword == result.Keyword).Capability.DisplayName}: "
                + Loc.T(result.Kept ? "Measured improvement: the change was kept."
                    : "No repeatable improvement: the original value was restored.")).ToList();
            var uncatalogued = AdapterVerificationCatalog.For(adapter) == AdapterVerification.Unverified;
            if (uncatalogued)
                lines.Add(Loc.T("This adapter is not in the catalogue. Save a compatibility report so its driver can be added."));
            ShowOnOffStatus(Loc.T("Test finished."), string.Join(Environment.NewLine, lines));
            WriteLog("onoff.completed", $"Settings={results.Count}; Kept={results.Count(result => result.Kept)}.");
            await RefreshInventoryAsync();
            if (uncatalogued) Preferences.CreateCompatibilityReport();
            return (results, candidates);
        }
        catch (OperationCanceledException)
        {
            ShowOnOffStatus(Loc.T("The test was stopped."));
        }
        catch (Exception exception) when (IsOnOffFailure(exception))
        {
            ShowOnOffStatus(Loc.F($"The test stopped: {exception.Message}"));
            WriteLog("onoff.failed", exception.Message);
        }
        finally
        {
            SetOnOffRunning(null);
        }

        return null;
    }

    /// <summary>False when a setting is still waiting to be restored, so nothing new may start.</summary>
    private async Task<bool> RestorePendingTestAsync()
    {
        try
        {
            if (_onOffStore.LoadJournal() is null) return true;
            if (AppMessageBox.Show(
                    Loc.T("An interrupted test left a setting changed. Restore it now? The adapter drops for a few seconds."),
                    Loc.T("Test settings on and off"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return false;

            await using var session = new ElevatedWorkerClient.ElevatedWorkerSession();
            var outcome = await CreateOnOffComparison(session, _ => throw new InvalidOperationException())
                .RecoverAsync(CancellationToken.None);
            ShowOnOffStatus(Loc.T(outcome == OnOffRestore.Postponed
                ? "The setting will be restored after the game closes."
                : "The setting left over from the interrupted test was restored."));
            return outcome != OnOffRestore.Postponed;
        }
        catch (Exception exception) when (IsOnOffFailure(exception))
        {
            ShowOnOffStatus(Loc.F($"The test stopped: {exception.Message}"));
            WriteLog("onoff.restore_failed", exception.Message);
            return false;
        }
    }

    private OnOffComparison CreateOnOffComparison(
        ElevatedWorkerClient.ElevatedWorkerSession session, Func<CancellationToken, Task<OnOffSample>> measure) =>
        new(session.ExecuteAsync, new CimAdapterSettingStore(), SettingSpecifications.Live(), measure,
            RunningListedGame, _onOffStore);

    private static string? RunningListedGame() => GameCatalog.Detect(Process.GetProcesses().Select(process =>
    {
        using (process) return (process.Id, process.ProcessName);
    }).ToArray())?.Game.Name;

    // The adapter has just restarted: wait for the router to answer before measuring.
    private static async Task<OnOffSample> MeasureOnOffAsync(string gateway, CancellationToken cancellationToken)
    {
        var settle = new DiagnosticProfile("on-off-settle", "Settle", 1, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if ((await NetworkDiagnosticService.ProbeAsync("Gateway", gateway, settle, cancellationToken)).Received > 0) break;
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        var profile = new DiagnosticProfile("on-off", "On/off test", 100, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1));
        var samples = await Task.WhenAll(
            NetworkDiagnosticService.ProbeAsync("Gateway", gateway, profile, cancellationToken),
            NetworkDiagnosticService.ProbeAsync("Reference", OnOffReference, profile, cancellationToken));
        return new(samples[0], samples[1]);
    }

    private static bool IsOnOffFailure(Exception exception) => exception is InvalidOperationException or IOException
        or TimeoutException or UnauthorizedAccessException or ManagementException or KeyNotFoundException
        or ArgumentException or ElevatedWorkerDeclinedException;

    private void SetOnOffRunning(CancellationTokenSource? cancellation)
    {
        _onOffCancellation = cancellation;
        _verificationRunning = cancellation is not null;
        OnOffTestButton.Content = Loc.T(cancellation is null ? "Test settings on and off" : "Stop test");
        MatchCompareButton.Content = Loc.T(cancellation is null ? "Test the settings and apply" : "Stop test");
        UpdateMeasurementWriteGuards();
    }

    private void ShowOnOffStatus(string headline, string? detail = null)
    {
        VerificationHeadlineText.Text = headline;
        VerificationDetailText.Text = detail ?? string.Empty;
        MatchCompareText.Text = detail is null ? headline : headline + Environment.NewLine + detail;
    }
}
