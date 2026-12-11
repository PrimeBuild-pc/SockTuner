using Microsoft.Win32;
using SockTuner.Models;
using SockTuner.Services;

namespace SockTuner.Tests;

public sealed class WindowsRegistrySettingStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TemporaryUpdateLimit_AppliesAndRestoresWithoutAPreconfiguredPolicy(bool hasOtherPolicy)
    {
        var fixturePath = $@"Software\SockTuner.Tests-{Guid.NewGuid():N}";
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(fixturePath);
            var store = new WindowsRegistrySettingStore(root, allowWrites: true);
            const string settingId = "delivery-optimization.background-bandwidth";
            var address = SettingCatalog.Get(settingId).ResolveAddress(null);
            const string otherPolicy = "OtherPolicy";
            if (hasOtherPolicy)
            {
                using var key = root.CreateSubKey(address.RegistryPath);
                key.SetValue(otherPolicy, 24);
            }

            var transactions = new SettingTransactionService();
            var plan = await transactions.PrepareAsync(
                [new ChangeRequest(settingId, null, "10", ChangeSource.TemporaryGameLimit)], store, CancellationToken.None);
            var applied = await transactions.ApplyAsync(plan, store, CancellationToken.None);
            Assert.True(applied.Success, applied.Error);
            Assert.Equal(new StoredSettingValue(true, "10"), await store.ReadAsync(address, CancellationToken.None));

            Assert.Empty(await transactions.RollbackAsync(applied.Snapshot, store, CancellationToken.None));
            Assert.Equal(StoredSettingValue.Missing, await store.ReadAsync(address, CancellationToken.None));
            if (hasOtherPolicy)
            {
                using var key = root.OpenSubKey(address.RegistryPath);
                Assert.Equal(24, key!.GetValue(otherPolicy));
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(fixturePath, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task ReadOnlyStore_RejectsEveryWriteBeforeOpeningWritableRegistry()
    {
        var store = WindowsRegistrySettingStore.CreateReadOnly();
        var address = SettingCatalog.Get("mmcss.system-responsiveness").ResolveAddress(null);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.WriteAsync(address, new StoredSettingValue(true, "20"), CancellationToken.None));

        Assert.Contains("read-only", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("mmcss.system-responsiveness", null)]
    [InlineData("mmcss.network-throttling-index", null)]
    [InlineData("tcp.interface.no-delay", "12345678-1234-1234-1234-123456789abc")]
    [InlineData("tcp.interface.ack-frequency", "12345678-1234-1234-1234-123456789abc")]
    [InlineData("tcp.interface.delayed-ack-ticks", "12345678-1234-1234-1234-123456789abc")]
    public void WriteGate_AcceptsEveryEnabledCatalogSetting(string settingId, string? targetId)
    {
        WindowsRegistrySettingStore.EnsureWritable(SettingCatalog.Get(settingId).ResolveAddress(targetId));
    }

    [Fact]
    public void WriteGate_RejectsAnAddressThatDoesNotMatchTheCatalog()
    {
        var forged = SettingCatalog.Get("mmcss.system-responsiveness").ResolveAddress(null)
            with
        { RegistryPath = @"SOFTWARE\Elsewhere" };

        Assert.Throws<InvalidOperationException>(() => WindowsRegistrySettingStore.EnsureWritable(forged));
    }

    [Fact]
    public void ExperimentalTcpSettings_RequireExplicitConfirmationWhileDocumentedOnesDoNot()
    {
        Assert.True(Change("tcp.interface.no-delay").RequiresExplicitConfirmation);
        Assert.True(Change("tcp.interface.ack-frequency").RequiresExplicitConfirmation);
        Assert.True(Change("tcp.interface.delayed-ack-ticks").RequiresExplicitConfirmation);
        Assert.False(Change("mmcss.system-responsiveness").RequiresExplicitConfirmation);
        Assert.False(Change("mmcss.network-throttling-index").RequiresExplicitConfirmation);
    }

    private static PlannedChange Change(string settingId)
    {
        var definition = SettingCatalog.Get(settingId);
        var targetId = definition.Scope == SettingScope.AdapterInterface
            ? "12345678-1234-1234-1234-123456789abc"
            : null;
        return new PlannedChange(
            definition,
            definition.ResolveAddress(targetId),
            StoredSettingValue.Missing,
            new StoredSettingValue(true, definition.Minimum.ToString()));
    }
}
