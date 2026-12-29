using System.IO;
using System.Net;
using System.Windows;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;
using SockTuner.Views.Controls;

namespace SockTuner.Tests;

public class GameCatalogTests
{
    [Fact]
    public void ShippedCatalogueCarriesTheSevenStartingTitles()
    {
        Assert.Equal(["cs2", "valorant", "fortnite", "call-of-duty", "apex-legends", "league-of-legends", "rocket-league"],
            GameCatalog.All.Select(game => game.Id));
        Assert.All(GameCatalog.All, game => Assert.NotNull(game.Profile));
        Assert.True(GameCatalog.Get("cs2")!.UsesSteamRelay);
    }

    [Fact]
    public void DetectsARunningTitleByExecutableName()
    {
        var running = GameCatalog.Detect([(10, "explorer"), (42, "League of Legends"), (50, "cs2")]);

        Assert.Equal("league-of-legends", running!.Game.Id);
        Assert.Equal(42, running.ProcessId);
        Assert.Null(GameCatalog.Detect([(10, "explorer")]));
    }

    [Theory]
    [InlineData("""{"games":[{"id":"x","name":"X","executables":[],"profile":"cs2","protocol":"UDP","ports":[],"regionSelection":"","notes":""}]}""")]
    [InlineData("""{"games":[{"id":"x","name":"X","executables":["x.exe"],"profile":"nope","protocol":"UDP","ports":[],"regionSelection":"","notes":""}]}""")]
    [InlineData("""{"games":[{"id":"x","name":"X","executables":["x.exe"],"profile":"cs2","protocol":"UDP","ports":[{"from":9,"to":2}],"regionSelection":"","notes":""}]}""")]
    [InlineData("""{"nothing":[]}""")]
    public void RejectsAnEntryThatWouldBreakDetectionOrJudging(string json) =>
        Assert.Throws<InvalidDataException>(() => GameCatalog.Parse(json));

    [Fact]
    public void ServerPortsComeFromTheCatalogue()
    {
        var cs2 = GameCatalog.Get("cs2")!;
        Assert.True(cs2.IsServerPort(27020));
        Assert.False(cs2.IsServerPort(443));
    }
}

public class GeoIpDatabaseTests
{
    private static GeoIpDatabase Build()
    {
        // Two locations; IPv4 ranges start at 0.0.0.0 (unknown) and 1.0.0.0 (Brisbane); IPv6 at 2001::/32.
        var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("STGEO1"u8);
            writer.Write(2); writer.Write(2); writer.Write(1);
            writer.Write(short.MinValue); writer.Write(short.MinValue); writer.Write("--"u8);
            writer.Write((short)-275); writer.Write((short)1530); writer.Write("AU"u8);
            writer.Write(0u); writer.Write(0x01000000u);
            writer.Write(0); writer.Write(1);
            writer.Write(0x20010000u);
            writer.Write(1);
        }

        stream.Position = 0;
        return GeoIpDatabase.Read(stream);
    }

    [Fact]
    public void LooksUpIPv4AndIPv6Ranges()
    {
        var database = Build();

        var location = database.Lookup(IPAddress.Parse("1.0.0.1"))!;
        Assert.Equal(("AU", -27.5, 153.0), (location.CountryCode, location.Latitude, location.Longitude));
        Assert.Equal("AU", database.Lookup(IPAddress.Parse("2001:db8::1"))!.CountryCode);
        Assert.Null(database.Lookup(IPAddress.Parse("0.1.2.3")));
    }

    [Theory]
    [InlineData("192.168.1.10")]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.1.1")]
    [InlineData("127.0.0.1")]
    [InlineData("fe80::1")]
    public void PrivateAddressesHaveNoLocation(string address)
    {
        Assert.True(GeoIpDatabase.IsPrivate(IPAddress.Parse(address)));
        Assert.Null(Build().Lookup(IPAddress.Parse(address)));
    }

    [Fact]
    public void RejectsAForeignFile() =>
        Assert.Throws<InvalidDataException>(() => GeoIpDatabase.Read(new MemoryStream("NOTGEO123456789"u8.ToArray())));

    [Fact]
    public void ShippedDatabaseAnswersAKnownRange()
    {
        // 1.0.0.0/24 is listed by DB-IP Lite in Queensland, Australia.
        var location = GeoIpDatabase.Shared.Lookup(IPAddress.Parse("1.0.0.1"))!;
        Assert.Equal("AU", location.CountryCode);
        Assert.InRange(location.Latitude, -29, -26);
    }
}

