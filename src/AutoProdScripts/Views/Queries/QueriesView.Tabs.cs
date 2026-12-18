using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Workspace;
using Path = System.Windows.Shapes.Path;

namespace AutoProdScripts.Views.Queries;

/// <summary>
/// Открытые вкладки: полоса над редактором, список «Открытые» в Explorer и восстановление после перезапуска.
/// </summary>
public partial class QueriesView
{
    private const string NewScriptName = "Новый скрипт";

    private readonly List<QueryDocument> _documents = new();
    private readonly DispatcherTimer _sessionTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private QueryDocument? _active;

    /// <summary>Редакторы открытых цепочек — по одному на вкладку.</summary>
    private IEnumerable<ChainView> OpenChains => _documents.Select(d => d.Chain).OfType<ChainView>();

    /// <summary>Идёт переключение вкладки: изменения элементов не относятся к пользователю.</summary>
    private bool _switching;

    private bool _restoring;
    private bool _sessionWarned;

    private void InitializeSession() =>
        _sessionTimer.Tick += (_, _) => SaveSession();

    private bool InChain => _active?.IsChain == true;

    private void ShowArea(QueryDocument doc)
    {
        var chain = doc.IsChain;
        ChainHost.Content = doc.Chain;
        ChainHost.Visibility = chain ? Visibility.Visible : Visibility.Collapsed;
        ScriptArea.Visibility = chain ? Visibility.Collapsed : Visibility.Visible;
        // Строки файла и запуска общие: у цепочки в них её кнопки, у скрипта — свои.
        ChainFileHost.Content = doc.Chain?.FileBar;
        ChainRunHost.Content = doc.Chain?.RunBar;
        ChainFileHost.Visibility = ChainRunHost.Visibility = chain ? Visibility.Visible : Visibility.Collapsed;
        ScriptFileBar.Visibility = ScriptRunBar.Visibility = chain ? Visibility.Collapsed : Visibility.Visible;
    }

    private string TitleOf(QueryDocument doc)
    {
        if (doc.Chain is { } chain)
            return chain.DisplayName;
        return doc.Saved?.Name ?? (doc.DraftName.Length > 0 ? doc.DraftName : NewScriptName);
    }

    private static bool IsModified(QueryDocument doc) => doc.Chain?.IsModified ?? doc.IsModified;

    /// <summary>Выполняется запрос вкладки или её цепочка.</summary>
    private static bool IsBusy(QueryDocument doc) => doc.IsRunning || doc.Chain?.IsBusy == true;

    /// <summary>Подпись под названием в «Открытых»: куда смотрит вкладка.</summary>
    private static string HintOf(QueryDocument doc)
    {
        if (doc.IsChain)
            return "цепочка";
        var target = doc.Regional
            ? RegionTargets.Title + (doc.RegionDatabase.Length > 0 ? " · " + doc.RegionDatabase : string.Empty)
            : App.Connections.GetAll().FirstOrDefault(p => p.Id == doc.ConnectionId)?.Name is { } name
                ? name + (doc.Database.Length > 0 ? " · " + doc.Database : string.Empty)
                : "без подключения";
        return doc.Saved is null ? "не в библиотеке · " + target : target;
    }

    // ---------- создание и открытие ----------

    /// <summary>
    /// Новая вкладка встаёт справа от всех (закреплённая — в конец закреплённых, временная — в начало,
    /// сразу после закреплённых). При восстановлении порядок берётся из сохранённого.
    /// </summary>
    private QueryDocument AddDocument(QueryDocument doc)
    {
        _documents.Insert(AllowedIndex(doc, doc.Preview && !_restoring ? 0 : _documents.Count), doc);
        CreateChrome(doc);
        UpdateOpenEditorsTitle();
        return doc;
    }

    private int AllowedIndex(QueryDocument doc, int wanted) =>
        TabOrder.Clamp(_documents.Where(d => d != doc).Select(d => d.Pinned).ToList(), doc.Pinned, wanted);

    /// <summary>Переставить вкладку; wanted — позиция среди остальных вкладок.</summary>
    private void MoveDocument(QueryDocument doc, int wanted)
    {
        var index = AllowedIndex(doc, wanted);
        if (index == _documents.IndexOf(doc))
            return;
        _documents.Remove(doc);
        _documents.Insert(index, doc);
        TabStrip.Children.Remove(doc.Tab);
        TabStrip.Children.Insert(index, doc.Tab!);
        OpenList.Children.Remove(doc.ExplorerRow);
        OpenList.Children.Insert(index, doc.ExplorerRow!);
        ScheduleSessionSave();
    }

