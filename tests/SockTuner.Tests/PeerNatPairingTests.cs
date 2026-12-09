using System.Net;
using SockTuner.Models;
using SockTuner.Services.Collection;

namespace SockTuner.Tests;

public class PeerNatPairingTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 19, 12, 0, 0, TimeSpan.Zero);
    private static PairingCode Sample(string ip = "203.0.113.7", int port = 3074) =>
        new(new IPEndPoint(IPAddress.Parse(ip), port), [.. Enumerable.Range(1, PairingCode.SecretLength).Select(i => (byte)i)], Now.AddMinutes(3));

    [Fact]
    public void CodeRoundTripsThroughText()
    {
        var parsed = PairingCode.Parse(Sample().Format(), Now, out var error);
        Assert.Equal(PairingError.None, error);
        Assert.Equal("203.0.113.7:3074", parsed!.Endpoint.ToString());
        Assert.Equal(Sample().Secret, parsed.Secret);
        Assert.Equal(Sample().Start, parsed.Start);
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.20")]
    [InlineData("172.16.4.4")]
    [InlineData("169.254.1.1")]
    [InlineData("100.64.0.9")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    public void NonPublicTargetsAreRejected(string ip)
    {
        Assert.Null(PairingCode.Parse(Sample(ip).Format(), Now, out var error));
        Assert.Equal(PairingError.NotPublic, error);
    }

    [Fact]
    public void ExpiredPortlessAndCorruptCodesAreRejected()
    {
        Assert.Null(PairingCode.Parse(Sample().Format(), Now.AddMinutes(4), out var expired));
        Assert.Equal(PairingError.Expired, expired);
        Assert.Null(PairingCode.Parse(Sample(port: 0).Format(), Now, out var portless));
        Assert.Equal(PairingError.Malformed, portless);
        var text = Sample().Format();
        var flipped = text[..^3] + (text[^3] == 'A' ? 'B' : 'A') + text[^2..];
        Assert.Null(PairingCode.Parse(flipped, Now, out var corrupt));
        Assert.Equal(PairingError.Checksum, corrupt);
        foreach (var junk in new[] { null, "", "hello", "STP2-", "STP2-!!!!", "STP3-" + text[5..] })
            Assert.NotEqual(PairingError.None, Run(junk));
        PairingError Run(string? s) { PairingCode.Parse(s, Now, out var e); return e; }
    }

    [Fact]
    public void AStartFarInTheFutureIsATypoNotAWait()
    {
        var far = Sample() with { Start = Now.AddYears(3) };
        Assert.Null(PairingCode.Parse(far.Format(), Now, out var error));
        Assert.Equal(PairingError.TooFar, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BasicModeShowsTheBasicListAndNeverAnEmptyGroup(bool advanced)
    {
        // Rows: header, Dashboard (basic), header, Interfaces (advanced), header, Preferences (always hidden).
        (string, bool)[] items = [("Overview", true), ("Dashboard", false), ("Records", true), ("Interfaces", false), ("Settings", true), ("Preferences", false)];
        var basic = new HashSet<string> { "Dashboard" };

        var visible = SectionVisibility.Compute(items, advanced, basic, "Preferences");

        Assert.Equal(advanced ? new[] { true, true, true, true, false, false } : new[] { true, true, false, false, false, false }, visible);
    }

    [Fact]
    public void Ipv6EndpointRoundTripsAndStaysOptional()
    {
        var withSix = Sample() with { Endpoint6 = new IPEndPoint(IPAddress.Parse("2a01:4f8::1234"), 3074) };
        var parsed = PairingCode.Parse(withSix.Format(), Now, out var error);
        Assert.Equal(PairingError.None, error);
        Assert.Equal(withSix.Endpoint6, parsed!.Endpoint6);
        Assert.Null(PairingCode.Parse(Sample().Format(), Now, out _)!.Endpoint6);
    }

    [Theory]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::5")]
    [InlineData("2001:db8::7")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:203.0.113.7")]
    public void NonGlobalIpv6TargetsAreRejected(string ip)
    {
        var code = Sample() with { Endpoint6 = new IPEndPoint(IPAddress.Parse(ip), 3074) };
        Assert.Null(PairingCode.Parse(code.Format(), Now, out var error));
        Assert.Equal(PairingError.NotPublic, error);
    }

    [Fact]
    public void FirstVersionCodesAskForTheSameVersion()
    {
        Assert.Null(PairingCode.Parse("STP1-AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0e", Now, out var error));
        Assert.Equal(PairingError.OldVersion, error);
    }

    [Fact]
    public void SecretIsLongEnoughToKeyPacketTags() =>
        Assert.Equal(16, PairingCode.Parse(Sample().Format(), Now, out _)!.Secret.Length);

    [Fact]
    public void PacketsRequireTheSharedSecretAndAKnownRound()
    {
        byte[] secret = [1, 2, 3, 4, 5, 6, 7, 8], other = [8, 7, 6, 5, 4, 3, 2, 1];
        var sent = new DateTimeOffset(2026, 12, 9, 18, 30, 15, 250, TimeSpan.Zero);
        var packet = PeerPacket.Create(secret, 2, 9, sent);
        Assert.Equal(PeerPacket.Length, packet.Length);
        Assert.True(PeerPacket.TryParse(packet, secret, out var round, out var stamped));
        Assert.Equal(2, round);
        Assert.Equal(sent, stamped);
        Assert.False(PeerPacket.TryParse(packet, other, out _));
        for (var size = 0; size < packet.Length; size++) Assert.False(PeerPacket.TryParse(packet.AsSpan(0, size), secret, out _));
        for (var i = 0; i < packet.Length; i++)
        {
            var broken = packet.ToArray();
            broken[i] ^= 0x01;
            Assert.False(PeerPacket.TryParse(broken, secret, out _));
        }
        Assert.False(PeerPacket.TryParse(PeerPacket.Create(secret, 9, 0, sent), secret, out _));
    }
}

public class PeerNatReadingTests
{
    [Theory]
    [InlineData(PeerNatFailure.None, true, true, "Open-like")]
    [InlineData(PeerNatFailure.None, false, true, "Moderate-like")]
    [InlineData(PeerNatFailure.None, false, false, "Nothing arrived")]
    [InlineData(PeerNatFailure.SameNetwork, true, true, "Both codes show the same public IP")]
    [InlineData(PeerNatFailure.PortUnavailable, false, false, "Local port unavailable")]
    public void VerdictFollowsWhatArrived(PeerNatFailure failure, bool cold, bool punch, string expected) =>
        Assert.StartsWith(expected, PeerNatReading.Of(new(PeerRole.Host, 3074, failure, cold, punch)));

    [Fact]
    public void ColdTrafficWithoutPunchStillReadsOpen() =>
        Assert.StartsWith("Open-like", PeerNatReading.Of(new(PeerRole.Guest, 1, PeerNatFailure.None, true, false)));

    [Fact]
    public void ReportCarriesVerdictAndTimingsButNoPort()
    {
        var result = new PeerNatResult(PeerRole.Guest, 3074, PeerNatFailure.None, false, true, true,
            ClockOffset: TimeSpan.FromSeconds(2.5), PunchDelay: TimeSpan.FromMilliseconds(400));
        var report = PeerNatReading.Report(result, "0.9.0-beta.5", "10.0.26200.0");
        Assert.Contains("Verdict: Moderate-like", report);
        Assert.Contains("First packet while both sending after: 0.4 s", report);
        Assert.Contains("2.5 s (over 2 s: verdict may be wrong)", report);
        Assert.DoesNotContain("3074", report);
        Assert.Matches("not measured", PeerNatReading.Report(new(PeerRole.Host, 1, PeerNatFailure.NoStunReply), "x", "y"));
    }

    [Theory]
    [InlineData(1.9, false)]
    [InlineData(-2.1, true)]
    [InlineData(null, false)]
    public void ClockSkewNeedsMoreThanTwoSecondsEitherWay(double? seconds, bool skewed) =>
        Assert.Equal(skewed, new PeerNatResult(PeerRole.Host, 1, PeerNatFailure.None,
            ClockOffset: seconds is { } s ? TimeSpan.FromSeconds(s) : null).ClockSkewed);

    [Fact]
    public void Ipv6ReadingFollowsWhatArrived()
    {
        PeerNatResult With(PeerNatResult? six) => new(PeerRole.Host, 1, PeerNatFailure.None, Ipv6: six);
        Assert.StartsWith("Not tested", PeerNatReading.Ipv6Reading(With(null)));
        Assert.StartsWith("Open", PeerNatReading.Ipv6Reading(With(new(PeerRole.Host, 1, PeerNatFailure.None, true, true))));
        Assert.StartsWith("Works once", PeerNatReading.Ipv6Reading(With(new(PeerRole.Host, 1, PeerNatFailure.None, false, true))));
        Assert.StartsWith("Nothing received", PeerNatReading.Ipv6Reading(With(new(PeerRole.Host, 1, PeerNatFailure.None))));
        Assert.Equal("No verdict", PeerNatReading.Ipv6Reading(With(new(PeerRole.Host, 1, PeerNatFailure.SameNetwork))));
        Assert.Contains("IPv6 direct path: Works once both send",
            PeerNatReading.Report(With(new(PeerRole.Host, 1, PeerNatFailure.None, false, true)), "x", "y"));
    }

    [Fact]
    public void EveryFailureHasItsOwnText() =>
        Assert.Equal(Enum.GetValues<PeerNatFailure>().Length,
            Enum.GetValues<PeerNatFailure>().Select(f => PeerNatReading.Of(new(PeerRole.Host, 1, f))).Distinct().Count());
}

public class QuickStartTests
{
    [Theory]
    [InlineData(SockTuner.Services.Diagnosis.PlayabilityGrade.Good, "Good")]
    [InlineData(SockTuner.Services.Diagnosis.PlayabilityGrade.Playable, "Borderline")]
    [InlineData(SockTuner.Services.Diagnosis.PlayabilityGrade.Poor, "Not playable")]
    [InlineData(null, "Not checked")]
    public void EveryGradeHasOneShortAnswer(SockTuner.Services.Diagnosis.PlayabilityGrade? grade, string expected) =>
        Assert.StartsWith(expected, QuickStart.Verdict(grade));
}
