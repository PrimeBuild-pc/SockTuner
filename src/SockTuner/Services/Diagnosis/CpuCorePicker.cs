using SockTuner.Models;

namespace SockTuner.Services.Diagnosis;

/// <summary>Which core to pin a device's interrupts to, and why — topology-aware, never a flat "quietest of all" guess.</summary>
public sealed record CpuCoreChoice(int CoreIndex, double PercentProcessorTime, string Reason);

/// <summary>
/// Chooses a target core for an interrupt-affinity recommendation from real CPU topology, not a
/// single "quietest core overall" guess: on a hybrid chip (Intel P-core/E-core) an E-core is never
/// picked while a P-core exists, on a multi-chiplet AMD part the core comes from whichever L3
/// group (CCD/CCX) is already carrying the most load, and physical cores are compared by the
/// combined load of their SMT siblings. L3 size (AMD X3D) is deliberately not considered: no vendor
/// guidance says which CCD should take device interrupts.
/// The physical core of CPU 0 is used only when nothing else qualifies, per
/// https://techcommunity.microsoft.com/blog/networkingblog/synthetic-accelerations-in-a-nutshell-%E2%80%93-windows-server-2012/447792
/// and https://docs.aws.amazon.com/AWSEC2/latest/WindowsGuide/enhanced-networking-os.html
/// </summary>
public static class CpuCorePicker
{
    public static CpuCoreChoice? PickQuietest(IReadOnlyList<CpuCoreUsage> usage, CpuTopologyResult topology)
    {
        if (usage.Count == 0)
        {
            return null;
        }

        var topologyByCore = topology.Cores.ToDictionary(core => core.CoreIndex);
        var candidates = usage;
        var notes = new List<string>();

        if (topology.IsHybrid && topology.MaxEfficiencyClass is { } maxEfficiency)
        {
            var performanceCores = candidates
                .Where(core => topologyByCore.TryGetValue(core.CoreIndex, out var info) && info.EfficiencyClass == maxEfficiency)
                .ToArray();
            if (performanceCores.Length > 0)
            {
                candidates = performanceCores;
                notes.Add("restricted to performance cores on this hybrid chip");
            }
        }

        if (topology.IsMultiCcd)
        {
            var groups = candidates
                .Where(core => topologyByCore.TryGetValue(core.CoreIndex, out var info) && info.L3GroupId is not null)
                .GroupBy(core => topologyByCore[core.CoreIndex].L3GroupId!.Value)
                .ToArray();
            if (groups.Length > 1)
            {
                var busiestGroup = groups.OrderByDescending(group => group.Average(core => core.PercentProcessorTime)).First();
                candidates = busiestGroup.ToArray();
                notes.Add("kept on the L3 cache group (CCD/CCX) that is carrying the most load right now");
            }
        }

        if (candidates.Count == 0)
        {
            candidates = usage; // The topology filters found nothing to work with; fall back to a plain quietest-core pick.
        }

        // A processor without topology data counts as a physical core of its own.
        int PhysicalCore(int index) =>
            topologyByCore.TryGetValue(index, out var info) && info.PhysicalCoreId is { } id ? id : -1 - index;

        var awayFromCpu0 = candidates.Where(core => PhysicalCore(core.CoreIndex) != PhysicalCore(0)).ToArray();
        if (awayFromCpu0.Length > 0 && awayFromCpu0.Length < candidates.Count)
        {
            candidates = awayFromCpu0;
            notes.Add("kept off the physical core of CPU 0, which tends to carry more system work");
        }

        // Load counts every thread of the physical core, so the idle sibling of a busy thread is not "quiet".
        var coreLoad = usage
            .GroupBy(core => PhysicalCore(core.CoreIndex))
            .ToDictionary(group => group.Key, group => group.Sum(core => core.PercentProcessorTime));
        if (candidates.GroupBy(core => PhysicalCore(core.CoreIndex)).Any(group => group.Count() > 1))
        {
            notes.Add("comparing physical cores by the combined load of their threads");
        }

        var quietest = candidates
            .OrderBy(core => coreLoad[PhysicalCore(core.CoreIndex)])
            .ThenBy(core => core.PercentProcessorTime)
            .First();
        var reason = notes.Count == 0
            ? "the quietest core on this machine right now"
            : $"the quietest core after this machine's own topology was taken into account ({string.Join(", ", notes)})";
        return new CpuCoreChoice(quietest.CoreIndex, quietest.PercentProcessorTime, reason);
    }
}