    /// <summary>Закреплённая встаёт в конец закреплённых, открепленная — первой среди обычных.</summary>
    private void SetPinned(QueryDocument doc, bool pinned)
    {
        if (!_documents.Contains(doc) || doc.Pinned == pinned)
            return;
        Keep(doc);
        doc.Pinned = pinned;
        MoveDocument(doc, _documents.Count(d => d != doc && d.Pinned));
        RefreshChrome(doc);
        ScheduleSessionSave();
        QueryLog.Action($"Вкладка {(pinned ? "закреплена" : "откреплена")}: «{TitleOf(doc)}».");
    }

    /// <summary>Подключение новой вкладки — как у активной: так было до появления вкладок.</summary>
    private void InheritConnection(QueryDocument doc)
    {
        var from = _active is { IsChain: false } ? _active : _documents.LastOrDefault(d => !d.IsChain && d != doc);
        if (from is null)
            return;
        doc.ConnectionId = from.ConnectionId;
        doc.Regional = from.Regional;
        doc.RegionDatabase = from.RegionDatabase;
        doc.RegionCodes = from.RegionCodes.ToList();
        doc.Database = from.Database;
    }

    private QueryDocument CreateDraft(string sql, string name, bool formed = false)
    {
        var doc = new QueryDocument { DraftText = sql, DraftName = name.Length > 0 ? name : UniqueDraftName(), Formed = formed };
        SetText(doc, sql);
        InheritConnection(doc);
        return AddDocument(doc);
    }

    private string UniqueDraftName()
    {
        var name = NewScriptName;
        for (var i = 2; _documents.Any(d => !d.IsChain && string.Equals(TitleOf(d), name, StringComparison.CurrentCultureIgnoreCase)); i++)
            name = $"{NewScriptName} {i}";
        return name;
    }

    private static void SetText(QueryDocument doc, string sql)
    {
        doc.Document.Text = sql;
        // Иначе Ctrl+Z вернул бы прежний текст.
        doc.Document.UndoStack.ClearAll();
        doc.CaretOffset = 0;
    }

    private static void UseScriptConnection(QueryDocument doc, LibraryScript script)
    {
        doc.Database = string.Empty;
        if (script.RegionDatabase.Length > 0)
        {
            doc.Regional = true;
            doc.RegionDatabase = script.RegionDatabase;
            return;
        }

        // Если подключения нет, не подставляем чужое: запрос ушёл бы не в ту базу.
        doc.Regional = false;
        doc.ConnectionId = ScriptConnection.Resolve(script, App.Connections.GetAll())?.Id;
    }

    /// <returns>false — пользователь остался в цепочке.</returns>
    private bool NewScript()
    {
        ActivateDocument(CreateDraft(string.Empty, string.Empty));
        return true;
    }

    private void New_Click(object sender, RoutedEventArgs e) => NewScript();

    /// <summary>Новая пустая вкладка (Ctrl+N).</summary>
    public void NewTab() => NewScript();

    private void OpenItem(Guid id)
    {
        if (App.Library.FindChain(id) is { } chain)
            OpenChain(chain);
        else
            OpenScript(id);
    }

    /// <summary>Уже открытый скрипт не открывается второй раз — активируется его вкладка.</summary>
    private void OpenScript(Guid id)
    {
        if (_documents.FirstOrDefault(d => d.ScriptId == id) is { } open)
        {
            Keep(open);
            ActivateDocument(open);
            return;
        }

        if (App.Library.Find(id) is not { } script)
        {
            SelectInLibrary();
            return;
        }

        var doc = CreateScriptDocument(script);
        AddDocument(doc);
        ShowOpened(doc, script);
    }

    /// <summary>
    /// Готовый скрипт цепочки — в новой обычной вкладке: дальше правка и запуск по общим правилам.
    /// Сам он не запускается.
    /// </summary>
    private void OpenFormedScript(FormedScript script)
    {
        var doc = CreateDraft(script.Sql, script.Title, formed: true);
        // Подключение — то, откуда данные; неизвестно — без него, а не «как у соседней вкладки».
        doc.Regional = false;
        doc.ConnectionId = null;
        doc.Database = string.Empty;
        if (script.ConnectionId is { } id && App.Connections.GetAll().Any(p => p.Id == id))
            SetConnection(doc, id, script.Database);
        ActivateDocument(doc);
        doc.Results.Summary = (doc.ConnectionId is null ? "Выберите подключение. " : string.Empty)
                              + "Скрипт не выполнялся: проверьте его. После перезапуска вкладка не восстановится — нужный скрипт сохраните.";
    }

