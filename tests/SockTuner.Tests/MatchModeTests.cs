using SockTuner.Models;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Tests;

public class MatchModeTests
{
    private static readonly GameTitle Game = new("test", "Test Game", ["game.exe"], GameProfiles.All[0].Id,
        "udp", [], "", null, null, "");
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 20, 0, 0, TimeSpan.Zero);
    private static readonly MatchTarget Target = new(Game, 42, "Test Game", "203.0.113.7", "192.168.1.1", false);

    private static MatchEvidence Evidence => new(Target, Start, Start.AddMinutes(15), null, []);

    [Fact]
    public async Task RecordsOnceTheMatchIsFoundAndStopsWhenTheGameCloses()
    {
        var polls = 0;
        var phases = new List<MatchPhase>();
        // Closed, then running for a while, then closed again.
        var sources = new MatchModeSources(
            () => polls is > 0 and < 4 ? new(Game, 42) : null,
            (_, _) => Task.FromResult<MatchTarget?>(Target),
            async (_, ended) =>
            {
                var closed = new TaskCompletionSource();
                using var registration = ended.Register(closed.SetResult);
                await closed.Task;
                return Evidence;
            },
            (_, _) =>
            {
                polls++;
                return Task.CompletedTask;
            });

        var evidence = await MatchMode.RunAsync(sources, (phase, _) => phases.Add(phase), CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Equal([MatchPhase.WaitingForGame, MatchPhase.WaitingForMatch, MatchPhase.Recording], phases);
        Assert.Equal(4, polls);
    }

    [Fact]
    public async Task StoppingBeforeAMatchRecordsNothing()
    {
        using var stop = new CancellationTokenSource();
        var recorded = false;
        var sources = new MatchModeSources(
            () => new(Game, 42),
            (_, _) => Task.FromResult<MatchTarget?>(null),
            (_, _) =>
            {
                recorded = true;
                return Task.FromResult(Evidence);
            },
            (_, token) =>
            {
                stop.Cancel();
                return Task.FromCanceled(stop.Token);
            });

        Assert.Null(await MatchMode.RunAsync(sources, (_, _) => { }, stop.Token));
        Assert.False(recorded);
    }

    [Fact]
    public async Task AGameClosedBeforeAMatchIsWaitedForAgain()
    {
        var polls = 0;
        var phases = new List<MatchPhase>();
        var sources = new MatchModeSources(
            () => polls == 1 ? null : new(Game, polls == 0 ? 1 : 42),
            (running, _) => Task.FromResult(running.ProcessId == 42 ? Target : null),
            (_, _) => Task.FromResult(Evidence),
            (_, _) =>
            {
                polls++;
                return Task.CompletedTask;
            });

        Assert.NotNull(await MatchMode.RunAsync(sources, (phase, _) => phases.Add(phase), CancellationToken.None));
        Assert.Equal(
            [MatchPhase.WaitingForGame, MatchPhase.WaitingForMatch, MatchPhase.WaitingForGame,
                MatchPhase.WaitingForMatch, MatchPhase.Recording],
            phases);
    }

    private static MatchConclusion Conclusion(MatchCause cause, int events = 0,
        MatchSettle settle = MatchSettle.Nothing) =>
        new(cause, NetworkSegment.LocalNicDriver, MatchCertainty.Likely, default, new(15, events), settle);

    [Theory]
    [InlineData(MatchCause.None, true, MatchOutcome.NothingToChange)]
    [InlineData(MatchCause.LocalLink, true, MatchOutcome.ICanFix)]
    [InlineData(MatchCause.LocalLink, false, MatchOutcome.YouChange)]
    [InlineData(MatchCause.BackgroundProgram, true, MatchOutcome.YouChange)]
    [InlineData(MatchCause.AccessLine, true, MatchOutcome.NotYourSide)]
    [InlineData(MatchCause.Unlocated, true, MatchOutcome.NotKnownYet)]
    [InlineData(MatchCause.NotEnoughData, true, MatchOutcome.NotKnownYet)]
    public void EveryCauseHasOneOutcome(MatchCause cause, bool canTest, MatchOutcome outcome) =>
        Assert.Equal(outcome, MatchMode.Classify(Conclusion(cause), canTest));

    [Fact]
    public void AConclusionThatNeedsMoreMatchesIsNotActedOn() =>
        Assert.Equal(MatchOutcome.NotKnownYet,
            MatchMode.Classify(Conclusion(MatchCause.LocalLink, settle: MatchSettle.MoreMatches), true));

    [Fact]
    public void OnlyKeptSettingsCountAsDelayRemoved()
    {
        static OnOffResult Result(bool kept, double after) => new(Guid.NewGuid(), "1", "*EEE", "0", "Off", default,
            kept, [new("Median round trip", 10, after, 0, "ms")], []);

        Assert.Null(MatchMode.RemovedMs([]));
        Assert.Equal(3, MatchMode.RemovedMs([Result(true, 7), Result(false, 1)]));
    }

    private static MatchRecord Record(int day, int events, bool kept = false, MatchCause cause = MatchCause.LocalLink) =>
        new(Guid.NewGuid(), Game.Id, Game.Name, Start.AddDays(day), Start.AddDays(day).AddMinutes(15),
            Target.Server, Target.Gateway, null, false,
            new([Conclusion(cause, events)], [], null, null, null, default, new(null, null, null)),
            kept ? [new(Guid.NewGuid(), "*EEE", "1", "0", "Energy Efficient Ethernet")] : null);

    [Theory]
    [InlineData(0, KeptVerdict.Confirmed)]
    [InlineData(20, KeptVerdict.SuggestUndo)]
    [InlineData(8, KeptVerdict.Watching)]
    public void ALaterMatchConfirmsOrQuestionsAKeptChange(int events, KeptVerdict verdict)
    {
        var changed = Record(0, 12, kept: true);

        var followUp = MatchMode.FollowUp(Record(1, events), [changed]);

        Assert.Equal((verdict, changed.Id), (followUp!.Verdict, followUp.Changed.Id));
    }

    [Fact]
    public void NoFollowUpWithoutAKeptChangeOrEnoughData()
    {
        Assert.Null(MatchMode.FollowUp(Record(1, 0), [Record(0, 12)]));
        Assert.Null(MatchMode.FollowUp(Record(1, 0, cause: MatchCause.NotEnoughData), [Record(0, 12, kept: true)]));
    }
}
