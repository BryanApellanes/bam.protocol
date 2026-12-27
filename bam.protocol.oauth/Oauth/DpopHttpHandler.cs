using System.Net;
using System.Net.Http.Headers;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// Adds a DPoP-bound access token and a fresh proof (with <c>ath</c>, RFC 9449 section 7) to every request it sends.
/// When the resource asks for a DPoP nonce (a 401 with <c>error="use_dpop_nonce"</c>) it sends once more with the
/// nonce and keeps it for later requests.
/// </summary>
/// <remarks>
/// A key that can't sign the proof (the signer throws <see cref="System.Security.Cryptography.CryptographicException"/>, as
/// <see cref="IDpopProofSigner.ProofAsync"/> says) fails the request with an <see cref="OauthClientException"/> whose inner
/// exception is the signer's (a device key's <see cref="Bam.Encryption.DeviceKeys.DeviceKeySigningException"/>, for
/// example); the request isn't sent.  The HttpClient's <see cref="HttpClient.Timeout"/> bounds the signature too.
/// </remarks>
public sealed class DpopHttpHandler : DelegatingHandler
{
    private readonly DpopTokenSession _session;
    private string? _nonce;

    /// <summary>Makes the handler.</summary>
    /// <param name="session">The session that holds the tokens and the key.</param>
    /// <param name="inner">The handler that sends.</param>
    public DpopHttpHandler(DpopTokenSession session, HttpMessageHandler inner) : base(inner)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    /// <summary>
    /// A request option: how long the request's access token has to stay good, for a request that may run long.
    /// <see cref="Bam.Protocol.Client.Mcp.McpHttpClient"/> sets it to each call's time limit.
    /// </summary>
    public static readonly HttpRequestOptionsKey<TimeSpan> MinimumTokenLifetime = new HttpRequestOptionsKey<TimeSpan>("Bam.Dpop.MinimumTokenLifetime");

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Uri target = request.RequestUri ?? throw new ArgumentException("The request has no URI.", nameof(request));
        byte[]? body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        MediaTypeHeaderValue? contentType = request.Content?.Headers.ContentType;

        TimeSpan minimumLifetime = request.Options.TryGetValue(MinimumTokenLifetime, out TimeSpan wanted) ? wanted : TimeSpan.Zero;
        string accessToken = await _session.GetAccessTokenAsync(minimumLifetime, cancellationToken).ConfigureAwait(false);
        await ProveAsync(request, target, accessToken, cancellationToken).ConfigureAwait(false);
        HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string? nonce = Nonce(response);
        if (nonce is null || response.StatusCode != HttpStatusCode.Unauthorized || !AsksForNonce(response))
        {
            if (nonce is not null)
            {
                _nonce = nonce;
            }

            return response;
        }

        _nonce = nonce;
        response.Dispose();
        using (HttpRequestMessage again = new HttpRequestMessage(request.Method, target))
        {
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                if (header.Key != "Authorization" && header.Key != "DPoP")
                {
                    again.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            if (body is not null)
            {
                again.Content = new ByteArrayContent(body);
                again.Content.Headers.ContentType = contentType;
            }

            await ProveAsync(again, target, accessToken, cancellationToken).ConfigureAwait(false);
            HttpResponseMessage second = await base.SendAsync(again, cancellationToken).ConfigureAwait(false);
            string? later = Nonce(second);
            if (later is not null)
            {
                _nonce = later;
            }

            return second;
        }
    }

    private async Task ProveAsync(HttpRequestMessage request, Uri target, string accessToken, CancellationToken cancellationToken)
    {
        // The HttpClient's own Timeout already cancels cancellationToken, so no limit of the handler's own is added.
        string proof = await DpopTokenClient.ProofAsync(_session.Key, request.Method.Method, target, _session.Clock.GetUtcNow(), accessToken, _nonce, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        request.Headers.Remove("DPoP");
        request.Headers.Authorization = new AuthenticationHeaderValue("DPoP", accessToken);
        request.Headers.Add("DPoP", proof);
    }

    private static bool AsksForNonce(HttpResponseMessage response)
    {
        return response.Headers.WwwAuthenticate.Any(challenge => challenge.Parameter is not null && challenge.Parameter.Contains("error=\"use_dpop_nonce\"", StringComparison.Ordinal));
    }

    private static string? Nonce(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("DPoP-Nonce", out IEnumerable<string>? values))
        {
            return null;
        }

        string? nonce = values.FirstOrDefault();
        return nonce is null || nonce.Length == 0 || nonce.Length > OauthReply.MaxNonceLength || nonce.Any(c => c < '!' || c > '~') ? null : nonce;
    }
}