    private static QueryDocument CreateScriptDocument(LibraryScript script, bool preview = false)
    {
        var doc = new QueryDocument { Saved = script, Preview = preview };
        SetText(doc, script.Sql);
        UseScriptConnection(doc, script);
        return doc;
    }

    private void ShowOpened(QueryDocument doc, LibraryScript script)
    {
        ActivateDocument(doc);
        if (!doc.Regional && doc.ConnectionId is null && script.ConnectionName.Length > 0)
            doc.Results.Summary = $"Подключения «{script.ConnectionName}» на этом ПК нет. Выберите другое.";
    }

    // ---------- временная вкладка ----------

    /// <summary>
    /// Одиночный щелчок в библиотеке: скрипт или цепочка открываются во временной вкладке в начале списка,
    /// вместо прежней временной. Уже открытое только активируется.
    /// </summary>
    private void PreviewItem(Guid id)
    {
        if (_documents.FirstOrDefault(d => d.ScriptId == id || d.Chain?.ChainId == id) is { } open)
        {
            ActivateDocument(open);
            return;
        }

        var chain = App.Library.FindChain(id);
        var script = chain is null ? App.Library.Find(id) : null;
        if (chain is null && script is null)
        {
            SelectInLibrary();
            return;
        }

        var old = _documents.FirstOrDefault(d => d.Preview);
        // Свою работу не выбрасываем: такая вкладка остаётся обычной.
        if (old is not null && (IsModified(old) || IsBusy(old)))
        {
            Keep(old);
            old = null;
        }

        if (old is not null)
            RemoveDocument(old);

        if (chain is not null)
        {
            ActivateDocument(CreateChainDocument(chain, preview: true));
            return;
        }

        var doc = CreateScriptDocument(script!, preview: true);
        AddDocument(doc);
        ShowOpened(doc, script!);
    }

    /// <summary>Временная вкладка становится обычной и остаётся на своём месте.</summary>
    private void Keep(QueryDocument doc)
    {
        if (!doc.Preview)
            return;
        doc.Preview = false;
        RefreshChrome(doc);
        ScheduleSessionSave();
    }

    /// <summary>Уже открытая цепочка не открывается второй раз — активируется её вкладка.</summary>
    private void OpenChain(LibraryChain chain)
    {
        if (_documents.FirstOrDefault(d => d.Chain?.ChainId == chain.Id) is { } open)
        {
            Keep(open);
            ActivateDocument(open);
            return;
        }

        ActivateDocument(CreateChainDocument(chain));
    }

    private void NewChain() => ActivateDocument(CreateChainDocument(new LibraryChain()));

    /// <summary>Вкладка цепочки со своим редактором: у каждой свои шаги, параметры, результаты и запуск.</summary>
    private QueryDocument CreateChainDocument(LibraryChain chain, bool pinned = false, bool preview = false)
    {
        var view = new ChainView();
        view.Open(chain);
        view.NewScriptRequested += () => NewScript();
        view.LinkOpenRequested += OpenScript;
        view.FormedScriptRequested += OpenFormedScript;
        var doc = new QueryDocument(view) { Pinned = pinned, Preview = preview };
        view.BusyChanged += busy =>
        {
            // Запущенную цепочку (и её результаты) следующий щелчок не заменяет.
            if (busy)
                Keep(doc);
            RefreshChrome();
        };
        view.TitleChanged += RefreshChrome;
        return AddDocument(doc);
    }

    // ---------- переключение ----------

