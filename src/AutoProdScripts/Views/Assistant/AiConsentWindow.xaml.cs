using System.Windows;
using AutoProdScripts.Ai.Providers;

namespace AutoProdScripts.Views.Assistant;

/// <summary>Согласие отправлять сообщения на новый адрес. Без него в сеть не уходит ни одно сообщение.</summary>
public partial class AiConsentWindow : Window
{
    public AiConsentWindow(ChatProviderProfile profile)
    {
        InitializeComponent();
        var isLocal = Uri.TryCreate(profile.Address, UriKind.Absolute, out var uri) && uri.IsLoopback;
        TitleText.Text = $"Сообщения будет получать «{profile.Name}»" + (isLocal ? " на этом компьютере" : string.Empty);
        AddressText.Text = profile.Address;
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