public class GameFlowClassifierTests
{
    private static UdpFlowSample Flow(string address, int port, int packets, double seconds, double gapMs, double jitterMs = 0) =>
        new(address, port, packets / 2, packets / 2, packets * 100, seconds,
            [.. Enumerable.Range(0, packets / 2).Select(index => index * gapMs + (index % 2 == 0 ? 0 : jitterMs))]);

    [Fact]
    public void PicksTheSteadyTwoWayFlowOverBurstyVoiceAndSparseTelemetry()
    {
        var server = Flow("155.133.248.34", 27020, 1200, 10, 15.6);
        var voice = Flow("35.1.2.3", 50000, 1400, 10, 14, jitterMs: 40);
        var telemetry = Flow("52.1.2.3", 443, 12, 10, 800);

        var best = GameFlowClassifier.Best([voice, telemetry, server], GameCatalog.Get("cs2"));

        Assert.Equal("155.133.248.34", best!.Flow.RemoteAddress);
        Assert.True(best.KnownPort);
    }

    [Fact]
    public void IgnoresLanAndOneWayFlows()
    {
        var lan = Flow("192.168.1.20", 27020, 2000, 10, 10);
        var oneWay = new UdpFlowSample("8.8.8.8", 27020, 500, 0, 1000, 10, []);

        Assert.Null(GameFlowClassifier.Best([lan, oneWay], GameCatalog.Get("cs2")));
    }

    [Fact]
    public void AShortFlowIsNotAMatch() =>
        Assert.Null(GameFlowClassifier.Best([Flow("1.2.3.4", 27020, 10, 1, 50)], null));

    [Fact]
    public void RegularityIsTheCoefficientOfVariationOfTheGaps()
    {
        Assert.Equal(0, GameFlowClassifier.Regularity([0, 10, 20, 30])!.Value, 6);
        Assert.Null(GameFlowClassifier.Regularity([0, 10]));
        Assert.True(GameFlowClassifier.Regularity([0, 1, 50, 51, 100])!.Value > 0.8);
    }
}

public class ArrivalIrregularityTests
{
    private static double[] Steady(int count, double gapMs) => [.. Enumerable.Range(0, count).Select(index => index * gapMs)];

    [Fact]
    public void RegularArrivalsHaveNoStalls()
    {
        var result = GameFlowClassifier.Irregularity(Steady(501, 20), lostEvents: 0)!;

        Assert.Equal(20, result.MedianMs, 6);
        Assert.Equal(20, result.P99Ms, 6);
        Assert.Equal(20, result.LongestMs, 6);
        Assert.Equal(0, result.Stalls);
        Assert.Equal(10, result.WindowSeconds, 6);
    }

    [Fact]
    public void AHoleIsTheLongestGapAndCountsAsOneStall()
    {
        double[] arrivals = [.. Steady(501, 20).Select((at, index) => index < 250 ? at : at + 280)];

        var result = GameFlowClassifier.Irregularity(arrivals, lostEvents: 0)!;

        Assert.Equal(20, result.MedianMs, 6);
        Assert.Equal(300, result.LongestMs, 6);
        Assert.Equal(1, result.Stalls);
    }

    [Theory]
    [InlineData(10, 45)] // over three times the median, under 50 ms
    [InlineData(30, 80)] // over 50 ms, under three times the median
    public void AStallNeedsBothThresholds(double gapMs, double holeMs)
    {
        double[] arrivals = [.. Steady(501, gapMs).Select((at, index) => index < 250 ? at : at + holeMs - gapMs)];

        Assert.Equal(0, GameFlowClassifier.Irregularity(arrivals, lostEvents: 0)!.Stalls);
    }

