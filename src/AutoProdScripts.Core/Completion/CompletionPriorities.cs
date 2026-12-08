using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutoProdScripts.Core.Completion;

/// <summary>
/// Подсказки, помеченные пользователем как приоритетные, в «completion-priority.json». Только этот ПК.
/// Помнится вид и имя, без базы и схемы; таблица, отмеченная после FROM, приоритетна и в списке JOIN.
/// </summary>
public sealed class CompletionPriorities
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _path;
    private HashSet<string>? _marked;

    public CompletionPriorities(string directory) => _path = Path.Combine(directory, "completion-priority.json");

    private HashSet<string> Marked => _marked ??= Load();

    public bool Contains(SqlCompletionKind kind, string name) => Marked.Contains(Key(kind, name));

    public bool Contains(SqlCompletionItem item) => Contains(item.Kind, item.Text);

    /// <summary>Пометить или снять пометку. При ошибке записи пометка действует до закрытия приложения.</summary>
    public void Toggle(SqlCompletionItem item)
    {
        var key = Key(item.Kind, item.Text);
        if (!Marked.Remove(key))
            Marked.Add(key);

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Marked.Order(StringComparer.OrdinalIgnoreCase), Json));
        File.Move(temp, _path, overwrite: true);
    }

    private static string Key(SqlCompletionKind kind, string name) => kind switch
    {
        SqlCompletionKind.Table or SqlCompletionKind.View or SqlCompletionKind.Synonym
            or SqlCompletionKind.TableFunction or SqlCompletionKind.Join => "Table:" + name,
        _ => kind + ":" + name
    };

    private HashSet<string> Load()
    {
        var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(_path))
                return empty;
            var keys = JsonSerializer.Deserialize<List<string?>>(File.ReadAllText(_path), Json) ?? [];
            return keys.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return empty;
        }
    }
}
