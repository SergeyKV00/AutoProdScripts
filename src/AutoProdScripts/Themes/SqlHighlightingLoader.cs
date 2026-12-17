using System.IO;
using System.Reflection;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace AutoProdScripts.Themes;

/// <summary>
/// Loads the muted highlighting definitions (SQL, and JSON / XML for cell values) shipped as
/// embedded resources and recolors them for the active theme.
/// </summary>
public static class SqlHighlightingLoader
{
    public const string DefinitionName = "SQL-Muted";
    private const string SqlResource = "SqlMutedDark";

    private static readonly Dictionary<(string Resource, AppTheme Theme), IHighlightingDefinition> Cache = new();

    // Цвета тёмной палитры из xshd -> цвета для остальных тем.
    private static readonly string[] DarkColors =
        ["#6D7C8A", "#8FCBB0", "#6CB6FF", "#D4B483", "#9AADC2", "#C9A86C", "#B8A070"];

    private static readonly Dictionary<AppTheme, string[]> Palettes = new()
    {
        [AppTheme.Light] = ["#6B7A8C", "#1E7F5C", "#1F5FD6", "#9A5B00", "#5B6679", "#9A6B00", "#8A6B20"],
        [AppTheme.Gta6] = ["#9C7BBF", "#FFD166", "#FF5CAA", "#35E0E0", "#C9A8DC", "#FFB020", "#FF8A5C"]
    };

    public static IHighlightingDefinition? GetDefinition() => GetDefinition(ThemeService.Current);

    public static IHighlightingDefinition? GetDefinition(AppTheme theme) => Load(SqlResource, theme);

    public static IHighlightingDefinition? Json() => Load("JsonMuted", ThemeService.Current);

    public static IHighlightingDefinition? Xml() => Load("XmlMuted", ThemeService.Current);

    private static IHighlightingDefinition? Load(string resource, AppTheme theme)
    {
        if (Cache.TryGetValue((resource, theme), out var cached))
            return cached;

        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream($"AutoProdScripts.Resources.{resource}.xshd");
        if (stream is null)
            return null;

        using var text = new StreamReader(stream);
        var xshd = text.ReadToEnd();
        if (Palettes.TryGetValue(theme, out var palette))
        {
            for (var i = 0; i < DarkColors.Length; i++)
                xshd = xshd.Replace(DarkColors[i], palette[i], StringComparison.OrdinalIgnoreCase);
        }

        using var reader = XmlReader.Create(new StringReader(xshd));
        var definition = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        if (resource == SqlResource && theme == AppTheme.Dark)
            HighlightingManager.Instance.RegisterHighlighting(DefinitionName, [".sql"], definition);

        Cache[(resource, theme)] = definition;
        return definition;
    }
}
