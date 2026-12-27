using Bam.Protocol.Claims;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Claims;

[UnitTestMenu("NameClaimResult Should", Selector = "nameclaims")]
public class NameClaimResultShould : UnitTestMenuContainer
{
    private static readonly DateTime Marked = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);

    [UnitTest]
    public void CarryTheRowAfterTheChangeWhenApplied()
    {
        When.A<NameClaimResultShould>("builds a claimed row with a published and a member mark, wraps it in Applied and pattern-matches it (bam.protocol#356)", () => this, _ =>
        {
            NameMarkEntry published = new NameMarkEntry(NameMark.Published, "identity", null, Marked);
            NameMarkEntry member = new NameMarkEntry(NameMark.Member, "identity", "acc-1", Marked);
            NameClaim claim = new NameClaim("contoso", NameKind.Organization, "01jfz7y0c8k6n2q3r4s5t6v7w8", "order-1", NameClaimState.Claimed, new[] { published, member }, Marked);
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
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void CarryTheReasonAndTheCurrentRowWhenRefused()
    {
        When.A<NameClaimResultShould>("refuses a claim on a held brand name, and an unreachable identity service with no row, and pattern-matches both (bam.protocol#356)", () => this, _ =>
        {
            NameClaim held = new NameClaim("fabrikam", NameKind.Brand, "01jfz7y0c8k6n2q3r4s5t6v7w9", "order-2", NameClaimState.Held, Array.Empty<NameMarkEntry>(), Marked);
            NameClaimResult withRow = new NameClaimResult.Refused(NameClaimRefusal.Held, held);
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
            because.ItsTrue($"the refusal gives its reason ({outcome.Reason})", outcome.Reason == NameClaimRefusal.Held);
            because.ItsTrue("the refusal gives the current row", ReferenceEquals(outcome.Current, outcome.Expected));
            because.ItsTrue($"an unreachable identity service is a refusal, not an exception ({outcome.UnreachableReason})", outcome.UnreachableReason == NameClaimRefusal.Unreachable);
            because.ItsTrue("a refusal with no row carries none", !outcome.UnreachableHasRow);
            because.ItsTrue("a Refused result isn't Applied", !outcome.MatchedApplied);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private sealed record AppliedOutcome(bool IsApplied, NameClaim? Matched, bool MatchedRefused, NameClaim Expected);

    private sealed record RefusedOutcome(bool IsApplied, NameClaimRefusal? Reason, NameClaim? Current, NameClaim Expected, NameClaimRefusal? UnreachableReason, bool UnreachableHasRow, bool MatchedApplied);
}
