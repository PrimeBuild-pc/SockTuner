using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Windows;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;

namespace SockTuner;

public sealed record MatchLine(string Headline, string Certainty, string Evidence, string? Next);

public sealed record MatchSection(string Title, IReadOnlyList<MatchLine> Lines);

/// <summary>Games › Match: start once, play, get one notification and one screen of measured results.</summary>
public partial class MainWindow
{
    private CancellationTokenSource? _match;
    private MatchRecord? _matchShown;
    private IReadOnlyList<MatchRecord> _matchHistory = [];
    private MatchRecord? _keptToUndo;
    private bool _matchResultPending;
    private Guid? _matchAdapterId;

    private void ConnectMatchPage()
    {
        if (_tray is not null) _tray.BalloonTipClicked += (_, _) => { if (_matchResultPending) ShowFromTray(); };
        try
        {
            _matchHistory = MatchStore.Load();
            if (_matchHistory.MaxBy(record => record.Started) is { } latest) ShowMatch(latest);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            WriteLog("match.load_failed", exception.Message);
        }
    }

    private async void StartMatch_Click(object sender, RoutedEventArgs e)
    {
        if (_match is { } active)
        {
            active.Cancel();
            return;
        }

        if (SelectedGame is not { } game) return;
        using var stop = new CancellationTokenSource();
        _match = stop;
        MatchButton.Content = Loc.T("Stop measurement");
        try
        {
            var sources = new MatchModeSources(
                () => RunningGameNamed(game),
                FindMatchAsync,
                RecordMatchAsync,
                Task.Delay);
            HideToTray();
            var evidence = await MatchMode.RunAsync(sources, (phase, target) => ShowMatchPhase(game, phase, target), stop.Token);
            if (evidence is null || _quitRequested)
            {
                MatchStatusText.Text = Loc.T("The measurement was stopped before a match was found.");
                return;
            }

            FinishMatch(evidence);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException
            or UnauthorizedAccessException or ArgumentException or System.Net.Sockets.SocketException)
        {
            MatchStatusText.Text = Loc.F($"The measurement stopped: {exception.Message}");
            WriteLog("match.failed", exception.Message);
        }
        finally
        {
            _match = null;
            MatchButton.Content = Loc.T("Start measurement");
            if (_tray is not null) _tray.Text = "SockTuner";
        }
    }

    private static RunningGame? RunningGameNamed(GameTitle game) => GameCatalog.Detect(Process.GetProcesses().Select(process =>
    {
        using (process) return (process.Id, process.ProcessName);
    }).ToArray(), [game]);

    private void ShowMatchPhase(GameTitle game, MatchPhase phase, MatchTarget? target)
    {
        MatchStatusText.Text = phase switch
        {
            MatchPhase.WaitingForGame => Loc.F($"Waiting for {game.Name} to start."),
            MatchPhase.WaitingForMatch => Loc.F($"{game.Name} is running. Waiting for a match."),
            _ => Loc.F($"Recording the match on {target!.Server}. Close the game to see the result.")
        };
        if (_tray is null) return;
        var tip = $"SockTuner · {MatchStatusText.Text}";
        _tray.Text = tip.Length > 127 ? tip[..127] : tip;
    }

    /// <summary>The game's server, when a match is on: its TCP connection for TCP games, else its steady UDP flow.</summary>
    private async Task<MatchTarget?> FindMatchAsync(RunningGame running, CancellationToken cancellationToken)
    {
        var (game, processId) = (running.Game, running.ProcessId);
        IPAddress? server = null;
        int? serverPort = null;
        if (game.Protocol != "UDP")
        {
            var inventory = await Task.Run(WindowsProcessConnectionInventory.Read, cancellationToken);
            server = inventory.Connections
                .Where(connection => connection.ProcessId == processId && connection.State == TcpConnectionState.Established
                    && game.IsServerPort(connection.RemotePort))
                .Select(connection => IPAddress.TryParse(connection.RemoteAddress, out var address) ? address : null)
                .FirstOrDefault(address => address is not null && !GeoIpDatabase.IsPrivate(address));
        }

        if (server is null)
        {
            var response = await new HostActionClient().ExecuteAsync(new HostActionRequest(Guid.NewGuid(),
                HostActionKind.CaptureGameFlows, 15, processId.ToString(CultureInfo.InvariantCulture)), cancellationToken);
            if (!response.Success) throw new InvalidOperationException(response.Error);
            if (GameFlowClassifier.Best(response.Flows ?? [], game) is not { } best) return null;
            server = IPAddress.Parse(best.Flow.RemoteAddress);
            serverPort = best.Flow.RemotePort;
            WriteLog("match.flow", $"{game.Id}: port {serverPort}, {best.PacketsPerSecond:0} packets/s.");
        }

        if (_snapshot is not { } snapshot) return null;
        var route = await _routeGatewayResolver.SelectAsync(server.ToString(), snapshot, cancellationToken);
        return new(game, processId, game.Name, server.ToString(), route.Gateway, WifiEventMonitor.RoutesOverWifi(server), serverPort);
    }