    private void ActivateDocument(QueryDocument doc)
    {
        if (_active is { IsChain: false } previous && previous != doc)
            previous.CaretOffset = Editor.CaretOffset;
        var changed = _active != doc;
        _active = doc;
        ShowArea(doc);

        if (!doc.IsChain)
        {
            _switching = true;
            try
            {
                Editor.Document = doc.Document;
                Editor.CaretOffset = Math.Min(doc.CaretOffset, doc.Document.TextLength);
                ResultsHost.Content = doc.Results;
            }
            finally
            {
                _switching = false;
            }

            ShowConnection(doc);
            ShowBusy(doc.IsRunning);
            CheckScript();
            RefreshLinks();
        }

        SelectInLibrary();
        // Дерево подключений показывает контекст вкладки, но саму вкладку не меняет.
        Explorer.SetActiveConnection(doc.IsChain || doc.Regional ? null : doc.ConnectionId, doc.IsChain ? null : EffectiveDatabase(doc));
        RefreshChrome();
        ScheduleSessionSave();
        if (changed)
        {
            QueryLog.Action($"Вкладка: «{TitleOf(doc)}».");
            // После разметки: только что добавленная вкладка ещё не имеет места в полосе.
            Dispatcher.BeginInvoke(() =>
            {
                doc.Tab?.BringIntoView();
                doc.ExplorerRow?.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
        if (!doc.IsChain && IsLoaded)
            Dispatcher.BeginInvoke(() => Editor.Focus(), DispatcherPriority.Input);
    }

    /// <summary>Выделение в библиотеке показывает то, что открыто в активной вкладке.</summary>
    private void SelectInLibrary() =>
        Library.Select(_active is null ? null : _active.Chain is { } chain ? chain.ChainId : _active.ScriptId);

    /// <summary>Следующая/предыдущая вкладка (Ctrl+Tab / Ctrl+Shift+Tab).</summary>
    public void CycleTab(bool back)
    {
        if (_active is null || _documents.Count < 2)
            return;
        var index = _documents.IndexOf(_active) + (back ? -1 : 1);
        ActivateDocument(_documents[(index + _documents.Count) % _documents.Count]);
    }

    // ---------- закрытие ----------

    /// <summary>Закрыть активную вкладку (Ctrl+W).</summary>
    public void CloseActiveTab()
    {
        if (_active is not null)
            CloseDocument(_active);
    }

    /// <returns>false — вкладка осталась открытой.</returns>
    private bool CloseDocument(QueryDocument doc)
    {
        if (doc.Chain is { IsBusy: true })
        {
            ActivateDocument(doc);
            MessageBox.Show(Window.GetWindow(this), "Цепочка выполняется. Сначала остановите её.", "Запросы",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (doc.IsRunning)
        {
            ActivateDocument(doc);
            var stop = MessageBox.Show(Window.GetWindow(this), $"В «{TitleOf(doc)}» выполняется запрос. Отменить его и закрыть вкладку?",
                "Запросы", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (stop != MessageBoxResult.Yes)
                return false;
            doc.Running?.Cancel();
        }

        if (IsModified(doc))
        {
            ActivateDocument(doc);
            if (!AskSave(doc, "Закрыть вкладку"))
                return false;
        }

        QueryLog.Action($"Вкладка закрыта: «{TitleOf(doc)}».");
        var index = _documents.IndexOf(doc);
        RemoveDocument(doc);

        if (_active == doc)
        {
            // Пустым раздел не оставляем: всегда есть куда писать. Подключение берём у закрытой вкладки.
            var next = _documents.Count == 0
                ? CreateDraft(string.Empty, string.Empty)
                : _documents[Math.Clamp(index - 1, 0, _documents.Count - 1)];
            _active = null;
            ActivateDocument(next);
        }
        else
        {
            RefreshChrome();
            ScheduleSessionSave();
        }

        return true;
    }

    /// <summary>Убирает вкладку с экрана без вопросов; какую показать вместо неё — решает вызывающий.</summary>
    private void RemoveDocument(QueryDocument doc)
    {
        _documents.Remove(doc);
        TabStrip.Children.Remove(doc.Tab);
        OpenList.Children.Remove(doc.ExplorerRow);
        UpdateOpenEditorsTitle();
        foreach (var row in doc.Rows.Values)
            ParametersHost.Children.Remove(row.Element);
    }

    private void CloseDocuments(IEnumerable<QueryDocument> docs)
    {
        foreach (var doc in docs.ToList())
        {
            if (_documents.Contains(doc) && !CloseDocument(doc))
                return;
        }
    }

    /// <summary>Сохранить изменения перед действием. Активной должна быть эта вкладка.</summary>
    /// <returns>false — действие отменено.</returns>
    private bool AskSave(QueryDocument doc, string action)
    {
        var what = doc.IsChain ? "цепочки" : "скрипта";
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"{action}: сохранить изменения {what} «{TitleOf(doc)}» в библиотеке?", "Запросы",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return answer switch
        {
            MessageBoxResult.Yes => SaveScript(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    // ---------- вкладки и строки «Открытых» ----------

    private void CreateChrome(QueryDocument doc)
    {
        // Вкладка над редактором.
        var tabDirty = Mark("●", 9, "FgInfoBrush", new Thickness(0, 0, 6, 0));
        var tabTitle = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis };
        var tabRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        tabRow.Children.Add(tabDirty);
        tabRow.Children.Add(tabTitle);
        var tabClose = CloseMark(doc);
        var tabPin = PinMark(doc);
        tabRow.Children.Add(tabPin);
        tabRow.Children.Add(tabClose);
        var tab = new Border
        {
            Child = tabRow,
            Height = 32,
            Padding = new Thickness(10, 0, 6, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0, 0, 1, 2),
            SnapsToDevicePixels = true,
            ContextMenu = TabMenu(doc)
        };
        Clickable(tab, doc);
        TabStrip.Children.Insert(_documents.IndexOf(doc), tab);

        // Строка в «Открытых».
        var rowDirty = Mark("●", 9, "FgInfoBrush", new Thickness(0, 0, 6, 0));
        var rowTitle = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var rowHint = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11 };
        rowHint.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
        var titleLine = new DockPanel();
        DockPanel.SetDock(rowDirty, Dock.Left);
        titleLine.Children.Add(rowDirty);
        titleLine.Children.Add(rowTitle);
        var text = new StackPanel();
        text.Children.Add(titleLine);
        text.Children.Add(rowHint);
        var close = CloseMark(doc);
        var pin = PinMark(doc);
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(pin, Dock.Right);
        var line = new DockPanel();
        line.Children.Add(close);
        line.Children.Add(pin);
        line.Children.Add(text);
        var row = new Border
        {
            Child = line,
            Padding = new Thickness(6, 3, 4, 3),
            Margin = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ContextMenu = TabMenu(doc)
        };
        Clickable(row, doc);
        OpenList.Children.Insert(_documents.IndexOf(doc), row);

        doc.Tab = tab;
        doc.TabTitle = tabTitle;
        doc.TabDirty = tabDirty;
        doc.ExplorerRow = row;
        doc.ExplorerTitle = rowTitle;
        doc.ExplorerDirty = rowDirty;
        doc.ExplorerHint = rowHint;
        doc.TabClose = tabClose;
        doc.TabPin = tabPin;
        doc.ExplorerClose = close;
        doc.ExplorerPin = pin;
        Draggable(tab, doc, horizontal: true);
        Draggable(row, doc, horizontal: false);
    }

    // Перетаскивание: порядок меняется сразу, пока вкладку ведут над соседними.
    private const string TabDragFormat = "AutoProdScripts.QueryTab";
    private QueryDocument? _dragged;

    private void Draggable(Border element, QueryDocument doc, bool horizontal)
    {
        Point? pressed = null;
        element.AllowDrop = true;
        element.PreviewMouseLeftButtonDown += (_, e) => pressed = e.GetPosition(element);
        element.PreviewMouseLeftButtonUp += (_, _) => pressed = null;
        element.MouseMove += (_, e) =>
        {
            if (pressed is not { } start || e.LeftButton != MouseButtonState.Pressed)
            {
                pressed = null;
                return;
            }

            var moved = e.GetPosition(element) - start;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            pressed = null;
            // Переставленная вкладка — уже не временная.
            Keep(doc);
            _dragged = doc;
            try
            {
                DragDrop.DoDragDrop(element, new DataObject(TabDragFormat, true), DragDropEffects.Move);
            }
            finally
            {
                _dragged = null;
            }
        };

        void Over(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(TabDragFormat) || _dragged is not { } dragged || !_documents.Contains(dragged))
                return;
            e.Handled = true;
            // Закреплённые и обычные между собой не перемешиваются.
            e.Effects = dragged.Pinned == doc.Pinned ? DragDropEffects.Move : DragDropEffects.None;
            if (e.Effects == DragDropEffects.None || dragged == doc)
                return;

            // До середины соседа — встаём перед ним, дальше — после него.
            var position = e.GetPosition(element);
            var after = horizontal ? position.X > element.ActualWidth / 2 : position.Y > element.ActualHeight / 2;
            var others = _documents.Where(d => d != dragged).ToList();
            MoveDocument(dragged, others.IndexOf(doc) + (after ? 1 : 0));
            element.BringIntoView();
        }

        element.DragEnter += Over;
        element.DragOver += Over;
        element.Drop += Over;
    }

    private void Clickable(Border element, QueryDocument doc)
    {
        element.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_documents.Contains(doc) && doc != _active)
                ActivateDocument(doc);
        };
        element.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
                Keep(doc);
        };
        element.MouseUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle)
                return;
            e.Handled = true;
            // Закреплённую случайный средний щелчок не закрывает.
            if (!doc.Pinned)
                CloseDocument(doc);
        };
        element.MouseEnter += (_, _) => RefreshChrome(doc);
        element.MouseLeave += (_, _) => RefreshChrome(doc);
    }

    private static TextBlock Mark(string text, double size, string brush, Thickness margin)
    {
        var mark = new TextBlock { Text = text, FontSize = size, Margin = margin, VerticalAlignment = VerticalAlignment.Center };
        mark.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return mark;
    }

    private TextBlock CloseMark(QueryDocument doc)
    {
        var close = Mark("×", 14, "FgMutedBrush", new Thickness(8, 0, 2, 0));
        close.Cursor = Cursors.Hand;
        close.ToolTip = "Закрыть (Ctrl+W)";
        close.MouseEnter += (_, _) => close.SetResourceReference(TextBlock.ForegroundProperty, "FgBrush");
        close.MouseLeave += (_, _) => close.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
        // Закрываем по отпусканию, иначе отпускание достанется вкладке под крестиком.
        close.MouseLeftButtonDown += (_, e) => e.Handled = true;
        close.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            CloseDocument(doc);
        };
        return close;
    }

