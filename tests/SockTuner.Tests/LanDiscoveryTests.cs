using System.Buffers.Binary;
using System.Net;
using System.Text;
using SockTuner.Services.Collection;

namespace SockTuner.Tests;

public sealed class LanDiscoveryTests
{
    private static byte[] Name(string name) =>
        [.. name.Split('.').SelectMany(label => new[] { (byte)label.Length }.Concat(Encoding.UTF8.GetBytes(label))), 0];

    private static byte[] Record(byte[] owner, ushort type, byte[] data)
    {
        var fixedPart = new byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(fixedPart, type);
        BinaryPrimitives.WriteUInt16BigEndian(fixedPart.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(fixedPart.AsSpan(8), (ushort)data.Length);
        return [.. owner, .. fixedPart, .. data];
    }

    private static byte[] Response(params byte[][] records)
    {
        var header = new byte[12];
        header[2] = 0x84;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6), (ushort)records.Length);
        return [.. header, .. records.SelectMany(record => record)];
    }

    private static byte[] Txt(params string[] entries) =>
        [.. entries.SelectMany(entry => new[] { (byte)entry.Length }.Concat(Encoding.UTF8.GetBytes(entry)))];

    [Fact]
    public void QueryAsksOnePtrQuestionPerServiceType()
    {
        var query = MdnsDiscovery.BuildQuery(["_ipp._tcp.local", "_hap._tcp.local"]);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(4)));
        var offset = 12;
        Assert.Equal("_ipp._tcp.local", MdnsDiscovery.ReadName(query, ref offset));
        Assert.Equal(12, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(offset)));
    }

    [Fact]
    public void ParsesACastResponseWithFriendlyNameModelAndHost()
    {
        var packet = Response(
            Record(Name("_googlecast._tcp.local"), 12, Name("Chromecast-abc._googlecast._tcp.local")),
            Record(Name("Chromecast-abc._googlecast._tcp.local"), 16, Txt("md=Chromecast Ultra", "fn=Living Room TV")),
            Record(Name("Chromecast-abc._googlecast._tcp.local"), 33, [0, 0, 0, 0, 0x1F, 0x49, .. Name("abc123.local")]),
            Record(Name("abc123.local"), 1, [192, 168, 1, 40]));

        var announced = MdnsDiscovery.Parse(packet);

        Assert.NotNull(announced);
        Assert.Equal("Living Room TV", announced.FriendlyName);
        Assert.Equal("Chromecast Ultra", announced.Model);
        Assert.Equal("abc123", announced.HostName);
        Assert.Equal(["_googlecast._tcp.local"], announced.Services);
    }

    [Fact]
    public void FollowsCompressionPointersAndRejectsLoops()
    {
        byte[] packet = [.. new byte[12], .. Name("printer.local"), 0xC0, 12];
        var offset = 12 + Name("printer.local").Length;
        Assert.Equal("printer.local", MdnsDiscovery.ReadName(packet, ref offset));
        Assert.Equal(packet.Length, offset);

        byte[] loop = [.. new byte[12], 0xC0, 12];
        var start = 12;
        Assert.Null(MdnsDiscovery.ReadName(loop, ref start));
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0 })]
    [InlineData(new byte[] { 0, 0, 0x84, 0, 0, 0, 0, 5, 0, 0, 0, 0, 9, 1, 2 })]
    public void MalformedPacketsGiveNothing(byte[] packet) => Assert.Null(MdnsDiscovery.Parse(packet));

    [Fact]
    public void SsdpLocationMustPointBackAtTheSenderOverHttp()
    {
        var sender = IPAddress.Parse("192.168.1.1");
        const string ok = "HTTP/1.1 200 OK\r\nST: upnp:rootdevice\r\nLOCATION: http://192.168.1.1:49000/desc.xml\r\n\r\n";
        Assert.Equal("http://192.168.1.1:49000/desc.xml", SsdpDiscovery.Location(ok, sender)?.ToString());
        Assert.Null(SsdpDiscovery.Location(ok.Replace("192.168.1.1:", "10.0.0.9:"), sender));
        Assert.Null(SsdpDiscovery.Location(ok.Replace("http://", "file://"), sender));
        Assert.Null(SsdpDiscovery.Location("NOTIFY * HTTP/1.1\r\nLOCATION: http://192.168.1.1/x\r\n", sender));
    }

    [Fact]
    public void ReadsTheRootDeviceDescriptionWithoutDtds()
    {
        const string xml = """
            <?xml version="1.0"?>
            <root xmlns="urn:schemas-upnp-org:device-1-0"><device>
              <deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:2</deviceType>
              <friendlyName>FRITZ!Box 7590</friendlyName><manufacturer>AVM</manufacturer>
              <modelName>FRITZ!Box 7590</modelName><modelNumber>7590</modelNumber>
            </device></root>
            """;
        var announced = SsdpDiscovery.ParseDescription(xml);
        Assert.NotNull(announced);
        Assert.Equal("FRITZ!Box 7590", announced.FriendlyName);
        Assert.Equal("AVM", announced.Manufacturer);
        Assert.Equal("FRITZ!Box 7590 7590", announced.Model);
        Assert.Equal(DeviceKind.Router, DeviceKinds.Classify(false, false, null, null, announced));

        Assert.Null(SsdpDiscovery.ParseDescription("<!DOCTYPE r [<!ENTITY x SYSTEM \"file:///c:/windows/win.ini\">]><root><device><friendlyName>&x;</friendlyName></device></root>"));
        Assert.Null(SsdpDiscovery.ParseDescription("not xml"));
    }

    [Theory]
    [InlineData(true, false, null, null, null, null, DeviceKind.Router)]
    [InlineData(false, true, null, null, null, null, DeviceKind.Computer)]
    [InlineData(false, false, null, null, "_ipp._tcp.local", null, DeviceKind.Printer)]
    [InlineData(false, false, null, null, "_googlecast._tcp.local", null, DeviceKind.MediaTv)]
    [InlineData(false, false, null, null, null, "urn:schemas-upnp-org:device:MediaRenderer:1", DeviceKind.MediaTv)]
    [InlineData(false, false, "Sony Interactive Entertainment Inc.", null, null, null, DeviceKind.Console)]
    [InlineData(false, false, "Synology Incorporated", null, null, null, DeviceKind.Storage)]
    [InlineData(false, false, null, "Galaxy-S23", null, null, DeviceKind.Phone)]
    [InlineData(false, false, "Espressif Inc.", null, null, null, DeviceKind.SmartHome)]
    [InlineData(false, false, null, "DESKTOP-AB12CD", null, null, DeviceKind.Computer)]
    [InlineData(false, false, "Intel Corporate", null, null, null, DeviceKind.Unknown)]
    public void ClassifiesFromWhatIsKnown(bool gateway, bool self, string? vendor, string? host, string? service, string? upnp, DeviceKind expected)
    {
        var announced = new DeviceAnnouncement(UpnpDeviceType: upnp, Services: service is null ? [] : [service]);
        Assert.Equal(expected, DeviceKinds.Classify(gateway, self, vendor, host, announced));
    }

    [Fact]
    public void EveryKindHasAGlyphAndATranslatedName()
    {
        foreach (var language in SockTuner.Services.Loc.Languages.Select(entry => entry.Tag).Where(tag => tag != "en"))
        {
            var strings = SockTuner.Services.Loc.Load(language);
            Assert.All(Enum.GetValues<DeviceKind>(), kind =>
            {
                Assert.NotEmpty(DeviceKinds.Glyph(kind));
                Assert.True(strings.ContainsKey(DeviceKinds.DisplayName(kind)), DeviceKinds.DisplayName(kind));
            });
        }
    }

    private static byte[] NeighborRow(byte[] address, int state, byte[] mac, uint index = 7)
    {
        var row = new byte[88];
        BinaryPrimitives.WriteUInt16LittleEndian(row, 23);
        address.CopyTo(row, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(28), index);
        mac.CopyTo(row, 40);
        BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(72), (uint)mac.Length);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(76), state);
        return row;
    }

    [Fact]
    public void Ipv6NeighbourRowsKeepOnlyResolvedUnicastEntries()
    {
        var global = IPAddress.Parse("2001:db8::42").GetAddressBytes();
        byte[] mac = [0x00, 0x11, 0x32, 0xAA, 0xBB, 0xCC];
        var parsed = Ipv6Neighbors.ParseRow(NeighborRow(global, 5, mac));
        Assert.Equal(("2001:db8::42", 7u, "00:11:32:AA:BB:CC"), (parsed?.Address.ToString(), parsed?.InterfaceIndex, parsed?.Mac));

        Assert.Null(Ipv6Neighbors.ParseRow(NeighborRow(global, 1, mac)));                                  // incomplete
        Assert.Null(Ipv6Neighbors.ParseRow(NeighborRow(IPAddress.Parse("ff02::1").GetAddressBytes(), 6, mac)));
        Assert.Null(Ipv6Neighbors.ParseRow(NeighborRow(global, 5, new byte[6])));                          // no MAC
        Assert.Null(Ipv6Neighbors.ParseRow(new byte[40]));
    }
}
