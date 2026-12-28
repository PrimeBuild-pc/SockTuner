using System.IO;
using System.Text.Json;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Services.Collection;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Tests;

public class AlarmRecorderTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static AppTrafficSample App(string name, long received, long sent = 0, int process = 10) =>
        new(process, name, sent, received, 1);

    private static AdapterCounterSample Reading(long errors, long speed) =>
        new("id", "Ethernet", new AdapterCounters(0, 0, 0, errors, 0, 0), speed);

    [Fact]
    public void OnlyTheAlarmIntervalCountsAndRatesAreAveragedOverIt()
    {
        var recorder = new AlarmRecorder();
        recorder.AddTraffic(Start.AddSeconds(1), [App("before", 50_000_000)]);
        recorder.AddTraffic(Start.AddSeconds(11), [App("steam", 1_000_000), App("game", 1_000)]);
        recorder.AddTraffic(Start.AddSeconds(12), []);
        recorder.AddTraffic(Start.AddSeconds(13), [App("steam", 2_000_000, process: 11)], lostEvents: 3);

        var evidence = recorder.Around(Start.AddSeconds(10), Start.AddSeconds(13));
        var apps = evidence.Apps!;
        Assert.Equal(3, evidence.LostEvents);

        Assert.Equal(["steam", "game"], apps.Select(app => app.Name));
        Assert.Equal(8, apps[0].DownloadMbps, 3); // 3 MB over the three recorded seconds
    }

    [Fact]
    public void NotRecordedIsNotTheSameAsNothingUsingTheNetwork()
    {
        var recorder = new AlarmRecorder();
        Assert.Null(recorder.Around(Start, Start.AddSeconds(5)).Apps);

        recorder.AddTraffic(Start.AddSeconds(1), []);
        Assert.Empty(recorder.Around(Start, Start.AddSeconds(5)).Apps!);
    }

    [Fact]
    public void ReportsOnlyNewErrorsAndEveryLinkSpeedChange()
    {
        var recorder = new AlarmRecorder();
        recorder.AddReading(Start, [Reading(5, 1_000_000_000)]);
        recorder.AddReading(Start.AddSeconds(8), [Reading(100, 1_000_000_000)]);
        recorder.AddReading(Start.AddSeconds(10), [Reading(100, 1_000_000_000)]);
        recorder.AddReading(Start.AddSeconds(11), [Reading(103, 0)]);
        recorder.AddReading(Start.AddSeconds(12), [Reading(103, 100_000_000)]);

        var evidence = recorder.Around(Start.AddSeconds(10), Start.AddSeconds(12));

        Assert.Equal(3, Assert.Single(evidence.AdapterIssues).ReceiveErrors);
        Assert.Equal([(1_000_000_000L, 0L), (0L, 100_000_000L)],
            evidence.SpeedChanges.Select(change => (change.Before, change.After)));
    }

    [Fact]
    public async Task WorkerStreamReachesTheCallerAndEndsWithTheCaptureError()
    {
        var id = Guid.NewGuid();
        var pipe = new StringWriter();
        await HostActionHost.StreamAsync(pipe, id, TimeSpan.FromMinutes(1), (emit, _) =>
        {
            emit([App("steam", 10)], 7);
            return "trace lost";
        }, CancellationToken.None);

        var received = new List<HostActionResponse>();
        await HostActionClient.ReadStreamAsync(new StringReader(pipe.ToString()), id, received.Add,
            TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal("steam", Assert.Single(received[0].Apps!).Name);
        Assert.Equal(7, received[0].LostEvents);
        Assert.False(received[1].Success);
        Assert.Equal("trace lost", received[1].Error);
        await Assert.ThrowsAsync<InvalidDataException>(() => HostActionClient.ReadStreamAsync(
            new StringReader(pipe.ToString()), Guid.NewGuid(), _ => { }, TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task CaptureStopsWhenTheCallerClosesThePipe()
    {
        var closed = new StringWriter();
        closed.Dispose();
        var stopped = false;

        await HostActionHost.StreamAsync(closed, Guid.NewGuid(), TimeSpan.FromMinutes(1), (emit, token) =>
        {
            emit([], 0);
            stopped = token.IsCancellationRequested;
            return null;
        }, CancellationToken.None);

        Assert.True(stopped);
    }
}
