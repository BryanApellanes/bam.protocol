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
                    ["key over its quota"] = Check(key, new ProofSpec(), store: new TestNonceStore { Forced = NonceClaimResult.KeyFull }),
                    ["typ doesn't decode"] = Verify(RawJws("{\"typ\":\"\\ud800\",\"alg\":\"ES256\"}", "{}"), new TestNonceStore()),
                    ["alg doesn't decode"] = Verify(RawJws("{\"typ\":\"dpop+jwt\",\"alg\":\"\\udc00\"}", "{}"), new TestNonceStore()),
                    ["a member name doesn't decode"] = Verify(RawJws("{\"typ\":\"dpop+jwt\",\"\\ud800\":1}", "{}"), new TestNonceStore()),
                    ["jwk.x doesn't decode"] = Verify(RawJws("{\"typ\":\"dpop+jwt\",\"alg\":\"ES256\",\"jwk\":{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"\\ud800\",\"y\":\"AA\"}}", "{}"), new TestNonceStore()),
                    ["jti doesn't decode"] = Verify(RawJws("{\"typ\":\"dpop+jwt\",\"alg\":\"ES256\"}", "{\"jti\":\"\\ud800\",\"htm\":\"POST\"}"), new TestNonceStore()),
                    ["jti with a NUL"] = Check(key, new ProofSpec { Jti = "a\u0000b" }),
                    ["jti with a space"] = Check(key, new ProofSpec { Jti = "a b" }),
                    ["jti not ASCII"] = Check(key, new ProofSpec { Jti = "caf\u00e9" }),
                    ["access token not ASCII"] = Check(key, new ProofSpec { Ath = DpopProofVerifier.AccessTokenHash("caf?") }, accessToken: "caf\u00e9"),
                    ["store throws"] = Check(key, new ProofSpec(), store: new TestNonceStore { Throws = true }),
                    ["unknown crit"] = Check(key, new ProofSpec { ExtraHeader = new Dictionary<string, object> { ["crit"] = new[] { "exp2" }, ["exp2"] = 1 } }),
                    ["crit b64"] = Check(key, new ProofSpec { ExtraHeader = new Dictionary<string, object> { ["crit"] = new[] { "b64" }, ["b64"] = false } }),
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
            Expect(because, results, "store full", DpopProofStatus.NonceStoreFull);
            Expect(because, results, "key over its quota", DpopProofStatus.KeyQuotaExceeded);
            Expect(because, results, "typ doesn't decode", DpopProofStatus.Malformed);
            Expect(because, results, "alg doesn't decode", DpopProofStatus.Malformed);
            Expect(because, results, "a member name doesn't decode", DpopProofStatus.Malformed);
            Expect(because, results, "jwk.x doesn't decode", DpopProofStatus.Malformed);
            Expect(because, results, "jti doesn't decode", DpopProofStatus.Malformed);
            Expect(because, results, "jti with a NUL", DpopProofStatus.Malformed);
            Expect(because, results, "jti with a space", DpopProofStatus.Malformed);
            Expect(because, results, "jti not ASCII", DpopProofStatus.Malformed);
            Expect(because, results, "access token not ASCII", DpopProofStatus.AccessTokenHashMismatch);
            Expect(because, results, "store throws", DpopProofStatus.NonceStoreUnavailable);
            Expect(because, results, "unknown crit", DpopProofStatus.Malformed);
            Expect(because, results, "crit b64", DpopProofStatus.Malformed);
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

    [UnitTest]
    public void KeepEachJtiUntilItsProofExpires()
    {
        When.A<EccPublicPrivateKeyPair>("claims jtis for a fresh proof and one at the future-skew limit (bam.protocol#318 review r2)",
            () => new EccPublicPrivateKeyPair(),
            key =>
            {
                long now = JoseTestKit.Now.ToUnixTimeSeconds();
                TestNonceStore store = new TestNonceStore();
                DpopProofStatus fresh = Check(key, new ProofSpec(), store: store);
                DpopProofStatus ahead = Check(key, new ProofSpec { Iat = now + 5 }, store: store);
                return new ExpiryOutcome(fresh, ahead, store.Expiries.ToArray());
            })
        .TheTest
        .ShouldPass<ExpiryOutcome>((because, outcome) =>
        {
            TimeSpan maxAge = new DpopProofOptions().MaxAge;
            because.ItsTrue($"a fresh proof is accepted ({outcome.Fresh})", outcome.Fresh == DpopProofStatus.Valid);
            because.ItsTrue($"a proof 5 s ahead, at the skew limit, is accepted ({outcome.Ahead})", outcome.Ahead == DpopProofStatus.Valid);
            because.ItsTrue($"both jtis were claimed ({outcome.Expiries.Length})", outcome.Expiries.Length == 2);
            because.ItsTrue("the fresh proof's jti is kept until iat + MaxAge",
                outcome.Expiries.Length == 2 && outcome.Expiries[0] == JoseTestKit.Now + maxAge);
            because.ItsTrue("the ahead proof's jti is kept until its own iat + MaxAge",
                outcome.Expiries.Length == 2 && outcome.Expiries[1] == JoseTestKit.Now.AddSeconds(5) + maxAge);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FailClosedOnAStoreTimeoutButPropagateTheCallersCancellation()
    {
        When.A<EccPublicPrivateKeyPair>("verifies proofs against a store that throws, with a live and a cancelled caller token (bam.protocol#318 review)",
            () => new EccPublicPrivateKeyPair(),
            key =>
            {
                DpopProofVerifier timingOut = new DpopProofVerifier(new TestNonceStore { ThrowsCancellation = true }, new FixedTimeProvider(JoseTestKit.Now));
                DpopProofResult storeTimeout = timingOut.VerifyAsync(JoseTestKit.Proof(key, new ProofSpec()), "POST", TokenEndpoint, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();

                DpopProofVerifier throwing = new DpopProofVerifier(new TestNonceStore { Throws = true }, new FixedTimeProvider(JoseTestKit.Now));
                DpopProofResult outage = throwing.VerifyAsync(JoseTestKit.Proof(key, new ProofSpec()), "POST", TokenEndpoint, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();

                using CancellationTokenSource cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                bool propagated = false;
                try
                {
                    timingOut.VerifyAsync(JoseTestKit.Proof(key, new ProofSpec()), "POST", TokenEndpoint, null, cancelled.Token).AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    propagated = true;
                }

                return new CancellationOutcome(storeTimeout.Status, storeTimeout.StoreError is OperationCanceledException, outage.Status, outage.StoreError is TimeoutException, propagated);
            })
        .TheTest
        .ShouldPass<CancellationOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a store's own OperationCanceledException with a live caller token fails closed ({outcome.StoreTimeoutStatus})", outcome.StoreTimeoutStatus == DpopProofStatus.NonceStoreUnavailable);
            because.ItsTrue("and the result carries what the store threw", outcome.StoreTimeoutKept);
            because.ItsTrue($"a store that throws is an outage ({outcome.OutageStatus})", outcome.OutageStatus == DpopProofStatus.NonceStoreUnavailable);
            because.ItsTrue("with the exception kept for the host's log", outcome.OutageKept);
            because.ItsTrue("the caller's own cancellation propagates", outcome.CallerCancellationPropagated);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    /// <summary>
    /// A JWS from raw JSON text with a dummy signature, for inputs no signer would produce.
    /// </summary>
    private static string RawJws(string headerJson, string payloadJson)
    {
        return $"{Base64Url(headerJson)}.{Base64Url(payloadJson)}.AA";
    }

    private static string Base64Url(string text)
    {
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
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

    private sealed record ExpiryOutcome(DpopProofStatus Fresh, DpopProofStatus Ahead, DateTimeOffset[] Expiries);

    private sealed record CancellationOutcome(DpopProofStatus StoreTimeoutStatus, bool StoreTimeoutKept, DpopProofStatus OutageStatus, bool OutageKept, bool CallerCancellationPropagated);

    private sealed record ReplayOutcome(DpopProofStatus First, DpopProofStatus Replay, DpopProofStatus Refused, DpopProofStatus AfterRefusal, bool JktReported, bool ScopedByKey);
}
