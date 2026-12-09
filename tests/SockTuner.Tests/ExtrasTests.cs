using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Views.Controls;

namespace SockTuner.Tests;

public class ExtrasTests
{
    private static ProbeStatistics Burst(double loss, double? jitter) =>
        new("Game session", "192.0.2.1", 5, 5, loss, 10, 20, 20, 30, 30, 30, jitter, [], null);

    [Fact]
    public void AlertsFireOnLossOrJitterAndRespectTheCooldown()
    {
        var now = DateTimeOffset.UnixEpoch.AddHours(1);
        Assert.NotNull(GameAlerts.Reason(Burst(20, 2), DateTimeOffset.MinValue, now));
        Assert.NotNull(GameAlerts.Reason(Burst(0, 25), DateTimeOffset.MinValue, now));
        Assert.Null(GameAlerts.Reason(Burst(2, 20), DateTimeOffset.MinValue, now));
        Assert.Null(GameAlerts.Reason(Burst(20, 2), now.AddMinutes(-1), now));
        Assert.NotNull(GameAlerts.Reason(Burst(20, 2), now.AddMinutes(-3), now));
    }

    private static GameSession Session(DateTime localStart, double? ping) =>
        new("cs2", "Counter-Strike 2", new DateTimeOffset(localStart), new DateTimeOffset(localStart.AddMinutes(30)),
            "192.0.2.1", null, 10, 10, ping, ping, 1, 0);

    [Fact]
    public void HeatmapAveragesSessionsByLocalWeekdayAndHourMondayFirst()
    {
        var monday = new DateTime(2026, 12, 7, 21, 15, 0, DateTimeKind.Local); // a Monday
        var cells = PingHeatmap.Build(
        [
            Session(monday, 40),
            Session(monday.AddMinutes(20), 60),
            Session(monday.AddDays(6).AddHours(-12), 20), // Sunday 09:15
            Session(monday.AddDays(1), null)              // nothing answered: ignored
        ]);

        Assert.Equal(50, cells[0, 21]);
        Assert.Equal(20, cells[6, 9]);
        Assert.Null(cells[1, 21]);

        var extremes = PingHeatmap.Extremes(cells);
        Assert.NotNull(extremes);
        Assert.Equal((0, 21, 50d), extremes.Value.Worst);
        Assert.Equal((6, 9, 20d), extremes.Value.Best);
        Assert.Null(PingHeatmap.Extremes(PingHeatmap.Build([Session(monday, 40)])));
    }

    [Fact]
    public void WindowsUpdateCapIsACatalogueSettingFrom0To100()
    {
        var definition = SettingCatalog.Get("delivery-optimization.background-bandwidth");
        Assert.Equal(@"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", definition.RegistryPath);
        Assert.Equal("DOPercentageMaxBackgroundBandwidth", definition.ValueName);
        definition.Validate("10");
        Assert.ThrowsAny<ArgumentException>(() => definition.Validate("101"));
        Assert.True(definition.SupportsAbsentValue);
    }
}
