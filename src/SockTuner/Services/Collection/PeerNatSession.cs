using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SockTuner.Models;

namespace SockTuner.Services.Collection;

/// <param name="Quality">Path measurement run over the punched socket after round 3; null skips it.</param>
/// <param name="QualityLead">How long the measuring side waits into its window, so a slightly late friend is already answering.</param>
/// <param name="QualityWindow">Length of each of the two measurement windows.</param>
public sealed record PeerNatTiming(TimeSpan Round, TimeSpan Gap, TimeSpan SendInterval, TimeSpan KeepAlive,
    UdpQualityOptions? Quality = null, TimeSpan QualityLead = default, TimeSpan QualityWindow = default)
{
    // 20 s at 20 packets/s per direction: lead 2 s + 20 s + 2 s settle + summary retries fit in 30 s.
    public static PeerNatTiming Default { get; } = new(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5),
        TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(15), new(20, 20), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));

    /// <summary>From the agreed start to the end of the last window.</summary>
    public TimeSpan Total => (Round + Gap) * 3 + Gap + (Quality is null ? TimeSpan.Zero : QualityWindow * 2);
}

public sealed record PeerNatOpen(PeerNatSession? Session, PeerNatFailure Failure, string? Detail = null);

/// <summary>
/// Two SockTuner instances take turns sending to each other so each side learns whether its own NAT accepts
/// unsolicited traffic from a new IP. Round 1: guest to host. Round 2: host to guest. Round 3: both, from the shared port.
/// In rounds 1 and 2 the sender uses a throw-away socket, so the listening side's own socket has never
/// sent to that peer and the arrival is a genuinely cold inbound packet. Fixed 16-byte packets, rate limited,
/// only ever to the endpoint in the validated code.
/// </summary>
public sealed class PeerNatSession : IDisposable
{
    private readonly PeerRole _role;
    private readonly UdpClient _udp;
    private readonly IPEndPoint? _stun;
    private readonly PeerNatTiming _timing;
    private readonly TimeProvider _time;
    private readonly bool _allowSameAddress;
    private readonly NatDiagnosticProbe _probe = new();
    private byte[] _secret = [];
    private DateTimeOffset _start;

    internal PeerNatSession(PeerRole role, UdpClient udp, IPEndPoint publicEndpoint, IPEndPoint? stun, PeerNatTiming timing,
        TimeProvider time, bool allowSameAddress)
    {
        (_role, _udp, Endpoint, _stun, _timing, _time, _allowSameAddress) = (role, udp, publicEndpoint, stun, timing, time, allowSameAddress);
    }

    public IPEndPoint Endpoint { get; }
    public int LocalPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
    internal byte[] Secret => _secret;

    /// <summary>Binds the port exclusively and learns its public mapping, keeping the socket for the whole session.</summary>
    public static async Task<PeerNatOpen> OpenAsync(PeerRole role, int localPort, CancellationToken token)
    {
        if (localPort is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(localPort));
        var udp = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
        try
        {
            try { udp.Client.Bind(new IPEndPoint(IPAddress.Any, localPort)); }
            catch (SocketException exception) { udp.Dispose(); return new(null, PeerNatFailure.PortUnavailable, exception.Message); }
            var addresses = await Dns.GetHostAddressesAsync(NatDiagnosticProbe.BehaviorServer, AddressFamily.InterNetwork, token);
            if (addresses.Length == 0) { udp.Dispose(); return new(null, PeerNatFailure.NetworkError, "No IPv4 address for the STUN server."); }
            var stun = new IPEndPoint(addresses[0], NatDiagnosticProbe.BehaviorPort);
            var binding = await new NatDiagnosticProbe().ExchangeAsync(udp, stun, stun, false, token);
            if (binding is null) { udp.Dispose(); return new(null, PeerNatFailure.NoStunReply); }
            return new(new PeerNatSession(role, udp, binding.Mapped, stun, PeerNatTiming.Default, TimeProvider.System, false),
                PeerNatFailure.None);
        }
        catch (SocketException exception) { udp.Dispose(); return new(null, PeerNatFailure.NetworkError, exception.Message); }
        catch { udp.Dispose(); throw; }
    }

