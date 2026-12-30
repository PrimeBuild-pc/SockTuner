using System.Globalization;
using System.IO;
using System.Net;
using SockTuner.Models;

namespace SockTuner.Services.Collection;

/// <summary>What the watch saw since it was last asked: the game flow's gaps, packet count and server.</summary>
public sealed record FlowWindow(IReadOnlyList<FlowGap> Gaps, string? Server, int Packets);

/// <summary>
/// Follows the flow a game server sends one process, and notes each wait between two of its packets.
/// One address and port count, so a side channel cannot fill a hole in the game's packets. It starts
/// on the match's server and moves to whichever flow is clearly busier: a game opens side channels
/// before its own flow, and each new match brings a new server. The catalog's ports only add weight.
/// Fed from the trace thread and emptied from the reporting timer.
/// </summary>
internal sealed class FlowGapWatch(int processId, IPAddress server, IReadOnlyList<PortRange> ports)
{
    // Below this a wait cannot be felt at any tick rate; above the other the flow had simply ended.
    private const double MinimumMs = 50, MaximumMs = 30_000;
    private const int Capacity = 1_000;

    // Flows are compared over the last seconds; another replaces the followed one only when clearly busier.
    private const double WindowSeconds = 10, Lead = 1.5, ListedWeight = 1.5;
    private const int TakeoverPackets = 20;

    // A flow never followed before is a game still loading: its waits say nothing about the match.
    // One followed again after a long stall is not, so it is judged at once.
    private const double SettleSeconds = 10;

    private readonly Lock _gate = new();
    private List<FlowGap> _gaps = [];
    private (IPAddress Address, int Port)? _flow;
    private readonly Queue<(DateTime At, (IPAddress Address, int Port) Flow)> _recent = new();
    private readonly Dictionary<(IPAddress Address, int Port), int> _counts = [];
    private int _packets;
    private DateTime? _last;
    private DateTime _since;
    private readonly HashSet<(IPAddress Address, int Port)> _followed = [];

    /// <param name="target"><c>processId|address|from-to,from-to</c>, as carried by the host action request.</param>
    public static FlowGapWatch Parse(string? target)
    {
        var parts = target?.Split('|');
        if (parts is [var process, var address, var list]
            && int.TryParse(process, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 4
            && IPAddress.TryParse(address, out var server))
        {
            var ranges = list.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Range).ToArray();
            if (ranges.All(range => range is not null)) return new(id, server, ranges!);
        }

        throw new InvalidDataException("A game process and a server address are required.");

        static PortRange? Range(string text) =>
            text.Split('-') is [var from, var to]
            && int.TryParse(from, NumberStyles.None, CultureInfo.InvariantCulture, out var low)
            && int.TryParse(to, NumberStyles.None, CultureInfo.InvariantCulture, out var high)
                ? new(low, high)
                : null;
    }

    public void Received(int process, IPAddress source, int port, DateTime at)
    {
        if (process != processId) return;
        lock (_gate)
        {
            var from = (source, port);
            while (_recent.TryPeek(out var old) && (at - old.At).TotalSeconds > WindowSeconds)
            {
                _recent.Dequeue();
                if (--_counts[old.Flow] == 0) _counts.Remove(old.Flow);
            }

            if (GeoIpDatabase.IsPrivate(source)) return;
            _recent.Enqueue((at, from));
            _counts[from] = _counts.GetValueOrDefault(from) + 1;
            if (_flow is null)
            {
                if (!source.Equals(server)) return;
                (_flow, _since) = (from, at);
                _followed.Add(from);
            }
            else if (!_flow.Value.Equals(from)) // != would compare the addresses by reference.
            {
                if (_counts[from] < TakeoverPackets || Score(from) < Lead * Score(_flow.Value)) return;
                (_flow, _last, _since) = (from, null, _followed.Add(from) ? at : default);
            }

            _packets++;
            if (_last is { } last && (at - last).TotalMilliseconds is var wait and > MinimumMs and < MaximumMs
                && (last - _since).TotalSeconds >= SettleSeconds && _gaps.Count < Capacity)
                _gaps.Add(new(new DateTimeOffset(at), wait));
            _last = at;
        }
    }

    private double Score((IPAddress Address, int Port) flow) =>
        _counts.GetValueOrDefault(flow) * (ports.Any(range => range.Contains(flow.Port)) ? ListedWeight : 1);

    /// <summary>Forgets what is pending after the trace dropped events.</summary>
    public void Discard()
    {
        lock (_gate)
        {
            _gaps = [];
            _last = null;
        }
    }

    public FlowWindow Drain()
    {
        lock (_gate)
        {
            var drained = new FlowWindow(_gaps, _flow?.Address.ToString(), _packets);
            (_gaps, _packets) = ([], 0);
            return drained;
        }
    }
}
