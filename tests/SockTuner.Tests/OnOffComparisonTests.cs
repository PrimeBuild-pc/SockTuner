using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Text.Json;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Tests;

public sealed class OnOffComparisonTests : IDisposable
{
    private static readonly Guid AdapterId = Guid.Parse("DBE23C40-A216-4351-BC0F-CBF9519BC5CE");
    private readonly string _directory = Directory.CreateTempSubdirectory("socktuner-onoff-").FullName;
    private readonly AdapterSettingCapability _capability;
    private readonly MemorySettingStore _store = new();
    private readonly SettingAddress _address;
    private readonly OnOffTestStore _files;
    private int _writes;
    private string? _game;

    public OnOffComparisonTests()
    {
        var profile = NicKeywordCatalog.For("*InterruptModeration");
        _capability = new(
            AdapterId, "Ethernet 2", "Contoso Unlisted Adapter", "*InterruptModeration", "Interrupt Moderation",
            "1", "1", [new("0", "Disabled"), new("1", "Enabled")], null, null, null,
            AdapterSettingCapability.RegistrySz, false, profile.Areas, profile.Risk, profile.TradeOff);
        _address = new NicSettingSpecification(_capability).ResolveAddress(AdapterId.ToString());
        _store.Values[_address] = new(true, "1");
        _files = new OnOffTestStore(Path.Combine(_directory, "test"));
    }

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public async Task RepeatedImprovement_KeepsTheChange()
    {
        var result = Assert.Single(await Comparison(testedMs: 5).RunAsync(Candidates(), "1.0", null, default));

        Assert.True(result.Kept);
        Assert.Equal(ApplyOutcome.Improved, result.Outcome);
        Assert.Equal("0", _store.Values[_address].Value);
        Assert.Null(_files.LoadJournal());
        Assert.Equal(result.Keyword, Assert.Single(_files.LoadResults()).Keyword);
    }

    [Fact]
    public async Task NoDifference_RestoresTheOriginal()
    {
        var result = Assert.Single(await Comparison(testedMs: 20).RunAsync(Candidates(), "1.0", null, default));

        Assert.False(result.Kept);
        Assert.Equal("1", _store.Values[_address].Value);
        Assert.Null(_files.LoadJournal());
    }

    [Fact]
    public async Task InterruptedTest_IsRestoredAtTheNextStart()
    {
        _files.SaveJournal(new(AdapterId, _capability.SettingId, "1", "0"));
        _store.Values[_address] = new(true, "0");

        Assert.Equal(OnOffRestore.Restored, await Comparison(5).RecoverAsync(default));
        Assert.Equal("1", _store.Values[_address].Value);
        Assert.Null(_files.LoadJournal());
        Assert.Equal(OnOffRestore.NothingPending, await Comparison(5).RecoverAsync(default));
    }

    [Fact]
    public async Task Cancellation_RestoresTheOriginal()
    {
        using var cancellation = new CancellationTokenSource();
        var comparison = Comparison(5, _ =>
        {
            if (_store.Values[_address].Value == "0") cancellation.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => comparison.RunAsync(Candidates(), "1.0", null, cancellation.Token));

        Assert.Equal("1", _store.Values[_address].Value);
        Assert.Null(_files.LoadJournal());
    }

    [Fact]
    public async Task RunningGame_RefusesToStartAndToRestore()
    {
        _game = "Listed Game";
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Comparison(5).RunAsync(Candidates(), "1.0", null, default));

        _files.SaveJournal(new(AdapterId, _capability.SettingId, "1", "0"));
        Assert.Equal(OnOffRestore.Postponed, await Comparison(5).RecoverAsync(default));
        Assert.NotNull(_files.LoadJournal());
        Assert.Equal(0, _writes);
    }

