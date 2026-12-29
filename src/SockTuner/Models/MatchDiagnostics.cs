using System.Text.Json.Serialization;
using SockTuner.Services;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Models;

/// <summary>What one match is recorded against. A null gateway or hop means there is none to probe.</summary>
public sealed record MatchTarget(
    GameTitle Game,
    int ProcessId,
    string ProcessName,
    string Server,
    string? Gateway,
    bool OverWifi,
    int? ServerPort = null);

/// <summary>The first answering hop beyond the gateway, probed by letting a packet expire there.</summary>
public sealed record MatchHop(string Address, int TimeToLive);

/// <summary>
/// The three probes of one moment, sent together. A null round trip is a probe nothing answered, or
/// one that had no address to go to.
/// </summary>
/// <param name="Packets">The game server's packets that arrived since the last tick; null when not watched.</param>
public sealed record MatchTick(DateTimeOffset At, double? GatewayMs, double? HopMs, double? ServerMs, int? SignalDbm = null,
    int? Packets = null);

/// <summary>A wait between two packets from the game server, long enough to be felt, ending at <paramref name="At"/>.</summary>
public sealed record FlowGap(DateTimeOffset At, double GapMs);

/// <summary>What every process moved over the network in the interval ending at <paramref name="At"/>.</summary>
public sealed record TrafficSecond(DateTimeOffset At, IReadOnlyList<AppTrafficSample> Apps);

/// <summary>
/// Everything measured during one match, on one clock. A null list means that signal was not watched,
/// which is different from an empty one: watched, and nothing happened.
/// </summary>
public sealed record MatchEvidence(
    MatchTarget Target,
    DateTimeOffset Started,
    DateTimeOffset Ended,
    MatchHop? Hop,
    IReadOnlyList<MatchTick> Ticks,
    IReadOnlyList<FlowGap>? FlowGaps = null,
    IReadOnlyList<TrafficSecond>? Traffic = null,
    IReadOnlyList<WifiLinkEvent>? WifiEvents = null,
    IReadOnlyList<DpcIsrWindow>? DriverWindows = null,
    string? TraceError = null)
{
    public TimeSpan Duration => Ended - Started;
}

public enum MatchCause
{
    /// <summary>Nothing went wrong.</summary>
    None,
    NotEnoughData,

    /// <summary>Between this PC and the router: Wi-Fi, adapter or driver.</summary>
    LocalLink,

    /// <summary>Between this PC and the router, on Wi-Fi, at regular intervals.</summary>
    WifiPeriodic,
    BackgroundProgram,

    /// <summary>The gateway was steady and the delay started further out.</summary>
    AccessLine,

    /// <summary>The path was steady and only the game had trouble.</summary>
    RouteOrServer,

    /// <summary>Beyond the router, with no hop in between to say whose side.</summary>
    BeyondRouter,

    /// <summary>Trouble was measured but nothing says where it started.</summary>
    Unlocated
}

public enum MatchCertainty
{
    Proven,
    Likely,
    NotKnown
}

/// <summary>What would settle a conclusion that is not proven.</summary>
public enum MatchSettle
{
    Nothing,
    LongerMatch,
    MoreMatches,
    PauseTheProgram,
    HopThatAnswers,
    RouterThatAnswers,
    ServerSignal,
    CompareOnOff,
    OtherTimes
}

/// <summary>A signal the analysis had to do without.</summary>
public enum MatchLimit
{
    GatewaySilent,
    HopSilent,
    ServerSilent,
    GameFlowNotWatched,
    TrafficNotWatched
}

/// <summary>The measured figures behind one conclusion. Null means not measured.</summary>
/// <param name="Events">Seconds of the match in which this trouble showed.</param>
/// <param name="Confirmed">How many of those also showed further along the path or in the game's own packets.</param>
public sealed record MatchFigures(
    double Minutes,
    int Events = 0,
    int Confirmed = 0,
    double? TypicalMs = null,
    double? WorstMs = null,
    double? PeriodSeconds = null,
    string? Program = null,
    double? ProgramMbps = null,
    int WifiDrops = 0,
    int WifiRoams = 0,
    string? Driver = null,
    int? SignalDbm = null);

