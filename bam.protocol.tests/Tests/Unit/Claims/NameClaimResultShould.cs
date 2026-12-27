using Bam.Protocol.Claims;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Claims;

[UnitTestMenu("NameClaimResult Should", Selector = "nameclaims")]
public class NameClaimResultShould : UnitTestMenuContainer
{
    private static readonly DateTime Marked = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime HeldAt = new DateTime(2026, 12, 27, 9, 30, 0, DateTimeKind.Utc);

    [UnitTest]
    public void CarryTheRowAfterTheChangeWhenApplied()
    {
        When.A<NameClaimResultShould>("builds a claimed row with a published and a member mark, wraps it in Applied and pattern-matches it (bam.protocol#356)", () => this, _ =>
        {
            NameMarkEntry published = new NameMarkEntry(NameMark.Published, "identity", null, Marked);
            NameMarkEntry member = new NameMarkEntry(NameMark.Member, "identity", "acc-1", Marked);
            NameClaim claim = new NameClaim("contoso", NameKind.Organization, "01jfz7y0c8k6n2q3r4s5t6v7w8", "order-1", NameClaimState.Claimed, new[] { published, member }, null, Marked);
            NameClaimResult result = new NameClaimResult.Applied(claim);
            NameClaim? matched = result is NameClaimResult.Applied applied ? applied.Claim : null;
            bool matchedRefused = result is NameClaimResult.Refused;
            return new AppliedOutcome(result.IsApplied, matched, matchedRefused, claim);
        })
        .TheTest
        .ShouldPass<AppliedOutcome>((because, outcome) =>
        {
            because.ItsTrue("Applied reports it applied", outcome.IsApplied);
            because.ItsTrue("pattern matching Applied gives back the row after the change", ReferenceEquals(outcome.Matched, outcome.Expected));
            because.ItsTrue("an Applied result isn't Refused", !outcome.MatchedRefused);
            because.ItsTrue("the row keeps its name, kind and state", outcome.Expected.Name == "contoso" && outcome.Expected.Kind == NameKind.Organization && outcome.Expected.State == NameClaimState.Claimed);
            because.ItsTrue("the member mark carries its acceptance id and the published mark none", outcome.Expected.Marks[1].AcceptanceId == "acc-1" && outcome.Expected.Marks[0].AcceptanceId == null);
            because.ItsTrue("a claimed row has no undo", outcome.Expected.Undo == null);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void CarryTheReasonAndTheCurrentRowWhenRefused()
    {
        When.A<NameClaimResultShould>("refuses an unhold on a brand name whose undo has begun removing, and an unreachable identity service with no row, and pattern-matches both (bam.protocol#356)", () => this, _ =>
        {
            NameClaim held = new NameClaim("fabrikam", NameKind.Brand, "01jfz7y0c8k6n2q3r4s5t6v7w9", "order-2", NameClaimState.Held, Array.Empty<NameMarkEntry>(), new NameClaimUndo("undo-7", NameUndoStage.Removing, HeldAt), Marked);
            NameClaimResult withRow = new NameClaimResult.Refused(NameClaimRefusal.UndoRemovalStarted, held);
            NameClaimResult unreachable = new NameClaimResult.Refused(NameClaimRefusal.Unreachable, null);
            NameClaimRefusal? reason = withRow is NameClaimResult.Refused refused ? refused.Reason : null;
            NameClaim? current = withRow is NameClaimResult.Refused refusedAgain ? refusedAgain.Current : null;
            NameClaimRefusal? unreachableReason = unreachable is NameClaimResult.Refused down ? down.Reason : null;
            bool unreachableHasRow = unreachable is NameClaimResult.Refused { Current: not null };
            return new RefusedOutcome(withRow.IsApplied, reason, current, held, unreachableReason, unreachableHasRow, withRow is NameClaimResult.Applied);
        })
        .TheTest
        .ShouldPass<RefusedOutcome>((because, outcome) =>
        {
            because.ItsTrue("Refused reports it didn't apply", !outcome.IsApplied);
            because.ItsTrue($"the refusal gives its reason ({outcome.Reason})", outcome.Reason == NameClaimRefusal.UndoRemovalStarted);
            because.ItsTrue("the refusal gives the current row", ReferenceEquals(outcome.Current, outcome.Expected));
            because.ItsTrue("the held row records its undo and the undo's stage", outcome.Expected.Undo is { UndoId: "undo-7", Stage: NameUndoStage.Removing });
            because.ItsTrue("the undo keeps when the name was held, apart from when the row last changed", outcome.Expected.Undo?.HeldUtc == HeldAt && outcome.Expected.UpdatedUtc == Marked);
            because.ItsTrue($"an unreachable identity service is a refusal, not an exception ({outcome.UnreachableReason})", outcome.UnreachableReason == NameClaimRefusal.Unreachable);
            because.ItsTrue("a refusal with no row carries none", !outcome.UnreachableHasRow);
            because.ItsTrue("a Refused result isn't Applied", !outcome.MatchedApplied);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void TellARowNoRowAndNoAnswerApartForTheOwner()
    {
        When.A<NameClaimResultShould>("builds Found, NoClaim and Refused owner results and pattern-matches each (bam.protocol#356)", () => this, _ =>
        {
            NameClaim claim = new NameClaim("contoso", NameKind.Organization, "01jfz7y0c8k6n2q3r4s5t6v7w8", "order-1", NameClaimState.Claimed, Array.Empty<NameMarkEntry>(), null, Marked);
            NameOwnerResult found = new NameOwnerResult.Found(claim);
            NameOwnerResult noClaim = new NameOwnerResult.NoClaim();
            NameOwnerResult unreachable = new NameOwnerResult.Refused(NameClaimRefusal.Unreachable);
            NameOwnerResult notAllowed = new NameOwnerResult.Refused(NameClaimRefusal.CallerNotAllowed);
            NameClaim? foundClaim = found is NameOwnerResult.Found row ? row.Claim : null;
            NameClaimRefusal? unreachableReason = unreachable is NameOwnerResult.Refused down ? down.Reason : null;
            NameClaimRefusal? notAllowedReason = notAllowed is NameOwnerResult.Refused refused ? refused.Reason : null;
            return new OwnerOutcome(found.IsFound, foundClaim, claim, noClaim.IsFound, noClaim is NameOwnerResult.NoClaim, unreachable.IsFound, unreachableReason, notAllowedReason, unreachable is NameOwnerResult.NoClaim);
        })
        .TheTest
        .ShouldPass<OwnerOutcome>((because, outcome) =>
        {
            because.ItsTrue("Found reports a row and gives it back", outcome.FoundIsFound && ReferenceEquals(outcome.FoundClaim, outcome.Expected));
            because.ItsTrue("NoClaim reports no row and matches as NoClaim", !outcome.NoClaimIsFound && outcome.NoClaimMatches);
            because.ItsTrue($"an unreachable identity service is a refusal, not a missing row ({outcome.UnreachableReason})", !outcome.UnreachableIsFound && outcome.UnreachableReason == NameClaimRefusal.Unreachable && !outcome.UnreachableIsNoClaim);
            because.ItsTrue($"a caller with no pinned key is refused ({outcome.NotAllowedReason})", outcome.NotAllowedReason == NameClaimRefusal.CallerNotAllowed);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseFinishingAnUndoThatHasNotBegunRemovingWithTheHeldRow()
    {
        When.A<NameClaimResultShould>("refuses finishing an undo still at Holding, a write on a retired row, and the same write from a caller with no pinned key, and pattern-matches each (bam.protocol#356)", () => this, _ =>
        {
            NameClaim holding = new NameClaim("contoso", NameKind.Organization, "01jfz7y0c8k6n2q3r4s5t6v7w8", "order-1", NameClaimState.Held, Array.Empty<NameMarkEntry>(), new NameClaimUndo("undo-8", NameUndoStage.Holding, HeldAt), HeldAt);
            NameClaim retired = new NameClaim("tailspin", NameKind.Organization, "01jfz7y0c8k6n2q3r4s5t6v7wa", "order-3", NameClaimState.Retired, Array.Empty<NameMarkEntry>(), null, Marked);
            NameClaimResult finish = new NameClaimResult.Refused(NameClaimRefusal.UndoRemovalNotStarted, holding);
            NameClaimResult release = new NameClaimResult.Refused(NameClaimRefusal.Retired, retired);
            NameClaimRefusal? finishReason = finish is NameClaimResult.Refused notStarted ? notStarted.Reason : null;
            NameClaimUndo? finishUndo = finish is NameClaimResult.Refused { Current: { } current } ? current.Undo : null;
            NameClaimRefusal? releaseReason = release is NameClaimResult.Refused gone ? gone.Reason : null;
            NameClaimState? releaseState = release is NameClaimResult.Refused { Current: { } row } ? row.State : null;
            NameClaimResult keyless = new NameClaimResult.Refused(NameClaimRefusal.CallerNotAllowed, null);
            NameClaimRefusal? keylessReason = keyless is NameClaimResult.Refused stranger ? stranger.Reason : null;
            bool keylessSeesRow = keyless is NameClaimResult.Refused { Current: not null };
            return new UndoOutcome(finishReason, finishUndo, releaseReason, releaseState, keylessReason, keylessSeesRow);
        })
        .TheTest
        .ShouldPass<UndoOutcome>((because, outcome) =>
        {
            because.ItsTrue($"finishing from Holding is refused as not started ({outcome.FinishReason})", outcome.FinishReason == NameClaimRefusal.UndoRemovalNotStarted);
            because.ItsTrue("the refusal carries the held row, still at Holding, with when it was held", outcome.FinishUndo is { Stage: NameUndoStage.Holding, UndoId: "undo-8" } && outcome.FinishUndo.HeldUtc == HeldAt);
            because.ItsTrue($"a write on a retired row is refused as Retired ({outcome.ReleaseReason})", outcome.ReleaseReason == NameClaimRefusal.Retired && outcome.ReleaseState == NameClaimState.Retired);
            because.ItsTrue($"a caller with no pinned key is refused before the retired row is looked at, and sees no row ({outcome.KeylessReason})", outcome.KeylessReason == NameClaimRefusal.CallerNotAllowed && !outcome.KeylessSeesRow);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private sealed record AppliedOutcome(bool IsApplied, NameClaim? Matched, bool MatchedRefused, NameClaim Expected);

    private sealed record RefusedOutcome(bool IsApplied, NameClaimRefusal? Reason, NameClaim? Current, NameClaim Expected, NameClaimRefusal? UnreachableReason, bool UnreachableHasRow, bool MatchedApplied);

    private sealed record OwnerOutcome(bool FoundIsFound, NameClaim? FoundClaim, NameClaim Expected, bool NoClaimIsFound, bool NoClaimMatches, bool UnreachableIsFound, NameClaimRefusal? UnreachableReason, NameClaimRefusal? NotAllowedReason, bool UnreachableIsNoClaim);

    private sealed record UndoOutcome(NameClaimRefusal? FinishReason, NameClaimUndo? FinishUndo, NameClaimRefusal? ReleaseReason, NameClaimState? ReleaseState, NameClaimRefusal? KeylessReason, bool KeylessSeesRow);
}
