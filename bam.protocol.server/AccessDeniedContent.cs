namespace Bam.Protocol.Server;

/// <summary>
/// The body of a 403 response: <c>{"Message":"Access Denied"}</c>.
/// </summary>
/// <param name="Message">The message the client sees.</param>
public sealed record AccessDeniedContent(string Message);
