using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// What came back from an authorization server or a resource: the status, the headers a client acts on and a body read
/// up to <see cref="MaxBytes"/>.
/// </summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Body">The body as UTF-8 text, empty when there was none.</param>
/// <param name="ContentType">The body's media type, such as <c>application/json</c>.</param>
/// <param name="WwwAuthenticate">The <c>WWW-Authenticate</c> challenges, joined, or null.</param>
/// <param name="DpopNonce">The <c>DPoP-Nonce</c> header, or null.</param>
public sealed record OauthReply(HttpStatusCode Status, string Body, string? ContentType, string? WwwAuthenticate, string? DpopNonce)
{
    /// <summary>The most bytes read from a reply; a longer one is refused.</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>The longest DPoP nonce sent back.</summary>
    public const int MaxNonceLength = 256;

    /// <summary>Whether the status is 2xx.</summary>
    public bool IsSuccess => (int)Status >= 200 && (int)Status < 300;

    /// <summary>
    /// Sends a request and reads its reply, refusing a body longer than <see cref="MaxBytes"/> and a redirect.  The
    /// client's <see cref="HttpClient.Timeout"/> covers the body too, not only the headers.
    /// </summary>
    /// <param name="http">The client to send with.  It shouldn't follow redirects (<c>AllowAutoRedirect = false</c>); an
    /// answer from another address than the one asked is refused either way.</param>
    /// <param name="request">The request; it is disposed.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The reply.</returns>
    /// <exception cref="OauthClientException">The reply was too long, redirected, cut off or late, or the server couldn't be reached.</exception>
    public static async Task<OauthReply> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(request);
        Uri target = request.RequestUri ?? throw new ArgumentException("The request names no address.", nameof(request));
        using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            if (http.Timeout != Timeout.InfiniteTimeSpan)
            {
                deadline.CancelAfter(http.Timeout);
            }

            try
            {
                using (request)
                using (HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
                {
                    string? redirected = ServerText.Redirected(response, target);
                    if (redirected is not null)
                    {
                        throw new OauthClientException($"{Describe(target)} {redirected}.", response.StatusCode);
                    }

                    byte[]? body = await BoundedResponseReader.ReadAsync(response, MaxBytes, deadline.Token).ConfigureAwait(false);
                    if (body is null)
                    {
                        throw new OauthClientException($"{Describe(target)} sent a reply longer than {MaxBytes} bytes.", response.StatusCode);
                    }

                    return new OauthReply(response.StatusCode, Encoding.UTF8.GetString(body), response.Content.Headers.ContentType?.MediaType,
                        Challenges(response.Headers.WwwAuthenticate), Nonce(response));
                }
            }
            catch (HttpRequestException ex)
            {
                throw new OauthClientException($"Couldn't reach {Describe(target)}: {ServerText.Printable(ex.Message)}", ex);
            }
            catch (IOException ex)
            {
                throw new OauthClientException($"{Describe(target)}'s reply was cut off: {ServerText.Printable(ex.Message)}", ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new OauthClientException($"{Describe(target)} didn't answer in time.", ex);
            }
        }
    }

    /// <summary>Reads the body as JSON into <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The shape expected.</typeparam>
    /// <param name="what">What the body is, for the error message.</param>
    /// <returns>The value.</returns>
    /// <exception cref="OauthClientException">The body isn't JSON of that shape.</exception>
    public T Read<T>(string what) where T : class
    {
        try
        {
            T? value = JsonSerializer.Deserialize<T>(Body);
            if (value is not null)
            {
                return value;
            }
        }
        catch (JsonException)
        {
        }

        throw new OauthClientException($"The {what} wasn't the JSON expected.", Status);
    }

    /// <summary>The OAuth <c>error</c> member of a JSON body, or the <c>code</c> member of a resource's problem body, or null.</summary>
    public string? ErrorCode => ServerTextOrNull(Member("error") ?? Member("code"));

    /// <summary>The <c>error_description</c> member of a JSON body, or the <c>message</c> member of a resource's problem body, or null.</summary>
    public string? ErrorDescription => ServerTextOrNull(Member("error_description") ?? Member("message"))?.TrimEnd('.');

    /// <summary>A description safe to show: the status and the body's length, never the body (it can hold tokens).</summary>
    /// <returns>The description.</returns>
    public override string ToString() => $"OauthReply {{ Status = {(int)Status}, ContentType = {ContentType}, Body = {Body.Length} chars }}";

    /// <summary>
    /// Whether the server asked for a DPoP nonce (RFC 9449 section 8): a 400 <c>use_dpop_nonce</c> from a token
    /// endpoint, or a 401 whose challenge carries <c>error="use_dpop_nonce"</c> from a resource.
    /// </summary>
    public bool AsksForNonce => DpopNonce is not null
        && ((Status == HttpStatusCode.BadRequest && ErrorCode == "use_dpop_nonce")
            || (Status == HttpStatusCode.Unauthorized && WwwAuthenticate is not null && WwwAuthenticate.Contains("error=\"use_dpop_nonce\"", StringComparison.Ordinal)));

    /// <summary>A parameter of the <c>WWW-Authenticate</c> challenge, such as <c>resource_metadata</c>, or null.</summary>
    /// <param name="name">The parameter's name.</param>
    /// <returns>Its value, unquoted.</returns>
    public string? ChallengeParameter(string name)
    {
        if (WwwAuthenticate is null)
        {
            return null;
        }

        string marker = name + "=\"";
        int start = WwwAuthenticate.IndexOf(marker, StringComparison.Ordinal);
        while (start > 0 && WwwAuthenticate[start - 1] != ' ' && WwwAuthenticate[start - 1] != ',')
        {
            start = WwwAuthenticate.IndexOf(marker, start + 1, StringComparison.Ordinal);
        }

        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        int end = WwwAuthenticate.IndexOf('"', start);
        return end < 0 ? null : WwwAuthenticate.Substring(start, end - start);
    }

    private string? Member(string name)
    {
        if (string.IsNullOrWhiteSpace(Body))
        {
            return null;
        }

        try
        {
            using (JsonDocument document = JsonDocument.Parse(Body))
            {
                return document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty(name, out JsonElement value)
                    && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Challenges(HttpHeaderValueCollection<AuthenticationHeaderValue> challenges)
    {
        return challenges.Count == 0 ? null : string.Join(", ", challenges.Select(challenge => challenge.ToString()));
    }

    private static string? Nonce(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("DPoP-Nonce", out IEnumerable<string>? values))
        {
            return null;
        }

        string? nonce = values.FirstOrDefault();
        return nonce is null || nonce.Length == 0 || nonce.Length > MaxNonceLength || nonce.Any(c => c < '!' || c > '~') ? null : nonce;
    }

    private static string? ServerTextOrNull(string? text) => text is null ? null : ServerText.Printable(text);

    private static string Describe(Uri? target) => target is null ? "The server" : target.GetLeftPart(UriPartial.Authority);
}
