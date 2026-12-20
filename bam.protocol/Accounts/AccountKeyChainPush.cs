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
/// <item>at seq f, in this order: <see cref="AccountKeyPushResult.Fork"/> when the accepted chain already settles f against
/// the pushed branch (the first settle wins); <see cref="AccountKeyPushResult.Settled"/> when the pushed chain's first
/// <c>settle</c> naming f and the held entry's hash is signed by a recovery passkey listed before f and still listed in the
/// accepted chain; <see cref="AccountKeyPushResult.ConflictBelowHead"/> when the pushed entry at f was signed by a device
/// key the accepted chain removed; else <see cref="AccountKeyPushResult.Fork"/>.</item>
/// </list>
/// Listed before f is what stops the holder of a stolen device key adding their own recovery on their branch, or removing
/// and re-adding the owner's, and settling in its favour. Still listed in the accepted chain honours a removal made on that
/// branch after the fork. Delays (bam.protocol#253) will add the receipt times this judges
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

        IReadOnlyList<string> heldBranch = Branch(acceptedState, forkSeq);
        IReadOnlyList<string> pushedBranch = Branch(pushedState, forkSeq);

        // The first settle wins: once the accepted chain carries a settle that discards the pushed branch, no settle on the
        // pushed branch rewinds it.
        if (SettledBy(accepted, pushedState, forkSeq))
        {
            return new AccountKeyPushResult.Fork(forkSeq, heldBranch, pushedBranch);
        }

        // A settle is checked before ConflictBelowHead: the settling passkey was listed before the fork, which a thief holding
        // a removed device doesn't hold, and a removal at the fork can't be told from a concurrent offline write.
        if (SettledBy(pushed, acceptedState, forkSeq))
        {
            return new AccountKeyPushResult.Settled(pushedState, forkSeq, heldBranch);
        }

        AccountKeyEntry forkEntry = Entry(pushed.Envelopes[(int)forkSeq]);
        if (!forkEntry.Signer.IsPasskey && acceptedState.KeyStatusAt(forkEntry.Signer.DeviceFingerprint!).Kind == AccountKeyStatusKind.Removed)
        {
            return new AccountKeyPushResult.ConflictBelowHead(forkSeq, pushedState.HashAt(forkSeq)!, forkEntry.Signer.DeviceFingerprint!);
        }

        return new AccountKeyPushResult.Fork(forkSeq, heldBranch, pushedBranch);
    }

    /// <summary>
    /// Whether <paramref name="carrier"/>, a chain that verified, settles the fork at <paramref name="forkSeq"/> against
    /// <paramref name="other"/>. Only the carrier's first settle that names the fork and the other branch's entry there is
    /// looked at, so a push costs at most one more verify of a prefix however many settles it carries.
    /// </summary>
    private bool SettledBy(AccountKeyChain carrier, AccountKeyState other, long forkSeq)
    {
        string discarded = other.HashAt(forkSeq)!;
        for (int seq = (int)forkSeq + 1; seq < carrier.Envelopes.Count; seq++)
        {
            AccountKeyEntry entry = Entry(carrier.Envelopes[seq]);
            if (entry.Operation is not SettleOperation settle || settle.ForkSeq != forkSeq || settle.DiscardedHash != discarded)
            {
                continue;
            }

            // The carrier verified, so a listed recovery with this credential id signed the settle. It counts only if that
            // listing dates from before the fork, which is what keeps out a passkey added on the carrier's own branch, and
            // the other branch still holds the same listing, which honours a removal made on that branch.
            AccountKeyState atSettle = ((AccountKeyVerification.Verified)_verifier.Verify(new AccountKeyChain(carrier.Envelopes.Take(seq)))).State;
            AccountRecoveryRecord[] signers = atSettle.Recoveries.Where(recovery => recovery.CredentialId.AsSpan().SequenceEqual(entry.Signer.CredentialId)).ToArray();
            return signers.Length == 1
                && signers[0].AddedSeq < forkSeq
                && other.Recoveries.Any(recovery => recovery.RpTag == signers[0].RpTag
                    && recovery.AddedSeq == signers[0].AddedSeq
                    && recovery.CredentialId.AsSpan().SequenceEqual(signers[0].CredentialId)
                    && recovery.CoseKey.AsSpan().SequenceEqual(signers[0].CoseKey));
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
