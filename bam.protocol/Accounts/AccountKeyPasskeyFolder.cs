namespace Bam.Protocol.Accounts;

/// <summary>
/// Applies an entry a recovery passkey signed (spec/account-key-chain.md, "Passkey-signed entries"). The verifier has
/// already checked the assertion with <see cref="AccountKeyPasskeyCheck"/>; the folder checks only what a passkey may do:
/// <list type="bullet">
/// <item><c>remove-device</c> names a current device key, else <see cref="AccountKeyRefusal.UnknownKey"/>, that isn't the
/// last one, else <see cref="AccountKeyRefusal.PasskeyCannotRemoveLastDevice"/>, and takes effect at once. D8 doesn't
/// apply: a passkey isn't a Software key;</item>
/// <item><c>mark-compromised</c> follows the device-key rules without D8: it names a removed device key and may only
/// tighten the removal;</item>
/// <item><c>settle</c> names a fork before its own seq and discards an entry other than the chain's own at that seq, else
/// <see cref="AccountKeyRefusal.BadSettle"/>. It changes no keys: <see cref="AccountKeyChainPush"/> reads it when a pushed
/// chain forks from the accepted one (D4, bam.protocol#252);</item>
/// <item><c>add-device</c> and <c>reset-devices</c> are delayed entries, refused as <see cref="AccountKeyRefusal.NotYetSupported"/>
/// until part C's delays land (bam.protocol#253);</item>
/// <item>anything else (<c>genesis</c>, <c>add-recovery</c>, <c>remove-recovery</c>, <c>link</c>, <c>unlink</c>) is refused as
/// <see cref="AccountKeyRefusal.PasskeyCannotSign"/>.</item>
/// </list>
/// </summary>
public static class AccountKeyPasskeyFolder
{
    /// <summary>Applies a passkey-signed entry.</summary>
    /// <param name="state">The state before the entry; changed only when the entry is applied.</param>
    /// <param name="entry">The entry.</param>
    /// <param name="recovery">The recovery passkey that signed it. No C1 rule reads it yet; it stays for C2 (bam.protocol#253),
    /// whose delays depend on which recovery signed.</param>
    /// <returns>Null when the entry was applied, or the rule it breaks (and the state is unchanged).</returns>
    public static AccountKeyRuleBreak? Apply(AccountKeyState state, AccountKeyEntry entry, AccountRecoveryRecord recovery)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(recovery);
        switch (entry.Operation)
        {
            case RemoveDeviceOperation remove:
                if (!state.Devices.ContainsKey(remove.Fingerprint))
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.UnknownKey, "remove-device names a key that isn't a current device key.");
                }

                if (state.Devices.Count == 1)
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.PasskeyCannotRemoveLastDevice, "A recovery passkey can't remove the last current device key.");
                }

                state.RemoveDevice(remove.Fingerprint, remove.Reason, remove.CompromisedSince, entry.Seq);
                return null;
            case MarkCompromisedOperation mark:
                return AccountKeyFolder.MarkCompromisedBy(state, mark);
            case SettleOperation settle:
                if (settle.ForkSeq >= entry.Seq)
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.BadSettle, "settle names a fork at or after its own seq.");
                }

                return state.HashAt(settle.ForkSeq) == settle.DiscardedHash
                    ? new AccountKeyRuleBreak(AccountKeyRefusal.BadSettle, "settle discards the chain's own entry at the fork.")
                    : null;
            case AddDeviceOperation:
            case ResetDevicesOperation:
                return new AccountKeyRuleBreak(AccountKeyRefusal.NotYetSupported, $"A passkey-signed {AccountKeyEntryCodec.OpName(entry.Operation.Op)} is delayed, and part C's delay rules aren't here yet (bam.protocol#253).");
            default:
                return new AccountKeyRuleBreak(AccountKeyRefusal.PasskeyCannotSign, $"A recovery passkey can't sign {AccountKeyEntryCodec.OpName(entry.Operation.Op)}.");
        }
    }
}
