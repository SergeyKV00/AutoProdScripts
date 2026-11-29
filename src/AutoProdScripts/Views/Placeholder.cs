using System.Windows;
using System.Windows.Controls;

namespace AutoProdScripts.Views;

/// <summary>
/// Серая подсказка в пустом поле. В разметке: <c>Style="{StaticResource HintedTextBox}"</c> и
/// <c>views:Placeholder.Text="…"</c>, в коде — <see cref="Apply"/>.
/// </summary>
public static class Placeholder
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Placeholder), new PropertyMetadata(string.Empty));

    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);

    public static void SetText(DependencyObject element, string value) => element.SetValue(TextProperty, value);

    public static TextBox Apply(TextBox box, string text)
    {
        SetText(box, text);
        box.SetResourceReference(FrameworkElement.StyleProperty, "HintedTextBox");
        return box;
    }
}
