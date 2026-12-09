using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Services.Collection;

namespace SockTuner.Views;

public partial class NatDiagnosticsView : UserControl
{
    private readonly NatDiagnosticProbe _probe = new();
    private CancellationTokenSource? _cancellation;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<bool>? BusyChanged;

    public NatDiagnosticsView()
    {
        InitializeComponent();
        GameCombo.ItemsSource = GamePortPresets.All;
        GameCombo.SelectedIndex = 0;
        GuidanceGrid.ItemsSource = NatSafetyGuidance.All.Select(row => new NatGuidance(row.Priority,
            Loc.T(row.Action), Loc.T(row.When), Loc.T(row.Risk))).ToArray();
    }

    private PeerNatSession? _peerSession;
    private PeerNatSession? _peerSession6;
    private PairingCode? _hostCode;
    private string? _peerReport;
    private CancellationTokenSource? _peerCancellation;
    private PeerRole SelectedRole => GuestRadio.IsChecked == true ? PeerRole.Guest : PeerRole.Host;

    public void CancelActiveWork()
    {
        _cancellation?.Cancel();
        _peerCancellation?.Cancel();
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelActiveWork();

    private void Game_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (GameCombo.SelectedItem is not GamePortPreset preset) return;
        PortText.Text = preset.SuggestedPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        PresetText.Text = (preset.PublishedUdpPorts.Length == 0 ? "" : Loc.F($"Published UDP ports: {preset.PublishedUdpPorts}. "))
            + Loc.T(preset.Scope) + " " + Loc.T("References reviewed 2026-10-19; verify the publisher's current documentation. These are not instructions to open every listed port.");
        SourceButton.IsEnabled = preset.SourceUrl.Length > 0;
    }

