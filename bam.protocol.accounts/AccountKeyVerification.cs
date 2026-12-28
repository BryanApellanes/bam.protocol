namespace Bam.Protocol.Accounts;

/// <summary>
/// Why an account key chain was refused. A host shows the code to the client and logs it with the seq.
/// </summary>
public enum AccountKeyRefusal
{
    /// <summary>The chain has no entries.</summary>
    EmptyChain = 1,

    /// <summary>The chain has more entries than <see cref="AccountKeyChainOptions.MaximumEntries"/>.</summary>
    TooManyEntries = 2,

    /// <summary>An envelope is larger than <see cref="AccountKeyChainOptions.MaximumEnvelopeBytes"/>.</summary>
    EnvelopeTooLarge = 3,

    /// <summary>An envelope doesn't decode (<see cref="AccountKeyEnvelopeCodec"/>).</summary>
    MalformedEnvelope = 4,

    /// <summary>A payload doesn't decode (<see cref="AccountKeyEntryCodec"/>).</summary>
    MalformedEntry = 5,

    /// <summary>An entry's seq isn't its position: a gap, a repeat, or entries out of order.</summary>
    SeqOutOfOrder = 6,

    /// <summary>An entry names a different account, or the genesis entry's account isn't its own key's fingerprint.</summary>
    WrongAccount = 7,

    /// <summary>An entry's prev isn't the hash of the envelope before it.</summary>
    BadPrev = 8,

    /// <summary>The signer isn't a current device key at that point (or, for genesis, isn't the key it lists).</summary>
    SignerNotCurrent = 9,

    /// <summary>A request key signed an entry. Request keys never sign entries (D7).</summary>
    RequestKeyCannotSign = 10,

    /// <summary>The signature is carried in the wrong kind of envelope for its signer.</summary>
    WrongSignatureKind = 11,

    /// <summary>The signature doesn't verify over the payload with the signer's key.</summary>
    BadSignature = 12,

    /// <summary>A Software device key signed <c>add-device</c>. Software keys sign everything else (D8).</summary>
    SoftwareKeyCannotAddDevice = 13,

    /// <summary>An <c>add-device</c> lists a key the chain already listed, current or removed. A removed key never
    /// comes back.</summary>
    KeyAlreadyListed = 14,

    /// <summary>A <c>remove-device</c> names a key that isn't a current device key, or a <c>mark-compromised</c> names
    /// one that isn't a removed device key.</summary>
    UnknownKey = 15,

    /// <summary>A <c>mark-compromised</c> would make a removal less strict (a since time no earlier than the current
    /// one). It can only ever tighten a removal (D11).</summary>
    WouldLoosenRemoval = 16,

    /// <summary>An <c>add-recovery</c> lists a passkey already listed.</summary>
    RecoveryAlreadyListed = 17,

    /// <summary>A <c>remove-recovery</c> names a passkey that isn't listed, or a passkey-signed entry's signer isn't a listed
    /// recovery passkey.</summary>
    UnknownRecovery = 18,

    /// <summary>A <c>link</c> names a domain already linked.</summary>
    DomainAlreadyLinked = 19,

    /// <summary>An <c>unlink</c> names a domain that isn't linked.</summary>
    DomainNotLinked = 20,

    /// <summary>A passkey-signed <c>add-device</c>, or any <c>reset-devices</c>. Their rules (delays, cancels, the home RP id)
    /// arrive with part C's delays (bam.protocol#253); until then such a chain is refused rather than half checked.</summary>
    NotYetSupported = 21,

    /// <summary>A device key's signature is not in its one form: strict DER with a low S
    /// (<see cref="AccountKeyDerSignature"/>). A second form would give the entry a second envelope hash.</summary>
    NonCanonicalSignature = 22,

    /// <summary>A Software device key signed a <c>remove-device</c> or <c>mark-compromised</c> naming a Hardware or
    /// StrongBox key. Software keys may remove or mark only Software keys, themselves included (D8).</summary>
    SoftwareKeyCannotRemoveHardware = 23,

    /// <summary>The chain's genesis names a different deployment level from the one the verifier expects
    /// (<see cref="AccountKeyChainOptions.ExpectedLevel"/>): a test chain pushed to prod, say (bam.protocol#235).</summary>
    WrongLevel = 24,

    /// <summary>A Software device key signed <c>add-recovery</c> or <c>remove-recovery</c> (the owner's ruling on
    /// bam.protocol#103, 2026-12-08): a stolen browser profile can't add or strip recovery passkeys.</summary>
    SoftwareKeyCannotChangeRecovery = 25,

    /// <summary><c>add-recovery</c> lists a COSE key that isn't ES256 on P-256, the only kind a recovery passkey may sign with.</summary>
    UnsupportedRecoveryKey = 26,

