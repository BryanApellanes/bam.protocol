namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// Makes text a server sent safe to put in a message meant for a person: control characters are removed, so a hostile
/// server can't send terminal escape sequences, and the text is cut at <see cref="MaxLength"/> characters.
/// </summary>
public static class ServerText
{
    /// <summary>The most characters of server text kept in a message.</summary>
    public const int MaxLength = 500;

    /// <summary>The text without control characters, at most <see cref="MaxLength"/> long; empty for null.</summary>
    /// <param name="text">The server's text.</param>
    /// <returns>The printable text.</returns>
    public static string Printable(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string printable = new string(text.Where(IsPrintable).ToArray());
        if (printable.Length <= MaxLength)
        {
            return printable;
        }

        // Never cut between the two halves of a surrogate pair.
        int cut = char.IsHighSurrogate(printable[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return printable.Substring(0, cut) + "...";
    }

    /// <summary>
    /// Whether a character may be shown: not a control character, not a direction mark, embedding, override or isolate,
    /// and not a zero-width character that could hide or join text.
    /// </summary>
    /// <param name="c">The character.</param>
    /// <returns>True when it may be shown.</returns>
    public static bool IsPrintable(char c)
    {
        return !char.IsControl(c)
            && c != '\u061C'
            && c != '\u200B' && c != '\u200C' && c != '\u200D' && c != '\u200E' && c != '\u200F'
            && (c < '\u202A' || c > '\u202E')
            && (c < '\u2060' || c > '\u2069')
            && c != '\uFEFF';
    }

    /// <summary>Whether an answer came from the address asked: neither a redirect status nor one a client followed.</summary>
    /// <param name="response">The answer.</param>
    /// <param name="sent">The address asked.</param>
    /// <returns>A description of the redirect, or null when there was none.</returns>
    public static string? Redirected(HttpResponseMessage response, Uri sent)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(sent);
        int status = (int)response.StatusCode;
        if (status >= 300 && status < 400)
        {
            return $"answered with a redirect ({status}), which isn't followed";
        }

        // A client that follows a redirect leaves the last request on the answer.  An answer with no request on it
        // (from a handler that sets none) can't have followed one.
        Uri? answeredFrom = response.RequestMessage?.RequestUri;
        if (answeredFrom is not null && Uri.Compare(answeredFrom, sent, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.Ordinal) != 0)
        {
            return "answered from another address than the one asked; the HttpClient given must not follow redirects";
        }

        return null;
    }
}