    [Fact]
    public void TooFewArrivalsOrTooShortAWindowGiveNoFigures()
    {
        Assert.Null(GameFlowClassifier.Irregularity(Steady(GameFlowClassifier.MinimumGaps, 50), lostEvents: 0));
        Assert.Null(GameFlowClassifier.Irregularity(Steady(200, 5), lostEvents: 0));
    }

    [Fact]
    public void LostTraceEventsGiveNoFigures() =>
        Assert.Null(GameFlowClassifier.Irregularity(Steady(501, 20), lostEvents: 1));
}

public class FlowGradeTests
{
    private static readonly GameProfile Cs2 = GameProfiles.Get("cs2"); // 15.6 ms tick: good to 7.8, playable to 15.6.

    /// <summary>500 updates one tick apart, a hole before every <paramref name="lateEvery"/>th one.</summary>
    private static double[] Arrivals(double lateByMs, int lateEvery = 25) =>
        [.. Enumerable.Range(0, 500).Select(index => index * 15.625 + (index + 1) / lateEvery * lateByMs)];

    [Theory]
    [InlineData(5, PlayabilityGrade.Good)]
    [InlineData(12, PlayabilityGrade.Playable)]
    [InlineData(40, PlayabilityGrade.Poor)]
    public void TheExcessOverTheMedianGapIsJudgedAgainstTheTick(double lateByMs, PlayabilityGrade expected)
    {
        var grade = GameFlowClassifier.Grade(Arrivals(lateByMs), Cs2, lostEvents: 0)!;

        Assert.Equal(expected, grade.Grade);
        Assert.Equal(lateByMs, grade.ExcessMs, 3);
    }

    [Fact]
    public void LateUpdatesAreThoseMoreThanOneTickBehind()
    {
        Assert.Equal(0, GameFlowClassifier.Grade(Arrivals(12), Cs2, 0)!.LatePercent);
        Assert.Equal(4, GameFlowClassifier.Grade(Arrivals(40), Cs2, 0)!.LatePercent, 0);
    }

    [Fact]
    public void TwoPacketsPerTickAreOneUpdate()
    {
        double[] arrivals = [.. Arrivals(0).SelectMany(at => new[] { at, at + 0.3 })];

        var grade = GameFlowClassifier.Grade(arrivals, Cs2, 0)!;

        Assert.Equal((PlayabilityGrade.Good, 0d), (grade.Grade, Math.Round(grade.ExcessMs, 3)));
    }

    [Fact]
    public void TheSameArrivalsAreJudgedByTheGameTick() =>
        Assert.Equal(PlayabilityGrade.Good,
            GameFlowClassifier.Grade([.. Enumerable.Range(0, 300).Select(index => index * 50d + (index % 25 == 24 ? 12 : 0))],
                GameProfiles.Get("apex-legends"), 0)!.Grade);

    [Fact]
    public void LostEventsOrTooFewUpdatesGiveNoGrade()
    {
        Assert.Null(GameFlowClassifier.Grade(Arrivals(0), Cs2, lostEvents: 1));
        // 200 packets, but only 100 updates.
        Assert.Null(GameFlowClassifier.Grade([.. Enumerable.Range(0, 200).Select(index => index / 2 * 50d)], Cs2, 0));
    }

    [Fact]
    public void TheTableListsEveryFlowAndNeverClaimsQuic()
    {
        var server = new UdpFlowSample("155.133.248.34", 27020, 600, 640, 2048, 10, []);
        var web = new UdpFlowSample("2001:db8::1", 443, 10, 0, 1024, 10, []);

        var rows = GameFlowClassifier.Rows([web, server], new GameFlowCandidate(server, 124, null, true, 1));

        Assert.Equal(["155.133.248.34:27020", "[2001:db8::1]:443"], rows.Select(row => row.Endpoint));
        Assert.Equal(["UDP", "UDP 443 (usually QUIC)"], rows.Select(row => row.Protocol));
        Assert.Equal([true, false], rows.Select(row => row.IsGameServer));
        Assert.Equal((124d, 2d), (rows[0].PacketsPerSecond, rows[0].Kilobytes));
    }
}

