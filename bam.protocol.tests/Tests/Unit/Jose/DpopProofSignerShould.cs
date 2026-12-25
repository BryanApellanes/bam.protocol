using System.Security.Cryptography;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Jose;

[UnitTestMenu("DpopProofSigner should")]
public class DpopProofSignerShould : UnitTestMenuContainer
{
    private static readonly Uri TokenEndpoint = new Uri("https://test.whoiam.is/oauth/token");
    private static readonly Uri UserInfo = new Uri("https://test.whoiam.is/oauth/userinfo");

    [UnitTest]
    public void SignProofsTheVerifierAccepts()
    {
        When.A<string>("signs proofs for the token endpoint and for userinfo with an access token and a nonce (bam.protocol#320)", () => "proofs", (_) =>
        {
            using DpopProofSigner signer = DpopProofSigner.Create();
            DateTimeOffset fractional = JoseTestKit.Now.AddMilliseconds(750);
            string atToken = signer.Proof("POST", new Uri("https://test.whoiam.is/oauth/token?x=1#frag"), fractional);
            string atUserInfo = signer.Proof("GET", UserInfo, JoseTestKit.Now, accessToken: "access-token-1", nonce: "nonce-from-server");
            DpopProofResult token = Verify(atToken, "POST", TokenEndpoint, null);
            DpopProofResult userInfo = Verify(atUserInfo, "GET", UserInfo, "access-token-1");
            DpopProofResult otherToken = Verify(atUserInfo, "GET", UserInfo, "access-token-2");
            Es256CompactJws.TryParse(atToken, out CompactJws? tokenJws);
            Es256CompactJws.TryParse(atUserInfo, out CompactJws? userInfoJws);
            string another = signer.Proof("POST", TokenEndpoint, JoseTestKit.Now);
            Es256CompactJws.TryParse(another, out CompactJws? anotherJws);
            return new ProofOutcome(signer.Thumbprint, token, userInfo, otherToken, tokenJws!, userInfoJws!, anotherJws!);
        })
        .TheTest
        .ShouldPass<ProofOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the token endpoint proof is valid ({outcome.Token.Status})", outcome.Token.IsValid);
            because.ItsTrue("and bound to the signer's thumbprint", outcome.Token.Proof!.Jkt == outcome.Thumbprint);
            because.ItsTrue($"its htu leaves out the query and fragment ({outcome.TokenJws.PayloadString("htu")})", outcome.TokenJws.PayloadString("htu") == TokenEndpoint.ToString());
            because.ItsTrue("its iat is in whole seconds", outcome.Token.Proof.Iat == JoseTestKit.Now && outcome.TokenJws.Payload.GetProperty("iat").TryGetInt64(out long _));
            because.ItsTrue("it carries no ath and no nonce", outcome.Token.Proof.Ath is null && outcome.TokenJws.PayloadString("nonce") is null);
            because.ItsTrue($"the userinfo proof is valid with its access token ({outcome.UserInfo.Status})", outcome.UserInfo.IsValid && outcome.UserInfo.Proof!.Ath == DpopProofVerifier.AccessTokenHash("access-token-1"));
            because.ItsTrue($"but not with another ({outcome.OtherToken.Status})", !outcome.OtherToken.IsValid);
            because.ItsTrue("and carries the server's nonce", outcome.UserInfoJws.PayloadString("nonce") == "nonce-from-server");
            because.ItsTrue("each proof has its own jti", outcome.AnotherJws.PayloadString("jti") != outcome.TokenJws.PayloadString("jti"));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepItsKeyAcrossPkcs8AndRefuseAnythingElse()
    {
        When.A<string>("writes the key as PKCS#8, reads it back, and reads keys that aren't P-256 private keys (bam.protocol#320)", () => "keys", (_) =>
        {
            using DpopProofSigner original = DpopProofSigner.Create();
            using DpopProofSigner? read = DpopProofSigner.FromPkcs8(original.ToPkcs8());
            DpopProofResult proof = read is null ? DpopProofResult.Refused(DpopProofStatus.Malformed) : Verify(read.Proof("POST", TokenEndpoint, JoseTestKit.Now), "POST", TokenEndpoint, null);
            using ECDsa p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            byte[] valid = Convert.FromBase64String(original.ToPkcs8().Replace('-', '+').Replace('_', '/').PadRight((original.ToPkcs8().Length + 3) / 4 * 4, '='));
            Dictionary<string, bool> refused = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["null"] = DpopProofSigner.FromPkcs8(null) is null,
                ["empty"] = DpopProofSigner.FromPkcs8(string.Empty) is null,
                ["not base64url"] = DpopProofSigner.FromPkcs8("not+base64/url=") is null,
                ["not a key"] = DpopProofSigner.FromPkcs8(B64(new byte[] { 1, 2, 3, 4 })) is null,
                ["a P-384 key"] = DpopProofSigner.FromPkcs8(B64(p384.ExportPkcs8PrivateKey())) is null,
                ["a key with bytes after it"] = DpopProofSigner.FromPkcs8(B64(valid.Concat(new byte[] { 0 }).ToArray())) is null,
                ["too long"] = DpopProofSigner.FromPkcs8(new string('A', DpopProofSigner.MaxEncodedKeyLength + 1)) is null,
                ["an unknown curve OID"] = RefusedWithoutThrowing(B64(UnknownCurve(valid))),
                ["explicit curve parameters"] = RefusedWithoutThrowing(ExplicitCurveKey()),
            };
            return new KeyOutcome(original.Thumbprint, read?.Thumbprint, proof, refused);
        })
        .TheTest
        .ShouldPass<KeyOutcome>((because, outcome) =>
        {
            because.ItsTrue("the key read back has the same thumbprint", outcome.ReadThumbprint == outcome.Thumbprint);
            because.ItsTrue($"and signs proofs the verifier accepts ({outcome.Proof.Status})", outcome.Proof.IsValid && outcome.Proof.Proof!.Jkt == outcome.Thumbprint);
            List<string> accepted = outcome.Refused.Where(pair => !pair.Value).Select(pair => pair.Key).ToList();
            because.ItsTrue($"everything else is refused (accepted: {string.Join(", ", accepted)})", accepted.Count == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseTargetsNoServerWouldAccept()
    {
        When.A<string>("asks for proofs with a relative URI, a non-HTTP URI and a blank method (bam.protocol#320)", () => "targets", (_) =>
        {
            using DpopProofSigner signer = DpopProofSigner.Create();
            Dictionary<string, bool> thrown = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["relative"] = Throws(() => signer.Proof("POST", new Uri("/oauth/token", UriKind.Relative), JoseTestKit.Now)),
                ["file"] = Throws(() => signer.Proof("POST", new Uri("file:///c:/x"), JoseTestKit.Now)),
                ["ftp"] = Throws(() => signer.Proof("POST", new Uri("ftp://test.whoiam.is/oauth/token"), JoseTestKit.Now)),
                ["blank method"] = Throws(() => signer.Proof("  ", TokenEndpoint, JoseTestKit.Now)),
            };
            return thrown;
        })
        .TheTest
        .ShouldPass<Dictionary<string, bool>>((because, thrown) =>
        {
            List<string> signed = thrown.Where(pair => !pair.Value).Select(pair => pair.Key).ToList();
            because.ItsTrue($"each throws rather than signing a proof no server would accept (signed: {string.Join(", ", signed)})", signed.Count == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepUserInfoOutAndWriteTheHostAsAServerSeesIt()
    {
        When.A<string>("signs proofs for a URI with user info, one with only a password, and an internationalized host (bam.protocol#320, #322)", () => "hosts", (_) =>
        {
            using DpopProofSigner signer = DpopProofSigner.Create();
            string withUser = signer.Proof("POST", new Uri("https://user:secret@test.whoiam.is/oauth/token?q=1#f"), JoseTestKit.Now);
            string idn = signer.Proof("POST", new Uri("https://b\u00fccher.example/oauth/token"), JoseTestKit.Now);
            string passwordOnly = signer.Proof("POST", new Uri("https://:secret@test.whoiam.is/oauth/token"), JoseTestKit.Now);
            Es256CompactJws.TryParse(withUser, out CompactJws? withUserJws);
            Es256CompactJws.TryParse(passwordOnly, out CompactJws? passwordOnlyJws);
            Es256CompactJws.TryParse(idn, out CompactJws? idnJws);
            DpopProofResult userVerified = Verify(withUser, "POST", TokenEndpoint, null);
            DpopProofResult idnVerified = Verify(idn, "POST", new Uri("https://xn--bcher-kva.example/oauth/token"), null);
            return new HostOutcome(withUserJws!.PayloadString("htu"), idnJws!.PayloadString("htu"), userVerified, idnVerified, passwordOnlyJws!.PayloadString("htu"));
        })
        .TheTest
        .ShouldPass<HostOutcome>((because, outcome) =>
        {
            because.ItsTrue($"user info is left out of htu ({outcome.UserHtu})", outcome.UserHtu == TokenEndpoint.ToString());
            because.ItsTrue($"and the proof verifies against the plain endpoint ({outcome.UserVerified.Status})", outcome.UserVerified.IsValid);
            because.ItsTrue($"a password with no user name is left out too, rather than throwing ({outcome.PasswordOnlyHtu})", outcome.PasswordOnlyHtu == TokenEndpoint.ToString());
            because.ItsTrue($"an internationalized host is written in punycode ({outcome.IdnHtu})", outcome.IdnHtu == "https://xn--bcher-kva.example/oauth/token");
            because.ItsTrue($"so it verifies against the request a server sees ({outcome.IdnVerified.Status})", outcome.IdnVerified.IsValid);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// Returns true only when <see cref="DpopProofSigner.FromPkcs8"/> returns null; an exception counts as not refused.
    /// </summary>
    private static bool RefusedWithoutThrowing(string encoded)
    {
        try
        {
            using DpopProofSigner? read = DpopProofSigner.FromPkcs8(encoded);
            return read is null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The same key with its curve OID (1.2.840.10045.3.1.7) changed to one no platform knows.
    /// </summary>
    private static byte[] UnknownCurve(byte[] pkcs8)
    {
        byte[] p256 = { 0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07 };
        byte[] copy = (byte[])pkcs8.Clone();
        for (int i = 0; i <= copy.Length - p256.Length; i++)
        {
            if (copy.AsSpan(i, p256.Length).SequenceEqual(p256))
            {
                copy[i + p256.Length - 1] = 0x63;
                return copy;
            }
        }

        throw new InvalidOperationException("the P-256 OID wasn't found in the key");
    }

    /// <summary>
    /// A P-256 key written with explicit curve parameters, so its curve has no OID.
    /// </summary>
    private static string ExplicitCurveKey()
    {
        using ECDsa named = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa explicitKey = ECDsa.Create(named.ExportExplicitParameters(true));
        return B64(explicitKey.ExportPkcs8PrivateKey());
    }

    private static string B64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static DpopProofResult Verify(string proof, string method, Uri uri, string? accessToken)
    {
        return new DpopProofVerifier(new TestNonceStore(), new FixedTimeProvider(JoseTestKit.Now)).VerifyAsync(proof, method, uri, accessToken).AsTask().GetAwaiter().GetResult();
    }

    private sealed record ProofOutcome(string Thumbprint, DpopProofResult Token, DpopProofResult UserInfo, DpopProofResult OtherToken, CompactJws TokenJws, CompactJws UserInfoJws, CompactJws AnotherJws);

    private sealed record HostOutcome(string? UserHtu, string? IdnHtu, DpopProofResult UserVerified, DpopProofResult IdnVerified, string? PasswordOnlyHtu);

    private sealed record KeyOutcome(string Thumbprint, string? ReadThumbprint, DpopProofResult Proof, Dictionary<string, bool> Refused);
}
