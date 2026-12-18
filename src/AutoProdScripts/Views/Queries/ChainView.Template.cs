using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AutoProdScripts.Core.Chains;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Sql;
using AutoProdScripts.Editors;

namespace AutoProdScripts.Views.Queries;

/// <summary>Готовый текст шага «Формирование SQL» и подключение, откуда взяты данные. Содержит данные — не логировать.</summary>
/// <param name="ConnectionId">null — данные с разных подключений: выберет пользователь.</param>
internal sealed record FormedScript(string Title, string Sql, Guid? ConnectionId, string? Database);

/// <summary>
/// Шаг «Формирование SQL»: настройка плейсхолдеров и действия с готовым текстом. Сам текст здесь
/// не выполняется — его можно только посмотреть, скопировать или открыть в обычной вкладке.
/// </summary>
public partial class ChainView
{
    // Поля «Автоматически»: показывают найденный источник, он меняется вместе с другими шагами.
    private readonly List<(Guid Step, string Name, ComboBox Box)> _autoFields = new();

    /// <summary>Открыть готовый скрипт в новой обычной вкладке.</summary>
    internal event Action<FormedScript>? FormedScriptRequested;

    private void AddTemplateStep_Click(object sender, RoutedEventArgs e) =>
        AppendStep(new ChainStep { Kind = ChainStepKind.SqlTemplate, Inline = new LibraryScript() });

    private void AddTemplateFields(StackPanel panel, int index)
    {
        var step = _chain.Steps[index];
        panel.Children.Add(Caption("Готовит текст и ничего не выполняет. В шаблоне справа пишите {{Колонка}} или "
                                   + "{{@Параметр}} — без кавычек, они подставятся сами. Если данные из шага с несколькими "
                                   + "строками, команды повторятся для каждой строки."));

        var names = SqlTemplate.Parse(step.Inline!.Sql).Names;
        if (names.Count == 0)
        {
            panel.Children.Add(Caption("Плейсхолдеров пока нет."));
            return;
        }

        panel.Children.Add(Caption("Плейсхолдеры: откуда брать"));
        foreach (var name in names)
            panel.Children.Add(TemplateField(step, index, name));
    }

