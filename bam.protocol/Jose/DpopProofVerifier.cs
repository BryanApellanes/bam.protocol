using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bam.Protocol.Accounts;

namespace Bam.Protocol;

/// <summary>
/// Verifies a DPoP proof (RFC 9449) for one request, and claims its <c>jti</c> once in the
/// <see cref="IRequestProofNonceStore"/> under the scope <c>dpop:</c> plus the key's thumbprint (bam.protocol#315). Used by
/// the OIDC token endpoint (bam.useraccounts#111) and by resource servers such as bambot's MCP endpoint
/// (threeheadz-tracker#85). Every check runs before the claim, so a refused proof never uses up its <c>jti</c>.
/// </summary>
public sealed class DpopProofVerifier
{
    /// <summary>
    /// The <c>typ</c> a DPoP proof's header must carry.
    /// </summary>
    public const string ProofType = "dpop+jwt";

    /// <summary>
    /// The prefix of the nonce-store scope a DPoP <c>jti</c> is claimed under; the key's thumbprint follows it.
    /// </summary>
    public const string NonceScopePrefix = "dpop:";

    /// <summary>
    /// The longest <c>jti</c> accepted.
    /// </summary>
    public const int MaxJtiLength = 256;

    private readonly IRequestProofNonceStore _nonces;
    private readonly TimeProvider _time;
    private readonly DpopProofOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="DpopProofVerifier"/> class.
    /// </summary>
    /// <param name="nonces">Records each proof's <c>jti</c> as used.</param>
    /// <param name="time">The clock.</param>
    /// <param name="options">The time limits; the defaults when null.</param>
    public DpopProofVerifier(IRequestProofNonceStore nonces, TimeProvider time, DpopProofOptions? options = null)
    {
        _nonces = nonces ?? throw new ArgumentNullException(nameof(nonces));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _options = options ?? new DpopProofOptions();
    }

