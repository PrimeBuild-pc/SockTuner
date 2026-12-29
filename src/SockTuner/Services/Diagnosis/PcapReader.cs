using System.Buffers.Binary;
using System.IO;
using System.Net;

namespace SockTuner.Services.Diagnosis;

/// <summary>The UDP flows of a capture file, and when the first packet read was taken.</summary>
public sealed record PcapCapture(IReadOnlyList<UdpFlowSample> Flows, DateTimeOffset? Started, int UdpPackets, double Seconds);

/// <summary>
/// Reads the UDP flows of a .pcap or .pcapng file made elsewhere (a console behind a mirror port,
/// another PC, a router). Only the link, IP and UDP headers are looked at; payloads are skipped and
/// nothing is copied. SockTuner does not capture packets itself.
/// </summary>
public static class PcapReader
{
    private const int HeaderBytes = 192; // link + VLAN + IPv6 extensions + UDP
    private const int LargestRecord = 16 * 1024 * 1024;

    private sealed class Flow
    {
        public int Sent;
        public int Received;
        public long Bytes;
        public double First = double.MaxValue;
        public double Last = double.MinValue;
        public readonly List<double> Arrivals = [];
    }

    private readonly record struct Packet(double Ms, IPAddress Source, int SourcePort, IPAddress Destination, int DestinationPort, int Size, int Fingerprint);

    /// <summary>Packet Monitor and mirror ports record one packet more than once, microseconds apart.</summary>
    private const double DuplicateMs = 1;

    /// <param name="fromSecond">Seconds after the file's first packet; null for the start.</param>
    /// <param name="toSecond">Seconds after the file's first packet; null for the end.</param>
    public static PcapCapture Read(Stream stream, double? fromSecond = null, double? toSecond = null)
    {
        var packets = new List<Packet>();
        double? origin = null;
        var recent = new Dictionary<(IPAddress, int, IPAddress, int, int, int), double>();
        foreach (var (ms, linkType, data, length) in Records(stream))
        {
            origin ??= ms;
            var second = (ms - origin.Value) / 1000;
            if (second < fromSecond || second > toSecond) continue;
            if (Parse(ms, linkType, data.AsSpan(0, length)) is not { } packet) continue;
            var key = (packet.Source, packet.SourcePort, packet.Destination, packet.DestinationPort, packet.Size, packet.Fingerprint);
            var duplicate = recent.TryGetValue(key, out var before) && Math.Abs(ms - before) < DuplicateMs;
            recent[key] = ms;
            if (!duplicate) packets.Add(packet);
        }

        // Which end is the device under test: the private one, or, when both are public (IPv6, a
        // capture on the internet side), the address seen in the most packets.
        var seen = new Dictionary<IPAddress, int>();
        foreach (var packet in packets)
        {
            seen[packet.Source] = seen.GetValueOrDefault(packet.Source) + 1;
            seen[packet.Destination] = seen.GetValueOrDefault(packet.Destination) + 1;
        }

        var flows = new Dictionary<(IPAddress Address, int Port), Flow>();
        foreach (var packet in packets)
        {
            var sourcePrivate = GeoIpDatabase.IsPrivate(packet.Source);
            var destinationPrivate = GeoIpDatabase.IsPrivate(packet.Destination);
            if (sourcePrivate && destinationPrivate) continue;
            var received = destinationPrivate || (!sourcePrivate && seen[packet.Destination] > seen[packet.Source]);
            var key = received ? (packet.Source, packet.SourcePort) : (packet.Destination, packet.DestinationPort);
            if (IsGroup(key.Item1)) continue;
            if (!flows.TryGetValue(key, out var flow)) flows[key] = flow = new Flow();
            flow.First = Math.Min(flow.First, packet.Ms);
            flow.Last = Math.Max(flow.Last, packet.Ms);
            flow.Bytes += packet.Size;
            if (!received) { flow.Sent++; continue; }
            flow.Received++;
            flow.Arrivals.Add(packet.Ms);
        }

        var samples = flows.Select(pair => new UdpFlowSample(pair.Key.Address.ToString(), pair.Key.Port, pair.Value.Sent,
            pair.Value.Received, pair.Value.Bytes, (pair.Value.Last - pair.Value.First) / 1000,
            [.. pair.Value.Arrivals.Select(at => at - pair.Value.First)])).ToArray();
        if (packets.Count == 0) return new(samples, null, 0, 0);
        var (start, end) = (packets.Min(packet => packet.Ms), packets.Max(packet => packet.Ms));
        return new(samples, DateTimeOffset.UnixEpoch.AddMilliseconds(start), packets.Count, (end - start) / 1000);
    }

