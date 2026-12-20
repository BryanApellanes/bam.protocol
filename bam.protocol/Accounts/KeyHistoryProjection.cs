namespace Bam.Protocol.Accounts;

/// <summary>
/// Turns a verified chain and the state it folded to into a <see cref="KeyHistoryDocument"/> (bam.protocol#124). The
/// repository projects what it serves with it, and a reader projects what it re-verified with it to check the
/// document it was sent (<see cref="Agrees"/>). Keys come in the order the chain listed them: by the seq of the entry
/// that listed them, each device key before its request key.
/// </summary>
public sealed class KeyHistoryProjection
{
    /// <summary>Projects a verified chain.</summary>
    /// <param name="chain">The chain that verified.</param>
    /// <param name="state">The state <see cref="AccountKeyChainVerifier"/> folded <paramref name="chain"/> to.</param>
    /// <returns>The document, at the level genesis names.</returns>
    /// <exception cref="ArgumentException"><paramref name="state"/> isn't the state of <paramref name="chain"/>: its head
    /// seq or head hash differs.</exception>
    public KeyHistoryDocument Project(AccountKeyChain chain, AccountKeyState state)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(state);
        if (chain.Envelopes.Count != state.HeadSeq + 1 || AccountKeyEnvelopeCodec.Hash(chain.Envelopes[^1]) != state.HeadHash)
        {
            throw new ArgumentException("The state isn't the state of this chain: its head differs.", nameof(state));
        }

        List<KeyHistoryLine> keys = new List<KeyHistoryLine>();
        for (long seq = 0; seq <= state.HeadSeq; seq++)
        {
            AccountDeviceKey? device = state.DeviceListedAt(seq);
            if (device is null)
            {
                continue;
            }

            keys.Add(Line(state, device.DeviceFingerprint, device, seq));
            keys.Add(Line(state, device.RequestFingerprint, device, seq));
        }

        return new KeyHistoryDocument(state.Level, state.AccountId, state.HeadSeq, state.HeadHash, chain.Envelopes.ToArray(), keys);
    }

    /// <summary>
    /// Whether a document says what its own envelopes verify to: the same level, account, head and key lines as
    /// <paramref name="projected"/>, the projection of those envelopes. The envelopes themselves aren't compared:
    /// <paramref name="projected"/> is made from them.
    /// </summary>
    /// <param name="claimed">The document as it was sent.</param>
    /// <param name="projected">The projection of its envelopes after they verified.</param>
    /// <returns>True when every field but the envelopes matches.</returns>
    public static bool Agrees(KeyHistoryDocument claimed, KeyHistoryDocument projected)
    {
        ArgumentNullException.ThrowIfNull(claimed);
        ArgumentNullException.ThrowIfNull(projected);
        return claimed.Level == projected.Level
            && claimed.AccountId == projected.AccountId
            && claimed.HeadSeq == projected.HeadSeq
            && claimed.HeadHash == projected.HeadHash
            && claimed.Keys.SequenceEqual(projected.Keys);
    }

    private static KeyHistoryLine Line(AccountKeyState state, string fingerprint, AccountDeviceKey device, long seq)
    {
        AccountKeyStatus status = state.KeyStatusAt(fingerprint);
        KeyHistoryRemoval? removal = status.Kind == AccountKeyStatusKind.Removed && status.Reason is AccountKeyRemovalReason reason && status.RemovedSeq is long removedSeq
            ? new KeyHistoryRemoval(reason, removedSeq, status.CompromisedSince)
            : null;
        return new KeyHistoryLine(fingerprint, status.Role, device.Name, device.Protection, seq, removal);
    }
}
