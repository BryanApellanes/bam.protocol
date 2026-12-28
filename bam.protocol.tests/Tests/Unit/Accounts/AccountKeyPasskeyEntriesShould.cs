using System.Security.Cryptography;
using Bam.Encryption;
using Bam.Encryption.Cose;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;
using Bam.Test;
using Org.BouncyCastle.Security;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// What a recovery passkey may sign at once (bam.protocol#251, part C slice C1), on chains a C# writer builds: the
/// relying-party policy, passkey <c>remove-device</c> and <c>mark-compromised</c>, and the recovery rules for device keys.
/// spec/vectors/account-key-chain-passkeys.json pins the same rules against an independent writer.
/// </summary>
[UnitTestMenu("AccountKeyPasskeyEntries Should", Selector = "akpe")]
public class AccountKeyPasskeyEntriesShould : UnitTestMenuContainer
{
    private const long Since = 1764633600;

    [UnitTest]
    public void LetARecoveryPasskeyRemoveADeviceAndMarkItCompromised()
    {
        When.A<AccountKeyPasskeyEntriesShould>("has a recovery passkey remove a lost phone, then mark it compromised earlier",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                using TestRecoveryPasskey passkey = new TestRecoveryPasskey();
                AccountChainBuilder builder = new AccountChainBuilder(laptop)
                    .Add(new AddDeviceOperation(phone.Key, null), laptop)
                    .Add(passkey.AddRecovery(), phone)
                    .AddPasskey(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Compromised, Since), passkey)
                    .AddPasskey(new MarkCompromisedOperation(phone.Fingerprint, Since - 3600), passkey)
                    .Add(new LinkOperation(AccountChainBuilder.Tag("domain"), AccountChainBuilder.Tag("handle"), "link-nonce-0000000001"), laptop);
                AccountKeyVerification verification = AccountChainBuilder.PasskeyVerifier(passkey).Verify(builder.Chain);
                AccountKeyState? state = (verification as AccountKeyVerification.Verified)?.State;
                return new RemoveOutcome(Describe(verification),
                    state?.Devices.Count == 1 && state.Devices.ContainsKey(laptop.Fingerprint),
                    state?.KeyStatusAt(phone.Fingerprint) ?? AccountKeyStatus.Unknown,
                    state?.KeyStatusAt(phone.RequestFingerprint) ?? AccountKeyStatus.Unknown,
                    state?.Recoveries.Count ?? 0,
                    Describe(AccountChainBuilder.Verifier().Verify(builder.Chain)));
            })
            .TheTest
            .ShouldPass<RemoveOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the chain verifies under the dev policy ({outcome.Verification})", outcome.Verification == "Verified");
                because.ItsTrue("only the laptop is current", outcome.OnlyLaptop);
                because.ItsTrue($"the phone is removed by the passkey's entry, compromised since the earlier T ({outcome.Phone})",
                    outcome.Phone is { Kind: AccountKeyStatusKind.Removed, Reason: AccountKeyRemovalReason.Compromised, CompromisedSince: Since - 3600, RemovedSeq: 3, AddedSeq: 1 });
                because.ItsTrue($"its request key follows it ({outcome.PhoneRequest})", outcome.PhoneRequest is { Kind: AccountKeyStatusKind.Removed, CompromisedSince: Since - 3600 });
                because.ItsTrue("the recovery passkey stays listed", outcome.Recoveries == 1);
                because.ItsTrue($"a verifier with no relying parties refuses the passkey entry ({outcome.NoPolicy})", outcome.NoPolicy == "RpIdNotAllowed@3");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseWhatARecoveryPasskeyMayNotSign()
    {
        When.A<AccountKeyPasskeyEntriesShould>("has a recovery passkey sign what only device keys may, remove the last device, and sign delayed entries",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                using TestDevice tablet = new TestDevice("Tablet");
                using TestRecoveryPasskey passkey = new TestRecoveryPasskey();
                using TestRecoveryPasskey other = new TestRecoveryPasskey("bamapps.net", "https://dev.bamapps.net");
                AccountKeyChainVerifier verifier = AccountChainBuilder.PasskeyVerifier(passkey, other);

                string Passkeyed(AccountKeyOperation operation, TestRecoveryPasskey signer, string? origin = null, byte flags = 0x05, byte[]? afterHeader = null)
                {
                    AccountChainBuilder builder = new AccountChainBuilder(laptop).Add(new AddDeviceOperation(phone.Key, null), laptop).Add(passkey.AddRecovery(), phone);
                    return Describe(verifier.Verify(builder.AddPasskey(operation, signer, origin, flags, afterHeader).Chain));
                }

                // Well-formed attested credential data (aaguid, id length, id, COSE key), so only the AT rule can refuse it.
                byte[] attested = new byte[16].Concat(new byte[] { 0, (byte)passkey.CredentialId.Length }).Concat(passkey.CredentialId).Concat(passkey.CoseKey).ToArray();
                AccountChainBuilder lastDevice = new AccountChainBuilder(laptop)
                    .Add(passkey.AddRecovery(), laptop)
                    .AddPasskey(new RemoveDeviceOperation(laptop.Fingerprint, AccountKeyRemovalReason.Retired, null), passkey);
                AccountKeyChain passkeyGenesis = new AccountKeyChain(new[] { passkey.Envelope(new AccountKeyEntry(laptop.Fingerprint, 0, string.Empty, AccountChainBuilder.Consented(new GenesisOperation(laptop.Key, ProcessModes.Dev, null), laptop.Fingerprint, ProcessModes.Dev), passkey.Signer)) });
                return new RefusalsOutcome(
                    Describe(verifier.Verify(lastDevice.Chain)),
                    Passkeyed(new LinkOperation(AccountChainBuilder.Tag("domain"), AccountChainBuilder.Tag("handle"), "link-nonce-0000000001"), passkey),
                    Passkeyed(new UnlinkOperation(AccountChainBuilder.Tag("domain")), passkey),
                    Passkeyed(passkey.RemoveRecovery(), passkey),
                    Passkeyed(other.AddRecovery(), passkey),
                    Passkeyed(new AddDeviceOperation(tablet.Key, null), passkey),
                    Passkeyed(new ResetDevicesOperation(tablet.Key, 1, null), passkey),
                    Passkeyed(new RemoveDeviceOperation(tablet.Fingerprint, AccountKeyRemovalReason.Retired, null), passkey),
                    Passkeyed(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Retired, null), other),
                    Passkeyed(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Retired, null), passkey, origin: "https://www.whoiam.is"),
                    Passkeyed(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Retired, null), passkey, flags: 0x01),
                    Passkeyed(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Retired, null), passkey, flags: 0x45, afterHeader: attested),
                    Describe(verifier.Verify(passkeyGenesis)));
            })
            .TheTest
            .ShouldPass<RefusalsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a passkey can't remove the last device ({outcome.LastDevice})", outcome.LastDevice == "PasskeyCannotRemoveLastDevice@2");
                because.ItsTrue($"or sign link ({outcome.Link})", outcome.Link == "PasskeyCannotSign@3");
                because.ItsTrue($"or unlink ({outcome.Unlink})", outcome.Unlink == "PasskeyCannotSign@3");
                because.ItsTrue($"or remove-recovery ({outcome.RemoveRecovery})", outcome.RemoveRecovery == "PasskeyCannotSign@3");
                because.ItsTrue($"or add-recovery ({outcome.AddRecovery})", outcome.AddRecovery == "PasskeyCannotSign@3");
                because.ItsTrue($"a passkey add-device waits for the delays ({outcome.AddDevice})", outcome.AddDevice == "NotYetSupported@3");
                because.ItsTrue($"so does reset-devices ({outcome.Reset})", outcome.Reset == "NotYetSupported@3");
                because.ItsTrue($"remove-device must name a current device ({outcome.UnknownDevice})", outcome.UnknownDevice == "UnknownKey@3");
                because.ItsTrue($"a passkey that isn't listed can't sign, even from an allowed RP id ({outcome.Unlisted})", outcome.Unlisted == "UnknownRecovery@3");
                because.ItsTrue($"the prod origin is refused at dev ({outcome.ProdOrigin})", outcome.ProdOrigin == "OriginNotAllowed@3");
                because.ItsTrue($"an assertion without UV is refused ({outcome.NoUserVerification})", outcome.NoUserVerification == "BadAssertion@3");
                because.ItsTrue($"an assertion carrying an attested credential is refused ({outcome.AttestedCredential})", outcome.AttestedCredential == "BadAssertion@3");
                because.ItsTrue($"genesis signed by a passkey is refused ({outcome.Genesis})", outcome.Genesis == "PasskeyCannotSign@0");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepRecoveryChangesFromSoftwareKeysAndUnusableKeys()
    {
        When.A<AccountKeyPasskeyEntriesShould>("has Software, StrongBox and Hardware keys add and remove recoveries, with ES256 and other COSE keys",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice browser = new TestDevice("Browser", DeviceKeyProtection.Software);
                using TestRecoveryPasskey passkey = new TestRecoveryPasskey();
                using ECDsa p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
                byte[] es384 = CborWriter.Encode(CoseKey.FromEcc(new EccPublicKey(PublicKeyFactory.CreateKey(p384.ExportSubjectPublicKeyInfo())), CoseAlgorithm.ES384).ToCbor());
                AccountChainBuilder withBrowser = new AccountChainBuilder(laptop).Add(new AddDeviceOperation(browser.Key, null), laptop);
                AccountChainBuilder listed = new AccountChainBuilder(laptop).Add(new AddDeviceOperation(browser.Key, null), laptop).Add(passkey.AddRecovery(), laptop);
                AccountChainBuilder hardwareBoth = new AccountChainBuilder(laptop).Add(passkey.AddRecovery(), laptop).Add(passkey.RemoveRecovery(), laptop);
                return new RecoveryRulesOutcome(
                    Describe(AccountChainBuilder.Verifier().Verify(new AccountChainBuilder(laptop).Add(new AddDeviceOperation(browser.Key, null), laptop).Add(passkey.AddRecovery(), browser).Chain)),
                    Describe(AccountChainBuilder.Verifier().Verify(listed.Add(passkey.RemoveRecovery(), browser).Chain)),
                    Describe(AccountChainBuilder.Verifier().Verify(withBrowser.Add(new AddRecoveryOperation(passkey.RpTag, passkey.CredentialId, es384), laptop).Chain)),
                    Describe(AccountChainBuilder.Verifier().Verify(hardwareBoth.Chain)),
                    AccountKeyPasskeyCheck.IsSupportedRecoveryKey(passkey.CoseKey),
                    AccountKeyPasskeyCheck.IsSupportedRecoveryKey(es384),
                    AccountKeyPasskeyCheck.IsSupportedRecoveryKey(new byte[] { 0xa0 }),
                    AccountKeyPasskeyCheck.IsSupportedRecoveryKey(new byte[] { 0xff, 0x00 }));
            })
            .TheTest
            .ShouldPass<RecoveryRulesOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a Software key can't add a recovery passkey ({outcome.SoftwareAdds})", outcome.SoftwareAdds == "SoftwareKeyCannotChangeRecovery@2");
                because.ItsTrue($"or remove one ({outcome.SoftwareRemoves})", outcome.SoftwareRemoves == "SoftwareKeyCannotChangeRecovery@3");
                because.ItsTrue($"an ES384 recovery key is refused ({outcome.Es384})", outcome.Es384 == "UnsupportedRecoveryKey@2");
                because.ItsTrue($"a Hardware key still adds and removes one ({outcome.HardwareBoth})", outcome.HardwareBoth == "Verified");
                because.ItsTrue("an ES256 P-256 key is supported", outcome.Es256Supported);
                because.ItsTrue("an ES384 key, an empty map and bytes that aren't CBOR are not", !outcome.Es384Supported && !outcome.EmptyMapSupported && !outcome.GarbageSupported);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void BuildAPolicyOnlyForOneLevelAndHoldTheVerifierToIt()
    {
        When.A<AccountKeyPasskeyEntriesShould>("builds relying-party policies, good and bad, and verifiers at matching and other levels",
            () => this,
            _ =>
            {
                RelyingPartyPolicy policy = RelyingPartyPolicy.For(ProcessModes.Dev, new[]
                {
                    new RelyingPartyEntry("whoiam.is", new[] { "https://dev.whoiam.is", "android:apk-key-hash:abc" }),
                    new RelyingPartyEntry("bamapps.net", new[] { "https://dev.bamapps.net" }),
                });
                AccountKeyChainOptions dev = new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev };
                AccountKeyChainOptions prod = new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Prod };
                return new PolicyOutcome(
                    policy.Level == ProcessModes.Dev,
                    policy.AllowsRpId("whoiam.is") && policy.AllowsRpId("bamapps.net") && !policy.AllowsRpId("example.com") && !policy.AllowsRpId("WHOIAM.IS"),
                    policy.AllowsOrigin("whoiam.is", "https://dev.whoiam.is") && policy.AllowsOrigin("whoiam.is", "android:apk-key-hash:abc"),
                    !policy.AllowsOrigin("whoiam.is", "https://dev.bamapps.net") && !policy.AllowsOrigin("whoiam.is", "https://dev.whoiam.is/") && !policy.AllowsOrigin("example.com", "https://dev.whoiam.is"),
                    RelyingPartyPolicy.None.Level is null && !RelyingPartyPolicy.None.AllowsRpId("whoiam.is"),
                    Throws<ArgumentException>(() => RelyingPartyPolicy.For(ProcessModes.Dev, new[] { new RelyingPartyEntry("Whoiam.is", new[] { "https://dev.whoiam.is" }) })),
                    Throws<ArgumentException>(() => RelyingPartyPolicy.For(ProcessModes.Dev, new[] { new RelyingPartyEntry("whoiam.is", new[] { "a" }), new RelyingPartyEntry("whoiam.is", new[] { "b" }) })),
                    Throws<ArgumentException>(() => RelyingPartyPolicy.For(ProcessModes.Dev, new[] { new RelyingPartyEntry("whoiam.is", Array.Empty<string>()) })),
                    Throws<ArgumentException>(() => RelyingPartyPolicy.For(ProcessModes.Dev, new[] { new RelyingPartyEntry("whoiam.is", new[] { " " }) })),
                    Throws<ArgumentOutOfRangeException>(() => RelyingPartyPolicy.For((ProcessModes)99, Array.Empty<RelyingPartyEntry>())),
                    Throws<ArgumentException>(() => new AccountKeyChainVerifier(prod, new DetachedSignatureVerifier(), policy)),
                    !Throws<ArgumentException>(() => new AccountKeyChainVerifier(dev, new DetachedSignatureVerifier(), policy)),
                    !Throws<ArgumentException>(() => new AccountKeyChainVerifier(prod, new DetachedSignatureVerifier(), RelyingPartyPolicy.None)),
                    Throws<ArgumentNullException>(() => new AccountKeyChainVerifier(dev, new DetachedSignatureVerifier(), null!)));
            })
            .TheTest
            .ShouldPass<PolicyOutcome>((because, outcome) =>
            {
                because.ItsTrue("the policy is for its level", outcome.LevelKept);
                because.ItsTrue("it allows exactly its RP ids, compared exactly", outcome.RpIds);
                because.ItsTrue("it allows each RP id's own origins, web and app", outcome.OwnOrigins);
                because.ItsTrue("and not another RP id's origin, a near miss, or an origin for an unknown RP id", outcome.OtherOrigins);
                because.ItsTrue("None has no level and allows nothing", outcome.NoneAllowsNothing);
                because.ItsTrue("an RP id that isn't a lowercase DNS name is refused", outcome.UpperCaseRefused);
                because.ItsTrue("an RP id listed twice is refused", outcome.DuplicateRefused);
                because.ItsTrue("an RP id with no origin is refused", outcome.NoOriginRefused);
                because.ItsTrue("a blank origin is refused", outcome.BlankOriginRefused);
                because.ItsTrue("a level that isn't dev, test or prod is refused", outcome.BadLevelRefused);
                because.ItsTrue("a verifier won't take a dev policy for prod chains", outcome.OtherLevelRefused);
                because.ItsTrue("it takes a policy for its own level", outcome.SameLevelTaken);
                because.ItsTrue("None suits any level", outcome.NoneTaken);
                because.ItsTrue("a missing policy is refused", outcome.NullRefused);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static string Describe(AccountKeyVerification verification) => verification is AccountKeyVerification.Refused refused ? $"{refused.Code}@{refused.Seq}" : "Verified";

    private static bool Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    private sealed record RemoveOutcome(string Verification, bool OnlyLaptop, AccountKeyStatus Phone, AccountKeyStatus PhoneRequest, int Recoveries, string NoPolicy);

    private sealed record RefusalsOutcome(string LastDevice, string Link, string Unlink, string RemoveRecovery, string AddRecovery, string AddDevice, string Reset,
        string UnknownDevice, string Unlisted, string ProdOrigin, string NoUserVerification, string AttestedCredential, string Genesis);

    private sealed record RecoveryRulesOutcome(string SoftwareAdds, string SoftwareRemoves, string Es384, string HardwareBoth, bool Es256Supported, bool Es384Supported,
        bool EmptyMapSupported, bool GarbageSupported);

    private sealed record PolicyOutcome(bool LevelKept, bool RpIds, bool OwnOrigins, bool OtherOrigins, bool NoneAllowsNothing, bool UpperCaseRefused, bool DuplicateRefused,
        bool NoOriginRefused, bool BlankOriginRefused, bool BadLevelRefused, bool OtherLevelRefused, bool SameLevelTaken, bool NoneTaken, bool NullRefused);
}
