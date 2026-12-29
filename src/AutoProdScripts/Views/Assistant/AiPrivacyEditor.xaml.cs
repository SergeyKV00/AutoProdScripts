using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.Views.Assistant;

/// <summary>Срок хранения истории, ключ псевдонимов и честное описание ограничений.</summary>
public partial class AiPrivacyEditor : UserControl
{
    private AssistantServices? _services;

    public AiPrivacyEditor() => InitializeComponent();

    internal Func<string, bool> Ask { get; set; } = question =>
        MessageBox.Show(question, "Приватность ИИ", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    internal void Load(AssistantServices services, bool historyExists)
    {
        _services = services;
        // Пока ИИ не пользовались, файла истории нет, и создавать его ради чтения срока незачем.
        DaysBox.Text = AiHistoryStore.DefaultKeepDays.ToString();
        // Открытие обновляет файл прежней версии, и старый сервер MCP перестаёт его читать: только когда вкладку показали.
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible || !historyExists)
                return;
            historyExists = false;
            Try(() => DaysBox.Text = services.History.KeepDays.ToString());
        };
    }

    private void Days_Click(object sender, RoutedEventArgs e) => SaveDays(DaysBox.Text);

    internal void SaveDays(string text)
    {
        if (!int.TryParse(text.Trim(), out var days) || days < 1 || days > AiHistoryStore.MaxKeepDays)
        {
            StatusText.Text = $"Срок — от 1 до {AiHistoryStore.MaxKeepDays} дней.";
            return;
        }

        Try(() =>
        {
            if (days < _services!.History.KeepDays && !Ask($"Диалоги и записи старше {days} дн. удалятся сразу. Продолжить?"))
                return;
            _services.History.KeepDays = days;
            StatusText.Text = $"История хранится {days} дн.";
            _services.NotifyChanged();
        });
    }

    private void History_Click(object sender, RoutedEventArgs e) => new AiHistoryWindow(_services!) { Owner = Window.GetWindow(this) }.ShowDialog();

    private void Reset_Click(object sender, RoutedEventArgs e) => ResetKey();

    internal void ResetKey()
    {
        if (!Ask("Все псевдонимы изменятся: прежние в старых диалогах перестанут совпадать с новыми. Запущенный сервер MCP перейдёт на новый ключ после перезапуска. Сменить ключ?"))
            return;
        Try(() =>
        {
            _services!.ResetPseudonyms();
            StatusText.Text = "Ключ псевдонимов сменён.";
        });
    }

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (AiFiles.IsExpected(ex))
        {
            StatusText.Text = AiFiles.Describe(ex);
        }
    }
}
