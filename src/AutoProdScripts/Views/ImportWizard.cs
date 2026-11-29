using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Models;
using AutoProdScripts.Views.Queries;
using Microsoft.Win32;

namespace AutoProdScripts.Views;

/// <summary>Что импорт изменил из того, что окно настроек держит в своих полях.</summary>
public sealed record ImportOutcome(CompletionAliases? Aliases, bool Templates);

/// <summary>Шаблоны в файле обмена. Получателей, ревьюверов, путей и входа здесь нет.</summary>
public sealed class SharedTemplates
{
    public List<LinkTemplateRule> Links { get; set; } = new();
    public AutoPrShared? AutoPr { get; set; }
}

public sealed class AutoPrShared
{
    public string BaseBranch { get; set; } = string.Empty;
    public string BranchNameTemplate { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string LinkCaption { get; set; } = string.Empty;
    public string TimeZoneId { get; set; } = string.Empty;
    public List<TelegramTimeTextRule> TimeTexts { get; set; } = new();
    public List<TelegramCustomTemplate> CustomTemplates { get; set; } = new();

    public static AutoPrShared From(AppSettings s) => new()
    {
        BaseBranch = s.AutoBaseBranch,
        BranchNameTemplate = s.AutoBranchNameTemplate,
        Message = s.TelegramMessageTemplate,
        LinkCaption = s.TelegramLinkCaption,
        TimeZoneId = s.TelegramTimeZoneId,
        TimeTexts = s.TelegramTimeTexts,
        CustomTemplates = s.TelegramCustomTemplates
    };

    public bool IsEmpty => BaseBranch.Length + BranchNameTemplate.Length + Message.Length == 0;
}

/// <summary>
/// Вкладка настроек «Мастер импорта»: один файл *.apsq для скриптов, подключений, регионов, алиасов и шаблонов.
/// Экспортируется сохранённое; импорт записывается сразу, без кнопки «Сохранить».
/// </summary>
public sealed class ImportWizard : UserControl
{
    private readonly StackPanel _export = new() { Margin = new Thickness(0, 0, 8, 0) };
    private readonly StackPanel _import = new() { Margin = new Thickness(0, 0, 8, 0) };
    private readonly List<Choice> _exportChoices = new();
    private readonly List<Choice> _importChoices = new();
    private readonly Dictionary<string, ComboBox> _scriptConnections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Button _exportButton;
    private readonly Button _importButton;
    private LibraryPackage? _package;

    /// <summary>false — импорт отменён (есть несохранённые правки в окне).</summary>
    public Func<bool> BeforeImport { get; set; } = () => true;

    /// <summary>Алиасы из вкладки «Автодополнение» вместе с несохранёнными правками.</summary>
    public Func<CompletionAliases> CollectAliases { get; set; } = () => App.CompletionAliases.Copy();

    public event Action<ImportOutcome>? Imported;

    private sealed record Choice(object Payload, CheckBox Box, ComboBox? Action)
    {
        public ImportAction Chosen => Box.IsChecked != true ? ImportAction.Skip
            : Action?.SelectedItem is ComboBoxItem { Tag: ImportAction action } ? action : ImportAction.Add;
    }

    private sealed record AutoPrChoice(AutoPrShared Value);

    public ImportWizard()
    {
        _exportButton = ActionButton("Экспортировать выбранное…", Export);
        _importButton = ActionButton("Импортировать выбранное", Import);
        var open = ActionButton("Открыть файл…", OpenFile);
        open.SetResourceReference(StyleProperty, "SecondaryButton");

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Экспорт", Content = Page(_export, _exportButton) });
        tabs.Items.Add(new TabItem { Header = "Импорт", Content = Page(_import, open, _importButton) });
        Content = tabs;

        Loaded += (_, _) =>
        {
            // Список перестраивается при показе: на других вкладках могли что-то сохранить.
            BuildExport();
            if (_package is null)
                ShowImportHint("Выберите файл *.apsq. Импорт применяется сразу.");
        };
    }

    // ---------- экспорт ----------

