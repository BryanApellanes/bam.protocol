using System.Text;
using Bam.Protocol.Access;
using Bam.Protocol.Accounts;
using Bam.Protocol.Profile;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Access;

[UnitTestMenu("AccessDirectory Should", Selector = "access")]
public class AccessDirectoryShould : UnitTestMenuContainer
{
    private static readonly ResourceName Bambot = ResourceName.Parse("bam://bambot");
    private static readonly ResourceName Service = ResourceName.Parse("bam://bambot/service");
    private static readonly ResourceName Pause = ResourceName.Parse("bam://bambot/service/AgentService/Pause");
    private static readonly ResourceName Admin = ResourceName.Parse("bam://bambot/admin/agents");
    private static readonly ResourceName Other = ResourceName.Parse("bam://airroamer/admin");

    [UnitTest]
    public void ResolveNestedGroupsToTheHighestLevelGrantedOnTheResourceOrAbove()
    {
        When.A<AccessDirectoryShould>("nests three groups with grants at different heights and asks what an agent, the owner and an outsider hold (bam.protocol#242)", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner agent = new TestSigner("bambot");
            using TestSigner outsider = new TestSigner("mallory");
            AccessLogBuilder log = new AccessLogBuilder(owner)
                .Must(AccessChange.CreateGroup("g1", "owner", "outer"), owner)
                .Must(AccessChange.CreateGroup("g2", "owner", "middle"), owner)
                .Must(AccessChange.CreateGroup("g3", "owner", "inner"), owner)
                .Must(AccessChange.AddMember("g3", agent.Actor), owner)
                .Must(AccessChange.AddMember("g2", MemberRef.Group("g3")), owner)
                .Must(AccessChange.AddMember("g1", MemberRef.Group("g2")), owner)
                .Must(AccessChange.Grant("g1", Bambot, BamAccess.Read), owner)
                .Must(AccessChange.Grant("g2", Service, BamAccess.Execute), owner)
                .Must(AccessChange.Grant("g3", Service, BamAccess.Read), owner);
            AccessDirectory directory = log.Directory;
            MemberRef[] asAgent = { agent.Actor };
            MemberRef otherKey = MemberRef.Actor("bambot", outsider.Fingerprint);
            return new NestingOutcome(
                directory.GroupsOf(asAgent).OrderBy(name => name, StringComparer.Ordinal).ToList(),
                directory.LevelFor(asAgent, Pause),
                directory.LevelFor(asAgent, Admin),
                directory.LevelFor(asAgent, Other),
                directory.LevelFor(new[] { owner.Actor }, Other),
                directory.LevelFor(new[] { outsider.Actor }, Pause),
                directory.LevelFor(new[] { otherKey }, Pause),
                directory.LevelFor(new[] { MemberRef.Group("g3") }, Pause),
                directory.LevelFor(Array.Empty<MemberRef>(), Pause));
        })
        .TheTest
        .ShouldPass<NestingOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the agent is in its group and every group above it ({string.Join(",", outcome.AgentGroups)})", outcome.AgentGroups.SequenceEqual(new[] { "g1", "g2", "g3" }));
            because.ItsTrue($"under bam://bambot/service the highest grant wins: Execute from g2 over Read from g3 and g1 ({outcome.Pause})", outcome.Pause == BamAccess.Execute);
            because.ItsTrue($"elsewhere under bam://bambot only g1's Read applies ({outcome.Admin})", outcome.Admin == BamAccess.Read);
            because.ItsTrue($"another product gets nothing ({outcome.Other})", outcome.Other == BamAccess.Denied);
            because.ItsTrue($"the owner holds Write on everything ({outcome.OwnerOther})", outcome.OwnerOther == BamAccess.Write);
            because.ItsTrue($"an outsider holds nothing ({outcome.Outsider})", outcome.Outsider == BamAccess.Denied);
            because.ItsTrue($"the agent's handle with another key holds nothing ({outcome.OtherKey})", outcome.OtherKey == BamAccess.Denied);
            because.ItsTrue($"a group isn't a principal ({outcome.GroupAsPrincipal})", outcome.GroupAsPrincipal == BamAccess.Denied);
            because.ItsTrue($"no principals hold nothing ({outcome.Nobody})", outcome.Nobody == BamAccess.Denied);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseLoopsAndChainsOfMoreThanFourGroups()
    {
        When.A<AccessDirectoryShould>("builds a chain of four groups, then tries a loop, a self-member, a fifth level, and a two-level group under the third", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            AccessLogBuilder log = new AccessLogBuilder(owner);
            foreach (string name in new[] { "g1", "g2", "g3", "g4", "g5", "h1", "h2" })
            {
                log.Must(AccessChange.CreateGroup(name, "owner", name), owner);
            }
            log.Must(AccessChange.AddMember("g1", MemberRef.Group("g2")), owner)
               .Must(AccessChange.AddMember("g2", MemberRef.Group("g3")), owner)
               .Must(AccessChange.AddMember("h1", MemberRef.Group("h2")), owner);
            string fourth = log.Try(AccessChange.AddMember("g3", MemberRef.Group("g4")), owner);
            return new DepthOutcome(
                fourth,
                log.Try(AccessChange.AddMember("g4", MemberRef.Group("g1")), owner),
                log.Try(AccessChange.AddMember("g2", MemberRef.Group("g2")), owner),
                log.Try(AccessChange.AddMember("g4", MemberRef.Group("g5")), owner),
                log.Try(AccessChange.AddMember("g3", MemberRef.Group("h1")), owner),
                log.Try(AccessChange.AddMember("g2", MemberRef.Group("h1")), owner),
                log.Try(AccessChange.AddMember("g1", MemberRef.Group("nope")), owner));
        })
        .TheTest
        .ShouldPass<DepthOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a chain of four groups is allowed ({outcome.Fourth})", outcome.Fourth == "ok");
            because.ItsTrue($"closing a loop is refused ({outcome.Loop})", outcome.Loop == "WouldCycle");
            because.ItsTrue($"a group can't contain itself ({outcome.Self})", outcome.Self == "WouldCycle");
            because.ItsTrue($"a fifth level is refused ({outcome.Fifth})", outcome.Fifth == "TooDeep");
            because.ItsTrue($"so is a two-level group under the third ({outcome.TallUnderThird})", outcome.TallUnderThird == "TooDeep");
            because.ItsTrue($"the same two-level group under the second fits ({outcome.TallUnderSecond})", outcome.TallUnderSecond == "ok");
            because.ItsTrue($"an unknown member group is refused ({outcome.Unknown})", outcome.Unknown == "UnknownGroup");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseChangesFromKeysThatDontManageTheGroupOrHoldWriteOnTheResource()
    {
        When.A<AccessDirectoryShould>("has an operator, a product admin and an agent owner each try changes beyond what they manage or hold", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner operatorKey = new TestSigner("ops");
            using TestSigner admin = new TestSigner("alice");
            using TestSigner person = new TestSigner("carol");
            using TestSigner newcomer = new TestSigner("dave");
            AccessLogBuilder log = new AccessLogBuilder(owner)
                .Must(AccessChange.CreateGroup("bambot/operators", "owner", "operators"), owner)
                .Must(AccessChange.CreateGroup("bambot/admins", "owner", "admins"), owner)
                .Must(AccessChange.CreateGroup("agents/carol", "owner", "carol's agents"), owner)
                .Must(AccessChange.AddMember("bambot/operators", operatorKey.Actor), owner)
                .Must(AccessChange.AddMember("bambot/admins", admin.Actor), owner)
                .Must(AccessChange.Grant("bambot/admins", Bambot, BamAccess.Write), owner)
                .Must(AccessChange.Grant("bambot/operators", Bambot, BamAccess.Execute), owner);
            string operatorAddsSelf = log.Try(AccessChange.AddMember("bambot/operators", newcomer.Actor), operatorKey);
            string adminCreates = log.Try(AccessChange.CreateGroup("bambot/helpers", "bambot/admins", "helpers"), admin);
            string adminAdds = log.Try(AccessChange.AddMember("bambot/helpers", newcomer.Actor), admin);
            string adminGrantsInside = log.Try(AccessChange.Grant("bambot/helpers", Service, BamAccess.Execute), admin);
            string adminGrantsOutside = log.Try(AccessChange.Grant("bambot/helpers", Other, BamAccess.Read), admin);
            string adminGrantsEverything = log.Try(AccessChange.Grant("bambot/helpers", ResourceName.All, BamAccess.Read), admin);
            string adminChangesOperators = log.Try(AccessChange.Grant("bambot/operators", Service, BamAccess.Write), admin);
            string adminCreatesUnderOwner = log.Try(AccessChange.CreateGroup("bambot/x", "owner", "x"), admin);
            log.Must(AccessChange.CreateGroup("agents/carol2", "bambot/admins", "delegated"), admin);
            string helperOutsiderRevoke = log.Try(AccessChange.Revoke("bambot/helpers", Service), operatorKey);
            return new AuthorityOutcome(operatorAddsSelf, adminCreates, adminAdds, adminGrantsInside, adminGrantsOutside, adminGrantsEverything, adminChangesOperators, adminCreatesUnderOwner, helperOutsiderRevoke,
                log.Directory.LevelFor(new[] { newcomer.Actor }, Pause));
        })
        .TheTest
        .ShouldPass<AuthorityOutcome>((because, outcome) =>
        {
            because.ItsTrue($"an operator can't add to the group the owner manages ({outcome.OperatorAddsSelf})", outcome.OperatorAddsSelf == "NotAManager");
            because.ItsTrue($"an admin creates a group their own group manages ({outcome.AdminCreates})", outcome.AdminCreates == "ok");
            because.ItsTrue($"and adds to it ({outcome.AdminAdds})", outcome.AdminAdds == "ok");
            because.ItsTrue($"and grants it what the admin holds Write on ({outcome.AdminGrantsInside})", outcome.AdminGrantsInside == "ok");
            because.ItsTrue($"but not another product ({outcome.AdminGrantsOutside})", outcome.AdminGrantsOutside == "NoWriteOnResource");
            because.ItsTrue($"nor everything ({outcome.AdminGrantsEverything})", outcome.AdminGrantsEverything == "NoWriteOnResource");
            because.ItsTrue($"nor a group the owner manages, even inside the product ({outcome.AdminChangesOperators})", outcome.AdminChangesOperators == "NotAManager");
            because.ItsTrue($"nor create a group the owner would manage ({outcome.AdminCreatesUnderOwner})", outcome.AdminCreatesUnderOwner == "NotAManager");
            because.ItsTrue($"an operator can't revoke a grant on a group it doesn't manage ({outcome.HelperOutsiderRevoke})", outcome.HelperOutsiderRevoke == "NotAManager");
            because.ItsTrue($"the delegated grant took effect ({outcome.NewcomerLevel})", outcome.NewcomerLevel == BamAccess.Execute);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void NeverLeaveTheOwnerGroupWithoutAKeyOrChangeItsGrant()
    {
        When.A<AccessDirectoryShould>("removes owner members down to the last, nests the owner's keys in a group, and tries to change the owner's grant", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner second = new TestSigner("bryan2");
            AccessLogBuilder log = new AccessLogBuilder(owner)
                .Must(AccessChange.AddMember("owner", second.Actor), owner);
            string removeOne = log.Try(AccessChange.RemoveMember("owner", owner.Actor), second);
            string removeLast = log.Try(AccessChange.RemoveMember("owner", second.Actor), second);
            log.Must(AccessChange.CreateGroup("keys", "owner", "owner keys"), second)
               .Must(AccessChange.AddMember("keys", owner.Actor), second)
               .Must(AccessChange.AddMember("owner", MemberRef.Group("keys")), second);
            string removeDirectWithNested = log.Try(AccessChange.RemoveMember("owner", second.Actor), second);
            string emptyNested = log.Try(AccessChange.RemoveMember("keys", owner.Actor), owner);
            string revoke = log.Try(AccessChange.Revoke("owner", ResourceName.All), owner);
            string lower = log.Try(AccessChange.Grant("owner", ResourceName.All, BamAccess.Read), owner);
            string same = log.Try(AccessChange.Grant("owner", Bambot, BamAccess.Write), owner);
            string again = log.Try(AccessChange.Grant("owner", Bambot, BamAccess.Write), owner);
            string notMember = log.Try(AccessChange.RemoveMember("keys", second.Actor), owner);
            string unknownGrant = log.Try(AccessChange.Revoke("keys", Bambot), owner);
            return new OwnerOutcome(removeOne, removeLast, removeDirectWithNested, emptyNested, revoke, lower, same, again, notMember, unknownGrant, log.Directory.LevelFor(new[] { owner.Actor }, Other));
        })
        .TheTest
        .ShouldPass<OwnerOutcome>((because, outcome) =>
        {
            because.ItsTrue($"one of two owner keys can be removed ({outcome.RemoveOne})", outcome.RemoveOne == "ok");
            because.ItsTrue($"the last can't ({outcome.RemoveLast})", outcome.RemoveLast == "WouldOrphanOwner");
            because.ItsTrue($"a direct key can go while a nested group still holds one ({outcome.RemoveDirectWithNested})", outcome.RemoveDirectWithNested == "ok");
            because.ItsTrue($"but emptying that nested group would orphan the owner ({outcome.EmptyNested})", outcome.EmptyNested == "WouldOrphanOwner");
            because.ItsTrue($"the owner's Write on bam://* can't be revoked ({outcome.Revoke})", outcome.Revoke == "OwnerGrantFixed");
            because.ItsTrue($"or lowered ({outcome.Lower})", outcome.Lower == "OwnerGrantFixed");
            because.ItsTrue($"other owner grants are ordinary ({outcome.Same})", outcome.Same == "ok");
            because.ItsTrue($"a grant already in place is refused ({outcome.Again})", outcome.Again == "SameGrant");
            because.ItsTrue($"removing a non-member is refused ({outcome.NotMember})", outcome.NotMember == "NotAMember");
            because.ItsTrue($"revoking a grant that isn't there is refused ({outcome.UnknownGrant})", outcome.UnknownGrant == "UnknownGrant");
            because.ItsTrue($"the remaining owner key still holds Write everywhere ({outcome.OwnerLevel})", outcome.OwnerLevel == BamAccess.Write);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseATamperedReorderedOrMisplacedLog()
    {
        When.A<AccessDirectoryShould>("verifies a good log, then copies with a changed byte, two statements swapped, one dropped, another level, a forged signer, a high-S signature and time going back", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner forger = new TestSigner("mallory");
            AccessLogBuilder log = new AccessLogBuilder(owner)
                .Must(AccessChange.CreateGroup("g1", "owner", "one"), owner)
                .Must(AccessChange.AddMember("g1", forger.Actor), owner)
                .Must(AccessChange.Grant("g1", Bambot, BamAccess.Read), owner);
            List<byte[]> good = log.Log.Envelopes.ToList();

            List<byte[]> changed = good.Select(envelope => (byte[])envelope.Clone()).ToList();
            int at = Array.IndexOf(changed[2], (byte)'m', 20);
            changed[2][at] = (byte)'n';
            List<byte[]> swapped = new List<byte[]> { good[0], good[2], good[1], good[3] };
            List<byte[]> dropped = new List<byte[]> { good[0], good[2], good[3] };

            AccessLogBuilder forged = new AccessLogBuilder(owner);
            byte[] fromForger = forged.Sign(AccessChange.CreateGroup("evil", "owner", "x"), forger);
            byte[] wrongKey = ReplaceKey(AccessStatementSigner.Sign(AccessStatementLog.Empty(AccessDirectoryLevel.Dev).Next(AccessChange.Genesis(owner.Actor), owner.Fingerprint, 1), owner.Key), forger);

            AccessEnvelope decoded = AccessEnvelopeCodec.Decode(log.Sign(AccessChange.CreateGroup("g8", "owner", "x"), owner)).Value!;
            byte[] highS = AccessEnvelopeCodec.Encode(decoded with { Signature = HighS(decoded.Signature) });

            AccessLogBuilder clock = new AccessLogBuilder(owner);
            clock.Time -= 10;
            byte[] back = clock.Sign(AccessChange.CreateGroup("late", "owner", "x"), owner);

            return new TamperOutcome(
                AccessLogBuilder.Describe(AccessStatementLog.Load(good, AccessDirectoryLevel.Dev, owner.Fingerprint)),
                AccessLogBuilder.Describe(AccessStatementLog.Load(changed, AccessDirectoryLevel.Dev, owner.Fingerprint)),
                AccessLogBuilder.Describe(AccessStatementLog.Load(swapped, AccessDirectoryLevel.Dev, owner.Fingerprint)),
                AccessLogBuilder.Describe(AccessStatementLog.Load(dropped, AccessDirectoryLevel.Dev, owner.Fingerprint)),
                AccessLogBuilder.Describe(AccessStatementLog.Load(good, AccessDirectoryLevel.Test, owner.Fingerprint)),
                AccessLogBuilder.Describe(forged.Log.Append(fromForger)),
                AccessLogBuilder.Describe(AccessStatementLog.Empty(AccessDirectoryLevel.Dev).Append(wrongKey)),
                AccessLogBuilder.Describe(AccessStatementLog.Load(good.Take(4).Append(highS).ToList(), AccessDirectoryLevel.Dev, owner.Fingerprint)),
                AccessLogBuilder.Describe(clock.Log.Append(back)),
                AccessLogBuilder.Describe(AccessStatementLog.Load(good, AccessDirectoryLevel.Dev, owner.Fingerprint, 3)),
                AccessLogBuilder.Describe(AccessStatementLog.Load(new List<byte[]> { new byte[] { 1, 2, 3 } }, AccessDirectoryLevel.Dev, owner.Fingerprint)));
        })
        .TheTest
        .ShouldPass<TamperOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the good log verifies ({outcome.Good})", outcome.Good == "ok");
            because.ItsTrue($"a changed byte is caught at that statement ({outcome.Changed})", outcome.Changed is "BadSignature@2" or "Malformed@2");
            because.ItsTrue($"swapped statements are caught ({outcome.Swapped})", outcome.Swapped == "WrongSeq@1");
            because.ItsTrue($"a dropped statement is caught ({outcome.Dropped})", outcome.Dropped == "WrongSeq@1");
            because.ItsTrue($"a dev log isn't a test log ({outcome.OtherLevel})", outcome.OtherLevel == "WrongDirectory@0");
            because.ItsTrue($"a key that isn't the owner's can't create groups the owner manages ({outcome.Forger})", outcome.Forger == "NotAManager");
            because.ItsTrue($"an envelope whose key isn't the signer is refused ({outcome.WrongKey})", outcome.WrongKey == "WrongSignerKey");
            because.ItsTrue($"a high-S signature is refused ({outcome.HighS})", outcome.HighS == "NonCanonicalSignature@4");
            because.ItsTrue($"time going back is refused ({outcome.Back})", outcome.Back == "TimeWentBack");
            because.ItsTrue($"a log over the host's limit is refused ({outcome.TooLong})", outcome.TooLong == "TooManyStatements@3");
            because.ItsTrue($"junk is malformed ({outcome.Junk})", outcome.Junk == "Malformed@0");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void PlaceGenesisFirstAndOnlyFirstSignedByTheOwnersKey()
    {
        When.A<AccessDirectoryShould>("tries genesis signed by another key, a second genesis, and an ordinary statement first", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner other = new TestSigner("mallory");
            AccessStatementLog empty = AccessStatementLog.Empty(AccessDirectoryLevel.Dev);
            byte[] wrongSigner = AccessStatementSigner.Sign(empty.Next(AccessChange.Genesis(owner.Actor), other.Fingerprint, 1), other.Key);
            byte[] notGenesis = AccessStatementSigner.Sign(empty.Next(AccessChange.CreateGroup("g", "owner", "g"), owner.Fingerprint, 1), owner.Key);
            AccessLogBuilder log = new AccessLogBuilder(owner);
            return new GenesisOutcome(
                AccessLogBuilder.Describe(empty.Append(wrongSigner)),
                AccessLogBuilder.Describe(AccessStatementLog.Empty(AccessDirectoryLevel.Dev).Append(notGenesis)),
                log.Try(AccessChange.Genesis(owner.Actor), owner),
                log.Directory.Group("owner")?.ManagedBy,
                log.Directory.Grants.Count);
        })
        .TheTest
        .ShouldPass<GenesisOutcome>((because, outcome) =>
        {
            because.ItsTrue($"genesis signed by a key that isn't the named owner's is refused ({outcome.WrongSigner})", outcome.WrongSigner == "GenesisSigner");
            because.ItsTrue($"a log can't start without genesis ({outcome.NotGenesis})", outcome.NotGenesis == "GenesisOutOfPlace");
            because.ItsTrue($"a second genesis is refused ({outcome.Second})", outcome.Second == "GenesisOutOfPlace");
            because.ItsTrue($"genesis makes the owner group manage itself ({outcome.OwnerManagedBy})", outcome.OwnerManagedBy == "owner");
            because.ItsTrue($"with one grant, Write on bam://* ({outcome.Grants})", outcome.Grants == 1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void SpellEachNameAndStatementOneWay()
    {
        When.A<AccessDirectoryShould>("parses resource names and member refs in good and bad spellings, and decodes payloads changed in ways a reader must refuse", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            string[] goodResources = { "bam://*", "bam://bambot", "bam://bambot/service/AgentService/Pause", "bam://bam-toolkit.sh/admin" };
            string[] badResources = { "bam://", "bam://Bambot", "bam://bambot/", "bam://bambot//x", "bam://bambot/./x", "bam://bambot/../x", "bam://bambot/a%20b", "bam://bambot?x", "http://bambot", "bam://*/x", "bam://bambot/a/b/c/d/e/f/g/h/i" };
            string[] goodMembers = { "account:bryan", "actor:bambot@" + owner.Fingerprint, "group:bambot/operators" };
            string[] badMembers = { "account:Bryan", "actor:bambot@" + owner.Fingerprint.ToUpperInvariant(), "actor:bambot", "actor:a@b@" + owner.Fingerprint, "group:a/b/c/d/e", "group:", "user:bryan", "group:A" };
            AccessStatement statement = new AccessStatement(AccessDirectoryLevel.Dev, 1, new string('a', 64), AccessChange.Grant("g", Pause, BamAccess.Execute), 5, owner.Fingerprint);
            string text = Encoding.UTF8.GetString(AccessStatementCodec.Encode(statement).Value!);
            string[] badPayloads =
            {
                text.Replace("seq:1", "seq:01"),
                text.Replace("level:execute", "level:Execute"),
                text.Replace("op:grant\ngroup:g\n", "group:g\nop:grant\n"),
                text + "\nextra:x",
                text + "\n",
                text.Replace("BAM-ACCESS-1", "BAM-ACCESS-2"),
            };
            AccessStatement lineBreak = new AccessStatement(AccessDirectoryLevel.Dev, 1, new string('a', 64), AccessChange.CreateGroup("g", "owner", "two\u2028lines"), 5, owner.Fingerprint);
            return new SpellingOutcome(
                goodResources.Count(value => ResourceName.TryParse(value, out ResourceName? parsed) && parsed!.Value == value),
                badResources.Where(value => ResourceName.TryParse(value, out ResourceName? _)).ToList(),
                ResourceName.Parse("bam://bambot/service/AgentService/Pause").SelfAndAncestors().Select(name => name.Value).ToList(),
                Pause.IsUnder(Bambot) && Pause.IsUnder(ResourceName.All) && !Bambot.IsUnder(Pause) && !ResourceName.Parse("bam://bambotx").IsUnder(Bambot),
                goodMembers.Count(value => MemberRef.TryParse(value, out MemberRef? parsed) && parsed!.ToString() == value),
                badMembers.Where(value => MemberRef.TryParse(value, out MemberRef? _)).ToList(),
                AccessStatementCodec.Decode(Encoding.UTF8.GetBytes(text)).Value == statement,
                badPayloads.Count(payload => !AccessStatementCodec.Decode(Encoding.UTF8.GetBytes(payload)).Succeeded),
                AccessStatementCodec.Encode(lineBreak).Succeeded,
                AccessStatementSigner.FingerprintOf(owner.Key) == PublicKeyFingerprint.Of(owner.Key.ExportSubjectPublicKeyInfoPem()));
        })
        .TheTest
        .ShouldPass<SpellingOutcome>((because, outcome) =>
        {
            because.ItsTrue($"good resource names parse to themselves ({outcome.GoodResources}/4)", outcome.GoodResources == 4);
            because.ItsTrue($"bad ones are refused ({string.Join(" ", outcome.AcceptedBadResources)} accepted)", outcome.AcceptedBadResources.Count == 0);
            because.ItsTrue($"a resource walks up to bam://* ({string.Join(" > ", outcome.Ancestors)})", outcome.Ancestors.SequenceEqual(new[] { "bam://bambot/service/AgentService/Pause", "bam://bambot/service/AgentService", "bam://bambot/service", "bam://bambot", "bam://*" }));
            because.ItsTrue("IsUnder follows segments, not text prefixes", outcome.IsUnderRight);
            because.ItsTrue($"good member refs parse to themselves ({outcome.GoodMembers}/3)", outcome.GoodMembers == 3);
            because.ItsTrue($"bad ones are refused ({string.Join(" ", outcome.AcceptedBadMembers)} accepted)", outcome.AcceptedBadMembers.Count == 0);
            because.ItsTrue("a statement decodes back to itself", outcome.RoundTrips);
            because.ItsTrue($"each payload in another spelling is refused ({outcome.RefusedPayloads}/6)", outcome.RefusedPayloads == 6);
            because.ItsTrue("a description with a line separator can't be encoded", !outcome.LineBreakEncodes);
            because.ItsTrue("a signer's fingerprint is the one actor admission uses (PublicKeyFingerprint)", outcome.FingerprintsAgree);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAStatementChainedToAnOldHeadOrCarryingAnotherStatementsSignature()
    {
        When.A<AccessDirectoryShould>("appends a statement whose prev isn't the head, and one carrying the owner's valid signature over a different statement", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            AccessLogBuilder log = new AccessLogBuilder(owner)
                .Must(AccessChange.CreateGroup("g1", "owner", "one"), owner);
            AccessStatement next = log.Log.Next(AccessChange.CreateGroup("g2", "owner", "two"), owner.Fingerprint, log.Time++);
            byte[] stale = AccessStatementSigner.Sign(next with { Prev = new string('a', 64) }, owner.Key);

            AccessEnvelope mine = AccessEnvelopeCodec.Decode(log.Sign(AccessChange.CreateGroup("g3", "owner", "three"), owner)).Value!;
            AccessEnvelope other = AccessEnvelopeCodec.Decode(log.Sign(AccessChange.CreateGroup("g4", "owner", "four"), owner)).Value!;
            byte[] borrowed = AccessEnvelopeCodec.Encode(mine with { Signature = other.Signature });

            string stalePrev = AccessLogBuilder.Describe(log.Log.Append(stale));
            string borrowedSignature = AccessLogBuilder.Describe(log.Log.Append(borrowed));
            return new ChainOutcome(stalePrev, borrowedSignature, log.Directory.Group("g2") is null && log.Directory.Group("g3") is null);
        })
        .TheTest
        .ShouldPass<ChainOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a statement whose prev isn't the head is refused ({outcome.StalePrev})", outcome.StalePrev == "WrongPrev");
            because.ItsTrue($"a valid signature over another statement is refused ({outcome.BorrowedSignature})", outcome.BorrowedSignature == "BadSignature");
            because.ItsTrue("neither refused statement changed the directory", outcome.DirectoryUnchanged);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseALogWithNoGenesisOrAnotherOwner()
    {
        When.A<AccessDirectoryShould>("loads an empty log, and a log a different key started, against the expected owner", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner stranger = new TestSigner("mallory");
            AccessLogBuilder theirs = new AccessLogBuilder(stranger).Must(AccessChange.CreateGroup("g1", "owner", "one"), stranger);
            AccessLogBuilder mine = new AccessLogBuilder(owner).Must(AccessChange.CreateGroup("g1", "owner", "one"), owner);
            return new GenesisOwnerOutcome(
                AccessLogBuilder.Describe(AccessStatementLog.Load(new List<byte[]>(), AccessDirectoryLevel.Dev, owner.Fingerprint)),
                AccessLogBuilder.Describe(AccessStatementLog.Load(theirs.Log.Envelopes, AccessDirectoryLevel.Dev, owner.Fingerprint)),
                AccessLogBuilder.Describe(AccessStatementLog.Load(mine.Log.Envelopes, AccessDirectoryLevel.Dev, owner.Fingerprint)));
        })
        .TheTest
        .ShouldPass<GenesisOwnerOutcome>((because, outcome) =>
        {
            because.ItsTrue($"an empty log is refused ({outcome.Empty})", outcome.Empty == "NoGenesis@0");
            because.ItsTrue($"a log another key started is refused at genesis ({outcome.Stranger})", outcome.Stranger == "WrongOwner@0");
            because.ItsTrue($"the owner's own log verifies ({outcome.Mine})", outcome.Mine == "ok");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAStatementTooFarAheadOfTheClockSoTheRealTimeStillWorks()
    {
        When.A<AccessDirectoryShould>("appends a statement 10 minutes ahead of the host's clock, one 4 minutes ahead, then one at the real time", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_760_000_100);
            AccessLogBuilder log = new AccessLogBuilder(owner);
            AccessStatementLog target = log.Log;
            byte[] ahead = AccessStatementSigner.Sign(target.Next(AccessChange.CreateGroup("g1", "owner", "one"), owner.Fingerprint, now.ToUnixTimeSeconds() + 600), owner.Key);
            string tooFar = AccessLogBuilder.Describe(target.Append(ahead, now));
            byte[] near = AccessStatementSigner.Sign(target.Next(AccessChange.CreateGroup("g2", "owner", "two"), owner.Fingerprint, now.ToUnixTimeSeconds() + 240), owner.Key);
            string withinSkew = AccessLogBuilder.Describe(target.Append(near, now));
            byte[] real = AccessStatementSigner.Sign(target.Next(AccessChange.CreateGroup("g3", "owner", "three"), owner.Fingerprint, now.ToUnixTimeSeconds() + 250), owner.Key);
            string realTime = AccessLogBuilder.Describe(target.Append(real, now.AddSeconds(250)));
            return new ClockOutcome(tooFar, withinSkew, realTime);
        })
        .TheTest
        .ShouldPass<ClockOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a statement 10 minutes ahead is refused ({outcome.TooFar})", outcome.TooFar == "TimeInFuture");
            because.ItsTrue($"one within the 5-minute skew is accepted ({outcome.WithinSkew})", outcome.WithinSkew == "ok");
            because.ItsTrue($"and a later statement at the real time still appends ({outcome.RealTime})", outcome.RealTime == "ok");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseARequestProofSignatureReplayedAsAStatement()
    {
        When.A<AccessDirectoryShould>("signs a real BAM-REQUEST-PROOF-2 payload with the owner's key, then presents it as an envelope and puts its signature on a valid statement (bam.encryption#81 hand-off)", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            AccessLogBuilder log = new AccessLogBuilder(owner);
            byte[] proof = System.Text.Encoding.UTF8.GetBytes(CanonicalRequest.Compose(2, "https://www.bamapps.net", "POST", "/actor-api/hello", "?lang=en", 1_760_000_050, "3f1c9d0a6b2e4f7a8c1d5e9b0a2f4c6d", CanonicalRequest.BodyDigest(System.Text.Encoding.UTF8.GetBytes("{}"))));
            byte[] signature = AccountKeyDerSignature.Canonicalize(owner.Key.SignData(proof, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence));
            byte[] spki = AccessEnvelopeCodec.Decode(log.Log.Envelopes[0]).Value!.SignerSpki;
            byte[] asEnvelope = AccessEnvelopeCodec.Encode(new AccessEnvelope(proof, signature, spki));
            AccessEnvelope statement = AccessEnvelopeCodec.Decode(log.Sign(AccessChange.CreateGroup("g1", "owner", "one"), owner)).Value!;
            byte[] onStatement = AccessEnvelopeCodec.Encode(statement with { Signature = signature });
            return new ReplayOutcome(AccessLogBuilder.Describe(log.Log.Append(asEnvelope)), AccessLogBuilder.Describe(log.Log.Append(onStatement)), log.Directory.Count);
        })
        .TheTest
        .ShouldPass<ReplayOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a request-proof payload isn't a statement ({outcome.AsEnvelope})", outcome.AsEnvelope == "Malformed");
            because.ItsTrue($"its signature doesn't verify over a statement ({outcome.OnStatement})", outcome.OnStatement == "BadSignature");
            because.ItsTrue("nothing was appended", outcome.Count == 1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void VisitEachGroupOnceWhenGroupsShareParents()
    {
        When.A<AccessDirectoryShould>("puts 20 groups in each of 20 others, a group c in all 20, then adds a member to c and removes it, counting the groups each statement's checks visit", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner member = new TestSigner("ops");
            AccessLogBuilder log = SharedParents(owner, 20);
            int groups = log.Directory.Groups.Count;
            log.Must(AccessChange.AddMember("c", member.Actor), owner);
            long addActor = log.Directory.Visits;
            log.Must(AccessChange.CreateGroup("d", "owner", "d"), owner);
            log.Must(AccessChange.AddMember("c", MemberRef.Group("d")), owner);
            long addGroup = log.Directory.Visits;
            log.Must(AccessChange.RemoveMember("c", MemberRef.Group("d")), owner);
            long removeGroup = log.Directory.Visits;
            return new VisitOutcome(groups, addActor, addGroup, removeGroup);
        })
        .TheTest
        .ShouldPass<VisitOutcome>((because, outcome) =>
        {
            // Without the indexes and memoized walks, adding to c follows 20 x 20 = 400 paths upward alone.
            because.ItsTrue($"adding an actor visits at most each group a few times ({outcome.AddActor} visits, {outcome.Groups} groups)", outcome.AddActor <= 3 * outcome.Groups);
            because.ItsTrue($"adding a group checks cycles and depth with each group visited about once ({outcome.AddGroup} visits)", outcome.AddGroup <= 3 * (outcome.Groups + 1));
            because.ItsTrue($"removing a group visits few groups ({outcome.RemoveGroup} visits)", outcome.RemoveGroup <= 3 * (outcome.Groups + 1));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LoadLogsThatShareParentsAsFastAsFlatOnes()
    {
        When.A<AccessDirectoryShould>("times Load for a 3-group log of add/remove pairs, a flat log, four layers of shared parents, and 40 x 40 shared parents with 1,000 add/remove pairs (set BAM_ACCESS_TIMING=1 to run; bam.protocol#330 round 2)", () => this, _ =>
        {
            if (Environment.GetEnvironmentVariable("BAM_ACCESS_TIMING") != "1")
            {
                return new TimingOutcome(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            }
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner member = new TestSigner("ops");

            AccessLogBuilder pairs = new AccessLogBuilder(owner).Must(AccessChange.CreateGroup("p", "owner", "p"), owner).Must(AccessChange.CreateGroup("q", "owner", "q"), owner);
            while (pairs.Directory.Count < 9_904)
            {
                pairs.Must(AccessChange.AddMember("p", member.Actor), owner).Must(AccessChange.RemoveMember("p", member.Actor), owner);
            }
            AccessLogBuilder flat = new AccessLogBuilder(owner);
            while (flat.Directory.Count < 9_903)
            {
                flat.Must(AccessChange.CreateGroup("f" + flat.Directory.Count, "owner", "f"), owner);
            }
            AccessLogBuilder layers = new AccessLogBuilder(owner);
            for (int layer = 0; layer < 4; layer++)
            {
                for (int i = 0; i < 40; i++)
                {
                    layers.Must(AccessChange.CreateGroup($"l{layer}x{i}", "owner", "l"), owner);
                    if (layer > 0)
                    {
                        for (int above = 0; above < 40; above++)
                        {
                            layers.Must(AccessChange.AddMember($"l{layer - 1}x{above}", MemberRef.Group($"l{layer}x{i}")), owner);
                        }
                    }
                }
            }
            AccessLogBuilder shared = SharedParents(owner, 40);
            shared.Must(AccessChange.CreateGroup("d", "owner", "d"), owner);
            for (int pair = 0; pair < 1_000; pair++)
            {
                shared.Must(AccessChange.AddMember("c", MemberRef.Group("d")), owner).Must(AccessChange.RemoveMember("c", MemberRef.Group("d")), owner);
            }
            // The round-3 security shape: the signer in 2,500 groups, each granted twice on one resource with 8 long segments.
            string segment = new string('s', 120);
            ResourceName longName = ResourceName.Parse("bam://bambot/" + string.Join("/", Enumerable.Repeat(segment, 8)));
            AccessLogBuilder grants = new AccessLogBuilder(owner);
            for (int i = 0; i < 2_500; i++)
            {
                grants.Must(AccessChange.CreateGroup("g" + i, "owner", "g"), owner).Must(AccessChange.AddMember("g" + i, owner.Actor), owner);
            }
            for (int i = 0; grants.Directory.Count < 9_984; i++)
            {
                grants.Must(AccessChange.Grant("g" + (i % 2_500), longName, i < 2_500 ? BamAccess.Read : BamAccess.Execute), owner);
            }
            return new TimingOutcome(true, pairs.Directory.Count, Time(pairs, owner), flat.Directory.Count, Time(flat, owner), layers.Directory.Count, Time(layers, owner), shared.Directory.Count, Time(shared, owner), grants.Directory.Count, Time(grants, owner));
        })
        .TheTest
        .ShouldPass<TimingOutcome>((because, outcome) =>
        {
            if (!outcome.Ran)
            {
                because.ItsTrue("timing runs only with BAM_ACCESS_TIMING=1", true);
                return;
            }
            System.Console.WriteLine($"ACCESS-TIMING pairs {outcome.PairsCount} statements {outcome.PairsMs} ms; flat {outcome.FlatCount} {outcome.FlatMs} ms; four layers of 40 {outcome.LayersCount} {outcome.LayersMs} ms; 40x40 shared with 1,000 pairs {outcome.SharedCount} {outcome.SharedMs} ms; 2,500 groups with long-name grants {outcome.GrantsCount} {outcome.GrantsMs} ms");
            because.ItsTrue($"a flat log loads in about the time of the 3-group log ({outcome.FlatMs} ms vs {outcome.PairsMs} ms)", outcome.FlatMs <= 3 * outcome.PairsMs + 500);
            because.ItsTrue($"four layers of shared parents load in about the time of the 3-group log ({outcome.LayersMs} ms for {outcome.LayersCount})", outcome.LayersMs <= 3 * outcome.PairsMs + 500);
            because.ItsTrue($"40 x 40 shared parents with 1,000 pairs load in about the time of the 3-group log ({outcome.SharedMs} ms for {outcome.SharedCount})", outcome.SharedMs <= 3 * outcome.PairsMs + 500);
            because.ItsTrue($"2,500 groups with grants on a long name load within 2.5x of the 3-group log ({outcome.GrantsMs} ms vs {outcome.PairsMs} ms)", outcome.GrantsMs * 2 <= 5 * outcome.PairsMs + 500);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void EndAuthorityAndAccessWhenAManagerOrAGroupLinkIsRemoved()
    {
        When.A<AccessDirectoryShould>("removes a manager's key, unlinks a nested group, revokes a grant, and removes one of a key's two handles, checking authority and levels after each", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner manager = new TestSigner("mia");
            using TestSigner nested = new TestSigner("nia");
            using TestSigner twice = new TestSigner("zoe");
            using TestSigner someone = new TestSigner("sam");
            ResourceName pause = ResourceName.Parse("bam://bambot/service/AgentService/Pause");
            AccessLogBuilder log = new AccessLogBuilder(owner)
                .Must(AccessChange.CreateGroup("admins", "owner", "admins"), owner)
                .Must(AccessChange.AddMember("admins", manager.Actor), owner);
            log.Must(AccessChange.CreateGroup("team", "admins", "team"), manager);
            string managerBefore = log.Try(AccessChange.AddMember("team", someone.Actor), manager);
            log.Must(AccessChange.RemoveMember("admins", manager.Actor), owner);
            string managerAfter = log.Try(AccessChange.AddMember("team", MemberRef.Account("acct1")), manager);

            log.Must(AccessChange.CreateGroup("parent", "owner", "parent"), owner)
                .Must(AccessChange.Grant("parent", ResourceName.Parse("bam://bambot"), BamAccess.Execute), owner)
                .Must(AccessChange.CreateGroup("child", "owner", "child"), owner)
                .Must(AccessChange.AddMember("child", nested.Actor), owner)
                .Must(AccessChange.AddMember("parent", MemberRef.Group("child")), owner);
            log.Must(AccessChange.CreateGroup("ward", "parent", "ward"), nested);
            BamAccess linkedLevel = log.Directory.LevelFor(new[] { nested.Actor }, pause);
            string linkedAuthority = log.Try(AccessChange.AddMember("ward", someone.Actor), nested);
            log.Must(AccessChange.RemoveMember("parent", MemberRef.Group("child")), owner);
            BamAccess unlinkedLevel = log.Directory.LevelFor(new[] { nested.Actor }, pause);
            string unlinkedAuthority = log.Try(AccessChange.RemoveMember("ward", someone.Actor), nested);

            log.Must(AccessChange.AddMember("parent", MemberRef.Group("child")), owner);
            BamAccess relinked = log.Directory.LevelFor(new[] { nested.Actor }, pause);
            log.Must(AccessChange.Revoke("parent", ResourceName.Parse("bam://bambot")), owner);
            BamAccess revoked = log.Directory.LevelFor(new[] { nested.Actor }, pause);

            MemberRef first = MemberRef.Actor("zoe-laptop", twice.Fingerprint);
            MemberRef second = MemberRef.Actor("zoe-phone", twice.Fingerprint);
            log.Must(AccessChange.AddMember("admins", first), owner).Must(AccessChange.AddMember("admins", second), owner);
            log.Must(AccessChange.RemoveMember("admins", first), owner);
            string oneHandleLeft = log.Try(AccessChange.AddMember("team", MemberRef.Account("acct2")), twice);
            log.Must(AccessChange.RemoveMember("admins", second), owner);
            string noHandleLeft = log.Try(AccessChange.AddMember("team", MemberRef.Account("acct3")), twice);
            return new RemovalOutcome(managerBefore, managerAfter, linkedLevel, linkedAuthority, unlinkedLevel, unlinkedAuthority, relinked, revoked, oneHandleLeft, noHandleLeft);
        })
        .TheTest
        .ShouldPass<RemovalOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a manager can sign while in the managing group ({outcome.ManagerBefore})", outcome.ManagerBefore == "ok");
            because.ItsTrue($"and can't once removed ({outcome.ManagerAfter})", outcome.ManagerAfter == "NotAManager");
            because.ItsTrue($"a nested group's member holds the parent's grant ({outcome.LinkedLevel}) and its authority ({outcome.LinkedAuthority})", outcome.LinkedLevel == BamAccess.Execute && outcome.LinkedAuthority == "ok");
            because.ItsTrue($"unlinking ends the level ({outcome.UnlinkedLevel})", outcome.UnlinkedLevel == BamAccess.Denied);
            because.ItsTrue($"and the authority ({outcome.UnlinkedAuthority})", outcome.UnlinkedAuthority == "NotAManager");
            because.ItsTrue($"relinked, the level returns ({outcome.Relinked}); revoked, it ends ({outcome.Revoked})", outcome.Relinked == BamAccess.Execute && outcome.Revoked == BamAccess.Denied);
            because.ItsTrue($"a key listed under two handles still manages after one is removed ({outcome.OneHandleLeft})", outcome.OneHandleLeft == "ok");
            because.ItsTrue($"and doesn't after both are ({outcome.NoHandleLeft})", outcome.NoHandleLeft == "NotAManager");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ForgetASignersGroupsWhenItsOwnStatementChangesThem()
    {
        When.A<AccessDirectoryShould>("loads a log where the owner leaves the group that manages 'team', then signs a change to 'team'", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner someone = new TestSigner("sam");
            AccessLogBuilder log = new AccessLogBuilder(owner)
                .Must(AccessChange.CreateGroup("admins", "owner", "admins"), owner)
                .Must(AccessChange.AddMember("admins", owner.Actor), owner)
                .Must(AccessChange.CreateGroup("team", "admins", "team"), owner)
                .Must(AccessChange.AddMember("team", someone.Actor), owner)
                .Must(AccessChange.RemoveMember("admins", owner.Actor), owner);
            byte[] afterLeaving = log.Sign(AccessChange.RemoveMember("team", someone.Actor), owner);
            List<byte[]> envelopes = log.Log.Envelopes.Append(afterLeaving).ToList();
            return AccessLogBuilder.Describe(AccessStatementLog.Load(envelopes, AccessDirectoryLevel.Dev, owner.Fingerprint));
        })
        .TheTest
        .ShouldPass<string>((because, outcome) =>
        {
            because.ItsTrue($"once out of 'admins', the owner's key can't change 'team', even in a log loaded in one pass ({outcome})", outcome == "NotAManager@6");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAStrangersStatementAfterTheOwnersInALogLoadedInOnePass()
    {
        When.A<AccessDirectoryShould>("loads a log where the owner creates a group, then a key outside 'owner' signs a statement adding itself to 'owner'", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner stranger = new TestSigner("mallory");
            AccessLogBuilder log = new AccessLogBuilder(owner)
                .Must(AccessChange.CreateGroup("team", "owner", "team"), owner);
            byte[] strangers = log.Sign(AccessChange.AddMember("owner", stranger.Actor), stranger);
            List<byte[]> envelopes = log.Log.Envelopes.Append(strangers).ToList();
            return AccessLogBuilder.Describe(AccessStatementLog.Load(envelopes, AccessDirectoryLevel.Dev, owner.Fingerprint));
        })
        .TheTest
        .ShouldPass<string>((because, outcome) =>
        {
            because.ItsTrue($"the stranger's statement is refused even right after one the owner signed ({outcome})", outcome == "NotAManager@2");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LowerAGrantWhenTheSameGroupIsGrantedLessOnTheSameResource()
    {
        When.A<AccessDirectoryShould>("grants a group Write on a resource, keeps that directory, then grants the same group Read on the same resource", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            using TestSigner member = new TestSigner("sam");
            AccessLogBuilder log = new AccessLogBuilder(owner)
                .Must(AccessChange.CreateGroup("team", "owner", "team"), owner)
                .Must(AccessChange.AddMember("team", member.Actor), owner)
                .Must(AccessChange.Grant("team", Service, BamAccess.Write), owner);
            AccessDirectory before = log.Directory;
            log.Must(AccessChange.Grant("team", Service, BamAccess.Read), owner);
            return new LoweredGrantOutcome(log.Directory.LevelFor(new[] { member.Actor }, Service), before.LevelFor(new[] { member.Actor }, Service));
        })
        .TheTest
        .ShouldPass<LoweredGrantOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the lowered grant replaces the old one ({outcome.After})", outcome.After == BamAccess.Read);
            because.ItsTrue($"a directory held from before the change keeps its own level ({outcome.Before})", outcome.Before == BamAccess.Write);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void CheckAGrantAgainstEachAncestorOnce()
    {
        When.A<AccessDirectoryShould>("puts the owner's key in 100 groups, grants each on a long resource, then times one more grant by counting lookups", () => this, _ =>
        {
            using TestSigner owner = new TestSigner("bryan");
            ResourceName deep = ResourceName.Parse("bam://bambot/service/a/b/c/d/e/f");
            AccessLogBuilder log = new AccessLogBuilder(owner);
            for (int i = 0; i < 100; i++)
            {
                log.Must(AccessChange.CreateGroup("g" + i, "owner", "g"), owner)
                    .Must(AccessChange.AddMember("g" + i, owner.Actor), owner)
                    .Must(AccessChange.Grant("g" + i, deep, BamAccess.Read), owner);
            }
            log.Must(AccessChange.Grant("g0", deep, BamAccess.Execute), owner);
            return new LookupOutcome(log.Directory.GroupsOfKey(owner.Fingerprint).Count, deep.SelfAndAncestors().Count(), log.Directory.GrantLookups);
        })
        .TheTest
        .ShouldPass<LookupOutcome>((because, outcome) =>
        {
            // Checking every group at every ancestor would take groups x ancestors = about 1,000 lookups here.
            because.ItsTrue($"one grant costs about one lookup per group, not one per group per ancestor ({outcome.Lookups} lookups, {outcome.Groups} groups, {outcome.Ancestors} ancestors)", outcome.Lookups <= outcome.Groups + 2 * outcome.Ancestors);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static AccessLogBuilder SharedParents(TestSigner owner, int width)
    {
        AccessLogBuilder log = new AccessLogBuilder(owner);
        for (int i = 0; i < width; i++)
        {
            log.Must(AccessChange.CreateGroup("a" + i, "owner", "a"), owner);
            log.Must(AccessChange.CreateGroup("b" + i, "owner", "b"), owner);
        }
        log.Must(AccessChange.CreateGroup("c", "owner", "c"), owner);
        for (int b = 0; b < width; b++)
        {
            for (int a = 0; a < width; a++)
            {
                log.Must(AccessChange.AddMember("a" + a, MemberRef.Group("b" + b)), owner);
            }
            log.Must(AccessChange.AddMember("b" + b, MemberRef.Group("c")), owner);
        }
        return log;
    }

    private static long Time(AccessLogBuilder log, TestSigner owner)
    {
        IReadOnlyList<byte[]> envelopes = log.Log.Envelopes;
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        AccessLogResult result = AccessStatementLog.Load(envelopes, AccessDirectoryLevel.Dev, owner.Fingerprint);
        watch.Stop();
        return result.Verified ? watch.ElapsedMilliseconds : throw new InvalidOperationException($"The timing log didn't verify: {result.Refusal!.Code} at {result.Refusal.Seq}");
    }

    private static byte[] ReplaceKey(byte[] envelope, TestSigner other)
    {
        AccessEnvelope decoded = AccessEnvelopeCodec.Decode(envelope).Value!;
        return AccessEnvelopeCodec.Encode(decoded with { SignerSpki = other.Key.ExportSubjectPublicKeyInfo() });
    }

    // The same signature with S replaced by n - S: it still verifies, but isn't the one canonical form.
    private static byte[] HighS(byte[] der)
    {
        System.Numerics.BigInteger order = System.Numerics.BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.HexNumber);
        Org.BouncyCastle.Asn1.Asn1Sequence sequence = Org.BouncyCastle.Asn1.Asn1Sequence.GetInstance(der);
        Org.BouncyCastle.Math.BigInteger r = Org.BouncyCastle.Asn1.DerInteger.GetInstance(sequence[0]).Value;
        Org.BouncyCastle.Math.BigInteger s = Org.BouncyCastle.Asn1.DerInteger.GetInstance(sequence[1]).Value;
        Org.BouncyCastle.Math.BigInteger n = new Org.BouncyCastle.Math.BigInteger(order.ToString());
        return new Org.BouncyCastle.Asn1.DerSequence(new Org.BouncyCastle.Asn1.DerInteger(r), new Org.BouncyCastle.Asn1.DerInteger(n.Subtract(s))).GetEncoded();
    }

    private sealed record LoweredGrantOutcome(BamAccess After, BamAccess Before);

    private sealed record NestingOutcome(List<string> AgentGroups, BamAccess Pause, BamAccess Admin, BamAccess Other, BamAccess OwnerOther, BamAccess Outsider, BamAccess OtherKey, BamAccess GroupAsPrincipal, BamAccess Nobody);

    private sealed record DepthOutcome(string Fourth, string Loop, string Self, string Fifth, string TallUnderThird, string TallUnderSecond, string Unknown);

    private sealed record AuthorityOutcome(string OperatorAddsSelf, string AdminCreates, string AdminAdds, string AdminGrantsInside, string AdminGrantsOutside, string AdminGrantsEverything, string AdminChangesOperators, string AdminCreatesUnderOwner, string HelperOutsiderRevoke, BamAccess NewcomerLevel);

    private sealed record OwnerOutcome(string RemoveOne, string RemoveLast, string RemoveDirectWithNested, string EmptyNested, string Revoke, string Lower, string Same, string Again, string NotMember, string UnknownGrant, BamAccess OwnerLevel);

    private sealed record RemovalOutcome(string ManagerBefore, string ManagerAfter, BamAccess LinkedLevel, string LinkedAuthority, BamAccess UnlinkedLevel, string UnlinkedAuthority, BamAccess Relinked, BamAccess Revoked, string OneHandleLeft, string NoHandleLeft);

    private sealed record LookupOutcome(int Groups, int Ancestors, long Lookups);

    private sealed record VisitOutcome(int Groups, long AddActor, long AddGroup, long RemoveGroup);

    private sealed record TimingOutcome(bool Ran, long PairsCount, long PairsMs, long FlatCount, long FlatMs, long LayersCount, long LayersMs, long SharedCount, long SharedMs, long GrantsCount, long GrantsMs);

    private sealed record GenesisOwnerOutcome(string Empty, string Stranger, string Mine);

    private sealed record ClockOutcome(string TooFar, string WithinSkew, string RealTime);

    private sealed record ReplayOutcome(string AsEnvelope, string OnStatement, long Count);

    private sealed record ChainOutcome(string StalePrev, string BorrowedSignature, bool DirectoryUnchanged);

    private sealed record TamperOutcome(string Good, string Changed, string Swapped, string Dropped, string OtherLevel, string Forger, string WrongKey, string HighS, string Back, string TooLong, string Junk);

    private sealed record GenesisOutcome(string WrongSigner, string NotGenesis, string Second, string? OwnerManagedBy, int Grants);

    private sealed record SpellingOutcome(int GoodResources, List<string> AcceptedBadResources, List<string> Ancestors, bool IsUnderRight, int GoodMembers, List<string> AcceptedBadMembers, bool RoundTrips, int RefusedPayloads, bool LineBreakEncodes, bool FingerprintsAgree);
}
