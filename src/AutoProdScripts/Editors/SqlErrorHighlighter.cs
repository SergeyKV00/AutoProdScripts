using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using AutoProdScripts.Core.Sql;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace AutoProdScripts.Editors;

/// <summary>
/// Волнистая черта под ошибками синтаксиса и подсказка при наведении. Когда проверять, решает редактор:
/// после паузы в наборе он вызывает <see cref="Show"/>.
/// </summary>
public sealed class SqlErrorHighlighter : IBackgroundRenderer
{
    private readonly TextEditor _editor;
    private readonly ToolTip _tip = new() { Placement = PlacementMode.Mouse };
    // Якоря двигаются вместе с правками: до следующей проверки черта остаётся под своим местом.
    private readonly List<(TextAnchor Start, TextAnchor End, string Message)> _marks = new();

    public SqlErrorHighlighter(TextEditor editor)
    {
        _editor = editor;
        editor.TextArea.TextView.BackgroundRenderers.Add(this);
        editor.DocumentChanged += (_, _) => Clear();
        editor.MouseHover += (_, e) =>
        {
            if (editor.GetPositionFromPoint(e.GetPosition(editor)) is not { } position)
                return;
            var offset = editor.Document.GetOffset(position.Location);
            if (MessageAt(offset) is not { } message)
                return;
            _tip.Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 480 };
            _tip.PlacementTarget = editor;
            _tip.IsOpen = true;
        };
        editor.MouseHoverStopped += (_, _) => _tip.IsOpen = false;
        editor.TextChanged += (_, _) => _tip.IsOpen = false;
    }

    public KnownLayer Layer => KnownLayer.Selection;

    /// <summary>Сообщение отмеченной в этом месте ошибки.</summary>
    public string? MessageAt(int offset) =>
        _marks.FirstOrDefault(m => offset >= m.Start.Offset && offset <= m.End.Offset).Message;

    /// <param name="sql">Проверяемый текст: строки и колонки в нём те же, что в редакторе.</param>
    public void Show(string sql)
    {
        _marks.Clear();
        var document = _editor.Document;
        foreach (var error in SqlSyntax.Check(sql))
        {
            if (error.Line > document.LineCount)
                continue;
            var line = document.GetLineByNumber(error.Line);
            var start = Math.Min(line.Offset + error.Column - 1, line.EndOffset);
            var end = Math.Min(start + error.Length, line.EndOffset);
            if (end <= start)
                continue;
            _marks.Add((document.CreateAnchor(start), document.CreateAnchor(end), error.Message));
        }

        Redraw();
    }

    private void Clear()
    {
        _tip.IsOpen = false;
        _marks.Clear();
        Redraw();
    }

    private void Redraw() => _editor.TextArea.TextView.InvalidateLayer(Layer);

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (_marks.Count == 0 || !textView.VisualLinesValid || textView.TryFindResource("DangerBrush") is not Brush brush)
            return;

        var pen = new Pen(brush, 1.2);
        foreach (var (start, end, _) in _marks)
        {
            // Помеченный текст стёрт — черту не рисуем.
            if (start.IsDeleted || end.IsDeleted || end.Offset <= start.Offset)
                continue;
            var segment = new TextSegment { StartOffset = start.Offset, EndOffset = end.Offset };
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
                drawingContext.DrawGeometry(null, pen, Wave(rect.Left, Math.Max(rect.Right, rect.Left + 6), rect.Bottom - 1));
        }
    }

    private static Geometry Wave(double left, double right, double bottom)
    {
        const double step = 2.5;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(left, bottom), isFilled: false, isClosed: false);
            var up = true;
            for (var x = left + step; x < right + step; x += step, up = !up)
                context.LineTo(new Point(Math.Min(x, right), up ? bottom - step : bottom), isStroked: true, isSmoothJoin: false);
        }

        geometry.Freeze();
        return geometry;
    }
}
