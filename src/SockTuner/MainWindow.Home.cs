using System.Windows;
using System.Windows.Data;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;
using SockTuner.Services.Remediation;
using SockTuner.Views;
using SockTuner.Views.Controls;

namespace SockTuner;

/// <summary>Home's verdict and numbers, and Optimize's preset, DNS and before-and-after cards.</summary>
public partial class MainWindow
{
    private string? _presetPreviewId;
    private bool _presetUsed; // tuning-plan status is relayed only once a preset was opened here

    /// <summary>Wires the Optimize cards to the views that own the work; called once from the constructor.</summary>
    private void ConnectOptimizeCards()
    {
        TuningPlan.StatusChanged += (_, text) =>
        {
            if (_presetUsed) PresetStatusText.Text = text;
            if (RegionPreviewCard.IsVisible) RegionStatusText.Text = text;
        };
        // The DNS card drives the resolver view's own benchmark and apply, and shows its words.
        DnsCard.SetBinding(ActionCard.StatusProperty, new Binding(nameof(DnsResolvers.DnsVerdictText.Text)) { Source = DnsResolvers.DnsVerdictText });
        DnsCardApplyText.SetBinding(System.Windows.Controls.TextBlock.TextProperty,
            new Binding(nameof(DnsResolvers.DnsApplyStatusText.Text)) { Source = DnsResolvers.DnsApplyStatusText });
        DnsCardRunButton.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = DnsResolvers.RunDnsBenchmarkButton });
        DnsCardApplyButton.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = DnsResolvers.ApplyBestDnsButton });
    }

    /// <summary>Ping, stability and loss of the game endpoint, live while a check runs.</summary>
    private void ShowHomeMetrics(ProbeStatistics statistics, GameProfile game)
    {
        var measured = statistics.Received > 0;
        HomePingTile.Value = measured && statistics.MedianMs is { } median ? (median < 10 ? $"{median:0.0}" : $"{median:0}") : "—";
        HomePingTile.Trend = [.. statistics.Samples.Select(sample => sample.RoundTripTimeMs)];
        HomeStabilityTile.Value = StabilityScore.WithinBudgetPercent(statistics.Samples, game.GoodJitterMs) is { } stable ? $"{stable:0}" : "—";
        HomeLossTile.Value = statistics.Sent > 0 ? $"{statistics.LossPercent:0.#}" : "—";
    }

    /// <summary>The ring says what the engine judged, for which game and when; never more.</summary>
    private void ShowHomeVerdict(PlayabilityVerdict verdict, DateTimeOffset at)
    {
        HomeVerdictRing.Verdict = VerdictRing.From(verdict.Grade);
        HomeVerdictRing.Title = Loc.T(verdict.GradeDisplay);
        HomeVerdictRing.Text = Loc.F($"{verdict.Game.DisplayName} · checked {at:g}");
    }

    private void ShowHomeRunning(string state)
    {
        HomeVerdictRing.Verdict = VerdictLevel.Unknown;
        HomeVerdictRing.Title = Loc.T(state);
        HomeVerdictRing.Text = string.Empty;
    }

    /// <summary>Loads a preset into the tuning plan, runs its dry run and shows the result compactly.</summary>
    private async void PresetPreview_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { CommandParameter: string id }) return;
        _presetUsed = true;
        ShowPresetAdapter();
        PresetPreviewCard.Visibility = Visibility.Collapsed;
        _presetPreviewId = null;
        if (!await TuningPlan.LoadUseCaseAsync(id) || TuningPlan.PreparedPlan is not { } plan) return;

        var preview = PresetPreview.From(plan);
        _presetPreviewId = id;
        PresetPreviewTitle.Text = Loc.F($"Review: {UseCaseProfiles.Get(id).LocalizedDisplayName}");
        PresetPreviewList.ItemsSource = preview.Lines;
        PresetPreviewNotes.Text = string.Join(Environment.NewLine, new[]
        {
            Loc.F($"{preview.Lines.Count} change(s), {preview.HighRisk} high-risk."),
            preview.DropsLink ? Loc.T("Your connection drops for a few seconds while the adapter restarts.") : null,
            preview.NeedsReboot ? Loc.T("Some changes take effect after a Windows restart.") : null,
            Loc.T("Every change is saved first and can be undone.")
        }.OfType<string>());
        PresetConfirmLabel.Text = Loc.F($"Type {TuningPlanView.ConfirmationKeyword} to confirm:");
        PresetConfirmText.Text = string.Empty;
        PresetConfirmPanel.Visibility = preview.NeedsConfirmation ? Visibility.Visible : Visibility.Collapsed;
        PresetPreviewCard.Visibility = Visibility.Visible;
        PresetPreviewCard.BringIntoView();
    }

    private async void PresetApply_Click(object sender, RoutedEventArgs e)
    {
        if (_presetPreviewId is not { } id) return;
        PresetApplyButton.IsEnabled = false;
        try
        {
            if (!await TuningPlan.ApplyAsync(PresetConfirmText.Text)) return;
            PresetPreviewCard.Visibility = Visibility.Collapsed;
            _presetPreviewId = null;
            if (PresetCard(id) is { } card) card.Status = Loc.F($"Applied at {DateTime.Now:t}. Use “Did it help?” to measure it.");
            ShowRecoveryState();
        }
        finally { PresetApplyButton.IsEnabled = true; }
    }

    private void PresetDiscard_Click(object sender, RoutedEventArgs e)
    {
        TuningPlan.ClearProposals();
        PresetPreviewCard.Visibility = Visibility.Collapsed;
        _presetPreviewId = null;
    }

    private ActionCard? PresetCard(string id) => id switch
    {
        "gaming-balanced" => PresetGamingCard,
        "competitive-gaming" => PresetAggressiveCard,
        "streaming-and-upload" => PresetStreamingCard,
        "calls-and-remote-work" => PresetCallsCard,
        _ => null
    };

    /// <summary>Which adapter the presets change, and whether SockTuner knows that model.</summary>
    private void ShowPresetAdapter()
    {
        var adapter = TuningPlan.SelectedAdapter;
        PresetAdapterText.Text = adapter is null
            ? Loc.T("No adapter selected.")
            : Loc.F($"Applies to {adapter.Name}. Choose another adapter in the full plan.");
        var badge = (adapter is null ? AdapterVerification.NotApplicable : AdapterVerificationCatalog.For(adapter)) switch
        {
            AdapterVerification.Verified => Loc.T("Verified adapter"),
            AdapterVerification.Unverified => Loc.T("Adapter not verified"),
            _ => string.Empty
        };
        foreach (var card in new[] { PresetGamingCard, PresetAggressiveCard, PresetStreamingCard, PresetCallsCard }) card.Badge = badge;
    }

    private void DnsCardRun_Click(object sender, RoutedEventArgs e) => DnsResolvers.RunBenchmark();

    private void DnsCardApply_Click(object sender, RoutedEventArgs e) => DnsResolvers.ApplyFastest();

    private void DnsCardRevert_Click(object sender, RoutedEventArgs e) => DnsResolvers.RestoreAutomatic();
}
