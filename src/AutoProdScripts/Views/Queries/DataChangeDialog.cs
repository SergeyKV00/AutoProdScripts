using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Views.Queries;

/// <summary>Подтверждение перед изменением данных. Enter и Esc — отмена.</summary>
internal sealed class DataChangeDialog : Window
{
    public DataChangeDialog(DbConnectionProfile profile, IReadOnlyList<DataChange> changes, bool selection, bool rollback)
    {
        Title = rollback ? "Проверка изменений с откатом" : "Изменение данных";
        Width = 640;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 640;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "BgBrush");
        SetResourceReference(ForegroundProperty, "FgBrush");

        var database = profile.Database.Length > 0 ? profile.Database : "по умолчанию для логина";
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(Line($"Подключение: {profile.Name}", bold: true));
        header.Children.Add(Line($"Сервер: {ConnectionStringFactory.DataSource(profile)}"));
        header.Children.Add(Line($"База подключения: {database}"));
        header.Children.Add(Line(selection
            ? "Выполняется ТОЛЬКО ВЫДЕЛЕННЫЙ фрагмент; номера строк — внутри него."
            : "Выполняется весь скрипт."));

        var list = new StackPanel();
        foreach (var change in changes)
        {
            var text = $"Строка {change.Line}: {change.Operation} → {change.Table}"
                       + (change.Database is { } name ? $"  (база {name})" : string.Empty)
                       + (change.Warning is { } warning ? $"  — ВНИМАНИЕ: {warning}" : string.Empty);
            var line = Line(text, bold: change.Warning is not null);
            if (change.Warning is not null)
                line.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            list.Children.Add(line);
        }

        if (changes.Count == 0)
            list.Children.Add(Line("Изменяющих инструкций нет."));

        var footer = Line(rollback
            ? "Изменения будут ОТКАТАНЫ. Пока скрипт выполняется, изменяемые строки заблокированы для других; "
              + "номера IDENTITY расходуются и не возвращаются."
            : "Если весь скрипт выполнится без ошибок, изменения будут зафиксированы. Отменить их потом нельзя.");
        footer.Margin = new Thickness(0, 10, 0, 0);
        footer.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");

        var run = new Button { Content = rollback ? "Выполнить и откатить" : "Выполнить и зафиксировать", MinWidth = 200 };
        run.Click += (_, _) => DialogResult = true;
        var cancel = new Button
        {
            Content = "Отмена", IsCancel = true, IsDefault = true, Width = 100, Margin = new Thickness(8, 0, 0, 0)
        };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        buttons.Children.Add(run);
        buttons.Children.Add(cancel);

        var panel = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(header);
        panel.Children.Add(buttons);
        panel.Children.Add(footer);
        panel.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = panel;
        Loaded += (_, _) => cancel.Focus();
    }

    private static TextBlock Line(string text, bool bold = false) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 0),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
    };
}
