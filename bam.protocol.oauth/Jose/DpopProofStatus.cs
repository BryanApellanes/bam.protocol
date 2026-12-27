namespace Bam.Protocol;

/// <summary>
/// Why <see cref="DpopProofVerifier"/> accepted or refused a proof.
/// </summary>
public enum DpopProofStatus
{
    /// <summary>The proof is valid and its <c>jti</c> is now used.</summary>
    Valid = 0,

    /// <summary>There's no proof, or it isn't a well-formed JWS with the required claims.</summary>
    Malformed = 1,

    /// <summary>The header's <c>typ</c> isn't <c>dpop+jwt</c>.</summary>
    WrongType = 2,

    /// <summary>The header's <c>alg</c> isn't ES256.</summary>
    UnsupportedAlgorithm = 3,

    /// <summary>The header's <c>jwk</c> is missing, isn't a P-256 public key, or carries a private member.</summary>
    BadKey = 4,

    /// <summary>The signature doesn't verify with the header's key.</summary>
    BadSignature = 5,

    /// <summary><c>htm</c> isn't the request's method.</summary>
    MethodMismatch = 6,

    /// <summary><c>htu</c> isn't the request's URI (query and fragment aside).</summary>
    UriMismatch = 7,

    /// <summary><c>iat</c> is older than the allowed age.</summary>
    Stale = 8,

    /// <summary><c>iat</c> is further in the future than the allowed skew.</summary>
    InFuture = 9,

    /// <summary>The proof's <c>jti</c> was already used with this key.</summary>
    Replayed = 10,

    /// <summary>The nonce store couldn't record the <c>jti</c>, so the proof is refused (fail closed).</summary>
    NonceStoreUnavailable = 11,

    /// <summary>An access token was presented, and the proof's <c>ath</c> is missing or isn't its hash.</summary>
    AccessTokenHashMismatch = 12,

    /// <summary>
    /// The proof's key holds as many unexpired <c>jti</c>s as one key may (<see cref="NonceClaimResult.KeyFull"/>). Only
    /// this key's proofs are refused; a host answers 429, not an outage.
    /// </summary>
    KeyQuotaExceeded = 13,

    /// <summary>
    /// The nonce store holds as many nonces as it may in total (<see cref="NonceClaimResult.StoreFull"/>). The proof is
    /// refused (fail closed); this is load, so a host answers 503 and logs it.
    /// </summary>
    NonceStoreFull = 14,
}
