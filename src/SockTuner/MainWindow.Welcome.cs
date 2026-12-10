using System.Windows;
using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;

namespace SockTuner;

/// <summary>The welcome tour over the window: four skippable pages, each with a button that does the thing.</summary>
public partial class MainWindow
{
    private int _welcomeStep;

    private void ShowWelcomeTour()
    {
        _welcomeStep = 0;
        ShowWelcomeStep();
        WelcomeOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() => WelcomeActionButton.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void ShowWelcomeStep()
    {
        var step = WelcomeTour.Steps[_welcomeStep];
        var last = _welcomeStep == WelcomeTour.Steps.Count - 1;
        WelcomeProgressText.Text = Loc.F($"Step {_welcomeStep + 1} of {WelcomeTour.Steps.Count}");
        WelcomeGlyph.Text = step.Glyph;
        WelcomeTitleText.Text = Loc.T(step.Title);
        WelcomeBodyText.Text = Loc.T(step.Text);
        WelcomeActionButton.Content = Loc.T(step.Action);
        WelcomeBackButton.IsEnabled = _welcomeStep > 0;
        WelcomeNextButton.Content = Loc.T(last ? "Finish" : "Next");
    }

    private void CloseWelcomeTour()
    {
        WelcomeOverlay.Visibility = Visibility.Collapsed;
        if (!_preferences.WelcomeTourSeen) _preferences = AppPreferences.Update(preferences => preferences with { WelcomeTourSeen = true });
    }

    private async void WelcomeAction_Click(object sender, RoutedEventArgs e)
    {
        var step = WelcomeTour.Steps[_welcomeStep];
        CloseWelcomeTour();
        SelectTab(step.Section ?? Sections.Home);
        if (step.Section is null) await RunHomeCheckAsync(includeSpeed: false);
    }

    private void WelcomeBack_Click(object sender, RoutedEventArgs e)
    {
        if (_welcomeStep == 0) return;
        _welcomeStep--;
        ShowWelcomeStep();
    }

    private void WelcomeNext_Click(object sender, RoutedEventArgs e)
    {
        if (_welcomeStep == WelcomeTour.Steps.Count - 1)
        {
            CloseWelcomeTour();
            return;
        }

        _welcomeStep++;
        ShowWelcomeStep();
    }

    private void WelcomeSkip_Click(object sender, RoutedEventArgs e) => CloseWelcomeTour();
}
