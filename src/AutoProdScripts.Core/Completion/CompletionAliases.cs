using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutoProdScripts.Core.Completion;

/// <summary>Свой алиас таблицы: подставляется вместе с её именем («hcPersonal hp»).</summary>
public sealed class TableAlias
{
    /// <summary>«Имя» или «схема.Имя».</summary>
    public string Table { get; set; } = string.Empty;

    public string Alias { get; set; } = string.Empty;
}

/// <summary>Сокращение, которое разворачивается в фрагмент SQL.</summary>
public sealed class SqlSnippet
{
    public string Shortcut { get; set; } = string.Empty;

    /// <summary>Вставляемый текст; <see cref="SnippetExpander.CursorMark"/> — где окажется курсор.</summary>
    public string Text { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;
}

/// <summary>Личные алиасы и сокращения автодополнения.</summary>
public sealed class CompletionAliases
{
    /// <summary>Таблице без своего алиаса дописывать сокращение из первых букв слов («susv»).</summary>
    public bool AutoAlias { get; set; } = true;

    public List<TableAlias> Tables { get; set; } = new();

    public List<SqlSnippet> Snippets { get; set; } = new();

    /// <summary>Алиас таблицы; правило со схемой важнее правила только по имени.</summary>
    public string? AliasFor(string? schema, string name)
    {
        string? byName = null;
        foreach (var rule in Tables)
        {
            var (ruleSchema, ruleName) = SplitName(rule.Table);
            if (!Same(ruleName, name))
                continue;
            if (ruleSchema is null)
                byName ??= rule.Alias;
            else if (schema is not null && Same(ruleSchema, schema))
                return rule.Alias;
        }

        return byName;
    }

    /// <summary>Задать алиас таблице; пустой алиас убирает правило, которое для неё действовало.</summary>
    public void SetAlias(string? schema, string name, string? alias)
    {
        bool Exact(TableAlias rule)
        {
            var (ruleSchema, ruleName) = SplitName(rule.Table);
            return Same(ruleName, name) && (ruleSchema is null ? schema is null : schema is not null && Same(ruleSchema, schema));
        }

        alias = alias?.Trim();
        if (string.IsNullOrEmpty(alias))
        {
            if (Tables.RemoveAll(Exact) == 0)
                Tables.RemoveAll(rule => SplitName(rule.Table) is (null, var ruleName) && Same(ruleName, name));
            return;
        }

        Tables.RemoveAll(Exact);
        var table = SqlKeywords.QuoteIfNeeded(name);
        if (schema is not null)
            table = SqlKeywords.QuoteIfNeeded(schema) + "." + table;
        Tables.Add(new TableAlias { Table = table, Alias = alias });
    }

    /// <returns>Что не так, или null.</returns>
    public string? Validate()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in Tables)
        {
            var (schema, name) = SplitName(rule.Table);
            if (name.Length == 0)
                return $"Укажите таблицу для алиаса «{rule.Alias}».";
            if (!IsAlias(rule.Alias))
                return $"Алиас таблицы «{rule.Table}» должен начинаться с буквы или «_», состоять из букв, цифр и «_» и не быть словом SQL.";
            if (!tables.Add($"{schema}\n{name}"))
                return $"Таблица «{rule.Table}» указана дважды.";
        }

        var shortcuts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snippet in Snippets)
        {
            if (!IsShortcut(snippet.Shortcut))
                return $"Сокращение «{snippet.Shortcut}» должно начинаться с буквы или «_» и состоять из букв, цифр и «_».";
            if (string.IsNullOrWhiteSpace(snippet.Text))
                return $"Укажите текст для сокращения «{snippet.Shortcut}».";
            if (!shortcuts.Add(snippet.Shortcut))
                return $"Сокращение «{snippet.Shortcut}» указано дважды.";
        }

        return null;
    }

    private static bool IsShortcut(string text) =>
        text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_') && text.All(c => char.IsLetterOrDigit(c) || c == '_');

    private static bool IsAlias(string text) => IsShortcut(text) && !SqlKeywords.IsReserved(text);

    /// <summary>«[dbo].[Имя]» → (dbo, Имя). Лишние части («База.dbo.Имя») отбрасываются.</summary>
    private static (string? Schema, string Name) SplitName(string table)
    {
        var parts = new List<string>();
        var start = 0;
        var inBrackets = false;
        var text = table.Trim();
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] == '[')
                inBrackets = true;
            else if (i < text.Length && text[i] == ']')
                inBrackets = false;
            if (i < text.Length && (text[i] != '.' || inBrackets))
                continue;
            parts.Add(SqlCompletionAnalyzer.Unquote(text[start..i].Trim()));
            start = i + 1;
        }

        var schema = parts.Count >= 2 && parts[^2].Length > 0 ? parts[^2] : null;
        return (schema, parts[^1]);
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Разворачивание сокращения в позиции курсора.</summary>
public static class SnippetExpander
{
    public const string CursorMark = "$cursor$";

    /// <param name="indent">Отступ строки, куда вставляют: добавляется к следующим строкам фрагмента.</param>
    /// <returns>Текст для вставки и позиция курсора внутри него.</returns>
    public static (string Text, int Caret) Expand(string snippet, string indent, string newLine)
    {
        var text = snippet.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", newLine + indent);
        var mark = text.IndexOf(CursorMark, StringComparison.OrdinalIgnoreCase);
        text = text.Replace(CursorMark, string.Empty, StringComparison.OrdinalIgnoreCase);
        return (text, mark < 0 ? text.Length : mark);
    }
}

/// <summary>Алиасы и сокращения в «completion-aliases.json». Только этот ПК.</summary>
public sealed class CompletionAliasStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _path;
    private CompletionAliases? _current;

    public CompletionAliasStore(string directory) => _path = Path.Combine(directory, "completion-aliases.json");

    public CompletionAliases Current => _current ??= Load();

    /// <summary>Копия для редактирования: изменения действуют только после <see cref="Save"/>.</summary>
    public CompletionAliases Copy() =>
        JsonSerializer.Deserialize<CompletionAliases>(JsonSerializer.Serialize(Current, Json), Json)!;

    public void Save(CompletionAliases aliases)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(aliases, Json));
        File.Move(temp, _path, overwrite: true);
        _current = aliases;
    }

    private CompletionAliases Load()
    {
        try
        {
            if (!File.Exists(_path))
                return new CompletionAliases();
            var loaded = JsonSerializer.Deserialize<CompletionAliases>(File.ReadAllText(_path), Json) ?? new CompletionAliases();
            loaded.Tables = (loaded.Tables ?? new()).Where(t => t is { Table: not null, Alias: not null }).ToList();
            loaded.Snippets = (loaded.Snippets ?? new()).Where(s => s is { Shortcut: not null, Text: not null }).ToList();
            return loaded;
        }
        catch (JsonException)
        {
            // Файл испорчен: сохраняем копию, чтобы следующее сохранение не уничтожило набранное.
            File.Copy(_path, _path + ".broken", overwrite: true);
            return new CompletionAliases();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CompletionAliases();
        }
    }
}
