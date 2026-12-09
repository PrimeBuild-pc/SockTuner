using System.Net;
using System.Security.Cryptography;
using SockTuner.Services.Collection;

namespace SockTuner.Models;

public enum PairingError { None, Malformed, Checksum, NotPublic, Expired, TooFar, OldVersion }

/// <summary>
/// What one side tells the other: its public IPv4 endpoint, a shared secret that only filters stray packets
/// (it is not encryption) and the UTC start of the test. Parsing is the trust boundary: a code can never
/// point SockTuner at a private, loopback or multicast address.
/// </summary>
/// <param name="Endpoint6">Optional global IPv6 endpoint; usually no NAT there, only the router's IPv6 firewall.</param>
public sealed record PairingCode(IPEndPoint Endpoint, byte[] Secret, DateTimeOffset Start, IPEndPoint? Endpoint6 = null)
{
    // 128 bits: the secret also keys the packet tags, so it must not be guessable from captured traffic.
    public const int SecretLength = 16;
    private const string Prefix = "STP2-";
    private const byte Version = 2;
    private static readonly TimeSpan MaximumLead = TimeSpan.FromMinutes(15);
    private const int PayloadLength = 1 + 4 + 2 + SecretLength + 8;
    private const int Ipv6Length = 16 + 2;

    public string Format()
    {
        var length = PayloadLength + (Endpoint6 is null ? 0 : Ipv6Length);
        var bytes = new byte[length + 2];
        bytes[0] = Version;
        Endpoint.Address.GetAddressBytes().CopyTo(bytes, 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(5), (ushort)Endpoint.Port);
        Secret.CopyTo(bytes, 7);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(7 + SecretLength), Start.ToUnixTimeSeconds());
        if (Endpoint6 is { } v6)
        {
            v6.Address.GetAddressBytes().CopyTo(bytes, PayloadLength);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(PayloadLength + 16), (ushort)v6.Port);
        }
        SHA256.HashData(bytes.AsSpan(0, length))[..2].CopyTo(bytes, length);
        return Prefix + Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static PairingCode? Parse(string? text, DateTimeOffset now, out PairingError error)
    {
        error = PairingError.Malformed;
        text = text?.Trim();
        if (text?.StartsWith("STP1-", StringComparison.Ordinal) == true) error = PairingError.OldVersion;
        if (text is null || !text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        byte[] bytes;
        try
        {
            var base64 = text[Prefix.Length..].Replace('-', '+').Replace('_', '/');
            bytes = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException) { return null; }
        var length = bytes.Length - 2;
        if (length is not (PayloadLength or PayloadLength + Ipv6Length) || bytes[0] != Version) return null;
        if (!SHA256.HashData(bytes.AsSpan(0, length))[..2].AsSpan().SequenceEqual(bytes.AsSpan(length)))
        {
            error = PairingError.Checksum;
            return null;
        }
        var port = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(5));
        var seconds = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(7 + SecretLength));
        if (port == 0 || seconds is < 0 or > 253402300799) return null;
        var address = new IPAddress(bytes.AsSpan(1, 4));
        if (!IsPublic(address.GetAddressBytes()))
        {
            error = PairingError.NotPublic;
            return null;
        }
        IPEndPoint? endpoint6 = null;
        if (length > PayloadLength)
        {
            var port6 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(PayloadLength + 16));
            if (port6 == 0) return null;
            var address6 = new IPAddress(bytes.AsSpan(PayloadLength, 16));
            if (!IsGlobal6(address6.GetAddressBytes()))
            {
                error = PairingError.NotPublic;
                return null;
            }
            endpoint6 = new IPEndPoint(address6, port6);
        }
        var start = DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (start <= now)
        {
            error = PairingError.Expired;
            return null;
        }

        // A host sets the start a few minutes ahead; anything much later is a typo that would leave the test waiting.
        if (start > now + MaximumLead)
        {
            error = PairingError.TooFar;
            return null;
        }
        error = PairingError.None;
        return new PairingCode(new IPEndPoint(address, port), bytes[7..(7 + SecretLength)], start, endpoint6);
    }

    private static bool IsPublic(byte[] a) => !(a[0] is 0 or 10 or 127 or >= 224
        || a[0] == 100 && a[1] is >= 64 and <= 127
        || a[0] == 169 && a[1] == 254
        || a[0] == 172 && a[1] is >= 16 and <= 31
        || a[0] == 192 && (a[1] == 168 || a[1] == 0 && a[2] == 0)
        || a[0] == 198 && a[1] is 18 or 19);

    /// <summary>Global unicast (2000::/3) outside the documentation prefix 2001:db8::/32.</summary>
    internal static bool IsGlobal6(byte[] a) => a.Length == 16 && (a[0] & 0xE0) == 0x20
        && !(a[0] == 0x20 && a[1] == 0x01 && a[2] == 0x0d && a[3] == 0xb8);
}

public enum PeerRole { Host, Guest }

public enum PeerNatFailure { None, PortUnavailable, NoStunReply, SameNetwork, PairingMismatch, MappingChanged, NetworkError }

