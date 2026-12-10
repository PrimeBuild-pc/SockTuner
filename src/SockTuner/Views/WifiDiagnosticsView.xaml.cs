using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;

using SockTuner.Views.Controls;

namespace SockTuner.Views;

public partial class WifiDiagnosticsView : UserControl
{
    private readonly WifiStabilityObserver _observer = new();
    private readonly ObservableCollection<WifiObservationSample> _samples = [];
    private WifiInventoryResult? _inventory;
    private ProbeStatistics? _gateway;
    private AdapterCounterDelta? _counterDelta;
    private string? _gamingInterfaceId;
    private CancellationTokenSource? _observationCancellation;
    private CancellationTokenSource? _refreshCancellation;
    private bool _unloaded;
    private WifiRadioInfo? _spectrumRadio;
    private bool _spectrumBandPinned;
    private bool _settingSpectrumBand;
    private readonly List<WifiSpotReading> _spots = [];

    public WifiDiagnosticsView()
    {
        InitializeComponent();
        UiTranslator.Apply(this);
        SamplesGrid.ItemsSource = _samples;
        Loaded += (_, _) => _unloaded = false;
        Unloaded += (_, _) =>
        {
            _unloaded = true;
            CancelActiveWork();
        };
    }

    public WifiDiagnosticReport? LatestReport { get; private set; }
    public string? PreferredInterfaceId { get; set; }
    public string? SelectedInterfaceId => (InterfaceComboBox.SelectedItem as WifiRadioInfo)?.InterfaceId;
    public event EventHandler<IReadOnlyList<WifiObservationSample>>? ObservationUpdated;

    public void SetGamingContext(
        ProbeStatistics? gateway, AdapterCounterDelta? counterDelta, string? interfaceId)
    {
        _gateway = gateway;
        _counterDelta = counterDelta;
        _gamingInterfaceId = interfaceId;
    }