    private void BuildExport()
    {
        _export.Children.Clear();
        _exportChoices.Clear();
        _export.Children.Add(Muted("Экспортируется сохранённое. Логинов и паролей в файле не будет; адреса серверов и текст SQL — будут."));

        var connections = App.Connections.GetAll();
        var settings = App.Settings.Current;

        Section(_export, _exportChoices, "Скрипты и цепочки", App.Library.GetAll().Cast<LibraryItem>().Concat(App.Library.GetChains())
            .Select(item => (Payload: (object)item.Id, Title: ItemTitle(item))));
        Section(_export, _exportChoices, "Подключения (без логина и пароля)", connections
            .Select(p => ((object)SettingsExchange.Share(p), ConnectionTitle(SettingsExchange.Share(p)))));
        Section(_export, _exportChoices, "Регионы", App.Regions.GetAll()
            .Select(r => SettingsExchange.Share(r, connections))
            .Select(r => ((object)r, RegionTitle(r))));
        Section(_export, _exportChoices, "Алиасы и сокращения", App.CompletionAliases.Current.Tables
            .Select(t => ((object)t, $"{t.Table} → {t.Alias}"))
            .Concat(App.CompletionAliases.Current.Snippets.Select(s => ((object)s, "✂ " + s.Shortcut))));

        var templates = (settings.LinkTemplates ?? new()).Select(r => ((object)r, "Ссылка: " + r.Name)).ToList();
        if (AutoPrShared.From(settings) is { IsEmpty: false } autoPr)
            templates.Add((new AutoPrChoice(autoPr), "Auto PR и сообщение Telegram (без получателей и ревьюверов)"));
        Section(_export, _exportChoices, "Шаблоны репозитория", templates);

        _exportButton.IsEnabled = _exportChoices.Count > 0;
    }

