namespace Bam.Protocol.Client.Oauth;

/// <summary>What a finished app-link sign-in hands to <see cref="DpopTokenClient.RedeemAsync"/>.</summary>
/// <param name="Code">The authorization code.</param>
/// <param name="Verifier">The PKCE verifier.</param>
/// <param name="RedirectUri">The redirect URI the sign-in used.</param>
public sealed record AppLinkSignInResult(string Code, string Verifier, Uri RedirectUri)
{
    /// <summary>A description safe to show, without the code or the verifier.</summary>
    /// <returns>The description.</returns>
    public override string ToString() => $"AppLinkSignInResult {{ RedirectUri = {RedirectUri} }}";
}

/// <summary>
/// Signs a person in through the device's browser and comes back through an <c>https</c> app link (RFC 8252 section
/// 7.2), the return a phone app uses where <see cref="LoopbackSignIn"/> uses a loopback listener (bam.protocol#344).
/// The request is the one <see cref="LoopbackSignIn.AuthorizationUri"/> builds: PKCE S256, a random <c>state</c>, the
/// resource and the DPoP key's thumbprint.
/// </summary>
/// <remarks>
/// <para>
/// The operating system, not this class, receives the app link: the app hands every link it's given to
/// <see cref="TryComplete"/>.  Only a link to exactly the redirect address that carries the state of the sign-in waiting
/// now completes it.  Anything else is ignored and the sign-in keeps waiting: another address, a sign-in this app
/// didn't start, a state it has already used, or a link when no sign-in is waiting.
/// </para>
/// <para>
/// One sign-in waits at a time.  Starting another ends the one waiting, which fails, so a person who gives up on the
/// browser and taps "sign in" again isn't left with two.
/// </para>
/// </remarks>
public sealed class AppLinkSignIn
{
    /// <summary>How long a sign-in waits for the browser by default.</summary>
    public static readonly TimeSpan DefaultTimeout = LoopbackSignIn.DefaultTimeout;

    private readonly IBrowserLauncher _browser;
    private readonly object _gate = new object();
    private PendingSignIn? _pending;

    /// <summary>Makes the sign-in.</summary>
    /// <param name="browser">Opens the authorization URL in the device's own browser, never inside the app.</param>
    /// <param name="redirectUri">The app link the authorization server sends the person back to, such as
    /// <c>https://dev.connectd.io/app/signed-in</c>: an absolute <c>https</c> address on a host name, with no query,
    /// fragment or user info.</param>
    /// <exception cref="ArgumentException"><paramref name="redirectUri"/> isn't such an address.</exception>
    public AppLinkSignIn(IBrowserLauncher browser, Uri redirectUri)
    {
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(redirectUri);
        if (!redirectUri.IsAbsoluteUri || redirectUri.Scheme != Uri.UriSchemeHttps || redirectUri.IsLoopback
            || redirectUri.HostNameType != UriHostNameType.Dns
            || !string.IsNullOrEmpty(redirectUri.Query) || !string.IsNullOrEmpty(redirectUri.Fragment) || !string.IsNullOrEmpty(redirectUri.UserInfo))
        {
            throw new ArgumentException("An app link return is an https address on a host name, with no query, fragment or user info.", nameof(redirectUri));
        }

        _browser = browser;
        RedirectUri = redirectUri;
    }

    /// <summary>Gets the app link the person comes back through.</summary>
    public Uri RedirectUri { get; }

    /// <summary>
    /// Shown the authorization URL before the browser is opened, so a person whose browser can't be opened can open it
    /// themselves; the sign-in keeps waiting either way.
    /// </summary>
    public Action<Uri>? ShowAuthorizationUri { get; init; }

    /// <summary>Gets whether a sign-in is waiting for its app link.</summary>
    public bool IsWaiting
    {
        get
        {
            lock (_gate)
            {
                return _pending is not null;
            }
        }
    }

