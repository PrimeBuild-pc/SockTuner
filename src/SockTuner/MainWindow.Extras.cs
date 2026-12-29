using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;

namespace SockTuner;

/// <summary>
/// Games › Play extras: the always-on-top overlay, the notification-area icon with alerts, and the
/// Windows Update cap while a game runs (through the tuning plan, never written directly).
/// </summary>
public partial class MainWindow
{
    private const string UpdatesLimitSetting = SettingCatalog.DeliveryOptimizationBackgroundBandwidth;
    private const string UpdatesLimitPercent = "10";

    private Window? _overlay;
    private TextBlock? _overlayText;
    private System.Windows.Forms.NotifyIcon? _tray;
    private DateTimeOffset _lastGameAlert = DateTimeOffset.MinValue;
    private WindowState _stateBeforeMinimize = WindowState.Normal;
    private bool _quitRequested;
    private bool _trayHintShown;

    private TransactionAuditEntry? _updatesLimit;
    private int? _updatesLimitProcessId;
    private bool _updatesLimitBusy;
    private bool _closeAfterUpdatesLimit;

    private void ConnectExtras()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip
        {
            RightToLeft = Loc.IsRightToLeft ? System.Windows.Forms.RightToLeft.Yes : System.Windows.Forms.RightToLeft.No
        };
        menu.Items.Add(Loc.T("Find the game server"), null, (_, _) => { ShowFromTray(); FindGameServer_Click(this, new RoutedEventArgs()); });
        menu.Items.Add(Loc.T("Turn off the region filter"), null, async (_, _) => { ShowFromTray(); await TurnOffRegionFilterAsync(); });
        menu.Items.Add(Loc.T("Open SockTuner"), null, (_, _) => ShowFromTray());
        menu.Items.Add(Loc.T("Quit SockTuner"), null, (_, _) => { _quitRequested = true; Close(); });
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = Environment.ProcessPath is { } path ? System.Drawing.Icon.ExtractAssociatedIcon(path) : null,
            Text = "SockTuner",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
        TuningPlan.Applied += (_, _) =>
        {
            if (!_updatesLimitBusy) RefreshUpdatesLimit();
        };
        RefreshUpdatesLimit();
        Closed += (_, _) =>
        {
            _tray?.Dispose();
            _overlay?.Close();
        };
    }

    internal void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = _stateBeforeMinimize;
        Activate();
    }

    /// <summary>The start-with-Windows path: no focus taken, and only the icon when the user keeps it there.</summary>
    internal void ShowMinimized(bool trayOnly)
    {
        _stateBeforeMinimize = WindowState;
        ShowActivated = false;
        WindowState = WindowState.Minimized;
        // Hidden only once loaded, because loading is what reads the inventory and starts the watchers.
        if (trayOnly) Loaded += (_, _) => Hide();
        Show();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        if (WindowState != WindowState.Minimized) _stateBeforeMinimize = WindowState;
        base.OnStateChanged(e);
    }

    /// <summary>Feeds the overlay, the tray tooltip and, during a session, the alerts.</summary>
    private void ShowGameExtras(ProbeStatistics statistics, ProbeStatistics? burst)
    {
        var ping = statistics.MedianMs is { } median ? $"{median:0} ms" : "—";
        var line = Loc.F($"{ping} · {statistics.LossPercent:0.#}% loss · {_gameRegion ?? _gameServer?.Address.ToString() ?? "—"}");
        if (_overlayText is not null) _overlayText.Text = line;
        // NotifyIcon text is capped at 127 characters by Windows.
        var tip = $"SockTuner · {line}";
        if (_tray is not null) _tray.Text = tip.Length > 127 ? tip[..127] : tip;

        if (burst is null || GameAlertsCheck.IsChecked != true) return;
        var now = DateTimeOffset.Now;
        if (GameAlerts.Reason(burst, _lastGameAlert, now) is not { } reason) return;
        _lastGameAlert = now;
        _tray?.ShowBalloonTip(5000, Loc.T("Connection problem during your match"), Loc.T(reason), System.Windows.Forms.ToolTipIcon.Warning);
    }

    private void Overlay_Changed(object sender, RoutedEventArgs e)
    {
        if (OverlayToggle.IsChecked != true)
        {
            _overlay?.Hide();
            return;
        }

        if (_overlay is null)
        {
            _overlayText = new TextBlock { Text = Loc.T("Not measured yet"), FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 6, 12, 6) };
            _overlayText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            var border = new Border { CornerRadius = new CornerRadius(6), Child = _overlayText };
            border.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
            _overlay = new Window
            {
                Title = "SockTuner overlay",
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                Left = 24,
                Top = 24,
                Content = border
            };
            // Drag anywhere to move it; it never takes keyboard focus from the game.
            _overlay.MouseLeftButtonDown += (_, args) => { if (args.ButtonState == MouseButtonState.Pressed) _overlay.DragMove(); };
        }

        _overlay.Opacity = OverlayOpacitySlider.Value;
        _overlay.Show();
    }

    private void OverlayOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_overlay is not null) _overlay.Opacity = e.NewValue;
    }

    private async void LimitUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_updatesLimitBusy) return;
        RefreshUpdatesLimit();
        if (_updatesLimit is not null)
        {
            await RestoreUpdatesLimitAsync(confirm: true);
            return;
        }

        if (_runningGame is not { } running)
        {
            LimitUpdatesText.Text = Loc.T("Start a game from the list first: the cap is meant for while you play.");
            return;
        }

        _updatesLimitBusy = true;
        LimitUpdatesButton.IsEnabled = false;
        try
        {
            LimitUpdatesText.Text = Loc.T("Nothing was changed. See the tuning plan for details.");
            var applied = await TuningPlan.ApplyTemporaryChangeAsync(
                new ChangeRequest(UpdatesLimitSetting, null, UpdatesLimitPercent, ChangeSource.TemporaryGameLimit),
                status => LimitUpdatesText.Text = status);
            RefreshUpdatesLimit();
            if (applied && _updatesLimit is not null)
            {
                _updatesLimitProcessId = running.ProcessId;
                LimitUpdatesText.Text = Loc.F($"Windows Update background downloads are capped at {UpdatesLimitPercent} % until {running.Game.Name} closes.");
            }
            ShowRecoveryState();
        }
        finally
        {
            CompleteUpdatesLimitOperation();
        }
        WatchRunningGame();
    }

    private async Task RestoreUpdatesLimitAsync(bool confirm)
    {
        if (_updatesLimitBusy || _updatesLimit is not { } limit) return;
        _updatesLimitBusy = true;
        LimitUpdatesButton.IsEnabled = false;
        try
        {
            var restored = await TuningPlan.RollbackAsync(limit, confirm, refreshPlan: false);
            RefreshUpdatesLimit();
            if (restored && _updatesLimit is null)
                LimitUpdatesText.Text = Loc.T("The Windows Update cap was removed; the previous setting is back.");
            ShowRecoveryState();
        }
        finally
        {
            CompleteUpdatesLimitOperation();
        }
    }

    private void CloseWithUpdatesLimit(object? sender, CancelEventArgs args)
    {
        if (!_quitRequested && !App.IsQuitting && AppPreferences.Load().KeepInTray)
        {
            args.Cancel = true;
            SaveWindowGeometry();
            // WPF does not allow Hide while Closing is still running.
            Dispatcher.BeginInvoke(HideToTray);
            return;
        }

        if (_updatesLimitBusy || (_updatesLimitProcessId is not null && _updatesLimit is not null))
        {
            args.Cancel = true;
            _closeAfterUpdatesLimit = true;
            if (!_updatesLimitBusy)
            {
                // A declined elevation leaves this operation in the journal for recovery at next launch.
                _updatesLimitProcessId = null;
                _ = RestoreUpdatesLimitAsync(confirm: false);
            }
            return;
        }

        CancelActiveWork();
        SaveWindowGeometry();
    }

    private void HideToTray()
    {
        Hide();
        if (_trayHintShown) return;
        _trayHintShown = true;
        _tray?.ShowBalloonTip(5000, "SockTuner", Loc.T("SockTuner is still running. Quit it from this icon."), System.Windows.Forms.ToolTipIcon.Info);
    }

    private void CompleteUpdatesLimitOperation()
    {
        _updatesLimitBusy = false;
        LimitUpdatesButton.IsEnabled = true;
        if (!_closeAfterUpdatesLimit) return;

        _closeAfterUpdatesLimit = false;
        Dispatcher.BeginInvoke(Close);
    }

    private void RefreshUpdatesLimit()
    {
        var previousId = _updatesLimit?.Id;
        _updatesLimit = TuningPlan.LatestReversibleApply(entry => entry.Changes is [var change]
            && change.SettingId == UpdatesLimitSetting && change.Source == ChangeSource.TemporaryGameLimit);
        if (_updatesLimit?.Id != previousId) _updatesLimitProcessId = null;
        LimitUpdatesButton.Content = Loc.T(_updatesLimit is null ? "Limit while I play" : "Remove the cap");
        if (_updatesLimit is not null && _updatesLimitProcessId is null)
            LimitUpdatesText.Text = Loc.T("A temporary Windows Update limit is waiting for recovery. Restore the previous setting here.");
        else if (_updatesLimit is null && previousId is not null)
            LimitUpdatesText.Text = Loc.T("Background updates can slow a match. Start a game to limit them.");
    }
}

/// <summary>When a 5-second session burst deserves a notification.</summary>
public static class GameAlerts
{
    public const double LossPercent = 2;
    public const double JitterMs = 20;
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);

    /// <summary>The reason to notify now, or null: below both limits, or still inside the cooldown.</summary>
    public static string? Reason(ProbeStatistics burst, DateTimeOffset lastAlert, DateTimeOffset now)
    {
        if (now - lastAlert < Cooldown || burst.Sent == 0) return null;
        if (burst.LossPercent > LossPercent) return "Packets are being lost on the way to the game server.";
        if (burst.JitterMs is { } jitter && jitter > JitterMs) return "Ping to the game server is jumping around.";
        return null;
    }
}