    private async Task<MatchEvidence> RecordMatchAsync(MatchTarget target, CancellationToken matchEnded)
    {
        var interfaceId = _snapshot is { } snapshot
            ? (await _routeGatewayResolver.SelectAsync(target.Server, snapshot, matchEnded)).AdapterId
            : null;
        _matchAdapterId = Guid.TryParse(interfaceId, out var adapter) ? adapter : null;
        var sources = new MatchSources
        {
            Trace = MatchRecorder.ElevatedTrace(target),
            Signal = !target.OverWifi || interfaceId is null ? null : () => WindowsWifiInventory.ReadConnectionSample(interfaceId).RssiDbm
        };
        return await new MatchRecorder(sources).RecordAsync(target, matchEnded);
    }

    private void FinishMatch(MatchEvidence evidence)
    {
        var history = MatchStore.Load();
        var analysis = MatchAnalyzer.Analyze(evidence);
        var record = MatchRecord.From(evidence, analysis) with { AdapterId = _matchAdapterId };
        record = record with { Analysis = analysis with { Conclusions = MatchAnalyzer.AcrossMatches(record, history) } };
        try
        {
            _matchHistory = MatchStore.Add(record);
            MatchStore.SaveSamples(record.Id, evidence);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _matchHistory = [record, .. history];
            WriteLog("match.save_failed", exception.Message);
        }

        ShowMatch(record);
        if (evidence.TraceError is { } error) MatchCompareText.Text = Loc.F($"Other programs and the game's packets were not watched: {error}");
        MatchStatusText.Text = Loc.T("Measurement finished.");
        WriteLog("match.completed", $"Minutes={record.Duration.TotalMinutes:0}; Conclusions={record.Analysis.Conclusions.Count}.");

        _matchResultPending = true;
        _tray?.ShowBalloonTip(10000, Loc.T("Your match result is ready"), record.Analysis.Conclusions[0].Headline,
            System.Windows.Forms.ToolTipIcon.Info);
        if (IsVisible) ShowPendingMatchResult();
    }

    /// <summary>The next time the window is opened it lands on the result.</summary>
    private void ShowPendingMatchResult()
    {
        if (!_matchResultPending) return;
        _matchResultPending = false;
        SelectTab(Sections.GamesMatch);
    }

    /// <summary>Not yet compared, and the adapter the match went through has a setting to compare.</summary>
    private bool CanTest(MatchRecord record) => record.Kept is null
        && (record.AdapterId is not { } adapter || _snapshot?.AdapterCapabilities is not { } capabilities
            || OnOffComparison.Candidates(capabilities, adapter).Count > 0);

    private void ShowMatch(MatchRecord record)
    {
        _matchShown = record;
        MatchResultCard.Visibility = Visibility.Visible;
        MatchSummaryText.Text = Loc.F($"{record.GameName}, {record.Started.LocalDateTime:g}, {record.Duration.TotalMinutes:0} min recorded.");
        var canTest = CanTest(record);
        MatchSections.ItemsSource = record.Analysis.Conclusions
            .GroupBy(conclusion => MatchMode.Classify(conclusion, canTest))
            .OrderBy(group => group.Key)
            .Select(group => new MatchSection(OutcomeTitle(group.Key), group
                .Select(conclusion => new MatchLine(conclusion.Headline, conclusion.CertaintyDisplay, conclusion.Evidence,
                    conclusion.WouldSettle is { } next ? Loc.F($"What would settle it: {next}") : null))
                .ToArray()))
            .ToArray();
        MatchCompareButton.Visibility = record.Analysis.Conclusions.Any(conclusion =>
            MatchMode.Classify(conclusion, canTest) == MatchOutcome.ICanFix) ? Visibility.Visible : Visibility.Collapsed;
        MatchCompareText.Text = string.Empty;
        ShowMatchFollowUp(record);
    }

