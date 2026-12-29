using System.Buffers.Binary;
using System.IO;
using System.Net;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Tests;

public class PcapReaderTests
{
    private const string Console = "192.168.1.20", Server = "155.133.248.34";

    private static byte[] Udp(string source, int sourcePort, string destination, int destinationPort, int payload = 100)
    {
        var frame = new byte[14 + 20 + 8 + payload];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12), 0x0800);
        var ip = frame.AsSpan(14);
        ip[0] = 0x45;
        ip[9] = 17;
        IPAddress.Parse(source).GetAddressBytes().CopyTo(ip[12..]);
        IPAddress.Parse(destination).GetAddressBytes().CopyTo(ip[16..]);
        BinaryPrimitives.WriteUInt16BigEndian(ip[20..], (ushort)sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(ip[22..], (ushort)destinationPort);
        BinaryPrimitives.WriteUInt16BigEndian(ip[24..], (ushort)(8 + payload));
        return frame;
    }

    /// <summary>One packet each way every 16 ms for eight seconds.</summary>
    private static IEnumerable<(long Microseconds, byte[] Frame)> Match() =>
        Enumerable.Range(0, 500).SelectMany(index => new[]
        {
            (1_700_000_000_000_000L + index * 16_000, Udp(Console, 50000, Server, 27015)),
            (1_700_000_000_000_000L + index * 16_000 + 1_000, Udp(Server, 27015, Console, 50000)),
        });

    private static MemoryStream Pcap(int copies = 1)
    {
        var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        writer.Write(0xA1B2C3D4u);
        writer.Write(new byte[16]);
        writer.Write(1u);
        foreach (var (at, frame) in Match().SelectMany(packet => Enumerable.Range(0, copies).Select(copy => (packet.Microseconds + copy * 6, packet.Frame))))
        {
            writer.Write((uint)(at / 1_000_000));
            writer.Write((uint)(at % 1_000_000));
            writer.Write((uint)frame.Length);
            writer.Write((uint)frame.Length);
            writer.Write(frame);
        }
        stream.Position = 0;
        return stream;
    }

    private static MemoryStream PcapNg()
    {
        var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        void Block(uint type, byte[] body)
        {
            var padded = (body.Length + 3) & ~3;
            writer.Write(type);
            writer.Write((uint)(padded + 12));
            writer.Write(body);
            writer.Write(new byte[padded - body.Length]);
            writer.Write((uint)(padded + 12));
        }

        byte[] section = [0x4D, 0x3C, 0x2B, 0x1A, 1, 0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 255];
        Block(0x0A0D0D0A, section);
        // Ethernet, nanosecond timestamps (if_tsresol = 9).
        Block(1, [1, 0, 0, 0, 0, 0, 4, 0, 9, 0, 1, 0, 9, 0, 0, 0, 0, 0, 0, 0]);
        foreach (var (at, frame) in Match())
        {
            var body = new byte[20 + frame.Length];
            var ticks = (ulong)at * 1000;
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), (uint)(ticks >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), (uint)ticks);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), (uint)frame.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16), (uint)frame.Length);
            frame.CopyTo(body.AsSpan(20));
            Block(6, body);
        }
        stream.Position = 0;
        return stream;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsTheMatchFlowOfAConsoleFromBothFormats(bool nextGeneration)
    {
        using var stream = nextGeneration ? PcapNg() : Pcap();

        var capture = PcapReader.Read(stream);

        var flow = Assert.Single(capture.Flows);
        Assert.Equal((Server, 27015, 500, 500, 100_000L), (flow.RemoteAddress, flow.RemotePort, flow.PacketsSent, flow.PacketsReceived, flow.BytesTotal));
        Assert.Equal(16, GameFlowClassifier.Irregularity(flow.ArrivalOffsetsMs, 0)!.MedianMs, 2);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), capture.Started!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(1000, capture.UdpPackets);
    }

    [Fact]
    public void CountsAPacketRecordedTwiceOnlyOnce()
    {
        using var stream = Pcap(copies: 2);

        var capture = PcapReader.Read(stream);

        Assert.Equal(1000, capture.UdpPackets);
        Assert.Equal(16, GameFlowClassifier.Irregularity(Assert.Single(capture.Flows).ArrivalOffsetsMs, 0)!.MedianMs, 2);
    }

    [Fact]
    public void TimeFilterCountsFromTheFirstPacket()
    {
        using var stream = Pcap();

        var capture = PcapReader.Read(stream, fromSecond: 2, toSecond: 4);

        Assert.InRange(capture.Seconds, 1.95, 2.0);
        Assert.InRange(Assert.Single(capture.Flows).PacketsReceived, 124, 126);
    }

    [Fact]
    public void RefusesOtherFilesAndStopsQuietlyAtACutOffRecord()
    {
        Assert.Throws<InvalidDataException>(() => PcapReader.Read(new MemoryStream("not a capture"u8.ToArray())));
        var whole = Pcap().ToArray();

        var capture = PcapReader.Read(new MemoryStream(whole[..^10]));

        Assert.Equal(999, capture.UdpPackets);
    }
}
