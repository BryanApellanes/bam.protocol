using System.Security.Cryptography;
using System.Text;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Org.BouncyCastle.Security;

namespace Bam.Protocol.Accounts;

/// <summary>
/// The consent a <c>genesis</c>, <c>add-device</c> or <c>reset-devices</c> entry carries (bam.protocol#374,
/// spec/account-key-chain.md, "Consent"): the device key and the request key the entry lists each sign the same
/// <see cref="Tag"/> payload, which names the level, the chain id, both keys, their protection and a nonce. So a key is
/// never listed in a chain, and never matched to an account, without its own signature.
/// <para>
/// The entry carries the nonce and both signatures, and nothing else of the payload: a verifier rebuilds the payload
/// from what the entry lists (<see cref="Payload(ProcessModes, string, AccountDeviceKey, string)"/>). A consent signed
/// for another chain, level, key, protection or nonce therefore fails its signature check. The request key signs this
/// payload and nothing else in the chain: D7's "a request key never signs" holds for every entry.
/// </para>
/// </summary>
/// <param name="Nonce">A fresh nonce the joining device chose: 16 to 128 base64url characters. Empty only in an entry
/// that carries no consent, which a verifier refuses.</param>
/// <param name="DeviceSignature">The listed device key's signature over the payload: strict DER with a low S
/// (<see cref="AccountKeyDerSignature"/>). Empty when missing, which a verifier refuses.</param>
/// <param name="RequestSignature">The listed request key's signature over the same payload, in the same form. Empty when
/// missing, which a verifier refuses.</param>
/// <remarks>Record equality compares the signatures by reference; compare them by content.</remarks>
public sealed record AddedKeyConsent(string Nonce, byte[] DeviceSignature, byte[] RequestSignature)
{
    /// <summary>The tag of the payload both keys sign. It is no <see cref="TaggedPayload"/> tag a device key signs
    /// anything else under, so a consent can't be read as an entry, a profile or a request proof. bam.protocol builds
    /// it, so <see cref="TaggedPayload.Build"/> won't; bam.encryption#88 lists it among the reserved tags.</summary>
    public const string Tag = "BAM-ACCOUNT-JOIN-1";

    /// <summary>The most bytes a consent signature may have: the longest strict DER P-256 ECDSA signature.</summary>
    public const int MaximumSignatureBytes = 72;

    /// <summary>The signer algorithm for both signatures. Fixed here, never taken from the chain.</summary>
    public const string SignatureAlgorithm = AccountKeyChainVerifier.DeviceKeyAlgorithm;

    /// <summary>
    /// A fresh nonce: 16 random bytes as base64url, 22 characters.
    /// </summary>
    /// <returns>The nonce.</returns>
    public static string NewNonce() => AccountKeyText.Base64Url(RandomNumberGenerator.GetBytes(16));

    /// <summary>
    /// The payload both keys sign for a device an entry lists.
    /// </summary>
    /// <param name="level">The chain's level: the one its genesis names.</param>
    /// <param name="chainId">The chain id: the account id, the genesis device key's fingerprint.</param>
    /// <param name="listed">The device as the entry lists it; its name isn't signed.</param>
    /// <param name="nonce">The consent's nonce.</param>
    /// <returns>The payload, or why one of the values is out of its form.</returns>
    public static AccountKeyCodecResult<byte[]> Payload(ProcessModes level, string chainId, AccountDeviceKey listed, string nonce)
    {
        ArgumentNullException.ThrowIfNull(listed);
        return Payload(level, chainId, listed.DeviceSpki, listed.RequestSpki, listed.Protection, nonce);
    }

