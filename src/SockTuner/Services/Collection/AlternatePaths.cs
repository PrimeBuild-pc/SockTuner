using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using SockTuner.Models;

namespace SockTuner.Services.Collection;

public enum PathKind { Direct, Line, Warp, WireGuard, Tailscale, ZeroTier }

/// <summary>One way out of this PC: the interface and the IPv4 address packets leave from.</summary>
public sealed record NetworkPath(PathKind Kind, string Name, string Interface, IPAddress Source);

/// <summary>A path's measurement to the same target.</summary>
public sealed record PathMeasurement(NetworkPath Path, ProbeStatistics Statistics)
{
    public string Name => Path.Name;
    public string Interface => Path.Interface;
    public string Median => Statistics.MedianMs is { } value ? $"{value:0} ms" : "—";
    public string P95 => Statistics.P95Ms is { } value ? $"{value:0} ms" : "—";
    public string Jitter => Statistics.JitterMs is { } value ? $"{value:0.0} ms" : "—";
    public string Loss => $"{Statistics.LossPercent:0.#} %";
}

/// <summary>
/// Finds the paths already on this PC (the connection Windows uses, any other line with its own gateway
/// such as Wi-Fi next to Ethernet or a tethered phone, Cloudflare WARP, WireGuard, Tailscale, ZeroTier) and pings one target through each by binding the source address, so Windows sends from
/// that interface. Installs, starts and stops nothing: a VPN that is off is simply not listed.
/// </summary>
public static class AlternatePaths
{
    /// <summary>The tunnel an adapter belongs to, from its name or driver description; null for anything else.</summary>
    public static PathKind? Classify(string name, string description)
    {
        var text = $"{name} {description}";
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("Cloudflare WARP") || Has("CloudflareWARP")) return PathKind.Warp;
        if (Has("Tailscale")) return PathKind.Tailscale;
        if (Has("ZeroTier")) return PathKind.ZeroTier;
        if (Has("WireGuard")) return PathKind.WireGuard;
        return null;
    }

    /// <summary>A second physical line, named by what the user plugged in.</summary>
    public static string LineName(NetworkInterfaceType type, string description) =>
        type is NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2
            || description.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase)
            || description.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
            ? "Phone or mobile data"
            : type == NetworkInterfaceType.Wireless80211 ? "Wi-Fi" : "Ethernet";

    /// <summary>The local address Windows would send from towards <paramref name="destination"/>; a UDP connect sends nothing.</summary>
    public static IPAddress? LocalAddressFor(IPAddress destination)
    {
        try
        {
            using var socket = new Socket(destination.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(destination, 9);
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>
    /// Every way out. The line Windows picks towards <paramref name="target"/> is <see cref="PathKind.Direct"/>
    /// (the first line with a gateway when no target is given); other lines with a gateway are <see cref="PathKind.Line"/>.
    /// </summary>
    public static IReadOnlyList<NetworkPath> Detect(IPAddress? target = null)
    {
        var preferred = target is null ? null : LocalAddressFor(target);
        var paths = new List<NetworkPath>();
        var lines = new List<(NetworkPath Path, bool Preferred)>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var properties = adapter.GetIPProperties();
            if (properties.UnicastAddresses.Select(item => item.Address)
                    .FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork) is not { } source)
                continue;

            var kind = Classify(adapter.Name, adapter.Description);
            if (kind is { } tunnel)
            {
                paths.Add(new NetworkPath(tunnel, Display(tunnel), adapter.Name, source));
            }
            else if (properties.GatewayAddresses.Any(item => item.Address.AddressFamily == AddressFamily.InterNetwork && !item.Address.Equals(IPAddress.Any)))
            {
                lines.Add((new NetworkPath(PathKind.Line, LineName(adapter.NetworkInterfaceType, adapter.Description), adapter.Name, source),
                    properties.UnicastAddresses.Any(item => item.Address.Equals(preferred))));
            }
        }
        var direct = lines.FindIndex(line => line.Preferred) is var index and >= 0 ? index : 0;
        paths.AddRange(lines.Select((line, i) => i == direct ? line.Path with { Kind = PathKind.Direct, Name = Display(PathKind.Direct) } : line.Path));
        return [.. paths.OrderBy(path => path.Kind)];
    }

    public static string Display(PathKind kind) => kind switch
    {
        PathKind.Direct => "Direct",
        PathKind.Warp => "Cloudflare WARP",
        _ => kind.ToString()
    };

    /// <summary>
    /// Pings <paramref name="target"/> through every path in turn, <paramref name="rounds"/> times, so a
    /// passing spike hits all paths alike instead of deciding the comparison.
    /// </summary>
    public static async Task<IReadOnlyList<PathMeasurement>> MeasureAsync(IReadOnlyList<NetworkPath> paths, IPAddress target,
        int rounds, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var samples = paths.ToDictionary(path => path, _ => new List<ProbeSample>());
        for (var round = 0; round < rounds; round++)
        {
            foreach (var path in paths)
            {
                var rtt = await Task.Run(() => Ping(path.Source, target), cancellationToken);
                samples[path].Add(new ProbeSample(DateTimeOffset.UtcNow, rtt, rtt is null ? "No reply" : null));
            }
            progress?.Report(round + 1);
            await Task.Delay(200, cancellationToken);
        }
        return [.. paths.Select(path => new PathMeasurement(path, ProbeStatistics.Calculate(path.Name, target.ToString(), samples[path])))];
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern IntPtr IcmpCreateFile();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern bool IcmpCloseHandle(IntPtr handle);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint IcmpSendEcho2Ex(IntPtr handle, IntPtr evt, IntPtr apcRoutine, IntPtr apcContext,
        uint sourceAddress, uint destinationAddress, byte[] requestData, ushort requestSize, IntPtr requestOptions,
        byte[] replyBuffer, uint replySize, uint timeout);

    /// <summary>One echo from <paramref name="source"/>; the round trip in ms, or null on no reply. Windows reports whole milliseconds.</summary>
    private static double? Ping(IPAddress source, IPAddress target)
    {
        var handle = IcmpCreateFile();
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return null;
        try
        {
            var data = new byte[32];
            var reply = new byte[128 + data.Length];
            var count = IcmpSendEcho2Ex(handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                BitConverter.ToUInt32(source.GetAddressBytes()), BitConverter.ToUInt32(target.GetAddressBytes()),
                data, (ushort)data.Length, IntPtr.Zero, reply, (uint)reply.Length, 1000);
            // ICMP_ECHO_REPLY: Address (4), Status (4), RoundTripTime (4) …; status 0 is IP_SUCCESS.
            return count > 0 && BitConverter.ToUInt32(reply, 4) == 0 ? BitConverter.ToUInt32(reply, 8) : null;
        }
        finally { IcmpCloseHandle(handle); }
    }
}

/// <summary>
/// The one-line answer for the path table. An alternative wins only when its median is at least
/// <see cref="MinimumGainMs"/> lower than direct (Windows reports whole milliseconds, so a 1–2 ms
/// gap is noise) and it is no worse at the 95th percentile or on loss.
/// </summary>
public static class PathComparison
{
    public const double MinimumGainMs = 3;

    public static (PathMeasurement? Winner, double GainMs) Best(IReadOnlyList<PathMeasurement> measurements)
    {
        var direct = measurements.FirstOrDefault(item => item.Path.Kind == PathKind.Direct)?.Statistics;
        var alternatives = measurements.Where(item => item.Path.Kind != PathKind.Direct && item.Statistics.MedianMs is not null);
        if (direct?.MedianMs is not { } directMedian)
        {
            var reachable = alternatives.OrderBy(item => item.Statistics.MedianMs).FirstOrDefault();
            return (reachable, 0);
        }

        var winner = alternatives
            .Where(item => item.Statistics.LossPercent <= direct.LossPercent
                && (item.Statistics.P95Ms ?? double.MaxValue) <= (direct.P95Ms ?? double.MaxValue))
            .OrderBy(item => item.Statistics.MedianMs)
            .FirstOrDefault();
        var gain = winner is null ? 0 : directMedian - winner.Statistics.MedianMs!.Value;
        return gain >= MinimumGainMs ? (winner, gain) : (null, 0);
    }
}
