using System.Globalization;
using System.IO;
using System.Net;
using SockTuner.Models;

namespace SockTuner.Services.Collection;

/// <summary>
/// Notes each wait between two packets one server sends one process. Fed from the trace thread and
/// emptied from the reporting timer.
/// </summary>
internal sealed class FlowGapWatch(int processId, IPAddress server)
{
    // Below this a wait cannot be felt at any tick rate; above the other the flow had simply ended.
    private const double MinimumMs = 50, MaximumMs = 30_000;
    private const int Capacity = 1_000;

    private readonly Lock _gate = new();
    private List<FlowGap> _gaps = [];
    private DateTime? _last;

    /// <param name="target"><c>processId|address</c>, as carried by the host action request.</param>
    public static FlowGapWatch Parse(string? target)
    {
        var parts = target?.Split('|');
        return parts is [var process, var address]
            && int.TryParse(process, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 4
            && IPAddress.TryParse(address, out var server)
                ? new(id, server)
                : throw new InvalidDataException("A game process and a server address are required.");
    }

    public void Received(int process, IPAddress source, DateTime at)
    {
        if (process != processId || !source.Equals(server)) return;
        lock (_gate)
        {
            if (_last is { } last && (at - last).TotalMilliseconds is var wait and > MinimumMs and < MaximumMs
                && _gaps.Count < Capacity)
                _gaps.Add(new(new DateTimeOffset(at), wait));
            _last = at;
        }
    }

    /// <summary>Forgets what is pending after the trace dropped events.</summary>
    public void Discard()
    {
        lock (_gate)
        {
            _gaps = [];
            _last = null;
        }
    }

    public IReadOnlyList<FlowGap> Drain()
    {
        lock (_gate)
        {
            var drained = _gaps;
            _gaps = [];
            return drained;
        }
    }
}