    public void SetReport(WifiInventoryResult inventory, WifiDiagnosticReport report)
    {
        _refreshCancellation?.Cancel();
        _observationCancellation?.Cancel();
        _inventory = inventory;
        var selectedId = report.Radio?.InterfaceId ?? PreferredInterfaceId;
        InterfaceComboBox.ItemsSource = inventory.Radios;
        InterfaceComboBox.SelectedItem = inventory.Radios.FirstOrDefault(item => item.InterfaceId == selectedId)
            ?? inventory.Radios.FirstOrDefault(item => item.Connected)
            ?? inventory.Radios.FirstOrDefault();
        ShowReport(report);
        ShowAvailability(inventory);
        if (!_unloaded)
        {
            SetStatus(inventory.Error ?? Loc.T("Wi-Fi evidence updated by Gaming diagnostics."));
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    public async Task<bool> RefreshAsync()
    {
        _refreshCancellation?.Cancel();
        var refreshCancellation = new CancellationTokenSource();
        _refreshCancellation = refreshCancellation;
        var cancellationToken = refreshCancellation.Token;
        SetBusy(true);
        SetStatus(Loc.T("Reading passive Windows WLAN data…"));
        try
        {
            var selectedId = (InterfaceComboBox.SelectedItem as WifiRadioInfo)?.InterfaceId ?? PreferredInterfaceId;
            _inventory = await Task.Run(WindowsWifiInventory.Read, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            InterfaceComboBox.ItemsSource = _inventory.Radios;
            InterfaceComboBox.SelectedItem = _inventory.Radios.FirstOrDefault(item => item.InterfaceId == selectedId)
                ?? _inventory.Radios.FirstOrDefault(item => item.Connected)
                ?? _inventory.Radios.FirstOrDefault();
            _samples.Clear();
            ObservationUpdated?.Invoke(this, []);
            ShowAvailability(_inventory);
            RebuildReport();
            LastCheckedText.Text = Loc.F($"Last checked at {DateTime.Now:HH:mm}.");
            var selected = InterfaceComboBox.SelectedItem as WifiRadioInfo;
            SetStatus(_inventory.Radios.Count == 0
                ? _inventory.Error ?? Loc.T("No Wi-Fi radio was found.")
                : selected?.Error is { Length: > 0 } error
                    ? Loc.F($"Passive Wi-Fi data is partial: {error}")
                    : Loc.F($"Passive Wi-Fi data refreshed at {_inventory.CapturedAt:HH:mm:ss}. Windows may return cached beacons."));
            return LatestReport is not null;
        }
        catch (OperationCanceledException)
        {
            // Closing or unloading the view cancels the refresh; there is no UI left to update.
        }
        catch (Exception exception)
        {
            if (!_unloaded) SetStatus(Loc.F($"Wi-Fi refresh failed: {exception.Message}"));
        }
        finally
        {
            refreshCancellation.Dispose();
            if (ReferenceEquals(_refreshCancellation, refreshCancellation))
            {
                _refreshCancellation = null;
                if (!_unloaded) SetBusy(false);
            }
        }
        return false;
    }

    private void Interface_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _spectrumBandPinned = false;
        _samples.Clear();
        ObservationUpdated?.Invoke(this, []);
        RebuildReport();
        ObserveButton.IsEnabled = InterfaceComboBox.SelectedItem is WifiRadioInfo { Connected: true }
                                  && _observationCancellation is null;
        MeasureSpotButton.IsEnabled = ObserveButton.IsEnabled;
    }

    private async void Observe_Click(object sender, RoutedEventArgs e)
    {
        if (InterfaceComboBox.SelectedItem is not WifiRadioInfo { Connected: true } radio) return;

        _observationCancellation?.Dispose();
        _observationCancellation = new CancellationTokenSource();
        _samples.Clear();
        ObservationUpdated?.Invoke(this, []);
        SetBusy(true, observing: true);
        SetStatus(Loc.T("Observing the current association for 60 seconds without triggering a scan…"));
        var progress = new Progress<WifiObservationSample>(sample =>
        {
            if (_unloaded) return;
            _samples.Add(sample);
            ShowSignalTrend(_samples);
            ObservationUpdated?.Invoke(this, _samples.ToArray());
            RebuildReport();
            SetStatus(Loc.F($"Observed {_samples.Count} passive sample(s)…"));
        });

        try
        {
            await _observer.ObserveAsync(
                radio.InterfaceId,
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(2),
                progress,
                _observationCancellation.Token);
            if (!_unloaded)
            {
                RebuildReport();
                SetStatus(Loc.F($"Observation complete: {_samples.Count} passive sample(s)."));
            }
        }
        catch (OperationCanceledException)
        {
            if (!_unloaded)
            {
                RebuildReport();
                SetStatus(Loc.F($"Observation stopped; {_samples.Count} passive sample(s) retained."));
            }
        }
        catch (Exception exception)
        {
            if (!_unloaded) SetStatus(Loc.F($"Wi-Fi observation failed: {exception.Message}"));
        }
        finally
        {
            _observationCancellation.Dispose();
            _observationCancellation = null;
            if (!_unloaded) SetBusy(false);
        }
    }

    private void CancelObserve_Click(object sender, RoutedEventArgs e) => _observationCancellation?.Cancel();

    /// <summary>Ten one-second readings of the current association at a place the user names.</summary>
    private async void MeasureSpot_Click(object sender, RoutedEventArgs e)
    {
        if (InterfaceComboBox.SelectedItem is not WifiRadioInfo { Connected: true } radio) return;
        var spot = SpotNameText.Text.Trim() is { Length: > 0 } name ? name : Loc.F($"Place {_spots.Count + 1}");
        var readings = new List<WifiObservationSample>();
        _observationCancellation?.Dispose();
        _observationCancellation = new CancellationTokenSource();
        SetBusy(true, observing: true);
        SetStatus(Loc.F($"Measuring the signal at {spot}: stay where you are for 10 seconds…"));
        var progress = new Progress<WifiObservationSample>(sample =>
        {
            if (_unloaded) return;
            readings.Add(sample);
            ShowSignalTrend(readings);
        });

        try
        {
            await _observer.ObserveAsync(radio.InterfaceId, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), progress, _observationCancellation.Token);
            if (_unloaded) return;
            _spots.Add(WifiSpotReading.From(spot, readings));
            ShowSpots();
            SpotNameText.Text = string.Empty;
            SetStatus(Loc.F($"Signal measured at {spot}."));
        }
        catch (OperationCanceledException)
        {
            if (!_unloaded) SetStatus(Loc.T("Measurement cancelled."));
        }
        catch (Exception exception)
        {
            if (!_unloaded) SetStatus(Loc.F($"Wi-Fi observation failed: {exception.Message}"));
        }
        finally
        {
            _observationCancellation.Dispose();
            _observationCancellation = null;
            if (!_unloaded) SetBusy(false);
        }
    }

    private void ShowSignalTrend(IReadOnlyList<WifiObservationSample> samples)
    {
        SignalSparkline.Values = samples.Select(sample => (double?)sample.RssiDbm).ToArray();
        var signals = samples.Select(sample => sample.RssiDbm).OfType<int>().ToArray();
        SignalTrendText.Text = signals.Length == 0
            ? Loc.T("The driver did not report a signal level.")
            : Loc.F($"Now {signals[^1]} dBm · weakest {signals.Min()} dBm · strongest {signals.Max()} dBm.");
    }

    private void ShowSpots()
    {
        SpotsGrid.ItemsSource = _spots.Select(spot => new
        {
            spot.Spot,
            Average = spot.AverageRssiDbm is { } average ? $"{average} dBm" : Loc.T("Not reported"),
            Lowest = spot.LowestRssiDbm is { } lowest ? $"{lowest} dBm" : Loc.T("Not reported"),
            Rate = spot.ReceiveRateKbps == 0 ? Loc.T("Not reported") : $"{spot.ReceiveRateKbps / 1000d:0} Mbit/s",
            Verdict = Loc.T(spot.Verdict)
        }).ToArray();
        SpotsGrid.Visibility = Visibility.Visible;
        if (WifiSpotReading.Extremes(_spots) is ({ } best, { } worst))
        {
            SpotsSummaryText.Text = Loc.F($"Strongest place: {best.Spot} ({best.LowestRssiDbm} dBm at its weakest). Weakest: {worst.Spot} ({worst.LowestRssiDbm} dBm).");
            SpotsSummaryText.Visibility = Visibility.Visible;
        }
    }

    private void RebuildReport()
    {
        if (InterfaceComboBox.SelectedItem is not WifiRadioInfo radio)
        {
            if (_inventory is not null)
            {
                ShowReport(GamingWifiDiagnosticEngine.Analyze(new(null, CapturedAt: _inventory.CapturedAt)));
            }
            return;
        }

        var hasMatchingGamingContext = string.Equals(
            radio.InterfaceId, _gamingInterfaceId, StringComparison.OrdinalIgnoreCase);
        var report = GamingWifiDiagnosticEngine.Analyze(new(
            radio,
            _samples.ToArray(),
            hasMatchingGamingContext ? _gateway : null,
            hasMatchingGamingContext ? _counterDelta : null,
            _inventory?.CapturedAt));
        ShowReport(report);
    }

    private void ShowReport(WifiDiagnosticReport report)
    {
        LatestReport = report;
        EvidenceGrid.ItemsSource = report.Evidence;
        FindingsGrid.ItemsSource = report.Findings;
        ChannelsGrid.ItemsSource = report.Channels;
        ShowSpectrum(report.Radio);
        VerdictText.Text = report.VerdictDisplay;
        SummaryText.Text = report.Summary;
        UnknownsText.Text = report.Unknowns.Count == 0
            ? Loc.T("Nothing required for this assessment is unknown.")
            : string.Join(Environment.NewLine, report.Unknowns.Select(item => "• " + item));
        NoFindingsText.Visibility = report.Verdict == WifiDiagnosticVerdict.Healthy
            && report.Findings.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        (WifiVerdictRing.Verdict, WifiVerdictRing.Title) = report.Verdict switch
        {
            WifiDiagnosticVerdict.Healthy => (VerdictLevel.Good, Loc.T("Good for gaming")),
            WifiDiagnosticVerdict.AtRisk => (VerdictLevel.Borderline, Loc.T("Could cause spikes")),
            WifiDiagnosticVerdict.Degraded => (VerdictLevel.Unplayable, Loc.T("Likely causing problems")),
            _ => (VerdictLevel.Unknown, Loc.T("Not enough data"))
        };
        WifiVerdictRing.Text = report.Radio?.ConnectedBss is { } connected
            ? $"{connected.BandDisplay} · {report.Radio.SignalDisplay}"
            : Loc.T("No active Wi-Fi connection.");
        WifiAdviceText.Text = report.Findings.FirstOrDefault()?.Action is { Length: > 0 } action
            ? action
            : report.Verdict == WifiDiagnosticVerdict.Healthy
                ? Loc.T("Nothing to change: signal, channel and band look fine for gaming.")
                : report.Summary;

        VerdictText.Foreground = report.Verdict switch
        {
            WifiDiagnosticVerdict.Healthy => (System.Windows.Media.Brush)FindResource("SystemFillColorSuccessBrush"),
            WifiDiagnosticVerdict.AtRisk => (System.Windows.Media.Brush)FindResource("SystemFillColorCautionBrush"),
            WifiDiagnosticVerdict.Degraded => (System.Windows.Media.Brush)FindResource("SystemFillColorCriticalBrush"),
            _ => (System.Windows.Media.Brush)FindResource("TextFillColorSecondaryBrush")
        };

        if (report.Radio is not { } radio)
        {
            ConnectionText.Text = Loc.T("No active Wi-Fi connection.");
            TechnicalText.Text = report.Summary;
        }
        else
        {
            ConnectionText.Text = radio.ConnectedBss is { } bss
                ? $"{radio.Description}{Environment.NewLine}{bss.SsidDisplay} · {bss.BandDisplay} channel {bss.Channel} · {radio.SignalDisplay}{Environment.NewLine}{radio.RateDisplay} · {radio.PhyDisplay} · {(radio.Security ?? bss.Security)?.Display ?? "Security not reported"}"
                : $"{radio.Description} · {radio.State} · {radio.RadioStateDisplay}";
            TechnicalText.Text =
                $"Interface {radio.InterfaceId}{Environment.NewLine}BSSID {radio.Bssid}{Environment.NewLine}"
                + $"Connection mode {radio.ConnectionMode} · radio {radio.RadioStateDisplay}{Environment.NewLine}"
                + $"Supported PHY: {string.Join(", ", radio.SupportedPhys ?? [])}{Environment.NewLine}"
                + $"Beacon flags: HE {radio.ConnectedBss?.HeAdvertised == true}, EHT {radio.ConnectedBss?.EhtAdvertised == true}, WPS {radio.ConnectedBss?.WpsAdvertised == true}{Environment.NewLine}"
                + "Nearby data source: cached Windows BSS list, aged from the driver's host timestamps where reported."
                + (radio.Error is null ? string.Empty : Environment.NewLine + "Partial data: " + radio.Error);
        }
    }

    private void ShowSpectrum(WifiRadioInfo? radio)
    {
        _spectrumRadio = radio;
        if (!_spectrumBandPinned && radio?.ConnectedBss is { Band: not WifiBand.Unknown } connected)
        {
            _settingSpectrumBand = true;
            SpectrumBandComboBox.SelectedIndex = connected.Band switch
            {
                WifiBand.TwoPointFourGhz => 0,
                WifiBand.SixGhz => 2,
                _ => 1
            };
            _settingSpectrumBand = false;
        }

        DrawSpectrum();
    }

    private void SpectrumBand_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingSpectrumBand) _spectrumBandPinned = true;
        DrawSpectrum();
    }

    private void DrawSpectrum()
    {
        // SelectionChanged fires while the XAML is still loading, before the chart exists.
        if (SpectrumChart is null || SpectrumSummaryText is null) return;
        var band = SpectrumBandComboBox.SelectedIndex switch
        {
            0 => WifiBand.TwoPointFourGhz,
            2 => WifiBand.SixGhz,
            _ => WifiBand.FiveGhz
        };
        var radio = _spectrumRadio;
        IReadOnlyList<WifiBssInfo> networks = radio is null ? []
            : radio.ConnectedBss is { } own && !radio.Neighbours.Any(item => SameBss(item, own))
                ? [.. radio.Neighbours, own]
                : radio.Neighbours;
        var inBand = networks.Where(item => item.Band == band).ToArray();
        var connected = radio?.ConnectedBss is { } bss && bss.Band == band ? bss : null;
        var overlapping = connected is null ? 0 : inBand.Count(item => !SameBss(item, connected) && connected.Overlaps(item));
        var bandName = ((ComboBoxItem)SpectrumBandComboBox.SelectedItem).Content as string ?? string.Empty;

        var summary = radio is null ? Loc.T("Refresh to draw the networks around you.")
            : inBand.Length == 0 ? Loc.F($"No cached network on {bandName}.")
            : connected is null ? Loc.F($"{inBand.Length} cached network(s) on {bandName}.")
            : overlapping == 0 ? Loc.F($"{inBand.Length} cached network(s) on {bandName}; none overlaps yours.")
            : Loc.F($"{inBand.Length} cached network(s) on {bandName}; {overlapping} overlap yours (orange).");
        SpectrumSummaryText.Text = summary;
        SpectrumChart.Summary = summary;
        SpectrumChart.Show(inBand, band, connected?.Bssid);

        var advice = radio is null || connected is null ? null : ChannelAdvice(radio, connected);
        ChannelAdviceText.Text = advice ?? string.Empty;
        ChannelAdviceText.Visibility = advice is null ? Visibility.Collapsed : Visibility.Visible;

        var age = BeaconAge(inBand, _inventory?.CapturedAt ?? DateTimeOffset.Now);
        BeaconAgeText.Text = age ?? string.Empty;
        BeaconAgeText.Visibility = age is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string? ChannelAdvice(WifiRadioInfo radio, WifiBssInfo connected)
    {
        if (connected.Band == WifiBand.TwoPointFourGhz && WifiRadioAnalyzer.RecommendChannel(radio) is { } channel)
        {
            return channel.AlreadyBest
                ? Loc.F($"Channel {connected.Channel} is already the least busy of 1, 6 and 11 here.")
                : Loc.F($"Least busy channel for your router: {channel.Channel} (you are on {connected.Channel}).");
        }

        if (WifiRadioAnalyzer.RankFiveGhzBlocks(radio) is not [var best, ..]) return null;
        if (best.Current)
        {
            return Loc.F($"Your channels {best.Display} are already the least busy {best.WidthMhz} MHz block here.");
        }

        var text = Loc.F($"Least busy {best.WidthMhz} MHz block: channels {best.Display}. Pick it on the router if it is offered.");
        return best.Dfs
            ? text + " " + Loc.T("It is a DFS block: the router goes quiet for a minute when it detects radar.")
            : text;
    }

    /// <summary>How old the cached beacons are; null when the driver does not stamp them.</summary>
    internal static string? BeaconAge(IEnumerable<WifiBssInfo> networks, DateTimeOffset capturedAt)
    {
        var ages = networks.Select(item => item.LastSeen).OfType<DateTimeOffset>()
            .Select(seen => Math.Max(0, (capturedAt - seen).TotalSeconds)).ToArray();
        if (ages.Length == 0) return null;
        var (newest, oldest) = ((int)ages.Min(), (int)ages.Max());
        return oldest > 120
            ? Loc.F($"Cached beacons are up to {oldest / 60} min old: the map may miss recent changes.")
            : Loc.F($"Cached beacons are {newest}–{oldest} s old.");
    }

    private static bool SameBss(WifiBssInfo first, WifiBssInfo second) =>
        string.Equals(first.Bssid, second.Bssid, StringComparison.OrdinalIgnoreCase);

    public void CancelActiveWork()
    {
        _refreshCancellation?.Cancel();
        _observationCancellation?.Cancel();
    }

    private void ShowAvailability(WifiInventoryResult inventory)
    {
        PermissionCard.Visibility = inventory.LocationPermissionRequired ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetBusy(bool busy, bool observing = false)
    {
        RefreshButton.IsEnabled = !busy;
        InterfaceComboBox.IsEnabled = !busy;
        ObserveButton.IsEnabled = !busy && InterfaceComboBox.SelectedItem is WifiRadioInfo { Connected: true };
        MeasureSpotButton.IsEnabled = ObserveButton.IsEnabled;
        CancelObserveButton.IsEnabled = busy && observing;
    }

    private void SetStatus(string value)
    {
        StatusText.Text = value;
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(StatusText)
            ?? new System.Windows.Automation.Peers.FrameworkElementAutomationPeer(StatusText);
        peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }

    private void OpenLocationSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-location")
            {
                UseShellExecute = true
            });
            SetStatus(Loc.T("Location settings opened. Return here and refresh after changing access."));
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            SetStatus(Loc.F($"Location settings could not be opened: {exception.Message}"));
        }
    }
}
