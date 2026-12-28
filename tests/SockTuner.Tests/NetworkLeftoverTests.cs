using Microsoft.Win32;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;

namespace SockTuner.Tests;

/// <summary>Against a throwaway HKCU key and a temporary audit folder; HKLM is never touched.</summary>
public sealed class NetworkLeftoverTests : IDisposable
{
    private static readonly Guid Adapter = Guid.Parse("{11111111-2222-3333-4444-555555555555}");

    private readonly string _path = $@"Software\SockTuner.Tests-{Guid.NewGuid():N}";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"SockTuner-leftover-{Guid.NewGuid():N}");
    private readonly RegistryKey _root;

    public NetworkLeftoverTests() => _root = Registry.CurrentUser.CreateSubKey(_path);

    public void Dispose()
    {
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Scan_ReportsOnlyNonDefaultValues()
    {
        Set("leftover.ipv6.disabled-components", null, 255);
        Set("leftover.tcp.default-ttl", null, 128);
        Set("leftover.tcp.ack-frequency", Adapter.ToString(), 1);

        var found = Scan();

        Assert.Equal(["leftover.ipv6.disabled-components", "leftover.tcp.ack-frequency"],
            found.Select(item => item.SettingId));
        Assert.Contains("Ethernet", found[1].Setting);
    }

    [Theory]
    [InlineData("leftover.tcp.max-data-retransmissions", 5)]
    [InlineData("leftover.dns.negative-cache-time", 300)]
    [InlineData("leftover.dns.negative-soa-cache-time", 120)]
    [InlineData("leftover.dns.net-failure-cache-time", 30)]
    public async Task Scan_ReportsValueOnlyWhenNotDefaultAndRestoreCanBeUndone(string id, int windowsDefault)
    {
        Set(id, null, windowsDefault);
        Assert.Empty(Scan());

        Set(id, null, 1);
        Assert.Equal(id, Assert.Single(Scan()).SettingId);

        var store = new NetworkLeftoverStore(_root);
        var audit = new TransactionAuditStore(_directory);
        var removed = await Execute(store, audit, WorkerOperationKind.Apply,
            new(true, "1"), StoredSettingValue.Missing, id: id);
        Assert.True(removed.Success, removed.Error);
        Assert.Empty(Scan());

        var undone = await Execute(store, audit, WorkerOperationKind.Rollback,
            StoredSettingValue.Missing, new(true, "1"), removed.Snapshot.Id, id);
        Assert.True(undone.Success, undone.Error);
        Assert.Equal(id, Assert.Single(Scan()).SettingId);
    }

    [Fact]
    public void Scan_OnlyReportsTheRealtekStartupTask()
    {
        Assert.Empty(Scan());

        _root.CreateSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\Disable Realtek CLKREQ at Boot")
            .Dispose();

        var task = Assert.Single(Scan());
        Assert.Equal(LeftoverKind.ReportOnly, task.Kind);
        Assert.False(task.CanRestore);
    }

    [Fact]
    public void Scan_SkipsSockTunersOwnValueUntilItIsUndone()
    {
        Set("leftover.tcp.timed-wait-delay", null, 30);
        var audit = new TransactionAuditStore(_directory);
        var definition = SettingCatalog.Get("tcp.global.timed-wait-delay");
        var snapshot = new SettingSnapshot(Guid.NewGuid(), DateTimeOffset.UtcNow,
            [new(definition, definition.ResolveAddress(null), StoredSettingValue.Missing, new(true, "30"), ChangeSource.Manual)],
            AppliedSuccessfully: false);
        audit.SavePending(snapshot);

        Assert.Empty(Scan(audit.Load()));

        // The same setting holding another value is somebody else's.
        Set("leftover.tcp.timed-wait-delay", null, 45);
        Assert.Single(Scan(audit.Load()));
    }

    [Fact]
    public void Scan_DoesNotOfferToRemoveDomainPolicy()
    {
        Set("leftover.dns.multicast", null, 0);

        var local = Assert.Single(Scan());
        var domain = Assert.Single(Scan(domainJoined: true));

        Assert.Equal(LeftoverKind.Policy, local.Kind);
        Assert.True(local.CanRestore);
        Assert.False(domain.CanRestore);
        Assert.Equal(ChangeRisk.High, NetworkLeftoverSpecification.Get("leftover.dns.multicast").Risk);
    }

    [Fact]
    public void Scan_OnlyReportsDisabledServicesAndUnexpectedTypes()
    {
        using (var service = _root.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\Ndu"))
        {
            service.SetValue("Start", 4, RegistryValueKind.DWord);
        }

        using (var key = _root.CreateSubKey(NetworkLeftoverSpecification.Get("leftover.tcp.max-user-port").RegistryPath))
        {
            key.SetValue("MaxUserPort", "65534", RegistryValueKind.String);
        }

        var found = Scan();

        Assert.Equal(2, found.Count);
        Assert.All(found, item => Assert.False(item.CanRestore));
    }

    [Fact]
    public async Task Restore_RemovesTheValueAndUndoPutsItBack()
    {
        Set("leftover.tcp.disable-task-offload", null, 1);
        var store = new NetworkLeftoverStore(_root);
        var address = NetworkLeftoverSpecification.Get("leftover.tcp.disable-task-offload").ResolveAddress(null);
        var audit = new TransactionAuditStore(_directory);

        var removed = await Execute(store, audit, WorkerOperationKind.Apply,
            new(true, "1"), StoredSettingValue.Missing);

        Assert.True(removed.Success, removed.Error);
        Assert.False((await store.ReadAsync(address, CancellationToken.None)).Exists);

        var undone = await Execute(store, audit, WorkerOperationKind.Rollback,
            StoredSettingValue.Missing, new(true, "1"), removed.Snapshot.Id);

        Assert.True(undone.Success, undone.Error);
        Assert.Equal(new StoredSettingValue(true, "1"), await store.ReadAsync(address, CancellationToken.None));
    }

    [Theory]
    [InlineData(WorkerOperationKind.Apply)]
    [InlineData(WorkerOperationKind.Rollback)]
    public async Task Worker_RefusesToWriteALeftoverValueOutsideAnAuditedUndo(WorkerOperationKind operation)
    {
        var store = new NetworkLeftoverStore(_root);

        await Assert.ThrowsAsync<InvalidDataException>(() => Execute(store, new TransactionAuditStore(_directory),
            operation, StoredSettingValue.Missing, new(true, "1")));

        Assert.Empty(Scan());
    }

    [Fact]
    public async Task Store_RefusesAnAddressTheSpecificationDidNotResolve()
    {
        var address = NetworkLeftoverSpecification.Get("leftover.tcp.default-ttl").ResolveAddress(null)
            with
        { ValueName = "Other" };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new NetworkLeftoverStore(_root).ReadAsync(address, CancellationToken.None));
    }

    private static Task<ApplyResult> Execute(
        ISettingStore store, TransactionAuditStore audit, WorkerOperationKind operation,
        StoredSettingValue expected, StoredSettingValue desired, Guid? undoOf = null,
        string id = "leftover.tcp.disable-task-offload") =>
        ElevatedWorker.ExecuteAsync(
            new(ElevatedWorker.SchemaVersion, Guid.NewGuid(), operation,
                [new(id, null, new(expected.Exists, expected.Value),
                    new(desired.Exists, desired.Value), ChangeSource.Manual)])
            { UndoOf = undoOf },
            store, audit, CancellationToken.None);

    private void Set(string id, string? target, int value)
    {
        var address = NetworkLeftoverSpecification.Get(id).ResolveAddress(target);
        using var key = _root.CreateSubKey(address.RegistryPath);
        key.SetValue(address.ValueName, value, RegistryValueKind.DWord);
    }

    private IReadOnlyList<NetworkLeftover> Scan(
        IReadOnlyList<TransactionAuditEntry>? audit = null, bool domainJoined = false) =>
        NetworkLeftoverScanner.Scan(_root, [(Adapter, "Ethernet")], audit ?? [], domainJoined);
}
