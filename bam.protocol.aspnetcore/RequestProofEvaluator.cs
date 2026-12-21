using System.Globalization;
using Bam.Protocol.Profile;
using Bam.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// Checks a request's proof of key possession. The <c>X-Bam-Body-Signature</c> must verify, against the actor's
/// registered ECC key, over the <see cref="CanonicalRequest"/> built from this request: its method, the path and
/// query exactly as on the request line, the <c>X-Bam-Timestamp</c> and <c>X-Bam-Proof-Nonce</c> headers, and the
/// SHA-256 of the raw body bytes. The timestamp must be within <see cref="ActorAuthenticationOptions.RequestProofMaxAge"/>
/// of now, and the nonce must not have been used by the same key while the proof could still be accepted. A captured
/// proof therefore works only for the request it was made for, once, and only for a few minutes (bam.protocol#46).
/// <see cref="RequestProofEndpointFilter"/> calls this for minimal-API endpoints; a proxy or MVC host resolves it and
/// calls <see cref="EvaluateAsync"/> from its own pipeline.
/// </summary>
public sealed class RequestProofEvaluator
{
    /// <summary>The longest <see cref="ActorAuthenticationOptions.RequestProofMaxAge"/> accepted.</summary>
    public static readonly TimeSpan MaximumMaxAge = TimeSpan.FromDays(1);

    /// <summary>The longest <see cref="ActorAuthenticationOptions.RequestProofRetryAfter"/> accepted.</summary>
    public static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromHours(1);

