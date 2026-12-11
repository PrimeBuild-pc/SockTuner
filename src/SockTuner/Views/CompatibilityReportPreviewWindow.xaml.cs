using System.Windows;
using SockTuner.Services;

namespace SockTuner.Views;

public partial class CompatibilityReportPreviewWindow : Window
{
    public CompatibilityReportPreviewWindow(string report, string? title = null)
    {
        InitializeComponent();
        UiTranslator.Apply(this);
        if (title is not null) Title = Loc.T(title);
        ReportTextBox.Text = report;
    }

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