    // Булавка: игла вниз.
    private static readonly Geometry PinGeometry = Geometry.Parse("M4,1.5 H10 M5,1.5 V6.5 L3,9 H11 L9,6.5 V1.5 M7,9 V13.5");

    /// <summary>
    /// Булавка вкладки, щелчок левой кнопкой закрепляет и открепляет. У закреплённой стоит прямо,
    /// у обычной лежит набок и приглушена.
    /// </summary>
    private Border PinMark(QueryDocument doc)
    {
        var icon = new Path
        {
            Data = PinGeometry,
            Width = 14,
            Height = 15,
            StrokeThickness = 1.3,
            StrokeLineJoin = PenLineJoin.Round,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        // Прозрачный фон — чтобы щелчок попадал по всему квадрату, а не только по линиям.
        var pin = new Border
        {
            Child = icon,
            Background = Brushes.Transparent,
            Padding = new Thickness(2),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand
        };
        pin.MouseEnter += (_, _) => PaintPin(pin, doc.Pinned, hover: true);
        pin.MouseLeave += (_, _) => PaintPin(pin, doc.Pinned, hover: false);
        pin.MouseLeftButtonDown += (_, e) => e.Handled = true;
        pin.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SetPinned(doc, !doc.Pinned);
        };
        return pin;
    }

