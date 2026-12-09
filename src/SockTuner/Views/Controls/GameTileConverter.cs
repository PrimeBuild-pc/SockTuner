using System.Globalization;
using System.Windows.Data;
using SockTuner.Models;
using SockTuner.Services;

namespace SockTuner.Views.Controls;

/// <summary>A game tile's picture: "icon" gives the installed game's own icon (or null), "initial" the letter shown without one.</summary>
public sealed class GameTileConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not GameTitle game ? null
        : parameter as string == "initial" ? game.Name[..1].ToUpper(culture)
        : GameIcons.For(game);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
