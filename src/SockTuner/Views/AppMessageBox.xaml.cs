using System.Windows;
using System.Windows.Controls;
using SockTuner.Services;

namespace SockTuner.Views;

internal sealed partial class AppMessageBox : Window
{
    private MessageBoxResult _result;

    private AppMessageBox(string message, string title, MessageBoxButton buttons, MessageBoxImage severity,
        MessageBoxResult defaultResult)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        MaxHeight = SystemParameters.WorkArea.Height;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);

        var (glyph, brush) = severity switch
        {
            MessageBoxImage.Error => ("\uE783", "SystemFillColorCriticalBrush"),
            MessageBoxImage.Warning => ("\uE7BA", "SystemFillColorCautionBrush"),
            MessageBoxImage.Question => ("\uE897", "AccentTextFillColorPrimaryBrush"),
            _ => ("\uE946", "AccentTextFillColorPrimaryBrush")
        };
        SeverityIcon.Text = glyph;
        SeverityIcon.SetResourceReference(TextBlock.ForegroundProperty, brush);

        _result = buttons switch
        {
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.YesNoCancel or MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK
        };
        var safeResult = _result;
        if (defaultResult == MessageBoxResult.None)
            defaultResult = safeResult;

        var choices = buttons switch
        {
            MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
            MessageBoxButton.YesNoCancel => [MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel],
            MessageBoxButton.OKCancel => [MessageBoxResult.OK, MessageBoxResult.Cancel],
            _ => [MessageBoxResult.OK]
        };

        foreach (var choice in choices)
        {
            var button = new Button
            {
                Content = Loc.T(choice.ToString()),
                IsDefault = choice == defaultResult,
                IsCancel = choice == safeResult,
                MinWidth = 88,
                Margin = new Thickness(8, 4, 0, 0)
            };
            if (choice is MessageBoxResult.Yes or MessageBoxResult.OK)
                button.SetResourceReference(StyleProperty, "PrimaryButton");
            button.Click += (_, _) =>
            {
                _result = choice;
                Close();
            };
            Actions.Children.Add(button);
            if (button.IsDefault)
                ContentRendered += (_, _) => button.Focus();
        }
    }

    public static MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxImage severity,
        MessageBoxResult defaultResult = MessageBoxResult.None)
        => Show(null, message, title, buttons, severity, defaultResult);

    public static MessageBoxResult Show(Window? owner, string message, string title, MessageBoxButton buttons,
        MessageBoxImage severity, MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var app = Application.Current;
        owner ??= app.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? app.MainWindow;
        var dialog = new AppMessageBox(message, title, buttons, severity, defaultResult);
        if (owner is { IsVisible: true, IsLoaded: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.ShowInTaskbar = true;
        }

        dialog.ShowDialog();
        return dialog._result;
    }
}
