using Bam.Protocol.Claims;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Claims;

[UnitTestMenu("TenantIds Should", Selector = "tenantids")]
public class TenantIdsShould : UnitTestMenuContainer
{
    private const int SmokeCount = 10000;

    [UnitTest]
    public void MakeWellFormedLowercaseIdsWithNoDuplicates()
    {
        When.A<TenantIdsShould>($"makes {SmokeCount} tenant ids and checks each is a valid, lowercase, 26-character id and none repeats (bam.protocol#356)", () => this, _ =>
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            int invalid = 0;
            int wrongLength = 0;
            int notLowercase = 0;
            for (int i = 0; i < SmokeCount; i++)
            {
                string id = TenantIds.New();
                if (!TenantIds.IsValid(id))
                {
                    invalid++;
                }

                if (id.Length != 26)
                {
                    wrongLength++;
                }

                if (!string.Equals(id, id.ToLowerInvariant(), StringComparison.Ordinal))
                {
                    notLowercase++;
                }

                seen.Add(id);
            }

            return new NewOutcome(invalid, wrongLength, notLowercase, seen.Count);
        })
        .TheTest
        .ShouldPass<NewOutcome>((because, outcome) =>
        {
            because.ItsTrue($"every new id is valid ({outcome.Invalid} weren't)", outcome.Invalid == 0);
            because.ItsTrue($"every new id is 26 characters ({outcome.WrongLength} weren't)", outcome.WrongLength == 0);
            because.ItsTrue($"every new id is lowercase ({outcome.NotLowercase} weren't)", outcome.NotLowercase == 0);
            because.ItsTrue($"no new id repeats ({outcome.Distinct} distinct of {SmokeCount})", outcome.Distinct == SmokeCount);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void SortIdsMadeLaterAfterIdsMadeEarlier()
    {
        When.A<TenantIdsShould>("makes one tenant id, waits a few milliseconds, makes another and compares them (bam.protocol#356)", () => this, _ =>
        {
            string earlier = TenantIds.New();
            Thread.Sleep(5);
            string later = TenantIds.New();
            return new SortOutcome(earlier, later);
        })
        .TheTest
        .ShouldPass<SortOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the later id ({outcome.Later}) sorts after the earlier one ({outcome.Earlier})", string.CompareOrdinal(outcome.Earlier, outcome.Later) < 0);
            because.ItsTrue("the time part (the first 10 characters) differs", !string.Equals(outcome.Earlier.Substring(0, 10), outcome.Later.Substring(0, 10), StringComparison.Ordinal));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void WriteTheCurrentUnixMillisecondsMostSignificantFirst()
    {
        When.A<TenantIdsShould>("reads the clock, makes a tenant id, reads the clock again and decodes the id's first 10 characters as 48 bits of Unix milliseconds, most significant first (bam.protocol#356)", () => this, _ =>
        {
            long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string id = TenantIds.New();
            long after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long decoded = 0;
            foreach (char c in id.Substring(0, 10))
            {
                decoded = (decoded << 5) | (long)TenantIds.Alphabet.IndexOf(c);
            }

            return new TimeOutcome(id, before, decoded, after);
        })
        .TheTest
        .ShouldPass<TimeOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the time part of {outcome.Id} ({outcome.Decoded}) is no earlier than the clock read before New() ({outcome.Before})", outcome.Decoded >= outcome.Before);
            because.ItsTrue($"the time part of {outcome.Id} ({outcome.Decoded}) is no later than the clock read after New() ({outcome.After})", outcome.Decoded <= outcome.After);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseMalformedIds()
    {
        When.A<TenantIdsShould>("checks uppercase, too short, too long, each of i, l, o and u, a first character of 8 or higher, null and empty (bam.protocol#356)", () => this, _ =>
        {
            List<string> accepted = new List<string>();
            string?[] malformed = new string?[]
            {
                "01JFZ7Y0C8K6N2Q3R4S5T6V7W8",
                "01jfz7y0c8k6n2q3r4s5t6v7wZ",
                "01jfz7y0c8k6n2q3r4s5t6v7w",
                "01jfz7y0c8k6n2q3r4s5t6v7w89",
                "01jfz7y0c8k6n2q3r4s5t6v7wi",
                "01jfz7y0c8k6n2q3r4s5t6v7wl",
                "01jfz7y0c8k6n2q3r4s5t6v7wo",
                "01jfz7y0c8k6n2q3r4s5t6v7wu",
                "81jfz7y0c8k6n2q3r4s5t6v7w8",
                "91jfz7y0c8k6n2q3r4s5t6v7w8",
                "z1jfz7y0c8k6n2q3r4s5t6v7w8",
                null,
                string.Empty,
            };
            foreach (string? value in malformed)
            {
                if (TenantIds.IsValid(value))
                {
                    accepted.Add(value ?? "(null)");
                }
            }

            return new RefusedOutcome(accepted);
        })
        .TheTest
        .ShouldPass<RefusedOutcome>((because, outcome) =>
        {
            because.ItsTrue($"every malformed id is refused (accepted: {string.Join(", ", outcome.Accepted)})", outcome.Accepted.Count == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void AcceptTheSmallestAndLargestIds()
    {
        When.A<TenantIdsShould>("checks the all-zero id and the largest id that fits 128 bits (bam.protocol#356)", () => this, _ =>
        {
            return new BoundsOutcome(TenantIds.IsValid("00000000000000000000000000"), TenantIds.IsValid("7zzzzzzzzzzzzzzzzzzzzzzzzz"), TenantIds.IsValid("01jfz7y0c8k6n2q3r4s5t6v7w8"));
        })
        .TheTest
        .ShouldPass<BoundsOutcome>((because, outcome) =>
        {
            because.ItsTrue("the all-zero id is valid", outcome.Smallest);
            because.ItsTrue("7 followed by 25 z's, the largest 128-bit value, is valid", outcome.Largest);
            because.ItsTrue("an ordinary lowercase id is valid", outcome.Ordinary);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void CarryTheCountsOfATenantThatHoldsPeople()
    {
        When.A<TenantIdsShould>("builds Empty, HoldsPeople and Unreadable occupancy results and pattern-matches each (bam.protocol#356)", () => this, _ =>
        {
            TenantOccupancyResult empty = new TenantOccupancyResult.Empty();
            TenantOccupancyResult holds = new TenantOccupancyResult.HoldsPeople(3, 1, 2, 4);
            TenantOccupancyResult unreadable = new TenantOccupancyResult.Unreadable();
            TenantOccupancyResult.HoldsPeople? counts = holds as TenantOccupancyResult.HoldsPeople;
            return new OccupancyOutcome(empty.MayHoldPeople, holds.MayHoldPeople, unreadable.MayHoldPeople, counts, empty is TenantOccupancyResult.HoldsPeople, unreadable is TenantOccupancyResult.Empty);
        })
        .TheTest
        .ShouldPass<OccupancyOutcome>((because, outcome) =>
        {
            because.ItsTrue("an empty tenant holds no people", !outcome.EmptyMayHoldPeople);
            because.ItsTrue("a tenant that holds people says so", outcome.HoldsMayHoldPeople);
            because.ItsTrue("an unreadable tenant is treated as holding people (fail closed)", outcome.UnreadableMayHoldPeople);
            because.ItsTrue("HoldsPeople carries its members, admins, operators and pending acceptances", outcome.Counts is { Members: 3, Admins: 1, Operators: 2, PendingAcceptances: 4 });
            because.ItsTrue("Empty isn't HoldsPeople and Unreadable isn't Empty", !outcome.EmptyIsHoldsPeople && !outcome.UnreadableIsEmpty);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private sealed record NewOutcome(int Invalid, int WrongLength, int NotLowercase, int Distinct);

    private sealed record SortOutcome(string Earlier, string Later);

    private sealed record TimeOutcome(string Id, long Before, long Decoded, long After);

    private sealed record RefusedOutcome(List<string> Accepted);

    private sealed record BoundsOutcome(bool Smallest, bool Largest, bool Ordinary);

    private sealed record OccupancyOutcome(bool EmptyMayHoldPeople, bool HoldsMayHoldPeople, bool UnreadableMayHoldPeople, TenantOccupancyResult.HoldsPeople? Counts, bool EmptyIsHoldsPeople, bool UnreadableIsEmpty);
}
