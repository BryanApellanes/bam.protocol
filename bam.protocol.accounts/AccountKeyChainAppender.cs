using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>
/// What <see cref="AccountKeyChainAppender"/> gives back. It never throws for a refusal or a store failure: the app
/// shows each one to the person.
/// </summary>
public abstract record AccountKeyAppendResult
{
    /// <summary>Whether the entry was signed and the new chain verifies.</summary>
    public abstract bool IsAppended { get; }

    /// <summary>
    /// The entry was signed, and the chain with it appended verifies.
    /// </summary>
    /// <param name="Entry">The entry that was signed.</param>
    /// <param name="Envelope">The encoded envelope, ready to push to the home domain.</param>
    /// <param name="Chain">The chain with the envelope appended.</param>
    /// <param name="State">The verified state of that chain; its head is the new entry.</param>
    /// <remarks>Record equality compares <paramref name="Envelope"/> by reference; compare envelopes by content
    /// (or by <see cref="AccountKeyEnvelopeCodec.Hash"/>).</remarks>
    public sealed record Appended(AccountKeyEntry Entry, byte[] Envelope, AccountKeyChain Chain, AccountKeyState State) : AccountKeyAppendResult
    {
        /// <inheritdoc />
        public override bool IsAppended => true;
    }

    /// <summary>
    /// The chain or the entry breaks a rule. Every rule that can be checked without a signature is checked before the
    /// store is asked to sign, so the person isn't prompted for an entry that would be refused.
    /// </summary>
    /// <param name="Code">Which rule.</param>
    /// <param name="Seq">The seq of the entry that breaks it: an existing entry when the chain itself is refused,
    /// otherwise the entry being appended.</param>
    /// <param name="Message">Why, for people.</param>
    /// <param name="AfterSigning">True when the refusal came after the person was prompted and the store signed: the
    /// signed chain didn't verify. The pre-checks should make this impossible, so it points at a bug or a store that
    /// signed with the wrong key; worth logging.</param>
    public sealed record Refused(AccountKeyRefusal Code, long Seq, string Message, bool AfterSigning = false) : AccountKeyAppendResult
    {
        /// <inheritdoc />
        public override bool IsAppended => false;
    }

    /// <summary>
    /// The device key store failed, passed through unchanged: the person cancelled the prompt, the OS invalidated the
    /// key (the device must be linked again), the key isn't there, and so on.
    /// </summary>
    /// <param name="Error">The store's error.</param>
    public sealed record DeviceKeyFailed(DeviceKeyError Error) : AccountKeyAppendResult
    {
        /// <inheritdoc />
        public override bool IsAppended => false;
    }
}

/// <summary>
/// Signs and appends one entry to an account key chain with a key held in an <see cref="IDeviceKeyStore"/>
/// (bam.protocol#276). It verifies the chain it's given, checks the new entry against the chain's rules, asks the
/// store to sign it (one prompt), and verifies the result before handing it back.
/// <para>
/// It doesn't push. The chain it's given is the caller's view; if the home domain's head has moved by the time the
/// envelope is pushed, the push reports the conflict (<see cref="AccountKeyPushResult"/>) and the app asks the person
/// to confirm again. The appender never signs twice for one call, and holds no lock while the store prompts.
/// </para>
/// <para>
/// A cancellation gives <see cref="AccountKeyAppendResult.DeviceKeyFailed"/> with
/// <see cref="DeviceKeyErrorCategory.Cancelled"/>, even from a store that throws <see cref="OperationCanceledException"/>,
/// whether the caller's token or the store raised it. A store signature that isn't strict DER, an undefined level and
/// an entry over the chain's limits are refusals, never exceptions; the limits are checked before the prompt.
/// </para>
/// </summary>
public sealed class AccountKeyChainAppender
{
    private readonly AccountKeyChainVerifier _verifier;
    private readonly IDeviceKeyStore _store;

    // SEQUENCE header (2) plus two INTEGERs of at most 33 bytes with their headers (2 + 33 each).
    private const int MaximumDerSignatureBytes = 72;