    /// <summary>
    /// The payload both keys sign: <see cref="Tag"/>, then <c>level</c>, <c>chain</c>, <c>device</c>, <c>request</c>,
    /// <c>protection</c> and <c>nonce</c>, one <c>key:value</c> line each, in that order, joined by a line feed with none
    /// at the end. The values have the spellings an entry gives them.
    /// </summary>
    /// <param name="level">The chain's level: dev, test or prod.</param>
    /// <param name="chainId">The chain id: 64 lowercase hex characters.</param>
    /// <param name="deviceSpki">The device key, canonical P-256 SubjectPublicKeyInfo.</param>
    /// <param name="requestSpki">The request key, in the same form and a different key.</param>
    /// <param name="protection">The device key's protection.</param>
    /// <param name="nonce">The nonce: 16 to 128 base64url characters.</param>
    /// <returns>The payload, or why one of the values is out of its form.</returns>
    public static AccountKeyCodecResult<byte[]> Payload(ProcessModes level, string chainId, byte[] deviceSpki, byte[] requestSpki, DeviceKeyProtection protection, string nonce)
    {
        ArgumentNullException.ThrowIfNull(chainId);
        ArgumentNullException.ThrowIfNull(deviceSpki);
        ArgumentNullException.ThrowIfNull(requestSpki);
        ArgumentNullException.ThrowIfNull(nonce);
        if (!AccountKeyEntryCodec.IsLevel(level))
        {
            return AccountKeyCodecResult<byte[]>.Failure("level is not dev, test or prod.");
        }

        if (!AccountKeyText.IsHex64(chainId))
        {
            return AccountKeyCodecResult<byte[]>.Failure("chain must be a fingerprint: 64 lowercase hex characters.");
        }

        if (!AccountKeyText.IsCanonicalSpki(deviceSpki) || !AccountKeyText.IsCanonicalSpki(requestSpki))
        {
            return AccountKeyCodecResult<byte[]>.Failure("device and request must be P-256 public keys in canonical DER SubjectPublicKeyInfo form.");
        }

        if (deviceSpki.AsSpan().SequenceEqual(requestSpki))
        {
            return AccountKeyCodecResult<byte[]>.Failure("The request key must be a different key from the device key.");
        }

        if (protection is not (DeviceKeyProtection.Software or DeviceKeyProtection.Hardware or DeviceKeyProtection.StrongBox))
        {
            return AccountKeyCodecResult<byte[]>.Failure("protection is not software, hardware or strongbox.");
        }

        if (!AccountKeyText.IsNonce(nonce))
        {
            return AccountKeyCodecResult<byte[]>.Failure("nonce must be 16 to 128 base64url characters.");
        }

        string text = string.Join('\n', new[]
        {
            Tag,
            "level:" + AccountKeyEntryCodec.LevelName(level),
            "chain:" + chainId,
            "device:" + AccountKeyText.Base64Url(deviceSpki),
            "request:" + AccountKeyText.Base64Url(requestSpki),
            "protection:" + AccountKeyEntryCodec.ProtectionName(protection),
            "nonce:" + nonce,
        });
        return AccountKeyCodecResult<byte[]>.Success(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>
    /// A consent from the two signatures as an ECDSA library or a device key store gave them, each put in its one form
    /// (<see cref="AccountKeyDerSignature.TryCanonicalize"/>).
    /// </summary>
    /// <param name="nonce">The nonce the payload named.</param>
    /// <param name="deviceSignature">The device key's DER signature over the payload.</param>
    /// <param name="requestSignature">The request key's DER signature over the same payload.</param>
    /// <returns>The consent, or why a signature isn't a strict DER P-256 ECDSA signature.</returns>
    public static AccountKeyCodecResult<AddedKeyConsent> FromSignatures(string nonce, byte[] deviceSignature, byte[] requestSignature)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        if (!AccountKeyDerSignature.TryCanonicalize(deviceSignature, out byte[] device))
        {
            return AccountKeyCodecResult<AddedKeyConsent>.Failure("The device key's signature isn't a strict DER P-256 ECDSA signature.");
        }

        if (!AccountKeyDerSignature.TryCanonicalize(requestSignature, out byte[] request))
        {
            return AccountKeyCodecResult<AddedKeyConsent>.Failure("The request key's signature isn't a strict DER P-256 ECDSA signature.");
        }

        return AccountKeyCodecResult<AddedKeyConsent>.Success(new AddedKeyConsent(nonce, device, request));
    }
}

/// <summary>
/// Checks the consent of an entry that lists a device (spec/account-key-chain.md, "Consent"). The verifier runs it for
/// every <c>genesis</c>, <c>add-device</c> and <c>reset-devices</c>, whoever signed the entry, right after the entry's
/// place in the chain; the appender runs it before it prompts.
/// </summary>
internal static class AddedKeyConsentCheck
{
    /// <summary>The device an entry lists and the consent it carries, or null for an entry that lists none.</summary>
    internal static ListedDevice? Listed(AccountKeyOperation operation) => operation switch
    {
        GenesisOperation genesis => new ListedDevice(genesis.Device, genesis.Consent),
        AddDeviceOperation add => new ListedDevice(add.Device, add.Consent),
        ResetDevicesOperation reset => new ListedDevice(reset.Device, reset.Consent),
        _ => null,
    };

