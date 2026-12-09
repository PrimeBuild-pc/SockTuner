using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;

namespace SockTuner;

/// <summary>
/// Games › Play extras: the always-on-top overlay, the notification-area icon with alerts, and the
/// Windows Update cap while a game runs (through the tuning plan, never written directly).
/// </summary>
public partial class MainWindow
{
    private const string UpdatesLimitSetting = "delivery-optimization.background-bandwidth";
    private const string UpdatesLimitPercent = "10";

    private Window? _overlay;
    private TextBlock? _overlayText;
    private System.Windows.Forms.NotifyIcon? _tray;
    private DateTimeOffset _lastGameAlert = DateTimeOffset.MinValue;

    /// <summary>The value the cap replaced (null: none was set), while SockTuner's cap is on.</summary>
    private (string? Before, string GameId)? _updatesLimit;

    private void ConnectExtras()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(Loc.T("Find the game server"), null, (_, _) => { ShowFromTray(); FindGameServer_Click(this, new RoutedEventArgs()); });
        menu.Items.Add(Loc.T("Turn off the region filter"), null, async (_, _) => { ShowFromTray(); await TurnOffRegionFilterAsync(); });
        menu.Items.Add(Loc.T("Open SockTuner"), null, (_, _) => ShowFromTray());
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = Environment.ProcessPath is { } path ? System.Drawing.Icon.ExtractAssociatedIcon(path) : null,
            Text = "SockTuner",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
        Closed += (_, _) =>
        {
            _tray?.Dispose();
            _overlay?.Close();
        };
    }

    private void ShowFromTray()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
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
        if (_updatesLimit is not null)
        {
            await RestoreUpdatesLimitAsync();
            return;
        }

        if (_runningGame is not { } running)
        {
            LimitUpdatesText.Text = Loc.T("Start a game from the list first: the cap is meant for while you play.");
            return;
        }

        var before = ReadUpdatesLimit();
        if (await ApplyUpdatesLimitAsync(UpdatesLimitPercent))
        {
            _updatesLimit = (before, running.Game.Id);
            LimitUpdatesText.Text = Loc.F($"Windows Update background downloads are capped at {UpdatesLimitPercent} % until {running.Game.Name} closes.");
            LimitUpdatesButton.Content = Loc.T("Remove the cap");
        }
    }

    /// <summary>Called by the game watcher: the game the cap was set for has closed.</summary>
    private async Task RestoreUpdatesLimitAsync()
    {
        if (_updatesLimit is not { } limit) return;
        if (!await ApplyUpdatesLimitAsync(limit.Before)) return;
        _updatesLimit = null;
        LimitUpdatesButton.Content = Loc.T("Limit while I play");
        LimitUpdatesText.Text = Loc.T("The Windows Update cap was removed; the previous setting is back.");
    }

    private async Task<bool> ApplyUpdatesLimitAsync(string? value)
    {
        if (TuningPlan.PendingDeviceChangeCount > 0)
        {
            LimitUpdatesText.Text = Loc.T("The tuning plan has other changes waiting. Apply or discard them first.");
            return false;
        }

        if (TuningPlan.ProposeDeviceChanges([new ChangeRequest(UpdatesLimitSetting, null, value, ChangeSource.Manual)]) != 1)
        {
            LimitUpdatesText.Text = Loc.T("The change was refused.");
            return false;
        }

        await TuningPlan.PreviewAsync();
        if (TuningPlan.PreparedPlan is not { Changes.Count: > 0 })
        {
            TuningPlan.ClearProposals();
            return true; // already in that state
        }

        var applied = await TuningPlan.ApplyAsync(string.Empty);
        if (!applied) LimitUpdatesText.Text = Loc.T("Nothing was changed. See the tuning plan for details.");
        ShowRecoveryState();
        return applied;
    }

    private static string? ReadUpdatesLimit()
    {
        var definition = SettingCatalog.Get(UpdatesLimitSetting);
        using var key = Registry.LocalMachine.OpenSubKey(definition.RegistryPath);
        return key?.GetValue(definition.ValueName) is int value ? ((uint)value).ToString(CultureInfo.InvariantCulture) : null;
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
