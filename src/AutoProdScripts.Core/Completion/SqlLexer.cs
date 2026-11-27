namespace AutoProdScripts.Core.Completion;

internal enum TokenKind
{
    Word,
    Bracket,
    Quoted,
    String,
    Comment,
    Number,
    Dot,
    Comma,
    Open,
    Close,
    Semicolon,
    Other
}

/// <param name="End">Позиция сразу после токена.</param>
/// <param name="Closed">Строка, комментарий или [имя] закрыты (для «--» — всегда false: он идёт до конца строки).</param>
internal readonly record struct Token(TokenKind Kind, int Start, int End, string Text, bool Closed = true);

/// <summary>Лексер T-SQL для подсказок: терпит незаконченный текст.</summary>
internal static class SqlLexer
{
    public static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$';

    public static List<Token> Lex(string s)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            var start = i;
            if (c == '-' && i + 1 < s.Length && s[i + 1] == '-')
            {
                var end = s.IndexOf('\n', i);
                if (end < 0)
                    end = s.Length;
                else if (end > i && s[end - 1] == '\r')
                    end--;
                tokens.Add(new Token(TokenKind.Comment, start, end, s[start..end], Closed: false));
                i = end;
                continue;
            }

            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                var close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var end = close < 0 ? s.Length : close + 2;
                tokens.Add(new Token(TokenKind.Comment, start, end, s[start..end], close >= 0));
                i = end;
                continue;
            }

            if (c == '\'' || (c is 'N' or 'n') && i + 1 < s.Length && s[i + 1] == '\'')
            {
                i = c == '\'' ? i + 1 : i + 2;
                var closed = false;
                while (i < s.Length)
                {
                    if (s[i] == '\'')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        closed = true;
                        break;
                    }

                    i++;
                }

                tokens.Add(new Token(TokenKind.String, start, i, s[start..i], closed));
                continue;
            }

            if (c is '[' or '"')
            {
                var closing = c == '[' ? ']' : '"';
                i++;
                var closed = false;
                while (i < s.Length)
                {
                    if (s[i] == closing)
                    {
                        if (i + 1 < s.Length && s[i + 1] == closing)
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        closed = true;
                        break;
                    }

                    // Незакрытое имя не тянем на следующие строки.
                    if (s[i] == '\n')
                        break;
                    i++;
                }

                tokens.Add(new Token(c == '[' ? TokenKind.Bracket : TokenKind.Quoted, start, i, s[start..i], closed));
                continue;
            }

            if (char.IsDigit(c))
            {
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '.'))
                    i++;
                tokens.Add(new Token(TokenKind.Number, start, i, s[start..i]));
                continue;
            }

            if (IsWordChar(c))
            {
                while (i < s.Length && IsWordChar(s[i]))
                    i++;
                tokens.Add(new Token(TokenKind.Word, start, i, s[start..i]));
                continue;
            }

            var kind = c switch
            {
                '.' => TokenKind.Dot,
                ',' => TokenKind.Comma,
                '(' => TokenKind.Open,
                ')' => TokenKind.Close,
                ';' => TokenKind.Semicolon,
                _ => TokenKind.Other
            };
            i++;
            tokens.Add(new Token(kind, start, i, s[start..i]));
        }

        return tokens;
    }
}
