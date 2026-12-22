using SockTuner.Models;
using SockTuner.Services;

namespace SockTuner.Tests;

public sealed class FullCheckTests
{
    [Fact]
    public void StartListsEveryStepInOrderAndWaiting()
    {
        var rows = FullCheckPlan.Start();
        Assert.Equal(Enum.GetValues<FullCheckStep>(), rows.Select(row => row.Step));
        Assert.All(rows, row => Assert.Equal(FullCheckState.Waiting, row.State));
        Assert.Equal(FullCheckStep.Connection, rows[0].Step); // Wi-Fi is decided from the connection step
    }

    [Theory]
    [InlineData(FullCheckStep.Wifi, false, true, true)]
    [InlineData(FullCheckStep.Wifi, true, true, false)]
    [InlineData(FullCheckStep.Wifi, null, true, false)]
    [InlineData(FullCheckStep.Speed, true, false, true)]
    [InlineData(FullCheckStep.Speed, true, true, false)]
    [InlineData(FullCheckStep.Devices, false, false, false)]
    [InlineData(FullCheckStep.Connection, false, false, false)]
    public void SkipsOnlyWifiOnCableAndSpeedWhenOff(FullCheckStep step, bool? onWifi, bool includeSpeed, bool skipped) =>
        Assert.Equal(skipped, FullCheckPlan.SkipReason(step, onWifi, includeSpeed) is not null);

    [Fact]
    public void CancelMarksRunningAndWaitingButKeepsFinishedSteps()
    {
        var rows = FullCheckPlan.With(FullCheckPlan.Start(), FullCheckStep.Connection, FullCheckState.Done);
        rows = FullCheckPlan.With(rows, FullCheckStep.DnsResolvers, FullCheckState.Failed, "x");
        rows = FullCheckPlan.With(rows, FullCheckStep.Devices, FullCheckState.Running);
        var cancelled = FullCheckPlan.Cancel(rows);
        Assert.Equal(
            [FullCheckState.Done, FullCheckState.Failed, FullCheckState.Cancelled, FullCheckState.Cancelled, FullCheckState.Cancelled],
            cancelled.Select(row => row.State));
        Assert.Equal("x", cancelled[1].Detail);
    }

    [Fact]
    public async Task AFailedConnectionDoesNotReuseAnOldRouteOrStopLaterSteps()
    {
        IReadOnlyList<FullCheckRow> rows = [];
        var failures = new List<FullCheckStep>();
        await FullCheckPlan.RunAsync(
            includeSpeed: false,
            (step, _) => step == FullCheckStep.Connection
                ? Task.FromException<bool>(new InvalidOperationException("connection failed"))
                : Task.FromResult(true),
            () => throw new InvalidOperationException("a stale route must not be used"),
            result => rows = result,
            (step, _) => failures.Add(step),
            CancellationToken.None);

        Assert.Equal([FullCheckStep.Connection], failures);
        Assert.Equal([FullCheckState.Failed, FullCheckState.Done, FullCheckState.Done,
            FullCheckState.Done, FullCheckState.Skipped], rows.Select(row => row.State));
    }

    [Fact]
    public async Task CancellingInADnsMeasurementPreservesOnlyFinishedSteps()
    {
        using var stop = new CancellationTokenSource();
        IReadOnlyList<FullCheckRow> rows = [];
        var executed = new List<FullCheckStep>();
        await FullCheckPlan.RunAsync(
            includeSpeed: true,
            (step, token) =>
            {
                executed.Add(step);
                if (step == FullCheckStep.DnsResolvers) stop.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(true);
            },
            () => false,
            result => rows = result,
            (_, _) => Assert.Fail("cancelled measurement reported as an error"),
            stop.Token);

        Assert.Equal([FullCheckStep.Connection, FullCheckStep.DnsResolvers], executed);
        Assert.Equal([FullCheckState.Done, FullCheckState.Cancelled, FullCheckState.Cancelled,
            FullCheckState.Cancelled, FullCheckState.Cancelled], rows.Select(row => row.State));
    }

    [Theory]
    [MemberData(nameof(LocalizationTests.TranslatedLanguages), MemberType = typeof(LocalizationTests))]
    public void EveryStepTextIsTranslated(string language)
    {
        var strings = Loc.Load(language);
        var texts = Enum.GetValues<FullCheckStep>().Select(step => new FullCheckRow(step, FullCheckState.Waiting).Title)
            .Concat(Enum.GetValues<FullCheckState>().Select(state => state.ToString()))
            .Concat([FullCheckPlan.SkipReason(FullCheckStep.Wifi, false, true)!, FullCheckPlan.SkipReason(FullCheckStep.Speed, true, false)!]);
        Assert.All(texts, text => Assert.True(strings.ContainsKey(text), text));
    }
}