    /// <summary>Signs the person in and returns the code to redeem.</summary>
    /// <param name="server">The authorization server and resource.</param>
    /// <param name="clientId">The client id, registered with <see cref="RedirectUri"/>.</param>
    /// <param name="scopes">The scopes asked for.</param>
    /// <param name="key">The key tokens will be bound to.</param>
    /// <param name="timeout">How long to wait for the browser.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The code, the verifier and the redirect URI.</returns>
    /// <exception cref="OauthClientException">The server sent an error back, there was no code, another sign-in was started,
    /// or the wait timed out.</exception>
    public async Task<AppLinkSignInResult> SignInAsync(OauthServerProfile server, string clientId, IEnumerable<string> scopes, IDpopProofSigner key, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(key);
        PkceChallenge pkce = PkceChallenge.Create();
        string state = PkceChallenge.NewState();
        Uri authorize = LoopbackSignIn.AuthorizationUri(server, clientId, RedirectUri, scopes, pkce, state, key);
        PendingSignIn mine = new PendingSignIn(state);
        PendingSignIn? replaced;
        lock (_gate)
        {
            replaced = _pending;
            _pending = mine;
        }

        replaced?.Returned.TrySetException(new OauthClientException("Another sign-in was started, so this one was ended."));
        try
        {
            ShowAuthorizationUri?.Invoke(authorize);
            try
            {
                _browser.Open(authorize);
            }
            catch (Exception ex) when (ShowAuthorizationUri is not null && ex is not OperationCanceledException)
            {
                // The address was shown; the person can open it themselves while the sign-in waits.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new OauthClientException($"Couldn't open a browser ({ServerText.Printable(ex.Message)}). Open this address yourself: {ServerText.Printable(authorize.AbsoluteUri)}", ex);
            }

            IReadOnlyDictionary<string, string> query;
            try
            {
                query = await mine.Returned.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new OauthClientException($"The browser didn't come back within {(timeout.TotalSeconds < 60 ? $"{timeout.TotalSeconds:0.#} seconds" : $"{timeout.TotalMinutes:0.#} minutes")}. If the sign-in page showed an error, that's why. Sign in again.");
            }

            return new AppLinkSignInResult(AuthorizationReturn.Code(query, server), pkce.Verifier, RedirectUri);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pending, mine))
                {
                    _pending = null;
                }
            }
        }
    }

    /// <summary>
    /// Offers the sign-in a link the operating system handed the app.  It completes the waiting sign-in only when the link
    /// is to exactly <see cref="RedirectUri"/> and carries that sign-in's state; anything else is ignored.
    /// </summary>
    /// <param name="returned">The link the app was opened with.</param>
    /// <returns>True when the link completed the waiting sign-in; false when it was ignored.</returns>
    public bool TryComplete(Uri? returned)
    {
        if (returned is null || !IsRedirect(returned))
        {
            return false;
        }

        IReadOnlyDictionary<string, string> query = LoopbackRedirect.Query(returned.Query);
        PendingSignIn? pending;
        lock (_gate)
        {
            pending = _pending;
            if (pending is null || !AuthorizationReturn.StateMatches(query, pending.State))
            {
                return false;
            }

            // The state is spent: a second link with it finds nothing waiting.
            _pending = null;
        }

        return pending.Returned.TrySetResult(query);
    }

    private bool IsRedirect(Uri returned)
    {
        const UriComponents Address = UriComponents.SchemeAndServer | UriComponents.Path;
        return returned.IsAbsoluteUri
            && returned.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(returned.UserInfo)
            && string.Equals(returned.GetComponents(Address, UriFormat.UriEscaped), RedirectUri.GetComponents(Address, UriFormat.UriEscaped), StringComparison.Ordinal);
    }

    /// <summary>A sign-in waiting for its app link.</summary>
    private sealed class PendingSignIn
    {
        public PendingSignIn(string state)
        {
            State = state;
        }

        public string State { get; }

        public TaskCompletionSource<IReadOnlyDictionary<string, string>> Returned { get; } = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