    private readonly IRequestProof _proof;
    private readonly IRequestProofNonceStore _nonces;
    private readonly ActorAuthenticationOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _lastCapacityWarning = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _lastVersion1Warning = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.Ordinal);
    private readonly HashSet<int> _acceptedVersions;
    private readonly string[] _audiences = Array.Empty<string>();
    private long _lastUnavailableError = long.MinValue;

    /// <summary>Creates the evaluator.</summary>
    /// <param name="proof">Verifies signatures.</param>
    /// <param name="nonces">Remembers used nonces.</param>
    /// <param name="options">Carries <see cref="ActorAuthenticationOptions.RequestProofMaxAge"/>.</param>
    /// <param name="clock">The time source; the system clock when null.</param>
    /// <param name="logger">Receives a warning when the nonce store refuses a proof for capacity; optional.</param>
    /// <exception cref="InvalidOperationException">
    /// The maximum age is not positive or exceeds <see cref="MaximumMaxAge"/>;
    /// <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> is out of range; the retry-after is not positive or
    /// exceeds <see cref="MaximumRetryAfter"/>; <see cref="ActorAuthenticationOptions.AcceptedProofVersions"/>
    /// lists a version other than 1 or 2 (unset means 1); or it includes 2 and the audiences are not exactly one of
    /// <see cref="ActorAuthenticationOptions.RequestProofAudience"/> or <see cref="ActorAuthenticationOptions.RequestProofAudiences"/>,
    /// each entry an origin, with no two the same once canonical.
    /// </exception>
    public RequestProofEvaluator(IRequestProof proof, IRequestProofNonceStore nonces, ActorAuthenticationOptions options, TimeProvider? clock = null, ILogger<RequestProofEvaluator>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(proof);
        ArgumentNullException.ThrowIfNull(nonces);
        ArgumentNullException.ThrowIfNull(options);
        if (options.RequestProofMaxAge <= TimeSpan.Zero || options.RequestProofMaxAge > MaximumMaxAge)
        {
            throw new InvalidOperationException("ActorAuth:RequestProofMaxAge must be positive and at most one day.");
        }

        string? bodyLimitProblem = options.MaxRequestBodyBytesProblem();
        if (bodyLimitProblem is not null)
        {
            throw new InvalidOperationException(bodyLimitProblem);
        }

        if (options.RequestProofRetryAfter <= TimeSpan.Zero || options.RequestProofRetryAfter > MaximumRetryAfter)
        {
            throw new InvalidOperationException("ActorAuth:RequestProofRetryAfter must be positive and at most one hour (write it as hh:mm:ss; a bare number is read as days).");
        }

        IReadOnlyList<int> versions = options.ProofVersionsInEffect();
        if (versions.Any(v => !CanonicalRequest.KnownVersions.Contains(v)))
        {
            throw new InvalidOperationException("ActorAuth:AcceptedProofVersions may list only 1 and 2.");
        }

        _acceptedVersions = new HashSet<int>(versions);
        if (_acceptedVersions.Contains(2))
        {
            _audiences = ConfiguredAudiences(options);
        }

        _proof = proof;
        _nonces = nonces;
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>
    /// Verifies the request's proof. The body is read from the start and rewound, so the request must be buffered
    /// (<see cref="ActorAuthenticationMiddleware"/> enables buffering). The nonce is recorded only once the signature
    /// verifies, so unsigned or forged requests can neither fill the nonce store nor burn a genuine proof's nonce.
    /// </summary>
    /// <param name="request">The request carrying the body and the proof headers.</param>
    /// <param name="eccPublicKeyPem">The actor's registered ECC public key, or null when it has none.</param>
    /// <returns>
    /// Success, or a failure with a reason that names no handle or key and a <see cref="RequestProofResult.Failure"/>
    /// kind: <see cref="RequestProofFailure.Invalid"/> for the proof itself, <see cref="RequestProofFailure.Unavailable"/>
    /// for a nonce-store outage, <see cref="RequestProofFailure.Capacity"/> for a store at its total limit,
    /// <see cref="RequestProofFailure.KeyQuota"/> for a signing key at its own limit,
    /// <see cref="RequestProofFailure.Version"/> for a proof version the host doesn't accept, and
    /// <see cref="RequestProofFailure.BodyTooLarge"/> for a body over the limit, declared or found while reading.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// The client aborted the request (<c>RequestAborted</c>) before or while the nonce store was asked. The nonce is
    /// not spent in that case: a store checks the token before it writes, and the default
    /// <see cref="IRequestProofNonceStore.TryClaimAsync"/> checks it before the claim.
    /// </exception>
    public async Task<RequestProofResult> EvaluateAsync(HttpRequest request, string? eccPublicKeyPem)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? signature = request.Headers[Headers.BodySignature].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(signature))
        {
            return RequestProofResult.Failed($"Request proof required: {Headers.BodySignature} header missing.");
        }

        if (string.IsNullOrWhiteSpace(eccPublicKeyPem))
        {
            return RequestProofResult.Failed("Request proof required but the caller has no registered ECC key.");
        }

        string? timestampText = request.Headers[CanonicalRequest.TimestampHeader].FirstOrDefault();
        if (!long.TryParse(timestampText, NumberStyles.None, CultureInfo.InvariantCulture, out long timestamp))
        {
            return RequestProofResult.Failed($"Request proof required: {CanonicalRequest.TimestampHeader} header missing or not Unix seconds.");
        }

        string? nonce = request.Headers[CanonicalRequest.NonceHeader].FirstOrDefault();
        if (!CanonicalRequest.IsWellFormedNonce(nonce))
        {
            return RequestProofResult.Failed($"Request proof required: {CanonicalRequest.NonceHeader} header missing or malformed.");
        }

        string? versionText = request.Headers[CanonicalRequest.ProofVersionHeader].FirstOrDefault();
        int proofVersion;
        if (versionText is null)
        {
            proofVersion = 1;
        }
        else if (versionText == "1" || versionText == "2")
        {
            proofVersion = versionText[0] - '0';
        }
        else
        {
            return RequestProofResult.Failed($"Request proof failed: {CanonicalRequest.ProofVersionHeader} must be 1 or 2.");
        }

        if (!_acceptedVersions.Contains(proofVersion))
        {
            return RequestProofResult.Failed($"Request proof refused: this host does not accept version {proofVersion} proofs; it accepts {AcceptedVersionsText()} (see {CanonicalRequest.AcceptedVersionsHeader}). Change the client's configured proof version; never lower it because a host asked.", RequestProofFailure.Version);
        }

        DateTimeOffset now = _clock.GetUtcNow();
        DateTimeOffset signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(timestamp);
        }
        catch (ArgumentOutOfRangeException)
        {
            return RequestProofResult.Failed("Request proof failed: the timestamp is out of range.");
        }

        if (signedAt < now - _options.RequestProofMaxAge || signedAt > now + _options.RequestProofMaxAge)
        {
            return RequestProofResult.Failed("Request proof failed: the timestamp is outside the accepted window.");
        }

        string requestTarget = RequestTarget(request);
        if (!CanonicalRequest.IsOriginForm(requestTarget))
        {
            // An absolute-form or fragment-bearing target is reduced by the server's own rules, which need not match
            // any split done here; refusing it keeps the signed path the routed path.
            return RequestProofResult.Failed("Request proof failed: only an origin-form request target can carry a proof.");
        }

        string? audience = null;
        if (proofVersion == 2)
        {
            audience = AudienceFor(request, out string reached);
            if (audience is null)
            {
                // Refused before the signature is checked and long before the nonce: nothing is spent, and the same
                // headers still verify at the host they were signed for. Naming the origin the request reached the host
                // as tells an operator behind a proxy whether the original scheme and host are being forwarded.
                return RequestProofResult.Failed($"Request proof failed: this request reached the host as {reached}, which is not an origin this host answers to ({AudiencesText()}). A proof can only be signed for one of those; behind a proxy, forward the original scheme and host.");
            }
        }

        KeyValuePair<string, string> target = CanonicalRequest.SplitTarget(requestTarget);
        string? bodyDigest = await DigestBodyAsync(request).ConfigureAwait(false);
        if (bodyDigest is null)
        {
            return RequestProofResult.Failed($"Request proof failed: the body is larger than {_options.MaxRequestBodyBytes} bytes (ActorAuth:MaxRequestBodyBytes).", RequestProofFailure.BodyTooLarge);
        }
        string canonical;
        try
        {
            canonical = CanonicalRequest.Compose(proofVersion, audience, request.Method, target.Key, target.Value, timestamp, nonce!, bodyDigest);
        }
        catch (ArgumentException)
        {
            return RequestProofResult.Failed("Request proof failed: the request line cannot be put in canonical form.");
        }
        string? algorithm = request.Headers[Headers.BodySignatureAlgorithm].FirstOrDefault();
        if (!_proof.Verify(canonical, signature, algorithm, eccPublicKeyPem))
        {
            return proofVersion == 2
                ? RequestProofResult.Failed($"Request proof failed: the signature does not verify over this request for this host's audience ({audience}) with the registered ECC key. A proof signed for another host fails here.")
                : RequestProofResult.Failed("Request proof failed: the signature does not verify over this request with the registered ECC key.");
        }

        string scope = PublicKeyFingerprint.Of(eccPublicKeyPem) ?? eccPublicKeyPem;
        NonceClaimResult claim;
        try
        {
            // Awaited with the request's own token, so a shared store neither holds a thread while it waits nor keeps
            // working for a client that has gone (bam.protocol#59).
            claim = await _nonces.TryClaimAsync(scope, nonce!, signedAt + _options.RequestProofMaxAge, now, request.HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && request.HttpContext.RequestAborted.IsCancellationRequested))
        {
            // A store that cannot say whether the nonce is new must not let the proof through: fail closed. That includes a
            // store's own timeout surfacing as OperationCanceledException; only the client aborting the request propagates.
            ErrorUnavailable(now, exception);
            return RequestProofResult.Failed(UnavailableReason, RequestProofFailure.Unavailable);
        }

        switch (claim)
        {
            case NonceClaimResult.Claimed:
                if (proofVersion == 1 && _acceptedVersions.Contains(2))
                {
                    WarnVersion1(scope, now);
                }

                return RequestProofResult.Verified;
            case NonceClaimResult.AlreadyUsed:
                return RequestProofResult.Failed("Request proof failed: the nonce was already used.");
            case NonceClaimResult.Unavailable:
                ErrorUnavailable(now, null);
                return RequestProofResult.Failed(UnavailableReason, RequestProofFailure.Unavailable);
            case NonceClaimResult.KeyFull:
                WarnAtCapacity(scope, "per-key (ActorAuth:RequestProofNoncesPerKey)", now);
                return RequestProofResult.Failed(CapacityReason, RequestProofFailure.KeyQuota);
            case NonceClaimResult.StoreFull:
                WarnAtCapacity(scope, "total (ActorAuth:RequestProofNonceCapacity)", now);
                return RequestProofResult.Failed(CapacityReason, RequestProofFailure.Capacity);
            default:
                // A value this evaluator does not know cannot be read as "claimed": fail closed, as for an outage. The
                // logged exception names the value, for whoever debugs a store built against a newer enum.
                ErrorUnavailable(now, new InvalidOperationException($"The nonce store answered with a claim result this host does not know ({(int)claim})."));
                return RequestProofResult.Failed(UnavailableReason, RequestProofFailure.Unavailable);
        }
    }

    /// <summary>
    /// Reads and checks the configured audiences: exactly one of the single setting and the list, each an origin, no
    /// two the same once canonical. Returned in canonical form, in the order configured.
    /// </summary>
    private static string[] ConfiguredAudiences(ActorAuthenticationOptions options)
    {
        bool single = !string.IsNullOrWhiteSpace(options.RequestProofAudience);
        bool list = options.RequestProofAudiences is { Count: > 0 };
        if (single && list)
        {
            throw new InvalidOperationException("Set ActorAuth:RequestProofAudience or ActorAuth:RequestProofAudiences, not both.");
        }

        if (!single && !list)
        {
            throw new InvalidOperationException("ActorAuth:AcceptedProofVersions includes 2, so ActorAuth:RequestProofAudience must be this host's origin, for example https://www.bamapps.net (no path, query or fragment), or ActorAuth:RequestProofAudiences must list its origins.");
        }

        IEnumerable<string?> configured = single ? new string?[] { options.RequestProofAudience } : (IEnumerable<string?>)options.RequestProofAudiences!;
        List<string> audiences = new List<string>();
        foreach (string? entry in configured)
        {
            if (!CanonicalRequest.TryCanonicalOrigin(entry, out string? canonical))
            {
                throw new InvalidOperationException(single
                    ? "ActorAuth:AcceptedProofVersions includes 2, so ActorAuth:RequestProofAudience must be this host's origin, for example https://www.bamapps.net (no path, query or fragment)."
                    : "Every entry in ActorAuth:RequestProofAudiences must be an origin, for example https://www.bamapps.net (no path, query or fragment).");
            }

            if (audiences.Contains(canonical!, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"ActorAuth:RequestProofAudiences lists {canonical} more than once (compared in canonical form).");
            }

            audiences.Add(canonical!);
        }

        return audiences.ToArray();
    }

    /// <summary>
    /// The audience a version 2 proof on this request must be signed for. With one configured audience, that one,
    /// whatever the request says. With several, the entry equal to the origin built from the request's scheme and
    /// <c>Host</c> header, or null when there is none: the request only chooses among configured origins, never adds one.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="reached">
    /// For a refusal message: the canonical origin the request reached the host as, or a description when there is none.
    /// Only a canonical origin is echoed, which is plain ASCII with no spaces, so a crafted Host header can't put text of
    /// its choosing in the reason.
    /// </param>
    private string? AudienceFor(HttpRequest request, out string reached)
    {
        reached = string.Empty;
        if (_audiences.Length == 1)
        {
            return _audiences[0];
        }

        if (!request.Host.HasValue || string.IsNullOrEmpty(request.Scheme))
        {
            reached = "a request with no Host header";
            return null;
        }

        if (!CanonicalRequest.TryCanonicalOrigin(request.Scheme + "://" + request.Host.Value, out string? origin))
        {
            reached = "an invalid origin";
            return null;
        }

        reached = origin!;
        return _audiences.FirstOrDefault(a => string.Equals(a, origin, StringComparison.Ordinal));
    }

    private string AudiencesText()
    {
        return string.Join(", ", _audiences);
    }

    private string AcceptedVersionsText()
    {
        return string.Join(" and ", _acceptedVersions.OrderBy(v => v).Select(v => v.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// Logs, at Warning and at most once an hour per key, that a key still signs version 1 proofs while this host also
    /// accepts version 2, so the keys that haven't moved can be found before version 1 is turned off.
    /// </summary>
    private void WarnVersion1(string scope, DateTimeOffset now)
    {
        if (_logger is null)
        {
            return;
        }

        long tick = now.UtcTicks;
        long last = _lastVersion1Warning.GetOrAdd(scope, long.MinValue);
        if (last != long.MinValue && tick - last < TimeSpan.TicksPerHour)
        {
            return;
        }

        if (_lastVersion1Warning.TryUpdate(scope, tick, last))
        {
            _logger.LogWarning("Request proof accepted in version 1 from signing key {KeyFingerprint}; this host also accepts version 2 (audience {Audience}). Move the client to version 2 before version 1 is turned off.", scope, AudiencesText());
        }
    }

    private const string UnavailableReason = "Request proof refused: the host cannot verify this proof right now; retry later.";

    private const string CapacityReason = "Request proof refused: the host cannot record another proof for this key right now; retry later.";

    /// <summary>
    /// Logs, at Error and at most once a minute, that the nonce store could not record a nonce, so an outage of a shared
    /// store is visible without flooding the log. Names the store type and the exception, never the nonce or the key.
    /// </summary>
    private void ErrorUnavailable(DateTimeOffset now, Exception? exception)
    {
        if (_logger is null)
        {
            return;
        }

        long tick = now.UtcTicks;
        long last = Interlocked.Read(ref _lastUnavailableError);
        if (last != long.MinValue && tick - last < TimeSpan.TicksPerMinute)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastUnavailableError, tick, last) == last)
        {
            _logger.LogError(exception, "Request proofs are being refused: the nonce store {Store} is unavailable. Proofs fail closed until it recovers.", _nonces.GetType().FullName);
        }
    }

    /// <summary>
    /// Logs a capacity refusal at Warning, naming the signing key's fingerprint and the bound that tripped, at most once a
    /// minute per key, so a key at its limit cannot flood the log.
    /// </summary>
    private void WarnAtCapacity(string scope, string bound, DateTimeOffset now)
    {
        if (_logger is null)
        {
            return;
        }

        long tick = now.UtcTicks;
        long last = _lastCapacityWarning.GetOrAdd(scope, long.MinValue);
        if (last != long.MinValue && tick - last < TimeSpan.TicksPerMinute)
        {
            return;
        }

        if (_lastCapacityWarning.TryUpdate(scope, tick, last))
        {
            _logger.LogWarning("Request proof refused: the nonce store is at its {Bound} limit for signing key {KeyFingerprint}; raise the limit if this is legitimate load, or remove the key's admission if it is not.", bound, scope);
        }
    }

    /// <summary>
    /// The request target as it appeared on the request line, which is what the client signed. Falls back to the
    /// escaped path base, path and query when the server does not expose the raw target.
    /// </summary>
    private static string RequestTarget(HttpRequest request)
    {
        string? raw = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (!string.IsNullOrEmpty(raw))
        {
            return raw;
        }

        return request.PathBase.Add(request.Path).ToUriComponent() + request.QueryString.Value;
    }

    /// <summary>
    /// Digests the body, reading no more than <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> of it, so a
    /// host that calls the evaluator without <see cref="ActorAuthenticationMiddleware"/> in front is bounded too
    /// (bam.protocol#126). A declared length over the limit is refused without reading; an unbuffered body is wrapped
    /// in a <see cref="BoundedRequestBodyStream"/> and buffered with the same limit, so another reader can still re-read it.
    /// The digest itself always reads through a bounded wrapper as well: a body someone else buffered (with no limit)
    /// reports only what it has buffered so far as its length, so its length can't be trusted.
    /// </summary>
    /// <returns>The digest, or null when the body is over the limit.</returns>
    private async Task<string?> DigestBodyAsync(HttpRequest request)
    {
        long limit = _options.MaxRequestBodyBytes;
        if (request.ContentLength > limit)
        {
            return null;
        }

        if (!request.Body.CanSeek)
        {
            request.Body = new BoundedRequestBodyStream(request.Body, limit);
            request.EnableBuffering(bufferThreshold: 30 * 1024, bufferLimit: limit);
        }

        request.Body.Position = 0;
        string digest;
        try
        {
            // Not disposed: it doesn't own the body, and disposing it leaves the body alone anyway.
            BoundedRequestBodyStream bounded = new BoundedRequestBodyStream(request.Body, limit);
            digest = await CanonicalRequest.BodyDigestAsync(bounded).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return null;
        }

        request.Body.Position = 0;
        return digest;
    }
}
