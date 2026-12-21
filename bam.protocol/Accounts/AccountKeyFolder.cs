using Bam.Encryption;
using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>A rule an entry breaks, for <see cref="AccountKeyVerification.Refused"/>.</summary>
/// <param name="Code">Which rule.</param>
/// <param name="Message">Why, for people.</param>
public sealed record AccountKeyRuleBreak(AccountKeyRefusal Code, string Message);

/// <summary>
/// Applies one entry to an <see cref="AccountKeyState"/>: the rules of each operation (spec/account-key-chain.md,
/// Operations). The verifier has already checked the entry's structure, its place in the chain, its signer and its
/// signature; the folder checks only what the operation may do given the state, then does it.
/// </summary>
public static class AccountKeyFolder
{
    /// <summary>
    /// Applies a device-signed entry.
    /// </summary>
    /// <param name="state">The state before the entry; changed only when the entry is applied.</param>
    /// <param name="entry">The entry.</param>
    /// <param name="signer">The current device key that signed it; for genesis, the key it lists.</param>
    /// <returns>Null when the entry was applied, or the rule it breaks (and the state is unchanged).</returns>
    public static AccountKeyRuleBreak? Apply(AccountKeyState state, AccountKeyEntry entry, AccountDeviceKey signer)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(signer);
        switch (entry.Operation)
        {
            case GenesisOperation genesis:
                state.AddDevice(genesis.Device, entry.Seq);
                return null;
            case AddDeviceOperation add:
                return AddDevice(state, add.Device, signer, entry.Seq);
            case RemoveDeviceOperation remove:
                if (!state.Devices.ContainsKey(remove.Fingerprint))
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.UnknownKey, "remove-device names a key that isn't a current device key.");
                }

                if (SoftwareKeyReachesPast(state, signer, remove.Fingerprint))
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.SoftwareKeyCannotRemoveHardware, "A Software device key may remove only Software keys (D8).");
                }

                state.RemoveDevice(remove.Fingerprint, remove.Reason, remove.CompromisedSince, entry.Seq);
                return null;
            case MarkCompromisedOperation mark:
                return MarkCompromised(state, mark, signer);
            case AddRecoveryOperation addRecovery:
                if (signer.Protection == DeviceKeyProtection.Software)
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.SoftwareKeyCannotChangeRecovery, "A Software device key can't sign add-recovery.");
                }

                if (!AccountKeyPasskeyCheck.IsSupportedRecoveryKey(addRecovery.CoseKey))
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.UnsupportedRecoveryKey, "A recovery passkey's key must be ES256 on P-256.");
                }

                if (state.HasRecovery(addRecovery.RpTag, addRecovery.CredentialId))
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.RecoveryAlreadyListed, "add-recovery lists a passkey already listed.");
                }

                state.AddRecovery(new AccountRecoveryRecord(addRecovery.RpTag, addRecovery.CredentialId, addRecovery.CoseKey, entry.Seq));
                return null;
            case RemoveRecoveryOperation removeRecovery:
                if (signer.Protection == DeviceKeyProtection.Software)
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.SoftwareKeyCannotChangeRecovery, "A Software device key can't sign remove-recovery.");
                }

                if (!state.HasRecovery(removeRecovery.RpTag, removeRecovery.CredentialId))
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.UnknownRecovery, "remove-recovery names a passkey that isn't listed.");
                }

                state.RemoveRecovery(removeRecovery.RpTag, removeRecovery.CredentialId);
                return null;
            case LinkOperation link:
                if (state.Links.ContainsKey(link.DomainTag))
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.DomainAlreadyLinked, "link names a domain already linked.");
                }

                state.Link(new AccountLinkRecord(link.DomainTag, link.HandleTag, link.Nonce, entry.Seq));
                return null;
            case UnlinkOperation unlink:
                if (!state.Links.ContainsKey(unlink.DomainTag))
                {
                    return new AccountKeyRuleBreak(AccountKeyRefusal.DomainNotLinked, "unlink names a domain that isn't linked.");
                }

                state.Unlink(unlink.DomainTag);
                return null;
            case SettleOperation:
                return new AccountKeyRuleBreak(AccountKeyRefusal.BadSettle, "Only a recovery passkey settles a fork (D4).");
            default:
                return new AccountKeyRuleBreak(AccountKeyRefusal.NotYetSupported, $"{AccountKeyEntryCodec.OpName(entry.Operation.Op)} is checked by part C's delay rules, which aren't here yet (bam.protocol#253).");
        }
    }

    private static AccountKeyRuleBreak? AddDevice(AccountKeyState state, AccountDeviceKey device, AccountDeviceKey signer, long seq)
    {
        if (signer.Protection == DeviceKeyProtection.Software)
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.SoftwareKeyCannotAddDevice, "A Software device key can't sign add-device (D8).");
        }

        if (state.IsKnownKey(device.DeviceFingerprint) || state.IsKnownKey(device.RequestFingerprint))
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.KeyAlreadyListed, "add-device lists a key the chain already listed; a removed key never comes back.");
        }

        state.AddDevice(device, seq);
        return null;
    }

    /// <summary>
    /// Whether a Software signer is reaching for a key whose device isn't Software (D8, as extended by the owner on
    /// 2026-12-03): a stolen Software key, a browser profile say, can't directly remove a Hardware or StrongBox key,
    /// or mark one compromised. It runs after the target is found and before mark-compromised's tightening check.
    /// Recovery passkeys have a stricter rule: a Software key can't add or remove one at all
    /// (<see cref="AccountKeyRefusal.SoftwareKeyCannotChangeRecovery"/>, the owner's ruling on bam.protocol#103).
    /// </summary>
    private static bool SoftwareKeyReachesPast(AccountKeyState state, AccountDeviceKey signer, string targetFingerprint)
        => signer.Protection == DeviceKeyProtection.Software && state.ProtectionOf(targetFingerprint) != DeviceKeyProtection.Software;

    private static AccountKeyRuleBreak? MarkCompromised(AccountKeyState state, MarkCompromisedOperation mark, AccountDeviceKey signer)
    {
        AccountKeyStatus status = state.StatusOf(mark.Fingerprint);
        if (status.Kind != AccountKeyStatusKind.Removed || status.Role != AccountKeyRole.Device)
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.UnknownKey, "mark-compromised names a key that isn't a removed device key.");
        }

        if (SoftwareKeyReachesPast(state, signer, mark.Fingerprint))
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.SoftwareKeyCannotRemoveHardware, "A Software device key may mark only Software keys compromised (D8).");
        }

        return Tighten(state, mark, status);
    }

    /// <summary>
    /// The part of <c>mark-compromised</c> every signer shares: it names a removed device key, else
    /// <see cref="AccountKeyRefusal.UnknownKey"/>, and may only tighten the removal, else <see cref="AccountKeyRefusal.WouldLoosenRemoval"/>.
    /// </summary>
    internal static AccountKeyRuleBreak? MarkCompromisedBy(AccountKeyState state, MarkCompromisedOperation mark)
    {
        AccountKeyStatus status = state.StatusOf(mark.Fingerprint);
        if (status.Kind != AccountKeyStatusKind.Removed || status.Role != AccountKeyRole.Device)
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.UnknownKey, "mark-compromised names a key that isn't a removed device key.");
        }

        return Tighten(state, mark, status);
    }

    private static AccountKeyRuleBreak? Tighten(AccountKeyState state, MarkCompromisedOperation mark, AccountKeyStatus status)
    {
        if (status.Reason == AccountKeyRemovalReason.Compromised && mark.Since >= status.CompromisedSince)
        {
            return new AccountKeyRuleBreak(AccountKeyRefusal.WouldLoosenRemoval, $"The key is already compromised since {status.CompromisedSince}; mark-compromised can only move that earlier.");
        }

        state.MarkCompromised(mark.Fingerprint, mark.Since);
        return null;
    }
}
