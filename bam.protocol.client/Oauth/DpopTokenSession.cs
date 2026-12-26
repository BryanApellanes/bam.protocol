namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// Holds a signed-in client's tokens and hands out a current access token, refreshing it shortly before it expires.
/// Raises <see cref="TokensChanged"/> after each refresh so the caller can store a rotated refresh token.
/// </summary>
public sealed class DpopTokenSession
{
    /// <summary>How long before expiry a token is refreshed.</summary>
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(60);

    private readonly DpopTokenClient _tokens;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _refreshing = new SemaphoreSlim(1, 1);
    private OauthTokens _current;

    /// <summary>Makes the session.</summary>
    /// <param name="tokens">The token client that refreshes.</param>
    /// <param name="current">The tokens from the sign-in, or from storage.</param>
    /// <param name="key">The key the tokens are bound to; requests are proved with it.</param>
    /// <param name="clock">The clock expiries are checked against.</param>
    public DpopTokenSession(DpopTokenClient tokens, OauthTokens current, DpopProofSigner key, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(clock);
        _tokens = tokens;
        _current = current;
        Key = key;
        _clock = clock;
    }

    /// <summary>Raised after the tokens are refreshed, with the new ones.</summary>
    public event EventHandler<OauthTokensChangedEventArgs>? TokensChanged;

    /// <summary>The key the tokens are bound to.</summary>
    public DpopProofSigner Key { get; }

    /// <summary>The clock proofs are stamped with.</summary>
    public TimeProvider Clock => _clock;

    /// <summary>The tokens held now.</summary>
    public OauthTokens Current => _current;

    /// <summary>Gets an access token that won't expire within <see cref="RefreshMargin"/>, refreshing when needed.</summary>
    /// <param name="cancellationToken">Cancels a refresh.</param>
    /// <returns>The access token.</returns>
    /// <exception cref="OauthClientException">The token is expiring and there's no refresh token, or the refresh was refused.</exception>
    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        if (!NeedsRefresh(_current))
        {
            return _current.AccessToken;
        }

        await _refreshing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!NeedsRefresh(_current))
            {
                return _current.AccessToken;
            }

            if (_current.RefreshToken is null)
            {
                throw new OauthClientException("The sign-in has expired and there's no refresh token. Sign in again.");
            }

            OauthTokens refreshed;
            try
            {
                refreshed = await _tokens.RefreshAsync(_current.RefreshToken, cancellationToken).ConfigureAwait(false);
            }
            catch (OauthClientException ex) when (ex.Error == "invalid_grant")
            {
                throw new OauthClientException("The sign-in can't be renewed any more (the refresh token was refused). Sign in again.", ex.Status, ex.Error);
            }

            _current = refreshed;
            TokensChanged?.Invoke(this, new OauthTokensChangedEventArgs(refreshed));
            return refreshed.AccessToken;
        }
        finally
        {
            _refreshing.Release();
        }
    }

    private bool NeedsRefresh(OauthTokens tokens) => tokens.ExpiresAt - _clock.GetUtcNow() <= RefreshMargin;
}

/// <summary>The tokens a <see cref="DpopTokenSession"/> holds after a refresh.</summary>
public sealed class OauthTokensChangedEventArgs : EventArgs
{
    /// <summary>Makes the arguments.</summary>
    /// <param name="tokens">The new tokens.</param>
    public OauthTokensChangedEventArgs(OauthTokens tokens)
    {
        Tokens = tokens;
    }

    /// <summary>The new tokens.</summary>
    public OauthTokens Tokens { get; }
}
