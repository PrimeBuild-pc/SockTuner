using System.Windows;
using System.Windows.Media;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;
using SockTuner.Views;

namespace SockTuner;

public partial class MainWindow
{
    private IReadOnlyList<GamingDiagnosticReport> _verificationBaseline = [];
    private (Guid Id, TransactionAuditOutcome Outcome)? _baselineAuditTail;
    private Guid? _verificationChange;
    private bool _verificationRunning;

    private async void CollectBaseline_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmComparisonConditions()) return;

        ClearVerification();
        _baselineAuditTail = AuditMarker(TuningPlan.ReadAuditHistory().FirstOrDefault());
        if (_baselineAuditTail?.Outcome == TransactionAuditOutcome.ApplyPending)
        {
            InvalidateVerification();
            return;
        }
        var baseline = await MeasureVerificationBatchAsync();
        if (baseline.Count < ApplyVerificationAnalyzer.RequiredRuns) return;
        if (_baselineAuditTail != AuditMarker(TuningPlan.ReadAuditHistory().FirstOrDefault()))
        {
            InvalidateVerification();
            return;
        }

        _verificationBaseline = baseline;
        VerificationHeadlineText.Text = Loc.T("Baseline captured");
        VerificationDetailText.Text = Loc.T("Apply one setting in the tuning plan, then return here to measure again. Keep the same network and background traffic.");
        UpdateMeasurementWriteGuards();
    }

    private void AssociateVerificationChange(Guid? appliedId)
    {
        if (_verificationBaseline.Count == 0) return;

        var history = TuningPlan.ReadAuditHistory();
        if (_verificationChange is not null || appliedId is null
            || history.FirstOrDefault() is not { Outcome: TransactionAuditOutcome.ApplySucceeded, Changes.Count: 1 } applied
            || applied.Id != appliedId || AuditMarker(history.ElementAtOrDefault(1)) != _baselineAuditTail)
        {
            InvalidateVerification();
            return;
        }

        _verificationChange = applied.Id;
        VerificationHeadlineText.Text = Loc.T("Ready to measure the change");
        UpdateMeasurementWriteGuards();
    }

    private async void ReRunAndCompare_Click(object sender, RoutedEventArgs e)
    {
        if (_verificationChange is not { } change || _verificationBaseline.Count == 0) return;
        if (TuningPlan.ReadAuditHistory().FirstOrDefault()?.Id != change)
        {
            InvalidateVerification();
            return;
        }
        if (!ConfirmComparisonConditions()) return;

        var baseline = _verificationBaseline[0];
        DiagnosticTargetText.Text = baseline.RequestedTarget;
        DiagnosticProfileComboBox.ItemsSource = DiagnosticProfiles.All.Append(baseline.Profile).Distinct().ToArray();
        DiagnosticProfileComboBox.SelectedItem = baseline.Profile;
        DiagnosticLoadComboBox.SelectedItem = baseline.LoadCondition;
        DiagnosticPortText.Text = baseline.Connection?.Port is { } port ? port.ToString() : string.Empty;
        if (baseline.Game is { } game)
        {
            if (!_gameProfiles.Contains(game)) _gameProfiles.Add(game);
            DiagnosticGameComboBox.SelectedItem = game;
        }

        var after = await MeasureVerificationBatchAsync(baseline);
        if (TuningPlan.ReadAuditHistory().FirstOrDefault()?.Id != change)
        {
            InvalidateVerification();
            return;
        }
        if (after.Count < ApplyVerificationAnalyzer.RequiredRuns) return;

        var result = ApplyVerificationAnalyzer.CompareRepeated(_verificationBaseline, after);
        VerificationHeadlineText.Text = Loc.T(result.Headline);
        VerificationDetailText.Text = Loc.T(result.Detail)
            + (result.SuggestsRollback ? " " + Loc.T("Open the tuning plan to undo the change.") : string.Empty);
        VerificationGrid.ItemsSource = result.Metrics;
        VerificationHeadlineText.Foreground = (Brush)FindResource(result.Outcome switch
        {
            ApplyOutcome.Improved => "SystemFillColorSuccessBrush",
            ApplyOutcome.Worse => "SystemFillColorCriticalBrush",
            ApplyOutcome.Mixed => "SystemFillColorCautionBrush",
            _ => "TextFillColorPrimaryBrush"
        });
        WriteLog("verify.completed", $"Outcome={result.Outcome}.");
    }

    private async Task<IReadOnlyList<GamingDiagnosticReport>> MeasureVerificationBatchAsync(GamingDiagnosticReport? baseline = null)
    {
        _verificationRunning = true;
        VerificationGrid.ItemsSource = null;
        VerificationHeadlineText.Foreground = (Brush)FindResource("TextFillColorPrimaryBrush");
        UpdateMeasurementWriteGuards();
        try
        {
            var runs = new List<GamingDiagnosticReport>(ApplyVerificationAnalyzer.RequiredRuns);
            for (var index = 0; index < ApplyVerificationAnalyzer.RequiredRuns; index++)
            {
                VerificationHeadlineText.Text = Loc.F($"Measuring run {index + 1} of {ApplyVerificationAnalyzer.RequiredRuns}…");
                VerificationDetailText.Text = Loc.T("Keep the network and background traffic steady. Cancel stops the series.");
                var previous = _lastReport;
                await RunDiagnosticAsync(conditionsConfirmed: true);
                if (_lastReport is not { } report || ReferenceEquals(previous, report)
                    || !ApplyVerificationAnalyzer.IsComparableRepeat(baseline ?? report, report))
                {
                    VerificationHeadlineText.Text = Loc.T("The series did not produce comparable measurements.");
                    VerificationDetailText.Text = Loc.T("Check the diagnosis status. Each run needs the same route and at least ten endpoint replies.");
                    return [];
                }
                baseline ??= report;
                runs.Add(report);
            }
            return runs;
        }
        finally
        {
            _verificationRunning = false;
            UpdateMeasurementWriteGuards();
        }
    }

    private static bool ConfirmComparisonConditions() =>
        AppMessageBox.Show(Loc.T("The app will run three diagnoses. Keep the same network, target, Wi-Fi position and background traffic throughout. Continue?"),
            Loc.T("Repeat under the same conditions"), MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void ClearBaseline_Click(object sender, RoutedEventArgs e) => ClearVerification();

    private void ClearVerification()
    {
        _verificationBaseline = [];
        _baselineAuditTail = null;
        _verificationChange = null;
        VerificationGrid.ItemsSource = null;
        VerificationHeadlineText.Foreground = (Brush)FindResource("TextFillColorPrimaryBrush");
        VerificationHeadlineText.Text = Loc.T("No baseline yet.");
        VerificationDetailText.Text = Loc.T(VerificationInstructions);
        UpdateMeasurementWriteGuards();
    }

    private void InvalidateVerification()
    {
        ClearVerification();
        VerificationHeadlineText.Text = Loc.T("The settings changed outside this comparison.");
    }

    private static (Guid Id, TransactionAuditOutcome Outcome)? AuditMarker(TransactionAuditEntry? entry) =>
        entry is null ? null : (entry.Id, entry.Outcome);

    private const string VerificationInstructions = "Measure a baseline, apply one setting, then repeat. Keep this window open for the comparison.";
}