    private void Port_Changed(object sender, TextChangedEventArgs e)
    {
        if (ResultText is null) return;
        ResultText.Text = Loc.T("No UDP test yet.");
        EvidenceGrid.ItemsSource = null;
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortText.Text.Trim(), out var port) || port is < 0 or > 65535)
        {
            ResultText.Text = Loc.T("Choose a UDP port from 1 to 65535, or 0 for a temporary port.");
            return;
        }
        _cancellation = new CancellationTokenSource();
        InputsPanel.IsEnabled = RunButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        EvidenceGrid.ItemsSource = null;
        ResultText.Text = Loc.T("Measuring UDP behavior; this can take up to 35 seconds...");
        BusyChanged?.Invoke(this, true);
        try
        {
            var result = await _probe.RunAsync(port, _cancellation.Token);
            ResultText.Text = result.Failure switch
            {
                NatProbeFailure.PortUnavailable => Loc.T("Local port unavailable — no NAT verdict. Close the game or choose another port explicitly."),
                NatProbeFailure.NoBaseline => Loc.T("No baseline STUN reply — inconclusive, not proof of a blocked game port."),
                NatProbeFailure.NetworkError => Loc.T("Network test unavailable — no NAT verdict."),
                _ => Loc.T(NatGamerReading.Of(result))
            };
            var rows = new List<EvidenceRow>
            {
                new(Loc.T("Local UDP port"), result.LocalPort.ToString(), Loc.T(
                    result.Failure is NatProbeFailure.None or NatProbeFailure.NoBaseline
                        ? "Exclusively bound by SockTuner, not by the game."
                        : "No usable socket measurement; no other port was substituted.")),
                new(Loc.T("Public mapping"), result.PublicEndpoint?.ToString() ?? Loc.T("Not measured"),
                    Loc.T("Observed by STUN. A public mapping does not exclude upstream NAT or prove unsolicited inbound reachability.")),
                new(Loc.T("Mapping across destinations"), Loc.T(result.Mapping switch
                {
                    NatMappingObservation.SameOnTestedDestinations => "Same on tested destinations",
                    NatMappingObservation.ChangedOnTestedDestinations => "Different on tested destinations",
                    _ => "Not measured"
                }), Loc.T("Sampled using the same local socket, with a baseline recheck. Not a universal NAT classification.")),
                new(Loc.T("Reply from another server port"), Loc.T(result.Filtering switch
                {
                    NatFilteringObservation.AlternatePortReceived => "Received before contacting that port",
                    NatFilteringObservation.AlternatePortFiltered => "Missing before contact; received after contact",
                    NatFilteringObservation.Unsupported => "Server did not advertise the required alternate port",
                    NatFilteringObservation.Inconclusive => "Inconclusive",
                    _ => "Not measured"
                }), Loc.T("Missing-before / received-after supports port-dependent filtering on this path. Router and host firewall are not isolated; packet loss remains possible.")),
                new(Loc.T("Game inbound reachability"), Loc.T("Not verified"),
                    Loc.T("No independent unsolicited probe from another IP is available. STUN replies and a game-port preset cannot certify the game's NAT status."))
            };
            if (result.Detail is { } detail)
                rows.Add(new(Loc.T("Detail"), detail, Loc.T("An error is not a closed-port diagnosis.")));
            EvidenceGrid.ItemsSource = rows;
        }
        catch (OperationCanceledException)
        {
            ResultText.Text = Loc.T("UDP test cancelled; no NAT verdict.");
        }
        catch (Exception exception)
        {
            ResultText.Text = Loc.F($"UDP test failed: {exception.Message}");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            InputsPanel.IsEnabled = RunButton.IsEnabled = true;
            CancelButton.IsEnabled = false;
            BusyChanged?.Invoke(this, false);
            StatusChanged?.Invoke(this, ResultText.Text);
        }
    }

    private void ResetPeer()
    {
        _peerSession?.Dispose();
        _peerSession = null;
        _peerSession6?.Dispose();
        _peerSession6 = null;
        _hostCode = null;
        MyCodeText.Text = "";
        PeerCopyButton.IsEnabled = PeerRunButton.IsEnabled = false;
    }

    private void PeerRole_Changed(object sender, RoutedEventArgs e)
    {
        if (PeerStatusText is null || _peerCancellation is not null) return;
        ResetPeer();
        PeerStatusText.Text = "";
    }

    private void PeerCopy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(MyCodeText.Text); PeerStatusText.Text = Loc.T("Code copied."); }
        catch (System.Runtime.InteropServices.ExternalException) { PeerStatusText.Text = Loc.T("Could not copy; select the code and copy it by hand."); }
    }

    private void PeerCancel_Click(object sender, RoutedEventArgs e) => _peerCancellation?.Cancel();

    private void PeerReport_Click(object sender, RoutedEventArgs e)
    {
        if (_peerReport is null) return;
        try { Clipboard.SetText(_peerReport); PeerStatusText.Text = Loc.T("Anonymous result copied: no IP addresses, codes or ports."); }
        catch (System.Runtime.InteropServices.ExternalException) { PeerStatusText.Text = Loc.T("Could not copy; select the code and copy it by hand."); }
    }

    private static string PairingMessage(PairingError error) => Loc.T(error switch
    {
        PairingError.Checksum => "The code has a typing error; copy it again.",
        PairingError.NotPublic => "The code points at a private or local address; ask your friend to create it again.",
        PairingError.Expired => "This code has expired or starts too soon; ask your friend for a new one.",
        PairingError.TooFar => "This code starts too far ahead; ask your friend for a new one.",
        PairingError.OldVersion => "This code comes from an older SockTuner; both of you need the same version.",
        _ => "This is not a SockTuner code."
    });

    private void SetPeerBusy(bool busy)
    {
        InputsPanel.IsEnabled = RunButton.IsEnabled = !busy;
        PeerPrepareButton.IsEnabled = HostRadio.IsEnabled = GuestRadio.IsEnabled = PeerCodeText.IsEnabled = !busy;
        PeerCancelButton.IsEnabled = busy;
        BusyChanged?.Invoke(this, busy);
    }

    private async void PeerPrepare_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortText.Text.Trim(), out var port) || port is < 0 or > 65535)
        {
            PeerStatusText.Text = Loc.T("Choose a UDP port from 1 to 65535, or 0 for a temporary port.");
            return;
        }
        ResetPeer();
        var role = SelectedRole;
        PairingCode? host = null;
        if (role == PeerRole.Guest)
        {
            host = PairingCode.Parse(PeerCodeText.Text, DateTimeOffset.UtcNow.AddSeconds(20), out var error);
            if (host is null) { PeerStatusText.Text = PairingMessage(error); return; }
        }
        _peerCancellation = new CancellationTokenSource();
        SetPeerBusy(true);
        PeerStatusText.Text = Loc.T("Learning your public address...");
        try
        {
            var opened = await PeerNatSession.OpenAsync(role, port, _peerCancellation.Token);
            if (opened.Session is not { } session)
            {
                PeerStatusText.Text = Loc.T(PeerNatReading.Of(new(role, port, opened.Failure)));
                return;
            }
            _peerSession = session;
            _hostCode = host;
            var mine = host is null ? session.CreateHostCode(DateTimeOffset.UtcNow.AddMinutes(3)) : session.AcceptHostCode(host);
            // IPv6 rides along on the same port and secret when this PC has a global address; it is optional on both sides.
            _peerSession6 = PeerNatSession.OpenIpv6(role, session.LocalPort);
            if (_peerSession6 is { } six) mine = mine with { Endpoint6 = six.AcceptHostCode(host ?? mine).Endpoint };
            MyCodeText.Text = mine.Format();
            PeerCopyButton.IsEnabled = PeerRunButton.IsEnabled = true;
            PeerStatusText.Text = Loc.T(role == PeerRole.Host
                ? "Send your code to your friend, paste their reply code, then press Start before the agreed time (about 3 minutes)."
                : "Send this reply code to the host, then press Start. The test begins at the time inside the host's code.");
        }
        catch (OperationCanceledException) { PeerStatusText.Text = Loc.T("Friend test cancelled; no NAT verdict."); }
        catch (Exception exception) { PeerStatusText.Text = Loc.F($"Friend test failed: {exception.Message}"); }
        finally
        {
            _peerCancellation.Dispose();
            _peerCancellation = null;
            SetPeerBusy(false);
        }
    }

    private async void PeerRun_Click(object sender, RoutedEventArgs e)
    {
        if (_peerSession is not { } session) return;
        var role = SelectedRole;
        PairingError error = PairingError.None;
        var peer = role == PeerRole.Guest ? _hostCode : PairingCode.Parse(PeerCodeText.Text, DateTimeOffset.UtcNow, out error);
        if (peer is null) { PeerStatusText.Text = PairingMessage(error); return; }
        _peerCancellation = new CancellationTokenSource();
        EvidenceGrid.ItemsSource = null;
        _peerReport = null;
        SetPeerBusy(true);
        PeerRunButton.IsEnabled = PeerCopyButton.IsEnabled = PeerReportButton.IsEnabled = false;
        ResultText.Text = Loc.T("Friend test running; keep this window open until it finishes.");
        PeerStatusText.Text = Loc.F($"Waiting for the agreed start at {peer.Start.ToLocalTime():HH:mm:ss}; then about two and a half minutes of testing.");
        try
        {
            var run6 = _peerSession6 is { } six && peer.Endpoint6 is { } friend6
                ? six.RunAsync(peer with { Endpoint = friend6 }, _peerCancellation.Token) : null;
            var result = await session.RunAsync(peer, _peerCancellation.Token);
            if (run6 is not null) result = result with { Ipv6 = await run6 };
            ResultText.Text = Loc.T(PeerNatReading.Of(result));
            var measured = result.Failure == PeerNatFailure.None;
            string Seen(bool value) => Loc.T(measured ? (value ? "Received" : "Nothing received") : "Not measured");
            static string Duration(TimeSpan? value) => value is { } v ? Loc.F($"{v.TotalSeconds:0.0} s") : Loc.T("Not measured");
            EvidenceGrid.ItemsSource = new List<EvidenceRow>
            {
                new(Loc.T("Local UDP port"), result.LocalPort.ToString(), Loc.T("Exclusively bound by SockTuner, not by the game.")),
                new(Loc.T("Unsolicited packet from your friend"), Seen(result.ColdInbound),
                    Loc.T("Sent from a port you never contacted, before you sent anything. This is what a game's own NAT check looks for.")),
                new(Loc.T("Both sending from the shared port"), Seen(result.PunchInbound),
                    Loc.T("Shows whether two routers can connect once both sides send first, as peer-to-peer games do.")),
                new(Loc.T("Friend's public port"), Loc.T(!measured || !result.PunchInbound ? "Not measured"
                    : result.PunchSourceMatchesCode ? "Matched their code" : "Differed from their code"),
                    Loc.T("A different port points at your friend's router, not yours.")),
                new(Loc.T("First packet while both sending"), Duration(result.PunchDelay),
                    Loc.T("How long the two routers took to let packets through once both started sending.")),
                new(Loc.T("Clock difference"), Duration(result.ClockOffset),
                    Loc.T(result.ClockSkewed
                        ? "Over 2 seconds: the rounds may not have lined up and the verdict may be wrong. Sync the Windows clock on both PCs (Settings › Time & language › Sync now) and retry."
                        : "Includes the one-way delay. The rounds are timed by each PC's clock, so a large difference would spoil them.")),
                new(Loc.T("Path to your friend"), result.Quality is { MedianMs: { } median, P95Ms: { } p95 } quality
                        ? Loc.F($"{median:0} ms median, {p95:0} ms P95, {quality.JitterMs ?? 0:0.0} ms jitter") : Loc.T("Not measured"),
                    result.Quality is not null ? Loc.T("Round trip over the direct path between your two homes, measured from your end.")
                        : result.QualityDetail ?? Loc.T("Needs packets from your friend while both were sending; nothing to measure.")),
                new(Loc.T("Packet loss on the path"), result.Quality is { DownloadLossPercent: { } back } lossy
                        ? Loc.F($"{lossy.UploadLossPercent:0.0} % to your friend, {back:0.0} % back") : Loc.T("Not measured"),
                    Loc.T("Lost packets in each direction while measuring. Peer-to-peer games and voice chat use this same kind of path.")),
                new(Loc.T("IPv6 direct path"), Loc.T(PeerNatReading.Ipv6Reading(result)),
                    Loc.T("IPv6 usually has no NAT: this shows whether the router's IPv6 firewall lets your friend's packets in. Games that support IPv6 can use this path.")),
                new(Loc.T("Windows Firewall"), Loc.T("Not checked"),
                    Loc.T("If nothing arrived, security software on this PC may have blocked it; allow SockTuner inbound and retry."))
            };
            if (result.Detail is { } detail) PeerStatusText.Text = detail;
            _peerReport = PeerNatReading.Report(result, AppVersion(), Environment.OSVersion.Version.ToString());
            PeerReportButton.IsEnabled = true;
        }
        catch (OperationCanceledException) { ResultText.Text = Loc.T("Friend test cancelled; no NAT verdict."); }
        catch (Exception exception) { ResultText.Text = Loc.F($"Friend test failed: {exception.Message}"); }
        finally
        {
            // A code is single-use: its secret and start time belong to this run only.
            _peerCancellation.Dispose();
            _peerCancellation = null;
            ResetPeer();
            SetPeerBusy(false);
            StatusChanged?.Invoke(this, ResultText.Text);
        }
    }

    private void Source_Click(object sender, RoutedEventArgs e)
    {
        if (GameCombo.SelectedItem is not GamePortPreset { SourceUrl.Length: > 0 } preset) return;
        try { Process.Start(new ProcessStartInfo(preset.SourceUrl) { UseShellExecute = true }); }
        catch (Exception exception) { ResultText.Text = Loc.F($"Could not open reference: {exception.Message}"); }
    }

    private static string AppVersion() => typeof(App).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "development";

    private sealed record EvidenceRow(string Observation, string Result, string Meaning);
}
