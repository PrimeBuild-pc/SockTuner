using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using SockTuner.Models;

namespace SockTuner.Services.Collection;

public enum WifiLinkEventKind
{
    Disconnected,
    Reconnected,
    Roamed
}

public sealed record WifiLinkEvent(DateTimeOffset At, WifiLinkEventKind Kind);

/// <summary>What the Wi-Fi events of one session cost: how many, and the worst ping around them.</summary>
public sealed record WifiSessionImpact(int Disconnects, int Roams, double? WorstNearbyMs, int LostNearby)
{
    /// <summary>Probes this long before or after an event count as caused by it.</summary>
    public static readonly TimeSpan Before = TimeSpan.FromSeconds(2), After = TimeSpan.FromSeconds(15);

    public static WifiSessionImpact From(IReadOnlyList<WifiLinkEvent> events, IReadOnlyList<ProbeSample> samples)
    {
        var disruptive = events.Where(item => item.Kind is WifiLinkEventKind.Disconnected or WifiLinkEventKind.Roamed).ToArray();
        var nearby = samples
            .Where(sample => disruptive.Any(item => sample.Timestamp >= item.At - Before && sample.Timestamp <= item.At + After))
            .ToArray();
        var answered = nearby.Select(sample => sample.RoundTripTimeMs).OfType<double>().ToArray();
        return new(
            disruptive.Count(item => item.Kind == WifiLinkEventKind.Disconnected),
            disruptive.Count(item => item.Kind == WifiLinkEventKind.Roamed),
            answered.Length == 0 ? null : answered.Max(),
            nearby.Count(sample => sample.RoundTripTimeMs is null));
    }
}

/// <summary>
/// Listens to the connect, disconnect and roam notifications Windows already raises for its WLAN
/// interfaces. Registering for notifications never starts a scan.
/// </summary>
public sealed class WifiEventMonitor : IDisposable
{
    private const uint SourceNone = 0, SourceAcm = 0x08, SourceMsm = 0x10;
    private const uint AcmConnectionComplete = 10, AcmDisconnected = 21, MsmRoamingEnd = 6;

    private readonly ConcurrentQueue<WifiLinkEvent> _events = new();
    private readonly WlanNotificationCallback _callback;
    private nint _handle;

    private WifiEventMonitor()
    {
        // Held in a field: the native side calls it until Dispose unregisters.
        _callback = OnNotification;
    }

    /// <summary>Starts listening, or returns null when the WLAN service is missing or refuses.</summary>
    public static WifiEventMonitor? TryStart()
    {
        var monitor = new WifiEventMonitor();
        try
        {
            if (WlanOpenHandle(2, nint.Zero, out _, out monitor._handle) != 0) return null;
            if (WlanRegisterNotification(monitor._handle, SourceAcm | SourceMsm, true, monitor._callback, nint.Zero, nint.Zero, out _) == 0)
                return monitor;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }

        monitor.Dispose();
        return null;
    }

    /// <summary>Events seen since the last call, oldest first.</summary>
    public IReadOnlyList<WifiLinkEvent> Drain()
    {
        var drained = new List<WifiLinkEvent>();
        while (_events.TryDequeue(out var item)) drained.Add(item);
        return drained;
    }

    internal static WifiLinkEventKind? Classify(uint source, uint code) => (source, code) switch
    {
        (SourceAcm, AcmDisconnected) => WifiLinkEventKind.Disconnected,
        (SourceAcm, AcmConnectionComplete) => WifiLinkEventKind.Reconnected,
        (SourceMsm, MsmRoamingEnd) => WifiLinkEventKind.Roamed,
        _ => null
    };

    /// <summary>
    /// Whether Windows would send traffic to this address over a Wi-Fi adapter. Connecting a UDP
    /// socket only picks the route and local address; nothing is sent.
    /// </summary>
    public static bool RoutesOverWifi(IPAddress destination)
    {
        try
        {
            using var socket = new Socket(destination.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(destination, 9);
            if (socket.LocalEndPoint is not IPEndPoint local) return false;
            return NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
                adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                && adapter.GetIPProperties().UnicastAddresses.Any(address => address.Address.Equals(local.Address)));
        }
        catch (Exception exception) when (exception is SocketException or NetworkInformationException)
        {
            return false;
        }
    }

    private void OnNotification(nint data, nint context)
    {
        if (data == nint.Zero) return;
        if (Classify((uint)Marshal.ReadInt32(data), (uint)Marshal.ReadInt32(data, 4)) is { } kind)
            _events.Enqueue(new WifiLinkEvent(DateTimeOffset.Now, kind));
    }

    public void Dispose()
    {
        if (_handle == nint.Zero) return;
        WlanRegisterNotification(_handle, SourceNone, true, null, nint.Zero, nint.Zero, out _);
        WlanCloseHandle(_handle, nint.Zero);
        _handle = nint.Zero;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void WlanNotificationCallback(nint data, nint context);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint clientVersion, nint reserved, out uint negotiatedVersion, out nint handle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(nint handle, nint reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanRegisterNotification(
        nint handle, uint notificationSource, [MarshalAs(UnmanagedType.Bool)] bool ignoreDuplicate,
        WlanNotificationCallback? callback, nint context, nint reserved, out uint previousSource);
}