    private static void PaintPin(Border pin, bool pinned, bool hover)
    {
        var icon = (Path)pin.Child;
        icon.SetResourceReference(Shape.StrokeProperty, hover ? "FgBrush" : pinned ? "FgInfoBrush" : "FgMutedBrush");
        icon.Opacity = pinned || hover ? 1 : 0.55;
        icon.RenderTransform = pinned ? Transform.Identity : new RotateTransform(90);
        pin.ToolTip = pinned ? "Открепить" : "Закрепить";
    }

    private ContextMenu TabMenu(QueryDocument doc)
    {
        var pin = new MenuItem();
        pin.Click += (_, _) => SetPinned(doc, !doc.Pinned);
        var close = new MenuItem { Header = "Закрыть", InputGestureText = "Ctrl+W" };
        var closeOthers = new MenuItem { Header = "Закрыть остальные" };
        var closeSaved = new MenuItem { Header = "Закрыть без изменений" };
        var closeAll = new MenuItem { Header = "Закрыть все" };
        var showInLibrary = new MenuItem { Header = "Показать в библиотеке" };
        close.Click += (_, _) => CloseDocument(doc);
        closeOthers.Click += (_, _) => CloseDocuments(_documents.Where(d => d != doc && !d.Pinned));
        closeSaved.Click += (_, _) => CloseDocuments(_documents.Where(d => !d.Pinned && !IsModified(d) && !IsBusy(d)));
        closeAll.Click += (_, _) => CloseDocuments(_documents.Where(d => !d.Pinned));
        showInLibrary.Click += (_, _) => ActivateDocument(doc);

        var menu = new ContextMenu();
        menu.Items.Add(pin);
        menu.Items.Add(new Separator());
        menu.Items.Add(close);
        menu.Items.Add(closeOthers);
        menu.Items.Add(closeSaved);
        menu.Items.Add(closeAll);
        menu.Items.Add(new Separator());
        menu.Items.Add(showInLibrary);
        menu.Opened += (_, _) =>
        {
            pin.Header = doc.Pinned ? "Открепить" : "Закрепить";
            closeOthers.IsEnabled = _documents.Any(d => d != doc && !d.Pinned);
            closeAll.IsEnabled = _documents.Any(d => !d.Pinned);
            showInLibrary.IsEnabled = doc.Chain is { } chain ? App.Library.FindChain(chain.ChainId) is not null : doc.Saved is not null;
        };
        return menu;
    }

