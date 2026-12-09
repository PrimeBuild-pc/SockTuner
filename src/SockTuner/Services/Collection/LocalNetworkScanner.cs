using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace SockTuner.Services.Collection;

/// <summary>One device that answered on the local network, with what it announced about itself and its IPv6 addresses.</summary>
public sealed record LanDevice(string Address, string Mac, string? Vendor, string? HostName, bool IsGateway, bool IsSelf,
    DeviceAnnouncement? Announced = null, IReadOnlyList<string>? Ipv6 = null)
{
    public DeviceKind Kind => DeviceKinds.Classify(IsGateway, IsSelf, Vendor, HostName, Announced);

    /// <summary>Maker and model as the device reports them, else null.</summary>
    public string? Model => Announced is { } announced
        ? string.Join(' ', new[] { announced.Manufacturer, announced.Model }.OfType<string>().Distinct()) is { Length: > 0 } text ? text : null
        : null;
}

/// <summary>IEEE MA-L registry (bundled, offline): the first three bytes of a MAC name its maker.</summary>
public sealed class OuiDirectory
{
    private readonly Dictionary<string, string> _vendors;

    private OuiDirectory(Dictionary<string, string> vendors) => _vendors = vendors;

    private static readonly Lazy<OuiDirectory> Embedded = new(() =>
    {
        using var stream = typeof(OuiDirectory).Assembly.GetManifestResourceStream("SockTuner.Assets.geo.oui.txt.gz")
            ?? throw new InvalidDataException("The bundled OUI list is missing.");
        using var reader = new StreamReader(new GZipStream(stream, CompressionMode.Decompress), Encoding.UTF8);
        return Read(reader);
    });

    public static OuiDirectory Shared => Embedded.Value;

    /// <summary>Lines of "AABBCC&lt;tab&gt;Vendor name".</summary>
    public static OuiDirectory Read(TextReader reader)
    {
        var vendors = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            var tab = line.IndexOf('\t');
            if (tab == 6) vendors[line[..6]] = line[7..];
        }
        return new OuiDirectory(vendors);
    }

    /// <summary>The maker of a MAC in any common spelling; null for unknown or locally administered (randomised) MACs.</summary>
    public string? Vendor(string mac)
    {
        var hex = new string([.. mac.Where(Uri.IsHexDigit)]).ToUpperInvariant();
        if (hex.Length < 6) return null;
        // Bit 1 of the first byte marks a locally administered address: phones randomise these, no maker.
        if ((Convert.ToByte(hex[..2], 16) & 0x02) != 0) return null;
        return _vendors.GetValueOrDefault(hex[..6]);
    }
}

