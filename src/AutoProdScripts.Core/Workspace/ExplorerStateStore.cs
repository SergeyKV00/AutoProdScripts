using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoProdScripts.Core.Explorer;

namespace AutoProdScripts.Core.Workspace;

/// <summary>Секции левой панели. Каждая сворачивается и скрывается сама по себе.</summary>
public enum ExplorerSection
{
    OpenEditors = 0,
    Connections = 1,
    Library = 2
}

/// <summary>Состояние левой панели между запусками. Только этот ПК.</summary>
public sealed class ExplorerState
{
    public const int CurrentVersion = 1;
    public const int MaxExpanded = 2000;

    public int Version { get; set; } = CurrentVersion;

    public const double DefaultLibraryShare = 0.5;

    public bool OpenEditorsCollapsed { get; set; }
    public bool ConnectionsCollapsed { get; set; }
    public bool LibraryCollapsed { get; set; }

    /// <summary>Скрытые секции (Вид → Explorer). Все сразу скрыть нельзя.</summary>
    public List<ExplorerSection> HiddenSections { get; set; } = new();

    /// <summary>Доля высоты «Библиотеки», когда развёрнуты и она, и «Подключения».</summary>
    public double LibraryShare { get; set; } = DefaultLibraryShare;
    public bool HideSystemObjects { get; set; } = true;

    public const double DefaultLogsHeight = 180;

    /// <summary>Панель логов внизу раздела «Запросы».</summary>
    public bool LogsVisible { get; set; }
    public double LogsHeight { get; set; } = DefaultLogsHeight;

    public const double DefaultChatWidth = 440;

    /// <summary>Панель чата с ИИ справа.</summary>
    public bool ChatVisible { get; set; }
    public double ChatWidth { get; set; } = DefaultChatWidth;

    /// <summary>Не показывать базы, к которым у логина нет доступа (кроме базы самого подключения).</summary>
    public bool HideUnavailableDatabases { get; set; } = true;

    /// <summary>Показывать в дереве только подключения к кластерам (подключения к отдельной базе скрыты).</summary>
    public bool HideDatabaseConnections { get; set; } = true;

    /// <summary>Скрытые папки объектов (фильтр по типу).</summary>
    public List<DbObjectKind> HiddenKinds { get; set; } = new();

    /// <summary>Ключи раскрытых узлов дерева.</summary>
    public List<string> Expanded { get; set; } = new();

    /// <summary>Подключения, которые были подключены при выходе: при запуске подключаются снова.</summary>
    public List<Guid> Connected { get; set; } = new();
}

public sealed class ExplorerStateStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;

    public ExplorerStateStore(string directory) => _path = Path.Combine(directory, "explorer.json");

    /// <summary>Состояние по умолчанию, если файла нет или он повреждён.</summary>
    public ExplorerState Load()
    {
        try
        {
            if (!File.Exists(_path))
                return new ExplorerState();
            return Normalize(JsonSerializer.Deserialize<ExplorerState>(File.ReadAllText(_path), Json));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new ExplorerState();
        }
    }

    public void Save(ExplorerState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Normalize(state), Json));
        File.Move(temp, _path, overwrite: true);
    }

    public static ExplorerState Normalize(ExplorerState? state)
    {
        if (state is null || state.Version > ExplorerState.CurrentVersion)
            return new ExplorerState();

        return new ExplorerState
        {
            OpenEditorsCollapsed = state.OpenEditorsCollapsed,
            ConnectionsCollapsed = state.ConnectionsCollapsed,
            LibraryCollapsed = state.LibraryCollapsed,
            HiddenSections = NormalizeHidden(state.HiddenSections),
            LibraryShare = double.IsFinite(state.LibraryShare) ? Math.Clamp(state.LibraryShare, 0.1, 0.9) : ExplorerState.DefaultLibraryShare,
            HideSystemObjects = state.HideSystemObjects,
            LogsVisible = state.LogsVisible,
            LogsHeight = double.IsFinite(state.LogsHeight) ? Math.Clamp(state.LogsHeight, 80, 800) : ExplorerState.DefaultLogsHeight,
            ChatVisible = state.ChatVisible,
            ChatWidth = double.IsFinite(state.ChatWidth) ? Math.Clamp(state.ChatWidth, 320, 1200) : ExplorerState.DefaultChatWidth,
            HideUnavailableDatabases = state.HideUnavailableDatabases,
            HideDatabaseConnections = state.HideDatabaseConnections,
            HiddenKinds = (state.HiddenKinds ?? new()).Where(Enum.IsDefined).Distinct().ToList(),
            Expanded = (state.Expanded ?? new()).Where(k => !string.IsNullOrWhiteSpace(k))
                .Distinct(StringComparer.Ordinal).Take(ExplorerState.MaxExpanded).ToList(),
            Connected = (state.Connected ?? new()).Where(id => id != Guid.Empty).Distinct().ToList()
        };
    }

    private static List<ExplorerSection> NormalizeHidden(List<ExplorerSection>? hidden)
    {
        var list = (hidden ?? new()).Where(Enum.IsDefined).Distinct().ToList();
        // Пустая панель бесполезна: если скрыто всё, показываем всё.
        return list.Count >= Enum.GetValues<ExplorerSection>().Length ? new() : list;
    }
}
