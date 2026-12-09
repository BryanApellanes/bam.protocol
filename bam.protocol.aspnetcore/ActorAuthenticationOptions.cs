namespace Bam.Protocol.AspNetCore;

/// <summary>
/// Tunables for actor authentication. Hosts bind this from the <c>ActorAuth</c> configuration
/// section (see <see cref="ActorAuthenticationRegistration"/>); tests construct it directly. Every
/// value has a safe default so a host overrides only what it needs.
/// </summary>
public sealed record ActorAuthenticationOptions
{
    /// <summary>The default configuration section name hosts bind this record from.</summary>
    public const string DefaultSectionName = "ActorAuth";

    /// <summary>
    /// Master switch. When false the host inserts no middleware and behaves exactly as it did
    /// before actor authentication existed. Off by default so a host without enrollment
    /// infrastructure keeps running.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>Which token model the host verifies. Hybrid requires <see cref="ServerKeyName"/> to resolve.</summary>
    public ActorAuthenticationMode Mode { get; init; } = ActorAuthenticationMode.Hybrid;

    /// <summary>
    /// The name under which the server's ECC signing key pair (PEM bytes) is kept in
    /// <see cref="Bam.Encryption.INamedKeyStorage"/>. Used both to issue tokens and to verify their signatures.
    /// </summary>
    public string ServerKeyName { get; init; } = "actor-auth-server-key";

    /// <summary>The issuer written into server-issued tokens and required on verification.</summary>
    public string Issuer { get; init; } = "bam";

    /// <summary>Lifetime of server-issued tokens. Design guidance: 30 to 60 minutes.</summary>
    public TimeSpan ServerTokenLifetime { get; init; } = TimeSpan.FromMinutes(45);