    /// <summary>
    /// Creates an appender.
    /// </summary>
    /// <param name="verifier">Verifies the chain before and after; its level is the level entries are written for.</param>
    /// <param name="store">The store holding the signing key.</param>
    public AccountKeyChainAppender(AccountKeyChainVerifier verifier, IDeviceKeyStore store)
    {
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>
    /// Starts a chain: signs its genesis entry with the device key it lists.
    /// </summary>
    /// <param name="genesis">The genesis operation; its device key must be <paramref name="key"/>'s public key.</param>
    /// <param name="key">The store key that signs.</param>
    /// <param name="promptReason">What the store's prompt tells the person, or null for the store's default.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The result.</returns>
    public async Task<AccountKeyAppendResult> BeginAsync(GenesisOperation genesis, DeviceKeyId key, string? promptReason = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(genesis);
        ArgumentNullException.ThrowIfNull(key);
        if (genesis.Level != _verifier.Options.ExpectedLevel)
        {
            return new AccountKeyAppendResult.Refused(AccountKeyRefusal.WrongLevel, 0, $"The genesis entry names {LevelText(genesis.Level)}; this verifier accepts {LevelText(_verifier.Options.ExpectedLevel)} chains.");
        }
        DeviceKeyResult<DeviceKeyInfo> described = await DescribeAsync(key, cancellationToken).ConfigureAwait(false);
        if (!described.Succeeded || described.Value == null)
        {
            return Failed(described.Error);
        }
        byte[]? signerSpki = Canonical(described.Value.PublicKeySpki);
        if (signerSpki == null || !signerSpki.AsSpan().SequenceEqual(genesis.Device.DeviceSpki))
        {
            return new AccountKeyAppendResult.Refused(AccountKeyRefusal.SignerNotCurrent, 0, "The genesis entry must be signed by the device key it lists.");
        }
        AccountKeyEntry entry = new AccountKeyEntry(genesis.Device.DeviceFingerprint, 0, string.Empty, genesis, AccountKeySigner.Device(genesis.Device.DeviceFingerprint));
        AccountKeyRuleBreak? withoutConsent = _verifier.CheckConsent(entry, genesis.Level);
        if (withoutConsent != null)
        {
            return new AccountKeyAppendResult.Refused(withoutConsent.Code, 0, withoutConsent.Message);
        }
        return await SignAndVerifyAsync(new AccountKeyChain(Array.Empty<byte[]>()), entry, key, promptReason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Appends one entry, signed by a current device key of the chain.
    /// </summary>
    /// <param name="chain">The chain as the caller has it; it must verify.</param>
    /// <param name="operation">What the entry does. Not genesis: use <see cref="BeginAsync"/>.</param>
    /// <param name="key">The store key that signs; its public key must be a current device key of the chain.</param>
    /// <param name="promptReason">What the store's prompt tells the person, or null for the store's default.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The result.</returns>
    public async Task<AccountKeyAppendResult> AppendAsync(AccountKeyChain chain, AccountKeyOperation operation, DeviceKeyId key, string? promptReason = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(key);
        if (operation is GenesisOperation)
        {
            return new AccountKeyAppendResult.Refused(AccountKeyRefusal.SeqOutOfOrder, chain.NextSeq, "Genesis starts a chain; use BeginAsync.");
        }
        AccountKeyVerification before = _verifier.Verify(chain);
        if (before is AccountKeyVerification.Refused refused)
        {
            return new AccountKeyAppendResult.Refused(refused.Code, refused.Seq, refused.Message);
        }
        AccountKeyState state = ((AccountKeyVerification.Verified)before).State;
        DeviceKeyResult<DeviceKeyInfo> described = await DescribeAsync(key, cancellationToken).ConfigureAwait(false);
        if (!described.Succeeded || described.Value == null)
        {
            return Failed(described.Error);
        }
        long seq = state.HeadSeq + 1;
        if (chain.Envelopes.Count + 1 > _verifier.Options.MaximumEntries)
        {
            return new AccountKeyAppendResult.Refused(AccountKeyRefusal.TooManyEntries, seq, $"The chain already has {chain.Envelopes.Count} entries; at most {_verifier.Options.MaximumEntries} are allowed.");
        }
        AccountDeviceKey? signer = CurrentDevice(state, Canonical(described.Value.PublicKeySpki));
        if (signer == null)
        {
            bool isRequestKey = state.Devices.Values.Any(device => device.Key.RequestFingerprint == described.Value.Fingerprint);
            return isRequestKey
                ? new AccountKeyAppendResult.Refused(AccountKeyRefusal.RequestKeyCannotSign, seq, "A request key can't sign chain entries; sign with the device key.")
                : new AccountKeyAppendResult.Refused(AccountKeyRefusal.SignerNotCurrent, seq, "This key isn't a current device key of the account.");
        }
        AccountKeyEntry entry = new AccountKeyEntry(state.AccountId, seq, chain.NextPrev, operation, AccountKeySigner.Device(signer.DeviceFingerprint));
        AccountKeyRuleBreak? withoutConsent = _verifier.CheckConsent(entry, state.Level);
        if (withoutConsent != null)
        {
            return new AccountKeyAppendResult.Refused(withoutConsent.Code, seq, withoutConsent.Message);
        }
        // The state from this verification is used only for this check, so the folder may change it.
        AccountKeyRuleBreak? rule = AccountKeyFolder.Apply(state, entry, signer);
        if (rule != null)
        {
            return new AccountKeyAppendResult.Refused(rule.Code, seq, rule.Message);
        }
        return await SignAndVerifyAsync(chain, entry, key, promptReason, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AccountKeyAppendResult> SignAndVerifyAsync(AccountKeyChain chain, AccountKeyEntry entry, DeviceKeyId key, string? promptReason, CancellationToken cancellationToken)
    {
        AccountKeyCodecResult<byte[]> payload = AccountKeyEntryCodec.Encode(entry);
        if (payload.Value == null)
        {
            return new AccountKeyAppendResult.Refused(AccountKeyRefusal.MalformedEntry, entry.Seq, payload.Error ?? "The entry can't be encoded.");
        }
        // Sized with the longest DER P-256 signature, so an envelope over the limit is refused before the prompt.
        AccountKeyCodecResult<byte[]> sized = AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.Der(payload.Value, new byte[MaximumDerSignatureBytes]));
        if (sized.Value == null || sized.Value.Length > _verifier.Options.MaximumEnvelopeBytes)
        {
            return new AccountKeyAppendResult.Refused(AccountKeyRefusal.EnvelopeTooLarge, entry.Seq, $"The envelope could be larger than {_verifier.Options.MaximumEnvelopeBytes} bytes.");
        }
        DeviceKeyResult<DeviceKeySignature> signed;
        try
        {
            signed = await _store.SignAsync(key, payload.Value, promptReason, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Failed(Cancelled(cancellationToken));
        }
        if (!signed.Succeeded || signed.Value == null)
        {
            return Failed(signed.Error);
        }
        if (signed.Value.Der == null || !AccountKeyDerSignature.TryCanonicalize(signed.Value.Der, out byte[] canonical))
        {
            return new AccountKeyAppendResult.Refused(AccountKeyRefusal.BadSignature, entry.Seq, "The store's signature isn't a strict DER P-256 ECDSA signature.", true);
        }
        AccountKeyCodecResult<byte[]> envelope = AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.Der(payload.Value, canonical));
        if (envelope.Value == null)
        {
            return new AccountKeyAppendResult.Refused(AccountKeyRefusal.MalformedEnvelope, entry.Seq, envelope.Error ?? "The envelope can't be encoded.", true);
        }
        AccountKeyChain appended = chain.Append(envelope.Value);
        AccountKeyVerification after = _verifier.Verify(appended);
        if (after is AccountKeyVerification.Refused refused)
        {
            return new AccountKeyAppendResult.Refused(refused.Code, refused.Seq, refused.Message, true);
        }
        return new AccountKeyAppendResult.Appended(entry, envelope.Value, appended, ((AccountKeyVerification.Verified)after).State);
    }

    private async Task<DeviceKeyResult<DeviceKeyInfo>> DescribeAsync(DeviceKeyId key, CancellationToken cancellationToken)
    {
        try
        {
            return await _store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            DeviceKeyError cancelled = Cancelled(cancellationToken);
            return DeviceKeyResult<DeviceKeyInfo>.Failure(cancelled.Category, cancelled.Message);
        }
    }

    private static AccountDeviceKey? CurrentDevice(AccountKeyState state, byte[]? signerSpki)
    {
        if (signerSpki == null || !state.Devices.TryGetValue(AccountKeyText.Fingerprint(signerSpki), out AccountDeviceRecord? record))
        {
            return null;
        }
        return record.Key.DeviceSpki.AsSpan().SequenceEqual(signerSpki) ? record.Key : null;
    }

    // A cancellation the caller asked for, or one the store or platform raised on its own; neither throws.
    private static DeviceKeyError Cancelled(CancellationToken cancellationToken)
        => new DeviceKeyError(DeviceKeyErrorCategory.Cancelled, cancellationToken.IsCancellationRequested ? "The request was cancelled." : "The device key store cancelled the request.");

    private static string LevelText(ProcessModes level)
        => level is ProcessModes.Dev or ProcessModes.Test or ProcessModes.Prod ? AccountKeyEntryCodec.LevelName(level) : $"an undefined level ({(int)level})";

    private static byte[]? Canonical(byte[] spki) => CanonicalSpki.Canonicalize(spki).Value;

    private static AccountKeyAppendResult Failed(DeviceKeyError? error)
        => new AccountKeyAppendResult.DeviceKeyFailed(error ?? new DeviceKeyError(DeviceKeyErrorCategory.PlatformFailure, "The device key store failed without saying why."));
}