/// <param name="ColdInbound">A datagram from the friend's IP and a never-contacted port reached this socket before this side sent anything.</param>
/// <param name="PunchInbound">The friend's datagram arrived while both sides were sending from the shared port.</param>
/// <param name="PunchSourceMatchesCode">The friend's source port matched the port in their code (their mapping is stable).</param>
/// <param name="ClockOffset">Smallest (local receive − friend send) time seen: clock difference plus one-way delay.</param>
/// <param name="PunchDelay">From this side's start of round 3 to the first round-3 packet received.</param>
/// <param name="Quality">Path measured from this side over the punched socket; its Endpoint is a label, never an address.</param>
/// <param name="QualityDetail">Why the path measurement failed, when it was attempted.</param>
/// <param name="Ipv6">The same rounds over IPv6, when both codes carried a global IPv6 endpoint.</param>
public sealed record PeerNatResult(PeerRole Role, int LocalPort, PeerNatFailure Failure, bool ColdInbound = false,
    bool PunchInbound = false, bool PunchSourceMatchesCode = false, string? Detail = null,
    TimeSpan? ClockOffset = null, TimeSpan? PunchDelay = null, UdpQualityReport? Quality = null, string? QualityDetail = null,
    PeerNatResult? Ipv6 = null)
{
    /// <summary>Rounds are scheduled by each PC's clock; past this the windows may not overlap and the verdict can be wrong.</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(2);
    public bool ClockSkewed => ClockOffset is { } offset && offset.Duration() > ClockTolerance;
}

public static class PeerNatReading
{
    /// <summary>Short English label for the anonymous report; the UI shows <see cref="Of"/>.</summary>
    public static string Label(PeerNatResult r) => r.Failure != PeerNatFailure.None ? $"No verdict ({r.Failure})"
        : r.ColdInbound ? "Open-like" : r.PunchInbound ? "Moderate-like" : "Strict-like or blocked inbound";

    /// <summary>
    /// Text for a public bug report (issue #67): verdict and timings only. The result type holds no address,
    /// code or secret, so none can leak here; the local port is left out too because it can equal the public one.
    /// </summary>
    public static string Report(PeerNatResult r, string appVersion, string windowsVersion)
    {
        static string YesNo(bool value) => value ? "yes" : "no";
        static string Seconds(TimeSpan? value) => value is { } v ? $"{v.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} s" : "not measured";
        var measured = r.Failure == PeerNatFailure.None;
        return string.Join(Environment.NewLine,
            "SockTuner friend test (NAT)",
            $"App: {appVersion}; Windows: {windowsVersion}",
            $"Role: {r.Role}",
            $"Verdict: {Label(r)}",
            $"Unsolicited packet received: {(measured ? YesNo(r.ColdInbound) : "not measured")}",
            $"Received while both sending: {(measured ? YesNo(r.PunchInbound) : "not measured")}",
            $"Friend's port matched their code: {(measured && r.PunchInbound ? YesNo(r.PunchSourceMatchesCode) : "not measured")}",
            $"First packet while both sending after: {Seconds(r.PunchDelay)}",
            $"Clock difference incl. one-way delay: {Seconds(r.ClockOffset)}{(r.ClockSkewed ? " (over 2 s: verdict may be wrong)" : "")}",
            $"Path quality: {PathQuality(r)}",
            $"IPv6 direct path: {Ipv6Reading(r)}",
            "No IP addresses, codes or ports are included.");
    }

    /// <summary>IPv6 usually has no NAT, so this reads the router's IPv6 firewall rather than a NAT type.</summary>
    public static string Ipv6Reading(PeerNatResult r) => r.Ipv6 switch
    {
        null => "Not tested: one of you has no global IPv6 address",
        { Failure: not PeerNatFailure.None } => "No verdict",
        { ColdInbound: true } => "Open: unsolicited packets arrive",
        { PunchInbound: true } => "Works once both send",
        _ => "Nothing received: blocked by the router's IPv6 firewall or by Windows"
    };

    /// <summary>Round trip, jitter and loss each way, invariant culture: the same text whatever the UI language.</summary>
    public static string PathQuality(PeerNatResult r)
    {
        if (r.Quality is not { } q) return r.QualityDetail is null ? "not measured" : "failed";
        var c = System.Globalization.CultureInfo.InvariantCulture;
        string Ms(double? value) => value is { } v ? v.ToString("0.0", c) + " ms" : "n/a";
        string Pct(double? value) => value is { } v ? v.ToString("0.0", c) + " %" : "n/a";
        return $"RTT median {Ms(q.MedianMs)}, P95 {Ms(q.P95Ms)}, jitter {Ms(q.JitterMs)}; loss to friend {Pct(q.UploadLossPercent)}, from friend {Pct(q.DownloadLossPercent)} ({q.Sent} packets)";
    }

    /// <summary>Verdict for the local NAT only. A silent result is never reported as a clean "Strict".</summary>
    public static string Of(PeerNatResult r) => r.Failure switch
    {
        PeerNatFailure.PortUnavailable => "Local port unavailable — no verdict. Close the game or choose another port explicitly.",
        PeerNatFailure.NoStunReply => "No STUN reply — SockTuner could not learn its public endpoint, so no code can be made.",
        PeerNatFailure.SameNetwork => "Both codes show the same public IP (same home network or shared connection) — no verdict.",
        PeerNatFailure.PairingMismatch => "The pairing code does not match this session — start again.",
        PeerNatFailure.MappingChanged => "The public port changed while waiting — start again; the code is no longer valid.",
        PeerNatFailure.NetworkError => "Network test unavailable — no NAT verdict.",
        _ when r.ColdInbound => "Open-like: your friend's packets reached this port from a new address without you contacting them first. A game's own check looks for exactly this.",
        _ when r.PunchInbound => "Moderate-like: packets arrive only after you send first. Peer connections usually work; a game that checks from outside may report Moderate.",
        _ => "Nothing arrived: Strict-like NAT, or inbound UDP blocked by Windows Firewall or security software. Allow SockTuner inbound and retry; this result alone cannot tell the two apart."
    };
}
