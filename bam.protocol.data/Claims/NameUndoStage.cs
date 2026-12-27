namespace Bam.Protocol.Claims;

/// <summary>
/// How far the onboarding undo that holds a name has got. The store keeps it on the held row, so it can refuse an
/// unhold once the undo has removed anything, and a reclaim or release while the undo is unfinished (bam.protocol#356).
/// </summary>
public enum NameUndoStage
{
    /// <summary><see cref="INameClaims.HoldAsync"/> applied; the undo hasn't removed anything yet, so it may still be
    /// abandoned with <see cref="INameClaims.UnholdAsync"/>.</summary>
    Holding,

    /// <summary><see cref="INameClaims.BeginUndoRemovalAsync"/> applied before the undo's first ledgered removal; the
    /// name can no longer be unheld, and the undo is unfinished.</summary>
    Removing,

    /// <summary><see cref="INameClaims.FinishUndoAsync"/> applied; the name stays held, and may now be reclaimed for
    /// the order it corrects or released.</summary>
    Finished,
}
