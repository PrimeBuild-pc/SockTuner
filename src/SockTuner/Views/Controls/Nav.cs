using System.Windows;

namespace SockTuner.Views.Controls;

/// <summary>
/// The navigation icon of a section. An attached property rather than an icon inside the header,
/// because the header must stay a plain string: the page title and the section search read it.
/// </summary>
public static class Nav
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(Nav), new PropertyMetadata(null));

    public static string? GetGlyph(DependencyObject element) => (string?)element.GetValue(GlyphProperty);

    public static void SetGlyph(DependencyObject element, string? value) => element.SetValue(GlyphProperty, value);
}
