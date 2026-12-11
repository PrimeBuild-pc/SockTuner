using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace SockTuner.Services.Collection;

/// <summary>What a device on the local network most likely is; drives the icon, never a decision.</summary>
public enum DeviceKind
{
    Unknown,
    Router,
    Computer,
    Phone,
    MediaTv,
    Console,
    Printer,
    Storage,
    SmartHome
}

/// <summary>What a device says about itself over mDNS and SSDP/UPnP. Every field is optional.</summary>
public sealed record DeviceAnnouncement(
    string? FriendlyName = null,
    string? HostName = null,
    string? Manufacturer = null,
    string? Model = null,
    string? UpnpDeviceType = null,
    IReadOnlyList<string>? Services = null)
{
    public static DeviceAnnouncement Merge(DeviceAnnouncement? first, DeviceAnnouncement? second) =>
        first is null ? second ?? new() : second is null ? first : new(
            first.FriendlyName ?? second.FriendlyName,
            first.HostName ?? second.HostName,
            first.Manufacturer ?? second.Manufacturer,
            first.Model ?? second.Model,
            first.UpnpDeviceType ?? second.UpnpDeviceType,
            [.. (first.Services ?? []).Concat(second.Services ?? []).Distinct(StringComparer.OrdinalIgnoreCase)]);
}

/// <summary>Guesses <see cref="DeviceKind"/> from what is known; anything unclear stays Unknown.</summary>
public static class DeviceKinds
{
    public static DeviceKind Classify(bool isGateway, bool isSelf, string? vendor, string? hostName, DeviceAnnouncement? announced)
    {
        if (isGateway) return DeviceKind.Router;
        if (isSelf) return DeviceKind.Computer;
        var services = announced?.Services ?? [];
        bool Service(params string[] names) => services.Any(service => names.Any(name =>
            service.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase)));
        var upnp = announced?.UpnpDeviceType ?? string.Empty;
        var text = string.Join(' ', vendor, hostName, announced?.FriendlyName, announced?.Manufacturer, announced?.Model).ToLowerInvariant();
        bool Has(params string[] words) => words.Any(text.Contains);

        if (Service("_ipp._tcp", "_ipps._tcp", "_printer._tcp", "_pdl-datastream._tcp") || upnp.Contains(":Printer:", StringComparison.OrdinalIgnoreCase))
            return DeviceKind.Printer;
        if (Has("playstation", "xbox", "nintendo", "ps4", "ps5", "sony interactive")) return DeviceKind.Console;
        if (upnp.Contains(":InternetGatewayDevice:", StringComparison.OrdinalIgnoreCase) || Has("fritz!box", "mesh", "access point", "repeater"))
            return DeviceKind.Router;
        if (Has("synology", "qnap", "diskstation", "nas", "western digital") || Service("_adisk._tcp", "_afpovertcp._tcp"))
            return DeviceKind.Storage;
        if (Service("_googlecast._tcp", "_airplay._tcp", "_raop._tcp", "_spotify-connect._tcp", "_sonos._tcp")
            || upnp.Contains(":MediaRenderer:", StringComparison.OrdinalIgnoreCase) || Has("roku", "chromecast", "bravia", "fire tv", " tv", "tv "))
            return DeviceKind.MediaTv;
        if (Has("iphone", "ipad", "android", "galaxy", "pixel", "oneplus", "xiaomi", "redmi", "huawei", "oppo")) return DeviceKind.Phone;
        if (Service("_hap._tcp", "_matter._tcp", "_matterc._udp") || Has("espressif", "tuya", "shelly", "signify", "philips lighting", "tp-link smart", "sonoff"))
            return DeviceKind.SmartHome;
        if (Service("_workstation._tcp", "_smb._tcp") || Has("desktop-", "laptop-", "macbook", "imac", "thinkpad")) return DeviceKind.Computer;
        return DeviceKind.Unknown;
    }

    /// <summary>Segoe Fluent Icons glyph for the kind.</summary>
    public static string Glyph(DeviceKind kind) => kind switch
    {
        DeviceKind.Router => "",
        DeviceKind.Computer => "",
        DeviceKind.Phone => "",
        DeviceKind.MediaTv => "",
        DeviceKind.Console => "",
        DeviceKind.Printer => "",
        DeviceKind.Storage => "",
        DeviceKind.SmartHome => "",
        _ => ""
    };

    public static string DisplayName(DeviceKind kind) => kind switch
    {
        DeviceKind.Router => "Router or access point",
        DeviceKind.Computer => "Computer",
        DeviceKind.Phone => "Phone or tablet",
        DeviceKind.MediaTv => "TV or media player",
        DeviceKind.Console => "Game console",
        DeviceKind.Printer => "Printer",
        DeviceKind.Storage => "Network storage",
        DeviceKind.SmartHome => "Smart home device",
        _ => "Unknown device"
    };
}

