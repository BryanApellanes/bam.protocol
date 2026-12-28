using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Org.BouncyCastle.Security;

namespace Bam.Protocol.Accounts;

/// <summary>
/// An account's envelopes in order, from genesis. Building one checks nothing: <see cref="AccountKeyChainVerifier"/>
/// does that.
/// </summary>
public sealed class AccountKeyChain
{
    private readonly IReadOnlyList<byte[]> _envelopes;

    /// <summary>A chain of these envelopes, in order.</summary>
    /// <param name="envelopes">The encoded envelopes, genesis first.</param>
    public AccountKeyChain(IEnumerable<byte[]> envelopes)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        // Read-only, so the list can't be cast back to an array and have its envelopes swapped (bam.protocol#278).
        _envelopes = Array.AsReadOnly(envelopes.ToArray());
    }

    /// <summary>The encoded envelopes, genesis first.</summary>
    public IReadOnlyList<byte[]> Envelopes => _envelopes;

    /// <summary>The seq the next entry takes.</summary>
    public long NextSeq => _envelopes.Count;

    /// <summary>What the next entry carries as <c>prev</c>: empty for an empty chain.</summary>
    public string NextPrev => _envelopes.Count == 0 ? string.Empty : AccountKeyEnvelopeCodec.Hash(_envelopes[^1]);

    /// <summary>A new chain with one more envelope at the end.</summary>
    /// <param name="envelope">The encoded envelope.</param>
    /// <returns>The longer chain; this one is unchanged.</returns>
    public AccountKeyChain Append(byte[] envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return new AccountKeyChain(_envelopes.Append(envelope));
    }
}

/// <summary>
/// Verifies an account key chain from genesis and folds it into an <see cref="AccountKeyState"/>
/// (spec/account-key-chain.md, Verifying). For each entry, in order: the envelope and payload decode; the seq is its
/// position; the account is the genesis key's fingerprint; prev is the hash of the envelope before. Then, for a device
/// signer: it is a current device key (never a request key), its DER signature verifies, and <see cref="AccountKeyFolder"/>
/// applies the operation's rules. For a recovery passkey: <see cref="AccountKeyPasskeyCheck"/> checks the WebAuthn
/// assertion against the listed recovery and the level's <see cref="IRelyingPartyPolicy"/>, and
/// <see cref="AccountKeyPasskeyFolder"/> applies what a passkey may do. Genesis must name the level the host expects
/// (<see cref="AccountKeyChainOptions.ExpectedLevel"/>, bam.protocol#235), and every entry that lists a device carries
/// both its keys' consent (<see cref="AddedKeyConsent"/>, bam.protocol#374), checked right after the entry's place. Bad input never throws: everything about the
/// chain comes back in the result.
/// <para>
/// Delayed entries (a passkey-signed <c>add-device</c>, and <c>reset-devices</c>) are refused with
/// <see cref="AccountKeyRefusal.NotYetSupported"/> until part C's delays land (bam.protocol#253). A push against a domain's
/// accepted chain is judged by <see cref="AccountKeyChainPush"/> (bam.protocol#252), which uses this verifier.
/// </para>
/// </summary>
public sealed class AccountKeyChainVerifier
{
    /// <summary>The signer algorithm for device keys. Fixed here, never taken from the chain.</summary>
    public const string DeviceKeyAlgorithm = "SHA-256withECDSA";

    private readonly AccountKeyChainOptions _options;
    private readonly IDetachedSignatureVerifier _signatures;
    private readonly AccountKeyPasskeyCheck _passkeys;

    /// <summary>A verifier with this level and these limits, and no relying parties: every passkey-signed entry is refused
    /// as <see cref="AccountKeyRefusal.RpIdNotAllowed"/> (<see cref="RelyingPartyPolicy.None"/>).</summary>
    /// <param name="options">The level and limits; checked here.</param>
    /// <param name="signatures">Verifies the device keys' DER signatures.</param>
    /// <exception cref="ArgumentOutOfRangeException">The level or a limit is out of range.</exception>
    public AccountKeyChainVerifier(AccountKeyChainOptions options, IDetachedSignatureVerifier signatures)
        : this(options, signatures, RelyingPartyPolicy.None)
    {
    }

    /// <summary>A verifier with this level, these limits and the level's relying parties.</summary>
    /// <param name="options">The level and limits; checked here.</param>
    /// <param name="signatures">Verifies the device keys' and passkeys' signatures.</param>
    /// <param name="relyingParties">The RP ids and origins a recovery passkey may sign from at this level.</param>
    /// <exception cref="ArgumentOutOfRangeException">The level or a limit is out of range.</exception>
    /// <exception cref="ArgumentException">The policy is for a different level from <see cref="AccountKeyChainOptions.ExpectedLevel"/>.</exception>
    public AccountKeyChainVerifier(AccountKeyChainOptions options, IDetachedSignatureVerifier signatures, IRelyingPartyPolicy relyingParties)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(relyingParties);
        options.Validate();
        if (relyingParties.Level is ProcessModes policyLevel && policyLevel != options.ExpectedLevel)
        {
            throw new ArgumentException($"The relying-party policy is for {AccountKeyEntryCodec.LevelName(policyLevel)}; the verifier accepts {AccountKeyEntryCodec.LevelName(options.ExpectedLevel)} chains.", nameof(relyingParties));
        }

