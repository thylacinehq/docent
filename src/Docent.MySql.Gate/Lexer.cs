namespace Docent.MySql.Gate;

internal enum Kind { Word, Quoted, String, Number, Symbol, End }

/// <param name="Glued">Nothing, not even a space, separates this token from the one before it.</param>
internal readonly record struct Token(Kind Kind, string Text, bool Glued);

internal sealed class Rejected(string message) : Exception(message);

/// <summary>
/// Accepts only text that every server setting reads the same way. Comments (and with them executable
/// comments and optimizer hints), double quotes (a string or a name, by ANSI_QUOTES), backslashes (an
/// escape or not, by NO_BACKSLASH_ESCAPES), variables, || (OR or concatenation) and non-ASCII text
/// outside strings are all refused.
/// </summary>
internal static class Lexer
{
    private const int MaxTokens = 12_000;

    private static readonly string[] Symbols =
        ["<=>", "<=", ">=", "<>", "!=", "=", "<", ">", "+", "-", "*", "/", "%", "(", ")", ",", ".", ";"];

    public static List<Token> Read(string sql)
    {
        var tokens = new List<Token>();
        var i = 0;
        var glued = false;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (c is ' ' or '\t' or '\n')
            {
                i++;
                glued = false;
                continue;
            }
            if (c == '\r')
            {
                if (i + 1 >= sql.Length || sql[i + 1] != '\n')
                    throw new Rejected("query contains a carriage return without a line feed");
                i++;
                continue;
            }

            if (c == '#' || At(sql, i, "--") || At(sql, i, "/*") || At(sql, i, "*/"))
                throw new Rejected("comments are not allowed; remove them");

            var start = i;
            Kind kind;
            string text;
            if (c == '\'')
            {
                text = Text(sql, ref i);
                kind = Kind.String;
            }
            else if (c == '`')
            {
                var end = sql.IndexOf('`', i + 1);
                if (end < 0) throw new Rejected("unterminated quoted name");
                text = sql[(i + 1)..end];
                i = end + 1;
                if (i < sql.Length && sql[i] == '`') throw new Rejected("a backtick inside a name is not allowed");
                if (text.Length == 0 || text[0] == ' ' || text[^1] == ' ' || text.Any(x => x is < ' ' or > '~' or '\\'))
                    throw new Rejected("use plain ASCII names");
                kind = Kind.Quoted;
            }
            else if (char.IsAsciiDigit(c))
            {
                Digits(sql, ref i);
                if (i + 1 < sql.Length && sql[i] == '.' && char.IsAsciiDigit(sql[i + 1]))
                {
                    i++;
                    Digits(sql, ref i);
                }
                if (i < sql.Length && sql[i] is 'e' or 'E')
                {
                    var j = i + 1;
                    if (j < sql.Length && sql[j] is '+' or '-') j++;
                    if (j < sql.Length && char.IsAsciiDigit(sql[j]))
                    {
                        i = j;
                        Digits(sql, ref i);
                    }
                }
                // 1abc can be a name to the server, and 0x41 is a string of bytes.
                if (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$' or '.'))
                    throw new Rejected("write numbers plainly, and names that start with a digit in backticks");
                text = sql[start..i];
                kind = Kind.Number;
            }
            else if (char.IsAsciiLetter(c) || c == '_')
            {
                while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] is '_' or '$')) i++;
                text = sql[start..i];
                kind = Kind.Word;
            }
            else
            {
                text = Symbols.FirstOrDefault(s => At(sql, i, s)) ?? throw new Rejected(c switch
                {
                    '@' => "variables are not allowed; write values inline as constants",
                    '"' => "double quotes are not allowed; use '...' for text and `...` for names",
                    '|' => "|| and | are not allowed; use OR or CONCAT()",
                    _ => c is >= ' ' and <= '~' ? $"'{c}' is not allowed" : "query contains an unusual character",
                });
                i += text.Length;
                kind = Kind.Symbol;
            }

            tokens.Add(new Token(kind, text, glued));
            if (tokens.Count > MaxTokens) throw new Rejected("query is too long");
            glued = true;
        }

        tokens.Add(new Token(Kind.End, "", false));
        return tokens;
    }

    private static bool At(string sql, int i, string what) =>
        string.CompareOrdinal(sql, i, what, 0, what.Length) == 0;

    private static void Digits(string sql, ref int i)
    {
        while (i < sql.Length && char.IsAsciiDigit(sql[i])) i++;
    }

    private static string Text(string sql, ref int i)
    {
        var start = i + 1;
        for (i = start; i < sql.Length; i++)
        {
            var c = sql[i];
            if (c == '\'')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i++;
                    continue;
                }
                return sql[start..i++];
            }
            if (c == '\\') throw new Rejected("backslashes are not allowed in text; for LIKE use ESCAPE '!'");
            if (char.IsHighSurrogate(c) && i + 1 < sql.Length && char.IsLowSurrogate(sql[i + 1]))
            {
                i++;
                continue;
            }
            if (char.IsSurrogate(c) || (char.IsControl(c) && c is not ('\t' or '\n' or '\r')))
                throw new Rejected("query contains a control character");
        }
        throw new Rejected("unterminated text");
    }
}