/// <summary>
/// One multicast DNS query (RFC 6762) for common service types, sent from an ephemeral port so every
/// responder answers by unicast to this PC only (legacy unicast, section 6.7). Reads names, models
/// and service types from the answers; sends nothing else and opens no connection.
/// </summary>
public static class MdnsDiscovery
{
    private static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);
    private const int MaxPackets = 256;

    public static readonly string[] ServiceTypes =
    [
        "_googlecast._tcp.local", "_airplay._tcp.local", "_raop._tcp.local", "_spotify-connect._tcp.local",
        "_sonos._tcp.local", "_ipp._tcp.local", "_printer._tcp.local", "_pdl-datastream._tcp.local",
        "_smb._tcp.local", "_adisk._tcp.local", "_hap._tcp.local", "_matter._tcp.local",
        "_device-info._tcp.local", "_workstation._tcp.local"
    ];

    /// <summary>A standard query with one PTR question per name.</summary>
    public static byte[] BuildQuery(IReadOnlyList<string> names)
    {
        using var stream = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], (ushort)names.Count);
        stream.Write(header);
        foreach (var name in names)
        {
            foreach (var label in name.Split('.'))
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                stream.WriteByte((byte)bytes.Length);
                stream.Write(bytes);
            }

            stream.Write([0, 0, 12, 0, 1]); // root, type PTR, class IN
        }

        return stream.ToArray();
    }

    /// <summary>What one response says about its sender; null when the packet is malformed or says nothing useful.</summary>
    public static DeviceAnnouncement? Parse(byte[] packet)
    {
        try
        {
            if (packet.Length < 12) return null;
            var questions = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4));
            var records = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6)) + BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(8))
                + BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(10));
            var offset = 12;
            for (var index = 0; index < questions; index++)
            {
                if (ReadName(packet, ref offset) is null) return null;
                offset += 4;
            }

            string? friendly = null, host = null, model = null;
            var services = new List<string>();
            for (var index = 0; index < records && offset < packet.Length; index++)
            {
                var owner = ReadName(packet, ref offset);
                if (owner is null || offset + 10 > packet.Length) return null;
                var type = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset));
                var length = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset + 8));
                var data = offset + 10;
                if (data + length > packet.Length) return null;
                offset = data + length;
                switch (type)
                {
                    case 12 when IsServiceType(owner): // PTR: service type → "Instance._type._tcp.local"
                        var instanceOffset = data;
                        if (ReadName(packet, ref instanceOffset) is { } instance && instance.Length > owner.Length + 1
                            && instance.EndsWith("." + owner, StringComparison.OrdinalIgnoreCase))
                        {
                            services.Add(owner);
                            friendly ??= Clean(instance[..^(owner.Length + 1)]);
                        }
                        break;
                    case 33: // SRV: target host
                        var targetOffset = data + 6;
                        if (length > 6 && ReadName(packet, ref targetOffset) is { } target) host ??= HostLabel(target);
                        break;
                    case 1 or 28 when owner.EndsWith(".local", StringComparison.OrdinalIgnoreCase):
                        host ??= HostLabel(owner);
                        break;
                    case 16: // TXT: fn= (friendly name), md= / model= (model)
                        foreach (var (key, value) in Txt(packet.AsSpan(data, length)))
                        {
                            if (key is "fn") friendly = Clean(value) ?? friendly;
                            else if (key is "md" or "model" or "ty" or "usb_MDL") model ??= Clean(value);
                        }
                        break;
                }
            }

            return friendly is null && host is null && model is null && services.Count == 0
                ? null
                : new DeviceAnnouncement(friendly, host, null, model, null, [.. services.Distinct(StringComparer.OrdinalIgnoreCase)]);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static bool IsServiceType(string name) =>
        name.EndsWith("._tcp.local", StringComparison.OrdinalIgnoreCase) || name.EndsWith("._udp.local", StringComparison.OrdinalIgnoreCase);

    private static string? HostLabel(string name)
    {
        var label = name.Split('.')[0];
        return Clean(label);
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var printable = new string([.. value.Where(character => !char.IsControl(character))]).Trim();
        return printable.Length == 0 ? null : printable.Length > 64 ? printable[..64] : printable;
    }

    private static IEnumerable<(string Key, string Value)> Txt(ReadOnlySpan<byte> data)
    {
        var pairs = new List<(string, string)>();
        var offset = 0;
        while (offset < data.Length)
        {
            var length = data[offset++];
            if (offset + length > data.Length) break;
            var entry = Encoding.UTF8.GetString(data.Slice(offset, length));
            offset += length;
            var equals = entry.IndexOf('=');
            if (equals > 0) pairs.Add((entry[..equals], entry[(equals + 1)..]));
        }

        return pairs;
    }

    /// <summary>A DNS name with compression pointers followed (at most 16 jumps); null when malformed.</summary>
    internal static string? ReadName(ReadOnlySpan<byte> packet, ref int offset)
    {
        var labels = new List<string>();
        var position = offset;
        var jumped = false;
        for (var jumps = 0; jumps <= 16;)
        {
            if (position >= packet.Length) return null;
            var length = packet[position];
            if (length == 0)
            {
                if (!jumped) offset = position + 1;
                return string.Join('.', labels);
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (position + 1 >= packet.Length) return null;
                if (!jumped) offset = position + 2;
                jumped = true;
                jumps++;
                position = ((length & 0x3F) << 8) | packet[position + 1];
                continue;
            }

            if ((length & 0xC0) != 0 || position + 1 + length > packet.Length) return null;
            labels.Add(Encoding.UTF8.GetString(packet.Slice(position + 1, length)));
            position += 1 + length;
        }

        return null;
    }

    /// <summary>Sends the query once from <paramref name="self"/> and collects answers for <paramref name="listen"/>.</summary>
    public static async Task<IReadOnlyDictionary<IPAddress, DeviceAnnouncement>> QueryAsync(
        IPAddress self, TimeSpan listen, CancellationToken cancellationToken)
    {
        var found = new Dictionary<IPAddress, DeviceAnnouncement>();
        using var client = new UdpClient(new IPEndPoint(self, 0));
        client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        await client.SendAsync(BuildQuery(ServiceTypes), Group, cancellationToken);
        await ReceiveAsync(client, listen, MaxPackets, (from, buffer) =>
        {
            if (Parse(buffer) is { } announced)
                found[from] = DeviceAnnouncement.Merge(found.GetValueOrDefault(from), announced);
        }, cancellationToken);
        return found;
    }

    /// <summary>Receives until the window closes or <paramref name="maxPackets"/> arrive.</summary>
    internal static async Task ReceiveAsync(UdpClient client, TimeSpan listen, int maxPackets,
        Action<IPAddress, byte[]> handle, CancellationToken cancellationToken)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(listen);
        for (var count = 0; count < maxPackets; count++)
        {
            UdpReceiveResult result;
            try
            {
                result = await client.ReceiveAsync(window.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue; // an ICMP "port unreachable" from a host that ignored us
            }

            handle(result.RemoteEndPoint.Address, result.Buffer);
        }
    }
}