    /// <summary>
    /// Verifies a proof for a request.
    /// </summary>
    /// <param name="proofJws">The <c>DPoP</c> header's value.</param>
    /// <param name="method">The request's HTTP method.</param>
    /// <param name="requestUri">The request's absolute URI, as the server sees it from outside.</param>
    /// <param name="accessToken">
    /// The access token the request presents, or null at the token endpoint. When given, the proof must carry its hash
    /// as <c>ath</c>.
    /// </param>
    /// <param name="cancellationToken">The request's abort token, passed to the nonce store.</param>
    /// <returns>The result.</returns>
    public async ValueTask<DpopProofResult> VerifyAsync(string? proofJws, string method, Uri requestUri, string? accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(requestUri);
        if (!Es256CompactJws.TryParse(proofJws, out CompactJws? jws))
        {
            return DpopProofResult.Refused(DpopProofStatus.Malformed);
        }

        if (jws!.HeaderString("typ") != ProofType)
        {
            return DpopProofResult.Refused(DpopProofStatus.WrongType);
        }

        if (jws.HeaderString("alg") != Es256CompactJws.Algorithm)
        {
            return DpopProofResult.Refused(DpopProofStatus.UnsupportedAlgorithm);
        }

        if (!jws.Header.TryGetProperty("jwk", out JsonElement jwkElement) || !Jwk.TryParse(jwkElement, out Jwk? jwk))
        {
            return DpopProofResult.Refused(DpopProofStatus.BadKey);
        }

        if (!Es256CompactJws.Verify(jws, jwk!.ToPublicKey()))
        {
            return DpopProofResult.Refused(DpopProofStatus.BadSignature);
        }

        string? jti = jws.PayloadString("jti");
        string? htm = jws.PayloadString("htm");
        string? htu = jws.PayloadString("htu");
        if (string.IsNullOrEmpty(jti) || jti.Length > MaxJtiLength || !IsPrintableAscii(jti) || string.IsNullOrEmpty(htm) || string.IsNullOrEmpty(htu)
            || !jws.Payload.TryGetProperty("iat", out JsonElement iatElement) || iatElement.ValueKind != JsonValueKind.Number
            || !iatElement.TryGetInt64(out long iatSeconds))
        {
            return DpopProofResult.Refused(DpopProofStatus.Malformed);
        }

        if (!string.Equals(htm, method, StringComparison.Ordinal))
        {
            return DpopProofResult.Refused(DpopProofStatus.MethodMismatch);
        }

        if (!SameTarget(htu, requestUri))
        {
            return DpopProofResult.Refused(DpopProofStatus.UriMismatch);
        }

        DateTimeOffset now = _time.GetUtcNow();
        DateTimeOffset iat;
        try
        {
            iat = DateTimeOffset.FromUnixTimeSeconds(iatSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return DpopProofResult.Refused(DpopProofStatus.Malformed);
        }

        if (now - iat > _options.MaxAge)
        {
            return DpopProofResult.Refused(DpopProofStatus.Stale);
        }

        if (iat - now > _options.FutureSkew)
        {
            return DpopProofResult.Refused(DpopProofStatus.InFuture);
        }

        string? ath = jws.PayloadString("ath");
        if (accessToken is not null && (ath is null || !IsPrintableAscii(accessToken) || !FixedTimeEquals(ath, AccessTokenHash(accessToken))))
        {
            return DpopProofResult.Refused(DpopProofStatus.AccessTokenHashMismatch);
        }

        string jkt = jwk.Thumbprint();
        NonceClaimResult claim;
        try
        {
            claim = await _nonces.TryClaimAsync(NonceScopePrefix + jkt, jti, iat + _options.MaxAge, now, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A store's own timeout counts as an outage whatever exception carries it, OperationCanceledException
            // included; only the caller's cancellation propagates (the IRequestProofNonceStore contract).
            return new DpopProofResult(DpopProofStatus.NonceStoreUnavailable, null) { StoreError = ex };
        }

        return claim switch
        {
            NonceClaimResult.Claimed => new DpopProofResult(DpopProofStatus.Valid, new DpopProof(jwk, jkt, htm, htu, iat, jti, ath)),
            NonceClaimResult.AlreadyUsed => DpopProofResult.Refused(DpopProofStatus.Replayed),
            NonceClaimResult.KeyFull => DpopProofResult.Refused(DpopProofStatus.KeyQuotaExceeded),
            NonceClaimResult.StoreFull => DpopProofResult.Refused(DpopProofStatus.NonceStoreFull),
            _ => DpopProofResult.Refused(DpopProofStatus.NonceStoreUnavailable),
        };
    }

    /// <summary>
    /// Gets the <c>ath</c> an access token's proofs must carry: base64url SHA-256 of the token's ASCII bytes.
    /// </summary>
    /// <param name="accessToken">The access token: printable ASCII, as RFC 6750's <c>b64token</c> is.</param>
    /// <returns>The hash.</returns>
    /// <exception cref="ArgumentException">The token holds a character outside printable ASCII, which ASCII encoding would
    /// turn into <c>?</c> and so give two tokens one hash.</exception>
    public static string AccessTokenHash(string accessToken)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        if (!IsPrintableAscii(accessToken))
        {
            throw new ArgumentException("An access token must be printable ASCII.", nameof(accessToken));
        }

        return AccountKeyText.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken)));
    }

    /// <summary>
    /// Whether a proof's <c>htu</c> names the request's URI. RFC 9449 §4.3 compares without the query and fragment, after
    /// syntax-based normalization: scheme and host case, and a default port, don't matter.
    /// </summary>
    private static bool SameTarget(string htu, Uri requestUri)
    {
        if (!Uri.TryCreate(htu, UriKind.Absolute, out Uri? proofUri)
            || (proofUri.Scheme != Uri.UriSchemeHttps && proofUri.Scheme != Uri.UriSchemeHttp)
            || !requestUri.IsAbsoluteUri)
        {
            return false;
        }

        return string.Equals(Target(proofUri), Target(requestUri), StringComparison.Ordinal);
    }

    private static string Target(Uri uri)
    {
        return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }

    /// <summary>
    /// Whether every character is printable ASCII (0x21 to 0x7E). A <c>jti</c> outside that range could hold <c>\u0000</c>,
    /// which a Postgres <c>text</c> column can't store, so a bad proof would read as a store outage.
    /// </summary>
    private static bool IsPrintableAscii(string value)
    {
        foreach (char c in value)
        {
            if (c < '!' || c > '~')
            {
                return false;
            }
        }

        return true;
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));
    }
}