    private static string OutcomeTitle(MatchOutcome outcome) => outcome switch
    {
        MatchOutcome.ICanFix => Loc.T("I can fix this"),
        MatchOutcome.YouChange => Loc.T("You change this, only if your equipment allows it"),
        MatchOutcome.NotYourSide => Loc.T("Not on your side"),
        MatchOutcome.NothingToChange => Loc.T("Nothing to change"),
        _ => Loc.T("Not known yet")
    };

    private void ShowMatchFollowUp(MatchRecord record)
    {
        var lines = new List<string>();
        _keptToUndo = null;
        if (record.Kept is { Count: > 0 } kept)
        {
            _keptToUndo = record;
            lines.Add(Loc.F($"Kept after the on/off test: {string.Join(", ", kept.Select(change => change.Name))}."));
            if (record.Analysis.Recoverable.ComparisonMs is > 0 and var removed)
                lines.Add(Loc.F($"The test removed {removed:0.#} ms of median delay."));
        }
        else if (MatchMode.FollowUp(record, _matchHistory) is { } follow)
        {
            var (before, now) = (follow.Before * 10, follow.Now * 10);
            var figures = Loc.F($"Troubled seconds per 10 minutes on your link: {before:0.#} before, {now:0.#} in this match.");
            var names = string.Join(", ", follow.Changed.Kept!.Select(change => change.Name));
            lines.Add(follow.Verdict switch
            {
                KeptVerdict.Confirmed => Loc.F($"The change to {names} is confirmed by this match."),
                KeptVerdict.SuggestUndo => Loc.F($"The change to {names} did not help in this match: consider undoing it."),
                _ => Loc.F($"The change to {names} is not confirmed yet: more matches are needed.")
            });
            lines.Add(figures);
            if (follow.Verdict == KeptVerdict.SuggestUndo) _keptToUndo = follow.Changed;
        }

        MatchFollowUpText.Text = string.Join(Environment.NewLine, lines);
        MatchFollowUpText.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MatchUndoButton.Visibility = _keptToUndo is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void MatchCompare_Click(object sender, RoutedEventArgs e)
    {
        if (_onOffCancellation is { } running)
        {
            running.Cancel();
            return;
        }

        if (_matchShown is not { } record || await RunOnOffAsync() is not var (results, candidates)) return;
        var kept = results.Where(result => result.Kept).Select(result =>
        {
            var capability = candidates.First(item => item.Capability.Keyword == result.Keyword).Capability;
            return new KeptChange(result.AdapterId, capability.SettingId, capability.CurrentValue ?? string.Empty,
                result.TestedValue, capability.DisplayName);
        }).ToArray();
        var summary = MatchCompareText.Text;
        var updated = record with
        {
            Kept = kept,
            Analysis = record.Analysis with
            {
                Recoverable = record.Analysis.Recoverable with { ComparisonMs = MatchMode.RemovedMs(results) }
            }
        };
        SaveMatch(updated);
        MatchCompareText.Text = summary;
    }

    private void SaveMatch(MatchRecord record)
    {
        try
        {
            _matchHistory = MatchStore.Add(record);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WriteLog("match.save_failed", exception.Message);
        }

        // Undoing an earlier match's change keeps the later match on screen.
        ShowMatch(_matchShown is { } shown && shown.Id != record.Id ? shown : record);
    }

    private async void MatchUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_keptToUndo is not { Kept: { } kept } record) return;
        if (RunningListedGame() is { } game)
        {
            MatchCompareText.Text = Loc.F($"Close {game} first: nothing is changed while a game runs.");
            return;
        }

        var remaining = kept.ToList();
        foreach (var change in kept.Reverse())
        {
            var entry = TuningPlan.LatestReversibleApply(item => item.Changes.Any(audited =>
                audited.SettingId == change.SettingId && audited.After.Value == change.Tested
                && Guid.TryParse(audited.TargetId, out var target) && target == change.AdapterId));
            // No entry left means it was already put back from History.
            if (entry is not null && !await TuningPlan.RollbackAsync(entry, refreshPlan: false)) break;
            remaining.Remove(change);
        }

        // An empty list keeps the match marked as tested, so the same test is not offered again for it.
        SaveMatch(record with { Kept = remaining });
        if (remaining.Count == 0) MatchCompareText.Text = Loc.T("The change was undone.");
        await RefreshInventoryAsync();
    }
}
