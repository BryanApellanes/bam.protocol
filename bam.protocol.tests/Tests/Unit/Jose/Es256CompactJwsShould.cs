using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.Server;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Jose;

[UnitTestMenu("Es256CompactJws should")]
public class Es256CompactJwsShould : UnitTestMenuContainer
{
    [UnitTest]
    public void RoundTripARawSignatureAndRefuseTheOtherEncoding()
    {
        When.A<EccPublicPrivateKeyPair>("signs a JWS with a raw signature and verifies it (bam.protocol#315)",
            () => new EccPublicPrivateKeyPair(),
            keyPair =>
            {
                string jws = Es256CompactJws.Sign(
                    new Dictionary<string, object> { ["alg"] = Es256CompactJws.Algorithm, ["typ"] = "at+jwt" },
                    new Dictionary<string, object> { ["sub"] = "alice", ["cnf"] = new Dictionary<string, object> { ["jkt"] = "abc" } },
                    JoseTestKit.PrivateKey(keyPair));
                Es256CompactJws.TryParse(jws, out CompactJws? parsed);
                string[] parts = jws.Split('.');
                string tampered = $"{parts[0]}.{Base64Url("{\"sub\":\"mallory\"}")}.{parts[2]}";
                string noneHeader = Es256CompactJws.Sign(
                    new Dictionary<string, object> { ["alg"] = "none" },
                    new Dictionary<string, object> { ["sub"] = "alice" },
                    JoseTestKit.PrivateKey(keyPair));
                return new RoundTripOutcome(
                    Es256CompactJws.Verify(jws, JoseTestKit.PublicKey(keyPair)),
                    parsed?.Signature.Length ?? 0,
                    parsed?.PayloadString("sub"),
                    Es256CompactJws.Verify(jws, JoseTestKit.PublicKey(keyPair), EcdsaSignatureEncoding.Der),
                    Es256CompactJws.Verify(jws, JoseTestKit.PublicKey(new EccPublicPrivateKeyPair())),
                    Es256CompactJws.Verify(tampered, JoseTestKit.PublicKey(keyPair)),
                    Es256CompactJws.Verify(noneHeader, JoseTestKit.PublicKey(keyPair)));
            })
        .TheTest
        .ShouldPass<RoundTripOutcome>((because, outcome) =>
        {
            because.ItsTrue("the raw signature verifies", outcome.Verifies);
            because.ItsTrue($"it's 64 bytes, r and s ({outcome.SignatureLength})", outcome.SignatureLength == 64);
            because.ItsTrue("the payload reads back", outcome.Subject == "alice");
            because.ItsTrue("it doesn't verify as DER", !outcome.VerifiesAsDer);
            because.ItsTrue("another key doesn't verify it", !outcome.OtherKeyVerifies);
            because.ItsTrue("a changed payload doesn't verify", !outcome.TamperedVerifies);
            because.ItsTrue("a header naming another alg doesn't verify, even signed", !outcome.NoneHeaderVerifies);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepBamJwtTokensHeaderPayloadAndDerSignature()
    {
        When.A<EccPublicPrivateKeyPair>("encodes a BamJwtToken through the shared JWS without changing it (bam.protocol#315)",
            () => new EccPublicPrivateKeyPair(),
            keyPair =>
            {
                BamJwtToken token = new BamJwtToken("session-1", "alice", "bam-test")
                {
                    KeyFingerprint = new string('a', 64),
                    Audience = "https://bambot.net",
                };
                string encoded = token.Encode(JoseTestKit.PrivateKey(keyPair));
                string[] parts = encoded.Split('.');

                // What BamJwtToken wrote before the refactor, computed the old way.
                string legacyHeader = Base64Url(JsonSerializer.Serialize(new Dictionary<string, object> { ["alg"] = "ES256", ["typ"] = "JWT" }));
                string legacyPayload = Base64Url(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["sub"] = "alice",
                    ["sid"] = "session-1",
                    ["iss"] = "bam-test",
                    ["iat"] = token.IssuedAt.ToUnixTimeSeconds(),
                    ["exp"] = token.Expiry.ToUnixTimeSeconds(),
                    [BamJwtToken.KeyFingerprintClaim] = new string('a', 64),
                    ["aud"] = "https://bambot.net",
                }));
                Es256CompactJws.TryParse(encoded, out CompactJws? parsed);
                return new BamJwtOutcome(
                    parts[0] == legacyHeader,
                    parts[1] == legacyPayload,
                    BamJwtToken.Verify(encoded, JoseTestKit.PublicKey(keyPair)),
                    Es256CompactJws.Verify(encoded, JoseTestKit.PublicKey(keyPair), EcdsaSignatureEncoding.Raw),
                    parsed is not null && parsed.Signature.Length != 64 && parsed.Signature[0] == 0x30);
            })
        .TheTest
        .ShouldPass<BamJwtOutcome>((because, outcome) =>
        {
            because.ItsTrue("the header is what it was", outcome.SameHeader);
            because.ItsTrue("the payload is what it was", outcome.SamePayload);
            because.ItsTrue("BamJwtToken.Verify accepts it", outcome.Verifies);
            because.ItsTrue("it doesn't verify as a raw signature", !outcome.VerifiesAsRaw);
            because.ItsTrue("the signature is still a DER sequence", outcome.SignatureIsDer);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseBamJwtTokensWhoseHeaderDoesntNameEs256()
    {
        When.A<EccPublicPrivateKeyPair>("verifies BamJwtTokens signed with the right key but a header without alg, with es256, or with an alg that doesn't decode (bam.protocol#318 review)",
            () => new EccPublicPrivateKeyPair(),
            keyPair =>
            {
                Dictionary<string, object> claims = new Dictionary<string, object> { ["sub"] = "alice", ["sid"] = "s", ["iss"] = "bam" };
                string noAlg = Es256CompactJws.Sign(new Dictionary<string, object> { ["typ"] = "JWT" }, claims, JoseTestKit.PrivateKey(keyPair), EcdsaSignatureEncoding.Der);
                string lowercase = Es256CompactJws.Sign(new Dictionary<string, object> { ["alg"] = "es256", ["typ"] = "JWT" }, claims, JoseTestKit.PrivateKey(keyPair), EcdsaSignatureEncoding.Der);
                string[] good = new BamJwtToken("s", "alice", "bam").Encode(JoseTestKit.PrivateKey(keyPair)).Split('.');
                string undecodable = $"{Base64Url("{\"alg\":\"\\ud800\",\"typ\":\"JWT\"}")}.{good[1]}.{good[2]}";
                bool threw = false;
                bool undecodableVerified = true;
                try
                {
                    undecodableVerified = BamJwtToken.Verify(undecodable, JoseTestKit.PublicKey(keyPair));
                }
                catch (Exception)
                {
                    threw = true;
                }

                return new HeaderRuleOutcome(
                    BamJwtToken.Verify(string.Join('.', good), JoseTestKit.PublicKey(keyPair)),
                    BamJwtToken.Verify(noAlg, JoseTestKit.PublicKey(keyPair)),
                    BamJwtToken.Verify(lowercase, JoseTestKit.PublicKey(keyPair)),
                    undecodableVerified,
                    threw);
            })
        .TheTest
        .ShouldPass<HeaderRuleOutcome>((because, outcome) =>
        {
            because.ItsTrue("a token with the ES256 header verifies", outcome.GoodVerifies);
            because.ItsTrue("a token with no alg is refused", !outcome.NoAlgVerifies);
            because.ItsTrue("a token with alg es256 is refused", !outcome.LowercaseVerifies);
            because.ItsTrue("a token whose alg doesn't decode is refused", !outcome.UndecodableVerifies);
            because.ItsTrue("without throwing", !outcome.Threw);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseSignedTokensThatListCriticalExtensions()
    {
        When.A<EccPublicPrivateKeyPair>("verifies signed JWSs whose header lists an unknown crit extension or b64 (bam.protocol#318 review r2)",
            () => new EccPublicPrivateKeyPair(),
            keyPair =>
            {
                Dictionary<string, object> claims = new Dictionary<string, object> { ["sub"] = "alice" };
                string plain = Es256CompactJws.Sign(new Dictionary<string, object> { ["alg"] = Es256CompactJws.Algorithm }, claims, JoseTestKit.PrivateKey(keyPair));
                string unknown = Es256CompactJws.Sign(
                    new Dictionary<string, object> { ["alg"] = Es256CompactJws.Algorithm, ["crit"] = new[] { "exp2" }, ["exp2"] = 1 },
                    claims, JoseTestKit.PrivateKey(keyPair));
                string b64 = Es256CompactJws.Sign(
                    new Dictionary<string, object> { ["alg"] = Es256CompactJws.Algorithm, ["crit"] = new[] { "b64" }, ["b64"] = false },
                    claims, JoseTestKit.PrivateKey(keyPair));
                return new CritOutcome(
                    Es256CompactJws.Verify(plain, JoseTestKit.PublicKey(keyPair)),
                    Es256CompactJws.Verify(unknown, JoseTestKit.PublicKey(keyPair)),
                    Es256CompactJws.Verify(b64, JoseTestKit.PublicKey(keyPair)),
                    Es256CompactJws.TryParse(unknown, out CompactJws? _));
            })
        .TheTest
        .ShouldPass<CritOutcome>((because, outcome) =>
        {
            because.ItsTrue("the same token without crit verifies", outcome.PlainVerifies);
            because.ItsTrue("a token listing an unknown crit extension is refused", !outcome.UnknownCritVerifies);
            because.ItsTrue("a token listing b64 is refused", !outcome.B64Verifies);
            because.ItsTrue("and it doesn't parse", !outcome.UnknownCritParses);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseMalformedCompactSerializations()
    {
        When.A<string[]>("parses malformed JWS text (bam.protocol#315)",
            () => new[]
            {
                "",
                "a.b",
                "a.b.c.d",
                Base64Url("{}") + "." + Base64Url("[]") + ".AA",
                Base64Url("{}") + "=." + Base64Url("{}") + ".AA",
                Base64Url("{}") + "." + Base64Url("not json") + ".AA",
                Base64Url("{\"alg\":\"\\ud800\"}") + "." + Base64Url("{}") + ".AA",
                Base64Url("{}") + "." + Base64Url("{\"a\":[\"\\udc00\"]}") + ".AA",
                Base64Url(InvalidUtf8("{\"alg\":\"ES", "256\"}")) + "." + Base64Url("{}") + ".AA",
                Base64Url("{}") + "." + Base64Url(InvalidUtf8("{\"jti\":\"a", "b\"}")) + ".AA",
                Base64Url("{\"alg\":\"ES256\",\"crit\":[\"exp2\"],\"exp2\":1}") + "." + Base64Url("{}") + ".AA",
                new string('a', Es256CompactJws.MaxLength + 1),
            },
            samples => samples.Count(sample => Es256CompactJws.TryParse(sample, out CompactJws? _)))
        .TheTest
        .ShouldPass<int>((because, accepted) =>
        {
            because.ItsTrue($"none of them parse ({accepted} did)", accepted == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static string Base64Url(string text)
    {
        return Base64Url(Encoding.UTF8.GetBytes(text));
    }

    private static string Base64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// UTF-8 for <paramref name="before"/> and <paramref name="after"/> with a raw <c>0xFF</c> byte between them, which no
    /// valid UTF-8 contains, so it reaches the decoder as bytes rather than as an escape.
    /// </summary>
    private static byte[] InvalidUtf8(string before, string after)
    {
        return Encoding.UTF8.GetBytes(before).Concat(new byte[] { 0xFF }).Concat(Encoding.UTF8.GetBytes(after)).ToArray();
    }

    private sealed record RoundTripOutcome(bool Verifies, int SignatureLength, string? Subject, bool VerifiesAsDer, bool OtherKeyVerifies, bool TamperedVerifies, bool NoneHeaderVerifies);

    private sealed record CritOutcome(bool PlainVerifies, bool UnknownCritVerifies, bool B64Verifies, bool UnknownCritParses);

    private sealed record HeaderRuleOutcome(bool GoodVerifies, bool NoAlgVerifies, bool LowercaseVerifies, bool UndecodableVerifies, bool Threw);

    private sealed record BamJwtOutcome(bool SameHeader, bool SamePayload, bool Verifies, bool VerifiesAsRaw, bool SignatureIsDer);
}