    private void RefreshChrome()
    {
        foreach (var doc in _documents)
            RefreshChrome(doc);
    }

    private void RefreshChrome(QueryDocument doc)
    {
        if (doc.Tab is null)
            return;

        var title = TitleOf(doc);
        var modified = IsModified(doc);
        var running = IsBusy(doc);
        var active = doc == _active;
        var label = (running ? "⏳ " : string.Empty) + (doc.IsChain ? "🔗 " : string.Empty) + title;
        var tip = (doc.IsChain ? "Цепочка" : doc.Saved is null ? "Не сохранён в библиотеке" : "Библиотека"
                      + (doc.Saved.Group.Length > 0 ? " / " + doc.Saved.Group : string.Empty))
                  + (modified ? " · есть несохранённые изменения" : string.Empty)
                  + (running ? " · выполняется" : string.Empty)
                  + (doc.Preview ? " · временная вкладка (двойной щелчок оставит)" : string.Empty);

        PaintPin(doc.TabPin!, doc.Pinned, doc.TabPin!.IsMouseOver);
        PaintPin(doc.ExplorerPin!, doc.Pinned, doc.ExplorerPin!.IsMouseOver);
        doc.TabTitle!.Text = label;
        doc.TabTitle.FontStyle = doc.Preview || doc.Saved is null && !doc.IsChain ? FontStyles.Italic : FontStyles.Normal;
        doc.TabTitle.SetResourceReference(TextBlock.ForegroundProperty, active ? "FgBrush" : "FgMutedBrush");
        doc.TabDirty!.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
        doc.Tab.ToolTip = tip;
        doc.Tab.SetResourceReference(Border.BackgroundProperty,
            active ? "BgBrush" : doc.Tab.IsMouseOver ? "HoverBrush" : "PanelAltBrush");
        doc.Tab.SetResourceReference(Border.BorderBrushProperty, active ? "StatusBrush" : "BorderBrush");

        doc.ExplorerTitle!.Text = label;
        doc.ExplorerTitle.FontStyle = doc.TabTitle.FontStyle;
        doc.ExplorerTitle.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        doc.ExplorerTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgBrush");
        doc.ExplorerDirty!.Visibility = doc.TabDirty.Visibility;
        doc.ExplorerHint!.Text = HintOf(doc);
        doc.ExplorerRow!.ToolTip = tip;
        doc.ExplorerRow.SetResourceReference(Border.BackgroundProperty,
            active ? "SelectionBrush" : doc.ExplorerRow.IsMouseOver ? "HoverBrush" : "PanelBrush");
        doc.ExplorerRow.SetResourceReference(Border.BorderBrushProperty, active ? "AccentBrush" : "PanelBrush");
        if (active)
        {
            doc.ExplorerTitle.SetResourceReference(TextBlock.ForegroundProperty, "OnSelectionBrush");
            doc.ExplorerHint.SetResourceReference(TextBlock.ForegroundProperty, "OnSelectionBrush");
        }
        else
        {
            doc.ExplorerHint.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
        }
    }

    // ---------- восстановление после перезапуска ----------

    private void RestoreSession()
    {
        _restoring = true;
        var state = App.OpenTabs.Load();
        var connections = App.Connections.GetAll();
        QueryDocument? active = null;
        try
        {
            for (var i = 0; i < state.Tabs.Count; i++)
            {
                var tab = state.Tabs[i];
                var doc = RestoreTab(tab, connections);
                if (doc is not null && (i == state.Active || active is null))
                    active = doc;
            }
        }
        finally
        {
            _restoring = false;
        }

        ActivateDocument(active ?? CreateDraft(string.Empty, string.Empty));
    }

