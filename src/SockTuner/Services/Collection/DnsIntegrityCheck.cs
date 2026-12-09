using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace SockTuner.Services.Collection;

/// <summary>What a resolver said: the response code (0 NOERROR, 2 SERVFAIL, 3 NXDOMAIN) and how many answers it gave.</summary>
public readonly record struct DnsReply(int ResponseCode, int Answers);

/// <summary>
/// Two questions every resolver in use is asked once. A made-up name must come back "no such name":
/// an address instead means the provider redirects typos to its own page. dnssec-failed.org is signed
/// wrongly on purpose, so a resolver that checks DNSSEC refuses it (SERVFAIL) and one that answers it does not check.
/// </summary>
public sealed record DnsIntegrityResult(string Resolver, DnsReply? MadeUpName, DnsReply? BrokenSignature)
{
    public const string BrokenSignatureName = "dnssec-failed.org";

    public bool? RedirectsMissingNames => MadeUpName is { } reply
        ? reply.ResponseCode == 0 && reply.Answers > 0
        : null;

    public bool? ValidatesDnssec => BrokenSignature is { } reply
        ? reply.ResponseCode == 2 ? true : reply.ResponseCode == 0 && reply.Answers > 0 ? false : null
        : null;

    public static async Task<DnsIntegrityResult> CheckAsync(IPAddress resolver, CancellationToken cancellationToken)
    {
        // shortcut: a random .com label could exist in theory; at 16 random hex digits the odds are negligible.
        var madeUp = $"socktuner-{Guid.NewGuid():N}"[..26] + ".com";
        return new DnsIntegrityResult(resolver.ToString(),
            await AskAsync(resolver, madeUp, cancellationToken),
            await AskAsync(resolver, BrokenSignatureName, cancellationToken));
    }

    /// <summary>One A query; null when no matching reply came back within four seconds.</summary>
    internal static async Task<DnsReply?> AskAsync(IPAddress server, string hostname, CancellationToken cancellationToken)
    {
        using var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        var transactionId = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        var endpoint = new IPEndPoint(server, DnsBenchmarkProbe.DnsPort);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));   // a validating resolver can take seconds to give up on a bad chain
        try
        {
            await socket.SendToAsync(DnsBenchmarkProbe.BuildQuery(transactionId, hostname), SocketFlags.None, endpoint, deadline.Token);
            var buffer = new byte[512];
            var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, endpoint, deadline.Token);
            return Parse(buffer.AsSpan(0, received.ReceivedBytes), transactionId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    internal static DnsReply? Parse(ReadOnlySpan<byte> reply, ushort transactionId) =>
        reply.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(reply) != transactionId || (reply[2] & 0x80) == 0
            ? null
            : new DnsReply(reply[3] & 0x0F, BinaryPrimitives.ReadUInt16BigEndian(reply[6..]));
}