public class SteamRelayDirectoryTests
{
    private const string Sample = """
        {"revision":1,"pops":{
          "fra":{"desc":"Frankfurt (Germany)","geo":[8.68,50.11],"relays":[{"ipv4":"155.133.226.75","port_range":[27015,27060]}]},
          "sto":{"desc":"Stockholm (Sweden)","geo":[18.06,59.33],"relays":[{"ipv4":"162.254.197.36"}]},
          "nogeo":{"desc":"Nowhere","relays":[{"ipv4":"1.1.1.1"}]}}}
        """;

    [Fact]
    public void ReadsPopsWithLongitudeFirstGeo()
    {
        var pops = SteamRelayDirectory.Parse(Sample);

        Assert.Equal(2, pops.Count);
        var frankfurt = SteamRelayDirectory.Find(pops, "155.133.226.75")!;
        Assert.Equal(("Frankfurt (Germany)", 50.11, 8.68), (frankfurt.Description, frankfurt.Latitude, frankfurt.Longitude));
        Assert.Null(SteamRelayDirectory.Find(pops, "9.9.9.9"));
    }

    [Fact]
    public void RejectsAListWithoutPops() => Assert.Throws<InvalidDataException>(() => SteamRelayDirectory.Parse("{}"));
}

public class GameSessionStoreTests
{
    [Fact]
    public void SummarisesSamplesAndKeepsNewestFirst()
    {
        var path = Path.Combine(Path.GetTempPath(), $"socktuner-test-{Guid.NewGuid():N}.json");
        try
        {
            var game = GameCatalog.Get("valorant")!;
            var start = DateTimeOffset.UnixEpoch;
            ProbeSample[] samples = [new(start, 20), new(start.AddSeconds(1), 30), new(start.AddSeconds(2), null)];
            var first = GameSession.From(game, start, start.AddMinutes(30), "1.2.3.4", "Germany (estimated)", samples);
            GameSessionStore.Add(first, path);
            GameSessionStore.Add(first with { GameName = "Second" }, path);

            var loaded = GameSessionStore.Load(path);
            Assert.Equal(["Second", "Valorant"], loaded.Select(session => session.GameName));
            Assert.Equal((3, 2, 20d, 25d), (first.Sent, first.Received, first.MinimumMs!.Value, first.AverageMs!.Value));
            Assert.Equal(33.3, first.LossPercent, 1);
            Assert.Equal(30, first.Duration.TotalMinutes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CsvQuotesFieldsAndUsesInvariantNumbers()
    {
        var session = new GameSession("cs2", "Game, \"quoted\"", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(5),
            "1.2.3.4", null, 10, 10, 12.25, 14.5, 1.25, 0);

        var csv = GameSessionStore.ToCsv([session]).Split('\n');

        Assert.Equal("\"Game, \"\"quoted\"\"\",1970-01-01 00:00:00,5.0,1.2.3.4,,10,10,12.3,14.5,1.3,0.0,,", csv[1]);
    }
}

public class GameFlowStoreTests
{
    private static GameFlowRecord Record(int minute, double p99, double? late = 1, string game = "cs2") =>
        new(game, "Counter-Strike 2", DateTimeOffset.UnixEpoch.AddMinutes(minute), "1.2.3.4:27015", "Germany, \"west\" <1>",
            64, 15, 64, 15.6, p99, 60, 2, PlayabilityGrade.Playable, p99 - 15.6, late);

    [Fact]
    public void RecordKeepsTheFiguresOfAMeasurementAndNoneWithoutThem()
    {
        var sample = new UdpFlowSample("155.133.248.34", 27020, 500, 500, 1000, 16,
            [.. Enumerable.Range(0, 500).Select(index => index * 15.625)]);
        var candidate = new GameFlowCandidate(sample, 62.5, 0, true, 1);

        var record = GameFlowRecord.From(GameCatalog.Get("cs2")!, DateTimeOffset.UnixEpoch, candidate, "Germany", 0)!;

        Assert.Equal(("155.133.248.34:27020", 64d, PlayabilityGrade.Good), (record.Server, record.TickRateHz, record.Grade));
        Assert.Equal(15.625, record.P99Ms, 3);
        Assert.Null(GameFlowRecord.From(GameCatalog.Get("cs2")!, DateTimeOffset.UnixEpoch, candidate, null, lostEvents: 1));
    }

    [Fact]
    public void TimelineKeepsTheLongestGapOfEverySecondIncludingSilentOnes()
    {
        // Steady 10 ms packets for 4 s with nothing between 1.0 s and 3.5 s.
        double[] arrivals = [.. Enumerable.Range(0, 400).Select(index => index * 10d).Where(at => at is <= 1000 or >= 3500)];

        var worst = GameFlowClassifier.WorstGapPerSecond(arrivals, 0)!;

        Assert.Equal([10d, 2500, 2500, 2500], worst);
        Assert.Null(GameFlowClassifier.WorstGapPerSecond(arrivals, 1));
        var html = GameFlowStore.ToHtml([Record(0, 20) with { WorstGapMs = worst }]);
        Assert.Contains("points=\"0,79.7 200,4 400,4 600,4\"", html);
        Assert.DoesNotContain("<svg", GameFlowStore.ToHtml([Record(0, 20)]));
    }

    [Fact]
    public void KeepsNewestFirstAcrossLoads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"socktuner-test-{Guid.NewGuid():N}.json");
        try
        {
            GameFlowStore.Add(Record(0, 20), path);
            GameFlowStore.Add(Record(1, 30), path);

            Assert.Equal([30d, 20d], GameFlowStore.Load(path).Select(record => record.P99Ms));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ComparesLaterMeasurementsWithTheOldestOfTheSameGame()
    {
        var lines = GameFlowStore.Compare([Record(2, 25, late: null), Record(0, 20), Record(1, 32, late: 3)]);

        Assert.Equal(2, lines.Count);
        Assert.Contains("99th percentile gap +12 ms", lines[0]);
        Assert.Contains("late updates +2 points", lines[0]);
        Assert.Contains("late updates — points", lines[1]);
        Assert.Empty(GameFlowStore.Compare([Record(0, 20)]));
        Assert.Empty(GameFlowStore.Compare([Record(0, 20), Record(1, 20, game: "valorant")]));
    }

    [Fact]
    public void ExportsEscapeTextAndUseInvariantNumbers()
    {
        var csv = GameFlowStore.ToCsv([Record(0, 31.25)]).Split('\n');
        var html = GameFlowStore.ToHtml([Record(0, 31.25)]);

        Assert.Contains("\"Germany, \"\"west\"\" <1>\"", csv[1]);
        Assert.Contains(",31.3,60.0,2,Playable,", csv[1]);
        Assert.Contains("&lt;1&gt;", html);
        Assert.Contains("<td>31.3</td>", html);
        Assert.Contains("not pure network jitter", html);
    }
}

public class MapProjectionTests
{
    [Fact]
    public void ProjectsAndUnprojectsTheSamePoint()
    {
        var point = MapProjection.Project(45, 9, 720, 290);
        var (latitude, longitude) = MapProjection.Unproject(point, 720, 290);

        Assert.Equal(new Point(378, 80), point);
        Assert.Equal(45, latitude, 6);
        Assert.Equal(9, longitude, 6);
    }

    [Fact]
    public void GreatCircleDistanceMatchesAKnownPair() =>
        // Milan to Frankfurt is about 515 km.
        Assert.InRange(MapProjection.DistanceKm(45.46, 9.19, 50.11, 8.68), 500, 530);
}
