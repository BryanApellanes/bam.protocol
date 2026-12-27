using Bam.Encryption;
using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>
/// The binding log's rules (bam.protocol#338; threeheadz-tracker#102, design §4): what a publisher accepts, and which
/// binds are live at a reader's chain head. Unbinds can only take access away, so every doubt fails toward revoking.
/// </summary>
public sealed class KeyBindingLog
{
    /// <summary>The longest <c>replaces</c> chain followed before a bind fails closed.</summary>
    public const int MaximumReplacesDepth = 64;

    private readonly IDetachedSignatureVerifier _signatures;
    private readonly PossessionProofVerifiers _proofs;
    private readonly KeyBindingLimits _limits;
    private readonly IUnbindReceiptKeys _receiptKeys;

    /// <summary>A log with these verifiers, limits and trusted publisher keys.</summary>
    /// <param name="signatures">Verifies device keys' and publishers' signatures.</param>
    /// <param name="proofs">Verifies possession proofs, per kind.</param>
    /// <param name="limits">The publisher's limits; the design's defaults when null.</param>
    /// <param name="receiptKeys">The publisher keys the reader trusts; none when null.</param>
    public KeyBindingLog(IDetachedSignatureVerifier signatures, PossessionProofVerifiers proofs, KeyBindingLimits? limits = null, IUnbindReceiptKeys? receiptKeys = null)
    {
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(proofs);
        _signatures = signatures;
        _proofs = proofs;
        _limits = limits ?? new KeyBindingLimits();
        _receiptKeys = receiptKeys ?? NoUnbindReceiptKeys.Instance;
    }

