namespace SockTuner.Models;

/// <summary>
/// Stable section ids. Each navigation TabItem carries one as its AutomationId, so the header can be
/// renamed or translated without breaking health-finding routing, saved preferences or UI automation.
/// </summary>
public static class Sections
{
    public const string Home = "Home";
    public const string Games = "Games";
    public const string Optimize = "Optimize";
    public const string HomeNetwork = "HomeNetwork";
    public const string Recommendations = "Recommendations";
    public const string TuningPlan = "TuningPlan";
    public const string Preferences = "Preferences";
    public const string Presets = "Presets";
    public const string GamesPlay = "GamesPlay";
    public const string GamesMatch = "GamesMatch";
    public const string GamesRegionFilter = "GamesRegionFilter";
    public const string HomeDevices = "HomeDevices";
    public const string GamesPaths = "GamesPaths";
    public const string GamesDiagnosis = "GamesDiagnosis";
    public const string DnsResolvers = "DnsResolvers";

    /// <summary>
    /// The English names the analyzers put in a finding's Section and that older preferences saved.
    /// They stay readable in the findings grid; routing goes through this map.
    /// </summary>
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Dashboard"] = Home,
        // Findings from the gaming diagnosis open its own pivot, not the Play page in front of it.
        ["Gaming diagnostics"] = GamesDiagnosis,
        ["Diagnosis"] = GamesDiagnosis,
        ["Recommendations"] = Recommendations,
        ["DNS resolvers"] = DnsResolvers,
        ["Wi-Fi diagnostics"] = "WifiDiagnostics",
        ["Throughput & bufferbloat"] = "Throughput",
        ["Game ports & NAT"] = "GamePortsNat",
        ["Interfaces"] = "Interfaces",
        ["Host diagnostics"] = "HostDiagnostics",
        ["UDP quality"] = "UdpQuality",
        ["Tuning plan"] = TuningPlan,
        ["Interrupt affinity"] = "InterruptAffinity",
        ["Network details"] = "NetworkDetails",
        ["Adapters"] = "Adapters",
        ["NDIS & drivers"] = "NdisDrivers",
        ["Routes & DNS"] = "RoutesDns",
        ["Network profiles"] = "NetworkProfiles",
        ["Network bindings"] = "NetworkBindings",
        ["Offloads"] = "Offloads",
        ["TCP settings"] = "TcpSettings",
        ["QoS policies"] = "QosPolicies",
        ["Winsock catalog"] = "WinsockCatalog",
        ["History & comparison"] = "History",
        ["Tools & references"] = "ToolsReferences",
        ["Preferences"] = Preferences,
    };

    /// <summary>Every id a TabItem in the main window must carry.</summary>
    public static IReadOnlyCollection<string> All { get; } =
        [.. Names.Values.Distinct(), Games, Optimize, HomeNetwork, Presets, GamesPlay, GamesMatch, GamesRegionFilter, HomeDevices, GamesPaths];

    /// <summary>An id for a section id or a legacy English name; null when neither is known.</summary>
    public static string? Resolve(string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return null;
        var trimmed = nameOrId.Trim();
        var id = All.FirstOrDefault(known => string.Equals(known, trimmed, StringComparison.OrdinalIgnoreCase));
        return id ?? (Names.TryGetValue(trimmed, out var mapped) ? mapped : null);
    }
}