/// <summary>
/// On-demand discovery of the devices on this PC's own /24: an ARP request per address (at most
/// <see cref="Concurrency"/> at a time), then reverse DNS and a NetBIOS name query for the ones that
/// answered, an mDNS query and an SSDP search answered by unicast, and Windows' IPv6 neighbour
/// cache. Sends nothing outside the local subnet, scans no port and changes nothing.
/// </summary>
public static class LocalNetworkScanner
{
    private const int Concurrency = 16;
    private static readonly TimeSpan NameTimeout = TimeSpan.FromMilliseconds(800);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destination, uint source, byte[] macAddress, ref int length);

    /// <summary>The IPv4 address of the interface that carries the default route, its gateway, and the /24 to scan.</summary>
    public static (IPAddress Self, IPAddress? Gateway)? LocalInterface()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var properties = adapter.GetIPProperties();
            var gateway = properties.GatewayAddresses.Select(item => item.Address)
                .FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork && !item.Equals(IPAddress.Any));
            if (gateway is null) continue;
            var self = properties.UnicastAddresses.Select(item => item.Address)
                .FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork);
            if (self is not null) return (self, gateway);
        }
        return null;
    }

    /// <summary>Every host address of the /24 that holds <paramref name="self"/>, .1 to .254.</summary>
    public static IEnumerable<IPAddress> Subnet(IPAddress self)
    {
        var bytes = self.GetAddressBytes();
        for (var host = 1; host <= 254; host++)
            yield return new IPAddress([bytes[0], bytes[1], bytes[2], (byte)host]);
    }

    public static async Task<IReadOnlyList<LanDevice>> ScanAsync(IProgress<int>? progress, CancellationToken cancellationToken)
    {
        if (LocalInterface() is not var (self, gateway))
            return [];

        var found = new System.Collections.Concurrent.ConcurrentBag<(IPAddress Address, string Mac)>();
        var done = 0;
        // On a subnet wider than /24 the router can sit outside this PC's /24: ask it too.
        var targets = Subnet(self).Append(gateway).OfType<IPAddress>().Distinct();
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = cancellationToken },
            (address, _) =>
            {
                if (address.Equals(self)) found.Add((address, LocalMac(self)));
                else if (Arp(address) is { } mac) found.Add((address, mac));
                progress?.Report(Math.Min(254, Interlocked.Increment(ref done)));
                return ValueTask.CompletedTask;
            });

        var listen = TimeSpan.FromSeconds(2.5);
        var mdns = Announcements(() => MdnsDiscovery.QueryAsync(self, listen, cancellationToken));
        var ssdp = Announcements(() => SsdpDiscovery.SearchAsync(self, listen, cancellationToken));
        var ipv6 = Ipv6Neighbors.InterfaceIndex(self) is { } index ? Ipv6Neighbors.Read(index) : new Dictionary<string, IReadOnlyList<string>>();
        var vendors = OuiDirectory.Shared;
        var (mdnsFound, ssdpFound) = (await mdns, await ssdp);
        var devices = (await Task.WhenAll(found.Select(async item => new LanDevice(
            item.Address.ToString(), item.Mac, vendors.Vendor(item.Mac),
            item.Address.Equals(self) ? Environment.MachineName : await NameAsync(item.Address, cancellationToken),
            item.Address.Equals(gateway), item.Address.Equals(self),
            DeviceAnnouncement.Merge(ssdpFound.GetValueOrDefault(item.Address), mdnsFound.GetValueOrDefault(item.Address)),
            ipv6.GetValueOrDefault(item.Mac))))).ToList();
        // Devices seen only over IPv6 (no IPv4 lease, or asleep for ARP) still belong on the list.
        var known = devices.Select(device => device.Mac).ToHashSet(StringComparer.OrdinalIgnoreCase);
        devices.AddRange(ipv6.Where(pair => !known.Contains(pair.Key))
            .Select(pair => new LanDevice(pair.Value[0], pair.Key, vendors.Vendor(pair.Key), null, false, false, null, pair.Value)));
        return [.. devices.OrderByDescending(device => device.IsGateway).ThenBy(device => device.Address.Contains(':'))
            .ThenBy(device => IPAddress.Parse(device.Address).GetAddressBytes()[3])];
    }

    /// <summary>A discovery that fails (no multicast route, socket refused) adds nothing instead of failing the scan.</summary>
    private static async Task<IReadOnlyDictionary<IPAddress, DeviceAnnouncement>> Announcements(
        Func<Task<IReadOnlyDictionary<IPAddress, DeviceAnnouncement>>> discover)
    {
        try
        {
            return await discover();
        }
        catch (SocketException)
        {
            return new Dictionary<IPAddress, DeviceAnnouncement>();
        }
    }

    private static string? Arp(IPAddress address)
    {
        var mac = new byte[6];
        var length = mac.Length;
        return SendARP(BitConverter.ToUInt32(address.GetAddressBytes()), 0, mac, ref length) == 0 && length == 6
            ? FormatMac(mac)
            : null;
    }

    private static string LocalMac(IPAddress self) => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.GetIPProperties().UnicastAddresses.Any(item => item.Address.Equals(self)))
        .Select(adapter => FormatMac(adapter.GetPhysicalAddress().GetAddressBytes()))
        .FirstOrDefault() ?? string.Empty;

    public static string FormatMac(byte[] mac) => string.Join(':', mac.Select(value => value.ToString("X2")));

    private static async Task<string?> NameAsync(IPAddress address, CancellationToken cancellationToken)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(address.ToString(), cancellationToken).WaitAsync(NameTimeout, cancellationToken);
            if (!string.IsNullOrWhiteSpace(entry.HostName) && entry.HostName != address.ToString())
                return entry.HostName;
        }
        catch (Exception exception) when (exception is SocketException or TimeoutException or ArgumentException) { }

        return await NetBiosNameAsync(address, cancellationToken);
    }

    private static async Task<string?> NetBiosNameAsync(IPAddress address, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new UdpClient(AddressFamily.InterNetwork);
            var query = NetBiosQuery();
            await client.SendAsync(query, new IPEndPoint(address, 137), cancellationToken);
            var reply = await client.ReceiveAsync(cancellationToken).AsTask().WaitAsync(NameTimeout, cancellationToken);
            return ParseNetBiosName(reply.Buffer);
        }
        catch (Exception exception) when (exception is SocketException or TimeoutException) { return null; }
    }

    /// <summary>An NBSTAT node-status request for the wildcard name "*" (RFC 1002 4.2.17).</summary>
    public static byte[] NetBiosQuery()
    {
        var packet = new byte[50];
        packet[0] = 0x53; packet[1] = 0x54;     // transaction id
        packet[5] = 1;                           // one question
        packet[12] = 0x20;                       // encoded name length
        var name = new byte[16];
        name[0] = (byte)'*';
        for (var index = 0; index < 16; index++)
        {
            packet[13 + index * 2] = (byte)('A' + (name[index] >> 4));
            packet[14 + index * 2] = (byte)('A' + (name[index] & 0x0F));
        }
        packet[47] = 0x21;                       // NBSTAT (packet[46] = 0, packet[45] = name end)
        packet[49] = 0x01;                       // class IN
        return packet;
    }

    /// <summary>The first unique workstation name (suffix 0x00) in a node-status reply; null when absent or malformed.</summary>
    public static string? ParseNetBiosName(byte[] reply)
    {
        const int countOffset = 56; // 12 header + 34 name + type, class, ttl, rdlength
        if (reply.Length <= countOffset) return null;
        int count = reply[countOffset];
        for (var index = 0; index < count; index++)
        {
            var offset = countOffset + 1 + index * 18;
            if (offset + 18 > reply.Length) return null;
            var suffix = reply[offset + 15];
            var group = (reply[offset + 16] & 0x80) != 0;
            if (suffix == 0x00 && !group)
                return Encoding.ASCII.GetString(reply, offset, 15).Trim();
        }
        return null;
    }
}
