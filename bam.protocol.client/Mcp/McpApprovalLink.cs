namespace Bam.Protocol.Client.Mcp;

/// <summary>
/// Decides whether a URL a server sent in an elicitation counts as a link: only an absolute https address on the MCP
/// server's own host and port, with no user information, does.  Anything else is never opened or printed as a link.
/// </summary>
public static class McpApprovalLink
{
    /// <summary>The longest address accepted.</summary>
    public const int MaxLength = 2048;

    /// <summary>Checks a link against the MCP endpoint it came from.</summary>
    /// <param name="endpoint">The MCP endpoint the client talks to.</param>
    /// <param name="url">The address as the server sent it.</param>
    /// <returns>The link, or null when it isn't one this client opens.</returns>
    public static Uri? Check(Uri endpoint, string? url)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (string.IsNullOrEmpty(url) || url.Length > MaxLength || url.Any(c => !(c > ' ' && c <= '~')))
        {
            return null;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? link))
        {
            return null;
        }

        if (link.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(link.UserInfo)
            || !string.Equals(link.IdnHost, endpoint.IdnHost, StringComparison.OrdinalIgnoreCase) || link.Port != endpoint.Port)
        {
            return null;
        }

        return link;
    }
}
