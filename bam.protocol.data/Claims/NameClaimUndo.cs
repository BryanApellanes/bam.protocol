namespace Bam.Protocol.Claims;

/// <summary>
/// The onboarding undo that holds a name, as recorded on the held row (bam.protocol#356).
/// </summary>
/// <param name="UndoId">The undo that holds the name, as given to <see cref="INameClaims.HoldAsync"/>.</param>
/// <param name="Stage">How far that undo has got.</param>
/// <param name="HeldUtc">When the name was held, in UTC: set by <see cref="INameClaims.HoldAsync"/> and left alone by
/// its repeats and by the later stages, unlike <see cref="NameClaim.UpdatedUtc"/>.</param>
public sealed record NameClaimUndo(string UndoId, NameUndoStage Stage, DateTime HeldUtc);
