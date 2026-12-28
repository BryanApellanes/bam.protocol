namespace Bam.Protocol.Claims;

/// <summary>
/// The one row for a name in the claim store (bam.protocol#356). Organizations and brands share the store, and the row
/// is the only proof of who owns the name.
/// </summary>
/// <param name="Name">The name; lowercase only, since input with capitals is refused rather than folded.</param>
/// <param name="Kind">What the name names.</param>
/// <param name="TenantId">The owning tenant's opaque id: a lowercase ULID (26 characters, well-formed by
/// <see cref="TenantIds.IsValid"/> and made by <see cref="TenantIds.New"/>) that never changes and is never given to a
/// new holder. An organization's brands are claimed with the organization's TenantId. A new holder
/// of the name, including the same customer reclaiming a held name, gets a new one.</param>
/// <param name="OrderKey">The order that claimed (or reclaimed) the name.</param>
/// <param name="State">Where the claim is in its life.</param>
/// <param name="Marks">The live marks on the claim, in the order they were written: at most one each of
/// <see cref="NameMark.Published"/> and <see cref="NameMark.Billed"/>, and one <see cref="NameMark.Member"/> per
/// acceptance.</param>
/// <param name="Undo">The onboarding undo that holds the name, and its stage; set while <paramref name="State"/> is
/// <see cref="NameClaimState.Held"/>, null otherwise.</param>
/// <param name="UpdatedUtc">When the row last changed, in UTC.</param>
public sealed record NameClaim(
    string Name,
    NameKind Kind,
    string TenantId,
    string OrderKey,
    NameClaimState State,
    IReadOnlyList<NameMarkEntry> Marks,
    NameClaimUndo? Undo,
    DateTime UpdatedUtc);
