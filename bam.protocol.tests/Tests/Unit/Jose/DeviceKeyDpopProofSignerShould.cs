using System.Security.Cryptography;
using Bam.Encryption.DeviceKeys;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Jose;

/// <summary>
/// DPoP proofs signed by a device key (bam.protocol#344): the key stays in its <see cref="IDeviceKeyStore"/>, and the
/// proofs are the ones <see cref="DpopProofVerifier"/> accepts from the in-memory signer.
/// </summary>
[UnitTestMenu("DeviceKeyDpopProofSigner should", Selector = "dkdp")]
public class DeviceKeyDpopProofSignerShould : UnitTestMenuContainer
{
    private const string Scope = "dpop.connectd.dev";
    private static readonly Uri TokenEndpoint = new Uri("https://test.whoiam.is/oauth/token");
    private static readonly Uri Api = new Uri("https://dev.connectd.io/api/social/timeline");

    [UnitTest]
    public void SignProofsTheVerifierAccepts()
    {
        When.A<string>("makes a DPoP device key and signs a token endpoint proof and a resource proof with ath and a nonce", () => "device key", (_) =>
        {
            using InMemoryDeviceKeyStore store = new InMemoryDeviceKeyStore();
            DeviceKeyDpopProofSigner signer = Create(store);
            string atToken = signer.ProofAsync("POST", new Uri("https://test.whoiam.is/oauth/token?x=1#frag"), JoseTestKit.Now.AddMilliseconds(750)).GetAwaiter().GetResult();
            string atApi = signer.ProofAsync("GET", Api, JoseTestKit.Now, accessToken: "access-token-1", nonce: "nonce-from-server").GetAwaiter().GetResult();
            string another = signer.ProofAsync("POST", TokenEndpoint, JoseTestKit.Now).GetAwaiter().GetResult();
            DeviceKeyInfo stored = store.GetAsync(signer.KeyId).GetAwaiter().GetResult().Value!;
            Es256CompactJws.TryParse(atToken, out CompactJws? tokenJws);
            Es256CompactJws.TryParse(another, out CompactJws? anotherJws);
            Es256CompactJws.TryParse(atApi, out CompactJws? apiJws);
            return new DeviceProofOutcome(
                signer.Thumbprint,
                Jwk.FromPem(PemOf(stored.PublicKeySpki)).Thumbprint(),
                stored.Id.Scope,
                stored.Access,
                Verify(atToken, "POST", TokenEndpoint, null),
                Verify(atApi, "GET", Api, "access-token-1"),
                Verify(atApi, "GET", Api, "access-token-2"),
                tokenJws!,
                apiJws!,
                anotherJws!,
                atToken[0]);
        })
        .TheTest
        .ShouldPass<DeviceProofOutcome>((because, outcome) =>
        {
            because.ItsTrue("the signer's thumbprint is the stored key's", outcome.Thumbprint == outcome.StoredThumbprint);
            because.ItsTrue($"the key is in the DPoP scope ({outcome.Scope}) and never prompts ({outcome.Access})", outcome.Scope == Scope && outcome.Access == DeviceKeyAccess.None);
            because.ItsTrue($"the token endpoint proof verifies ({outcome.Token.Status})", outcome.Token.IsValid);
            because.ItsTrue("bound to the device key's thumbprint", outcome.Token.Proof!.Jkt == outcome.Thumbprint);
            because.ItsTrue($"its htu leaves out the query and fragment ({outcome.TokenJws.PayloadString("htu")})", outcome.TokenJws.PayloadString("htu") == TokenEndpoint.ToString());
            because.ItsTrue("its iat is in whole seconds", outcome.Token.Proof.Iat == JoseTestKit.Now);
            because.ItsTrue($"the resource proof verifies with its access token ({outcome.Api.Status})", outcome.Api.IsValid && outcome.Api.Proof!.Ath == DpopProofVerifier.AccessTokenHash("access-token-1"));
            because.ItsTrue($"but not with another ({outcome.OtherToken.Status})", !outcome.OtherToken.IsValid);
            because.ItsTrue("and carries the server's nonce", outcome.ApiJws.PayloadString("nonce") == "nonce-from-server");
            because.ItsTrue("each proof has its own jti", outcome.AnotherJws.PayloadString("jti") != outcome.TokenJws.PayloadString("jti"));
            because.ItsTrue($"what the key signs can't be read as a tagged payload or a certificate (starts with '{outcome.FirstByte}')", outcome.FirstByte == 'e');
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseWhatTheKeyDidNotSign()
    {
        When.A<string>("signs with a deleted key, a store that answers with another key's signature or malformed DER, and a cancelled token", () => "refusals", (_) =>
        {
            using InMemoryDeviceKeyStore store = new InMemoryDeviceKeyStore();
            DeviceKeyDpopProofSigner deleted = Create(store);
            store.DeleteAsync(deleted.KeyId).GetAwaiter().GetResult();
            Dictionary<string, string> results = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["deleted key"] = Outcome(deleted, CancellationToken.None),
                ["another key's signature"] = Outcome(Create(new TamperingStore(store, Tamper.AnotherKey)), CancellationToken.None),
                ["trailing bytes after the DER"] = Outcome(Create(new TamperingStore(store, Tamper.TrailingBytes)), CancellationToken.None),
                ["a negative integer"] = Outcome(Create(new TamperingStore(store, Tamper.NegativeInteger)), CancellationToken.None),
                ["an integer longer than 32 bytes"] = Outcome(Create(new TamperingStore(store, Tamper.LongInteger)), CancellationToken.None),
                ["no signature at all"] = Outcome(Create(new TamperingStore(store, Tamper.Empty)), CancellationToken.None),
                ["a cancelled token"] = Outcome(Create(store), new CancellationToken(true)),
                ["a store that reports a cancelled prompt"] = Outcome(Create(new TamperingStore(store, Tamper.CancelledPrompt)), CancellationToken.None),
            };
            DeviceKeyResult<DeviceKeyDpopProofSigner> hardware = DeviceKeyDpopProofSigner.CreateAsync(store, Scope).GetAwaiter().GetResult();
            DeviceKeyResult<DeviceKeyDpopProofSigner> missing = DeviceKeyDpopProofSigner.ForKeyAsync(store, new DeviceKeyId(Scope, "missing")).GetAwaiter().GetResult();
            DeviceKeyDpopProofSigner kept = Create(store);
            DeviceKeyResult<DeviceKeyDpopProofSigner> reopened = DeviceKeyDpopProofSigner.ForKeyAsync(store, kept.KeyId).GetAwaiter().GetResult();
            return new RefusalOutcome(results, hardware.Error?.Category, missing.Error?.Category, reopened.Value?.Thumbprint == kept.Thumbprint);
        })
        .TheTest
        .ShouldPass<RefusalOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a deleted key is reported as missing ({outcome.Results["deleted key"]})", outcome.Results["deleted key"] == "signing:KeyNotFound");
            foreach (string tampered in new[] { "another key's signature", "trailing bytes after the DER", "a negative integer", "an integer longer than 32 bytes", "no signature at all" })
            {
                because.ItsTrue($"{tampered} is refused rather than sent ({outcome.Results[tampered]})", outcome.Results[tampered] == "signing:PlatformFailure");
            }

            because.ItsTrue($"a cancelled token ends as cancellation ({outcome.Results["a cancelled token"]})", outcome.Results["a cancelled token"] == "cancelled");
            because.ItsTrue($"a prompt the person dismissed is the store's Cancelled ({outcome.Results["a store that reports a cancelled prompt"]})", outcome.Results["a store that reports a cancelled prompt"] == "signing:Cancelled");
            because.ItsTrue($"a software store won't make a key that asks for hardware ({outcome.HardwareRefusal})", outcome.HardwareRefusal == DeviceKeyErrorCategory.NotSupported);
            because.ItsTrue($"a key that isn't there can't be reopened ({outcome.MissingRefusal})", outcome.MissingRefusal == DeviceKeyErrorCategory.KeyNotFound);
            because.ItsTrue("a key that is there reopens with the same thumbprint", outcome.Reopened);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static DeviceKeyDpopProofSigner Create(IDeviceKeyStore store)
    {
        DeviceKeyResult<DeviceKeyDpopProofSigner> created = DeviceKeyDpopProofSigner.CreateAsync(store, Scope, DeviceKeyProtection.Software).GetAwaiter().GetResult();
        return created.Value ?? throw new InvalidOperationException($"the key wasn't made: {created.Error?.Message}");
    }

    private static string Outcome(DeviceKeyDpopProofSigner signer, CancellationToken cancellationToken)
    {
        try
        {
            signer.ProofAsync("POST", TokenEndpoint, JoseTestKit.Now, null, null, cancellationToken).GetAwaiter().GetResult();
            return "signed";
        }
        catch (DeviceKeySigningException ex)
        {
            return "signing:" + ex.Error.Category;
        }
        catch (OperationCanceledException)
        {
            return "cancelled";
        }
    }

    private static string PemOf(byte[] spki)
    {
        using ECDsa key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(spki, out int _);
        return key.ExportSubjectPublicKeyInfoPem();
    }

    private static DpopProofResult Verify(string proof, string method, Uri uri, string? accessToken)
    {
        return new DpopProofVerifier(new TestNonceStore(), new FixedTimeProvider(JoseTestKit.Now)).VerifyAsync(proof, method, uri, accessToken).AsTask().GetAwaiter().GetResult();
    }

    private enum Tamper
    {
        AnotherKey,
        TrailingBytes,
        NegativeInteger,
        LongInteger,
        Empty,
        CancelledPrompt,
    }

    /// <summary>
    /// A store that keeps its keys in an inner store but answers a signature request with something other than the
    /// key's signature of the data, as a broken store or one whose key was replaced under the same id would.
    /// </summary>
    private sealed class TamperingStore : IDeviceKeyStore
    {
        private readonly IDeviceKeyStore _inner;
        private readonly Tamper _tamper;

        public TamperingStore(IDeviceKeyStore inner, Tamper tamper)
        {
            _inner = inner;
            _tamper = tamper;
        }

        public Task<DeviceKeyCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => _inner.GetCapabilitiesAsync(cancellationToken);

        public Task<DeviceKeyResult<DeviceKeyInfo>> CreateAsync(DeviceKeyCreateRequest request, CancellationToken cancellationToken = default) => _inner.CreateAsync(request, cancellationToken);

        public Task<DeviceKeyResult<DeviceKeyInfo>> GetAsync(DeviceKeyId id, CancellationToken cancellationToken = default) => _inner.GetAsync(id, cancellationToken);

        public Task<DeviceKeyResult<IReadOnlyList<DeviceKeyInfo>>> ListAsync(string scope, CancellationToken cancellationToken = default) => _inner.ListAsync(scope, cancellationToken);

        public Task<DeviceKeyResult<bool>> DeleteAsync(DeviceKeyId id, CancellationToken cancellationToken = default) => _inner.DeleteAsync(id, cancellationToken);

        public async Task<DeviceKeyResult<DeviceKeySignature>> SignAsync(DeviceKeyId id, byte[] data, string? promptReason = null, CancellationToken cancellationToken = default)
        {
            if (_tamper == Tamper.CancelledPrompt)
            {
                return DeviceKeyResult<DeviceKeySignature>.Failure(DeviceKeyErrorCategory.Cancelled, "The person dismissed the prompt.");
            }

            DeviceKeyResult<DeviceKeySignature> real = await _inner.SignAsync(id, data, promptReason, cancellationToken);
            byte[] der = real.Value!.Der;
            byte[] tampered = _tamper switch
            {
                Tamper.AnotherKey => AnotherKeysSignature(data),
                Tamper.TrailingBytes => der.Concat(new byte[] { 0 }).ToArray(),
                Tamper.NegativeInteger => new byte[] { 0x30, 0x06, 0x02, 0x01, 0x80, 0x02, 0x01, 0x01 },
                Tamper.LongInteger => LongIntegerSignature(),
                _ => Array.Empty<byte>(),
            };
            return DeviceKeyResult<DeviceKeySignature>.Success(new DeviceKeySignature { Id = id, Der = tampered });
        }

        private static byte[] AnotherKeysSignature(byte[] data)
        {
            using ECDsa other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return other.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }

        private static byte[] LongIntegerSignature()
        {
            // SEQUENCE { INTEGER (33 bytes, no sign padding), INTEGER 1 }
            List<byte> der = new List<byte> { 0x30, 0x26, 0x02, 0x21 };
            der.AddRange(Enumerable.Repeat((byte)0x7F, 33));
            der.AddRange(new byte[] { 0x02, 0x01, 0x01 });
            return der.ToArray();
        }
    }

    private sealed record DeviceProofOutcome(string Thumbprint, string StoredThumbprint, string Scope, DeviceKeyAccess Access, DpopProofResult Token, DpopProofResult Api, DpopProofResult OtherToken,
        CompactJws TokenJws, CompactJws ApiJws, CompactJws AnotherJws, char FirstByte);

    private sealed record RefusalOutcome(Dictionary<string, string> Results, DeviceKeyErrorCategory? HardwareRefusal, DeviceKeyErrorCategory? MissingRefusal, bool Reopened);
}
