using System.Globalization;
using System.IO;
using System.Net;
using SockTuner.Models;

namespace SockTuner.Services.Collection;

/// <summary>What the watch saw since it was last asked: the game flow's gaps, packet count and server.</summary>
public sealed record FlowWindow(IReadOnlyList<FlowGap> Gaps, string? Server, int Packets);

/// <summary>
/// Follows the flow a game server sends one process, and notes each wait between two of its packets.
/// One address and port count, so a side channel of the same server cannot fill a hole in the game's
/// packets. A new match brings a new server: the watch moves to it once the old flow has gone quiet.
/// The catalog's ports only narrow that move, and only for a game whose first flow used one of them.
/// Fed from the trace thread and emptied from the reporting timer.
/// </summary>
internal sealed class FlowGapWatch(int processId, IPAddress server, IReadOnlyList<PortRange> ports, int? serverPort = null)
{
    // Below this a wait cannot be felt at any tick rate; above the other the flow had simply ended.
    private const double MinimumMs = 50, MaximumMs = 30_000;
    private const int Capacity = 1_000;

    // How long the followed flow must be silent, and how much another must send meanwhile, to replace it.
    private const double QuietSeconds = 5, TakeoverSeconds = 2;
    private const int TakeoverPackets = 20;

    private readonly Lock _gate = new();
    private List<FlowGap> _gaps = [];
    private (IPAddress Address, int Port)? _flow;
    private readonly Dictionary<(IPAddress Address, int Port), (int Packets, DateTime Since)> _others = [];
    private int _packets;
    private DateTime? _last;

    /// <param name="target"><c>processId|address|from-to,from-to|port</c>, as carried by the host action
    /// request; the port is the one the flow was found on, empty when the server was found another way.</param>
    public static FlowGapWatch Parse(string? target)
    {
        var parts = target?.Split('|');
        if (parts is [var process, var address, var list, .. var rest] && rest.Length <= 1
            && int.TryParse(process, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 4
            && IPAddress.TryParse(address, out var server))
        {
            var ranges = list.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Range).ToArray();
            int? port = int.TryParse(rest.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var found) ? found : null;
            if (ranges.All(range => range is not null)) return new(id, server, ranges!, port);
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
            if (_flow is null)
            {
                if (!source.Equals(server) || !(serverPort is { } found ? port == found : Listed(port))) return;
                _flow = from;
            }
            else if (_flow != from)
            {
                if (_last is { } seen && (at - seen).TotalSeconds < QuietSeconds || GeoIpDatabase.IsPrivate(source)) return;
                if (!Listed(port) && (serverPort is not { } first || Listed(first))) return;
                var (count, since) = _others.GetValueOrDefault(from);
                if (count == 0 || (at - since).TotalSeconds > TakeoverSeconds) (count, since) = (0, at);
                _others[from] = (++count, since);
                if (count < TakeoverPackets) return;
                (_flow, _last) = (from, null);
            }

            _others.Clear();
            _packets++;
            if (_last is { } last && (at - last).TotalMilliseconds is var wait and > MinimumMs and < MaximumMs
                && _gaps.Count < Capacity)
                _gaps.Add(new(new DateTimeOffset(at), wait));
            _last = at;
        }
    }

    private bool Listed(int port) => ports.Count == 0 || ports.Any(range => range.Contains(port));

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
