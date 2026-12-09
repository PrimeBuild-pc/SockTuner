using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;

namespace SockTuner.Services;

/// <summary>An estimated position: 0.1° (about 11 km) at best, often only the country's centre.</summary>
public sealed record GeoLocation(double Latitude, double Longitude, string CountryCode)
{
    public string Display => $"{CountryCode} · {Latitude:0.0}, {Longitude:0.0}";
}

/// <summary>
/// Offline IP geolocation from DB-IP "IP to City Lite" (CC BY 4.0), reduced by
/// <c>tools/build-geodata.py</c> to 0.1° and the country code. IPv6 keeps only the /32, so its
/// answer is regional. Every answer is an estimate and the interface labels it as one.
/// </summary>
public sealed class GeoIpDatabase
{
    public const string Attribution = "IP geolocation by DB-IP.com (CC BY 4.0)";
    private const short Unknown = short.MinValue;

    private readonly short[] _latitudes;
    private readonly short[] _longitudes;
    private readonly string[] _countries;
    private readonly uint[] _v4Starts;
    private readonly int[] _v4Locations;
    private readonly uint[] _v6Starts;
    private readonly int[] _v6Locations;

    private static readonly Lazy<GeoIpDatabase> Embedded = new(() =>
    {
        using var stream = typeof(GeoIpDatabase).Assembly.GetManifestResourceStream("SockTuner.Assets.geo.geoip.bin.gz")
            ?? throw new InvalidOperationException("The geolocation resource is missing.");
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        return Read(gzip);
    });

    /// <summary>The shipped database; decompressing it takes about a second, so call it off the UI thread.</summary>
    public static GeoIpDatabase Shared => Embedded.Value;

    private GeoIpDatabase(short[] latitudes, short[] longitudes, string[] countries,
        uint[] v4Starts, int[] v4Locations, uint[] v6Starts, int[] v6Locations)
    {
        (_latitudes, _longitudes, _countries) = (latitudes, longitudes, countries);
        (_v4Starts, _v4Locations, _v6Starts, _v6Locations) = (v4Starts, v4Locations, v6Starts, v6Locations);
    }

    /// <summary>Reads the format <c>tools/build-geodata.py</c> writes (uncompressed).</summary>
    public static GeoIpDatabase Read(Stream stream)
    {
        using var reader = new BinaryReader(stream);
        if (!reader.ReadBytes(6).AsSpan().SequenceEqual("STGEO1"u8))
            throw new InvalidDataException("Not a SockTuner geolocation file.");
        var locationCount = reader.ReadInt32();
        var v4Count = reader.ReadInt32();
        var v6Count = reader.ReadInt32();
        if (locationCount < 0 || v4Count < 0 || v6Count < 0)
            throw new InvalidDataException("The geolocation file is corrupt.");

        var latitudes = new short[locationCount];
        var longitudes = new short[locationCount];
        var countries = new string[locationCount];
        for (var index = 0; index < locationCount; index++)
        {
            latitudes[index] = reader.ReadInt16();
            longitudes[index] = reader.ReadInt16();
            countries[index] = string.Intern(System.Text.Encoding.ASCII.GetString(reader.ReadBytes(2)));
        }

        var (v4Starts, v4Locations) = ReadRanges(reader, v4Count, locationCount);
        var (v6Starts, v6Locations) = ReadRanges(reader, v6Count, locationCount);
        return new(latitudes, longitudes, countries, v4Starts, v4Locations, v6Starts, v6Locations);
    }

    private static (uint[] Starts, int[] Locations) ReadRanges(BinaryReader reader, int count, int locationCount)
    {
        var starts = new uint[count];
        uint previous = 0;
        for (var index = 0; index < count; index++)
        {
            previous = checked(previous + reader.ReadUInt32());
            starts[index] = previous;
        }

        var locations = new int[count];
        for (var index = 0; index < count; index++)
        {
            locations[index] = reader.ReadInt32();
            if ((uint)locations[index] >= (uint)locationCount) throw new InvalidDataException("The geolocation file is corrupt.");
        }

        return (starts, locations);
    }

    /// <summary>The estimated position of a public address; null for private, reserved or unknown ones.</summary>
    public GeoLocation? Lookup(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IsPrivate(address)) return null;

        var bytes = address.GetAddressBytes();
        var key = (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
        var (starts, locations) = address.AddressFamily == AddressFamily.InterNetwork
            ? (_v4Starts, _v4Locations)
            : (_v6Starts, _v6Locations);
        var index = Array.BinarySearch(starts, key);
        if (index < 0) index = ~index - 1;
        if (index < 0) return null;

        var location = locations[index];
        return _latitudes[location] == Unknown
            ? null
            : new(_latitudes[location] / 10d, _longitudes[location] / 10d, _countries[location]);
    }

    /// <summary>Addresses that never leave the local network or are not routable at all.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                || address.IsIPv6UniqueLocal || address.Equals(IPAddress.IPv6Any);
        var b = address.GetAddressBytes();
        return b[0] is 0 or 10 or 127 or >= 224
            || (b[0] == 100 && b[1] is >= 64 and <= 127) // carrier-grade NAT
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168);
    }
}