    private void Export()
    {
        var chosen = _exportChoices.Where(c => c.Box.IsChecked == true).Select(c => c.Payload).ToList();
        if (chosen.Count == 0)
        {
            Info("Отметьте, что экспортировать.", "Экспорт");
            return;
        }

        var result = LibraryExchange.Export(App.Library, chosen.OfType<Guid>().ToList());
        var package = result.Package;
        package.Connections = NullIfEmpty(chosen.OfType<SharedConnection>().ToList());
        package.Regions = NullIfEmpty(chosen.OfType<SharedRegion>().ToList());
        var tables = chosen.OfType<TableAlias>().ToList();
        var snippets = chosen.OfType<SqlSnippet>().ToList();
        if (tables.Count + snippets.Count > 0)
            package.Completion = new CompletionAliases { Tables = tables, Snippets = snippets };
        var links = chosen.OfType<LinkTemplateRule>().ToList();
        var autoPr = chosen.OfType<AutoPrChoice>().FirstOrDefault()?.Value;
        if (links.Count > 0 || autoPr is not null)
            package.Templates = JsonSerializer.SerializeToElement(new SharedTemplates { Links = links, AutoPr = autoPr });

        if (result.Warnings.Count > 0 && MessageBox.Show(Owner, string.Join("\n\n", result.Warnings) + "\n\nПродолжить?",
                "Экспорт", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        var dialog = new SaveFileDialog
        {
            Filter = $"Обмен AutoProdScripts (*{LibraryPackage.Extension})|*{LibraryPackage.Extension}",
            FileName = $"autoprodscripts_{DateTime.Now:yyyyMMdd}{LibraryPackage.Extension}"
        };
        if (dialog.ShowDialog(Owner) != true)
            return;

        try
        {
            File.WriteAllText(dialog.FileName, LibraryExchange.Serialize(package), new UTF8Encoding(false));
            QueryLog.Action($"Мастер импорта: экспорт в файл {Path.GetFileName(dialog.FileName)}.");
            Info("Файл сохранён.", "Экспорт");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn("Не удалось сохранить файл: " + ex.Message, "Экспорт");
        }
    }

    // ---------- импорт ----------

    private void OpenFile()
    {
        var dialog = new OpenFileDialog
        {
            Filter = $"Обмен AutoProdScripts (*{LibraryPackage.Extension})|*{LibraryPackage.Extension}|Все файлы|*.*"
        };
        if (dialog.ShowDialog(Owner) != true)
            return;

        try
        {
            if (new FileInfo(dialog.FileName).Length > 20_000_000)
                throw new InvalidDataException("Файл слишком большой.");
            Show(LibraryExchange.Parse(File.ReadAllText(dialog.FileName)), Path.GetFileName(dialog.FileName));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Warn(ex.Message, "Импорт");
        }
    }

    /// <summary>Содержимое файла с отметками: своё без явного выбора не заменяется.</summary>
    private void Show(LibraryPackage package, string fileName)
    {
        ShowImportHint($"Файл: {fileName}. Отмеченное применится сразу.");
        _package = package;

        var library = LibraryExchange.Preview(package, App.Library);
        Section(_import, _importChoices, "Скрипты и цепочки", library.Select(candidate =>
        {
            var note = StateNote(candidate.State) + (candidate.Problem is null ? string.Empty : " · " + candidate.Problem);
            (ImportAction, string)[] actions = candidate.State switch
            {
                ImportState.New => [(ImportAction.Add, "Добавить")],
                ImportState.Identical => [(ImportAction.Copy, "Сделать копию")],
                _ => [(ImportAction.Copy, "Сделать копию"), (ImportAction.Update, "Обновить моё")]
            };
            return Row(candidate.Item.Id, $"{ItemTitle(candidate.Item)} — {note}", candidate.State != ImportState.Identical, actions);
        }));

        var mine = App.Connections.GetAll();
        Section(_import, _importChoices, "Подключения (логин и пароль введите после импорта)", (package.Connections ?? []).Select(c =>
        {
            var state = SettingsExchange.StateOf(c, mine);
            (ImportAction, string)[] actions = state switch
            {
                ImportState.New => [(ImportAction.Add, "Добавить")],
                ImportState.Identical => [(ImportAction.Copy, "Сделать копию")],
                _ => [(ImportAction.Copy, "Сделать копию"), (ImportAction.Update, "Обновить моё")]
            };
            return Row(c, $"{ConnectionTitle(c)} — {StateNote(state)}", state == ImportState.New, actions);
        }));

        var regions = App.Regions.GetAll();
        Section(_import, _importChoices, "Регионы", (package.Regions ?? []).Select(r =>
        {
            var local = regions.FirstOrDefault(x => string.Equals(x.Code, r.Code, StringComparison.OrdinalIgnoreCase));
            var state = local is null ? ImportState.New
                : local.Name == r.Name && string.Equals(local.ConnectionName, r.ConnectionName, StringComparison.OrdinalIgnoreCase)
                    ? ImportState.Identical
                    : ImportState.Different;
            return Row(r, $"{RegionTitle(r)} — {StateNote(state)}", state == ImportState.New);
        }));

        var aliases = App.CompletionAliases.Current;
        Section(_import, _importChoices, "Алиасы и сокращения",
            (package.Completion?.Tables ?? new()).Select(t =>
            {
                var local = aliases.Tables.FirstOrDefault(x => string.Equals(x.Table, t.Table, StringComparison.OrdinalIgnoreCase));
                var state = local is null ? ImportState.New : local.Alias == t.Alias ? ImportState.Identical : ImportState.Different;
                return Row(t, $"{t.Table} → {t.Alias} — {StateNote(state)}", state == ImportState.New);
            }).Concat((package.Completion?.Snippets ?? new()).Select(s =>
            {
                var local = aliases.Snippets.FirstOrDefault(x => string.Equals(x.Shortcut, s.Shortcut, StringComparison.OrdinalIgnoreCase));
                var state = local is null ? ImportState.New : local.Text == s.Text ? ImportState.Identical : ImportState.Different;
                // Текст сокращения вставится в редактор — показываем его целиком в подсказке.
                var row = Row(s, $"✂ {s.Shortcut} — {StateNote(state)}", state == ImportState.New);
                row.Box.ToolTip = s.Text;
                return row;
            })));

        AddTemplates(package);

        if (package.ConnectionNames() is { Count: > 0 } names)
        {
            _import.Children.Add(Header("Подключения скриптов"));
            foreach (var name in names)
            {
                var box = new ComboBox { MinWidth = 260 };
                box.Items.Add(new ComboBoxItem { Content = "По имени" });
                foreach (var profile in mine)
                    box.Items.Add(new ComboBoxItem { Content = ConnectionUi.Option(profile), Tag = new MappedConnection(profile.Id, profile.Name) });
                box.SelectedIndex = 0;
                _scriptConnections[name] = box;
                var line = new DockPanel { Margin = new Thickness(20, 0, 0, 6) };
                DockPanel.SetDock(box, Dock.Right);
                line.Children.Add(box);
                line.Children.Add(Text(name));
                _import.Children.Add(line);
            }
        }

        _importButton.IsEnabled = _importChoices.Count > 0;
        if (_importChoices.Count == 0)
            _import.Children.Add(Muted("В файле нечего импортировать."));
    }

    private void AddTemplates(LibraryPackage package)
    {
        if (ReadTemplates(package) is not { } templates)
            return;

        var settings = App.Settings.Current;
        var rows = templates.Links.Select(rule =>
        {
            var exists = settings.LinkTemplates?.Any(x => string.Equals(x.Name, rule.Name, StringComparison.OrdinalIgnoreCase)) == true;
            return Row(rule, $"Ссылка: {rule.Name} — {(exists ? "есть своя с этим названием" : "новое")}", !exists);
        }).ToList();
        if (templates.AutoPr is { IsEmpty: false } autoPr)
        {
            var empty = AutoPrShared.From(settings).IsEmpty;
            var row = Row(new AutoPrChoice(autoPr), "Auto PR и сообщение Telegram — " + (empty ? "новое" : "заменит ваши"), empty);
            row.Box.ToolTip = autoPr.BranchNameTemplate + "\n\n" + autoPr.Message;
            rows.Add(row);
        }

        Section(_import, _importChoices, "Шаблоны репозитория", rows);
    }

    private static SharedTemplates? ReadTemplates(LibraryPackage package)
    {
        if (package.Templates is not { } element)
            return null;

        try
        {
            var templates = element.Deserialize<SharedTemplates>();
            if (templates?.Links is null)
                return null;
            templates.Links = templates.Links
                .Where(r => r is { Name: not null, SampleUrl: not null, Format: not null, Markers: not null }
                            && r.Markers.All(m => m is { Text: not null, CaptureName: not null })
                            && LinkTemplateEngine.ValidateRule(r) is null)
                .ToList();
            if (templates.AutoPr is { } a && (a.BaseBranch is null || a.BranchNameTemplate is null || a.Message is null
                                              || a.LinkCaption is null || a.TimeZoneId is null
                                              || a.TimeTexts?.All(t => t is { From: not null, To: not null, Text: not null }) != true
                                              || a.CustomTemplates?.All(t => t is { Name: not null, Value: not null }) != true))
                templates.AutoPr = null;
            return templates;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private void Import()
    {
        if (_package is not { } package || !BeforeImport())
            return;

        var chosen = _importChoices.Where(c => c.Chosen != ImportAction.Skip).ToList();
        if (chosen.Count == 0)
        {
            Info("Отметьте, что импортировать.", "Импорт");
            return;
        }

        var report = new List<string>();
        var errors = new List<string>();
        CompletionAliases? aliases = null;
        var templatesChanged = false;
        try
        {
            // Сначала подключения: регионы и скрипты ссылаются на них по имени.
            var connections = SettingsExchange.ImportConnections(
                chosen.Where(c => c.Payload is SharedConnection).Select(c => ((SharedConnection)c.Payload, c.Chosen)),
                App.Connections);
            errors.AddRange(connections.Errors);
            if (connections.Added + connections.Updated > 0)
                report.Add($"Подключения: добавлено {connections.Added}, обновлено {connections.Updated}.");

            var regions = chosen.Select(c => c.Payload).OfType<SharedRegion>().ToList();
            if (regions.Count > 0)
            {
                SettingsExchange.ImportRegions(regions, App.Regions, App.Connections.GetAll(), connections.Names);
                report.Add($"Регионы: {regions.Count}.");
            }

            var actions = chosen.Where(c => c.Payload is Guid).ToDictionary(c => (Guid)c.Payload, c => c.Chosen);
            if (actions.Count > 0)
            {
                var result = LibraryExchange.Import(package, App.Library, actions, name => Map(name, connections.Names));
                report.Add($"Скрипты и цепочки: добавлено {result.Added}, обновлено {result.Updated}.");
                errors.AddRange(result.Errors);
            }

            var tables = chosen.Select(c => c.Payload).OfType<TableAlias>().ToList();
            var snippets = chosen.Select(c => c.Payload).OfType<SqlSnippet>().ToList();
            if (tables.Count + snippets.Count > 0)
            {
                var merged = SettingsExchange.Merge(CollectAliases(), tables, snippets);
                if (merged.Validate() is { } invalid)
                {
                    errors.Add("Алиасы не импортированы: " + invalid);
                }
                else
                {
                    App.CompletionAliases.Save(merged);
                    aliases = App.CompletionAliases.Copy();
                    report.Add($"Алиасы и сокращения: {tables.Count + snippets.Count}.");
                }
            }

            templatesChanged = ImportTemplates(chosen, report);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            errors.Add(ex.Message);
        }

        QueryLog.Action("Мастер импорта: импорт из файла выполнен.");
        Imported?.Invoke(new ImportOutcome(aliases, templatesChanged));
        _package = null;
        ShowImportHint("Импорт выполнен.\n" + string.Join('\n', report)
                       + (errors.Count == 0 ? string.Empty : "\n\nНе получилось:\n" + string.Join('\n', errors)));
        BuildExport();
    }

    private MappedConnection Map(string name, IReadOnlyDictionary<string, MappedConnection> imported)
    {
        if (_scriptConnections.TryGetValue(name, out var box) && box.SelectedItem is ComboBoxItem { Tag: MappedConnection chosen })
            return chosen;
        if (imported.TryGetValue(name, out var added))
            return added;
        var local = App.Connections.GetAll().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        return new MappedConnection(local?.Id, local?.Name ?? name);
    }

    private static bool ImportTemplates(List<Choice> chosen, List<string> report)
    {
        var links = chosen.Select(c => c.Payload).OfType<LinkTemplateRule>().ToList();
        var autoPr = chosen.Select(c => c.Payload).OfType<AutoPrChoice>().FirstOrDefault()?.Value;
        if (links.Count == 0 && autoPr is null)
            return false;

        var settings = App.Settings.Current;
        settings.LinkTemplates ??= new();
        foreach (var rule in links)
        {
            settings.LinkTemplates.RemoveAll(x => string.Equals(x.Name, rule.Name, StringComparison.OrdinalIgnoreCase));
            settings.LinkTemplates.Add(rule.Copy());
        }

        if (autoPr is not null)
        {
            settings.AutoBaseBranch = autoPr.BaseBranch;
            settings.AutoBranchNameTemplate = autoPr.BranchNameTemplate;
            settings.TelegramMessageTemplate = autoPr.Message;
            settings.TelegramLinkCaption = autoPr.LinkCaption;
            settings.TelegramTimeZoneId = autoPr.TimeZoneId;
            settings.TelegramTimeTexts = autoPr.TimeTexts;
            settings.TelegramCustomTemplates = autoPr.CustomTemplates;
        }

        App.Settings.Save(settings);
        report.Add("Шаблоны репозитория обновлены.");
        return true;
    }

    private void ShowImportHint(string text)
    {
        _import.Children.Clear();
        _importChoices.Clear();
        _scriptConnections.Clear();
        _importButton.IsEnabled = false;
        _import.Children.Add(Muted(text));
    }

    // ---------- элементы ----------

    /// <summary>Раздел: общая галочка и список под ней. Пустой раздел не показывается.</summary>
    private static void Section(StackPanel host, List<Choice> all, string title, IEnumerable<(object Payload, string Title)> items) =>
        Section(host, all, title, items.Select(i => Row(i.Payload, i.Title, isChecked: true)));

    private static void Section(StackPanel host, List<Choice> all, string title, IEnumerable<Choice> items)
    {
        var rows = items.ToList();
        if (rows.Count == 0)
            return;

        var list = new StackPanel { Margin = new Thickness(38, 4, 0, 4) };
        var head = new CheckBox { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        head.SetResourceReference(ForegroundProperty, "FgBrush");

        void Refresh()
        {
            var count = rows.Count(r => r.Box.IsChecked == true);
            head.IsChecked = count == 0 ? false : count == rows.Count ? true : null;
            head.Content = $"{title} — {count} из {rows.Count}";
        }

        head.Click += (_, _) =>
        {
            var value = head.IsChecked == true;
            foreach (var row in rows)
                row.Box.IsChecked = value;
            Refresh();
        };

        foreach (var row in rows)
        {
            row.Box.Click += (_, _) => Refresh();
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            if (row.Action is { } action)
            {
                DockPanel.SetDock(action, Dock.Right);
                line.Children.Add(action);
            }

            line.Children.Add(row.Box);
            list.Children.Add(line);
            all.Add(row);
        }

        Refresh();
        // Свой переключатель вместо Expander: у стандартного светлый значок, не по теме.
        list.Visibility = rows.Count <= 12 ? Visibility.Visible : Visibility.Collapsed;
        var arrow = Muted(string.Empty);
        arrow.Width = 18;
        arrow.VerticalAlignment = VerticalAlignment.Center;
        arrow.Background = System.Windows.Media.Brushes.Transparent;
        arrow.Cursor = System.Windows.Input.Cursors.Hand;
        arrow.Text = list.Visibility == Visibility.Visible ? "▾" : "▸";
        arrow.MouseLeftButtonUp += (_, _) =>
        {
            var open = list.Visibility != Visibility.Visible;
            list.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            arrow.Text = open ? "▾" : "▸";
        };

        var caption = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        caption.Children.Add(arrow);
        caption.Children.Add(head);
        host.Children.Add(caption);
        host.Children.Add(list);
    }

    private static Choice Row(object payload, string title, bool isChecked, (ImportAction Action, string Title)[]? actions = null)
    {
        // TextBlock, а не строка: «_» в именах таблиц не должен становиться клавишей доступа.
        var box = new CheckBox { Content = Text(title), IsChecked = isChecked, VerticalAlignment = VerticalAlignment.Center };
        ComboBox? combo = null;
        if (actions is not null)
        {
            combo = new ComboBox { MinWidth = 170, Margin = new Thickness(8, 0, 0, 0) };
            foreach (var (action, name) in actions)
                combo.Items.Add(new ComboBoxItem { Content = name, Tag = action });
            combo.SelectedIndex = 0;
        }

        return new Choice(payload, box, combo);
    }

    private static List<T>? NullIfEmpty<T>(List<T> list) => list.Count == 0 ? null : list;

    private static string ItemTitle(LibraryItem item) =>
        (item is LibraryChain ? "🔗 " : string.Empty) + (item.Group.Length > 0 ? $"{item.Group} / {item.Name}" : item.Name);

    private static string ConnectionTitle(SharedConnection c) =>
        $"{c.Name} ({c.Server}{(c.Port is { } port ? "," + port : string.Empty)}{(c.Database.Length > 0 ? " · " + c.Database : string.Empty)})";

    private static string RegionTitle(SharedRegion r) =>
        $"{r.Code}{(r.Name.Length > 0 ? " — " + r.Name : string.Empty)} · {r.ConnectionName}";

    private static string StateNote(ImportState state) => state switch
    {
        ImportState.New => "новое",
        ImportState.Identical => "уже есть, не отличается",
        _ => "отличается от вашего"
    };

    private static DockPanel Page(StackPanel body, params Button[] buttons)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var button in buttons)
            bar.Children.Add(button);
        var page = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(bar, Dock.Bottom);
        page.Children.Add(bar);
        page.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body });
        return page;
    }

    private static Button ActionButton(string title, Action action)
    {
        var button = new Button { Content = title, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 5, 14, 5) };
        button.Click += (_, _) => action();
        return button;
    }

    private static TextBlock Text(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.ForegroundProperty, "FgBrush");
        return block;
    }

    private static TextBlock Muted(string text)
    {
        var block = Text(text);
        block.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
        return block;
    }

    private static TextBlock Header(string text)
    {
        var block = Text(text);
        block.FontWeight = FontWeights.SemiBold;
        block.Margin = new Thickness(0, 14, 0, 6);
        return block;
    }

    private Window Owner => Window.GetWindow(this)!;

    private void Info(string text, string title) =>
        MessageBox.Show(Owner, text, title, MessageBoxButton.OK, MessageBoxImage.Information);

    private void Warn(string text, string title) =>
        MessageBox.Show(Owner, text, title, MessageBoxButton.OK, MessageBoxImage.Warning);
}
