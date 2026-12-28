using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// The push rules (bam.protocol#252, part C slice C3): how a domain judges a pushed chain against the one it accepted,
/// and how a recovery passkey's <c>settle</c> entry decides a fork (D4). Every chain shares one start: a laptop's genesis,
/// a phone added at seq 1, and a recovery passkey listed at seq 2. The two branches write seq 3.
/// </summary>
[UnitTestMenu("AccountKeyChainPush Should", Selector = "akpush")]
public class AccountKeyChainPushShould : UnitTestMenuContainer
{
    private const long Since = 1764633600;

    [UnitTest]
    public void JudgeAChainThatOnlyDiffersInLength()
    {
        When.A<AccountKeyChainPushShould>("judges the same chain, a longer one, a shorter one, and a first push",
            () => this,
            _ =>
            {
                using Family family = new Family();
                AccountChainBuilder held = family.Held();
                AccountChainBuilder longer = held.Fork(held.Envelopes.Count).Add(Link("longer"), family.Laptop);
                AccountKeyChainPush judge = family.Judge();
                return new LengthOutcome(
                    Describe(judge.Judge(held.Chain, held.Chain)),
                    Describe(judge.Judge(held.Chain, longer.Chain)),
                    Describe(judge.Judge(longer.Chain, held.Chain)),
                    Describe(judge.Judge(new AccountKeyChain(Array.Empty<byte[]>()), held.Chain)));
            })
            .TheTest
            .ShouldPass<LengthOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the same chain is already held ({outcome.Same})", outcome.Same == "AlreadyHeld");
                because.ItsTrue($"a longer one extends it from the first new seq ({outcome.Longer})", outcome.Longer == "Extended@4");
                because.ItsTrue($"a shorter one is behind ({outcome.Shorter})", outcome.Shorter == "Behind");
                because.ItsTrue($"a first push extends from genesis ({outcome.First})", outcome.First == "Extended@0");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAPushedChainThatDoesNotVerify()
    {
        When.A<AccountKeyChainPushShould>("pushes a chain with a bad prev and three bad settle entries",
            () => this,
            _ =>
            {
                using Family family = new Family();
                AccountChainBuilder held = family.Held();
                AccountKeyChainPush judge = family.Judge();
                AccountChainBuilder badPrev = family.Start().Add(Link("bad prev"), family.Laptop, prev: AccountChainBuilder.Tag("not the hash"));
                AccountChainBuilder deviceSettle = family.Pushed().Add(new SettleOperation(3, family.HeldHash(held)), family.Laptop);
                AccountChainBuilder lateFork = family.Pushed().AddPasskey(new SettleOperation(4, family.HeldHash(held)), family.Passkey);
                AccountChainBuilder pushed = family.Pushed();
                AccountChainBuilder ownEntry = pushed.Fork(4).AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(pushed.Envelopes[3])), family.Passkey);
                return new RefusedOutcome(
                    Describe(judge.Judge(held.Chain, badPrev.Chain)),
                    Describe(judge.Judge(held.Chain, deviceSettle.Chain)),
                    Describe(judge.Judge(held.Chain, lateFork.Chain)),
                    Describe(judge.Judge(held.Chain, ownEntry.Chain)));
            })
            .TheTest
            .ShouldPass<RefusedOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a pushed chain that doesn't verify is refused with the verifier's code ({outcome.BadPrev})", outcome.BadPrev == "BadPrev@3");
                because.ItsTrue($"only a recovery passkey settles ({outcome.DeviceSettle})", outcome.DeviceSettle == "BadSettle@4");
                because.ItsTrue($"a settle names a fork before its own seq ({outcome.LateFork})", outcome.LateFork == "BadSettle@4");
                because.ItsTrue($"a settle can't discard its own chain's entry ({outcome.OwnEntry})", outcome.OwnEntry == "BadSettle@4");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReportARemovedKeyRewritingHistoryAsConflictBelowHead()
    {
        When.A<AccountKeyChainPushShould>("holds a chain where the phone removed the laptop at seq 3, and gets the laptop's own seq 3",
            () => this,
            _ =>
            {
                using Family family = new Family();
                AccountChainBuilder held = family.Start().Add(new RemoveDeviceOperation(family.Laptop.Fingerprint, AccountKeyRemovalReason.Compromised, Since), family.Phone);
                AccountChainBuilder pushed = family.Start().Add(Link("stolen laptop"), family.Laptop);
                AccountKeyPushResult result = family.Judge().Judge(held.Chain, pushed.Chain);
                AccountKeyPushResult.ConflictBelowHead? conflict = result as AccountKeyPushResult.ConflictBelowHead;
                return new ConflictOutcome(Describe(result), conflict?.Signer == family.Laptop.Fingerprint,
                    conflict?.EnvelopeHash == AccountKeyEnvelopeCodec.Hash(pushed.Envelopes[3]), result.Accepted);
            })
            .TheTest
            .ShouldPass<ConflictOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the replay is a conflict below the head, not a fork ({outcome.Result})", outcome.Result == "ConflictBelowHead@3");
                because.ItsTrue("it names the removed laptop as the signer", outcome.NamesLaptop);
                because.ItsTrue("and the pushed entry's hash", outcome.NamesPushedEntry);
                because.ItsTrue("and the domain keeps its chain", !outcome.Accepted);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReportTwoCurrentDevicesWritingTheSameSeqAsAFork()
    {
        When.A<AccountKeyChainPushShould>("holds the laptop's seq 3 and gets the phone's seq 3",
            () => this,
            _ =>
            {
                using Family family = new Family();
                AccountChainBuilder held = family.Held();
                AccountChainBuilder pushed = family.Pushed();
                AccountKeyPushResult result = family.Judge().Judge(held.Chain, pushed.Chain);
                AccountKeyPushResult.Fork? fork = result as AccountKeyPushResult.Fork;
                return new ForkOutcome(Describe(result),
                    fork?.HeldBranch.SequenceEqual(new[] { family.HeldHash(held) }) ?? false,
                    fork?.PushedBranch.SequenceEqual(new[] { AccountKeyEnvelopeCodec.Hash(pushed.Envelopes[3]) }) ?? false,
                    result.Accepted);
            })
            .TheTest
            .ShouldPass<ForkOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the chains fork at seq 3 ({outcome.Result})", outcome.Result == "Fork@3");
                because.ItsTrue("the held branch is the laptop's entry", outcome.HeldBranch);
                because.ItsTrue("the pushed branch is the phone's entry", outcome.PushedBranch);
                because.ItsTrue("and the domain keeps its chain until the fork is settled", !outcome.Accepted);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SettleAForkWithARecoveryPasskeyBothBranchesListed()
    {
        When.A<AccountKeyChainPushShould>("gets the phone's branch with the recovery passkey's settle discarding the laptop's seq 3",
            () => this,
            _ =>
            {
                using Family family = new Family();
                AccountChainBuilder held = family.Held();
                AccountChainBuilder pushed = family.Pushed().AddPasskey(new SettleOperation(3, family.HeldHash(held)), family.Passkey);
                AccountKeyChainPush judge = family.Judge();
                AccountKeyPushResult result = judge.Judge(held.Chain, pushed.Chain);
                AccountKeyPushResult.Settled? settled = result as AccountKeyPushResult.Settled;
                return new SettledOutcome(Describe(result), settled?.State.HeadSeq ?? -1,
                    settled?.DiscardedBranch.SequenceEqual(new[] { family.HeldHash(held) }) ?? false, result.Accepted,
                    Describe(judge.Judge(pushed.Chain, held.Chain)));
            })
            .TheTest
            .ShouldPass<SettledOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the fork is settled ({outcome.Result})", outcome.Result == "Settled@3");
                because.ItsTrue($"the new state is the pushed chain's head ({outcome.HeadSeq})", outcome.HeadSeq == 4);
                because.ItsTrue("the laptop's entry is the discarded branch", outcome.Discarded);
                because.ItsTrue("and the domain replaces its chain: the one lawful rewind", outcome.Accepted);
                because.ItsTrue($"pushing the discarded branch back is a fork, not a rewind ({outcome.DiscardedPushedBack})", outcome.DiscardedPushedBack == "Fork@3");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NotSettleWithAPasskeyTheBranchesDoNotShare()
    {
        When.A<AccountKeyChainPushShould>("tries settles by a passkey added on the pushed branch, re-added there, removed on the held branch, listed by both at the fork, and naming the wrong entry",
            () => this,
            _ =>
            {
                using Family family = new Family();
                using TestRecoveryPasskey thief = new TestRecoveryPasskey();
                AccountChainBuilder held = family.Held();
                string heldHash = family.HeldHash(held);
                AccountKeyChainPush judge = family.Judge(thief);

                AccountChainBuilder ownPasskey = family.Pushed().Add(thief.AddRecovery(), family.Phone).AddPasskey(new SettleOperation(3, heldHash), thief);
                AccountChainBuilder readded = family.Pushed().Add(family.Passkey.RemoveRecovery(), family.Phone).Add(family.Passkey.AddRecovery(), family.Phone)
                    .AddPasskey(new SettleOperation(3, heldHash), family.Passkey);
                AccountChainBuilder heldRemoved = family.Start().Add(family.Passkey.RemoveRecovery(), family.Laptop);
                AccountChainBuilder afterRemoval = family.Pushed().AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(heldRemoved.Envelopes[3])), family.Passkey);
                AccountChainBuilder wrongEntry = family.Pushed().AddPasskey(new SettleOperation(3, AccountChainBuilder.Tag("some other entry")), family.Passkey);
                AccountChainBuilder bothAdded = family.Start().Add(thief.AddRecovery(), family.Laptop);
                AccountChainBuilder bothAddedPushed = family.Start().Add(thief.AddRecovery(), family.Phone)
                    .AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(bothAdded.Envelopes[3])), thief);
                return new UnsharedOutcome(
                    Describe(judge.Judge(held.Chain, ownPasskey.Chain)),
                    Describe(judge.Judge(held.Chain, readded.Chain)),
                    Describe(judge.Judge(heldRemoved.Chain, afterRemoval.Chain)),
                    Describe(judge.Judge(held.Chain, wrongEntry.Chain)),
                    Describe(judge.Judge(bothAdded.Chain, bothAddedPushed.Chain)));
            })
            .TheTest
            .ShouldPass<UnsharedOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a passkey listed only on the pushed branch can't settle in its favour ({outcome.OwnPasskey})", outcome.OwnPasskey == "Fork@3");
                because.ItsTrue($"nor can the shared passkey once the pushed branch removed and re-added it ({outcome.Readded})", outcome.Readded == "Fork@3");
                because.ItsTrue($"but one the held branch removed after the fork still settles it: the passkey is the arbiter ({outcome.HeldRemoved})", outcome.HeldRemoved == "Settled@3");
                because.ItsTrue($"a settle naming another entry settles nothing ({outcome.WrongEntry})", outcome.WrongEntry == "Fork@3");
                because.ItsTrue($"and a passkey both branches listed at the fork itself isn't shared from before it ({outcome.BothAdded})", outcome.BothAdded == "Fork@3");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SettleAForkTheHeldBranchOpenedByRemovingThePushedSigner()
    {
        When.A<AccountKeyChainPushShould>("holds the phone removing the laptop at seq 3, and gets the laptop's seq 3 with the shared passkey's settle",
            () => this,
            _ =>
            {
                using Family family = new Family();
                AccountChainBuilder held = family.Start().Add(new RemoveDeviceOperation(family.Laptop.Fingerprint, AccountKeyRemovalReason.Compromised, Since), family.Phone);
                AccountChainBuilder pushed = family.Start().Add(Link("owner's laptop"), family.Laptop).AddPasskey(new SettleOperation(3, family.HeldHash(held)), family.Passkey);
                return Describe(family.Judge().Judge(held.Chain, pushed.Chain));
            })
            .TheTest
            .ShouldPass<string>((because, _, result) =>
            {
                because.ItsTrue($"the passkey's settle is looked at before the removed laptop's conflict ({result})", result == "Settled@3");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void LetTheFirstSettleWin()
    {
        When.A<AccountKeyChainPushShould>("holds a branch settled by one shared passkey, and gets the discarded branch, a fresh sibling and an earlier fork, each settled by a second shared passkey",
            () => this,
            _ =>
            {
                using Family family = new Family();
                using TestRecoveryPasskey second = new TestRecoveryPasskey();
                AccountChainBuilder start = family.Start().Add(second.AddRecovery(), family.Laptop).Add(Link("shared"), family.Laptop);
                AccountChainBuilder laptop = start.Fork(5).Add(Link("laptop"), family.Laptop);
                AccountChainBuilder phone = start.Fork(5).Add(Link("phone"), family.Phone);
                string laptopHash = AccountKeyEnvelopeCodec.Hash(laptop.Envelopes[5]);
                string phoneHash = AccountKeyEnvelopeCodec.Hash(phone.Envelopes[5]);
                AccountChainBuilder settledLaptop = laptop.Fork(6).AddPasskey(new SettleOperation(5, phoneHash), family.Passkey);
                AccountChainBuilder settledPhone = phone.Fork(6).AddPasskey(new SettleOperation(5, laptopHash), second);
                AccountChainBuilder sibling = start.Fork(5).Add(Link("fresh sibling"), family.Phone).AddPasskey(new SettleOperation(5, laptopHash), second);
                AccountChainBuilder earlier = start.Fork(4).Add(Link("earlier fork"), family.Phone)
                    .AddPasskey(new SettleOperation(4, AccountKeyEnvelopeCodec.Hash(settledLaptop.Envelopes[4])), second);
                AccountKeyChainPush judge = family.Judge(second);
                return new FirstSettleOutcome(
                    Describe(judge.Judge(laptop.Chain, settledPhone.Chain)),
                    Describe(judge.Judge(settledLaptop.Chain, settledPhone.Chain)),
                    Describe(judge.Judge(settledPhone.Chain, settledLaptop.Chain)),
                    Describe(judge.Judge(settledLaptop.Chain, sibling.Chain)),
                    Describe(judge.Judge(laptop.Chain, sibling.Chain)),
                    Describe(judge.Judge(settledLaptop.Chain, earlier.Chain)),
                    Describe(judge.Judge(laptop.Chain, earlier.Chain)));
            })
            .TheTest
            .ShouldPass<FirstSettleOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the second passkey settles a fork nothing settled yet ({outcome.Unsettled})", outcome.Unsettled == "Settled@5");
                because.ItsTrue($"but not one the held branch already settled ({outcome.AgainstSettled})", outcome.AgainstSettled == "Fork@5");
                because.ItsTrue($"whichever side settled first ({outcome.OtherWay})", outcome.OtherWay == "Fork@5");
                because.ItsTrue($"nor through a sibling with a fresh entry at the settled fork ({outcome.Sibling})", outcome.Sibling == "Fork@5");
                because.ItsTrue($"which would settle an unsettled one ({outcome.SiblingUnsettled})", outcome.SiblingUnsettled == "Settled@5");
                because.ItsTrue($"nor through a fork below the settled one ({outcome.EarlierFork})", outcome.EarlierFork == "Fork@4");
                because.ItsTrue($"which would settle an unsettled chain ({outcome.EarlierUnsettled})", outcome.EarlierUnsettled == "Settled@4");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void JudgeEverySettleInOnePass()
    {
        When.A<AccountKeyChainPushShould>("gets a branch with forty settles by a passkey it listed itself, then one by the shared passkey",
            () => this,
            _ =>
            {
                using Family family = new Family();
                using TestRecoveryPasskey thief = new TestRecoveryPasskey();
                AccountChainBuilder held = family.Held();
                AccountChainBuilder onlyThief = family.Pushed().Add(thief.AddRecovery(), family.Phone);
                for (int i = 0; i < 40; i++)
                {
                    onlyThief.AddPasskey(new SettleOperation(3, family.HeldHash(held)), thief);
                }

                AccountChainBuilder thenShared = onlyThief.Fork(onlyThief.Envelopes.Count).AddPasskey(new SettleOperation(3, family.HeldHash(held)), family.Passkey);
                AccountKeyChainPush judge = family.Judge(thief);
                return new ManySettlesOutcome(Describe(judge.Judge(held.Chain, onlyThief.Chain)), Describe(judge.Judge(held.Chain, thenShared.Chain)));
            })
            .TheTest
            .ShouldPass<ManySettlesOutcome>((because, outcome) =>
            {
                because.ItsTrue($"forty settles by a passkey listed after the fork settle nothing ({outcome.OnlyThief})", outcome.OnlyThief == "Fork@3");
                because.ItsTrue($"and they don't hide the shared passkey's settle after them ({outcome.ThenShared})", outcome.ThenShared == "Settled@3");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ThrowWhenTheAcceptedChainDoesNotVerify()
    {
        When.A<AccountKeyChainPushShould>("judges a push against an accepted chain with a bad prev",
            () => this,
            _ =>
            {
                using Family family = new Family();
                AccountChainBuilder broken = family.Start().Add(Link("bad prev"), family.Laptop, prev: AccountChainBuilder.Tag("not the hash"));
                try
                {
                    family.Judge().Judge(broken.Chain, family.Pushed().Chain);
                    return "no exception";
                }
                catch (ArgumentException exception)
                {
                    return exception.ParamName ?? "no param";
                }
            })
            .TheTest
            .ShouldPass<string>((because, _, result) =>
            {
                because.ItsTrue($"a broken accepted record is the host's to repair, so Judge throws naming it ({result})", result == "accepted");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NameASettlingPasskeyByItsRpTagAndCredentialId()
    {
        When.A<AccountKeyChainPushShould>("tries settles by a clone of the passkey's credential id under a fresh salt, by a re-listing at the fork with the thief's key, with a clone's settle already on the held branch, and past a held settle at the fork seq",
            () => this,
            _ =>
            {
                using Family family = new Family();
                using TestRecoveryPasskey clone = new TestRecoveryPasskey(credentialId: family.Passkey.CredentialId);
                using TestRecoveryPasskey sameTag = new TestRecoveryPasskey(credentialId: family.Passkey.CredentialId, salt: family.Passkey.Salt);
                using TestRecoveryPasskey second = new TestRecoveryPasskey();
                AccountChainBuilder held = family.Held();
                string heldHash = family.HeldHash(held);
                AccountKeyChainPush judge = family.Judge(clone, sameTag, second);

                AccountChainBuilder freshSalt = family.Pushed().Add(clone.AddRecovery(), family.Phone).AddPasskey(new SettleOperation(3, heldHash), clone);
                AccountChainBuilder relistedAtFork = family.Start().Add(family.Passkey.RemoveRecovery(), family.Phone).Add(sameTag.AddRecovery(), family.Phone)
                    .AddPasskey(new SettleOperation(3, heldHash), sameTag);
                AccountChainBuilder pushed = family.Pushed();
                AccountChainBuilder heldWithClone = family.Held().Add(clone.AddRecovery(), family.Laptop)
                    .AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(pushed.Envelopes[3])), clone);
                AccountChainBuilder realSettle = family.Pushed().AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(heldWithClone.Envelopes[3])), family.Passkey);
                AccountChainBuilder cloneThenReal = family.Pushed().Add(clone.AddRecovery(), family.Phone).AddPasskey(new SettleOperation(3, heldHash), family.Passkey);
                AccountChainBuilder shared = family.Start().Add(Link("shared"), family.Laptop);
                AccountChainBuilder pushedAt4 = shared.Fork(4).Add(Link("pushed at 4"), family.Phone);
                AccountChainBuilder heldRelisted = shared.Fork(4).Add(family.Passkey.RemoveRecovery(), family.Phone).Add(sameTag.AddRecovery(), family.Phone)
                    .AddPasskey(new SettleOperation(4, AccountKeyEnvelopeCodec.Hash(pushedAt4.Envelopes[4])), sameTag);
                AccountChainBuilder pushedSettles = pushedAt4.Fork(5).AddPasskey(new SettleOperation(4, AccountKeyEnvelopeCodec.Hash(heldRelisted.Envelopes[4])), family.Passkey);
                AccountChainBuilder start = family.Start().Add(second.AddRecovery(), family.Laptop).Add(Link("shared"), family.Laptop);
                AccountChainBuilder settleAtFork = start.Fork(5).AddPasskey(new SettleOperation(4, AccountChainBuilder.Tag("some other entry")), family.Passkey);
                AccountChainBuilder pastSettle = start.Fork(5).Add(Link("phone"), family.Phone)
                    .AddPasskey(new SettleOperation(5, AccountKeyEnvelopeCodec.Hash(settleAtFork.Envelopes[5])), second);
                return new ListingOutcome(
                    Describe(judge.Judge(held.Chain, freshSalt.Chain)),
                    Describe(judge.Judge(held.Chain, relistedAtFork.Chain)),
                    Describe(judge.Judge(heldWithClone.Chain, realSettle.Chain)),
                    Describe(judge.Judge(settleAtFork.Chain, pastSettle.Chain)),
                    Describe(judge.Judge(held.Chain, cloneThenReal.Chain)),
                    Describe(judge.Judge(heldRelisted.Chain, pushedSettles.Chain)));
            })
            .TheTest
            .ShouldPass<ListingOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a passkey's credential id listed again under a fresh salt with another key can't settle ({outcome.FreshSalt})", outcome.FreshSalt == "Fork@3");
                because.ItsTrue($"nor can the same rptag and credential id removed at the fork and re-listed with another key ({outcome.RelistedAtFork})", outcome.RelistedAtFork == "Fork@3");
                because.ItsTrue($"and a clone's settle on the held branch doesn't stop the real passkey settling ({outcome.CloneOnHeld})", outcome.CloneOnHeld == "Settled@3");
                because.ItsTrue($"a held settle at the fork seq itself still wins first ({outcome.SettleAtFork})", outcome.SettleAtFork == "Fork@5");
                because.ItsTrue($"a clone listed on the pushed branch doesn't stop the real passkey's settle there ({outcome.CloneThenReal})", outcome.CloneThenReal == "Settled@3");
                because.ItsTrue($"a held settle by the shared rptag re-listed with the thief's key after the fork doesn't win first ({outcome.HeldRelisted})", outcome.HeldRelisted == "Settled@4");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void JudgeASettleByWhatItsBranchDidBeforeIt()
    {
        When.A<AccountKeyChainPushShould>("pushes a settle followed by the owner removing its passkey, and judges a held settle followed by the same removal",
            () => this,
            _ =>
            {
                using Family family = new Family();
                using TestRecoveryPasskey second = new TestRecoveryPasskey();
                AccountChainBuilder held = family.Held();
                AccountKeyChainPush judge = family.Judge(second);

                AccountChainBuilder settleThenRemove = family.Pushed().AddPasskey(new SettleOperation(3, family.HeldHash(held)), family.Passkey)
                    .Add(family.Passkey.RemoveRecovery(), family.Phone);
                AccountChainBuilder start = family.Start().Add(second.AddRecovery(), family.Laptop);
                AccountChainBuilder phone = start.Fork(4).Add(Link("phone"), family.Phone);
                AccountChainBuilder heldSettleThenRemove = start.Fork(4).Add(Link("laptop"), family.Laptop)
                    .AddPasskey(new SettleOperation(4, AccountKeyEnvelopeCodec.Hash(phone.Envelopes[4])), family.Passkey)
                    .Add(family.Passkey.RemoveRecovery(), family.Laptop);
                AccountChainBuilder phoneSettled = phone.Fork(5).AddPasskey(new SettleOperation(4, AccountKeyEnvelopeCodec.Hash(heldSettleThenRemove.Envelopes[4])), second);
                return new AfterSettleOutcome(
                    Describe(judge.Judge(held.Chain, settleThenRemove.Chain)),
                    Describe(judge.Judge(heldSettleThenRemove.Chain, phoneSettled.Chain)));
            })
            .TheTest
            .ShouldPass<AfterSettleOutcome>((because, outcome) =>
            {
                because.ItsTrue($"removing the passkey after its settle doesn't undo the settle ({outcome.PushedRemovedAfter})", outcome.PushedRemovedAfter == "Settled@3");
                because.ItsTrue($"nor stops a held settle winning first ({outcome.HeldRemovedAfter})", outcome.HeldRemovedAfter == "Fork@4");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReportChainsWithoutACommonGenesisAsAForkAtZero()
    {
        When.A<AccountKeyChainPushShould>("pushes a chain the same laptop started over, and another account's chain",
            () => this,
            _ =>
            {
                using Family family = new Family();
                using TestDevice other = new TestDevice("Other");
                AccountChainBuilder held = family.Held();
                AccountKeyChainPush judge = family.Judge();

                AccountChainBuilder restarted = new AccountChainBuilder(family.Laptop).Add(new AddDeviceOperation(family.Phone.Key, null), family.Laptop)
                    .Add(family.Passkey.AddRecovery(), family.Laptop);
                AccountChainBuilder otherAccount = new AccountChainBuilder(other);
                return new GenesisOutcome(
                    Describe(judge.Judge(held.Chain, restarted.Chain)),
                    Describe(judge.Judge(held.Chain, otherAccount.Chain)));
            })
            .TheTest
            .ShouldPass<GenesisOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the same key starting over forks at genesis ({outcome.Restarted})", outcome.Restarted == "Fork@0");
                because.ItsTrue($"and so does another account's chain ({outcome.OtherAccount})", outcome.OtherAccount == "Fork@0");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SettleOnlyTheForkTheSettleNames()
    {
        When.A<AccountKeyChainPushShould>("pushes a branch forking at seq 4 whose settle names seq 5 with the held entry at 4, and one naming seq 4",
            () => this,
            _ =>
            {
                using Family family = new Family();
                AccountKeyChainPush judge = family.Judge();
                AccountChainBuilder shared = family.Start().Add(Link("shared"), family.Laptop);
                AccountChainBuilder held = shared.Fork(4).Add(Link("held at 4"), family.Laptop);
                string heldHash = AccountKeyEnvelopeCodec.Hash(held.Envelopes[4]);
                AccountChainBuilder pushed = shared.Fork(4).Add(Link("pushed at 4"), family.Phone).Add(Link("pushed at 5"), family.Phone);
                AccountChainBuilder namesLater = pushed.Fork(6).AddPasskey(new SettleOperation(5, heldHash), family.Passkey);
                AccountChainBuilder namesFork = pushed.Fork(6).AddPasskey(new SettleOperation(4, heldHash), family.Passkey);
                return new ForkSeqOutcome(Describe(judge.Judge(held.Chain, namesLater.Chain)), Describe(judge.Judge(held.Chain, namesFork.Chain)));
            })
            .TheTest
            .ShouldPass<ForkSeqOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a settle naming another seq doesn't settle this fork, whatever it discards ({outcome.NamesLater})", outcome.NamesLater == "Fork@4");
                because.ItsTrue($"the same settle naming the fork does ({outcome.NamesFork})", outcome.NamesFork == "Settled@4");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void DecodeOnlyTheOneSpellingOfASettle()
    {
        When.A<AccountKeyChainPushShould>("decodes settle bytes with a fork at genesis, a padded forkseq and a hash in capitals",
            () => this,
            _ =>
            {
                string hash = AccountChainBuilder.Tag("discarded");
                AccountKeyEntry entry = new AccountKeyEntry(AccountChainBuilder.Tag("account"), 5, AccountChainBuilder.Tag("prev"), new SettleOperation(3, hash),
                    AccountKeySigner.Passkey("whoiam.is", new byte[] { 1, 2, 3 }));
                string text = System.Text.Encoding.UTF8.GetString(AccountKeyEntryCodec.Encode(entry).Value!);
                return new SpellingOutcome(
                    Decodes(text),
                    Decodes(text.Replace("forkseq:3\n", "forkseq:0\n", StringComparison.Ordinal)),
                    Decodes(text.Replace("forkseq:3\n", "forkseq:03\n", StringComparison.Ordinal)),
                    Decodes(text.Replace("discarded:" + hash, "discarded:" + hash.ToUpperInvariant(), StringComparison.Ordinal)));
            })
            .TheTest
            .ShouldPass<SpellingOutcome>((because, outcome) =>
            {
                because.ItsTrue("the encoder's own bytes decode", outcome.Original);
                because.ItsTrue("a fork at genesis is refused on the wire", !outcome.GenesisFork);
                because.ItsTrue("so is a forkseq with a leading zero", !outcome.Padded);
                because.ItsTrue("and a discarded hash in capitals", !outcome.UpperHash);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void EncodeASettleEntryInItsOneForm()
    {
        When.A<AccountKeyChainPushShould>("encodes a settle entry, decodes it, and tries a fork at genesis and a hash in capitals",
            () => this,
            _ =>
            {
                string hash = AccountChainBuilder.Tag("discarded");
                AccountKeyEntry entry = new AccountKeyEntry(AccountChainBuilder.Tag("account"), 5, AccountChainBuilder.Tag("prev"), new SettleOperation(3, hash),
                    AccountKeySigner.Passkey("whoiam.is", new byte[] { 1, 2, 3 }));
                AccountKeyCodecResult<byte[]> encoded = AccountKeyEntryCodec.Encode(entry);
                AccountKeyCodecResult<AccountKeyEntry> decoded = AccountKeyEntryCodec.Decode(encoded.Value!);
                SettleOperation? settle = decoded.Value?.Operation as SettleOperation;
                string text = System.Text.Encoding.UTF8.GetString(encoded.Value!);
                return new CodecOutcome(text.Contains("op:settle\nforkseq:3\ndiscarded:" + hash + "\n", StringComparison.Ordinal),
                    settle?.ForkSeq == 3 && settle.DiscardedHash == hash,
                    AccountKeyEntryCodec.Encode(entry with { Operation = new SettleOperation(0, hash) }).Succeeded,
                    AccountKeyEntryCodec.Encode(entry with { Operation = new SettleOperation(3, hash.ToUpperInvariant()) }).Succeeded);
            })
            .TheTest
            .ShouldPass<CodecOutcome>((because, outcome) =>
            {
                because.ItsTrue("the op line is followed by forkseq and discarded, in that order", outcome.Lines);
                because.ItsTrue("it decodes to the same settle", outcome.RoundTrips);
                because.ItsTrue("a fork at genesis can't be named: two branches always share it", !outcome.GenesisFork);
                because.ItsTrue("the hash is lowercase hex only", !outcome.UpperHash);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static bool Decodes(string text) => AccountKeyEntryCodec.Decode(System.Text.Encoding.UTF8.GetBytes(text)).Succeeded;

    private static LinkOperation Link(string label) => new LinkOperation(AccountChainBuilder.Tag("domain " + label), AccountChainBuilder.Tag("handle " + label), "link-nonce-0000000001");

    private static string Describe(AccountKeyPushResult result) => result switch
    {
        AccountKeyPushResult.Extended extended => $"Extended@{extended.FirstNewSeq}",
        AccountKeyPushResult.AlreadyHeld => "AlreadyHeld",
        AccountKeyPushResult.Behind => "Behind",
        AccountKeyPushResult.Refused refused => $"{refused.Code}@{refused.Seq}",
        AccountKeyPushResult.ConflictBelowHead conflict => $"ConflictBelowHead@{conflict.Seq}",
        AccountKeyPushResult.Fork fork => $"Fork@{fork.ForkSeq}",
        AccountKeyPushResult.Settled settled => $"Settled@{settled.ForkSeq}",
        _ => result.GetType().Name,
    };

    /// <summary>A laptop (genesis), a phone added at seq 1, and a recovery passkey the laptop listed at seq 2.</summary>
    private sealed class Family : IDisposable
    {
        private readonly AccountChainBuilder _start;

        public Family()
        {
            Laptop = new TestDevice("Laptop");
            Phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
            Passkey = new TestRecoveryPasskey();
            _start = new AccountChainBuilder(Laptop).Add(new AddDeviceOperation(Phone.Key, null), Laptop).Add(Passkey.AddRecovery(), Laptop);
        }

        public TestDevice Laptop { get; }

        public TestDevice Phone { get; }

        public TestRecoveryPasskey Passkey { get; }

        /// <summary>The shared start, seq 0 to 2.</summary>
        public AccountChainBuilder Start() => _start.Fork(3);

        /// <summary>The held branch: the laptop's link at seq 3.</summary>
        public AccountChainBuilder Held() => Start().Add(Link("laptop"), Laptop);

        /// <summary>The pushed branch: the phone's link at seq 3.</summary>
        public AccountChainBuilder Pushed() => Start().Add(Link("phone"), Phone);

        public string HeldHash(AccountChainBuilder held) => AccountKeyEnvelopeCodec.Hash(held.Envelopes[3]);

        public AccountKeyChainPush Judge(params TestRecoveryPasskey[] more) => new AccountKeyChainPush(AccountChainBuilder.PasskeyVerifier(more.Prepend(Passkey).ToArray()));

        public void Dispose()
        {
            Laptop.Dispose();
            Phone.Dispose();
            Passkey.Dispose();
        }
    }

    private sealed record LengthOutcome(string Same, string Longer, string Shorter, string First);

    private sealed record RefusedOutcome(string BadPrev, string DeviceSettle, string LateFork, string OwnEntry);

    private sealed record ConflictOutcome(string Result, bool NamesLaptop, bool NamesPushedEntry, bool Accepted);

    private sealed record ForkOutcome(string Result, bool HeldBranch, bool PushedBranch, bool Accepted);

    private sealed record SettledOutcome(string Result, long HeadSeq, bool Discarded, bool Accepted, string DiscardedPushedBack);

    private sealed record UnsharedOutcome(string OwnPasskey, string Readded, string HeldRemoved, string WrongEntry, string BothAdded);

    private sealed record FirstSettleOutcome(string Unsettled, string AgainstSettled, string OtherWay, string Sibling, string SiblingUnsettled, string EarlierFork, string EarlierUnsettled);

    private sealed record ListingOutcome(string FreshSalt, string RelistedAtFork, string CloneOnHeld, string SettleAtFork, string CloneThenReal, string HeldRelisted);

    private sealed record AfterSettleOutcome(string PushedRemovedAfter, string HeldRemovedAfter);

    private sealed record GenesisOutcome(string Restarted, string OtherAccount);

    private sealed record ForkSeqOutcome(string NamesLater, string NamesFork);

    private sealed record ManySettlesOutcome(string OnlyThief, string ThenShared);

    private sealed record SpellingOutcome(bool Original, bool GenesisFork, bool Padded, bool UpperHash);

    private sealed record CodecOutcome(bool Lines, bool RoundTrips, bool GenesisFork, bool UpperHash);
}