        _options = options;
        _signatures = signatures;
        _passkeys = new AccountKeyPasskeyCheck(relyingParties, signatures);
    }

    /// <summary>The options this verifier checks against: the level a genesis entry must name, and the chain's
    /// limits. A writer reads them to refuse an entry before it is signed.</summary>
    public AccountKeyChainOptions Options => _options;

    /// <summary>
    /// Verifies a whole chain from genesis.
    /// </summary>
    /// <param name="chain">The chain.</param>
    /// <returns><see cref="AccountKeyVerification.Verified"/> with the state at the head, or
    /// <see cref="AccountKeyVerification.Refused"/> naming the first entry that breaks a rule.</returns>
    public AccountKeyVerification Verify(AccountKeyChain chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        IReadOnlyList<byte[]> envelopes = chain.Envelopes;
        if (envelopes.Count == 0)
        {
            return Refuse(AccountKeyRefusal.EmptyChain, -1, "The chain has no entries.");
        }

        if (envelopes.Count > _options.MaximumEntries)
        {
            return Refuse(AccountKeyRefusal.TooManyEntries, -1, $"The chain has {envelopes.Count} entries; at most {_options.MaximumEntries} are allowed.");
        }

        AccountKeyState? state = null;
        string prev = string.Empty;
        for (int position = 0; position < envelopes.Count; position++)
        {
            byte[] encoded = envelopes[position];
            if (encoded is null || encoded.Length > _options.MaximumEnvelopeBytes)
            {
                return Refuse(AccountKeyRefusal.EnvelopeTooLarge, position, $"The envelope is missing or larger than {_options.MaximumEnvelopeBytes} bytes.");
            }

            AccountKeyCodecResult<AccountKeyEnvelope> envelope = AccountKeyEnvelopeCodec.Decode(encoded);
            if (!envelope.Succeeded)
            {
                return Refuse(AccountKeyRefusal.MalformedEnvelope, position, envelope.Error!);
            }

            AccountKeyCodecResult<AccountKeyEntry> decoded = AccountKeyEntryCodec.Decode(envelope.Value!.Payload);
            if (!decoded.Succeeded)
            {
                return Refuse(AccountKeyRefusal.MalformedEntry, position, decoded.Error!);
            }

            AccountKeyEntry entry = decoded.Value!;
            AccountKeyVerification.Refused? refused = CheckPlace(entry, position, prev, state, _options.ExpectedLevel);
            if (refused is not null)
            {
                return refused;
            }

            // An entry that lists a device carries both its keys' consent, whoever signed the entry (bam.protocol#374).
            // It runs before the signer's checks, so a reset-devices without consent is refused for that already.
            AccountKeyRuleBreak? withoutConsent = CheckConsent(entry, state?.Level ?? _options.ExpectedLevel);
            if (withoutConsent is not null)
            {
                return Refuse(withoutConsent.Code, position, withoutConsent.Message);
            }

            if (entry.Signer.IsPasskey)
            {
                if (state is null)
                {
                    return Refuse(AccountKeyRefusal.PasskeyCannotSign, position, "Genesis is signed by the device key it lists, never by a passkey.");
                }

                AccountKeyPasskeyResult checkedPasskey = _passkeys.Check(envelope.Value, entry, state);
                if (checkedPasskey is AccountKeyPasskeyResult.Failed failed)
                {
                    return Refuse(failed.Code, position, failed.Message);
                }

                AccountKeyRuleBreak? passkeyBroken = AccountKeyPasskeyFolder.Apply(state, entry, ((AccountKeyPasskeyResult.Passed)checkedPasskey).Recovery);
                if (passkeyBroken is not null)
                {
                    return Refuse(passkeyBroken.Code, position, passkeyBroken.Message);
                }

                prev = AccountKeyEnvelopeCodec.Hash(encoded);
                state.Recorded(prev);
                continue;
            }

            if (entry.Operation is ResetDevicesOperation)
            {
                return Refuse(AccountKeyRefusal.NotYetSupported, position, "reset-devices is checked by part C's delay rules, which aren't here yet (bam.protocol#253).");
            }

            AccountDeviceKey? signer = SignerOf(entry, state, position, out refused);
            if (signer is null)
            {
                return refused!;
            }

            if (envelope.Value.Kind != AccountKeySignatureKind.Der)
            {
                return Refuse(AccountKeyRefusal.WrongSignatureKind, position, "A device key's signature is carried as DER.");
            }

            if (!AccountKeyDerSignature.IsCanonical(envelope.Value.Signature))
            {
                return Refuse(AccountKeyRefusal.NonCanonicalSignature, position, "The signature is not strict DER with a low S.");
            }

            if (!SignatureVerifies(envelope.Value, signer))
            {
                return Refuse(AccountKeyRefusal.BadSignature, position, "The signature doesn't verify over the payload with the signer's device key.");
            }

            state ??= new AccountKeyState(entry.AccountId, ((GenesisOperation)entry.Operation).Level);
            AccountKeyRuleBreak? broken = AccountKeyFolder.Apply(state, entry, signer);
            if (broken is not null)
            {
                return Refuse(broken.Code, position, broken.Message);
            }

            prev = AccountKeyEnvelopeCodec.Hash(encoded);
            state.Recorded(prev);
        }

        return new AccountKeyVerification.Verified(state!);
    }

    /// <summary>
    /// Checks the consent of an entry that lists a device (<c>genesis</c>, <c>add-device</c>, <c>reset-devices</c>;
    /// bam.protocol#374): both listed keys signed the <see cref="AddedKeyConsent.Tag"/> payload for this chain, level,
    /// keys, protection and the entry's nonce. Other entries pass.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="level">The chain's level.</param>
    /// <returns>Null when the consent holds or the entry lists no device, else the rule it breaks.</returns>
    internal AccountKeyRuleBreak? CheckConsent(AccountKeyEntry entry, ProcessModes level) => AddedKeyConsentCheck.Check(entry, level, _signatures);

    private static AccountKeyVerification.Refused? CheckPlace(AccountKeyEntry entry, int position, string prev, AccountKeyState? state, ProcessModes expectedLevel)
    {
        if (entry.Seq != position)
        {
            return Refuse(AccountKeyRefusal.SeqOutOfOrder, position, $"The entry at position {position} says seq {entry.Seq}.");
        }

        if (position == 0)
        {
            // The codec only lets genesis sit at seq 0, so this is the genesis entry.
            GenesisOperation genesis = (GenesisOperation)entry.Operation;
            if (entry.AccountId != genesis.Device.DeviceFingerprint)
            {
                return Refuse(AccountKeyRefusal.WrongAccount, position, "The account id is the genesis device key's fingerprint.");
            }

            return genesis.Level == expectedLevel
                ? null
                : Refuse(AccountKeyRefusal.WrongLevel, position, $"The chain is a {AccountKeyEntryCodec.LevelName(genesis.Level)} chain; this host accepts {AccountKeyEntryCodec.LevelName(expectedLevel)} chains.");
        }

        if (entry.AccountId != state!.AccountId)
        {
            return Refuse(AccountKeyRefusal.WrongAccount, position, "The entry names a different account.");
        }

        return entry.Prev == prev ? null : Refuse(AccountKeyRefusal.BadPrev, position, "prev isn't the hash of the envelope before it.");
    }

    private static AccountDeviceKey? SignerOf(AccountKeyEntry entry, AccountKeyState? state, int position, out AccountKeyVerification.Refused? refused)
    {
        refused = null;
        string fingerprint = entry.Signer.DeviceFingerprint!;
        if (entry.Operation is GenesisOperation genesis)
        {
            if (fingerprint == genesis.Device.DeviceFingerprint)
            {
                return genesis.Device;
            }

            refused = Refuse(AccountKeyRefusal.SignerNotCurrent, position, "The genesis entry is signed by the key it lists.");
            return null;
        }

        if (state!.Devices.TryGetValue(fingerprint, out AccountDeviceRecord? device))
        {
            return device.Key;
        }

        refused = state.RoleOf(fingerprint) == AccountKeyRole.Request
            ? Refuse(AccountKeyRefusal.RequestKeyCannotSign, position, "A request key never signs an entry (D7).")
            : Refuse(AccountKeyRefusal.SignerNotCurrent, position, "The signer isn't a current device key.");
        return null;
    }

    private bool SignatureVerifies(AccountKeyEnvelope envelope, AccountDeviceKey signer)
    {
        // The key is canonical P-256 (the codec checked it), so the factory reads it without surprises.
        IPublicKey key = new EccPublicKey(PublicKeyFactory.CreateKey(signer.DeviceSpki));
        return _signatures.Verify(envelope.Payload, envelope.Signature, key, DeviceKeyAlgorithm).Success;
    }

    private static AccountKeyVerification.Refused Refuse(AccountKeyRefusal code, long seq, string message) => new AccountKeyVerification.Refused(code, seq, message);
}
