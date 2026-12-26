using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>
/// One account's published key history at one level (bam.protocol#124, spec/key-history.md): the chain's raw
/// envelopes, genesis first, and a projection of every key the chain ever listed. A reader re-verifies
/// <see cref="Envelopes"/> from genesis and never trusts <see cref="Keys"/>, which is for display; a reader refuses a
/// document whose <see cref="Keys"/> or head disagree with what its envelopes verify to
/// (<see cref="KeyHistoryProjection.Agrees"/>).
/// </summary>
/// <param name="Level">The level the repository serving it is for; genesis must name the same level.</param>
/// <param name="AccountId">The account id: the genesis device key's fingerprint.</param>
/// <param name="HeadSeq">The seq of the last entry.</param>
/// <param name="HeadHash">The hash of the last entry's envelope, lowercase hex.</param>
/// <param name="Envelopes">Every encoded envelope, genesis first.</param>
/// <param name="Keys">Each device key and request key the chain ever listed, in the order it listed them.</param>
public sealed record KeyHistoryDocument(ProcessModes Level, string AccountId, long HeadSeq, string HeadHash, IReadOnlyList<byte[]> Envelopes, IReadOnlyList<KeyHistoryLine> Keys);

/// <summary>One key's public status at the head, projected from <see cref="AccountKeyStatus"/>.</summary>
/// <param name="Fingerprint">The key's fingerprint, lowercase hex.</param>
/// <param name="Role">Device key or request key.</param>
/// <param name="Name">The device's name as the chain wrote it (a neutral label such as "Phone 1"; threeheadz-tracker#62 Q17).</param>
/// <param name="Protection">The protection the device's store reported.</param>
/// <param name="AddedSeq">The seq of the <c>genesis</c> or <c>add-device</c> entry that listed it.</param>
/// <param name="Removal">How it was removed, or null while it is current.</param>
public sealed record KeyHistoryLine(string Fingerprint, AccountKeyRole Role, string Name, DeviceKeyProtection Protection, long AddedSeq, KeyHistoryRemoval? Removal);

/// <summary>
/// How a key left the account, as the head says: <c>retired</c>, or <c>compromised</c> since a time. A
/// <c>mark-compromised</c> narrows a retired key to compromised and leaves <see cref="RemovedSeq"/> alone.
/// </summary>
/// <param name="Reason">Retired or compromised.</param>
/// <param name="RemovedSeq">The seq of the entry that removed it.</param>
/// <param name="CompromisedSince">For a compromised key, the Unix time in seconds since which it may have been in someone
/// else's hands; null for a retired key.</param>
public sealed record KeyHistoryRemoval(AccountKeyRemovalReason Reason, long RemovedSeq, long? CompromisedSince);
