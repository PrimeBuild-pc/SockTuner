using System.Diagnostics;
using System.Net;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Services.Collection;

/// <summary>
/// Bounded, elevated capture of one process's UDP flows from the kernel network trace: remote
/// address, port, packet counts and arrival times. Headers only, never payloads, and nothing is
/// written to disk (real-time session).
/// </summary>
internal static class EtwUdpFlowCapture
{
    private const int MaximumArrivalsPerFlow = 2000;

    private sealed class Flow
    {
        public int Sent;
        public int Received;
        public long Bytes;
        public double First = double.NaN;
        public double Last;
        public readonly List<double> Arrivals = [];
    }

    internal static (IReadOnlyList<UdpFlowSample> Flows, string? Error) Capture(int processId, TimeSpan duration, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || TraceEventSession.IsElevated() != true)
            return ([], "Administrator rights are required to see a game's UDP traffic.");

        var flows = new Dictionary<(string Address, int Port), Flow>();
        var clock = Stopwatch.StartNew();
        void Record(IPAddress address, int port, int size, bool received)
        {
            var key = (address.ToString(), port);
            if (!flows.TryGetValue(key, out var flow)) flows[key] = flow = new Flow();
            var now = clock.Elapsed.TotalMilliseconds;
            if (double.IsNaN(flow.First)) flow.First = now;
            flow.Last = now;
            flow.Bytes += size;
            if (!received) { flow.Sent++; return; }
            flow.Received++;
            if (flow.Arrivals.Count < MaximumArrivalsPerFlow) flow.Arrivals.Add(now - flow.First);
        }

        try
        {
            using var session = new TraceEventSession(KernelTraceEventParser.KernelSessionName);
            session.StopOnDispose = true;
            session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);
            var kernel = session.Source.Kernel;
            kernel.UdpIpSend += data => { if (data.ProcessID == processId) Record(data.daddr, data.dport, data.size, false); };
            kernel.UdpIpRecv += data => { if (data.ProcessID == processId) Record(data.saddr, data.sport, data.size, true); };
            kernel.UdpIpSendIPV6 += data => { if (data.ProcessID == processId) Record(data.daddr, data.dport, data.size, false); };
            kernel.UdpIpRecvIPV6 += data => { if (data.ProcessID == processId) Record(data.saddr, data.sport, data.size, true); };

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stop.CancelAfter(duration);
            using var registration = stop.Token.Register(() => session.Stop());
            session.Source.Process();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            return ([], $"Could not read the game's UDP traffic: {exception.Message}");
        }

        return ([.. flows.Select(pair => new UdpFlowSample(pair.Key.Address, pair.Key.Port, pair.Value.Sent, pair.Value.Received,
            pair.Value.Bytes, (pair.Value.Last - pair.Value.First) / 1000, pair.Value.Arrivals))], null);
    }
}
