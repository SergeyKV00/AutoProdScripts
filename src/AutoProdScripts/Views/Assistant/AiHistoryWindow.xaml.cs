using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Ai;
using Microsoft.Data.Sqlite;

namespace AutoProdScripts.Views.Assistant;

/// <summary>Записи о вызовах ИИ из чата и MCP: просмотр, отбор и удаление.</summary>
public partial class AiHistoryWindow : Window
{
    private const int Limit = 500;

    private readonly AssistantServices _services;
    private readonly Dictionary<Guid, string> _connections;
    private bool _loading = true;

    internal AiHistoryWindow(AssistantServices services)
    {
        _services = services;
        InitializeComponent();
        _connections = App.Connections.GetAll().ToDictionary(p => p.Id, p => p.Name);
        Fill(SourceBox, "Чат и MCP", [("Чат", AiCallSource.Chat), ("MCP", AiCallSource.Mcp)]);
        Fill(StatusBox, "Любой исход", Enum.GetValues<AiCallStatus>().Select(s => (Outcome(s), (object)s)));
        Fill(ConnectionBox, "Все подключения", _connections.OrderBy(c => c.Value).Select(c => (c.Value, (object)c.Key)));
        _loading = false;
        Reload();
    }

    internal Func<string, bool> Ask { get; set; } = question =>
        MessageBox.Show(question, "История запросов ИИ", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static void Fill(ComboBox box, string all, IEnumerable<(string Text, object Tag)> items)
    {
        box.Items.Add(new ComboBoxItem { Content = all });
        foreach (var (text, tag) in items)
            box.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
        box.SelectedIndex = 0;
    }

    private static object? Chosen(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag;

    private void Filter_Changed(object sender, EventArgs e)
    {
        if (!_loading)
            Reload();
    }

    private void Reload() => Try(() =>
    {
        var text = SearchBox.Text.Trim();
        var calls = _services.History.Recent(new AiHistoryFilter(Chosen(SourceBox) as AiCallSource?, Chosen(ConnectionBox) as Guid?,
            Chosen(StatusBox) as AiCallStatus?, text.Length > 0 ? text : null), Limit);
        List.Items.Clear();
        foreach (var call in calls)
        {
            var line = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
            var outcome = new System.Windows.Documents.Run(Outcome(call.Status));
            outcome.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, call.Status switch
            {
                AiCallStatus.Ok => "SuccessBrush",
                AiCallStatus.Error or AiCallStatus.Denied => "DangerBrush",
                _ => "WarnBrush"
            });
            line.Inlines.Add($"{call.StartedAt.LocalDateTime:dd.MM.yyyy HH:mm:ss}  {Source(call)}  {ChatToolItem.TitleOf(call.Tool)}  {call.Database}  ");
            line.Inlines.Add(outcome);
            List.Items.Add(new ListBoxItem { Content = line, Tag = call });
        }

        StatusText.Text = calls.Count == 0 ? "Записей нет."
            : calls.Count == Limit ? $"Показаны последние {Limit} записей. Уточните отбор."
            : $"Записей: {calls.Count}.";
        ShowDetails();
    });

    private static string Source(AiCallRecord call) => call.Source == AiCallSource.Chat ? "Чат" : "MCP";

    private static string Outcome(AiCallStatus status) => status switch
    {
        AiCallStatus.Ok => "выполнено",
        AiCallStatus.Denied => "отказано",
        AiCallStatus.Error => "ошибка",
        AiCallStatus.Cancelled => "остановлено",
        _ => "не завершено"
    };

    private AiCallRecord? Selected => (List.SelectedItem as ListBoxItem)?.Tag as AiCallRecord;

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetails();

    private void ShowDetails()
    {
        DeleteButton.IsEnabled = Selected is not null;
        if (Selected is not { } call)
        {
            Details.Text = string.Empty;
            return;
        }

        var text = new StringBuilder();
        void Line(string name, object? value)
        {
            if (value is not null && value.ToString() is { Length: > 0 } shown)
                text.Append(name).Append(": ").AppendLine(shown);
        }

        Line("Источник", Source(call) + (call.Client is { Length: > 0 } client ? $", {client}" : string.Empty));
        Line("Инструмент", call.Tool);
        Line("Подключение", call.ConnectionId is { } id ? _connections.GetValueOrDefault(id, "удалено") : "не разрешено");
        Line("База", call.Database);
        Line("Исход", Outcome(call.Status) + (call.Code is null ? string.Empty : $" ({call.Code})"));
        Line("Предел", call.Limit);
        Line("Ошибка SQL Server", call.ErrorNumber);
        Line("Строк", call.Rows is null ? null : $"{call.Rows}{(call.Truncated ? ", ответ обрезан" : string.Empty)}");
        Line("Время, мс", call.DurationMs);
        Line("Подтверждение", call.Confirmation switch
        {
            null => null,
            AiConfirmAnswer.Allowed => "разрешено вами",
            AiConfirmAnswer.Denied => "отклонено вами",
            _ => "окно не показано"
        });
        Line("Поиск", call.Search);
        Line("Параметры (без значений)", string.Join(", ", call.Parameters.Select(p => $"@{p.Name.TrimStart('@')} {p.Type}")));
        Line("Личные колонки в условии", string.Join(", ", call.ConditionColumns));
        if (call.Sql is { Length: > 0 } sql)
            text.AppendLine().Append(sql);
        Details.Text = text.ToString();
        Details.ScrollToHome();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } call)
            return;
        var isChat = call.Source == AiCallSource.Chat;
        if (!Ask(isChat
                ? "Удалить диалог чата, к которому относится запись, вместе с сообщениями и запросами? Вернуть его нельзя."
                : "Удалить все записи этого запуска MCP? Вернуть их нельзя."))
            return;
        Try(() =>
        {
            if (isChat)
                _services.Chats.Delete(call.SessionId);
            _services.History.DeleteCalls(call.SessionId);
            _services.NotifyChanged();
        });
        Reload();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (!Ask("Удалить все диалоги чата и все записи о запросах ИИ, включая MCP? Вернуть их нельзя."))
            return;
        Try(() =>
        {
            foreach (var chat in _services.Chats.GetAll())
                _services.Chats.Delete(chat.Id);
            _services.History.ClearCalls();
            _services.NotifyChanged();
        });
        Reload();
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

/// <summary>Ошибки файлов ИИ для показа: свои тексты — как есть, сообщения библиотек — нет.</summary>
internal static class AiFiles
{
    public static bool IsExpected(Exception error) =>
        error is SqliteException or IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException;

    public static string Describe(Exception error) => error is InvalidOperationException or InvalidDataException ? error.Message
        : "Файл сейчас недоступен. Возможно, его держит другая программа.";
}
