using Bam.Encryption;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Jose;

[UnitTestMenu("DpopProofVerifier should")]
public class DpopProofVerifierShould : UnitTestMenuContainer
{
    private static readonly Uri TokenEndpoint = new Uri("https://test.whoiam.is/oauth/token");

    [UnitTest]
    public void AcceptValidProofsAndRefuseEachKindOfBadOne()
    {
        When.A<EccPublicPrivateKeyPair>("verifies one proof per case (bam.protocol#315)",
            () => new EccPublicPrivateKeyPair(),
            key =>
            {
                long now = JoseTestKit.Now.ToUnixTimeSeconds();
                string token = "an-access-token";
                Dictionary<string, DpopProofStatus> results = new Dictionary<string, DpopProofStatus>
                {
                    ["valid"] = Check(key, new ProofSpec()),
                    ["valid with ath"] = Check(key, new ProofSpec { Ath = DpopProofVerifier.AccessTokenHash(token) }, accessToken: token),
                    ["htu with query, fragment, host case and default port"] = Check(key,
                        new ProofSpec { Htu = "https://TEST.whoiam.is:443/oauth/token?x=1#frag" }, uri: new Uri("https://test.whoiam.is/oauth/token?y=2")),
                    ["iat 59 s old"] = Check(key, new ProofSpec { Iat = now - 59 }),
                    ["wrong typ"] = Check(key, new ProofSpec { Typ = "JWT" }),
                    ["alg none"] = Check(key, new ProofSpec { Alg = "none" }),
                    ["alg HS256"] = Check(key, new ProofSpec { Alg = "HS256" }),
                    ["private key in jwk"] = Check(key, new ProofSpec { IncludePrivateMember = true }),
                    ["jwk of another key"] = Check(key, new ProofSpec { HeaderKey = new EccPublicPrivateKeyPair() }),
                    ["htm mismatch"] = Check(key, new ProofSpec { Htm = "GET" }),
                    ["htu other path"] = Check(key, new ProofSpec { Htu = "https://test.whoiam.is/oauth/token2" }),
                    ["htu other host"] = Check(key, new ProofSpec { Htu = "https://dev.whoiam.is/oauth/token" }),
                    ["htu http for https"] = Check(key, new ProofSpec { Htu = "http://test.whoiam.is/oauth/token" }),
                    ["iat 61 s old"] = Check(key, new ProofSpec { Iat = now - 61 }),
                    ["iat 6 s ahead"] = Check(key, new ProofSpec { Iat = now + 6 }),
                    ["ath of another token"] = Check(key, new ProofSpec { Ath = DpopProofVerifier.AccessTokenHash("other") }, accessToken: token),
                    ["ath missing with a token"] = Check(key, new ProofSpec(), accessToken: token),
                    ["no jti"] = Check(key, new ProofSpec { Jti = null }),
                    ["no proof"] = Verify(null, new TestNonceStore()),
                    ["two parts"] = Verify("a.b", new TestNonceStore()),
                    ["store unavailable"] = Check(key, new ProofSpec(), store: new TestNonceStore { Forced = NonceClaimResult.Unavailable }),
                    ["store full"] = Check(key, new ProofSpec(), store: new TestNonceStore { Forced = NonceClaimResult.StoreFull }),
                    ["store throws"] = Check(key, new ProofSpec(), store: new TestNonceStore { Throws = true }),
                };
                return results;
            })
        .TheTest
        .ShouldPass<Dictionary<string, DpopProofStatus>>((because, results) =>
        {
            Expect(because, results, "valid", DpopProofStatus.Valid);
            Expect(because, results, "valid with ath", DpopProofStatus.Valid);
            Expect(because, results, "htu with query, fragment, host case and default port", DpopProofStatus.Valid);
            Expect(because, results, "iat 59 s old", DpopProofStatus.Valid);
            Expect(because, results, "wrong typ", DpopProofStatus.WrongType);
            Expect(because, results, "alg none", DpopProofStatus.UnsupportedAlgorithm);
            Expect(because, results, "alg HS256", DpopProofStatus.UnsupportedAlgorithm);
            Expect(because, results, "private key in jwk", DpopProofStatus.BadKey);
            Expect(because, results, "jwk of another key", DpopProofStatus.BadSignature);
            Expect(because, results, "htm mismatch", DpopProofStatus.MethodMismatch);
            Expect(because, results, "htu other path", DpopProofStatus.UriMismatch);
            Expect(because, results, "htu other host", DpopProofStatus.UriMismatch);
            Expect(because, results, "htu http for https", DpopProofStatus.UriMismatch);
            Expect(because, results, "iat 61 s old", DpopProofStatus.Stale);
            Expect(because, results, "iat 6 s ahead", DpopProofStatus.InFuture);
            Expect(because, results, "ath of another token", DpopProofStatus.AccessTokenHashMismatch);
            Expect(because, results, "ath missing with a token", DpopProofStatus.AccessTokenHashMismatch);
            Expect(because, results, "no jti", DpopProofStatus.Malformed);
            Expect(because, results, "no proof", DpopProofStatus.Malformed);
            Expect(because, results, "two parts", DpopProofStatus.Malformed);
            Expect(because, results, "store unavailable", DpopProofStatus.NonceStoreUnavailable);
            Expect(because, results, "store full", DpopProofStatus.NonceStoreUnavailable);
            Expect(because, results, "store throws", DpopProofStatus.NonceStoreUnavailable);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ClaimEachJtiOnceAndOnlyForAcceptedProofs()
    {
        When.A<EccPublicPrivateKeyPair>("presents proofs twice and after a refusal (bam.protocol#315)",
            () => new EccPublicPrivateKeyPair(),
            key =>
            {
                TestNonceStore store = new TestNonceStore();
                string proof = JoseTestKit.Proof(key, new ProofSpec());
                DpopProofStatus first = Verify(proof, store);
                DpopProofStatus replay = Verify(proof, store);

                // A proof refused for its method must not use up its jti.
                string jti = Guid.NewGuid().ToString("N");
                DpopProofStatus refused = Verify(JoseTestKit.Proof(key, new ProofSpec { Jti = jti, Htm = "GET" }), store);
                DpopProofResult accepted = new DpopProofVerifier(store, new FixedTimeProvider(JoseTestKit.Now))
                    .VerifyAsync(JoseTestKit.Proof(key, new ProofSpec { Jti = jti }), "POST", TokenEndpoint, null).AsTask().GetAwaiter().GetResult();
                return new ReplayOutcome(first, replay, refused, accepted.Status, accepted.Proof?.Jkt == Jwk.FromPem(key.PublicKeyPem).Thumbprint(),
                    store.Scopes.All(scope => scope == DpopProofVerifier.NonceScopePrefix + Jwk.FromPem(key.PublicKeyPem).Thumbprint()));
            })
        .TheTest
        .ShouldPass<ReplayOutcome>((because, outcome) =>
        {
            because.ItsTrue("the first presentation is accepted", outcome.First == DpopProofStatus.Valid);
            because.ItsTrue($"the same proof again is a replay ({outcome.Replay})", outcome.Replay == DpopProofStatus.Replayed);
            because.ItsTrue($"a refused proof is refused ({outcome.Refused})", outcome.Refused == DpopProofStatus.MethodMismatch);
            because.ItsTrue($"and its jti is still free for a valid proof ({outcome.AfterRefusal})", outcome.AfterRefusal == DpopProofStatus.Valid);
            because.ItsTrue("the result names the key's thumbprint", outcome.JktReported);
            because.ItsTrue("jtis are claimed under dpop: and the key's thumbprint", outcome.ScopedByKey);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static DpopProofStatus Check(EccPublicPrivateKeyPair key, ProofSpec spec, string? accessToken = null, Uri? uri = null, TestNonceStore? store = null)
    {
        return Verify(JoseTestKit.Proof(key, spec), store ?? new TestNonceStore(), accessToken, uri);
    }

    private static DpopProofStatus Verify(string? proof, TestNonceStore store, string? accessToken = null, Uri? uri = null)
    {
        DpopProofVerifier verifier = new DpopProofVerifier(store, new FixedTimeProvider(JoseTestKit.Now));
        return verifier.VerifyAsync(proof, "POST", uri ?? TokenEndpoint, accessToken).AsTask().GetAwaiter().GetResult().Status;
    }

    private static void Expect(Because because, Dictionary<string, DpopProofStatus> results, string name, DpopProofStatus expected)
    {
        because.ItsTrue($"{name}: {expected} (was {results[name]})", results[name] == expected);
    }

    private sealed record ReplayOutcome(DpopProofStatus First, DpopProofStatus Replay, DpopProofStatus Refused, DpopProofStatus AfterRefusal, bool JktReported, bool ScopedByKey);
}