    /// <summary>Multicast and broadcast are never a game server.</summary>
    private static bool IsGroup(IPAddress address) =>
        address.IsIPv6Multicast || (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && address.GetAddressBytes()[0] >= 224);

    /// <summary>Each packet record's time, link type and first bytes. The buffer is reused between records.</summary>
    private static IEnumerable<(double Ms, int LinkType, byte[] Data, int Length)> Records(Stream stream)
    {
        var header = new byte[24];
        var data = new byte[HeaderBytes];
        if (!TryFill(stream, header, 4)) throw new InvalidDataException("Not a pcap or pcapng file.");
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header);

        if (magic == 0x0A0D0D0A)
        {
            var big = false;
            var interfaces = new List<(int LinkType, double MsPerTick)>();
            var type = magic;
            while (true)
            {
                if (!TryFill(stream, header.AsSpan(4), 4)) yield break;
                var consumed = 8;
                if (type == 0x0A0D0D0A)
                {
                    if (!TryFill(stream, header.AsSpan(8), 4)) yield break;
                    big = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)) != 0x1A2B3C4D;
                    interfaces.Clear();
                    consumed = 12;
                }

                var total = U32(header.AsSpan(4), big);
                if (total < consumed + 4 || total > LargestRecord) throw new InvalidDataException("The capture file is damaged.");
                var rest = (int)total - consumed; // body plus the repeated length

                if (type == 1 && rest >= 12)
                {
                    var body = new byte[rest];
                    if (!TryFill(stream, body, rest)) yield break;
                    interfaces.Add((U16(body, big), Resolution(body.AsSpan(8, rest - 12), big)));
                }
                else if (type == 6 && rest >= 24)
                {
                    if (!TryFill(stream, header, 20)) yield break;
                    var index = U32(header, big);
                    var ticks = ((ulong)U32(header.AsSpan(4), big) << 32) | U32(header.AsSpan(8), big);
                    var captured = (int)Math.Min(U32(header.AsSpan(12), big), (uint)(rest - 24));
                    var length = Math.Min(captured, data.Length);
                    if (!TryFill(stream, data, length) || !TrySkip(stream, rest - 20 - length)) yield break;
                    if (index < interfaces.Count)
                        yield return (ticks * interfaces[(int)index].MsPerTick, interfaces[(int)index].LinkType, data, length);
                }
                else if (!TrySkip(stream, rest)) yield break;

