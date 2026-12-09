using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SockTuner.Services.Collection;

/// <summary>
/// Fixed 24-byte datagram: magic, version, round, counter, the sender's UTC clock in milliseconds, then a token
/// derived from the shared secret over everything before it. Anything that does not carry the token is ignored,
/// so strangers cannot influence a verdict. The clock lets the receiver spot two PCs whose clocks disagree.
/// </summary>
internal static class PeerPacket
{
    internal const int Length = 24;
    private const byte Version = 2;
    private static readonly byte[] Magic = "STPN"u8.ToArray();

    internal static byte[] Create(byte[] secret, byte round, ushort counter, DateTimeOffset sentAt)
    {
        var bytes = new byte[Length];
        Magic.CopyTo(bytes, 0);
        bytes[4] = Version;
        bytes[5] = round;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6), counter);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(8), sentAt.ToUnixTimeMilliseconds());
        Token(secret, bytes).CopyTo(bytes.AsSpan(16));
        return bytes;
    }

    internal static bool TryParse(ReadOnlySpan<byte> bytes, byte[] secret, out byte round) => TryParse(bytes, secret, out round, out _);

    internal static bool TryParse(ReadOnlySpan<byte> bytes, byte[] secret, out byte round, out DateTimeOffset sentAt)
    {
        round = 0;
        sentAt = default;
        if (bytes.Length != Length || !bytes[..4].SequenceEqual(Magic) || bytes[4] != Version || bytes[5] is < 1 or > 3
            || !CryptographicOperations.FixedTimeEquals(bytes[16..], Token(secret, bytes))) return false;
        var milliseconds = BinaryPrimitives.ReadInt64BigEndian(bytes[8..]);
        if (milliseconds is < 0 or > 253402300799999) return false;
        round = bytes[5];
        sentAt = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        return true;
    }

    private static byte[] Token(byte[] secret, ReadOnlySpan<byte> header) => HMACSHA256.HashData(secret, header[..16])[..8];
}