    /// <summary>
    /// Checks an entry's consent against what the entry lists.
    /// </summary>
    /// <param name="entry">The entry; one that lists no device passes.</param>
    /// <param name="level">The chain's level: genesis's own for genesis, else the level genesis named.</param>
    /// <param name="signatures">Verifies the two signatures.</param>
    /// <returns>Null when the consent holds, or the rule it breaks: <see cref="AccountKeyRefusal.AddedKeyDidNotConsent"/>,
    /// or <see cref="AccountKeyRefusal.NonCanonicalSignature"/> for a signature not in its one form.</returns>
    internal static AccountKeyRuleBreak? Check(AccountKeyEntry entry, ProcessModes level, IDetachedSignatureVerifier signatures)
    {
        ListedDevice? listed = Listed(entry.Operation);
        if (listed is null)
        {
            return null;
        }

        string op = AccountKeyEntryCodec.OpName(entry.Operation.Op);
        AddedKeyConsent? consent = listed.Consent;
        if (consent is null || consent.Nonce.Length == 0)
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.AddedKeyDidNotConsent, $"{op} carries no consent from the keys it lists.");
        }

        if (consent.DeviceSignature.Length == 0 || consent.RequestSignature.Length == 0)
        {
            string missing = consent.DeviceSignature.Length == 0 ? "device key's" : "request key's";
            return new AccountKeyRuleBreak(AccountKeyRefusal.AddedKeyDidNotConsent, $"{op}'s consent lacks the listed {missing} signature; both keys sign it.");
        }

        if (!AccountKeyDerSignature.IsCanonical(consent.DeviceSignature) || !AccountKeyDerSignature.IsCanonical(consent.RequestSignature))
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.NonCanonicalSignature, $"A signature in {op}'s consent is not strict DER with a low S.");
        }

        AccountKeyCodecResult<byte[]> payload = AddedKeyConsent.Payload(level, entry.AccountId, listed.Device, consent.Nonce);
        if (!payload.Succeeded)
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.AddedKeyDidNotConsent, $"{op}'s consent can't be rebuilt: {payload.Error}");
        }

        if (!Verifies(signatures, payload.Value!, consent.DeviceSignature, listed.Device.DeviceSpki))
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.AddedKeyDidNotConsent, $"The listed device key didn't sign {op}'s consent for this chain, level, keys, protection and nonce.");
        }

        return Verifies(signatures, payload.Value!, consent.RequestSignature, listed.Device.RequestSpki)
            ? null
            : new AccountKeyRuleBreak(AccountKeyRefusal.AddedKeyDidNotConsent, $"The listed request key didn't sign {op}'s consent for this chain, level, keys, protection and nonce.");
    }

    private static bool Verifies(IDetachedSignatureVerifier signatures, byte[] payload, byte[] signature, byte[] spki)
    {
        // The key is canonical P-256 (the payload was built from it), so the factory reads it without surprises.
        IPublicKey key = new EccPublicKey(PublicKeyFactory.CreateKey(spki));
        return signatures.Verify(payload, signature, key, AddedKeyConsent.SignatureAlgorithm).Success;
    }

    /// <summary>The device an entry lists, and the consent the entry carries for it.</summary>
    /// <param name="Device">The listed device.</param>
    /// <param name="Consent">Its consent, or null when the entry carries none.</param>
    internal sealed record ListedDevice(AccountDeviceKey Device, AddedKeyConsent? Consent);
}
