using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;
using SockTuner.Views.Controls;

namespace SockTuner;

/// <summary>Games › Region filter: monitor the servers matchmaking uses and, on request, block far or slow ones.</summary>
public partial class MainWindow
{
    private GeoFilterSettings? _regionSettings;
    private IReadOnlyList<GeoServerRow> _regionRows = [];
    private readonly Dictionary<string, double> _regionPings = new(StringComparer.Ordinal);
    private bool _regionLoading;

    private sealed record RegionServerView(GeoServerRow Row, string Label, string Address, string Distance, string Ping, string Decision);

    /// <summary>Reloads the filter for the selected game and redraws the list, the map and the state.</summary>
    private void RefreshRegionFilter()
    {
        if (SelectedGame is not { } game) return;
        if (_regionSettings?.GameId != game.Id)
        {
            _regionLoading = true;
            _regionSettings = GeoFilterStore.Load(game.Id);
            RegionRadiusSlider.Value = _regionSettings.RadiusKm;
            RegionMaxPingText.Text = _regionSettings.MaxPingMs is { } ping ? ping.ToString("0", CultureInfo.CurrentCulture) : string.Empty;
            RegionAutoOffCheck.IsChecked = _regionSettings.TurnOffWhenGameCloses;
            _regionLoading = false;
            RegionPreviewCard.Visibility = Visibility.Collapsed;
        }

        RegionFilterGameNote.Visibility = game.RegionFilter ? Visibility.Collapsed : Visibility.Visible;
        RegionFilterGameNoteText.Text = Loc.F($"{game.Name}: {Loc.T(game.RegionSelection)} The filter is unlikely to help here.");
        RegionRadiusLabel.Text = _regionSettings.RadiusKm > 0
            ? Loc.F($"Maximum distance: {_regionSettings.RadiusKm:N0} km")
            : Loc.T("Maximum distance: off");

        _regionRows = GeoFilterPlanner.Decide(RegionServers(game), _regionSettings,
            _myLocation is { } me ? (me.Latitude, me.Longitude) : null);
        RegionServersGrid.ItemsSource = _regionRows.Select(row => new RegionServerView(row, row.Server.Label, row.Server.Address,
            row.DistanceKm is { } km ? km.ToString("N0", CultureInfo.CurrentCulture) : "—",
            row.Server.PingMs is { } ms ? ms.ToString("0", CultureInfo.CurrentCulture) : "—",
            DecisionText(row.Decision))).ToArray();

        var markers = new List<MapMarker>();
        if (_myLocation is { } here)
            markers.Add(new(here.Latitude, here.Longitude, here.Estimated ? Loc.T("You (estimated)") : Loc.T("You"), MapMarkerKind.Self));
        var places = _regionRows.Where(row => row.Server.Latitude is not null)
            .GroupBy(row => (row.Server.Latitude, row.Server.Longitude)).ToArray();
        foreach (var place in places)
        {
            var row = place.First();
            markers.Add(new(row.Server.Latitude!.Value, row.Server.Longitude!.Value, places.Length <= 15 ? row.Server.Label : string.Empty,
                place.All(item => item.Blocked) ? MapMarkerKind.Blocked : MapMarkerKind.Server, Link: false));
        }

        RegionMap.Markers = markers;
        RegionMap.RadiusKm = _regionSettings.RadiusKm;
        ShowRegionFilterState();
    }

    /// <summary>The operator's relay list where there is one, plus every server seen in this game's matches.</summary>
    private IEnumerable<GeoServer> RegionServers(GameTitle game)
    {
        var relays = game.UsesSteamRelay && SteamRelayDirectory.Cached(game.SteamAppId!.Value) is { } pops
            ? pops.SelectMany(pop => pop.Addresses.Select(address => new GeoServer(address, pop.Description, pop.Latitude, pop.Longitude, false)))
            : [];
        return GeoFilterStore.Sightings(game.Id).Concat(relays)
            .Select(server => _regionPings.TryGetValue(server.Address, out var ping) ? server with { PingMs = ping } : server);
    }

    private static string DecisionText(GeoServerDecision decision) => decision switch
    {
        GeoServerDecision.AllowedByYou => Loc.T("Allowed by you"),
        GeoServerDecision.BlockedByYou => Loc.T("Blocked by you"),
        GeoServerDecision.BlockedByDistance => Loc.T("Blocked: too far"),
        GeoServerDecision.BlockedByPing => Loc.T("Blocked: ping too high"),
        GeoServerDecision.Unknown => Loc.T("Left alone: place and ping unknown"),
        _ => Loc.T("Allowed")
    };