    [Fact]
    public async Task Report_CarriesTheResultsWithoutMachineIdentifiers()
    {
        await Comparison(5).RunAsync(Candidates(), "1.0", null, default);
        var adapter = new AdapterInfo(
            AdapterId.ToString(), "Secret NIC", "Contoso Unlisted Adapter",
            NetworkInterfaceType.Ethernet, OperationalStatus.Up, 1_000_000_000,
            "AA-BB-CC-DD-EE-FF", ["10.0.0.2"], ["10.0.0.1"], ["1.1.1.1"],
            7, 1500, 7, 1500, true, true, null,
            new DriverInfo("Contoso", "1.0", "2026-01-01", "oem1.inf", "PCI\\VEN_1234&DEV_5678", "6.85",
                "PCI\\VEN_1234&DEV_5678\\SECRET-INSTANCE", 0x84),
            [], true, null);
        var snapshot = new NetworkSnapshot(
            new("Windows", "10.0.26100", "SECRET-PC", 16, false, DateTimeOffset.UtcNow),
            [adapter], [], null, AdapterCapabilities: [_capability]);

        var json = CompatibilityReportExporter.Serialize(snapshot, _files.LoadResults());

        using var document = JsonDocument.Parse(json);
        var comparison = document.RootElement.GetProperty("adapters")[0].GetProperty("comparisons")[0];
        Assert.Equal("*InterruptModeration", comparison.GetProperty("keyword").GetString());
        Assert.True(comparison.GetProperty("kept").GetBoolean());
        foreach (var secret in new[] { AdapterId.ToString(), "SECRET", "AA-BB-CC", "10.0.0.", "1.1.1.1" })
            Assert.DoesNotContain(secret, json, StringComparison.OrdinalIgnoreCase);
    }

    // A real pipe, not a StringReader: end of input there must mean closed, not merely idle.
    [Fact]
    public async Task Worker_ServesSeveralRequestsOnOneConnection()
    {
        var name = $"socktuner-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync());

        var serving = Task.Run(async () =>
        {
            using var reader = new StreamReader(client, leaveOpen: true);
            var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true };
            return await ElevatedWorker.ServeAsync(reader, writer, default, _store,
                new TransactionAuditStore(Path.Combine(_directory, "audit")), Resolver());
        });

        using var responses = new StreamReader(server, leaveOpen: true);
        var requests = new StreamWriter(server, leaveOpen: true) { AutoFlush = true };
        foreach (var (expected, desired) in new[] { ("1", "0"), ("0", "1") })
        {
            await requests.WriteLineAsync(JsonSerializer.Serialize(new ElevatedWorkerRequest(
                ElevatedWorker.SchemaVersion, Guid.NewGuid(), WorkerOperationKind.Apply,
                [new(_capability.SettingId, AdapterId.ToString(), new(true, expected), new(true, desired),
                    ChangeSource.ExperimentalProfile)]),
                new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
            var response = await responses.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("\"Success\":true", response);
            Assert.Equal(desired, _store.Values[_address].Value);
        }

        // Closing our end is how the caller says it is done.
        await server.DisposeAsync();
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private IReadOnlyList<OnOffCandidate> Candidates() => OnOffComparison.Candidates([_capability], AdapterId);

    private SettingSpecificationResolver Resolver() => SettingSpecifications.From([_capability]);

    private OnOffComparison Comparison(double testedMs, Action<CancellationToken>? onMeasure = null) => new(
        async (request, cancellationToken) =>
        {
            _writes++;
            var result = await ElevatedWorker.ExecuteAsync(
                request, _store, new TransactionAuditStore(Path.Combine(_directory, "audit")), cancellationToken, Resolver());
            return new(ElevatedWorker.SchemaVersion, request.RequestId, result.Success, result.Error ?? "",
                request.Operation == WorkerOperationKind.Apply ? result.Snapshot.Id : null);
        },
        _store,
        Resolver(),
        cancellationToken =>
        {
            onMeasure?.Invoke(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var ms = _store.Values[_address].Value == "0" ? testedMs : 20;
            return Task.FromResult(new OnOffSample(Probe(ms), Probe(ms)));
        },
        () => _game,
        _files);

    private static ProbeStatistics Probe(double ms) => ProbeStatistics.Calculate("probe", "probe",
        Enumerable.Range(0, 20).Select(index => new ProbeSample(DateTimeOffset.UnixEpoch.AddSeconds(index), ms)).ToArray());

    private sealed class MemorySettingStore : ISettingStore
    {
        public Dictionary<SettingAddress, StoredSettingValue> Values { get; } = [];

        public Task<StoredSettingValue> ReadAsync(SettingAddress address, CancellationToken cancellationToken) =>
            Task.FromResult(Values.GetValueOrDefault(address, StoredSettingValue.Missing));

        public Task WriteAsync(SettingAddress address, StoredSettingValue value, CancellationToken cancellationToken)
        {
            if (value.Exists) Values[address] = value;
            else Values.Remove(address);
            return Task.CompletedTask;
        }
    }
}
