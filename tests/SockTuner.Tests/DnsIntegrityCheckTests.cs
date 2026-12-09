using SockTuner.Services.Collection;
using SockTuner.Views;

namespace SockTuner.Tests;

public class DnsIntegrityCheckTests
{
    [Theory]
    [InlineData(3, 0, false)]
    [InlineData(0, 1, true)]
    [InlineData(0, 0, false)]
    public void AnAddressForAMadeUpNameIsRedirection(int code, int answers, bool redirects) =>
        Assert.Equal(redirects, new DnsIntegrityResult("x", new DnsReply(code, answers), null).RedirectsMissingNames);

    [Theory]
    [InlineData(2, 0, true)]
    [InlineData(0, 1, false)]
    [InlineData(5, 0, null)]
    public void RefusingTheBrokenSignatureMeansValidation(int code, int answers, bool? validates) =>
        Assert.Equal(validates, new DnsIntegrityResult("x", null, new DnsReply(code, answers)).ValidatesDnssec);

    [Fact]
    public void RepliesAreMatchedAndDecoded()
    {
        byte[] reply = [0x12, 0x34, 0x81, 0x83, 0, 1, 0, 2, 0, 0, 0, 0];
        Assert.Equal(new DnsReply(3, 2), DnsIntegrityResult.Parse(reply, 0x1234));
        Assert.Null(DnsIntegrityResult.Parse(reply, 0x9999));
        Assert.Null(DnsIntegrityResult.Parse(reply.AsSpan(0, 8), 0x1234));
        reply[2] = 0x01;   // a query, not a response
        Assert.Null(DnsIntegrityResult.Parse(reply, 0x1234));
    }

    [Fact]
    public void TheVerdictNamesBothFindings() =>
        Assert.Equal("192.168.1.1: sends made-up names to an address instead of saying they do not exist (NXDOMAIN redirection); pick another resolver above; does not check DNSSEC signatures.",
            DnsResolversView.DescribeIntegrity(new DnsIntegrityResult("192.168.1.1", new DnsReply(0, 1), new DnsReply(0, 1))));
}
