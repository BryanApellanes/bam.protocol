using Bam.Encryption;
using Org.BouncyCastle.Crypto;

namespace Bam.Protocol.Tests.Unit.Jose;

/// <summary>
/// Builds DPoP proofs for the JOSE tests, with every part overridable so each test changes one thing.
/// </summary>
internal sealed class ProofSpec
{
    public string Typ { get; init; } = DpopProofVerifier.ProofType;

    public string Alg { get; init; } = Es256CompactJws.Algorithm;

    public bool IncludePrivateMember { get; init; }

    public string Htm { get; init; } = "POST";

    public string Htu { get; init; } = "https://test.whoiam.is/oauth/token";

    public long? Iat { get; init; }

    public string? Jti { get; init; } = Guid.NewGuid().ToString("N");

    public string? Ath { get; init; }

    public EccPublicPrivateKeyPair? HeaderKey { get; init; }

    /// <summary>
    /// Extra header members, such as <c>crit</c>.
    /// </summary>
    public Dictionary<string, object>? ExtraHeader { get; init; }
}

internal static class JoseTestKit
{
    public static readonly DateTimeOffset Now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    public static AsymmetricKeyParameter PrivateKey(EccPublicPrivateKeyPair keyPair) => new PrivateKeyProvider(keyPair).GetPrivateKey();

    public static AsymmetricKeyParameter PublicKey(EccPublicPrivateKeyPair keyPair) => keyPair.PublicKeyPem.PemToKey();

    public static string Proof(EccPublicPrivateKeyPair signer, ProofSpec spec)
    {
        Dictionary<string, object> jwk = new Dictionary<string, object>();
        foreach (KeyValuePair<string, string> member in Jwk.FromPem((spec.HeaderKey ?? signer).PublicKeyPem).ToMembers())
        {
            jwk[member.Key] = member.Value;
        }

        if (spec.IncludePrivateMember)
        {
            jwk["d"] = "AAAA";
        }

        Dictionary<string, object> header = new Dictionary<string, object> { ["typ"] = spec.Typ, ["alg"] = spec.Alg, ["jwk"] = jwk };
        foreach (KeyValuePair<string, object> member in spec.ExtraHeader ?? new Dictionary<string, object>())
        {
            header[member.Key] = member.Value;
        }

        Dictionary<string, object> claims = new Dictionary<string, object>
        {
            ["htm"] = spec.Htm,
            ["htu"] = spec.Htu,
            ["iat"] = spec.Iat ?? Now.ToUnixTimeSeconds(),
        };
        if (spec.Jti is not null)
        {
            claims["jti"] = spec.Jti;
        }

        if (spec.Ath is not null)
        {
            claims["ath"] = spec.Ath;
        }

        return Es256CompactJws.Sign(header, claims, PrivateKey(signer));
    }
}

/// <summary>
/// A clock that always reads one time.
/// </summary>
internal sealed class FixedTimeProvider : TimeProvider
{
    private readonly DateTimeOffset _now;

    public FixedTimeProvider(DateTimeOffset now)
    {
        _now = now;
    }

    public override DateTimeOffset GetUtcNow() => _now;
}

/// <summary>
/// An in-memory nonce store that can be switched to fail, for the fail-closed tests.
/// </summary>
internal sealed class TestNonceStore : IRequestProofNonceStore
{
    private readonly HashSet<string> _used = new HashSet<string>(StringComparer.Ordinal);

    public NonceClaimResult? Forced { get; set; }

    public bool Throws { get; set; }

    /// <summary>
    /// Throws <see cref="OperationCanceledException"/>, as a store's own timeout can.
    /// </summary>
    public bool ThrowsCancellation { get; set; }

    public List<string> Scopes { get; } = new List<string>();

    /// <summary>
    /// The <c>expiresAt</c> of each claim, in order, so a test can check how long a <c>jti</c> is kept.
    /// </summary>
    public List<DateTimeOffset> Expiries { get; } = new List<DateTimeOffset>();

    public NonceClaimResult TryClaim(string scope, string nonce, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        if (Throws)
        {
            throw new TimeoutException("the store didn't answer");
        }

        if (ThrowsCancellation)
        {
            throw new OperationCanceledException("the store's own timeout");
        }

        if (Forced is NonceClaimResult forced)
        {
            return forced;
        }

        Scopes.Add(scope);
        Expiries.Add(expiresAt);
        return _used.Add(scope + "|" + nonce) ? NonceClaimResult.Claimed : NonceClaimResult.AlreadyUsed;
    }
}
