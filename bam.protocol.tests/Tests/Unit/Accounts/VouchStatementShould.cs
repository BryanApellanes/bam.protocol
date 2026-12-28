using System.Numerics;
using System.Text;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;
using Bam.Protocol.ContentSignatures;
using Bam.Test;
using NSubstitute;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// In-person vouches signed by both people (<c>BAM-VOUCH-1</c>, socialkeyinfrastructure.io#12): the payload's one form,
/// the signer, and the verifier that needs both signatures.
/// </summary>
[UnitTestMenu("VouchStatement Should", Selector = "vouch")]
public class VouchStatementShould : UnitTestMenuContainer
{
    private const string VoucherChain = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string VoucheeChain = "2222222222222222222222222222222222222222222222222222222222222222";
    private const string Exchanged = "q8J3-x_Zk2nP0aLmVtR4wA";
    private const long Time = 1767225600;

    [UnitTest]
    public void PinTheCanonicalBytes()
    {
        When.A<VouchStatementShould>("builds the payload of a fixed vouch", () => this, _ =>
        {
            VouchStatement statement = VouchStatement.Unsigned(ProcessModes.Test, VoucherChain, VoucheeChain, Exchanged, Time);
            AccountKeyCodecResult<byte[]> payload = statement.Payload();
            AccountKeyCodecResult<byte[]> signedPayload = (statement with { VoucherSignature = new byte[] { 1 }, VoucheeSignature = new byte[] { 2 } }).Payload();
            List<string> knownTags = TaggedPayload.Tags.Concat(TaggedPayload.ReservedTags).ToList();
            return new PinOutcome(payload.Value is null ? string.Empty : Encoding.UTF8.GetString(payload.Value),
                payload.Value != null && signedPayload.Value != null && payload.Value.AsSpan().SequenceEqual(signedPayload.Value),
                knownTags.Count(tag => string.Equals(tag, VouchStatement.Tag, StringComparison.Ordinal)));
        })
        .TheTest
        .ShouldPass<PinOutcome>((because, outcome) =>
        {
            string expected = "BAM-VOUCH-1\nlevel:test\n"
                + "voucher:1111111111111111111111111111111111111111111111111111111111111111\n"
                + "vouchee:2222222222222222222222222222222222222222222222222222222222222222\n"
                + "exchanged:q8J3-x_Zk2nP0aLmVtR4wA\ntime:1767225600";
            because.ItsTrue($"the payload is the pinned vector ({outcome.Text.Replace("\n", "\\n")})", outcome.Text == expected);
            because.ItsTrue("the signatures aren't part of the payload, so both people sign the same bytes", outcome.SignaturesNotInPayload);
            because.ItsTrue($"no other listed tag is BAM-VOUCH-1: it appears at most once, its own registration ({outcome.TagListings})", outcome.TagListings <= 1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseFieldsThatCantMakeAPayload()
    {
        When.A<VouchStatementShould>("builds payloads from bad fields", () => this, _ =>
        {
            List<bool> refused = new List<bool>
            {
                !VouchStatement.Unsigned(ProcessModes.Test, VoucherChain, VoucherChain, Exchanged, Time).Payload().Succeeded,
                !VouchStatement.Unsigned(ProcessModes.Test, VoucherChain.ToUpperInvariant().Replace('1', 'A'), VoucheeChain, Exchanged, Time).Payload().Succeeded,
                !VouchStatement.Unsigned(ProcessModes.Test, VoucherChain, VoucheeChain, "short", Time).Payload().Succeeded,
                !VouchStatement.Unsigned(ProcessModes.Test, VoucherChain, VoucheeChain, "has a space in it, too long", Time).Payload().Succeeded,
                !VouchStatement.Unsigned(ProcessModes.Test, VoucherChain, VoucheeChain, Exchanged, -1).Payload().Succeeded,
                !VouchStatement.Unsigned((ProcessModes)99, VoucherChain, VoucheeChain, Exchanged, Time).Payload().Succeeded,
            };
            return new FieldOutcome(refused);
        })
        .TheTest
        .ShouldPass<FieldOutcome>((because, outcome) =>
        {
            because.ItsTrue("a vouch for one's own chain is refused", outcome.Refused[0]);
            because.ItsTrue("a chain id that isn't lowercase hex is refused", outcome.Refused[1]);
            because.ItsTrue("an exchanged value shorter than 16 characters is refused", outcome.Refused[2]);
            because.ItsTrue("an exchanged value outside the base64url alphabet is refused", outcome.Refused[3]);
            because.ItsTrue("a negative time is refused", outcome.Refused[4]);
            because.ItsTrue("an undefined level is refused", outcome.Refused[5]);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void VerifyAVouchSignedByBoth()
    {
        When.A<VouchStatementShould>("has two phones each sign their side, then checks the vouch", () => this, _ =>
        {
            using VouchPair pair = new VouchPair();
            VouchStatement signed = pair.SignedByBoth();
            VouchVerifier verifier = new VouchVerifier(new DetachedSignatureVerifier());
            VouchVerification verified = verifier.Verify(signed, pair.VoucherSpki, pair.VoucheeSpki);
            FixedStanding counting = new FixedStanding(VouchKeyStanding.Counts, VouchKeyStanding.Counts);
            VouchVerification withStanding = verifier.VerifyAsync(signed, pair.VoucherSpki, pair.VoucheeSpki, counting).GetAwaiter().GetResult();
            VouchVerification voucheeStopped = verifier.VerifyAsync(signed, pair.VoucherSpki, pair.VoucheeSpki, new FixedStanding(VouchKeyStanding.Counts, VouchKeyStanding.DoesNotCount)).GetAwaiter().GetResult();
            VouchVerification voucherStopped = verifier.VerifyAsync(signed, pair.VoucherSpki, pair.VoucheeSpki, new FixedStanding(VouchKeyStanding.DoesNotCount, VouchKeyStanding.Counts)).GetAwaiter().GetResult();
            VouchVerification voucherUnknown = verifier.VerifyAsync(signed, pair.VoucherSpki, pair.VoucheeSpki, new FixedStanding(VouchKeyStanding.CannotTell, VouchKeyStanding.Counts)).GetAwaiter().GetResult();
            VouchVerification voucheeUnknown = verifier.VerifyAsync(signed, pair.VoucherSpki, pair.VoucheeSpki, new FixedStanding(VouchKeyStanding.Counts, VouchKeyStanding.CannotTell)).GetAwaiter().GetResult();
            VouchVerification undefinedAnswer = verifier.VerifyAsync(signed, pair.VoucherSpki, pair.VoucheeSpki, new FixedStanding((VouchKeyStanding)42, VouchKeyStanding.Counts)).GetAwaiter().GetResult();
            bool askedEachSideWithItsOwnChainAndKey = counting.Calls.Count == 2
                && counting.Calls[0].Party == VouchParty.Voucher && counting.Calls[0].ChainId == VoucherChain && counting.Calls[0].Spki.AsSpan().SequenceEqual(pair.VoucherSpki)
                && counting.Calls[1].Party == VouchParty.Vouchee && counting.Calls[1].ChainId == VoucheeChain && counting.Calls[1].Spki.AsSpan().SequenceEqual(pair.VoucheeSpki)
                && counting.Calls.All(call => call.Level == ProcessModes.Test && ReferenceEquals(call.Statement, signed));
            return new BothOutcome(signed.HasBothSignatures, verified.Refusal, withStanding.Refusal, voucheeStopped.Refusal, voucherStopped.Refusal,
                AccountKeyDerSignature.IsCanonical(signed.VoucherSignature) && AccountKeyDerSignature.IsCanonical(signed.VoucheeSignature),
                voucherUnknown.Refusal, voucheeUnknown.Refusal, undefinedAnswer.Refusal, askedEachSideWithItsOwnChainAndKey);
        })
        .TheTest
        .ShouldPass<BothOutcome>((because, outcome) =>
        {
            because.ItsTrue("the statement carries both signatures", outcome.HasBoth);
            because.ItsTrue("the signer writes each signature in its one DER form", outcome.Canonical);
            because.ItsTrue($"a vouch signed by both verifies ({outcome.Verified})", outcome.Verified == VouchRefusal.None);
            because.ItsTrue($"and is accepted when both keys count by their standing ({outcome.WithStanding})", outcome.WithStanding == VouchRefusal.None);
            because.ItsTrue($"a vouchee key without standing is refused ({outcome.VoucheeStopped})", outcome.VoucheeStopped == VouchRefusal.VoucheeKeyHasNoStanding);
            because.ItsTrue($"a voucher key without standing is refused ({outcome.VoucherStopped})", outcome.VoucherStopped == VouchRefusal.VoucherKeyHasNoStanding);
            because.ItsTrue($"a voucher key whose standing can't be told is refused ({outcome.VoucherUnknown})", outcome.VoucherUnknown == VouchRefusal.VoucherKeyStandingUnknown);
            because.ItsTrue($"a vouchee key whose standing can't be told is refused ({outcome.VoucheeUnknown})", outcome.VoucheeUnknown == VouchRefusal.VoucheeKeyStandingUnknown);
            because.ItsTrue($"an answer that isn't a defined standing is refused ({outcome.UndefinedAnswer})", outcome.UndefinedAnswer == VouchRefusal.VoucherKeyStandingUnknown);
            because.ItsTrue("each side is asked with its own chain, its own key, the statement and its level", outcome.AskedEachSideCorrectly);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAVouchWithOneSignature()
    {
        When.A<VouchStatementShould>("checks vouches only one person signed", () => this, _ =>
        {
            using VouchPair pair = new VouchPair();
            VouchStatement unsigned = pair.Unsigned();
            VouchStatement voucherOnly = pair.Sign(unsigned, VouchParty.Voucher);
            VouchStatement voucheeOnly = pair.Sign(unsigned, VouchParty.Vouchee);
            VouchVerifier verifier = new VouchVerifier(new DetachedSignatureVerifier());
            FixedStanding standing = new FixedStanding(VouchKeyStanding.Counts, VouchKeyStanding.Counts);
            VouchVerification voucherOnlyAsync = verifier.VerifyAsync(voucherOnly, pair.VoucherSpki, pair.VoucheeSpki, standing).GetAwaiter().GetResult();
            return new OneSignatureOutcome(verifier.Verify(voucherOnly, pair.VoucherSpki, pair.VoucheeSpki).Refusal,
                verifier.Verify(voucheeOnly, pair.VoucherSpki, pair.VoucheeSpki).Refusal,
                verifier.Verify(unsigned, pair.VoucherSpki, pair.VoucheeSpki).Refusal,
                voucherOnlyAsync.Refusal, standing.Calls.Count);
        })
        .TheTest
        .ShouldPass<OneSignatureOutcome>((because, outcome) =>
        {
            because.ItsTrue($"only the voucher signed: refused ({outcome.VoucherOnly})", outcome.VoucherOnly == VouchRefusal.MissingVoucheeSignature);
            because.ItsTrue($"only the vouchee signed: refused ({outcome.VoucheeOnly})", outcome.VoucheeOnly == VouchRefusal.MissingVoucherSignature);
            because.ItsTrue($"neither signed: refused ({outcome.Neither})", outcome.Neither == VouchRefusal.MissingVoucherSignature);
            because.ItsTrue($"the standing check doesn't rescue one signature ({outcome.VoucherOnlyWithStanding})", outcome.VoucherOnlyWithStanding == VouchRefusal.MissingVoucheeSignature);
            because.ItsTrue($"and isn't asked ({outcome.StandingCalls} calls)", outcome.StandingCalls == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAWrongKeyAChangedFieldOrASwappedChain()
    {
        When.A<VouchStatementShould>("checks a signed vouch against other keys and with its fields changed", () => this, _ =>
        {
            using VouchPair pair = new VouchPair();
            using InMemoryDeviceKeyStore strangerStore = new InMemoryDeviceKeyStore();
            byte[] strangerSpki = strangerStore.CreateAsync(new DeviceKeyCreateRequest { Scope = "account", Alias = "stranger", MinimumProtection = DeviceKeyProtection.Software })
                .GetAwaiter().GetResult().Value!.PublicKeySpki;
            VouchStatement signed = pair.SignedByBoth();
            VouchVerifier verifier = new VouchVerifier(new DetachedSignatureVerifier());
            Dictionary<string, VouchRefusal> results = new Dictionary<string, VouchRefusal>
            {
                ["wrong voucher key"] = verifier.Verify(signed, strangerSpki, pair.VoucheeSpki).Refusal,
                ["wrong vouchee key"] = verifier.Verify(signed, pair.VoucherSpki, strangerSpki).Refusal,
                ["keys swapped"] = verifier.Verify(signed, pair.VoucheeSpki, pair.VoucherSpki).Refusal,
                ["same key twice"] = verifier.Verify(signed, pair.VoucherSpki, pair.VoucherSpki).Refusal,
                ["key not canonical"] = verifier.Verify(signed, new byte[] { 0x30, 0x00 }, pair.VoucheeSpki).Refusal,
                ["exchanged changed"] = verifier.Verify(signed with { Exchanged = "AAAAAAAAAAAAAAAAAAAAAA" }, pair.VoucherSpki, pair.VoucheeSpki).Refusal,
                ["time changed"] = verifier.Verify(signed with { Time = Time + 1 }, pair.VoucherSpki, pair.VoucheeSpki).Refusal,
                ["level changed"] = verifier.Verify(signed with { Level = ProcessModes.Prod }, pair.VoucherSpki, pair.VoucheeSpki).Refusal,
                ["chain ids swapped"] = verifier.Verify(signed with { VoucherChainId = VoucheeChain, VoucheeChainId = VoucherChain }, pair.VoucherSpki, pair.VoucheeSpki).Refusal,
                ["chain ids and keys swapped"] = verifier.Verify(signed with { VoucherChainId = VoucheeChain, VoucheeChainId = VoucherChain }, pair.VoucheeSpki, pair.VoucherSpki).Refusal,
                ["signatures swapped"] = verifier.Verify(signed with { VoucherSignature = signed.VoucheeSignature, VoucheeSignature = signed.VoucherSignature }, pair.VoucherSpki, pair.VoucheeSpki).Refusal,
                ["high S"] = verifier.Verify(signed with { VoucherSignature = HighS(signed.VoucherSignature) }, pair.VoucherSpki, pair.VoucheeSpki).Refusal,
            };
            return new TamperOutcome(results);
        })
        .TheTest
        .ShouldPass<TamperOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a wrong voucher key is refused ({outcome.Results["wrong voucher key"]})", outcome.Results["wrong voucher key"] == VouchRefusal.BadVoucherSignature);
            because.ItsTrue($"a wrong vouchee key is refused ({outcome.Results["wrong vouchee key"]})", outcome.Results["wrong vouchee key"] == VouchRefusal.BadVoucheeSignature);
            because.ItsTrue($"the two keys swapped are refused ({outcome.Results["keys swapped"]})", outcome.Results["keys swapped"] == VouchRefusal.BadVoucherSignature);
            because.ItsTrue($"one key for both sides is refused ({outcome.Results["same key twice"]})", outcome.Results["same key twice"] == VouchRefusal.SameKey);
            because.ItsTrue($"a key that isn't canonical is refused ({outcome.Results["key not canonical"]})", outcome.Results["key not canonical"] == VouchRefusal.MalformedKey);
            because.ItsTrue($"a changed exchanged value is refused ({outcome.Results["exchanged changed"]})", outcome.Results["exchanged changed"] == VouchRefusal.BadVoucherSignature);
            because.ItsTrue($"a changed time is refused ({outcome.Results["time changed"]})", outcome.Results["time changed"] == VouchRefusal.BadVoucherSignature);
            because.ItsTrue($"a changed level is refused ({outcome.Results["level changed"]})", outcome.Results["level changed"] == VouchRefusal.BadVoucherSignature);
            because.ItsTrue($"swapped chain ids are refused ({outcome.Results["chain ids swapped"]})", outcome.Results["chain ids swapped"] == VouchRefusal.BadVoucherSignature);
            because.ItsTrue($"swapped chain ids with swapped keys are refused ({outcome.Results["chain ids and keys swapped"]})", outcome.Results["chain ids and keys swapped"] == VouchRefusal.BadVoucherSignature);
            because.ItsTrue($"swapped signatures are refused ({outcome.Results["signatures swapped"]})", outcome.Results["signatures swapped"] == VouchRefusal.BadVoucherSignature);
            because.ItsTrue($"a high-S signature is refused ({outcome.Results["high S"]})", outcome.Results["high S"] == VouchRefusal.NonCanonicalSignature);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseToSignAStatementThatCantBeEncoded()
    {
        When.A<VouchStatementShould>("asks the signer to sign a vouch for one's own chain", () => this, _ =>
        {
            using InMemoryDeviceKeyStore store = new InMemoryDeviceKeyStore();
            DeviceKeyInfo key = store.CreateAsync(new DeviceKeyCreateRequest { Scope = "account", Alias = "phone", MinimumProtection = DeviceKeyProtection.Software })
                .GetAwaiter().GetResult().Value!;
            DeviceKeyResult<VouchStatement> result = new VouchSigner(store)
                .SignAsync(VouchStatement.Unsigned(ProcessModes.Test, VoucherChain, VoucherChain, Exchanged, Time), VouchParty.Voucher, VoucherChain, key.Id)
                .GetAwaiter().GetResult();
            return new SignRefusalOutcome(result.Succeeded, result.Error?.Category);
        })
        .TheTest
        .ShouldPass<SignRefusalOutcome>((because, outcome) =>
        {
            because.ItsTrue("the signer refuses", !outcome.Succeeded);
            because.ItsTrue($"as an invalid request ({outcome.Category})", outcome.Category == DeviceKeyErrorCategory.InvalidRequest);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void AcceptNoVouchThroughTheChainStandingUntilItIsBuilt()
    {
        When.A<VouchStatementShould>("asks the chain-backed standing check about a key", () => this, _ =>
        {
            AccountChainVouchKeyStanding standing = new AccountChainVouchKeyStanding(Substitute.For<IAccountKeyChainSource>());
            bool threw = false;
            try
            {
                standing.StandingOfAsync(VouchStatement.Unsigned(ProcessModes.Test, VoucherChain, VoucheeChain, Exchanged, Time), VouchParty.Voucher, new byte[] { 1 }, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (NotImplementedException)
            {
                threw = true;
            }

            return new StandingStubOutcome(threw);
        })
        .TheTest
        .ShouldPass<StandingStubOutcome>((because, outcome) =>
        {
            because.ItsTrue("the chain-backed standing check isn't built yet, so it accepts nothing", outcome.Threw);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void SignOnlyForItsOwnSideAndReturnFailuresAsResults()
    {
        When.A<VouchStatementShould>("asks the signer to sign for the wrong side, through a failing store, and with a high-S signature", () => this, _ =>
        {
            using ScriptedStore store = new ScriptedStore();
            DeviceKeyInfo key = store.Create("phone");
            VouchSigner signer = new VouchSigner(store);
            VouchStatement unsigned = VouchStatement.Unsigned(ProcessModes.Test, VoucherChain, VoucheeChain, Exchanged, Time);

            DeviceKeyResult<VouchStatement> voucherAsVouchee = signer.SignAsync(unsigned, VouchParty.Voucher, VoucheeChain, key.Id).GetAwaiter().GetResult();
            DeviceKeyResult<VouchStatement> voucheeAsVoucher = signer.SignAsync(unsigned, VouchParty.Vouchee, VoucherChain, key.Id).GetAwaiter().GetResult();
            int promptsForMismatches = store.Signs;

            store.FailWith = new DeviceKeyError(DeviceKeyErrorCategory.KeyInvalidated, "The OS invalidated the key.");
            DeviceKeyResult<VouchStatement> failed = signer.SignAsync(unsigned, VouchParty.Voucher, VoucherChain, key.Id).GetAwaiter().GetResult();
            store.FailWith = null;

            store.Throw = true;
            DeviceKeyResult<VouchStatement> thrown = signer.SignAsync(unsigned, VouchParty.Voucher, VoucherChain, key.Id).GetAwaiter().GetResult();
            store.Throw = false;

            store.Rewrite = _ => new byte[] { 0x01, 0x02, 0x03 };
            DeviceKeyResult<VouchStatement> notDer = signer.SignAsync(unsigned, VouchParty.Voucher, VoucherChain, key.Id).GetAwaiter().GetResult();

            byte[]? returnedHigh = null;
            store.Rewrite = der =>
            {
                byte[] canonical = AccountKeyDerSignature.Canonicalize(der);
                returnedHigh = HighS(canonical);
                return returnedHigh;
            };
            DeviceKeyResult<VouchStatement> highS = signer.SignAsync(unsigned, VouchParty.Voucher, VoucherChain, key.Id).GetAwaiter().GetResult();
            store.Rewrite = null;
            byte[] written = highS.Value?.VoucherSignature ?? Array.Empty<byte>();

            DeviceKeyResult<VouchStatement> both = signer.SignAsync(highS.Value!, VouchParty.Vouchee, VoucheeChain, key.Id).GetAwaiter().GetResult();
            bool voucherKept = both.Value != null && both.Value.VoucherSignature.AsSpan().SequenceEqual(written) && both.Value.VoucheeSignature.Length > 0;

            return new SignerOutcome(voucherAsVouchee.Error?.Category, voucheeAsVoucher.Error?.Category, promptsForMismatches,
                failed.Error?.Category, thrown.Error?.Category, notDer.Error?.Category,
                returnedHigh != null && !AccountKeyDerSignature.IsCanonical(returnedHigh), AccountKeyDerSignature.IsCanonical(written),
                returnedHigh != null && written.AsSpan().SequenceEqual(AccountKeyDerSignature.Canonicalize(returnedHigh)), voucherKept);
        })
        .TheTest
        .ShouldPass<SignerOutcome>((because, outcome) =>
        {
            because.ItsTrue($"signing as the voucher for the vouchee's chain is refused ({outcome.VoucherAsVoucheeChain})", outcome.VoucherAsVoucheeChain == DeviceKeyErrorCategory.InvalidRequest);
            because.ItsTrue($"signing as the vouchee for the voucher's chain is refused ({outcome.VoucheeAsVoucherChain})", outcome.VoucheeAsVoucherChain == DeviceKeyErrorCategory.InvalidRequest);
            because.ItsTrue($"and the store isn't asked to sign for either ({outcome.PromptsForMismatches})", outcome.PromptsForMismatches == 0);
            because.ItsTrue($"a store failure keeps its category ({outcome.StoreFailure})", outcome.StoreFailure == DeviceKeyErrorCategory.KeyInvalidated);
            because.ItsTrue($"a store that throws on cancel gives Cancelled ({outcome.Thrown})", outcome.Thrown == DeviceKeyErrorCategory.Cancelled);
            because.ItsTrue($"a signature that isn't strict DER is refused ({outcome.NotDer})", outcome.NotDer == DeviceKeyErrorCategory.InvalidRequest);
            because.ItsTrue("the store really returned a high-S signature", outcome.HighSWasHigh);
            because.ItsTrue("the signer wrote the low-S form of it", outcome.WroteLowS && outcome.LowSMatchesCanonical);
            because.ItsTrue("signing the other side leaves the first signature as it was", outcome.VoucherSignatureKept);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    // The same signature with S replaced by n - S: it still verifies, but isn't the one DER form.
    private static byte[] HighS(byte[] der)
    {
        int rLength = der[3];
        int sStart = 4 + rLength + 2;
        BigInteger order = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
        BigInteger s = new BigInteger(der.AsSpan(sStart, der[sStart - 1]), isUnsigned: true, isBigEndian: true);
        byte[] high = (order - s).ToByteArray(isUnsigned: true, isBigEndian: true);
        if ((high[0] & 0x80) != 0)
        {
            high = new byte[] { 0x00 }.Concat(high).ToArray();
        }

        byte[] r = der.AsSpan(2, 2 + rLength).ToArray();
        byte[] body = r.Concat(new byte[] { 0x02, (byte)high.Length }).Concat(high).ToArray();
        return new byte[] { 0x30, (byte)body.Length }.Concat(body).ToArray();
    }

    /// <summary>Two people's phones, each with a device key in its own store.</summary>
    private sealed class VouchPair : IDisposable
    {
        private readonly InMemoryDeviceKeyStore _voucherStore = new InMemoryDeviceKeyStore();
        private readonly InMemoryDeviceKeyStore _voucheeStore = new InMemoryDeviceKeyStore();
        private readonly DeviceKeyInfo _voucherKey;
        private readonly DeviceKeyInfo _voucheeKey;

        public VouchPair()
        {
            _voucherKey = Create(_voucherStore, "voucher");
            _voucheeKey = Create(_voucheeStore, "vouchee");
        }

        public byte[] VoucherSpki => _voucherKey.PublicKeySpki;

        public byte[] VoucheeSpki => _voucheeKey.PublicKeySpki;

        public VouchStatement Unsigned() => VouchStatement.Unsigned(ProcessModes.Test, VoucherChain, VoucheeChain, Exchanged, Time);

        public VouchStatement Sign(VouchStatement statement, VouchParty party)
        {
            InMemoryDeviceKeyStore store = party == VouchParty.Voucher ? _voucherStore : _voucheeStore;
            DeviceKeyInfo key = party == VouchParty.Voucher ? _voucherKey : _voucheeKey;
            string chain = party == VouchParty.Voucher ? VoucherChain : VoucheeChain;
            return new VouchSigner(store).SignAsync(statement, party, chain, key.Id, "Vouch").GetAwaiter().GetResult().Value!;
        }

        public VouchStatement SignedByBoth() => Sign(Sign(Unsigned(), VouchParty.Voucher), VouchParty.Vouchee);

        public void Dispose()
        {
            _voucherStore.Dispose();
            _voucheeStore.Dispose();
        }

        private static DeviceKeyInfo Create(InMemoryDeviceKeyStore store, string alias)
            => store.CreateAsync(new DeviceKeyCreateRequest { Scope = "account", Alias = alias, MinimumProtection = DeviceKeyProtection.Software }).GetAwaiter().GetResult().Value!;
    }

    /// <summary>A standing check with a fixed answer per side, recording what it was asked.</summary>
    private sealed class FixedStanding : IVouchKeyStanding
    {
        private readonly VouchKeyStanding _voucher;
        private readonly VouchKeyStanding _vouchee;

        public FixedStanding(VouchKeyStanding voucher, VouchKeyStanding vouchee)
        {
            _voucher = voucher;
            _vouchee = vouchee;
        }

        public List<StandingCall> Calls { get; } = new List<StandingCall>();

        public Task<VouchKeyStanding> StandingOfAsync(VouchStatement statement, VouchParty party, byte[] deviceSpki, CancellationToken cancellationToken)
        {
            string chainId = party == VouchParty.Voucher ? statement.VoucherChainId : statement.VoucheeChainId;
            Calls.Add(new StandingCall(statement, party, chainId, statement.Level, deviceSpki));
            return Task.FromResult(party == VouchParty.Voucher ? _voucher : _vouchee);
        }
    }

    /// <summary>A device key store that signs with an in-memory key, or fails, throws or returns fixed bytes on cue.</summary>
    private sealed class ScriptedStore : IDeviceKeyStore, IDisposable
    {
        private readonly InMemoryDeviceKeyStore _inner = new InMemoryDeviceKeyStore();

        public int Signs { get; private set; }

        public DeviceKeyError? FailWith { get; set; }

        public bool Throw { get; set; }

        public Func<byte[], byte[]>? Rewrite { get; set; }

        public DeviceKeyInfo Create(string alias)
            => _inner.CreateAsync(new DeviceKeyCreateRequest { Scope = "account", Alias = alias, MinimumProtection = DeviceKeyProtection.Software }).GetAwaiter().GetResult().Value!;

        public Task<DeviceKeyCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => _inner.GetCapabilitiesAsync(cancellationToken);

        public Task<DeviceKeyResult<DeviceKeyInfo>> CreateAsync(DeviceKeyCreateRequest request, CancellationToken cancellationToken = default) => _inner.CreateAsync(request, cancellationToken);

        public async Task<DeviceKeyResult<DeviceKeySignature>> SignAsync(DeviceKeyId id, byte[] data, string? promptReason = null, CancellationToken cancellationToken = default)
        {
            Signs++;
            if (Throw)
            {
                throw new OperationCanceledException("The platform dismissed the prompt.");
            }
            if (FailWith != null)
            {
                return DeviceKeyResult<DeviceKeySignature>.Failure(FailWith.Category, FailWith.Message);
            }
            DeviceKeyResult<DeviceKeySignature> signed = await _inner.SignAsync(id, data, promptReason, cancellationToken).ConfigureAwait(false);
            return Rewrite == null || signed.Value == null
                ? signed
                : DeviceKeyResult<DeviceKeySignature>.Success(new DeviceKeySignature { Id = id, Der = Rewrite(signed.Value.Der) });
        }

        public Task<DeviceKeyResult<DeviceKeyInfo>> GetAsync(DeviceKeyId id, CancellationToken cancellationToken = default) => _inner.GetAsync(id, cancellationToken);

        public Task<DeviceKeyResult<IReadOnlyList<DeviceKeyInfo>>> ListAsync(string scope, CancellationToken cancellationToken = default) => _inner.ListAsync(scope, cancellationToken);

        public Task<DeviceKeyResult<bool>> DeleteAsync(DeviceKeyId id, CancellationToken cancellationToken = default) => _inner.DeleteAsync(id, cancellationToken);

        public void Dispose() => _inner.Dispose();
    }

    private sealed record StandingCall(VouchStatement Statement, VouchParty Party, string ChainId, ProcessModes Level, byte[] Spki);

    private sealed record SignerOutcome(DeviceKeyErrorCategory? VoucherAsVoucheeChain, DeviceKeyErrorCategory? VoucheeAsVoucherChain, int PromptsForMismatches,
        DeviceKeyErrorCategory? StoreFailure, DeviceKeyErrorCategory? Thrown, DeviceKeyErrorCategory? NotDer,
        bool HighSWasHigh, bool WroteLowS, bool LowSMatchesCanonical, bool VoucherSignatureKept);

    private sealed record PinOutcome(string Text, bool SignaturesNotInPayload, int TagListings);

    private sealed record FieldOutcome(List<bool> Refused);

    private sealed record BothOutcome(bool HasBoth, VouchRefusal Verified, VouchRefusal WithStanding, VouchRefusal VoucheeStopped, VouchRefusal VoucherStopped, bool Canonical,
        VouchRefusal VoucherUnknown, VouchRefusal VoucheeUnknown, VouchRefusal UndefinedAnswer, bool AskedEachSideCorrectly);

    private sealed record OneSignatureOutcome(VouchRefusal VoucherOnly, VouchRefusal VoucheeOnly, VouchRefusal Neither, VouchRefusal VoucherOnlyWithStanding, int StandingCalls);

    private sealed record TamperOutcome(Dictionary<string, VouchRefusal> Results);

    private sealed record SignRefusalOutcome(bool Succeeded, DeviceKeyErrorCategory? Category);

    private sealed record StandingStubOutcome(bool Threw);
}
