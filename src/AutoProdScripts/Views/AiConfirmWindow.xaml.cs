using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Themes;

namespace AutoProdScripts.Views;

/// <summary>Вопрос пользователю: выполнить ли запрос ИИ. Закрытие окна и молчание означают отказ.</summary>
public partial class AiConfirmWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly long _deadline;

    public AiConfirmWindow(AiConfirmRequest request)
    {
        InitializeComponent();
        TargetText.Text = $"Подключение: {Visible(request.Connection)}\nБаза: {Visible(request.Database)}";
        SqlBox.FontSize = 13;
        SqlBox.SyntaxHighlighting = SqlHighlightingLoader.GetDefinition();
        SqlBox.Text = Visible(request.Sql);

        if (request.Parameters.Count > 0)
        {
            ParametersPanel.Visibility = Visibility.Visible;
            ParametersBox.Text = string.Join('\n', request.Parameters.Select(p =>
                $"{Visible(p.Name)}  {Visible(p.Type)} = {(p.Value is null ? "NULL" : $"«{Visible(p.Value)}»")}"));
        }

        if (request.ProtectedColumns.Count > 0)
        {
            ColumnsPanel.Visibility = Visibility.Visible;
            ColumnsBox.Text = string.Join('\n', request.ProtectedColumns.Select(Visible));
        }

        if (request.EqualityColumn is { } column)
        {
            EqualityPanel.Visibility = Visibility.Visible;
            EqualityText.Text = $"Поиск по точному значению личной колонки {Visible(column)}. "
                                + "Значение из параметра уже известно агенту: по ответу он свяжет его с найденной записью, "
                                + "даже если сама колонка скрыта.";
        }

        _deadline = Environment.TickCount64 + request.TimeoutSeconds * 1000L;
        _timer.Tick += (_, _) => ShowCountdown();
        ShowCountdown();
        Loaded += (_, _) =>
        {
            _timer.Start();
            DenyButton.Focus();
        };
        Closed += (_, _) => _timer.Stop();
    }

    public AiConfirmAnswer Answer { get; private set; } = AiConfirmAnswer.Denied;

    private void ShowCountdown()
    {
        var left = (_deadline - Environment.TickCount64 + 999) / 1000;
        if (left <= 0)
        {
            _timer.Stop();
            Answer = AiConfirmAnswer.TimedOut;
            Close();
            return;
        }

        CountdownText.Text = $"Без ответа запрос отклонится через {left / 60}:{left % 60:00}";
    }

    private void Allow_Click(object sender, RoutedEventArgs e)
    {
        Answer = AiConfirmAnswer.Allowed;
        Close();
    }

    private void Deny_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Невидимые знаки и смена направления письма показываются кодом: иначе на экране был бы не тот текст, что выполнится.
    /// </summary>
    private static string Visible(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var isHidden = Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse;
            if (isHidden && rune.Value is not ('\n' or '\r' or '\t'))
                result.Append($"‹U+{rune.Value:X4}›");
            else
                result.Append(rune.ToString());
        }

        return result.ToString();
    }
}