    /// <summary>Whether any rule is live, here and on Home. Reading the firewall needs no rights.</summary>
    private void ShowRegionFilterState()
    {
        var names = FirewallRuleStore.ExistingRuleNames();
        var games = names.Select(name => GameCatalog.Get(name[FirewallRuleSpecification.NamePrefix.Length..])?.Name ?? name).ToArray();
        var on = names.Count > 0;
        RegionFilterOffButton.Visibility = HomeRegionFilterBanner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        RegionFilterStateTitle.Text = on ? Loc.T("Region filter is on") : Loc.T("Region filter is off");
        RegionFilterStateText.Text = on
            ? Loc.F($"Blocking far or slow servers for {string.Join(", ", games)}.")
            : Loc.T("Nothing is blocked. The list below shows the servers your matches used.");
        HomeRegionFilterText.Text = Loc.F($"The region filter is blocking game servers for {string.Join(", ", games)}.");
    }

    private void RegionFilterSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_regionLoading || _regionSettings is null) return;
        double? maxPing = double.TryParse(RegionMaxPingText.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var ping) && ping > 0 ? ping : null;
        _regionSettings = _regionSettings with
        {
            RadiusKm = RegionRadiusSlider.Value,
            MaxPingMs = maxPing,
            TurnOffWhenGameCloses = RegionAutoOffCheck.IsChecked == true
        };
        SaveRegionSettings();
        RefreshRegionFilter();
    }

    private void SaveRegionSettings()
    {
        try { GeoFilterStore.Save(_regionSettings!); }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
        {
            RegionStatusText.Text = Loc.F($"The filter settings could not be saved: {exception.Message}");
        }
    }

    private void SetChoice(Func<GeoFilterSettings, string, GeoFilterSettings> change)
    {
        if (_regionSettings is null || RegionServersGrid.SelectedItem is not RegionServerView selected) return;
        _regionSettings = change(_regionSettings, selected.Address);
        SaveRegionSettings();
        RefreshRegionFilter();
    }

    private void RegionAllow_Click(object sender, RoutedEventArgs e) => SetChoice((settings, address) => settings with
    {
        Allowed = [.. settings.AllowedAddresses.Append(address).Distinct()],
        Denied = [.. settings.DeniedAddresses.Where(item => item != address)]
    });

    private void RegionDeny_Click(object sender, RoutedEventArgs e) => SetChoice((settings, address) => settings with
    {
        Denied = [.. settings.DeniedAddresses.Append(address).Distinct()],
        Allowed = [.. settings.AllowedAddresses.Where(item => item != address)]
    });

    private void RegionClearChoice_Click(object sender, RoutedEventArgs e) => SetChoice((settings, address) => settings with
    {
        Denied = [.. settings.DeniedAddresses.Where(item => item != address)],
        Allowed = [.. settings.AllowedAddresses.Where(item => item != address)]
    });

    /// <summary>Three pings per server, eight at a time; a server that ignores them stays unmeasured.</summary>
    private async void RegionMeasure_Click(object sender, RoutedEventArgs e)
    {
        var addresses = _regionRows.Select(row => row.Server.Address).Distinct().Take(120).ToArray();
        if (addresses.Length == 0)
        {
            RegionStatusText.Text = Loc.T("No servers to measure yet. Find a server in Play during a match.");
            return;
        }

        RegionMeasureButton.IsEnabled = false;
        RegionStatusText.Text = Loc.F($"Measuring {addresses.Length} servers…");
        using var gate = new SemaphoreSlim(8);
        var results = await Task.WhenAll(addresses.Select(async address =>
        {
            await gate.WaitAsync();
            try
            {
                using var ping = new Ping();
                var times = new List<double>();
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        var reply = await ping.SendPingAsync(address, 1000);
                        if (reply.Status == IPStatus.Success) times.Add(reply.RoundtripTime);
                    }
                    catch (PingException) { }
                }

                return (address, Ms: times.Count == 0 ? (double?)null : times.Order().ElementAt(times.Count / 2));
            }
            finally { gate.Release(); }
        }));

        foreach (var (address, ms) in results)
            if (ms is { } value) _regionPings[address] = value;
        RegionMeasureButton.IsEnabled = true;
        RegionStatusText.Text = Loc.F($"{results.Count(result => result.Ms is not null)} of {results.Length} servers answered.");
        RefreshRegionFilter();
    }

    /// <summary>Queues the rule in the tuning plan, runs its dry run and shows it compactly; nothing is written here.</summary>
    private async void RegionPreview_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game || _regionSettings is null) return;
        RegionPreviewCard.Visibility = Visibility.Collapsed;
        if (_regionSettings.Executable is null && RunningSelectedGame() is { } running)
        {
            try
            {
                using var process = Process.GetProcessById(running.ProcessId);
                _regionSettings = _regionSettings with { Executable = process.MainModule?.FileName };
                SaveRegionSettings();
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                WriteLog("regionfilter.executable_unreadable", exception.Message);
            }
        }

        if (_regionSettings.Executable is not { } executable)
        {
            RegionStatusText.Text = Loc.F($"Start {game.Name} once so SockTuner can find its executable.");
            return;
        }

        var blocked = GeoFilterPlanner.BlockedAddresses(_regionRows);
        var name = FirewallRuleSpecification.NameFor(game.Id);
        var ruleExists = FirewallRuleStore.ExistingRuleNames().Contains(name);
        if (blocked.Count == 0 && !ruleExists)
        {
            RegionStatusText.Text = Loc.T("Nothing to block with these limits.");
            return;
        }

        var value = blocked.Count == 0 ? null : FirewallRuleValue.Create(executable, "ANY", blocked).Canonical;
        if (TuningPlan.ProposeDeviceChanges([new ChangeRequest(FirewallRuleSpecification.SettingId, name, value, ChangeSource.Manual)]) != 1)
        {
            RegionStatusText.Text = Loc.T("The rule was refused: check that the game's executable path is a full path.");
            return;
        }

        await TuningPlan.PreviewAsync();
        if (TuningPlan.PreparedPlan is not { Changes.Count: > 0 } plan)
        {
            RegionStatusText.Text = Loc.T("No change: the firewall already matches this filter.");
            return;
        }

        RegionPreviewTitle.Text = blocked.Count == 0
            ? Loc.F($"Review: remove the region filter for {game.Name}")
            : Loc.F($"Review: block {blocked.Count} servers for {game.Name}");
        RegionPreviewNotes.Text = string.Join(Environment.NewLine, new[]
        {
            Loc.F($"{plan.Changes.Count} change(s) in the plan."),
            blocked.Count == 0 ? null : Loc.T("Only the game's executable is blocked, and only towards these servers."),
            Loc.T("Login, store, voice chat and anti-cheat keep working."),
            Loc.T("Every change is saved first and can be undone.")
        }.OfType<string>());
        RegionPreviewCard.Visibility = Visibility.Visible;
        RegionPreviewCard.BringIntoView();
    }

    private async void RegionApply_Click(object sender, RoutedEventArgs e)
    {
        RegionApplyButton.IsEnabled = false;
        try
        {
            if (!await TuningPlan.ApplyAsync(string.Empty)) return;
            RegionPreviewCard.Visibility = Visibility.Collapsed;
            RegionStatusText.Text = Loc.F($"Applied at {DateTime.Now:t}.");
            ShowRecoveryState();
            RefreshRegionFilter();
        }
        finally { RegionApplyButton.IsEnabled = true; }
    }

    private void RegionDiscard_Click(object sender, RoutedEventArgs e)
    {
        TuningPlan.ClearProposals();
        RegionPreviewCard.Visibility = Visibility.Collapsed;
    }

    private async void RegionFilterOff_Click(object sender, RoutedEventArgs e) => await TurnOffRegionFilterAsync();

    /// <summary>
    /// The emergency switch: every region filter rule removed in one confirmed apply. Other queued
    /// proposals are dropped first, so this click can never apply something else along with it.
    /// </summary>
    private async Task TurnOffRegionFilterAsync()
    {
        var names = FirewallRuleStore.ExistingRuleNames();
        if (names.Count == 0)
        {
            ShowRegionFilterState();
            return;
        }

        TuningPlan.ClearProposals();
        TuningPlan.ProposeDeviceChanges([.. names.Select(name => new ChangeRequest(FirewallRuleSpecification.SettingId, name, null, ChangeSource.Manual))]);
        await TuningPlan.PreviewAsync();
        if (TuningPlan.PreparedPlan is { Changes.Count: > 0 } && await TuningPlan.ApplyAsync(string.Empty))
            RegionStatusText.Text = Loc.T("Region filter turned off. Every rule was removed.");
        RegionPreviewCard.Visibility = Visibility.Collapsed;
        ShowRecoveryState();
        ShowRegionFilterState();
    }
}