/// <summary>
/// One SSDP search (UPnP 2.0, section 1.3.2), then each answering device's description read from the
/// address that answered, never another host: name, maker and model, at most 64 KB, no DTD, no
/// external entities. No port is scanned.
/// </summary>
public static class SsdpDiscovery
{
    private static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.255.250"), 1900);
    private const int MaxDescriptorBytes = 64 * 1024;
    private const int MaxDevices = 32;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    { Timeout = TimeSpan.FromSeconds(2) };

    public static byte[] Query() => Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: ssdp:all\r\n\r\n");

    /// <summary>The LOCATION of an SSDP answer when it points back at the sender over plain HTTP; null otherwise.</summary>
    public static Uri? Location(string response, IPAddress sender)
    {
        if (!response.StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var line in response.Split("\r\n"))
        {
            if (!line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase)) continue;
            return Uri.TryCreate(line[9..].Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp
                && IPAddress.TryParse(uri.Host, out var host) && host.Equals(sender)
                ? uri : null;
        }

        return null;
    }

    /// <summary>The root device's name, maker, model and type; null when the XML is not a UPnP description.</summary>
    public static DeviceAnnouncement? ParseDescription(string xml)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxDescriptorBytes };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            var device = XDocument.Load(reader).Descendants().FirstOrDefault(element => element.Name.LocalName == "device");
            if (device is null) return null;
            string? Field(string name) => device.Elements().FirstOrDefault(element => element.Name.LocalName == name)?.Value is { } value
                && !string.IsNullOrWhiteSpace(value) ? value.Trim()[..Math.Min(64, value.Trim().Length)] : null;
            var model = string.Join(' ', new[] { Field("modelName"), Field("modelNumber") }.OfType<string>().Distinct());
            return new DeviceAnnouncement(Field("friendlyName"), null, Field("manufacturer"),
                model.Length == 0 ? null : model, Field("deviceType"), []);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    public static async Task<IReadOnlyDictionary<IPAddress, DeviceAnnouncement>> SearchAsync(
        IPAddress self, TimeSpan listen, CancellationToken cancellationToken)
    {
        var locations = new Dictionary<IPAddress, Uri>();
        using (var client = new UdpClient(new IPEndPoint(self, 0)))
        {
            client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
            await client.SendAsync(Query(), Group, cancellationToken);
            await MdnsDiscovery.ReceiveAsync(client, listen, 512, (from, buffer) =>
            {
                if (locations.Count < MaxDevices && !locations.ContainsKey(from)
                    && Location(Encoding.ASCII.GetString(buffer), from) is { } uri) locations[from] = uri;
            }, cancellationToken);
        }

        var described = await Task.WhenAll(locations.Select(async pair => (pair.Key, Description: await DescribeAsync(pair.Value, cancellationToken))));
        return described.Where(item => item.Description is not null).ToDictionary(item => item.Key, item => item.Description!);
    }

    private static async Task<DeviceAnnouncement?> DescribeAsync(Uri location, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[MaxDescriptorBytes];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken)) > 0) total += read;
            return ParseDescription(Encoding.UTF8.GetString(buffer, 0, total));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}

