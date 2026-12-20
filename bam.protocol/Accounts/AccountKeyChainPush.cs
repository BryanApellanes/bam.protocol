namespace Bam.Protocol.Accounts;

/// <summary>
/// What a domain does with a chain pushed to it, judged against the chain it already accepted (spec/account-key-chain.md,
/// "Pushing a chain"; bam.protocol#252). Never an exception for a bad push.
/// </summary>
public abstract record AccountKeyPushResult
{
    /// <summary>Whether the domain takes the pushed chain as its new accepted chain.</summary>
    public abstract bool Accepted { get; }

    /// <summary>The pushed chain is the accepted one with entries after its head.</summary>
    /// <param name="State">The pushed chain's state at its head.</param>
    /// <param name="FirstNewSeq">The seq of the first entry the domain didn't hold.</param>
    public sealed record Extended(AccountKeyState State, long FirstNewSeq) : AccountKeyPushResult
    {
        /// <inheritdoc />
        public override bool Accepted => true;
    }

    /// <summary>The pushed chain is exactly the accepted one.</summary>
    public sealed record AlreadyHeld : AccountKeyPushResult
    {
        /// <inheritdoc />
        public override bool Accepted => false;
    }

    /// <summary>The pushed chain is a strict prefix of the accepted one: the domain already holds more.</summary>
    public sealed record Behind : AccountKeyPushResult
    {
        /// <inheritdoc />
        public override bool Accepted => false;
    }

    /// <summary>The pushed chain doesn't verify from genesis on its own.</summary>
    /// <param name="Code">Why, as the verifier refused it.</param>
    /// <param name="Seq">The position the verifier refused, or -1 for the chain as a whole.</param>
    /// <param name="Message">Why, for people.</param>
    public sealed record Refused(AccountKeyRefusal Code, long Seq, string Message) : AccountKeyPushResult
    {
        /// <inheritdoc />
        public override bool Accepted => false;
    }

    /// <summary>The pushed chain rewrites an accepted entry with a device key the accepted chain later removed: a removed
    /// key replaying history.</summary>
    /// <param name="Seq">The seq at which the chains first differ.</param>
    /// <param name="EnvelopeHash">The pushed entry's envelope hash at <paramref name="Seq"/>.</param>
    /// <param name="Signer">The removed device key's fingerprint.</param>
    public sealed record ConflictBelowHead(long Seq, string EnvelopeHash, string Signer) : AccountKeyPushResult
    {
        /// <inheritdoc />
        public override bool Accepted => false;
    }

    /// <summary>The two chains split at <paramref name="ForkSeq"/>, and nothing settles which branch wins.</summary>
    /// <param name="ForkSeq">The seq at which the chains first differ.</param>
    /// <param name="HeldBranch">The accepted chain's envelope hashes from <paramref name="ForkSeq"/> on.</param>
    /// <param name="PushedBranch">The pushed chain's envelope hashes from <paramref name="ForkSeq"/> on.</param>
    public sealed record Fork(long ForkSeq, IReadOnlyList<string> HeldBranch, IReadOnlyList<string> PushedBranch) : AccountKeyPushResult
    {
        /// <inheritdoc />
        public override bool Accepted => false;
    }

    /// <summary>The pushed branch carries a <c>settle</c> naming the fork and the held entry there, signed by a recovery
    /// passkey both branches listed before the fork. The only lawful rewind: the domain replaces its accepted chain.</summary>
    /// <param name="State">The pushed chain's state at its head.</param>
    /// <param name="ForkSeq">The seq at which the chains first differ.</param>
    /// <param name="DiscardedBranch">The accepted chain's envelope hashes from <paramref name="ForkSeq"/> on, now discarded.</param>
    public sealed record Settled(AccountKeyState State, long ForkSeq, IReadOnlyList<string> DiscardedBranch) : AccountKeyPushResult
    {
        /// <inheritdoc />
        public override bool Accepted => true;
    }
}

/// <summary>
/// Judges a chain pushed to a domain against the chain the domain already accepted (D4, threeheadz-tracker#45;
/// bam.protocol#252). The pushed chain must verify from genesis on its own. Then, by where the two first differ:
/// <list type="bullet">
/// <item>nowhere: <see cref="AccountKeyPushResult.AlreadyHeld"/>, <see cref="AccountKeyPushResult.Extended"/> or
/// <see cref="AccountKeyPushResult.Behind"/> by length;</item>
/// <item>at seq f: <see cref="AccountKeyPushResult.ConflictBelowHead"/> when the pushed entry at f was signed by a device
/// key the accepted chain removed; else <see cref="AccountKeyPushResult.Settled"/> when a later pushed entry is a
/// <c>settle</c> naming f and the held entry's hash, signed by a recovery passkey listed before f and still listed in the
/// accepted chain; else <see cref="AccountKeyPushResult.Fork"/>.</item>
/// </list>
/// The settling passkey has to come from the shared prefix so the holder of a stolen device key can't add their own
/// recovery on their branch and settle in its favour. Delays (bam.protocol#253) will add the receipt times this judges
/// pending entries by; until then a passkey <c>add-device</c> is refused by the verifier anyway.
/// </summary>
public sealed class AccountKeyChainPush
{
    private readonly AccountKeyChainVerifier _verifier;