    private QueryDocument? RestoreTab(OpenTabState tab, IReadOnlyList<DbConnectionProfile> connections)
    {
        if (tab.ChainId is { } chainId)
        {
            if (_documents.Any(d => d.Chain?.ChainId == chainId) || App.Library.FindChain(chainId) is not { } chain)
                return null;
            return CreateChainDocument(chain, pinned: tab.Pinned, preview: tab.Preview);
        }

        var doc = new QueryDocument { Pinned = tab.Pinned, Preview = tab.Preview };
        if (tab.ScriptId is { } id && App.Library.Find(id) is { } script)
        {
            if (_documents.Any(d => d.ScriptId == id))
                return null;
            doc.Saved = script;
        }
        else if (tab.Text is null)
        {
            // Скрипт удалён из библиотеки, а своего текста у вкладки не было.
            return null;
        }
        else
        {
            doc.DraftName = tab.Name;
        }

        SetText(doc, tab.Text ?? doc.Saved!.Sql);
        doc.Regional = tab.Regional;
        doc.RegionDatabase = tab.RegionDatabase;
        doc.RegionCodes = tab.Regions.ToList();
        doc.ConnectionId = ScriptConnection.Resolve(tab.ConnectionId, tab.ConnectionName, connections)?.Id;
        doc.Database = doc.ConnectionId is null ? string.Empty : tab.Database;
        return AddDocument(doc);
    }

    private OpenTabsState Snapshot()
    {
        var connections = App.Connections.GetAll();
        var tabs = new List<OpenTabState>();
        var active = 0;
        foreach (var doc in _documents)
        {
            if (doc == _active)
                active = tabs.Count;
            if (doc.Chain is { } chain)
            {
                // Несохранённую цепочку восстановить нечем: её правки живут только в редакторе.
                if (App.Library.FindChain(chain.ChainId) is not null)
                    tabs.Add(new OpenTabState { ChainId = chain.ChainId, Pinned = doc.Pinned, Preview = doc.Preview });
                continue;
            }

            // В тексте данные из результатов — на диск они не пишутся.
            if (doc is { Formed: true, Saved: null })
                continue;

            var text = doc.Document.Text;
            tabs.Add(new OpenTabState
            {
                ScriptId = doc.ScriptId,
                Pinned = doc.Pinned,
                Preview = doc.Preview,
                Name = doc.Saved is null ? TitleOf(doc) : string.Empty,
                // Текст храним только если он отличается от библиотеки: иначе берём из библиотеки.
                Text = doc.Saved is not null && text == doc.Saved.Sql ? null : text,
                ConnectionId = doc.ConnectionId,
                ConnectionName = connections.FirstOrDefault(p => p.Id == doc.ConnectionId)?.Name ?? string.Empty,
                Database = doc.Database,
                Regional = doc.Regional,
                RegionDatabase = doc.RegionDatabase,
                Regions = doc.RegionCodes.ToList()
            });
        }

        return new OpenTabsState { Tabs = tabs, Active = active };
    }

    private void ScheduleSessionSave()
    {
        if (_restoring || !_initialized)
            return;
        _sessionTimer.Stop();
        _sessionTimer.Start();
    }

    /// <summary>Пишет открытые вкладки на диск. Значения параметров и результаты не сохраняются.</summary>
    public void SaveSession()
    {
        _sessionTimer.Stop();
        if (!_initialized || _restoring)
            return;
        if (_active is { IsChain: false } active)
            active.CaretOffset = Editor.CaretOffset;
        try
        {
            App.OpenTabs.Save(Snapshot());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_sessionWarned)
                QueryLog.Warn("Не удалось сохранить список открытых вкладок.");
            _sessionWarned = true;
        }
    }

    /// <summary>
    /// Перед закрытием окна. Тексты вкладок восстановятся при следующем запуске, поэтому спрашиваем
    /// только про то, что не восстановится (цепочки, исправленные готовые скрипты), и выполняющиеся запросы.
    /// </summary>
    /// <returns>false — окно не закрываем.</returns>
    public bool ConfirmClose()
    {
        if (!_initialized)
            return true;

        foreach (var open in _documents.Where(d => d.Chain is { IsModified: true } || d is { Formed: true, Saved: null, IsModified: true }).ToList())
        {
            ActivateDocument(open);
            if (!AskSave(open, "Выход"))
                return false;
        }

        var running = _documents.Count(IsBusy);
        if (running > 0)
        {
            var answer = MessageBox.Show(Window.GetWindow(this),
                $"Выполняется запросов: {running}. Отменить их и выйти?", "Запросы",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
                return false;
        }

        SaveSession();
        SaveExplorerState();
        return true;
    }
}
