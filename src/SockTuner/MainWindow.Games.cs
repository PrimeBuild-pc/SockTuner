using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;
using SockTuner.Views.Controls;

namespace SockTuner;

/// <summary>Games › Play: the running game, its server on a map, a verdict against its tick rate, sessions.</summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _gameWatch = new() { Interval = TimeSpan.FromSeconds(5) };
    private RunningGame? _runningGame;
    private int? _serverProcessId;
    private IPEndPoint? _gameServer;
    private string? _gameRegion;
    private MapMarker? _serverMarker;
    private (double Latitude, double Longitude, bool Estimated)? _myLocation;
    private CancellationTokenSource? _gameSession;
    private bool _gameBusy;

    private GameTitle? SelectedGame => GamePicker.SelectedItem as GameTitle;

    /// <summary>Called once from the constructor.</summary>
    private void ConnectGamesPage()
    {
        GamePicker.ItemsSource = GameCatalog.All;
        GamePicker.SelectedItem = GameCatalog.Get(_preferences.GameId) ?? GameCatalog.All[0];
        // Installed games' own icons, read in the background; the tiles show initials until then.
        Task.Run(() => GameIcons.Load(GameCatalog.All))
            .ContinueWith(_ => GamePicker.Items.Refresh(), TaskScheduler.FromCurrentSynchronizationContext());
        if (_preferences is { MyLatitude: { } latitude, MyLongitude: { } longitude })
            _myLocation = (latitude, longitude, false);
        ShowGameSessions(GameSessionStore.Load());
        ShowGameFlows();
        _gameWatch.Tick += (_, _) => WatchRunningGame();
        _gameWatch.Start();
        WatchRunningGame();
        UpdateGameMap();
    }

    private void GamePicker_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SelectedGame is not { } game) return;
        if (_preferences.GameId != game.Id) _preferences = AppPreferences.Update(preferences => preferences with { GameId = game.Id });
        GameDetailsText.Text = string.Join(Environment.NewLine, new[]
        {
            Loc.F($"Server tick rate: {game.Profile.TickRateHz:0.#} Hz ({Loc.T(game.Profile.SourceDisplay)})."),
            Loc.F($"Protocol: {game.Protocol}. Server ports: {string.Join(", ", game.Ports)}."),
            Loc.T(game.RegionSelection),
            Loc.T(game.Notes)
        });
        SteamRelayButton.Visibility = game.UsesSteamRelay ? Visibility.Visible : Visibility.Collapsed;
        if (_gameSession is null) ClearGameServer();
        ShowGameFlows();
        WatchRunningGame();
        RefreshRegionFilter();
    }

    /// <summary>Which catalogue title is running; ends a recorded session when its game closes.</summary>
    private void WatchRunningGame()
    {
        RunningGame? running;
        (int Id, string ProcessName)[] processes;
        try
        {
            processes = Process.GetProcesses().Select(process =>
            {
                using (process) return (process.Id, process.ProcessName);
            }).ToArray();
            running = GameCatalog.Detect(processes);
        }
        catch (InvalidOperationException) { return; }

        if (_gameSession is not null && (running is null || running.ProcessId != _runningGame?.ProcessId))
            _gameSession.Cancel();

        // Opt-in: when a filtered game closes, its block goes with it (one administrator prompt).
        if (_runningGame is { } closed && running?.ProcessId != closed.ProcessId
            && GeoFilterStore.Load(closed.Game.Id).TurnOffWhenGameCloses
            && FirewallRuleStore.ExistingRuleNames().Contains(FirewallRuleSpecification.NameFor(closed.Game.Id)))
            _ = TurnOffRegionFilterAsync();
        _runningGame = running;
        if (!_gameBusy && _serverProcessId is { } measured && running?.ProcessId != measured)
            ClearGameServer();
        // Ask for elevation once when the capped process closes. The journal keeps a declined restore available.
        if (!_updatesLimitBusy && _updatesLimitProcessId is { } capped && !processes.Any(process => process.Id == capped))
        {
            _updatesLimitProcessId = null;
            _ = RestoreUpdatesLimitAsync(confirm: false);
        }
        if (running is not null && GameIcons.Remember(running.Game, running.ProcessId)) GamePicker.Items.Refresh();
        if (running is not null && _gameSession is null && !_gameBusy && SelectedGame?.Id != running.Game.Id)
            GamePicker.SelectedItem = running.Game;
        GameRunningText.Text = running is null
            ? Loc.T("No game from the list is running.")
            : Loc.F($"Running now: {running.Game.Name}");
    }

    private RunningGame? RunningSelectedGame() =>
        _runningGame is { } running && running.Game.Id == SelectedGame?.Id ? running : null;

    /// <summary>The primary action: the game's own TCP connections first, since they need no rights.</summary>
    private async void FindGameServer_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game || _gameBusy) return;
        if (RunningSelectedGame() is not { } running)
        {
            GameStatusText.Text = Loc.F($"Start {game.Name} and join a match first.");
            return;
        }

        ClearGameServer();
        SetGameBusy(true);
        try
        {
            var inventory = await Task.Run(WindowsProcessConnectionInventory.Read);
            var server = inventory.Connections
                .Where(connection => connection.ProcessId == running.ProcessId && connection.State == TcpConnectionState.Established
                    && game.IsServerPort(connection.RemotePort) && IPAddress.TryParse(connection.RemoteAddress, out var address)
                    && !GeoIpDatabase.IsPrivate(address))
                .Select(connection => new IPEndPoint(IPAddress.Parse(connection.RemoteAddress), connection.RemotePort))
                .FirstOrDefault();
            if (server is null)
            {
                GameStatusText.Text = game.Protocol == "UDP"
                    ? Loc.F($"{game.Name} talks to its match server over UDP. Use “Search UDP traffic” to find it.")
                    : Loc.T("No match server connection found. Join a match and try again.");
                return;
            }

            await UseGameServerAsync(game, running.ProcessId, server);
        }
        finally { SetGameBusy(false); }
    }

    private async void CaptureGameFlows_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game || _gameBusy) return;
        if (RunningSelectedGame() is not { } running)
        {
            GameStatusText.Text = Loc.F($"Start {game.Name} and join a match first.");
            return;
        }

        ClearGameServer();
        SetGameBusy(true);
        GameStatusText.Text = Loc.T("Reading the game's UDP traffic for 15 seconds. Keep playing…");
        try
        {
            var response = await new HostActionClient().ExecuteAsync(new HostActionRequest(Guid.NewGuid(),
                HostActionKind.CaptureGameFlows, 15, running.ProcessId.ToString(CultureInfo.InvariantCulture)), CancellationToken.None);
            if (!response.Success)
            {
                GameStatusText.Text = Loc.F($"The UDP search failed: {response.Error}");
                return;
            }

            var lostWarning = response.LostEvents > 0
                ? " " + Loc.F($"Windows dropped {response.LostEvents} trace events during the measurement, so the real figures may be higher.")
                : "";
            var flows = response.Flows ?? [];
            var match = GameFlowClassifier.Best(flows, game);
            // The table is worth showing even when none of the flows looked like a match.
            if (flows.Count > 0)
            {
                GameFlowsTitle.Text = Loc.T("UDP traffic of the game during the search");
                GameFlowsGrid.ItemsSource = GameFlowClassifier.Rows(flows, match);
                GameFlowsPanel.Visibility = Visibility.Visible;
            }
            if (match is not { } best)
            {
                GameStatusText.Text = Loc.T("No steady two-way UDP flow found. Are you in a match, not a menu?") + lostWarning;
                return;
            }

            WriteLog("games.udp_flow", $"{game.Id}: {best.Endpoint}, {best.PacketsPerSecond:0} packets/s, regularity {best.Regularity:0.00}");
            if (RunningSelectedGame()?.ProcessId == running.ProcessId) ShowArrivals(best.Flow, game.Profile, response.LostEvents);
            await UseGameServerAsync(game, running.ProcessId, new IPEndPoint(IPAddress.Parse(best.Flow.RemoteAddress), best.Flow.RemotePort));
            GameStatusText.Text += lostWarning;
            SaveGameFlow(game, best, _serverProcessId == running.ProcessId ? _gameRegion : null, response.LostEvents);
        }
        catch (ElevatedWorkerDeclinedException)
        {
            GameStatusText.Text = Loc.T("Administrator rights were declined; nothing was read.");
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or InvalidDataException or InvalidOperationException)
        {
            GameStatusText.Text = Loc.F($"The UDP search failed: {exception.Message}");
            WriteLog("games.udp_failed", exception.Message);
        }
        finally { SetGameBusy(false); }
    }

    private void ShowArrivals(UdpFlowSample flow, GameProfile profile, int lostEvents)
    {
        GameArrivalsText.Text = GameFlowClassifier.Irregularity(flow.ArrivalOffsetsMs, lostEvents) is { } arrivals
            ? Loc.F($"Irregularity of packet arrivals over {arrivals.WindowSeconds:0} s: median gap {arrivals.MedianMs:0.#} ms, 99th percentile {arrivals.P99Ms:0.#} ms, longest {arrivals.LongestMs:0} ms, {arrivals.Stalls} gaps over 3× the median and 50 ms. It includes how often the server sends, so it is not pure network jitter.")
            : lostEvents > 0
                ? Loc.T("Packet arrival irregularity is not shown: Windows dropped trace events during the measurement.")
                : Loc.T("Packet arrival irregularity is not shown: too few packets arrived to measure it.");
        GameArrivalsText.Visibility = Visibility.Visible;
        ShowTimeline(GameTimelinePanel, GameTimelineText, GameTimelineChart,
            GameFlowClassifier.WorstGapPerSecond(flow.ArrivalOffsetsMs, lostEvents));

        if (GameFlowClassifier.Grade(flow.ArrivalOffsetsMs, profile, lostEvents) is not { } grade) return;
        GameFlowGradeText.Text = Loc.F($"Server updates at {profile.TickRateHz:0.#} Hz: {Loc.T(PlayabilityVerdict.Display(grade.Grade))}. The 99th percentile gap is {grade.ExcessMs:0.#} ms over the median (good up to {profile.GoodJitterMs:0.#} ms, playable up to {profile.PlayableJitterMs:0.#} ms); {grade.LatePercent:0.#}% of updates arrived more than one tick late. It includes how often the server sends, so it is not pure network jitter.");
        GameFlowGradeText.Visibility = Visibility.Visible;
    }

    /// <summary>A capture made elsewhere (a console, another PC), judged like a live search. Reading it needs no rights.</summary>
    private async void OpenGameCapture_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game || _gameBusy) return;
        static bool Seconds(string text, out double? value)
        {
            value = double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var parsed) && parsed >= 0 ? parsed : null;
            return value is not null || string.IsNullOrWhiteSpace(text);
        }
        if (!Seconds(GameCaptureFromBox.Text, out var from) || !Seconds(GameCaptureToBox.Text, out var to) || to <= from)
        {
            GameStatusText.Text = Loc.T("Enter the range as seconds from the start of the capture, or leave both empty.");
            return;
        }

        var dialog = new OpenFileDialog { Filter = Loc.T("Packet capture (*.pcap;*.pcapng)|*.pcap;*.pcapng") };
        if (dialog.ShowDialog(this) != true) return;
        SetGameBusy(true);
        GameArrivalsText.Visibility = GameFlowGradeText.Visibility = GameFlowsPanel.Visibility = GameTimelinePanel.Visibility = Visibility.Collapsed;
        GameStatusText.Text = Loc.T("Reading the capture file…");
        try
        {
            var capture = await Task.Run(() =>
            {
                using var stream = File.OpenRead(dialog.FileName);
                return PcapReader.Read(stream, from, to);
            });
            var match = GameFlowClassifier.Best(capture.Flows, game);
            if (capture.Flows.Count > 0)
            {
                GameFlowsTitle.Text = Loc.T("UDP traffic in the capture file");
                GameFlowsGrid.ItemsSource = GameFlowClassifier.Rows(capture.Flows, match);
                GameFlowsPanel.Visibility = Visibility.Visible;
            }
            if (match is not { } best)
            {
                GameStatusText.Text = Loc.T("No steady two-way UDP flow found in this file.");
                return;
            }

            GameStatusText.Text = Loc.F($"{best.Endpoint} is the steadiest two-way UDP flow in the file ({capture.Seconds:0} s read).");
            ShowArrivals(best.Flow, game.Profile, lostEvents: 0);
            SaveGameFlow(game, best, region: null, lostEvents: 0, capture.Started);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            GameStatusText.Text = Loc.F($"The capture file could not be read: {exception.Message}");
        }
        finally { SetGameBusy(false); }
    }

    private void SaveGameFlow(GameTitle game, GameFlowCandidate flow, string? region, int lostEvents, DateTimeOffset? measured = null)
    {
        if (GameFlowRecord.From(game, measured ?? DateTimeOffset.Now, flow, region, lostEvents) is not { } record) return;
        try
        {
            GameFlowStore.Add(record);
            ShowGameFlows();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WriteLog("games.flow_save_failed", exception.Message);
        }
    }

    private void ShowGameFlows()
    {
        GameFlowHistoryGrid.ItemsSource = GameFlowStore.Load().Where(record => record.GameId == SelectedGame?.Id).ToArray();
        GameFlowComparisonText.Text = "";
        GameFlowHistoryTimelinePanel.Visibility = Visibility.Collapsed;
    }

    private void GameFlowHistory_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        var selected = GameFlowHistoryGrid.SelectedItems.OfType<GameFlowRecord>().ToArray();
        GameFlowComparisonText.Text = string.Join(Environment.NewLine, GameFlowStore.Compare(selected));
        ShowTimeline(GameFlowHistoryTimelinePanel, GameFlowHistoryTimelineText, GameFlowHistoryTimelineChart,
            selected.Length == 1 ? selected[0].WorstGapMs : null);
    }

    private static void ShowTimeline(UIElement panel, System.Windows.Controls.TextBlock label, LiveSparkline chart, IReadOnlyList<double>? gaps)
    {
        panel.Visibility = gaps is { Count: > 1 } ? Visibility.Visible : Visibility.Collapsed;
        if (gaps is not { Count: > 1 }) return;
        label.Text = Loc.F($"Longest gap in each second over {gaps.Count} s: from {gaps.Min():0} to {gaps.Max():0} ms.");
        chart.Values = [.. gaps.Select(gap => (double?)gap)];
    }

    /// <summary>The selected measurements, or all of the picked game's when none is selected.</summary>
    private void ExportGameFlows_Click(object sender, RoutedEventArgs e)
    {
        var records = GameFlowHistoryGrid.SelectedItems.OfType<GameFlowRecord>().ToArray();
        if (records.Length == 0) records = GameFlowHistoryGrid.Items.OfType<GameFlowRecord>().ToArray();
        var dialog = new SaveFileDialog
        {
            Filter = Loc.T("CSV file (*.csv)|*.csv") + "|" + Loc.T("HTML report (*.html)|*.html"),
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"SockTuner-game-flows-{DateTime.Now:yyyyMMdd}"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, dialog.FilterIndex == 2 ? GameFlowStore.ToHtml(records) : GameFlowStore.ToCsv(records));
            StatusText.Text = Loc.F($"Flow measurements exported to {dialog.FileName}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = Loc.F($"Export failed: {exception.Message}");
        }
    }

    private void SetGameBusy(bool busy)
    {
        _gameBusy = busy;
        GamePicker.IsEnabled = !busy;
        FindGameServerButton.IsEnabled = CaptureGameFlowsButton.IsEnabled = OpenGameCaptureButton.IsEnabled = !busy;
        GameSessionButton.IsEnabled = !busy || _gameSession is not null;
        if (!busy && _serverProcessId is { } measured && RunningSelectedGame()?.ProcessId != measured)
            ClearGameServer();
    }

    private void ClearGameServer()
    {
        (_gameServer, _gameRegion, _serverMarker, _serverProcessId) = (null, null, null, null);
        GameStatusText.Text = Loc.T("Pick your game, start a match, then find the server.");
        GameArrivalsText.Visibility = GameFlowGradeText.Visibility = GameFlowsPanel.Visibility = GameTimelinePanel.Visibility = Visibility.Collapsed;
        GameVerdictRing.Verdict = VerdictLevel.Unknown;
        GameVerdictRing.Title = Loc.T("Not measured yet");
        GameVerdictRing.Text = Loc.T("Start a match, then find the server.");
        GamePingTile.Value = GameJitterTile.Value = GameLossTile.Value = "—";
        GamePingTile.Trend = [];
        if (_overlayText is not null) _overlayText.Text = Loc.T("Not measured yet");
        if (_tray is not null) _tray.Text = "SockTuner";
        UpdateGameMap();
    }

    /// <summary>Names the server's place, puts it on the map and measures it against the game's tick rate.</summary>
    private async Task UseGameServerAsync(GameTitle game, int processId, IPEndPoint server)
    {
        if (RunningSelectedGame()?.ProcessId != processId) return;
        _serverProcessId = processId;
        _gameServer = server;
        var address = server.Address.ToString();
        var relay = game.UsesSteamRelay ? SteamRelayDirectory.Cached(game.SteamAppId!.Value) is { } pops ? SteamRelayDirectory.Find(pops, address) : null : null;
        if (relay is not null)
        {
            _gameRegion = Loc.F($"Valve relay, {relay.Description}");
            _serverMarker = new(relay.Latitude, relay.Longitude, _gameRegion, MapMarkerKind.Relay);
        }
        else
        {
            var location = await Task.Run(() => GeoIpDatabase.Shared.Lookup(server.Address));
            _gameRegion = location is null ? null : Loc.F($"{CountryName(location.CountryCode)} (estimated)");
            _serverMarker = location is null ? null : new(location.Latitude, location.Longitude, _gameRegion!, MapMarkerKind.Server);
        }

        Paths.SetServer(server.Address, _gameRegion);
        GameStatusText.Text = Loc.F($"Server {server} · {_gameRegion ?? Loc.T("location unknown")}. Measuring…")
            + (game.UsesSteamRelay && relay is null ? " " + Loc.T("This is a Valve relay: use “Name the Valve relay” to see its city.") : string.Empty);
        await EnsureMyLocationAsync();
        UpdateGameMap();

        var profile = new DiagnosticProfile("game", "Game server", 20, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1), game.Profile.PayloadBytes);
        var statistics = await NetworkDiagnosticService.ProbeAsync("Game server", address, profile, CancellationToken.None);
        ShowGameMeasurement(game, statistics);

        // Every server met in a match feeds the region filter's monitor.
        try
        {
            GeoFilterStore.AddSighting(game.Id, new GeoServer(address, _gameRegion ?? address, _serverMarker?.Latitude, _serverMarker?.Longitude,
                relay is null, statistics.MedianMs));
            RefreshRegionFilter();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WriteLog("games.sighting_not_saved", exception.Message);
        }
    }

    private void ShowGameMeasurement(GameTitle game, ProbeStatistics statistics)
    {
        GamePingTile.Value = statistics.MedianMs is { } median ? $"{median:0}" : "—";
        GamePingTile.Trend = [.. statistics.Samples.Select(sample => sample.RoundTripTimeMs)];
        GameJitterTile.Value = statistics.JitterMs is { } jitter ? $"{jitter:0.0}" : "—";
        GameLossTile.Value = statistics.Sent > 0 ? $"{statistics.LossPercent:0.#}" : "—";

        var verdict = PlayabilityAnalyzer.Judge(statistics, game.Profile);
        GameVerdictRing.Verdict = VerdictRing.From(verdict.Grade);
        GameVerdictRing.Title = verdict.Grade switch
        {
            PlayabilityGrade.Good => Loc.F($"Good for {game.Name}"),
            PlayabilityGrade.Playable => Loc.F($"Borderline for {game.Name}"),
            PlayabilityGrade.Poor => Loc.F($"Not playable for {game.Name}"),
            _ => Loc.T("Not measured")
        };
        GameVerdictRing.Text = statistics.Received == 0
            ? Loc.T("The server did not answer pings. Many game servers ignore them.")
            : Loc.F($"Judged against {game.Profile.TickRateHz:0.#} Hz · {DateTime.Now:t}");
        if (_serverMarker is not null && statistics.MedianMs is { } ms)
        {
            _serverMarker = _serverMarker with { Label = $"{_gameRegion} · {ms:0} ms" };
            UpdateGameMap();
        }

        GameStatusText.Text = Loc.F($"Server {_gameServer} · {_gameRegion ?? Loc.T("location unknown")}.");
        ShowGameExtras(statistics, null);
    }

    private static string CountryName(string code)
    {
        try { return new RegionInfo(code).DisplayName; }
        catch (ArgumentException) { return code; }
    }

    /// <summary>The user's own pick wins; otherwise one STUN request and the offline database, labelled as an estimate.</summary>
    private async Task EnsureMyLocationAsync()
    {
        if (_myLocation is not null) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            if (await new NatDiagnosticProbe().PublicAddressAsync(timeout.Token) is { } publicAddress
                && await Task.Run(() => GeoIpDatabase.Shared.Lookup(publicAddress)) is { } location)
                _myLocation = (location.Latitude, location.Longitude, true);
        }
        catch (Exception exception) when (exception is System.Net.Sockets.SocketException or OperationCanceledException)
        {
            WriteLog("games.public_address_failed", exception.Message);
        }
    }

    private void UpdateGameMap()
    {
        var markers = new List<MapMarker>();
        if (_myLocation is { } me)
            markers.Add(new(me.Latitude, me.Longitude, me.Estimated ? Loc.T("You (estimated)") : Loc.T("You"), MapMarkerKind.Self));
        if (_serverMarker is not null) markers.Add(_serverMarker);
        GameMap.Markers = markers;
        GameMapText.Text = _myLocation switch
        {
            null => Loc.T("Your position is not known yet. Find a server or set it on the map."),
            { Estimated: true } => Loc.T("Your position is estimated from your public IP address."),
            _ => Loc.T("Your position is the one you set.")
        };
    }

    private void PickMyLocation_Changed(object sender, RoutedEventArgs e)
    {
        GameMap.IsPicking = PickMyLocationButton.IsChecked == true;
        if (GameMap.IsPicking) GameMapText.Text = Loc.T("Click where you are on the map.");
        else UpdateGameMap();
    }

    private void GameMap_LocationPicked(object? sender, (double Latitude, double Longitude) location)
    {
        _myLocation = (location.Latitude, location.Longitude, false);
        _preferences = AppPreferences.Update(preferences => preferences with { MyLatitude = location.Latitude, MyLongitude = location.Longitude });
        PickMyLocationButton.IsChecked = false;
        UpdateGameMap();
    }

    private async void SteamRelay_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { UsesSteamRelay: true } game) return;
        SteamRelayButton.IsEnabled = false;
        try
        {
            var pops = await SteamRelayDirectory.DownloadAsync(game.SteamAppId!.Value, CancellationToken.None);
            if (SelectedGame?.Id != game.Id || _gameBusy) return;
            GameStatusText.Text = Loc.F($"Valve relay list saved: {pops.Count} locations.");
            if (_gameServer is { } server && _serverProcessId is { } processId)
            {
                SetGameBusy(true);
                try { await UseGameServerAsync(game, processId, server); }
                finally { SetGameBusy(false); }
            }
        }
        catch (Exception exception) when (exception is System.Net.Http.HttpRequestException or TaskCanceledException
            or IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            if (SelectedGame?.Id == game.Id && !_gameBusy)
                GameStatusText.Text = Loc.F($"Could not download Valve's relay list: {exception.Message}");
        }
        finally { SteamRelayButton.IsEnabled = true; }
    }

    /// <summary>Starts or stops a session: a short ping burst every five seconds until the game closes or the user stops.</summary>
    private async void GameSession_Click(object sender, RoutedEventArgs e)
    {
        if (_gameSession is not null)
        {
            _gameSession.Cancel();
            return;
        }

        if (SelectedGame is not { } game || RunningSelectedGame() is not { } running
            || running.ProcessId != _serverProcessId || _gameServer is not { } server)
        {
            GameStatusText.Text = Loc.T("Find the game server during a match before recording.");
            return;
        }

        using var session = _gameSession = new CancellationTokenSource();
        SetGameBusy(true);
        GameSessionButton.Content = Loc.T("Stop recording");
        GameStatusText.Text = Loc.T("Recording. The session ends when the game closes or you stop it.");
        var started = DateTimeOffset.Now;
        var samples = new List<ProbeSample>();
        var wifiEvents = new List<WifiLinkEvent>();
        // Only a game that runs over Wi-Fi gets Wi-Fi counts; a wired session stores none rather than zero.
        using var wifiMonitor = WifiEventMonitor.RoutesOverWifi(server.Address) ? WifiEventMonitor.TryStart() : null;
        var burst = new DiagnosticProfile("session", "Game session", 5, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), game.Profile.PayloadBytes);
        try
        {
            while (!session.IsCancellationRequested)
            {
                var statistics = await NetworkDiagnosticService.ProbeAsync("Game session", server.Address.ToString(), burst, session.Token);
                samples.AddRange(statistics.Samples);
                var recent = ProbeStatistics.Calculate("Game session", server.Address.ToString(), samples.TakeLast(120).ToArray());
                ShowGameMeasurement(game, recent);
                ShowGameExtras(recent, statistics);
                if (wifiMonitor?.Drain() is { Count: > 0 } fresh)
                {
                    wifiEvents.AddRange(fresh);
                    if (fresh.LastOrDefault(item => item.Kind != WifiLinkEventKind.Reconnected) is { } latest)
                    {
                        GameStatusText.Text = latest.Kind == WifiLinkEventKind.Disconnected
                            ? Loc.F($"Wi-Fi disconnected at {latest.At:T}: expect a lag spike or a dropped match.")
                            : Loc.F($"Wi-Fi switched access point at {latest.At:T}: this often causes a short lag spike.");
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(5), session.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _gameSession = null;
            GameSessionButton.Content = Loc.T("Record session");
        }

        try
        {
            if (samples.Count == 0)
            {
                ClearGameServer();
                return;
            }
            if (wifiMonitor is not null) wifiEvents.AddRange(wifiMonitor.Drain());
            var wifi = wifiMonitor is null ? null : WifiSessionImpact.From(wifiEvents, samples);
            var saved = GameSession.From(game, started, DateTimeOffset.Now, server.Address.ToString(), _gameRegion, samples, wifi);
            ShowGameSessions(GameSessionStore.Add(saved));
            GameStatusText.Text = Loc.F($"Session saved: {saved.Duration.TotalMinutes:0} min.");
            if (wifi is { Disconnects: > 0 } or { Roams: > 0 })
            {
                GameStatusText.Text += " " + (wifi.WorstNearbyMs is { } worst
                    ? Loc.F($"Wi-Fi dropped {wifi.Disconnects} time(s) and switched access point {wifi.Roams} time(s); ping peaked at {worst:0} ms around those moments, with {wifi.LostNearby} lost probe(s).")
                    : Loc.F($"Wi-Fi dropped {wifi.Disconnects} time(s) and switched access point {wifi.Roams} time(s); the server did not answer around those moments."));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            GameStatusText.Text = Loc.F($"The session could not be saved: {exception.Message}");
        }
        finally { SetGameBusy(false); }
    }

    private void ShowGameSessions(IReadOnlyList<GameSession> sessions)
    {
        GameSessionsGrid.ItemsSource = sessions;
        PingHeatmapChart.Cells = PingHeatmap.Build(sessions);
        PingHeatmapText.Text = PingHeatmap.Extremes(PingHeatmapChart.Cells) is { } extremes && extremes is ((var worstDay, var worstHour, var worstMs), (var bestDay, var bestHour, var bestMs))
            ? Loc.F($"Slowest: {PingHeatmap.DayName(worstDay)} around {worstHour:00}:00, {worstMs:0} ms. Fastest: {PingHeatmap.DayName(bestDay)} around {bestHour:00}:00, {bestMs:0} ms.")
            : Loc.T("Record a few sessions at different times to see a pattern.");
        if (sessions.FirstOrDefault() is not { } last) return;
        LastSessionCard.Text = Loc.F($"{last.GameName} · {last.Started:g} · {last.Duration.TotalMinutes:0} min");
        LastSessionCard.Status = last.AverageMs is { } average
            ? Loc.F($"{average:0} ms average ping, {last.JitterMs ?? 0:0.0} ms jitter, {last.LossPercent:0.#}% loss.")
            : Loc.T("The server did not answer pings during this session.");
    }

    private void ExportGameSessions_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = Loc.T("CSV file (*.csv)|*.csv"),
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"SockTuner-game-sessions-{DateTime.Now:yyyyMMdd}.csv"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, GameSessionStore.ToCsv(GameSessionStore.Load()));
            StatusText.Text = Loc.F($"Sessions exported to {dialog.FileName}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = Loc.F($"Export failed: {exception.Message}");
        }
    }
}
