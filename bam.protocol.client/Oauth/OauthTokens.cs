namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// A DPoP-bound access token and what came with it.  Treat the tokens as secrets: never print or log them.
/// </summary>
/// <param name="AccessToken">The access token.</param>
/// <param name="RefreshToken">The refresh token, or null when none was issued.</param>
/// <param name="ExpiresAt">When the access token expires.</param>
/// <param name="Scope">The scopes granted, space-separated.</param>
public sealed record OauthTokens(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt, string Scope)
{
    /// <summary>The scopes granted.</summary>
    public IReadOnlyList<string> Scopes => Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A description safe to show: the scopes and the expiry, never a token.</summary>
    /// <returns>The description.</returns>
    public override string ToString() => $"OauthTokens {{ Scope = {Scope}, ExpiresAt = {ExpiresAt:O}, RefreshToken = {(RefreshToken is null ? "none" : "held")} }}";
}