    /// <summary>
    /// The same port on IPv6, when this PC has a global address. Learning it sends nothing: connecting a UDP socket only
    /// asks Windows which source address it would use. No STUN and no keep-alive, since IPv6 normally has no NAT.
    /// shortcut: assumes no NPTv6 rewriting the prefix; if a router does, packets just do not arrive and the result says so.
    /// </summary>
    public static PeerNatSession? OpenIpv6(PeerRole role, int localPort)
    {
        if (!Socket.OSSupportsIPv6) return null;
        IPAddress address;
        try
        {
            using var route = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            route.Connect(IPAddress.Parse("2001:4860:4860::8888"), 53);
            address = ((IPEndPoint)route.LocalEndPoint!).Address;
        }
        catch (SocketException) { return null; }
        if (!PairingCode.IsGlobal6(address.GetAddressBytes())) return null;
        var udp = new UdpClient(AddressFamily.InterNetworkV6) { ExclusiveAddressUse = true };
        try { udp.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, localPort)); }
        catch (SocketException) { udp.Dispose(); return null; }
        return new(role, udp, new IPEndPoint(address, localPort), null, PeerNatTiming.Default with { Quality = null },
            TimeProvider.System, false);
    }

    /// <summary>IPv4: the same public address. IPv6: the same /64, since every PC in a home has its own address.</summary>
    internal static bool SameNetwork(IPAddress a, IPAddress b) => a.AddressFamily == AddressFamily.InterNetworkV6
        ? a.GetAddressBytes().AsSpan(0, 8).SequenceEqual(b.GetAddressBytes().AsSpan(0, 8))
        : a.Equals(b);

    public PairingCode CreateHostCode(DateTimeOffset start)
    {
        _secret = RandomNumberGenerator.GetBytes(PairingCode.SecretLength);
        // Codes carry whole seconds; keep the same value here so both sides compare equal.
        _start = DateTimeOffset.FromUnixTimeSeconds(start.ToUnixTimeSeconds());
        return new(Endpoint, _secret, _start);
    }

    /// <summary>Guest adopts the host's secret and start; the returned code is what the host must enter.</summary>
    public PairingCode AcceptHostCode(PairingCode host)
    {
        (_secret, _start) = (host.Secret, host.Start);
        return new(Endpoint, _secret, _start);
    }

    public async Task<PeerNatResult> RunAsync(PairingCode peer, CancellationToken token)
    {
        PeerNatResult Fail(PeerNatFailure failure, string? detail = null) => new(_role, LocalPort, failure, Detail: detail);
        if (_secret.Length == 0 || !peer.Secret.AsSpan().SequenceEqual(_secret) || peer.Start != _start)
            return Fail(PeerNatFailure.PairingMismatch);
        if (!_allowSameAddress && SameNetwork(peer.Endpoint.Address, Endpoint.Address)) return Fail(PeerNatFailure.SameNetwork);

        // Keep the NAT mapping alive until the start, and stop if it moved: the code would then point nowhere.
        for (var remaining = _start - _time.GetUtcNow(); remaining > TimeSpan.Zero; remaining = _start - _time.GetUtcNow())
        {
            await Task.Delay(remaining < _timing.KeepAlive ? remaining : _timing.KeepAlive, _time, token);
            if (_stun is null || _start - _time.GetUtcNow() <= TimeSpan.Zero) continue;
            var binding = await _probe.ExchangeAsync(_udp, _stun, _stun, false, token);
            if (binding is not null && !binding.Mapped.Equals(Endpoint)) return Fail(PeerNatFailure.MappingChanged);
        }

        var step = _timing.Round + _timing.Gap;
        var coldRound = _role == PeerRole.Host ? 1 : 2;
        var sendRound = _role == PeerRole.Host ? 2 : 1;
        using var end = CancellationTokenSource.CreateLinkedTokenSource(token);
        end.CancelAfter(step * 3 + _timing.Gap);
        var seen = new bool[4];
        var punchPortMatches = false;
        TimeSpan? clockOffset = null, punchDelay = null;
        IPEndPoint? punchSource = null;
        var punchStart = _start + step * 2;
        var receiver = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    UdpReceiveResult packet;
                    // Windows reports an ICMP "port unreachable" for our own send as a receive error; it is not a verdict.
                    try { packet = await _udp.ReceiveAsync(end.Token); }
                    catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionReset) { continue; }
                    // Classified by the round inside the packet, so a skewed clock cannot turn a cold packet into a late one.
                    if (!packet.RemoteEndPoint.Address.Equals(peer.Endpoint.Address)
                        || !PeerPacket.TryParse(packet.Buffer, _secret, out var round, out var sentAt)) continue;
                    var now = _time.GetUtcNow();
                    seen[round] = true;
                    // The smallest sample has the least network delay in it, so it is closest to the pure clock difference.
                    if (clockOffset is null || now - sentAt < clockOffset) clockOffset = now - sentAt;
                    if (round == 3) punchDelay ??= now > punchStart ? now - punchStart : TimeSpan.Zero;
                    if (round == 3) punchSource ??= packet.RemoteEndPoint;
                    if (round == 3 && packet.RemoteEndPoint.Port == peer.Endpoint.Port) punchPortMatches = true;
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { } // the sender path reports a broken network; the receiver just stops
        });
        try
        {
            using var throwaway = new UdpClient(_udp.Client.AddressFamily);
            await SendRoundAsync(sendRound, throwaway, peer.Endpoint, _start + step * (sendRound - 1), end.Token);
            await SendRoundAsync(3, _udp, peer.Endpoint, punchStart, end.Token);
            await Task.Delay(_timing.Gap, _time, end.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (SocketException exception)
        {
            await end.CancelAsync();
            await receiver;
            return Fail(PeerNatFailure.NetworkError, exception.Message);
        }
        await end.CancelAsync();
        await receiver;
        token.ThrowIfCancellationRequested();
        (UdpQualityReport? Report, string? Detail) quality = default;
        // Only a side that received round 3 has a path to measure; the friend's own run then reports the missing reply.
        if (_timing.Quality is { } options && punchSource is { } friend)
            quality = await MeasurePathAsync(options, friend, _start + step * 3 + _timing.Gap, token);
        return new(_role, LocalPort, PeerNatFailure.None, seen[coldRound], seen[3], punchPortMatches,
            ClockOffset: clockOffset, PunchDelay: punchDelay, Quality: quality.Report, QualityDetail: quality.Detail);
    }

    /// <summary>
    /// Two windows on the punched socket: first the guest measures and the host answers, then the reverse, so each side
    /// gets the path seen from its own end. The key is derived from the shared secret, so only the friend can take part.
    /// </summary>
    private async Task<(UdpQualityReport?, string?)> MeasurePathAsync(UdpQualityOptions options, IPEndPoint friend,
        DateTimeOffset begin, CancellationToken token)
    {
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, _secret, 32, info: "SockTuner friend path quality"u8.ToArray());
        var window = _timing.QualityWindow;
        try
        {
            var (measureAt, answerAt) = _role == PeerRole.Guest ? (begin, begin + window) : (begin + window, begin);
            if (_role == PeerRole.Host) await AnswerAsync(answerAt);
            var result = await MeasureAsync(measureAt);
            if (_role == PeerRole.Guest) await AnswerAsync(answerAt);
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(key); }

        async Task AnswerAsync(DateTimeOffset from)
        {
            await WaitUntilAsync(from, token);
            using var responder = new UdpQualityResponder(_udp, key);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(Remaining(from + window));
            try { await responder.RunAsync(stop.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (SocketException) { } // the measuring side reports the missing replies
        }

        async Task<(UdpQualityReport?, string?)> MeasureAsync(DateTimeOffset from)
        {
            await WaitUntilAsync(from + _timing.QualityLead, token);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(Remaining(from + window));
            var probe = new UdpQualityProbe(_timing.QualityLead, _timing.QualityLead / 4);
            try { return (await probe.MeasureAsync(_udp, friend, key, options, "friend", null, stop.Token), null); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (null, "The path measurement ran out of time."); }
            catch (IOException exception) { return (null, exception.Message); }
            catch (SocketException exception) { return (null, exception.Message); }
        }
    }

    private TimeSpan Remaining(DateTimeOffset until) => until - _time.GetUtcNow() is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

    private async Task WaitUntilAsync(DateTimeOffset at, CancellationToken token)
    {
        if (Remaining(at) is var wait && wait > TimeSpan.Zero) await Task.Delay(wait, _time, token);
    }

    private async Task SendRoundAsync(int round, UdpClient from, IPEndPoint to, DateTimeOffset begin, CancellationToken token)
    {
        var wait = begin - _time.GetUtcNow();
        if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, token);
        var until = begin + _timing.Round;
        for (ushort counter = 0; _time.GetUtcNow() < until; counter++)
        {
            await from.SendAsync(PeerPacket.Create(_secret, (byte)round, counter, _time.GetUtcNow()), to, token);
            await Task.Delay(_timing.SendInterval, _time, token);
        }
    }

    public void Dispose() => _udp.Dispose();
}