    /// <summary>A judge that verifies chains with this verifier: its level, limits and relying parties.</summary>
    /// <param name="verifier">The domain's verifier.</param>
    public AccountKeyChainPush(AccountKeyChainVerifier verifier)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        _verifier = verifier;
    }

    /// <summary>Judges <paramref name="pushed"/> against <paramref name="accepted"/>.</summary>
    /// <param name="accepted">The chain the domain accepted; empty when it holds none for the account.</param>
    /// <param name="pushed">The chain pushed to it.</param>
    /// <returns>The typed outcome.</returns>
    /// <exception cref="ArgumentException"><paramref name="accepted"/> is non-empty and doesn't verify: the domain's own record
    /// is broken, which no push can judge against.</exception>
    public AccountKeyPushResult Judge(AccountKeyChain accepted, AccountKeyChain pushed)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentNullException.ThrowIfNull(pushed);
        AccountKeyVerification pushedResult = _verifier.Verify(pushed);
        if (pushedResult is AccountKeyVerification.Refused refused)
        {
            return new AccountKeyPushResult.Refused(refused.Code, refused.Seq, refused.Message);
        }

        AccountKeyState pushedState = ((AccountKeyVerification.Verified)pushedResult).State;
        if (accepted.Envelopes.Count == 0)
        {
            return new AccountKeyPushResult.Extended(pushedState, 0);
        }

        if (_verifier.Verify(accepted) is not AccountKeyVerification.Verified acceptedResult)
        {
            throw new ArgumentException("The accepted chain doesn't verify.", nameof(accepted));
        }

        AccountKeyState acceptedState = acceptedResult.State;
        long heldCount = acceptedState.HeadSeq + 1;
        long pushedCount = pushedState.HeadSeq + 1;
        long shared = Math.Min(heldCount, pushedCount);
        long forkSeq = -1;
        for (long seq = 0; seq < shared; seq++)
        {
            if (acceptedState.HashAt(seq) != pushedState.HashAt(seq))
            {
                forkSeq = seq;
                break;
            }
        }

        if (forkSeq < 0)
        {
            return pushedCount == heldCount
                ? new AccountKeyPushResult.AlreadyHeld()
                : pushedCount > heldCount
                    ? new AccountKeyPushResult.Extended(pushedState, heldCount)
                    : new AccountKeyPushResult.Behind();
        }

        AccountKeyEntry forkEntry = Entry(pushed.Envelopes[(int)forkSeq]);
        if (!forkEntry.Signer.IsPasskey && acceptedState.KeyStatusAt(forkEntry.Signer.DeviceFingerprint!).Kind == AccountKeyStatusKind.Removed)
        {
            return new AccountKeyPushResult.ConflictBelowHead(forkSeq, pushedState.HashAt(forkSeq)!, forkEntry.Signer.DeviceFingerprint!);
        }

        IReadOnlyList<string> heldBranch = Branch(acceptedState, forkSeq);
        return SettledBy(pushed, acceptedState, forkSeq)
            ? new AccountKeyPushResult.Settled(pushedState, forkSeq, heldBranch)
            : new AccountKeyPushResult.Fork(forkSeq, heldBranch, Branch(pushedState, forkSeq));
    }

    private bool SettledBy(AccountKeyChain pushed, AccountKeyState acceptedState, long forkSeq)
    {
        string discarded = acceptedState.HashAt(forkSeq)!;
        for (int seq = (int)forkSeq + 1; seq < pushed.Envelopes.Count; seq++)
        {
            AccountKeyEntry entry = Entry(pushed.Envelopes[seq]);
            if (entry.Operation is not SettleOperation settle || settle.ForkSeq != forkSeq || settle.DiscardedHash != discarded)
            {
                continue;
            }

            // The pushed chain verified, so a listed recovery with this credential id signed the settle. It counts only if
            // that listing dates from before the fork and the accepted chain still holds the same listing.
            AccountKeyState atSettle = ((AccountKeyVerification.Verified)_verifier.Verify(new AccountKeyChain(pushed.Envelopes.Take(seq)))).State;
            AccountRecoveryRecord[] signers = atSettle.Recoveries.Where(recovery => recovery.CredentialId.AsSpan().SequenceEqual(entry.Signer.CredentialId)).ToArray();
            if (signers.Length == 1
                && signers[0].AddedSeq < forkSeq
                && acceptedState.Recoveries.Any(recovery => recovery.RpTag == signers[0].RpTag
                    && recovery.AddedSeq == signers[0].AddedSeq
                    && recovery.CredentialId.AsSpan().SequenceEqual(signers[0].CredentialId)
                    && recovery.CoseKey.AsSpan().SequenceEqual(signers[0].CoseKey)))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> Branch(AccountKeyState state, long forkSeq)
    {
        List<string> hashes = new List<string>();
        for (long seq = forkSeq; seq <= state.HeadSeq; seq++)
        {
            hashes.Add(state.HashAt(seq)!);
        }

        return hashes;
    }

    // Only called on envelopes of a chain that verified, so both decodes succeed.
    private static AccountKeyEntry Entry(byte[] envelope) => AccountKeyEntryCodec.Decode(AccountKeyEnvelopeCodec.Decode(envelope).Value!.Payload).Value!;
}