    /// <summary>
    /// Longest accepted lifetime of a client-signed token (the issuance proof, and every token in
    /// <see cref="ActorAuthenticationMode.ClientSignedOnly"/>). A token whose exp minus iat exceeds
    /// this is rejected.
    /// </summary>
    public TimeSpan ClientTokenMaxLifetime { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Tolerance applied to iat and exp comparisons so modest clock drift does not cause spurious 401s.</summary>
    public TimeSpan ClockSkewAllowance { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Endpoints whose <see cref="RequiredAccessAttribute"/> is at or above this level require a
    /// body signature (the per-request proof). <see cref="RequireRequestProofAttribute"/> overrides per endpoint.
    /// </summary>
    public BamAccess ProofRequiredAtOrAbove { get; init; } = BamAccess.Execute;

    /// <summary>
    /// The access level <see cref="ConfiguredActorAccessPolicy"/> grants an enrolled actor that
    /// <see cref="IActorAdmission"/> admits. Enrollment alone grants nothing: see <see cref="OpenEnrollment"/>
    /// and <see cref="AdmittedHandles"/>.
    /// </summary>
    public BamAccess EnrolledActorAccess { get; init; } = BamAccess.Execute;

    /// <summary>
    /// When true, every enrolled actor is admitted, so anyone who can reach the anonymous enrollment
    /// endpoints holds <see cref="EnrolledActorAccess"/>. Off by default: enrollment is closed unless the
    /// host opts in here or lists handles in <see cref="AdmittedHandles"/>.
    /// </summary>
    public bool OpenEnrollment { get; init; }

    /// <summary>
    /// The actors <see cref="ConfiguredActorAdmission"/> admits when <see cref="OpenEnrollment"/> is off. Each
    /// entry is <c>handle</c> (any registered key) or <c>handle@fingerprint</c> (only the key whose
    /// <see cref="Bam.Protocol.Profile.PublicKeyFingerprint"/> matches, as returned in
    /// <c>ActorTokenResponse.KeyFingerprint</c>), matched exactly (ordinal). Empty by default, which admits
    /// nobody. An unpinned entry is satisfied by whoever registers that handle first; a rotated or revoked
    /// pinned key needs its entry updated to the successor's fingerprint.
    /// </summary>
    public IReadOnlyList<string> AdmittedHandles { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The <c>X-Bam-Body-Signature-Algorithm</c> values <see cref="BodySignatureProofVerifier"/> accepts,
    /// compared without regard to case. A request naming any other algorithm fails verification before any
    /// cryptography runs, so the caller cannot choose a scheme that doesn't hash the body. Defaults to
    /// <see cref="BodySignatureProofVerifier.DefaultAlgorithm"/> only.
    /// </summary>
    public IReadOnlyList<string> AllowedBodySignatureAlgorithms { get; init; } = new[] { BodySignatureProofVerifier.DefaultAlgorithm };

    /// <summary>
    /// How far a request proof's <c>X-Bam-Timestamp</c> may be from the host's clock, in either direction.
    /// A captured proof stops working once its timestamp leaves this window, and its nonce is remembered
    /// only that long. Defaults to five minutes; at most one day. It is separate from
    /// <see cref="ClockSkewAllowance"/>, which only pads token <c>iat</c>/<c>exp</c> checks: this one is the whole
    /// lifetime of a proof.
    /// </summary>
    public TimeSpan RequestProofMaxAge { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The largest <see cref="MaxRequestBodyBytes"/> a host may configure: 100 MiB.</summary>
    public const long MaximumRequestBodyBytesLimit = 100L * 1024 * 1024;

    /// <summary>
    /// The largest request body <see cref="ActorAuthenticationMiddleware"/> lets through, in bytes, on every request it
    /// gates, anonymous routes included. A larger <c>Content-Length</c> is refused with 413 before the body is read,
    /// and a body without one is cut off with 413 once it passes the limit, so neither buffering nor the request
    /// proof's digest reads more than this (bam.protocol#126). It also sets the server's own limit
    /// (<c>IHttpMaxRequestBodySizeFeature</c>) to <see cref="ActorAuthenticationMiddleware.ServerLimitFor"/>: lowered
    /// when that is higher, and raised when nothing earlier in the pipeline set it
    /// (<see cref="ActorAuthenticationMiddleware.ShouldSetServerLimit"/>, bam.protocol#187). Defaults to 1 MiB. Must be positive and at most
    /// <see cref="MaximumRequestBodyBytesLimit"/>; anything else refuses start-up.
    /// </summary>
    public long MaxRequestBodyBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// Describes what is wrong with <see cref="MaxRequestBodyBytes"/>, or returns null when it is in range.
    /// </summary>
    /// <returns>The problem, or null.</returns>
    public string? MaxRequestBodyBytesProblem()
    {
        return MaxRequestBodyBytes <= 0 || MaxRequestBodyBytes > MaximumRequestBodyBytesLimit
            ? $"ActorAuth:MaxRequestBodyBytes must be positive and at most {MaximumRequestBodyBytesLimit} bytes (100 MiB); it is {MaxRequestBodyBytes}."
            : null;
    }

    /// <summary>
    /// How long a client is told to wait, in the <c>Retry-After</c> header, when a request proof is refused with 503
    /// (the nonce store is unavailable or full) or 429 (the signing key is over its own nonce quota); see
    /// <see cref="RequestProofRefusal"/>. Sent as whole seconds, rounded up. Must be positive and at most
    /// <see cref="RequestProofEvaluator.MaximumRetryAfter"/> (one hour); anything else refuses start-up, which also
    /// catches a bare number in configuration being read as days. Defaults to 30 seconds.
    /// </summary>
    public TimeSpan RequestProofRetryAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most unexpired request-proof nonces <see cref="MemoryRequestProofNonceStore"/> holds in all. When it is
    /// full, new proofs are refused (503 with <c>Retry-After</c>) rather than an unexpired nonce evicted. Defaults to 200,000.
    /// </summary>
    public int RequestProofNonceCapacity { get; init; } = 200_000;

    /// <summary>
    /// The most unexpired request-proof nonces <see cref="MemoryRequestProofNonceStore"/> holds for one signing key.
    /// A key at this limit has its new proofs refused (429 with <c>Retry-After</c>) until its nonces expire; other keys are unaffected, so one
    /// actor cannot lock everyone else out. Defaults to 10,000, about 33 signed requests a second sustained over the
    /// default window; at most <see cref="RequestProofNonceCapacity"/>.
    /// </summary>
    public int RequestProofNoncesPerKey { get; init; } = 10_000;

    /// <summary>
    /// The audience this host requires in client-signed tokens (the <c>aud</c> claim), for example its public
    /// origin. A client-signed token whose <c>aud</c> is missing or different is rejected, so a token made for, or
    /// seen by, one host cannot be used at another. Required when <see cref="Enabled"/> is true:
    /// <see cref="ActorAuthenticationRegistration.VerifyPrerequisites"/> refuses to start without it unless
    /// <see cref="AllowMissingClientTokenAudience"/> is set. A blank value counts as unset.
    /// </summary>
    public string? ClientTokenAudience { get; init; }

    /// <summary>
    /// An explicit opt-out that lets an enabled host start without <see cref="ClientTokenAudience"/>, accepting
    /// client-signed tokens made for any host. Off by default; meant only for a single-host test setup.
    /// </summary>
    public bool AllowMissingClientTokenAudience { get; init; }

    /// <summary>
    /// This host's canonical origin, the audience a version 2 request proof must be signed for (bam.protocol#112), for
    /// example <c>https://www.bamapps.net</c>. It is compared with the origin the client signed, never with the request's
    /// <c>Host</c> header, so a proof made for another host fails here even when the same key is admitted at both.
    /// Required when <see cref="AcceptedProofVersions"/> includes 2, unless <see cref="RequestProofAudiences"/> is set
    /// instead; it must be an origin (see <see cref="CanonicalRequest.CanonicalOrigin"/>), and is compared in canonical
    /// form. With this single audience the request's <c>Host</c> header plays no part, so a proxy that rewrites it is fine.
    /// </summary>
    public string? RequestProofAudience { get; init; }

    /// <summary>
    /// The origins this host answers to, for a host reachable under more than one name (bam.protocol#142). Use it instead
    /// of <see cref="RequestProofAudience"/>, never with it. Each entry must be an origin and is compared in canonical
    /// form; two entries that are the same origin once canonical refuse start-up.
    /// <para>
    /// Per request, the origin built from the request's scheme and <c>Host</c> header only picks an entry from this
    /// list: the proof is then checked against that entry. A request whose origin is not listed is refused, so an origin
    /// not on the list can never be signed for. Behind a proxy, forward the original scheme and host
    /// (<c>ForwardedHeadersOptions</c>), or no entry will match. A list of one behaves exactly like
    /// <see cref="RequestProofAudience"/> and ignores the <c>Host</c> header.
    /// </para>
    /// </summary>
    /// <remarks>No default list, for the reason given on <see cref="AcceptedProofVersions"/>.</remarks>
    public IReadOnlyList<string>? RequestProofAudiences { get; init; }

    /// <summary>
    /// The canonical-request versions this host accepts in request proofs: 1, 2, or both. Unset (null or empty) means 1,
    /// so a host that has not configured <see cref="RequestProofAudience"/> keeps working unchanged; read the versions in
    /// force with <see cref="ProofVersionsInEffect"/>. The rollover is {1}, then {1, 2} while clients move, then {2}.
    /// While both are accepted, each version 1 proof is logged as a warning naming its key, at most once an hour per key,
    /// so whoever hasn't moved can be found. A proof in a version not listed is refused with 401 and
    /// <see cref="CanonicalRequest.AcceptedVersionsHeader"/>.
    /// </summary>
    /// <remarks>
    /// It has no default list on purpose: the configuration binder adds bound items to a list property's existing
    /// value, so a default of {1} would turn a configured {2} into {1, 2} and keep version 1 open.
    /// </remarks>
    public IReadOnlyList<int>? AcceptedProofVersions { get; init; }

    /// <summary>The proof versions in force: <see cref="AcceptedProofVersions"/>, or {1} when it is unset; sorted, without repeats.</summary>
    /// <returns>The versions.</returns>
    public IReadOnlyList<int> ProofVersionsInEffect()
    {
        if (AcceptedProofVersions is null || AcceptedProofVersions.Count == 0)
        {
            return new[] { 1 };
        }

        return AcceptedProofVersions.Distinct().OrderBy(v => v).ToArray();
    }
}