    /// <summary>A passkey-signed entry's RP id isn't one the host's <see cref="IRelyingPartyPolicy"/> allows at this level.</summary>
    RpIdNotAllowed = 27,

    /// <summary>A passkey assertion's clientDataJSON origin isn't one the policy allows for its RP id.</summary>
    OriginNotAllowed = 28,

    /// <summary>A passkey assertion isn't in its one form: the clientDataJSON or authenticatorData is malformed, the type,
    /// challenge or <c>crossOrigin</c> is wrong, the rpIdHash doesn't match, UP or UV is clear, or AT is set.</summary>
    BadAssertion = 29,

    /// <summary>The envelope's salt and RP id don't give the <c>rptag</c> of the listed recovery passkey with the signer's credential id.</summary>
    RpTagMismatch = 30,

    /// <summary>A recovery passkey signed an operation only a device key may sign: <c>genesis</c>, <c>add-recovery</c>,
    /// <c>remove-recovery</c>, <c>link</c> or <c>unlink</c>.</summary>
    PasskeyCannotSign = 31,

    /// <summary>A recovery passkey tried to remove the last current device key. Only a device key may do that, itself included.</summary>
    PasskeyCannotRemoveLastDevice = 32,

    /// <summary>A <c>settle</c> entry was signed by a device key, names a fork at or after its own seq, or discards the
    /// chain's own entry at the fork (D4, bam.protocol#252).</summary>
    BadSettle = 33,

    /// <summary>A <c>genesis</c>, <c>add-device</c> or <c>reset-devices</c> lists a device whose keys didn't both consent to
    /// join this chain at this level (bam.protocol#374): its consent is missing, lacks the device key's or the request key's
    /// signature, or was signed for another chain id, level, key, protection or nonce than the entry lists.</summary>
    AddedKeyDidNotConsent = 34,
}

/// <summary>
/// The result of verifying an account key chain: verified with its state, or refused with a code and the seq it was
/// refused at. Never an exception for bad input.
/// </summary>
public abstract record AccountKeyVerification
{
    /// <summary>Whether the chain verified.</summary>
    public abstract bool IsVerified { get; }

    /// <summary>The chain verified from genesis.</summary>
    /// <param name="State">What it says at its head.</param>
    public sealed record Verified(AccountKeyState State) : AccountKeyVerification
    {
        /// <inheritdoc />
        public override bool IsVerified => true;
    }

    /// <summary>The chain was refused.</summary>
    /// <param name="Code">Why.</param>
    /// <param name="Seq">The position of the entry refused, or -1 when the chain as a whole was.</param>
    /// <param name="Message">Why, for people.</param>
    public sealed record Refused(AccountKeyRefusal Code, long Seq, string Message) : AccountKeyVerification
    {
        /// <inheritdoc />
        public override bool IsVerified => false;
    }
}

/// <summary>
/// The level and limits an <see cref="AccountKeyChainVerifier"/> enforces. Checked when the verifier is built.
/// </summary>
public sealed class AccountKeyChainOptions
{
    /// <summary>The deployment level the host runs at. A chain whose genesis names another level is refused as
    /// <see cref="AccountKeyRefusal.WrongLevel"/>. Required, so no host verifies chains without saying which level it
    /// accepts (bam.protocol#235).</summary>
    public required ProcessModes ExpectedLevel { get; init; }

    /// <summary>The most entries a chain may have. 1024 by default; a host may lower it.</summary>
    public int MaximumEntries { get; init; } = 1024;

    /// <summary>The most bytes one envelope may have. <see cref="AccountKeyEnvelopeCodec.MaximumEnvelopeBytes"/> by
    /// default, and never more.</summary>
    public int MaximumEnvelopeBytes { get; init; } = AccountKeyEnvelopeCodec.MaximumEnvelopeBytes;

    /// <summary>
    /// Throws when the expected level or a limit is out of range.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The level isn't dev, test or prod, a limit is below 1, or the
    /// envelope limit is above the codec's.</exception>
    public void Validate()
    {
        if (!AccountKeyEntryCodec.IsLevel(ExpectedLevel))
        {
            throw new ArgumentOutOfRangeException(nameof(ExpectedLevel), ExpectedLevel, "Must be dev, test or prod.");
        }

        if (MaximumEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumEntries), MaximumEntries, "A chain must be allowed at least one entry.");
        }

        if (MaximumEnvelopeBytes < 1 || MaximumEnvelopeBytes > AccountKeyEnvelopeCodec.MaximumEnvelopeBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumEnvelopeBytes), MaximumEnvelopeBytes, $"Must be 1 to {AccountKeyEnvelopeCodec.MaximumEnvelopeBytes}.");
        }
    }
}
