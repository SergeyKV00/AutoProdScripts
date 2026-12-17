using AutoProdScripts.Themes;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace AutoProdScripts.Editors;

/// <summary>
/// Показывает только начало очень длинных строк: редактор размечает строку целиком, и одна строка
/// в мегабайт (неразобранный JSON, файл в base64) подвешивает окно. Текст документа не меняется —
/// копирование и поиск видят его весь.
/// </summary>
internal sealed class LongLineCutter : VisualLineElementGenerator
{
    private const int Shown = 5000;

    public override int GetFirstInterestedOffset(int startOffset)
    {
        var line = CurrentContext.VisualLine.LastDocumentLine;
        // Чуть более длинную строку не режем: надпись заняла бы столько же.
        return line.Length > Shown + 100 && startOffset <= line.Offset + Shown ? line.Offset + Shown : -1;
    }

    public override VisualLineElement? ConstructElement(int offset)
    {
        DocumentLine line = CurrentContext.VisualLine.LastDocumentLine;
        if (offset != line.Offset + Shown)
            return null;
        var hidden = line.EndOffset - offset;
        return new Tail($" … ещё {hidden:N0} знаков (копируются целиком)", hidden);
    }

    private sealed class Tail(string text, int length) : FormattedTextElement(text, length)
    {
        public override System.Windows.Media.TextFormatting.TextRun CreateTextRun(
            int startVisualColumn, ITextRunConstructionContext context)
        {
            TextRunProperties.SetForegroundBrush(ThemeService.Brush("WarnBrush"));
            return base.CreateTextRun(startVisualColumn, context);
        }
    }
}
