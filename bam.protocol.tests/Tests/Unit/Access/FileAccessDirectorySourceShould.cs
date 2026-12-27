using Bam.Protocol.Access;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Access;

[UnitTestMenu("FileAccessDirectorySource Should", Selector = "accessfile")]
public class FileAccessDirectorySourceShould : UnitTestMenuContainer
{
    private static readonly ResourceName Pause = ResourceName.Parse("bam://bambot/service/AgentService/Pause");

    [UnitTest]
    public void TakeARemovalIntoAccountAtTheNextRefresh()
    {
        When.A<FileAccessDirectorySourceShould>("serves a log with an operator, writes the operator's removal, then reads before and after the refresh interval (bam.protocol#242)", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner operatorKey = new TestSigner("ops");
            string path = TempFile();
            try
            {
                AccessLogBuilder log = OperatorsLog(owner, operatorKey);
                AccessLogFile.Write(path, log.Log.Envelopes);
                TestClock clock = new TestClock();
                FileAccessDirectorySource source = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev, Owner = owner.Fingerprint }, clock);
                BamAccess before = LevelOf(source, operatorKey);
                log.Must(AccessChange.RemoveMember("bambot/operators", operatorKey.Actor), owner);
                AccessLogFile.Write(path, log.Log.Envelopes);
                clock.Now += TimeSpan.FromSeconds(29);
                BamAccess cached = LevelOf(source, operatorKey);
                clock.Now += TimeSpan.FromSeconds(1);
                BamAccess after = LevelOf(source, operatorKey);
                return new RefreshOutcome(before, cached, after, source.Current.Problem);
            }
            finally
            {
                File.Delete(path);
            }
        })
        .TheTest
        .ShouldPass<RefreshOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the operator holds Execute at first ({outcome.Before})", outcome.Before == BamAccess.Execute);
            because.ItsTrue($"within the refresh interval the copy in use stands ({outcome.Cached})", outcome.Cached == BamAccess.Execute);
            because.ItsTrue($"at the next refresh the removal takes effect ({outcome.After})", outcome.After == BamAccess.Denied);
            because.ItsTrue($"and nothing is wrong ({outcome.Problem})", outcome.Problem is null);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FailClosedOnATamperedOrRolledBackFileUntilAGoodOneExtendsTheLastCopy()
    {
        When.A<FileAccessDirectorySourceShould>("serves a good log, then a tampered one, then the good one extended, then an older prefix, then another level's log", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner operatorKey = new TestSigner("ops");
            string path = TempFile();
            try
            {
                AccessLogBuilder log = OperatorsLog(owner, operatorKey);
                List<byte[]> good = log.Log.Envelopes.ToList();
                AccessLogFile.Write(path, good);
                TestClock clock = new TestClock();
                FileAccessDirectorySource source = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev, Owner = owner.Fingerprint }, clock);
                bool first = source.Current.Directory is not null;

                List<byte[]> tampered = good.Select(envelope => (byte[])envelope.Clone()).ToList();
                tampered[^1][^1] ^= 0x01;
                AccessLogFile.Write(path, tampered);
                clock.Now += TimeSpan.FromSeconds(30);
                AccessDirectorySnapshot afterTamper = source.Current;

                log.Must(AccessChange.CreateGroup("bambot/readers", "owner", "readers"), owner);
                AccessLogFile.Write(path, log.Log.Envelopes);
                clock.Now += TimeSpan.FromSeconds(30);
                bool recovered = source.Current.Directory is not null;

                AccessLogFile.Write(path, good);
                clock.Now += TimeSpan.FromSeconds(30);
                AccessDirectorySnapshot afterRollback = source.Current;

                AccessLogBuilder other = new AccessLogBuilder(owner, AccessDirectoryLevel.Test);
                AccessLogFile.Write(path, other.Log.Envelopes);
                FileAccessDirectorySource fresh = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev, Owner = owner.Fingerprint }, clock);
                return new FailClosedOutcome(first, afterTamper.Directory is null, afterTamper.Problem, recovered, afterRollback.Directory is null, afterRollback.Problem, fresh.Current.Directory is null);
            }
            finally
            {
                File.Delete(path);
            }
        })
        .TheTest
        .ShouldPass<FailClosedOutcome>((because, outcome) =>
        {
            because.ItsTrue("the good log is served", outcome.First);
            because.ItsTrue($"a tampered log gives no directory at once ({outcome.TamperProblem})", outcome.TamperClosed && outcome.TamperProblem!.Contains("doesn't verify", StringComparison.Ordinal));
            because.ItsTrue("a good log that extends the last copy is served again", outcome.Recovered);
            because.ItsTrue($"an older prefix gives no directory ({outcome.RollbackProblem})", outcome.RollbackClosed && outcome.RollbackProblem!.Contains("doesn't extend", StringComparison.Ordinal));
            because.ItsTrue("another level's log is never served", outcome.OtherLevelClosed);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheLastCopyWhileTheFileIsUnreadableOnlyForTheGracePeriod()
    {
        When.A<FileAccessDirectorySourceShould>("serves a log, deletes the file, and reads after a refresh, before the grace period ends and after", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner operatorKey = new TestSigner("ops");
            string path = TempFile();
            AccessLogFile.Write(path, OperatorsLog(owner, operatorKey).Log.Envelopes);
            TestClock clock = new TestClock();
            FileAccessDirectorySource source = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev, Owner = owner.Fingerprint }, clock);
            BamAccess first = LevelOf(source, operatorKey);
            File.Delete(path);
            clock.Now += TimeSpan.FromMinutes(9);
            AccessDirectorySnapshot withinGrace = source.Current;
            clock.Now += TimeSpan.FromMinutes(2);
            AccessDirectorySnapshot pastGrace = source.Current;
            FileAccessDirectorySource never = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev, Owner = owner.Fingerprint }, clock);
            return new GraceOutcome(first, withinGrace.Directory is not null, withinGrace.Problem, pastGrace.Directory is null, never.Current.Directory is null);
        })
        .TheTest
        .ShouldPass<GraceOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the operator holds Execute at first ({outcome.First})", outcome.First == BamAccess.Execute);
            because.ItsTrue($"an unreadable file keeps the last copy within the grace period, saying so ({outcome.Problem})", outcome.WithinGrace && outcome.Problem!.Contains("grace period", StringComparison.Ordinal));
            because.ItsTrue("past the grace period there's no directory", outcome.PastGraceClosed);
            because.ItsTrue("a file that was never readable gives no directory", outcome.NeverClosed);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void GiveNoDirectoryAtOnceForContentThatCantBeDecoded()
    {
        When.A<FileAccessDirectorySourceShould>("serves a log, then reads twice in each window after the file becomes invalid UTF-8, then a line that isn't base64url, and again a day later", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner operatorKey = new TestSigner("ops");
            string path = TempFile();
            try
            {
                AccessLogFile.Write(path, OperatorsLog(owner, operatorKey).Log.Envelopes);
                TestClock clock = new TestClock();
                FileAccessDirectorySource source = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev, Owner = owner.Fingerprint }, clock);
                BamAccess first = LevelOf(source, operatorKey);
                File.WriteAllBytes(path, new byte[] { 0xFF, 0x41, 0x0A });
                clock.Now += TimeSpan.FromSeconds(30);
                AccessDirectorySnapshot badUtf8 = source.Current;
                BamAccess badUtf8Again = LevelOf(source, operatorKey);
                File.WriteAllText(path, "not*base64\n");
                clock.Now += TimeSpan.FromSeconds(30);
                AccessDirectorySnapshot badLine = source.Current;
                BamAccess badLineAgain = LevelOf(source, operatorKey);
                clock.Now += TimeSpan.FromHours(24);
                BamAccess dayLater = LevelOf(source, operatorKey);
                File.Delete(path);
                clock.Now += TimeSpan.FromSeconds(30);
                string? missingAfterRefusal = source.Current.Problem;
                return new ContentOutcome(first, badUtf8.Directory is null, badUtf8.Problem, badUtf8Again, badLine.Directory is null, badLine.Problem, badLineAgain, dayLater, missingAfterRefusal);
            }
            finally
            {
                File.Delete(path);
            }
        })
        .TheTest
        .ShouldPass<ContentOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the operator holds Execute at first ({outcome.First})", outcome.First == BamAccess.Execute);
            because.ItsTrue($"invalid UTF-8 gives no directory at once ({outcome.Utf8Problem})", outcome.Utf8Closed && outcome.Utf8Problem!.Contains("can't be decoded", StringComparison.Ordinal));
            because.ItsTrue($"and the next read in the window serves nothing either ({outcome.Utf8Again})", outcome.Utf8Again == BamAccess.Denied);
            because.ItsTrue($"a line that isn't base64url gives no directory at once ({outcome.LineProblem})", outcome.LineClosed && outcome.LineProblem!.Contains("can't be decoded", StringComparison.Ordinal));
            because.ItsTrue($"and the next read in the window serves nothing either ({outcome.LineAgain})", outcome.LineAgain == BamAccess.Denied);
            because.ItsTrue($"a day later there's still nothing ({outcome.DayLater})", outcome.DayLater == BamAccess.Denied);
            because.ItsTrue($"and when the refused file then goes missing, the refusal stays the reason ({outcome.MissingAfterRefusal})", outcome.MissingAfterRefusal is not null && outcome.MissingAfterRefusal.Contains("can't be decoded", StringComparison.Ordinal));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepRefusingAnOlderLogAfterTheGracePeriodEnds()
    {
        When.A<FileAccessDirectorySourceShould>("serves a log, then its extension removing the operator, loses the file past the grace period, then gets the older log back", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner operatorKey = new TestSigner("ops");
            string path = TempFile();
            try
            {
                AccessLogBuilder log = OperatorsLog(owner, operatorKey);
                List<byte[]> older = log.Log.Envelopes.ToList();
                log.Must(AccessChange.RemoveMember("bambot/operators", operatorKey.Actor), owner);
                AccessLogFile.Write(path, log.Log.Envelopes);
                TestClock clock = new TestClock();
                FileAccessDirectorySource source = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev, Owner = owner.Fingerprint }, clock);
                BamAccess removed = LevelOf(source, operatorKey);
                File.Delete(path);
                clock.Now += TimeSpan.FromMinutes(11);
                bool stale = source.Current.Directory is null;
                AccessLogFile.Write(path, older);
                clock.Now += TimeSpan.FromSeconds(30);
                AccessDirectorySnapshot replayed = source.Current;
                return new AnchorOutcome(removed, stale, replayed.Directory is null, replayed.Problem, LevelOf(source, operatorKey));
            }
            finally
            {
                File.Delete(path);
            }
        })
        .TheTest
        .ShouldPass<AnchorOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the removed operator is denied ({outcome.Removed})", outcome.Removed == BamAccess.Denied);
            because.ItsTrue("past the grace period there's no directory", outcome.Stale);
            because.ItsTrue($"the older log is still refused as a rollback ({outcome.Problem})", outcome.ReplayClosed && outcome.Problem!.Contains("doesn't extend", StringComparison.Ordinal));
            because.ItsTrue($"so the operator stays denied ({outcome.After})", outcome.After == BamAccess.Denied);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void TrustOnlyTheOwnersLogAndOnlyAtDevOrTest()
    {
        When.A<FileAccessDirectorySourceShould>("reads an empty file, a log a stranger started, and the owner's log written twice, and builds sources for prod and without an owner", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner stranger = new TestSigner("mallory");
            using TestSigner operatorKey = new TestSigner("ops");
            string path = TempFile();
            try
            {
                File.WriteAllText(path, string.Empty);
                FileAccessDirectoryOptions options = new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev, Owner = owner.Fingerprint };
                AccessDirectorySnapshot empty = new FileAccessDirectorySource(options, new TestClock()).Current;
                AccessLogFile.Write(path, OperatorsLog(stranger, operatorKey).Log.Envelopes);
                AccessDirectorySnapshot theirs = new FileAccessDirectorySource(options, new TestClock()).Current;
                AccessLogFile.Write(path, OperatorsLog(owner, operatorKey).Log.Envelopes);
                AccessLogFile.Write(path, OperatorsLog(owner, operatorKey).Log.Envelopes);
                bool leftovers = Directory.GetFiles(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".*").Length > 0;
                AccessDirectorySnapshot mine = new FileAccessDirectorySource(options, new TestClock()).Current;
                bool prodRefused = Refuses(() => new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Prod, Owner = owner.Fingerprint }, new TestClock()));
                bool ownerRequired = Refuses(() => new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev }, new TestClock()));
                return new TrustOutcome(empty.Directory is null, empty.Problem, theirs.Directory is null, theirs.Problem, mine.Directory is not null, leftovers, prodRefused, ownerRequired);
            }
            finally
            {
                File.Delete(path);
            }
        })
        .TheTest
        .ShouldPass<TrustOutcome>((because, outcome) =>
        {
            because.ItsTrue($"an empty file gives no directory ({outcome.EmptyProblem})", outcome.EmptyClosed && outcome.EmptyProblem!.Contains("NoGenesis", StringComparison.Ordinal));
            because.ItsTrue($"a log a stranger started gives no directory ({outcome.StrangerProblem})", outcome.StrangerClosed && outcome.StrangerProblem!.Contains("WrongOwner", StringComparison.Ordinal));
            because.ItsTrue("the owner's log is served", outcome.MineServed);
            because.ItsTrue("writing leaves no temporary file behind", !outcome.Leftovers);
            because.ItsTrue("a file source refuses prod", outcome.ProdRefused);
            because.ItsTrue("a file source refuses to start without the owner", outcome.OwnerRequired);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static bool Refuses(Func<FileAccessDirectorySource> create)
    {
        try
        {
            create();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static AccessLogBuilder OperatorsLog(TestSigner owner, TestSigner operatorKey) =>
        new AccessLogBuilder(owner)
            .Must(AccessChange.CreateGroup("bambot/operators", "owner", "operators"), owner)
            .Must(AccessChange.AddMember("bambot/operators", operatorKey.Actor), owner)
            .Must(AccessChange.Grant("bambot/operators", ResourceName.Parse("bam://bambot"), BamAccess.Execute), owner);

    private static BamAccess LevelOf(FileAccessDirectorySource source, TestSigner actor) =>
        source.Current.Directory?.LevelFor(new[] { actor.Actor }, Pause) ?? BamAccess.Denied;

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "access-" + Guid.NewGuid().ToString("N") + ".log");

    private sealed record ContentOutcome(BamAccess First, bool Utf8Closed, string? Utf8Problem, BamAccess Utf8Again, bool LineClosed, string? LineProblem, BamAccess LineAgain, BamAccess DayLater, string? MissingAfterRefusal);

    private sealed record AnchorOutcome(BamAccess Removed, bool Stale, bool ReplayClosed, string? Problem, BamAccess After);

    private sealed record TrustOutcome(bool EmptyClosed, string? EmptyProblem, bool StrangerClosed, string? StrangerProblem, bool MineServed, bool Leftovers, bool ProdRefused, bool OwnerRequired);

    private sealed record RefreshOutcome(BamAccess Before, BamAccess Cached, BamAccess After, string? Problem);

    private sealed record FailClosedOutcome(bool First, bool TamperClosed, string? TamperProblem, bool Recovered, bool RollbackClosed, string? RollbackProblem, bool OtherLevelClosed);

    private sealed record GraceOutcome(BamAccess First, bool WithinGrace, string? Problem, bool PastGraceClosed, bool NeverClosed);
}
