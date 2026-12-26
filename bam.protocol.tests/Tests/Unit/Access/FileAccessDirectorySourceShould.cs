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
                FileAccessDirectorySource source = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev }, clock);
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
                FileAccessDirectorySource source = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev }, clock);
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
                FileAccessDirectorySource fresh = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev }, clock);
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
            FileAccessDirectorySource source = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev }, clock);
            BamAccess first = LevelOf(source, operatorKey);
            File.Delete(path);
            clock.Now += TimeSpan.FromMinutes(9);
            AccessDirectorySnapshot withinGrace = source.Current;
            clock.Now += TimeSpan.FromMinutes(2);
            AccessDirectorySnapshot pastGrace = source.Current;
            FileAccessDirectorySource never = new FileAccessDirectorySource(new FileAccessDirectoryOptions { Path = path, Level = AccessDirectoryLevel.Dev }, clock);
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

    private static AccessLogBuilder OperatorsLog(TestSigner owner, TestSigner operatorKey) =>
        new AccessLogBuilder(owner)
            .Must(AccessChange.CreateGroup("bambot/operators", "owner", "operators"), owner)
            .Must(AccessChange.AddMember("bambot/operators", operatorKey.Actor), owner)
            .Must(AccessChange.Grant("bambot/operators", ResourceName.Parse("bam://bambot"), BamAccess.Execute), owner);

    private static BamAccess LevelOf(FileAccessDirectorySource source, TestSigner actor) =>
        source.Current.Directory?.LevelFor(new[] { actor.Actor }, Pause) ?? BamAccess.Denied;

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "access-" + Guid.NewGuid().ToString("N") + ".log");

    private sealed record RefreshOutcome(BamAccess Before, BamAccess Cached, BamAccess After, string? Problem);

    private sealed record FailClosedOutcome(bool First, bool TamperClosed, string? TamperProblem, bool Recovered, bool RollbackClosed, string? RollbackProblem, bool OtherLevelClosed);

    private sealed record GraceOutcome(BamAccess First, bool WithinGrace, string? Problem, bool PastGraceClosed, bool NeverClosed);
}