/// <summary>
/// One statement about a match: where, how sure, and on what figures. The sentences are built when
/// read, so a saved match follows the language in use.
/// </summary>
public sealed record MatchConclusion(
    MatchCause Cause,
    NetworkSegment Segment,
    MatchCertainty Certainty,
    RemediationOwner Owner,
    MatchFigures Figures,
    MatchSettle Settle = MatchSettle.Nothing,
    bool OverWifi = false)
{
    [JsonIgnore]
    public string CertaintyDisplay => Certainty switch
    {
        MatchCertainty.Proven => Loc.T("Proven"),
        MatchCertainty.Likely => Loc.T("Likely"),
        _ => Loc.T("Not known yet")
    };

    [JsonIgnore]
    public string Headline => Cause switch
    {
        MatchCause.None => Loc.T("Nothing to change: the match was steady."),
        MatchCause.NotEnoughData => Loc.T("Too little data for a conclusion."),
        MatchCause.LocalLink => OverWifi
            ? Loc.T("The trouble starts between this PC and the router, over Wi-Fi.")
            : Loc.T("The trouble starts between this PC and the router, on the adapter or its driver."),
        MatchCause.WifiPeriodic => Loc.T("The Wi-Fi link stalls at regular intervals."),
        MatchCause.BackgroundProgram => Loc.F($"Trouble came while {Figures.Program} was using the network."),
        MatchCause.AccessLine => Loc.T("The router answered steadily and the delay started further out: the access line or the provider."),
        MatchCause.RouteOrServer => Loc.T("The path was steady and only the game had trouble: the route or the game server."),
        MatchCause.BeyondRouter => Loc.T("The trouble starts beyond the router: the provider, the route or the game server."),
        _ => Loc.T("Trouble was measured, but not where it started.")
    };

    [JsonIgnore]
    public string Evidence
    {
        get
        {
            var figures = Figures;
            if (Cause == MatchCause.NotEnoughData) return Loc.F($"{figures.Minutes:0} min recorded: {Math.Max(1, Math.Ceiling(MatchAnalyzer.MinimumDuration.TotalMinutes - figures.Minutes)):0} more needed.");
            if (Cause == MatchCause.None) return Loc.F($"{figures.Minutes:0} min recorded, no spike, loss or gap.");

            var parts = new List<string>
            {
                // Further out there is nothing further along to confirm it with.
                Cause is MatchCause.AccessLine or MatchCause.RouteOrServer or MatchCause.BeyondRouter
                    ? Loc.F($"{figures.Events} second(s) with trouble in {figures.Minutes:0} min.")
                    : Loc.F($"{figures.Events} second(s) with trouble in {figures.Minutes:0} min, {figures.Confirmed} also seen further along.")
            };
            if (figures.TypicalMs is { } typical && figures.WorstMs is { } worst)
                parts.Add(Loc.F($"Ping typically {typical:0} ms, at worst {worst:0} ms."));
            if (figures.PeriodSeconds is { } period) parts.Add(Loc.F($"It came back about every {period:0} s."));
            if (figures.ProgramMbps is { } mbps) parts.Add(Loc.F($"{figures.Program} moved {mbps:0.0} Mbps at those moments."));
            if (figures.WifiDrops + figures.WifiRoams > 0)
                parts.Add(Loc.F($"Wi-Fi dropped {figures.WifiDrops} time(s) and switched access point {figures.WifiRoams} time(s)."));
            if (figures.SignalDbm is { } signal) parts.Add(Loc.F($"Wi-Fi signal at those moments was {signal} dBm."));
            if (figures.Driver is { } driver) parts.Add(Loc.F($"Driver {driver} was busy at the same moments."));
            return string.Join(" ", parts);
        }
    }

    [JsonIgnore]
    public string? WouldSettle => Settle switch
    {
        MatchSettle.LongerMatch => Loc.T("A match of at least 10 minutes."),
        MatchSettle.MoreMatches => Loc.T("This happens rarely: a few more matches."),
        MatchSettle.PauseTheProgram => Loc.F($"Pause {Figures.Program} for one match and compare."),
        MatchSettle.HopThatAnswers => Loc.T("Nothing between the router and the server answers pings, so provider and route cannot be told apart."),
        MatchSettle.RouterThatAnswers => Loc.T("The router does not answer pings, so this PC's link cannot be ruled in or out."),
        MatchSettle.ServerSignal => Loc.T("The game server does not answer pings: the game's own packets must be watched, which needs administrator rights."),
        MatchSettle.CompareOnOff => Loc.T("A comparison with the setting on and off."),
        MatchSettle.OtherTimes => Loc.T("Matches at other times of day, or against another server region."),
        _ => null
    };
}

/// <summary>What one probed address did over the whole match.</summary>
public sealed record MatchPathStats(int Sent, int Received, double? MedianMs, double? P95Ms, double? JitterMs, double LossPercent);

/// <summary>
/// Delay the measurements show could come off. The three are different views and are never added
/// together. Null means not measured.
/// </summary>
/// <param name="LocalMs">Typical delay between this PC and the router.</param>
/// <param name="UnderLoadMs">What the ping to the server gained while other programs were transferring.</param>
/// <param name="ComparisonMs">What an on/off comparison actually removed.</param>
public sealed record RecoverableDelay(double? LocalMs, double? UnderLoadMs, double? ComparisonMs = null);

public sealed record MatchAnalysis(
    IReadOnlyList<MatchConclusion> Conclusions,
    IReadOnlyList<MatchLimit> Limits,
    MatchPathStats? Gateway,
    MatchPathStats? Hop,
    MatchPathStats? Server,
    PlayabilityGrade Grade,
    RecoverableDelay Recoverable);

/// <summary>A setting an on/off comparison left changed, with what is needed to put it back.</summary>
public sealed record KeptChange(Guid AdapterId, string SettingId, string Original, string Tested, string Name);

/// <summary>A match as it is kept: the figures and conclusions, not the raw timeline.</summary>
public sealed record MatchRecord(
    Guid Id,
    string GameId,
    string GameName,
    DateTimeOffset Started,
    DateTimeOffset Ended,
    string Server,
    string? Gateway,
    string? Hop,
    bool OverWifi,
    MatchAnalysis Analysis,
    IReadOnlyList<KeptChange>? Kept = null,
    Guid? AdapterId = null)
{
    [JsonIgnore]
    public TimeSpan Duration => Ended - Started;

    public static MatchRecord From(MatchEvidence evidence, MatchAnalysis analysis) => new(
        Guid.NewGuid(), evidence.Target.Game.Id, evidence.Target.Game.Name, evidence.Started, evidence.Ended,
        evidence.Target.Server, evidence.Target.Gateway, evidence.Hop?.Address, evidence.Target.OverWifi, analysis);
}
