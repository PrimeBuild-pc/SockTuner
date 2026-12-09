using Microsoft.Win32;
using SockTuner.Models;
using SockTuner.Services.Diagnosis;
using SockTuner.Services.Remediation;

namespace SockTuner.Tests;

public class HomeAndPresetTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 20, 0, 0, TimeSpan.Zero);

    private static ProbeSample[] Samples(params double?[] rtts) =>
        [.. rtts.Select((rtt, index) => new ProbeSample(Start.AddMilliseconds(index * 200), rtt))];

    [Fact]
    public void StabilityCountsAdjacentRepliesWithinTheBudget()
    {
        // Differences: 1, 9, 1, 0 → three of four within 4 ms.
        Assert.Equal(75, StabilityScore.WithinBudgetPercent(Samples(20, 21, 30, 31, 31), budgetMs: 4));
    }

    [Fact]
    public void ALostProbeBreaksThePairInsteadOfBridgingIt()
    {
        // 20→null and null→40 are not pairs; only 40→41 is, and it is within budget.
        Assert.Equal(100, StabilityScore.WithinBudgetPercent(Samples(20, null, 40, 41), budgetMs: 4));
    }

    [Fact]
    public void StabilityIsUnknownWithoutTwoAdjacentReplies()
    {
        Assert.Null(StabilityScore.WithinBudgetPercent(Samples(20, null, 30), budgetMs: 4));
        Assert.Null(StabilityScore.WithinBudgetPercent([], budgetMs: 4));
    }

    private static PlannedChange Change(ChangeRisk risk, string restart) => new(
        new SettingDefinition(
            "test.setting", "Energy-Efficient Ethernet", "Power", SettingScope.AdapterInterface,
            EvidenceLevel.Documented, risk, restart,
            "Description", "Trade-off", @"SYSTEM\Test", "Value", RegistryValueKind.DWord, 0, 1,
            EvidenceNote: "Test fixture."),
        new SettingAddress("test.setting", null, @"SYSTEM\Test", "Value", RegistryValueKind.DWord),
        new StoredSettingValue(true, "1"),
        new StoredSettingValue(true, "0"));

    [Fact]
    public void ThePreviewSaysWhatChangesAndThatTheLinkDrops()
    {
        var preview = PresetPreview.From(new(Start, [Change(ChangeRisk.Low, "Adapter restart")]));

        Assert.Equal(["Energy-Efficient Ethernet: 1 → 0"], preview.Lines);
        Assert.True(preview.DropsLink);
        Assert.False(preview.NeedsReboot);
        Assert.Equal(0, preview.HighRisk);
    }

    [Fact]
    public void AHighRiskChangeNeedsTheTypedConfirmation()
    {
        var preview = PresetPreview.From(new(Start, [Change(ChangeRisk.High, "None"), Change(ChangeRisk.Low, "None")]));

        Assert.True(preview.NeedsConfirmation);
        Assert.Equal(1, preview.HighRisk);
        Assert.False(preview.DropsLink);
    }

    [Fact]
    public void ARebootChangeIsNamedAndDoesNotDropTheLink()
    {
        var preview = PresetPreview.From(new(Start, [Change(ChangeRisk.Low, PresetPreview.SystemReboot)]));

        Assert.True(preview.NeedsReboot);
        Assert.False(preview.DropsLink);
        Assert.False(preview.NeedsConfirmation);
    }

    [Fact]
    public void Action_card_is_a_group_named_after_its_title()
    {
        (string? Name, System.Windows.Automation.Peers.AutomationControlType Type)? seen = null;
        var thread = new Thread(() =>
        {
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(
                new SockTuner.Views.Controls.ActionCard { Title = "Gaming: balanced" });
            seen = (peer.GetName(), peer.GetAutomationControlType());
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Equal(("Gaming: balanced", System.Windows.Automation.Peers.AutomationControlType.Group), seen);
    }
}