    private Grid TemplateField(ChainStep step, int index, string name)
    {
        ChainBinding? Binding() => step.Bindings.FirstOrDefault(b => string.Equals(b.Parameter, name, StringComparison.OrdinalIgnoreCase));

        var binding = Binding();
        var source = new ComboBox();
        source.Items.Add(new ComboBoxItem { Content = "Автоматически" });
        var common = new ComboBoxItem { Content = "Общий параметр", Tag = Guid.Empty };
        source.Items.Add(common);
        source.SelectedIndex = binding is null ? 0 : 1;
        foreach (var (previous, number) in QueryStepsBefore(index))
        {
            var item = new ComboBoxItem { Content = $"Колонка шага {number}", Tag = previous.Id };
            source.Items.Add(item);
            if (binding?.FromStep == previous.Id)
                source.SelectedItem = item;
        }

        if (binding?.FromStep is { } lost && source.SelectedItem == common)
        {
            var missing = new ComboBoxItem { Content = "Шаг недоступен", Tag = lost };
            source.Items.Add(missing);
            source.SelectedItem = missing;
        }

        var value = new ComboBox { IsEditable = true, IsTextSearchEnabled = false, Margin = new Thickness(6, 0, 0, 0) };
        var filling = false;

        void ShowValue()
        {
            filling = true;
            var current = Binding();
            value.IsEnabled = current is not null;
            value.ItemsSource = current is null ? null
                : current.FromStep is { } from ? ColumnsOf(from).Names.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : CommonNames();
            value.Text = current?.Source ?? string.Empty;
            value.ToolTip = current is null ? "Найдено автоматически" : "Параметр или колонка";
            filling = false;
        }

        ShowValue();
        _autoFields.Add((step.Id, name, value));

        source.SelectionChanged += (_, e) =>
        {
            e.Handled = true;
            var from = (source.SelectedItem as ComboBoxItem)?.Tag as Guid?;
            step.Bindings.RemoveAll(b => string.Equals(b.Parameter, name, StringComparison.OrdinalIgnoreCase));
            if (from is { } id)
            {
                var plain = name.TrimStart('@');
                step.Bindings.Add(new ChainBinding
                {
                    Parameter = name,
                    FromStep = id == Guid.Empty ? null : id,
                    Source = id == Guid.Empty ? "@" + plain.Replace(' ', '_') : plain
                });
            }

            ShowValue();
            RefreshParameters();
            UpdateStepHeader();
        };
        value.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) =>
        {
            if (filling || Binding() is not { } current)
                return;
            current.Source = value.Text.Trim();
            UpdateTitle();
        }));
        value.SelectionChanged += (_, e) =>
        {
            e.Handled = true;
            if (!filling && value.SelectedItem is string chosen && Binding() is { } current)
            {
                current.Source = chosen;
                RefreshParameters();
            }
        };
        value.LostKeyboardFocus += (_, _) =>
        {
            if (!value.IsKeyboardFocusWithin && Binding() is not null)
                RefreshParameters();
        };

        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        var label = Text($"{{{{{name}}}}}", "FgBrush");
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(source, 1);
        Grid.SetColumn(value, 2);
        row.Children.Add(label);
        row.Children.Add(source);
        row.Children.Add(value);
        return row;
    }

    /// <summary>Показывает, какой источник нашёлся для плейсхолдеров без выбранного.</summary>
    private void ShowAutoFields(ChainPlan plan)
    {
        foreach (var (id, name, box) in _autoFields.Where(f => !f.Box.IsEnabled))
        {
            var field = plan.Steps.FirstOrDefault(s => s.Step.Id == id)?.Template?.Fields
                .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
            box.Text = field is null ? "не найдено" : field.FromStep is { } from ? $"шаг {from + 1}: {field.Source}" : field.Source;
        }
    }

    private IEnumerable<(ChainStep Step, int Number)> QueryStepsBefore(int index) =>
        _chain.Steps.Take(index).Select((s, i) => (s, i + 1)).Where(x => !x.s.IsTemplate);

    private StepColumns ColumnsOf(Guid stepId) =>
        _chain.Steps.FirstOrDefault(s => s.Id == stepId) is { } step && (step.Inline ?? FindScript(step.ScriptId)) is { } script
            ? StepColumns.Of(script.Sql)
            : StepColumns.Unknown;

    private List<string> CommonNames() =>
        Plan().CommonParameters.Select(p => p.Name).Where(n => !ConditionalFragments.IsSwitch(n)).ToList();

    // ───── Редактор шаблона ─────

    /// <summary>Проверка под редактором. Ошибки подчёркиваются на тех же местах: длина плейсхолдера сохраняется.</summary>
    private void CheckTemplate(ChainStep step)
    {
        var template = SqlTemplate.Parse(StepEditor.Text);
        var repeated = Plan().Steps.FirstOrDefault(s => s.Step.Id == step.Id)?.Template?.Fields.Any(f => f.FromStep is not null) == true;
        var errors = template.Check(repeated);
        _stepErrors?.Show(errors.Count > 0 ? template.Sample() : string.Empty);
        if (errors.Count > 0)
        {
            SetStepCheck("✖ " + string.Join(Environment.NewLine, errors.Take(3)), "DangerBrush");
            return;
        }

        var undeclared = ReadOnlyValidator.Analyze(template.Sample(), SqlAccess.DataChanges).Parameters;
        if (undeclared.Count > 0)
            SetStepCheck($"⚠ Без DECLARE: {string.Join(", ", undeclared)}. Чтобы подставить значение, напишите {{{{{undeclared[0]}}}}}.", "WarnBrush");
        else
            SetStepCheck("✔ Шаблон в порядке. При запуске цепочки получится текст, на сервере он не выполняется.", "SuccessBrush");
    }

    private void InsertField_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedStep is not { IsTemplate: true } step)
            return;

        var menu = new ContextMenu { PlacementTarget = InsertFieldButton, Placement = PlacementMode.Bottom };
        void Title(string text) => menu.Items.Add(new MenuItem { Header = text, IsEnabled = false });
        // Подчёркивание в имени — не клавиша быстрого доступа.
        MenuItem Item(string text, Action action)
        {
            var item = new MenuItem { Header = new TextBlock { Text = text } };
            item.Click += (_, _) => action();
            return item;
        }

        foreach (var (previous, number) in QueryStepsBefore(_chain.Steps.IndexOf(step)))
        {
            var columns = ColumnsOf(previous.Id);
            Title(columns.IsComplete ? $"Колонки шага {number}" : $"Колонки шага {number} (видны не все — впишите {{{{Имя}}}} сами)");
            foreach (var column in columns.Names.Distinct(StringComparer.OrdinalIgnoreCase))
                menu.Items.Add(Item(column, () => InsertColumn(step, previous, number, column)));
        }

        var common = CommonNames();
        if (common.Count > 0)
            Title("Общие параметры");
        foreach (var name in common)
            menu.Items.Add(Item(name, () => InsertField(name)));
        if (menu.Items.Count > 0)
            menu.Items.Add(new Separator());
        menu.Items.Add(Item("Новый общий параметр {{@Параметр}}", () => InsertField("@Параметр")));
        menu.IsOpen = true;
    }

    private void InsertColumn(ChainStep step, ChainStep source, int number, string column)
    {
        var name = string.Concat(column.Select(c => char.IsLetterOrDigit(c) || c is '_' or ' ' ? c : '_')).Trim();
        bool Taken(string candidate)
        {
            var binding = step.Bindings.FirstOrDefault(b => string.Equals(b.Parameter, candidate, StringComparison.OrdinalIgnoreCase));
            return binding is not null
                ? binding.FromStep != source.Id || !string.Equals(binding.Source, column, StringComparison.OrdinalIgnoreCase)
                : SqlTemplate.Parse(StepEditor.Text).Names.Contains(candidate, StringComparer.OrdinalIgnoreCase);
        }

        // Такое имя уже берётся из другого места — своё не меняем.
        if (Taken(name))
            name += "_" + number;
        if (!Taken(name) && step.Bindings.All(b => !string.Equals(b.Parameter, name, StringComparison.OrdinalIgnoreCase)))
            step.Bindings.Add(new ChainBinding { Parameter = name, FromStep = source.Id, Source = column });
        InsertField(name);
    }

    private void InsertField(string name)
    {
        var document = StepEditor.Document;
        var start = StepEditor.SelectionStart;
        var end = start + StepEditor.SelectionLength;
        bool Word(int offset) => offset >= 0 && offset < document.TextLength
                                 && (char.IsLetterOrDigit(document.GetCharAt(offset)) || document.GetCharAt(offset) is '_' or '}' or '{');
        var text = (Word(start - 1) ? " " : string.Empty) + $"{{{{{name}}}}}" + (Word(end) ? " " : string.Empty);
        document.Replace(start, end - start, text);
        StepEditor.CaretOffset = start + text.Length;
        StepEditor.Focus();
    }

    // ───── Готовый скрипт ─────

    /// <summary>Кнопки под строкой выполненного шага «Формирование SQL».</summary>
    private FrameworkElement ScriptActions(FormedScript script)
    {
        var panel = new WrapPanel { Margin = new Thickness(18, 2, 0, 6) };
        void Add(string text, string tip, string style, Action action)
        {
            var button = new Button { Content = text, ToolTip = tip, Margin = new Thickness(0, 0, 8, 0) };
            button.SetResourceReference(StyleProperty, style);
            button.Click += (_, _) => action();
            panel.Children.Add(button);
        }

        Add("Просмотр", "Посмотреть готовый скрипт", "SecondaryButton", () =>
            new FormedScriptWindow(script, () => FormedScriptRequested?.Invoke(script)) { Owner = OwnerWindow }.ShowDialog());
        Add("Копировать", "Скопировать готовый скрипт в буфер обмена", "SecondaryButton", () => CopyScript(script));
        Add("Открыть в редакторе", "Новая вкладка с готовым скриптом. Он не выполняется, пока вы сами его не запустите",
            "SecondaryButton", () => FormedScriptRequested?.Invoke(script));
        return panel;
    }

    private void CopyScript(FormedScript script)
    {
        try
        {
            Clipboard.SetText(script.Sql);
            Results.Summary = "Готовый скрипт скопирован.";
        }
        catch (ExternalException)
        {
            Results.Summary = "Буфер обмена занят другой программой, попробуйте ещё раз.";
        }
    }

    /// <summary>
    /// Скрипт откроется на подключении, откуда взяты данные. Если их несколько — без подключения:
    /// чужую базу молча не подставляем.
    /// </summary>
    private static FormedScript Formed(ChainPlan plan, ChainStepResult result, IReadOnlyList<ChainStepResult> results, ChainRunTarget?[] targets)
    {
        var sources = plan.Steps[result.Index].Template!.Fields.Select(f => f.FromStep).OfType<int>().Distinct().ToList();
        if (sources.Count == 0)
            sources = Enumerable.Range(0, result.Index).Where(i => targets[i] is not null).TakeLast(1).ToList();
        var places = sources
            // «USE» в скрипте шага сменил базу: данные уже из неё.
            .Select(i => targets[i] is { } target ? target with { Database = results[i].Result?.Database ?? target.Database } : null)
            .Distinct()
            .ToList();
        var place = places.Count == 1 ? places[0] : null;
        return new FormedScript(result.Title, result.Script!, place?.ConnectionId, place?.Database);
    }

    private sealed record ChainRunTarget(Guid ConnectionId, string Database);
}
