using Bam.Protocol.Data.Profile;

namespace Bam.Protocol.Data;

/// <summary>
/// Active key sets whose handles differ only by case (bam.protocol#169), found by <see cref="IPublicKeySetAudit.FindCaseVariants"/>.
/// </summary>
/// <param name="FoldedHandle">The handles' shared lower-case (invariant) form.</param>
/// <param name="KeySets">The active rows, ordered by handle (ordinal), then <c>Created</c>.</param>
public sealed record PublicKeySetCaseVariantGroup(string FoldedHandle, IReadOnlyList<PublicKeySetData> KeySets);