/// <summary>IPv6 neighbours from Windows' own neighbour cache (GetIpNetTable2): no packet is sent.</summary>
public static class Ipv6Neighbors
{
    private const int RowSize = 88, AfInet6 = 23;

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIpNetTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr memory);

    /// <summary>One MIB_IPNET_ROW2: the address, interface, MAC and state; null for multicast, unresolved or non-Ethernet entries.</summary>
    public static (IPAddress Address, uint InterfaceIndex, string Mac)? ParseRow(ReadOnlySpan<byte> row)
    {
        if (row.Length < RowSize || BinaryPrimitives.ReadUInt16LittleEndian(row) != AfInet6) return null;
        var address = new IPAddress(row.Slice(8, 16), BinaryPrimitives.ReadUInt32LittleEndian(row[24..]));
        var state = BinaryPrimitives.ReadInt32LittleEndian(row[76..]);
        var macLength = BinaryPrimitives.ReadUInt32LittleEndian(row[72..]);
        var mac = row.Slice(40, 6);
        // States: 0 unreachable, 1 incomplete, 2 probe, 3 delay, 4 stale, 5 reachable, 6 permanent.
        if (address.IsIPv6Multicast || address.Equals(IPAddress.IPv6Any) || state is < 2 or > 5 || macLength != 6
            || mac.IndexOfAnyExcept((byte)0) < 0) return null;
        return (address, BinaryPrimitives.ReadUInt32LittleEndian(row[28..]), LocalNetworkScanner.FormatMac(mac.ToArray()));
    }

    /// <summary>IPv6 addresses by MAC on the interface with index <paramref name="interfaceIndex"/>.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Read(uint interfaceIndex)
    {
        if (GetIpNetTable2(AfInet6, out var table) != 0) return new Dictionary<string, IReadOnlyList<string>>();
        try
        {
            var count = Marshal.ReadInt32(table);
            var rows = new List<(IPAddress Address, uint InterfaceIndex, string Mac)>();
            var row = new byte[RowSize];
            for (var index = 0; index < Math.Min(count, 4096); index++)
            {
                Marshal.Copy(table + 8 + index * RowSize, row, 0, RowSize);
                if (ParseRow(row) is { } entry && entry.InterfaceIndex == interfaceIndex) rows.Add(entry);
            }

            return rows.GroupBy(entry => entry.Mac).ToDictionary(group => group.Key,
                group => (IReadOnlyList<string>)[.. group.Select(entry => entry.Address)
                    .OrderBy(address => address.IsIPv6LinkLocal).Select(address => address.ToString()).Distinct()]);
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    /// <summary>The IPv6 interface index of the adapter holding <paramref name="self"/>; null when IPv6 is off there.</summary>
    public static uint? InterfaceIndex(IPAddress self)
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.GetIPProperties().UnicastAddresses.Any(item => item.Address.Equals(self)))
                .Select(adapter => (uint?)adapter.GetIPProperties().GetIPv6Properties()?.Index)
                .FirstOrDefault();
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }
}