    /// <summary>
    /// Reads a log as a publisher serves it, for a reader: where each entry came from doesn't matter to
    /// <see cref="Verify"/>, so every entry is taken as pushed. A publisher reloading its own log uses
    /// <see cref="Read(IEnumerable{StoredKeyBindingEntry}, IEnumerable{UnbindReceipt})"/>, so its copied-unbind cap holds.
    /// </summary>
    /// <param name="envelopes">The entries' envelopes.</param>
    /// <param name="receipts">The publisher's receipts.</param>
    /// <returns>The set.</returns>
    public KeyBindingSet Read(IEnumerable<byte[]> envelopes, IEnumerable<UnbindReceipt> receipts)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        return Read(envelopes.Select(envelope => new StoredKeyBindingEntry(envelope, KeyBindingSource.Push)), receipts);
    }

    /// <summary>
    /// Reads a stored log. Envelopes that don't open, and receipts that aren't well formed, are left out and listed in
    /// <see cref="KeyBindingSet.Unreadable"/>; whether the rest count is <see cref="Verify"/>'s question. Receipts past
    /// <see cref="KeyBindingLimits.MaximumReceiptsPerUnbind"/> for one unbind are kept as <see cref="Accept"/> keeps them.
    /// </summary>
    /// <param name="entries">The entries, with where each came from.</param>
    /// <param name="receipts">The publisher's receipts.</param>
    /// <returns>The set.</returns>
    public KeyBindingSet Read(IEnumerable<StoredKeyBindingEntry> entries, IEnumerable<UnbindReceipt> receipts)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(receipts);
        KeyBindingSet set = new KeyBindingSet();
        foreach (StoredKeyBindingEntry stored in entries)
        {
            AccountKeyCodecResult<SignedKeyBindingEntry> opened = stored?.Envelope is null
                ? AccountKeyCodecResult<SignedKeyBindingEntry>.Failure("A null envelope.")
                : KeyBindingEntryCodec.Open(stored.Envelope, _signatures);
            if (opened.Succeeded)
            {
                set.Add(opened.Value!, stored!.Source == KeyBindingSource.Copy ? KeyBindingSource.Copy : KeyBindingSource.Push);
            }
            else
            {
                set.Unread(Refused(KeyBindingRefusal.Malformed, null, opened.Error!));
            }
        }

        foreach (UnbindReceipt receipt in receipts)
        {
            if (!IsWellFormed(receipt))
            {
                set.Unread(Refused(KeyBindingRefusal.Malformed, null, "A receipt isn't well formed."));
            }
            else if (!set.Entries.TryGetValue(receipt.UnbindHash, out SignedKeyBindingEntry? unbind) || unbind.Entry.Op != KeyBindingOp.Unbind
                || unbind.Entry.AccountId != receipt.AccountId || unbind.Entry.Level != receipt.Level)
            {
                // Only a receipt for a held unbind of the same account and level is kept, so receipts for something else
                // can't take the cap's places and push out the real one.
                set.Unread(Refused(KeyBindingRefusal.Malformed, receipt.UnbindHash, "A receipt doesn't match a held unbind's account and level."));
            }
            else
            {
                StoreReceipt(set, receipt);
            }
        }

        return set;
    }

    /// <summary>
    /// A publisher's decision on an offered entry, against its own chain head. An accepted entry, and its receipt if one
    /// came with it, is added to <paramref name="set"/>. The publisher must hold a receipt for every unbind it accepts,
    /// pushed or copied: when <see cref="KeyBindingAcceptance.NeedsReceipt"/> is true, it issues its own and offers the
    /// unbind again with it.
    /// </summary>
    /// <param name="set">The publisher's log.</param>
    /// <param name="envelope">The offered entry.</param>
    /// <param name="chain">The publisher's chain state at its head.</param>
    /// <param name="source">Pushed by a device, or copied by the sync job.</param>
    /// <param name="receipt">For a copied unbind, the other publisher's receipt.</param>
    /// <returns>Accepted, held, or refused and why.</returns>
    public KeyBindingAcceptance Accept(KeyBindingSet set, byte[] envelope, AccountKeyState chain, KeyBindingSource source, UnbindReceipt? receipt = null)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(chain);
        AccountKeyCodecResult<SignedKeyBindingEntry> opened = KeyBindingEntryCodec.Open(envelope, _signatures);
        if (!opened.Succeeded)
        {
            return Refused(KeyBindingRefusal.Malformed, null, opened.Error!);
        }

        SignedKeyBindingEntry signed = opened.Value!;
        KeyBindingEntry entry = signed.Entry;
        if (entry.AccountId != chain.AccountId || entry.Level != chain.Level)
        {
            return Refused(KeyBindingRefusal.WrongAccount, signed.Hash, "The entry names another account or level.");
        }

        bool receiptCovers = IsWellFormed(receipt) && receipt!.UnbindHash == signed.Hash && receipt.AccountId == entry.AccountId && receipt.Level == entry.Level;
        if (set.Entries.ContainsKey(signed.Hash))
        {
            if (receiptCovers)
            {
                StoreReceipt(set, receipt!);
            }

            return Answer(set, signed, KeyBindingAcceptanceOutcome.Held, "The publisher already holds this entry.");
        }

        if (source == KeyBindingSource.Push)
        {
            if (!chain.Devices.TryGetValue(entry.Device, out AccountDeviceRecord? device))
            {
                return Refused(KeyBindingRefusal.SignerNotCurrent, signed.Hash, "The signer isn't a current device key.");
            }

            if (!IsHardware(device.Key.Protection))
            {
                return entry.Op == KeyBindingOp.Bind
                    ? Refused(KeyBindingRefusal.SoftwareKeyCannotBind, signed.Hash, "A Software device key can't bind a key.")
                    : Refused(KeyBindingRefusal.SoftwareKeyCannotUnbind, signed.Hash, "A Software device key can't unbind a key.");
            }
        }

        KeyBindingAcceptance? refusal = entry.Op == KeyBindingOp.Bind ? CheckBind(set, signed, chain, source) : CheckUnbind(set, signed, chain, source, receiptCovers);
        if (refusal is not null)
        {
            return refusal;
        }

        set.Add(signed, source);
        if (receiptCovers)
        {
            StoreReceipt(set, receipt!);
        }

        return Answer(set, signed, KeyBindingAcceptanceOutcome.Accepted, "Accepted.");
    }

    /// <summary>
    /// Judges a set at the reader's chain head (design §4, rules 1 to 4). A bind is live when its own signer is a current
    /// Hardware device key; every bind in its <c>replaces</c> chain is known, was signed by a listed Hardware key that was
    /// never compromised, and copies its target exactly; its origin's possession proof verifies with a nonce no other
    /// valid origin carries; and no honoured unbind of its fingerprint that it doesn't acknowledge exists. An unbind is
    /// honoured when its signer is listed on the chain with protection other than software, or a receipt covers it.
    /// </summary>
    /// <param name="set">The log, or the union of both publishers' logs.</param>
    /// <param name="chain">The reader's chain state at its head.</param>
    /// <returns>The judgement.</returns>
    public KeyBindingJudgement Verify(KeyBindingSet set, AccountKeyState chain)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(chain);
        List<string> warnings = new List<string>();
        List<SignedKeyBindingEntry> entries = set.Entries.Values.Where(entry => entry.Entry.AccountId == chain.AccountId && entry.Entry.Level == chain.Level).ToList();
        Dictionary<string, List<string>> honoured = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (SignedKeyBindingEntry unbind in entries.Where(entry => entry.Entry.Op == KeyBindingOp.Unbind).OrderBy(entry => entry.Hash, StringComparer.Ordinal))
        {
            if (IsHonoured(set, unbind, chain, warnings))
            {
                if (!honoured.TryGetValue(unbind.Entry.Fingerprint, out List<string>? list))
                {
                    list = new List<string>();
                    honoured[unbind.Entry.Fingerprint] = list;
                }

                list.Add(unbind.Hash);
            }
        }

        Dictionary<string, SignedKeyBindingEntry> binds = entries.Where(entry => entry.Entry.Op == KeyBindingOp.Bind).ToDictionary(entry => entry.Hash, StringComparer.Ordinal);
        HashSet<string> validOrigins = new HashSet<string>(binds.Values.Where(bind => bind.Entry.Replaces is null && ProofVerifies(bind.Entry)).Select(bind => bind.Hash), StringComparer.Ordinal);
        Dictionary<string, int> originNonces = binds.Values.Where(bind => validOrigins.Contains(bind.Hash))
            .GroupBy(bind => bind.Entry.Nonce, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        Dictionary<string, KeyBindingStatus> statuses = new Dictionary<string, KeyBindingStatus>(StringComparer.Ordinal);
        List<SignedKeyBindingEntry> live = new List<SignedKeyBindingEntry>();
        foreach (SignedKeyBindingEntry bind in binds.Values.OrderBy(bind => bind.Entry.Fingerprint, StringComparer.Ordinal).ThenBy(bind => bind.Hash, StringComparer.Ordinal))
        {
            KeyBindingStatus status = Judge(bind, binds, validOrigins, originNonces, honoured, chain);
            statuses[bind.Hash] = status;
            if (status == KeyBindingStatus.Live)
            {
                live.Add(bind);
            }
        }

        return new KeyBindingJudgement(statuses, live, honoured.Values.SelectMany(list => list).OrderBy(hash => hash, StringComparer.Ordinal).ToArray(), warnings);
    }

    private static KeyBindingStatus Judge(SignedKeyBindingEntry bind, Dictionary<string, SignedKeyBindingEntry> binds, HashSet<string> validOrigins, Dictionary<string, int> originNonces, Dictionary<string, List<string>> honoured, AccountKeyState chain)
    {
        if (chain.Level == ProcessModes.Prod)
        {
            return KeyBindingStatus.AwaitsAttestation;
        }

        if (!chain.Devices.TryGetValue(bind.Entry.Device, out AccountDeviceRecord? signer) || !IsHardware(signer.Key.Protection))
        {
            return KeyBindingStatus.SignerNotCurrent;
        }

        List<SignedKeyBindingEntry>? lineage = Lineage(bind, binds);
        if (lineage is null)
        {
            return KeyBindingStatus.UnknownAncestor;
        }

        for (int index = 0; index < lineage.Count; index++)
        {
            SignedKeyBindingEntry link = lineage[index];
            AccountKeyStatus status = chain.KeyStatusAt(link.Entry.Device);
            if (!IsListedHardware(link.Entry.Device, chain) || status.Reason == AccountKeyRemovalReason.Compromised)
            {
                return KeyBindingStatus.AncestorNotTrusted;
            }

            if (index + 1 < lineage.Count && !CopiesTarget(link.Entry, lineage[index + 1].Entry))
            {
                return KeyBindingStatus.ResignChanged;
            }
        }

        SignedKeyBindingEntry origin = lineage[^1];
        if (!validOrigins.Contains(origin.Hash) || originNonces[origin.Entry.Nonce] != 1)
        {
            return KeyBindingStatus.ProofInvalid;
        }

        return honoured.TryGetValue(bind.Entry.Fingerprint, out List<string>? unbinds) && unbinds.Any(unbind => !bind.Entry.Acknowledges.Contains(unbind, StringComparer.Ordinal))
            ? KeyBindingStatus.Revoked
            : KeyBindingStatus.Live;
    }

    private KeyBindingAcceptance? CheckBind(KeyBindingSet set, SignedKeyBindingEntry signed, AccountKeyState chain, KeyBindingSource source)
    {
        KeyBindingEntry entry = signed.Entry;
        if (chain.Level == ProcessModes.Prod)
        {
            return Refused(KeyBindingRefusal.BindAwaitsAttestation, signed.Hash, "Prod binds wait for device attestation (bam.maui#116).");
        }

        if (entry.Replaces is not null)
        {
            if (!set.Entries.TryGetValue(entry.Replaces, out SignedKeyBindingEntry? target) || target.Entry.Op != KeyBindingOp.Bind)
            {
                return Refused(KeyBindingRefusal.UnknownReplaces, signed.Hash, "The bind this re-signs isn't held.");
            }

            if (!CopiesTarget(entry, target.Entry))
            {
                return Refused(KeyBindingRefusal.ResignChanged, signed.Hash, "A re-signed bind carries exactly its target's key, proof and acknowledgements.");
            }
        }
        else
        {
            if (!ProofVerifies(entry))
            {
                return Refused(KeyBindingRefusal.ProofInvalid, signed.Hash, "The possession proof doesn't verify.");
            }

            // A copied origin is stored even when it shares a nonce, so a reader holding both voids both (rule 3).
            if (source == KeyBindingSource.Push && set.Entries.Values.Any(held => held.Entry.Op == KeyBindingOp.Bind && held.Entry.Replaces is null && held.Entry.Nonce == entry.Nonce))
            {
                return Refused(KeyBindingRefusal.DuplicateNonce, signed.Hash, "Another bind already carries this nonce.");
            }
        }

        // A copied origin that shares its nonce with exactly one held origin is stored even at a limit: holding both is
        // what lets rule 3 void a replayed proof. A second such copy finds two held and meets the limits as usual.
        if (source == KeyBindingSource.Copy && entry.Replaces is null
            && set.Entries.Values.Count(held => held.Entry.Op == KeyBindingOp.Bind && held.Entry.Replaces is null && held.Entry.Nonce == entry.Nonce) == 1)
        {
            return null;
        }

        if (Counted(set, chain) >= _limits.MaximumEntries - _limits.UnbindReserve)
        {
            return Refused(KeyBindingRefusal.LogFull, signed.Hash, "The log is nearly full; binds are refused before unbinds.");
        }

        if (entry.Replaces is null && set.Entries.Values.Count(held => held.Entry.Op == KeyBindingOp.Bind && held.Entry.Replaces is null && held.Entry.Device == entry.Device && CanBeLive(held.Entry, chain)) >= _limits.MaximumBindsPerDevice)
        {
            return Refused(KeyBindingRefusal.DeviceFull, signed.Hash, "This device holds as many binds as it may.");
        }

        return null;
    }

    private KeyBindingAcceptance? CheckUnbind(KeyBindingSet set, SignedKeyBindingEntry signed, AccountKeyState chain, KeyBindingSource source, bool receiptCovers)
    {
        KeyBindingEntry entry = signed.Entry;
        List<SignedKeyBindingEntry> binds = set.Entries.Values.Where(held => held.Entry.Op == KeyBindingOp.Bind && held.Entry.Fingerprint == entry.Fingerprint).ToList();
        if (binds.Count == 0)
        {
            return Refused(KeyBindingRefusal.BindNotFound, signed.Hash, "The publisher doesn't hold a bind of this fingerprint yet.");
        }

        if (source == KeyBindingSource.Push)
        {
            // Only a pushed unbind can be a duplicate. A copied one is stored, so two publishers that each took an unbind of
            // the same key converge, and a later bind that acknowledges only one of them can't come back to life.
            List<string> warnings = new List<string>();
            List<string> honoured = set.Entries.Values
                .Where(held => held.Entry.Op == KeyBindingOp.Unbind && held.Entry.Fingerprint == entry.Fingerprint && IsHonoured(set, held, chain, warnings))
                .Select(held => held.Hash)
                .ToList();
            if (binds.All(bind => honoured.Any(unbind => !bind.Entry.Acknowledges.Contains(unbind, StringComparer.Ordinal))))
            {
                return Refused(KeyBindingRefusal.DuplicateUnbind, signed.Hash, "Every bind of this fingerprint is already revoked.");
            }
        }

        if (source == KeyBindingSource.Copy)
        {
            if (!receiptCovers && !IsListedHardware(entry.Device, chain))
            {
                return Refused(KeyBindingRefusal.UnbindNotHonourable, signed.Hash, "A copied unbind whose signer isn't listed needs its receipt.");
            }

            if (set.CopiedUnbinds >= _limits.MaximumCopiedUnbinds)
            {
                return Refused(KeyBindingRefusal.CopiedUnbindsFull, signed.Hash, "The publisher holds as many copied unbinds as it may.");
            }
        }

        return null;
    }

    private bool IsHonoured(KeyBindingSet set, SignedKeyBindingEntry unbind, AccountKeyState chain, List<string> warnings)
    {
        if (IsListedHardware(unbind.Entry.Device, chain))
        {
            return true;
        }

        List<UnbindReceipt> receipts = set.ReceiptsFor(unbind.Hash).Where(receipt => receipt.AccountId == unbind.Entry.AccountId && receipt.Level == unbind.Entry.Level).ToList();
        if (receipts.Count == 0)
        {
            return false;
        }

        if (!receipts.Any(receipt => UnbindReceiptCheck.Verifies(receipt, _receiptKeys, _signatures)))
        {
            warnings.Add($"The unbind {unbind.Hash} is honoured on a receipt that doesn't verify.");
        }

        return true;
    }

    private static KeyBindingAcceptance Answer(KeyBindingSet set, SignedKeyBindingEntry signed, KeyBindingAcceptanceOutcome outcome, string message)
        => new KeyBindingAcceptance(outcome, KeyBindingRefusal.None, signed.Hash, message)
        {
            NeedsReceipt = signed.Entry.Op == KeyBindingOp.Unbind && set.ReceiptsFor(signed.Hash).Count == 0,
        };

    /// <summary>The longest strict DER ECDSA P-256 signature: 72 bytes.</summary>
    private const int MaximumReceiptSignatureLength = 72;

    private static bool IsWellFormed(UnbindReceipt? receipt)
        => receipt is not null && receipt.Signature is not null && receipt.Signature.Length <= MaximumReceiptSignatureLength && receipt.Payload().Succeeded;

    private void StoreReceipt(KeyBindingSet set, UnbindReceipt receipt)
    {
        IReadOnlyList<UnbindReceipt> held = set.ReceiptsFor(receipt.UnbindHash);
        if (held.Count < _limits.MaximumReceiptsPerUnbind)
        {
            set.AddReceipt(receipt);
            return;
        }

        if (!UnbindReceiptCheck.Verifies(receipt, _receiptKeys, _signatures))
        {
            return;
        }

        UnbindReceipt? unverified = held.FirstOrDefault(existing => !UnbindReceiptCheck.Verifies(existing, _receiptKeys, _signatures));
        if (unverified is not null && !held.Any(existing => existing.Signature.AsSpan().SequenceEqual(receipt.Signature)))
        {
            set.ReplaceReceipt(unverified, receipt);
        }
    }

    private static int Counted(KeyBindingSet set, AccountKeyState chain) => set.Entries.Values.Count(held => held.Entry.Op == KeyBindingOp.Unbind || CanBeLive(held.Entry, chain));

    /// <summary>A bind can never be live when its signer was compromised or isn't listed on the chain; those don't count
    /// toward the limits, so a thief's throwaway binds can't stop the owner re-adding keys.</summary>
    private static bool CanBeLive(KeyBindingEntry bind, AccountKeyState chain)
    {
        AccountKeyStatus status = chain.KeyStatusAt(bind.Device);
        return status.Kind != AccountKeyStatusKind.Unknown && status.Reason != AccountKeyRemovalReason.Compromised;
    }

    private static bool IsListedHardware(string device, AccountKeyState chain)
    {
        AccountKeyStatus status = chain.KeyStatusAt(device);
        return status.Kind != AccountKeyStatusKind.Unknown && status.Role == AccountKeyRole.Device && IsHardware(chain.ProtectionOf(device));
    }

    private static bool IsHardware(DeviceKeyProtection? protection) => protection is DeviceKeyProtection.Hardware or DeviceKeyProtection.StrongBox;

    private static bool CopiesTarget(KeyBindingEntry resign, KeyBindingEntry target)
        => resign.Kind == target.Kind && resign.Fingerprint == target.Fingerprint && resign.PublicKey.AsSpan().SequenceEqual(target.PublicKey)
            && resign.PossessionProof.AsSpan().SequenceEqual(target.PossessionProof) && resign.Acknowledges.SequenceEqual(target.Acknowledges, StringComparer.Ordinal);

    private static List<SignedKeyBindingEntry>? Lineage(SignedKeyBindingEntry bind, Dictionary<string, SignedKeyBindingEntry> binds)
    {
        List<SignedKeyBindingEntry> lineage = new List<SignedKeyBindingEntry> { bind };
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal) { bind.Hash };
        SignedKeyBindingEntry current = bind;
        while (current.Entry.Replaces is string replaces)
        {
            if (lineage.Count > MaximumReplacesDepth || !binds.TryGetValue(replaces, out SignedKeyBindingEntry? target) || !seen.Add(target.Hash))
            {
                return null;
            }

            lineage.Add(target);
            current = target;
        }

        return lineage;
    }

    private bool ProofVerifies(KeyBindingEntry origin)
    {
        IPossessionProofVerifier? verifier = _proofs.For(origin.Kind);
        if (verifier is null)
        {
            return false;
        }

        string statement = KeyBindingEntry.PossessionStatement(origin.Kind, origin.Level, origin.AccountId, origin.Fingerprint, origin.Device, origin.Nonce);
        try
        {
            return verifier.Verify(origin.PublicKey, statement, origin.PossessionProof);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A verifier should return false, not throw; whatever it throws, the proof doesn't verify.
            return false;
        }
    }

    private static KeyBindingAcceptance Refused(KeyBindingRefusal refusal, string? hash, string message) => new KeyBindingAcceptance(KeyBindingAcceptanceOutcome.Refused, refusal, hash, message);
}
