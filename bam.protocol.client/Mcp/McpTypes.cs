using Bam.Protocol.Client.Oauth;
using System.Net;
using System.Text.Json;

namespace Bam.Protocol.Client.Mcp;

/// <summary>What an MCP server says about itself in its <c>initialize</c> answer.</summary>
/// <param name="Name">The server's name.</param>
/// <param name="Version">The server's version.</param>
/// <param name="ProtocolVersion">The protocol revision it agreed to.</param>
public sealed record McpServerInfo(string? Name, string? Version, string ProtocolVersion);

/// <summary>A tool an MCP server offers.</summary>
/// <param name="Name">The tool's name.</param>
/// <param name="Description">What it does.</param>
/// <param name="InputSchema">The JSON schema of its arguments, when given.</param>
public sealed record McpTool(string Name, string? Description, JsonElement? InputSchema);

/// <summary>One piece of a tool's answer.</summary>
/// <param name="Type">The content type, such as <c>text</c>.</param>
/// <param name="Text">The text, for text content.</param>
public sealed record McpContent(string Type, string? Text);

/// <summary>A tool's answer.</summary>
/// <param name="IsError">Whether the tool itself failed (the call reached it, but it reports an error).</param>
/// <param name="Content">What it answered.</param>
public sealed record McpToolResult(bool IsError, IReadOnlyList<McpContent> Content);

/// <summary>
/// Thrown when an MCP server can't be reached, refuses a call, or answers with something other than MCP.  The message
/// is meant for the person and never carries a token.
/// </summary>
public sealed class McpClientException : Exception
{
    /// <summary>Makes the exception.</summary>
    /// <param name="message">What went wrong, in plain words.</param>
    /// <param name="status">The HTTP status, when there was one.</param>
    /// <param name="code">The server's error code, such as <c>unauthorized</c>, when there was one.</param>
    /// <param name="rpcCode">The JSON-RPC error code, when the server answered with a JSON-RPC error.</param>
    public McpClientException(string message, HttpStatusCode? status = null, string? code = null, int? rpcCode = null) : base(message)
    {
        Status = status;
        Code = code;
        RpcCode = rpcCode;
    }

    /// <summary>Makes the exception around another one.</summary>
    /// <param name="message">What went wrong, in plain words.</param>
    /// <param name="inner">What was thrown.</param>
    public McpClientException(string message, Exception inner) : base(message, inner)
    {
    }

    /// <summary>Makes the exception around a sign-in failure, keeping its status and error code.</summary>
    /// <param name="message">What went wrong, in plain words.</param>
    /// <param name="inner">The sign-in failure.</param>
    public McpClientException(string message, OauthClientException inner) : base(message, inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        Status = inner.Status;
        Code = inner.Error;
    }

    /// <summary>The HTTP status, when there was one.</summary>
    public HttpStatusCode? Status { get; }

    /// <summary>The server's error code, when there was one.</summary>
    public string? Code { get; }

    /// <summary>The JSON-RPC error code, when there was one.</summary>
    public int? RpcCode { get; }

    /// <summary>How long the server asked the client to wait (<c>Retry-After</c>), when it said.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>A client's answer to a URL elicitation, as MCP spells it on the wire.</summary>
public enum McpElicitationAction
{
    /// <summary><c>accept</c>: the link was shown.  For an approval that means only that the page was offered, not that the call is approved.</summary>
    Accept,

    /// <summary><c>decline</c>: the person or client said no.</summary>
    Decline,

    /// <summary><c>cancel</c>: the person stopped waiting.</summary>
    Cancel
}

/// <summary>
/// A URL elicitation a server sent: a page for the person to open (bambot's approval page).  <see cref="Url"/> is exactly
/// what the server sent; check it with <see cref="McpApprovalLink.Check"/> before opening or printing it as a link.
/// </summary>
/// <param name="Key">The input request's key, which the answer goes back under (bambot uses <c>approval</c>).</param>
/// <param name="Url">The address as sent, unchecked.</param>
/// <param name="ElicitationId">The elicitation's id, when sent.</param>
/// <param name="Message">The server's message for the person, unsanitised.</param>
public sealed record McpUrlElicitation(string Key, string Url, string? ElicitationId, string? Message);

/// <summary>
/// A tool call's "input required" answer (MCP 2026-07-28): what the server wants shown, if anything, and the opaque
/// state to send back, unchanged, with the retry.
/// </summary>
/// <param name="RequestState">The state to send back exactly as received, or null when none came.</param>
/// <param name="Links">The URL elicitations asked for; empty for a state-only answer.</param>
/// <param name="OtherRequests">The keys of input requests this client can't answer (forms, sampling, roots).</param>
public sealed record McpInputRequired(string? RequestState, IReadOnlyList<McpUrlElicitation> Links, IReadOnlyList<string> OtherRequests);

/// <summary>One round of a tool call: either the tool's answer, or an "input required" answer to retry.</summary>
/// <param name="Result">The tool's answer, when the call ended.</param>
/// <param name="InputRequired">The "input required" answer, when the server wants the call retried.</param>
public sealed record McpToolRound(McpToolResult? Result, McpInputRequired? InputRequired)
{
    /// <summary>Whether the call ended with the tool's answer.</summary>
    public bool IsComplete => Result is not null;
}

/// <summary>What a tool call's retry carries: the server's request state, unchanged, and the client's answers keyed as asked.</summary>
/// <param name="RequestState">The state as received, or null.</param>
/// <param name="Answers">The answers to the input requests, by key; empty for a state-only retry.</param>
public sealed record McpToolRetry(string? RequestState, IReadOnlyDictionary<string, McpElicitationAction> Answers)
{
    /// <summary>A retry that carries only the state.</summary>
    /// <param name="requestState">The state as received.</param>
    /// <returns>The retry.</returns>
    public static McpToolRetry StateOnly(string? requestState) => new McpToolRetry(requestState, new Dictionary<string, McpElicitationAction>(StringComparer.Ordinal));

    /// <summary>A retry that answers one input request.</summary>
    /// <param name="requestState">The state as received.</param>
    /// <param name="key">The input request's key.</param>
    /// <param name="action">The answer.</param>
    /// <returns>The retry.</returns>
    public static McpToolRetry Answering(string? requestState, string key, McpElicitationAction action) => new McpToolRetry(requestState, new Dictionary<string, McpElicitationAction>(StringComparer.Ordinal) { [key] = action });
}
