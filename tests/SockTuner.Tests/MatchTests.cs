using System.IO;
using System.Net;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Tests;

public class MatchTests
{
    private const string Server = "203.0.113.7", Gateway = "192.168.1.1", HopAddress = "100.64.0.1";
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 20, 0, 0, TimeSpan.Zero);
    private static readonly int[] Spikes = [100, 101, 320, 555, 800];

    private static readonly GameTitle Game = new("test", "Test Game", ["game.exe"], GameProfiles.All[0].Id,
        "udp", [], "", null, null, "");

    private static DateTimeOffset At(int second) => Start.AddSeconds(second);

    /// <summary>A quarter of an hour, steady unless a signal says otherwise.</summary>
    private static MatchEvidence Evidence(
        int seconds = 900,
        bool wifi = false,
        Func<int, double?>? gateway = null,
        Func<int, double?>? hop = null,
        Func<int, double?>? server = null,
        IReadOnlyList<FlowGap>? gaps = null,
        IReadOnlyList<TrafficSecond>? traffic = null,
        bool hasHop = true,
        bool watched = true) => new(
            new(Game, 4242, "game", Server, Gateway, wifi),
            Start, At(seconds), hasHop ? new(HopAddress, 2) : null,
            [.. Enumerable.Range(0, seconds).Select(i => new MatchTick(At(i),
                gateway is null ? 2 : gateway(i),
                !hasHop ? null : hop is null ? 12 : hop(i),
                server is null ? 30 : server(i)))],
            // Unless a test says what the packets did, they stall whenever the server ping does.
            watched ? gaps ?? [.. Enumerable.Range(0, seconds).Where(i => server?.Invoke(i) > 100)
                .Select(i => new FlowGap(At(i), 400))] : null,
            watched ? traffic ?? [] : null);

    private static Func<int, double?> Spiking(double normal, params int[] at) => i => at.Contains(i) ? normal + 150 : normal;

    private static MatchConclusion Only(MatchEvidence evidence) => Assert.Single(MatchAnalyzer.Analyze(evidence).Conclusions);

    private static TrafficSecond Downloading(int second, string name = "updater") =>
        new(At(second), [new(900, name, 0, 5_000_000, 1)]);

    [Fact]
    public void TroubleAlreadyAtTheRouterIsTheLocalLink()
    {
        var found = Only(Evidence(gateway: Spiking(2, Spikes), hop: Spiking(12, Spikes), server: Spiking(30, Spikes)));

        Assert.Equal((MatchCause.LocalLink, MatchCertainty.Proven, NetworkSegment.LocalNicDriver),
            (found.Cause, found.Certainty, found.Segment));
        Assert.Equal((5, 5), (found.Figures.Events, found.Figures.Confirmed));
        Assert.Equal(152, found.Figures.WorstMs);
    }

    [Fact]
    public void SlowRouterRepliesAloneAreOnlyLikely()
    {
        var found = Only(Evidence(gateway: Spiking(2, Spikes)));

        Assert.Equal((MatchCause.LocalLink, MatchCertainty.Likely), (found.Cause, found.Certainty));
        Assert.NotNull(found.WouldSettle);
    }

    [Fact]
    public void SteadyRouterWithDelayFurtherOutIsTheAccessLine()
    {
        var found = Only(Evidence(hop: Spiking(12, Spikes), server: Spiking(30, Spikes)));

        Assert.Equal((MatchCause.AccessLine, MatchCertainty.Proven, NetworkSegment.IspAccess),
            (found.Cause, found.Certainty, found.Segment));
        Assert.Equal(RemediationOwner.OutOfScope, found.Owner);
    }

    [Fact]
    public void SteadyPathWithGameTroubleIsRouteOrServer()
    {
        var found = Only(Evidence(gaps: [.. Spikes.Select(second => new FlowGap(At(second), 400))]));

        Assert.Equal((MatchCause.RouteOrServer, MatchCertainty.Likely), (found.Cause, found.Certainty));
    }

    [Fact]
    public void LostPingsWhileTheGamesPacketsFlowAreNotTrouble()
    {
        var found = Only(Evidence(server: second => Spikes.Contains(second) ? null : 30, gaps: []));

        Assert.Equal(MatchCause.None, found.Cause);
    }

    [Theory]
    [InlineData(4.5, MatchCause.None)]
    [InlineData(5.5, MatchCause.RouteOrServer)]
    public void OnlyWaitsOfFiveServerUpdatesAreTrouble(double updates, MatchCause cause)
    {
        // Slow enough that the 50 ms floor does not decide.
        var game = Game with { ProfileId = GameProfiles.All.First(profile => profile.TickRateHz == 30).Id };
        var wait = updates * game.Profile.TickIntervalMs;
        var evidence = Evidence(gaps: [.. Spikes.Select(second => new FlowGap(At(second), wait))]);
        var found = Only(evidence with { Target = evidence.Target with { Game = game } });

        Assert.Equal(cause, found.Cause);
    }

    [Fact]
    public void AHopThatOftenAnswersLateDoesNotBlameTheLine()
    {
        // Slow one second in ten: three of the troubled seconds land next to such a reply by accident.
        var found = Only(Evidence(hop: second => second % 10 == 0 ? 80 : 12,
            gaps: [.. new[] { 100, 201, 320, 555, 655, 805, 815, 825 }.Select(second => new FlowGap(At(second), 400))]));

        Assert.Equal((MatchCause.RouteOrServer, 8), (found.Cause, found.Figures.Events));
    }

    [Fact]
    public void SpikesWhileAProgramTransfersNameThatProgram()
    {
        var analysis = MatchAnalyzer.Analyze(Evidence(
            gateway: Spiking(2, Spikes), server: Spiking(30, Spikes),
            traffic: [.. Spikes.Select(second => Downloading(second))]));

        var found = analysis.Conclusions[0];
        Assert.Equal((MatchCause.BackgroundProgram, MatchCertainty.Likely), (found.Cause, found.Certainty));
        Assert.Equal("updater", found.Figures.Program);
        Assert.Contains("updater", found.Headline);
    }

    [Fact]
    public void AProgramBusyAllMatchExplainsNothing()
    {
        var analysis = MatchAnalyzer.Analyze(Evidence(gateway: Spiking(2, Spikes),
            traffic: [.. Enumerable.Range(0, 900).Select(second => Downloading(second))]));

        Assert.DoesNotContain(analysis.Conclusions, item => item.Cause == MatchCause.BackgroundProgram);
    }

    [Fact]
    public void RegularSpikesOnWiFiAreReportedWithTheirPeriod()
    {
        int[] every = [.. Enumerable.Range(1, 14).Select(i => i * 60)];
        var found = Only(Evidence(wifi: true, gateway: Spiking(2, every)));

        Assert.Equal((MatchCause.WifiPeriodic, MatchCertainty.Likely, NetworkSegment.Lan),
            (found.Cause, found.Certainty, found.Segment));
        Assert.Equal(60, found.Figures.PeriodSeconds);
    }

    [Fact]
    public void WithoutAnAnsweringHopProviderAndRouteStayApart()
    {
        var analysis = MatchAnalyzer.Analyze(Evidence(hasHop: false, server: Spiking(30, Spikes)));

        var found = Assert.Single(analysis.Conclusions);
        Assert.Equal((MatchCause.BeyondRouter, MatchCertainty.NotKnown, MatchSettle.HopThatAnswers),
            (found.Cause, found.Certainty, found.Settle));
        Assert.Contains(MatchLimit.HopSilent, analysis.Limits);
    }

    [Fact]
    public void ASilentRouterIsSaidAndNothingIsClearedByIt()
    {
        var trouble = Only(Evidence(gateway: _ => null, server: Spiking(30, Spikes)));
        var quiet = MatchAnalyzer.Analyze(Evidence(gateway: _ => null));

        Assert.Equal((MatchCause.Unlocated, MatchCertainty.NotKnown), (trouble.Cause, trouble.Certainty));
        Assert.Contains(MatchLimit.GatewaySilent, quiet.Limits);
        Assert.Equal(MatchCertainty.NotKnown, Assert.Single(quiet.Conclusions).Certainty);
    }

    [Fact]
    public void ASilentServerLowersTheCertaintyOfAHealthyMatch()
    {
        var watched = MatchAnalyzer.Analyze(Evidence(server: _ => null));
        var blind = MatchAnalyzer.Analyze(Evidence(server: _ => null, watched: false));

        Assert.Contains(MatchLimit.ServerSilent, watched.Limits);
        Assert.Equal((MatchCause.None, MatchCertainty.Likely),
            (watched.Conclusions[0].Cause, watched.Conclusions[0].Certainty));
        Assert.Equal(PlayabilityGrade.Unmeasured, watched.Grade);
        Assert.Equal((MatchCertainty.NotKnown, MatchSettle.ServerSignal),
            (blind.Conclusions[0].Certainty, blind.Conclusions[0].Settle));
    }

    [Fact]
    public void AShortMatchConcludesNothing()
    {
        var found = Only(Evidence(seconds: 300, gateway: Spiking(2, 10, 50, 90, 130)));

        Assert.Equal((MatchCause.NotEnoughData, MatchCertainty.NotKnown, MatchSettle.LongerMatch),
            (found.Cause, found.Certainty, found.Settle));
    }

    [Fact]
    public void AHealthyMatchHasNothingToChange()
    {
        var analysis = MatchAnalyzer.Analyze(Evidence());

        var found = Assert.Single(analysis.Conclusions);
        Assert.Equal((MatchCause.None, MatchCertainty.Proven), (found.Cause, found.Certainty));
        Assert.Empty(analysis.Limits);
        Assert.Equal(2, analysis.Recoverable.LocalMs);
        Assert.Null(analysis.Recoverable.UnderLoadMs);
        Assert.Null(analysis.Recoverable.ComparisonMs);
    }

    [Fact]
    public void AHopSlowOnItsOwnIsNotTrouble() =>
        Assert.Equal(MatchCause.None, Only(Evidence(hop: Spiking(12, Spikes))).Cause);

    [Fact]
    public void RecoverableDelayUnderLoadIsTheMeasuredRise()
    {
        var analysis = MatchAnalyzer.Analyze(Evidence(
            server: i => i < 60 ? 42 : 30,
            traffic: [.. Enumerable.Range(0, 60).Select(second => Downloading(second))]), comparisonMs: 3);

        Assert.Equal(12, analysis.Recoverable.UnderLoadMs);
        Assert.Equal(3, analysis.Recoverable.ComparisonMs);
    }

    [Fact]
    public void ARareEventBecomesLikelyOnlyAcrossMatches()
    {
        var evidence = Evidence(server: Spiking(30, 100));
        var records = Enumerable.Range(0, 3)
            .Select(_ => MatchRecord.From(evidence, MatchAnalyzer.Analyze(evidence))).ToArray();
        Assert.Equal(MatchSettle.MoreMatches, records[0].Analysis.Conclusions[0].Settle);

        Assert.Equal(MatchCertainty.NotKnown, MatchAnalyzer.AcrossMatches(records[0], records[..2])[0].Certainty);
        Assert.Equal(MatchCertainty.Likely, MatchAnalyzer.AcrossMatches(records[0], records)[0].Certainty);
    }

    [Fact]
    public void RecordsSurviveSavingAndAddressesAreRedactedOnExport()
    {
        var evidence = Evidence(gateway: Spiking(2, Spikes));
        var record = MatchRecord.From(evidence, MatchAnalyzer.Analyze(evidence));
        var path = Path.Combine(Path.GetTempPath(), $"socktuner-match-{Guid.NewGuid():N}", "matches.json");
        try
        {
            MatchStore.Add(record, path);
            var loaded = Assert.Single(MatchStore.Load(path));
            Assert.Equal(record.Analysis.Conclusions[0], loaded.Analysis.Conclusions[0]);

            var redacted = MatchStore.SerializeJson([loaded], redact: true);
            Assert.DoesNotContain(Server, redacted);
            Assert.DoesNotContain(Gateway, redacted);
            Assert.DoesNotContain(HopAddress, redacted);
            Assert.Contains("localLink", redacted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(Server, MatchStore.SerializeJson([loaded], redact: false));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }

        // Complete removal deletes this whole tree.
        Assert.StartsWith(AppDataRemoval.PublisherDirectory, MatchStore.DefaultPath);
    }

    [Fact]
    public void GapsAreTheWaitsBetweenTheServersPacketsToTheGame()
    {
        var watch = FlowGapWatch.Parse($"4242|{Server}|9000-9100");
        var start = new DateTime(2026, 12, 29, 20, 0, 0, DateTimeKind.Local);

        watch.Received(4242, IPAddress.Parse(Server), 9025, start.AddSeconds(-10)); // past the loading time
        watch.Received(4242, IPAddress.Parse(Server), 9025, start);
        watch.Received(4242, IPAddress.Parse(Server), 9025, start.AddMilliseconds(16));
        watch.Received(999, IPAddress.Parse(Server), 9025, start.AddMilliseconds(200));
        watch.Received(4242, IPAddress.Parse(Server), 9025, start.AddMilliseconds(316));
        Assert.Equal(300, Assert.Single(watch.Drain().Gaps).GapMs, 3);

        watch.Discard();
        watch.Received(4242, IPAddress.Parse(Server), 9025, start.AddSeconds(10));
        Assert.Empty(watch.Drain().Gaps);

        foreach (var target in new[] { null, "4242", "4242|1.1.1.1", "4|1.1.1.1|", "4242|host.example|", "a|1.1.1.1|", "4242|1.1.1.1|9000" })
            Assert.Throws<InvalidDataException>(() => FlowGapWatch.Parse(target));
    }

    [Fact]
    public void WaitsWhileTheFlowIsStillLoadingAreNotGaps()
    {
        var watch = FlowGapWatch.Parse($"4242|{Server}|9000-9100");
        var start = new DateTime(2026, 12, 29, 20, 0, 0, DateTimeKind.Local);

        foreach (var at in new[] { 0.0, 0.5, 9.9, 10.4, 10.9 }) watch.Received(4242, IPAddress.Parse(Server), 9025, start.AddSeconds(at));

        var window = watch.Drain();
        Assert.Equal(500, Assert.Single(window.Gaps).GapMs, 3); // only the one that began after ten seconds
        Assert.Equal(5, window.Packets);
    }

    [Fact]
    public async Task TheElevatedStreamCarriesTheGaps()
    {
        var writer = new StringWriter();
        await HostActionHost.StreamAsync(writer, Guid.NewGuid(), TimeSpan.FromSeconds(5),
            (emit, _) => { emit([], 0); return null; }, CancellationToken.None,
            () => new([new FlowGap(Start, 250)], Server, 30));

        Assert.Contains("250", writer.ToString());
    }

    private static MatchSources Sources(CancellationTokenSource end, int ticks,
        Func<Action<MatchTrace>, CancellationToken, Task>? trace = null)
    {
        var now = Start;
        var waits = 0;
        return new()
        {
            Ping = (address, ttl, _) => Task.FromResult(
                ttl == 2 ? new MatchPing(true, HopAddress, 12, Expired: true)
                : new MatchPing(true, address, address == Gateway ? 2 : 30)),
            Trace = trace,
            Wifi = () => null,
            Now = () => now,
            Wait = (_, _) =>
            {
                now = now.AddSeconds(1);
                if (++waits == ticks) end.Cancel();
                return Task.CompletedTask;
            }
        };
    }

    [Fact]
    public async Task EndingTheMatchReturnsWhatWasRecorded()
    {
        using var end = new CancellationTokenSource();
        var recorder = new MatchRecorder(Sources(end, 5, (receive, _) =>
        {
            receive(new([new(900, "updater", 0, 5_000_000, 1), new(901, "idle", 10, 10, 1)], [new(Start, 200)], Server: Server, Packets: 30));
            return Task.CompletedTask;
        }));

        var evidence = await recorder.RecordAsync(new(Game, 4242, "game", Server, Gateway, false), end.Token);

        Assert.Equal(5, evidence.Ticks.Count);
        Assert.Equal(new MatchHop(HopAddress, 2), evidence.Hop);
        Assert.Equal((2d, 12d, 30d), (evidence.Ticks[0].GatewayMs!.Value, evidence.Ticks[0].HopMs!.Value, evidence.Ticks[0].ServerMs!.Value));
        Assert.Equal("updater", Assert.Single(Assert.Single(evidence.Traffic!).Apps).Name);
        Assert.Single(evidence.FlowGaps!);
        Assert.Null(evidence.WifiEvents);
    }

    [Fact]
    public void ASideChannelOfTheSameServerDoesNotHideAHoleInTheGamesPackets()
    {
        var watch = FlowGapWatch.Parse($"4242|{Server}|9000-9100");
        var start = new DateTime(2026, 12, 29, 20, 0, 0, DateTimeKind.Local);

        watch.Received(4242, IPAddress.Parse(Server), 9025, start.AddSeconds(-10)); // past the loading time
        watch.Received(4242, IPAddress.Parse(Server), 9025, start);
        watch.Received(4242, IPAddress.Parse(Server), 15025, start.AddMilliseconds(150));
        watch.Received(4242, IPAddress.Parse(Server), 9025, start.AddMilliseconds(300));

        var window = watch.Drain();
        Assert.Equal(300, Assert.Single(window.Gaps).GapMs, 3);
        Assert.Equal(3, window.Packets);
    }

    [Fact]
    public void TheWatchFollowsTheGameToTheServerOfTheNextMatch()
    {
        var watch = FlowGapWatch.Parse($"4242|{Server}|9000-9100");
        var server = IPAddress.Parse(Server);
        var next = IPAddress.Parse("18.156.221.111");
        var start = new DateTime(2026, 12, 29, 20, 0, 0, DateTimeKind.Local);

        watch.Received(4242, IPAddress.Parse(Server), 9025, start);
        for (var packet = 0; packet < 40; packet++)
            watch.Received(4242, next, 9025, start.AddSeconds(10).AddMilliseconds(33 * packet));

        var window = watch.Drain();
        Assert.Equal(next.ToString(), window.Server);
        Assert.Empty(window.Gaps);
    }

    [Fact]
    public void TheGamesFlowTakesOverTheSideChannelThatOpenedFirst()
    {
        var watch = FlowGapWatch.Parse($"4242|{Server}|9000-9100");
        var start = new DateTime(2026, 12, 29, 20, 0, 0, DateTimeKind.Local);
        void Flow(int port, int everyMs, double from, double to)
        {
            for (var at = from * 1000; at < to * 1000; at += everyMs) watch.Received(4242, IPAddress.Parse(Server), port, start.AddMilliseconds(at));
        }

        // As recorded in Fortnite: a 16 packet/s side channel, then the game's 32 packet/s flow.
        var packets = Enumerable.Range(0, 20_000 / 31).Select(i => (Port: 9016, At: 4000 + i * 31))
            .Concat(Enumerable.Range(0, 24_000 / 62).Select(i => (Port: 15016, At: i * 62)))
            .OrderBy(packet => packet.At);
        foreach (var (port, at) in packets) watch.Received(4242, IPAddress.Parse(Server), port, start.AddMilliseconds(at));
        Assert.True(watch.Drain().Packets > 500);

        // A three second hole in the game's flow is kept, though the side channel carries on.
        Flow(15016, 62, 24, 27);
        Flow(9016, 31, 27, 28);
        var window = watch.Drain();
        Assert.InRange(Assert.Single(window.Gaps).GapMs, 3000, 3100);

        // A stall long enough to hand the watch to the side channel: the game's flow is not new on return.
        Flow(15016, 62, 28, 40);
        Flow(9016, 31, 40, 50);
        watch.Drain();
        Flow(9016, 31, 50.2, 51);
        Assert.InRange(Assert.Single(watch.Drain().Gaps).GapMs, 200, 260);
    }

    [Fact]
    public async Task ATraceThatNeverSawTheGamesPacketsIsNotACleanLine()
    {
        using var end = new CancellationTokenSource();
        var recorder = new MatchRecorder(Sources(end, 3, (receive, _) =>
        {
            receive(new([], []));
            return Task.CompletedTask;
        }));

        var evidence = await recorder.RecordAsync(new(Game, 4242, "game", Server, Gateway, false), end.Token);

        Assert.Null(evidence.FlowGaps);
    }

    [Fact]
    public async Task ARefusedTraceCostsItsSignalsNotTheMatch()
    {
        using var end = new CancellationTokenSource();
        var recorder = new MatchRecorder(Sources(end, 3,
            (_, _) => Task.FromException(new InvalidOperationException("declined"))));

        var evidence = await recorder.RecordAsync(new(Game, 4242, "game", Server, Gateway, false), end.Token);

        Assert.Equal(3, evidence.Ticks.Count);
        Assert.Null(evidence.FlowGaps);
        Assert.Null(evidence.Traffic);
        Assert.Equal("declined", evidence.TraceError);
    }
}
