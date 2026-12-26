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
}
