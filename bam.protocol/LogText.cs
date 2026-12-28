using System.Globalization;
using System.Text;

namespace Bam.Protocol;

/// <summary>
/// Makes untrusted text safe to put into a log entry or a message a host may log: text taken from a token, a request
/// or an exception message. Control characters become visible escapes, so the text stays on one line and cannot start
/// what looks like a new entry in a line-based log (bam.protocol#226, bam.protocol#383).
/// </summary>
public static class LogText
{
    /// <summary>
    /// Escapes <paramref name="text"/> for one-line logging. CR becomes <c>\r</c>, LF <c>\n</c> and tab <c>\t</c>;
    /// every other control character (C0, DEL and C1, U+0085 included) and the Unicode line and paragraph separators
    /// (U+2028, U+2029) become <c>\uXXXX</c>. A backslash becomes <c>\\</c>, so text that already holds the two
    /// characters <c>\n</c> can't pass for an escaped line break. Text with none of these is returned as is.
    /// </summary>
    /// <param name="text">The text to escape, or null.</param>
    /// <returns>The escaped text, or an empty string for null.</returns>
    public static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        int first = -1;
        for (int index = 0; index < text.Length; index++)
        {
            if (NeedsEscape(text[index]))
            {
                first = index;
                break;
            }
        }

        if (first < 0)
        {
            return text;
        }

        StringBuilder escaped = new StringBuilder(text.Length + 16);
        escaped.Append(text, 0, first);
        for (int index = first; index < text.Length; index++)
        {
            char c = text[index];
            switch (c)
            {
                case '\\':
                    escaped.Append("\\\\");
                    break;
                case '\r':
                    escaped.Append("\\r");
                    break;
                case '\n':
                    escaped.Append("\\n");
                    break;
                case '\t':
                    escaped.Append("\\t");
                    break;
                default:
                    if (NeedsEscape(c))
                    {
                        escaped.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        escaped.Append(c);
                    }

                    break;
            }
        }

        return escaped.ToString();
    }

    private static bool NeedsEscape(char c)
    {
        return c == '\\' || char.IsControl(c) || c == '\u2028' || c == '\u2029';
    }
}
