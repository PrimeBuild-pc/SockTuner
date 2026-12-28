using System.IO;
using System.Windows;
using System.Windows.Controls;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Collection;
using SockTuner.Views.Controls;

namespace SockTuner.Views;

/// <summary>Home network › Devices: who is on the network, and which app on this PC is using it.</summary>
public partial class DevicesView : UserControl
{
    /// <summary>One row of the device list; <see cref="Name"/> is the only editable cell.</summary>
    public sealed class DeviceRow(LanDevice device, string name)
    {
        public LanDevice Device { get; } = device;
        public string Name { get; set; } = name;
        public string Shown { get; set; } = name;
        public string Vendor => Device.Vendor ?? Loc.T("Unknown maker");
        public string Address => Device.Address;
        public string Mac => Device.Mac;
        public string Glyph => DeviceKinds.Glyph(Device.Kind);
        public string KindName => Loc.T(DeviceKinds.DisplayName(Device.Kind));
        public string Model => Device.Model ?? string.Empty;
        public string Ipv6 => string.Join(Environment.NewLine, Device.Ipv6 ?? []);
    }

    private bool _busy;

    public DevicesView() => InitializeComponent();

    /// <summary>A line for the window's log.</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>The name shown for a device: the user's, else what the device calls itself, else its role.</summary>
    public static string DisplayName(LanDevice device, IReadOnlyDictionary<string, string> names) =>
        names.TryGetValue(device.Mac, out var name) ? name
        : device.IsSelf ? Loc.T("This PC")
        : device.IsGateway ? Loc.T("Router")
        : device.Announced?.FriendlyName ?? device.HostName ?? device.Announced?.HostName ?? Loc.T("Unnamed device");

    private async void ScanDevices_Click(object sender, RoutedEventArgs e) => await ScanAsync(CancellationToken.None);

    /// <summary>Finds the devices and draws the map; true when the scan finished. Home's single check awaits it.</summary>
    public async Task<bool> ScanAsync(CancellationToken cancellationToken)
    {
        if (_busy) return false;
        _busy = true;
        ScanDevicesButton.IsEnabled = AppTrafficButton.IsEnabled = false;
        DevicesStatusText.Text = Loc.T("Looking for devices…");
        try
        {
            var progress = new Progress<int>(done => DevicesStatusText.Text = Loc.F($"Looking for devices… {done} of 254 addresses"));
            var devices = await LocalNetworkScanner.ScanAsync(progress, cancellationToken);
            var names = DeviceNameStore.Load();
            var rows = devices.Select(device => new DeviceRow(device, DisplayName(device, names))).ToList();
            DevicesGrid.ItemsSource = rows;
            ShowMap(rows);
            DevicesStatusText.Text = devices.Count == 0
                ? Loc.T("No local network with a router was found.")
                : Loc.F($"{devices.Count} devices answered. Devices that sleep or ignore ARP may be missing.");
            StatusChanged?.Invoke(this, $"Device scan: {devices.Count} devices");
            LastCheckedText.Text = Loc.F($"Last checked at {DateTime.Now:HH:mm}.");
            return true;
        }
        catch (OperationCanceledException)
        {
            DevicesStatusText.Text = Loc.T("The device scan was cancelled.");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException
            or System.Net.Sockets.SocketException)
        {
            DevicesStatusText.Text = Loc.F($"The device scan failed: {exception.Message}");
        }
        finally
        {
            _busy = false;
            ScanDevicesButton.IsEnabled = AppTrafficButton.IsEnabled = true;
        }

        return false;
    }

    private void ShowMap(IEnumerable<DeviceRow> rows)
    {
        var list = rows.ToList();
        DeviceMap.RouterLabel = list.FirstOrDefault(row => row.Device.IsGateway)?.Name ?? Loc.T("Router");
        DeviceMap.InternetLabel = Loc.T("Internet");
        DeviceMap.Nodes = [.. list.Where(row => !row.Device.IsGateway)
            .Select(row => new NetworkMapNode(row.Name, row.Device.Model ?? row.Device.Vendor ?? row.Address, row.Device.IsSelf, row.Glyph))];
    }

    private void DevicesGrid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.Row.Item is not DeviceRow row || e.EditingElement is not TextBox box)
            return;
        var name = box.Text.Trim();
        if (name == row.Shown) return;
        try
        {
            DeviceNameStore.Set(row.Mac, name);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DevicesStatusText.Text = Loc.F($"The name could not be saved: {exception.Message}");
            return;
        }

        row.Name = row.Shown = name.Length == 0 ? DisplayName(row.Device, DeviceNameStore.Load()) : name;
        Dispatcher.BeginInvoke(() =>
        {
            DevicesGrid.Items.Refresh();
            ShowMap(DevicesGrid.Items.OfType<DeviceRow>());
        });
    }

    private async void AppTraffic_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        ScanDevicesButton.IsEnabled = AppTrafficButton.IsEnabled = false;
        AppTrafficStatusText.Text = Loc.T("Counting each app's traffic for 10 seconds…");
        try
        {
            var response = await new HostActionClient().ExecuteAsync(
                new HostActionRequest(Guid.NewGuid(), HostActionKind.CaptureAppTraffic, 10), CancellationToken.None);
            if (!response.Success)
            {
                AppTrafficStatusText.Text = Loc.F($"The measurement failed: {response.Error}");
                return;
            }

            var apps = AppTrafficSample.ByApp(response.Apps ?? []);
            AppTrafficGrid.ItemsSource = apps;
            AppTrafficStatusText.Text = apps.Count == 0
                ? Loc.T("No app used the network during those 10 seconds.")
                : Loc.F($"Busiest: {apps[0].Name}, {apps[0].DownloadMbps:0.0} Mbps down and {apps[0].UploadMbps:0.0} Mbps up.");
            if (response.LostEvents > 0)
                AppTrafficStatusText.Text += " " + Loc.F($"Windows dropped {response.LostEvents} trace events during the measurement, so the real figures may be higher.");
        }
        catch (ElevatedWorkerDeclinedException)
        {
            AppTrafficStatusText.Text = Loc.T("Administrator rights were declined; nothing was read.");
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or InvalidDataException or InvalidOperationException)
        {
            AppTrafficStatusText.Text = Loc.F($"The measurement failed: {exception.Message}");
        }
        finally
        {
            _busy = false;
            ScanDevicesButton.IsEnabled = AppTrafficButton.IsEnabled = true;
        }
    }
}
