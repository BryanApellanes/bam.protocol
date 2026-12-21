using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bam.Encryption;
using Bam.Protocol.Profile;
using Bam.Protocol.Sealed;

namespace Bam.Protocol.Client.Sealed;

/// <summary>
/// Opens a sealed session with a host, as spec/sealed-frames.md sections 1 to 4 say a client must (bam.protocol#116):
/// learns the host key and checks it against the pins, makes a fresh P-256 key, asks the host for a session with a
/// version 2 request proof, builds the transcript from its own configured audience, verifies the host key's signature
/// over it before deriving anything, and only then derives the frame keys.
/// </summary>
/// <remarks>
/// Every request the opener sends goes through the given <see cref="IBamClientRequestDecorator"/>, which must sign
/// <c>BAM-REQUEST-PROOF-2</c> proofs (an <see cref="ActorAuthRequestDecorator"/> with <c>ProofVersion = 2</c>). A host
/// refuses version 1 here, so the opener checks before it sends. Redirects are refused, not followed: the session
/// request carries the bearer token. A supplied <see cref="HttpClient"/> must not follow redirects either; an answer
/// that came from another address than the one asked is refused.
/// </remarks>
public sealed partial class SealedSessionOpener : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // DateTimeOffset.MaxValue in Unix seconds; a larger expiry is refused rather than thrown on.
    private const long MaxUnixSeconds = 253402300799;

    // The most of an answer the opener reads: the host-key and session answers are a few hundred bytes.
    private const int MaxResponseBodyBytes = 64 * 1024;

    // Bounds on the settings, so the expiry check can't overflow and a negative skew can't tighten it past the spec.
    private static readonly TimeSpan LongestSessionLifetime = TimeSpan.FromDays(1);
    private static readonly TimeSpan LargestClockSkew = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _serverKeyEndpoint;
    private readonly Uri _sessionEndpoint;
    private readonly HashSet<string> _pins;
    private readonly TimeSpan _maximumSessionLifetime;
    private readonly TimeSpan _clockSkew;
    private readonly TimeProvider _clock;
    private readonly IBamClientRequestDecorator _decorator;
    private readonly string _actorKeyFingerprint;
    private readonly string _audience;

    /// <summary>Creates an opener.</summary>
    /// <param name="host">The host's address. Only its origin is used.</param>
    /// <param name="decorator">Adds the bearer token and a version 2 request proof to the session request.</param>
    /// <param name="actorKeyFingerprint">The fingerprint of the actor's registered key, the <c>kfp</c> claim of its server token.</param>
    /// <param name="options">Settings; null uses the defaults.</param>
    /// <param name="http">The client to send with; null makes one that doesn't follow redirects. A supplied client must not follow redirects (an answer from another address is refused), and is not disposed.</param>
    public SealedSessionOpener(Uri host, IBamClientRequestDecorator decorator, string actorKeyFingerprint, SealedSessionOpenerOptions? options = null, HttpClient? http = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(decorator);
        if (!host.IsAbsoluteUri)
        {
            throw new ArgumentException("The host address must be absolute.", nameof(host));
        }

        if (!PublicKeyFingerprint.IsCanonical(actorKeyFingerprint))
        {
            throw new ArgumentException("The actor key fingerprint must be 64 lower-case hex characters.", nameof(actorKeyFingerprint));
        }

        if (!string.IsNullOrEmpty(host.UserInfo))
        {
            throw new ArgumentException("The host address must not carry a user name or password.", nameof(host));
        }

        // The settings are copied here, so a change to the options object later can't undo these checks.
        SealedSessionOpenerOptions settings = options ?? new SealedSessionOpenerOptions();
        _decorator = decorator;
        _actorKeyFingerprint = actorKeyFingerprint;
        _audience = CanonicalRequest.CanonicalOrigin(settings.Audience ?? DefaultAudience(host));
        if (settings.MaximumSessionLifetime <= TimeSpan.Zero || settings.MaximumSessionLifetime > LongestSessionLifetime)
        {
            throw new ArgumentException($"The maximum session lifetime must be positive and no more than {LongestSessionLifetime}.", nameof(options));
        }

        if (settings.ClockSkew < TimeSpan.Zero || settings.ClockSkew > LargestClockSkew)
        {
            throw new ArgumentException($"The clock skew must be between zero and {LargestClockSkew}.", nameof(options));
        }

        _maximumSessionLifetime = settings.MaximumSessionLifetime;
        _clockSkew = settings.ClockSkew;
        _clock = settings.Clock ?? throw new ArgumentException("The clock must not be null.", nameof(options));
        Uri origin = new Uri(host.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped));
        _serverKeyEndpoint = EndpointOn(origin, settings.ServerKeyPath, "server key");
        _sessionEndpoint = EndpointOn(origin, settings.SessionPath, "session");
        _pins = new HashSet<string>(settings.PinnedHostKeys, StringComparer.Ordinal);
        foreach (string pin in _pins)
        {
            if (!PublicKeyFingerprint.IsCanonical(pin))
            {
                throw new ArgumentException($"The pinned host key '{pin}' is not 64 lower-case hex characters.", nameof(options));
            }
        }

        if (http is null)
        {
            _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            _ownsHttp = true;
        }
        else
        {
            _http = http;
        }
    }

    /// <summary>Gets the audience line the transcript is built with: the host's canonical origin.</summary>
    public string Audience => _audience;

    /// <summary>Opens and verifies a new session. Each call makes a new key pair; a session key pair is never reused.</summary>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>The verified session.</returns>
    /// <exception cref="SealedSessionException">The host refused, or answered with something the client can't trust.</exception>
    /// <exception cref="InvalidOperationException">The decorator signed the session request with a proof version other than 2.</exception>
    /// <exception cref="TimeoutException">The host didn't finish an answer, body included, within the client's <see cref="HttpClient.Timeout"/>.</exception>
    public async Task<SealedSession> OpenAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<HostKey> trusted = await WithinTimeoutAsync(GetTrustedHostKeysAsync, "host-key", cancellationToken).ConfigureAwait(false);
        using EphemeralEcdh clientKey = EphemeralEcdh.Generate();
        string clientPublicKey = SealedPublicKey.Encode(clientKey.PublicKeySpki);
        SessionAnswer answer = await WithinTimeoutAsync(token => RequestSessionAsync(clientPublicKey, token), "session", cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = _clock.GetUtcNow();

        if (answer.SessionId is null || !SessionIdPattern().IsMatch(answer.SessionId))
        {
            throw new SealedSessionException("The host's session answer has no session id of 32 lower-case hex characters.", 0);
        }

        if (!SealedPublicKey.TryDecode(answer.ServerPublicKey, out byte[] serverSpki))
        {
            throw new SealedSessionException("The host's session key is not a P-256 key in the named-curve, uncompressed encoding.", 0);
        }

        if (string.Equals(answer.ServerPublicKey, clientPublicKey, StringComparison.Ordinal))
        {
            throw new SealedSessionException("The host answered with the client's own session key.", 0);
        }

        if (answer.Expires is null || answer.Expires.Value <= 0 || answer.Expires.Value > MaxUnixSeconds)
        {
            throw new SealedSessionException("The host's session answer has no usable expiry.", 0);
        }

        DateTimeOffset expires = DateTimeOffset.FromUnixTimeSeconds(answer.Expires.Value);
        if (expires <= now)
        {
            throw new SealedSessionException($"The session expired at {expires:O}, at or before {now:O}. Check the host's clock.", 0);
        }

        if (expires > now + _maximumSessionLifetime + _clockSkew)
        {
            throw new SealedSessionException($"The session would last until {expires:O}, more than {_maximumSessionLifetime} from {now:O}.", 0);
        }

        byte[] transcript = SealedSessionTranscript.Build(
            _audience, _actorKeyFingerprint, answer.SessionId, clientPublicKey, answer.ServerPublicKey!, answer.Expires.Value);
        HostKey? signer = trusted.FirstOrDefault(key => SealedSessionTranscript.VerifySignature(transcript, answer.Signature, key.Spki));
        if (signer is null)
        {
            throw new SealedSessionException(
                _pins.Count > 0
                    ? "The session's signature does not verify with a pinned host key. Do not use the session."
                    : "The session's signature does not verify with the host key the host publishes. Do not use the session.",
                0);
        }

        EcdhAgreementResult agreed = clientKey.Agree(serverSpki);
        if (!agreed.Succeeded)
        {
            throw new SealedSessionException($"The session keys could not be agreed: {agreed.Reason}", 0);
        }

        SealedFrameKeys keys;
        using (EcdhAgreement agreement = agreed.Agreement!)
        {
            keys = SealedFrameKeys.Derive(agreement, transcript);
        }

        return new SealedSession(new SealedChannel(answer.SessionId, keys, SealedChannelRole.Client), expires, signer.Fingerprint);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private async Task<IReadOnlyList<HostKey>> GetTrustedHostKeysAsync(CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, _serverKeyEndpoint);
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        RefuseRedirect(response, _serverKeyEndpoint, "host-key");
        if (!response.IsSuccessStatusCode)
        {
            throw new SealedSessionException($"The host did not publish its key ({(int)response.StatusCode}).", (int)response.StatusCode);
        }

        ServerKeyAnswer? answer = await ReadJsonAsync<ServerKeyAnswer>(response, "host-key", cancellationToken).ConfigureAwait(false);
        List<HostKey> published = new List<HostKey>();
        foreach (PublishedKey? key in new[] { answer?.Current, answer?.Next })
        {
            // The fingerprint field is not trusted: it is computed from the key itself.
            if (key is not null && SealedPublicKey.TryDecode(key.PublicKey, out byte[] spki))
            {
                published.Add(new HostKey(spki, Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant()));
            }
        }

        if (published.Count == 0)
        {
            throw new SealedSessionException("The host published no P-256 key in the expected encoding.", (int)response.StatusCode);
        }

        if (_pins.Count == 0)
        {
            return published;
        }

        List<HostKey> pinned = published.Where(key => _pins.Contains(key.Fingerprint)).ToList();
        if (pinned.Count == 0)
        {
            throw new SealedSessionException(
                "None of the keys the host publishes is pinned. Someone may be standing in for the host, or the host changed keys; ask its operator for the new fingerprint.",
                (int)response.StatusCode);
        }

        return pinned;
    }

    private async Task<SessionAnswer> RequestSessionAsync(string clientPublicKey, CancellationToken cancellationToken)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new SessionRequest(clientPublicKey), JsonOptions);
        Uri endpoint = _sessionEndpoint;
        for (int attempt = 0; ; attempt++)
        {
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new ByteArrayContent(body),
            };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            await _decorator.DecorateAsync(request, body, cancellationToken).ConfigureAwait(false);
            if (!request.Headers.TryGetValues(CanonicalRequest.ProofVersionHeader, out IEnumerable<string>? versions)
                || !versions.Contains("2", StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    "A session request needs a BAM-REQUEST-PROOF-2 proof, and the decorator signed another version. Set ProofVersion = 2 on the decorator's options.");
            }

            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            RefuseRedirect(response, endpoint, "session");
            if (attempt == 0 && await _decorator.ShouldResendAsync(request, response, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                // The host does not say which of its checks failed.
                throw new SealedSessionException($"The host refused to open a session ({(int)response.StatusCode}).", (int)response.StatusCode);
            }

            SessionAnswer? answer = await ReadJsonAsync<SessionAnswer>(response, "session", cancellationToken).ConfigureAwait(false);
            return answer ?? throw new SealedSessionException("The host's session answer was empty.", (int)response.StatusCode);
        }
    }

    // HttpClient.Timeout covers a headers-only send only up to the headers, so each endpoint call, body included, gets its
    // own deadline at that timeout: a host that stalls mid-body can't hold the open call. As ActorEnrollmentClient does.
    private async Task<T> WithinTimeoutAsync<T>(Func<CancellationToken, Task<T>> call, string endpoint, CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_http.Timeout != Timeout.InfiniteTimeSpan)
        {
            deadline.CancelAfter(_http.Timeout);
        }

        try
        {
            return await call(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The host didn't finish its {endpoint} answer within {_http.Timeout}.");
        }
    }

    private static void RefuseRedirect(HttpResponseMessage response, Uri sent, string endpoint)
    {
        int status = (int)response.StatusCode;
        if (status >= 300 && status < 400)
        {
            throw new SealedSessionException(
                $"The host's {endpoint} endpoint answered with a redirect ({status}). It is not followed; configure the address the host answers on.",
                status);
        }

        Uri? answeredFrom = response.RequestMessage?.RequestUri;
        if (answeredFrom == null || Uri.Compare(answeredFrom, sent, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.Ordinal) != 0)
        {
            // A supplied client followed a redirect: the answer (and, for a 307 or 308, the signed request) went elsewhere.
            throw new SealedSessionException(
                $"The host's {endpoint} answer came from another address than the one asked; a supplied HttpClient must not follow redirects.",
                status);
        }
    }

    private static Uri EndpointOn(Uri origin, string path, string name)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException($"The {name} path must not be empty.", "options");
        }

        Uri endpoint = new Uri(origin, path);
        if (Uri.Compare(endpoint, origin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0
            || !string.IsNullOrEmpty(endpoint.UserInfo))
        {
            // An absolute or scheme-relative path would send the session request, and its signed proof, to another origin.
            throw new ArgumentException($"The {name} path must resolve to a path on the host's own origin.", "options");
        }

        return endpoint;
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, string endpoint, CancellationToken cancellationToken)
        where T : class
    {
        byte[]? json = await BoundedResponseReader.ReadAsync(response, MaxResponseBodyBytes, cancellationToken).ConfigureAwait(false);
        if (json is null)
        {
            throw new SealedSessionException($"The host's {endpoint} answer is longer than {MaxResponseBodyBytes} bytes.", (int)response.StatusCode);
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException malformed)
        {
            throw new SealedSessionException($"The host's {endpoint} answer was not the expected JSON.", (int)response.StatusCode, malformed);
        }
    }

    // As the decorator's default proof audience: the xn-- form of an internationalised host, IPv6 in brackets, no
    // default port. CanonicalRequest.CanonicalOrigin then lower-cases and checks it.
    private static string DefaultAudience(Uri host)
    {
        string name = host.HostNameType == UriHostNameType.IPv6 ? host.Host : host.IdnHost;
        return host.IsDefaultPort
            ? host.Scheme + "://" + name
            : host.Scheme + "://" + name + ":" + host.Port.ToString(CultureInfo.InvariantCulture);
    }

    // \z, not $: $ also matches before a final line break, so "<32 hex>\n" would pass.
    [GeneratedRegex("^[0-9a-f]{32}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SessionIdPattern();

    private sealed record HostKey(byte[] Spki, string Fingerprint);

    private sealed record PublishedKey(string? PublicKey, string? Fingerprint);

    private sealed record ServerKeyAnswer(PublishedKey? Current, PublishedKey? Next);

    private sealed record SessionRequest(string ClientPublicKey);

    private sealed record SessionAnswer(string? SessionId, string? ServerPublicKey, long? Expires, string? Signature);
}