                if (!TryFill(stream, header, 4)) yield break;
                type = U32(header, big);
                if (BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x0A0D0D0A) type = 0x0A0D0D0A;
            }
        }

        var bigEndian = magic is 0xD4C3B2A1 or 0x4D3CB2A1;
        var nanoseconds = magic is 0xA1B23C4D or 0x4D3CB2A1;
        if (!bigEndian && magic is not (0xA1B2C3D4 or 0xA1B23C4D)) throw new InvalidDataException("Not a pcap or pcapng file.");
        if (!TryFill(stream, header.AsSpan(4), 20)) yield break;
        var link = (int)(U32(header.AsSpan(20), bigEndian) & 0xFFFF);
        while (TryFill(stream, header, 16))
        {
            var ms = U32(header, bigEndian) * 1000d + U32(header.AsSpan(4), bigEndian) / (nanoseconds ? 1_000_000d : 1_000d);
            var included = U32(header.AsSpan(8), bigEndian);
            if (included > LargestRecord) throw new InvalidDataException("The capture file is damaged.");
            var length = (int)Math.Min(included, (uint)data.Length);
            if (!TryFill(stream, data, length) || !TrySkip(stream, (int)included - length)) yield break;
            yield return (ms, link, data, length);
        }
    }

    /// <summary>Milliseconds per timestamp tick from a pcapng interface's options; microseconds by default.</summary>
    private static double Resolution(ReadOnlySpan<byte> options, bool big)
    {
        while (options.Length >= 4)
        {
            var (code, length) = (U16(options, big), U16(options[2..], big));
            if (code == 0 || 4 + length > options.Length) break;
            if (code == 9 && length >= 1)
            {
                var value = options[4];
                return 1000 * Math.Pow((value & 0x80) == 0 ? 10 : 2, -(value & 0x7F));
            }

            var step = 4 + ((length + 3) & ~3);
            if (step > options.Length) break;
            options = options[step..];
        }

        return 0.001;
    }

    private static Packet? Parse(double ms, int linkType, ReadOnlySpan<byte> frame)
    {
        int offset;
        switch (linkType)
        {
            case 1: // Ethernet, with VLAN tags and PPPoE
                if (frame.Length < 14) return null;
                offset = 14;
                var type = U16(frame[12..], true);
                while (type is 0x8100 or 0x88A8 && frame.Length >= offset + 4)
                {
                    type = U16(frame[(offset + 2)..], true);
                    offset += 4;
                }
                if (type == 0x8864) offset += 8;
                else if (type is not (0x0800 or 0x86DD)) return null;
                break;
            case 0: offset = 4; break; // loopback
            case 12 or 14 or 101 or 228 or 229: offset = 0; break; // raw IP
            case 113: offset = 16; break; // Linux cooked
            case 276: offset = 20; break;
            default: return null;
        }

        if (frame.Length <= offset) return null;
        var ip = frame[offset..];
        IPAddress source, destination;
        ReadOnlySpan<byte> udp;
        if (ip[0] >> 4 == 4)
        {
            var headerLength = (ip[0] & 0x0F) * 4;
            // Later fragments carry no UDP header.
            if (headerLength < 20 || ip.Length < headerLength || ip[9] != 17 || (U16(ip[6..], true) & 0x1FFF) != 0) return null;
            (source, destination) = (new IPAddress(ip[12..16]), new IPAddress(ip[16..20]));
            udp = ip[headerLength..];
        }
        else if (ip[0] >> 4 == 6 && ip.Length >= 40)
        {
            var next = ip[6];
            var at = 40;
            while (next is 0 or 43 or 44 or 60 && ip.Length >= at + 8)
            {
                if (next == 44 && (U16(ip[(at + 2)..], true) & 0xFFF8) != 0) return null;
                var length = next == 44 ? 8 : (ip[at + 1] + 1) * 8;
                next = ip[at];
                at += length;
            }
            if (next != 17 || ip.Length < at) return null;
            (source, destination) = (new IPAddress(ip[8..24]), new IPAddress(ip[24..40]));
            udp = ip[at..];
        }
        else return null;

        return udp.Length < 8 ? null
            : new Packet(ms, source, U16(udp, true), destination, U16(udp[2..], true), Math.Max(0, U16(udp[4..], true) - 8), Fingerprint(udp));
    }

    /// <summary>The captured bytes of the datagram, without the checksum (offloading rewrites it) and any frame padding.</summary>
    private static int Fingerprint(ReadOnlySpan<byte> udp)
    {
        var hash = new HashCode();
        if (udp.Length > 8) hash.AddBytes(udp[8..Math.Clamp(U16(udp[4..], true), 8, udp.Length)]);
        return hash.ToHashCode();
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, bool big) =>
        big ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes);

    private static uint U32(ReadOnlySpan<byte> bytes, bool big) =>
        big ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    private static bool TryFill(Stream stream, Span<byte> buffer, int count) =>
        stream.ReadAtLeast(buffer[..count], count, throwOnEndOfStream: false) == count;

    private static bool TrySkip(Stream stream, int count)
    {
        if (count <= 0) return true;
        if (stream.Position + count > stream.Length) return false;
        stream.Seek(count, SeekOrigin.Current);
        return true;
    }
}
