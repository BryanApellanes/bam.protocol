using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// The binding log (bam.protocol#338; threeheadz-tracker#102, design §4): what a publisher accepts and which binds are
/// live at a reader's chain head. Every account starts with a laptop's genesis and a phone, a tablet (Hardware) and a
/// bot (Software). Possession proofs use a stand-in verifier until bam.ssh#34's SSHSIG verifier lands.
/// </summary>
[UnitTestMenu("KeyBindingLog Should", Selector = "kblog")]
public class KeyBindingLogShould : UnitTestMenuContainer
{
    [UnitTest]
    public void RefuseSoftwareKeysAndProdBinds()
    {
        When.A<KeyBindingLogShould>("offers binds and an unbind from a Software key, and a bind on a prod account",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                KeyBindingSet set = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                string softwareBind = log.Accept(set, family.Bind(family.Bot, key), family.State(), KeyBindingSource.Push).Refusal.ToString();
                log.Accept(set, family.Bind(family.Phone, key), family.State(), KeyBindingSource.Push);
                string softwareUnbind = log.Accept(set, family.Unbind(family.Bot, key), family.State(), KeyBindingSource.Push).Refusal.ToString();

                using KeyBindingFamily prod = new KeyBindingFamily(ProcessModes.Prod);
                KeyBindingSet prodSet = new KeyBindingSet();
                byte[] prodBind = prod.Bind(prod.Phone, key);
                string prodRefusal = prod.Log().Accept(prodSet, prodBind, prod.State(), KeyBindingSource.Push).Refusal.ToString();
                KeyBindingSet forced = prod.Log().Read(new[] { prodBind }, Array.Empty<UnbindReceipt>());
                string prodStatus = prod.Log().Verify(forced, prod.State()).StatusOf(KeyBindingFamily.Hash(prodBind)).ToString()!;
                return new SoftwareOutcome(softwareBind, softwareUnbind, prodRefusal, prodStatus);
            })
            .TheTest
            .ShouldPass<SoftwareOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a Software key can't bind ({outcome.SoftwareBind})", outcome.SoftwareBind == "SoftwareKeyCannotBind");
                because.ItsTrue($"a Software key can't unbind ({outcome.SoftwareUnbind})", outcome.SoftwareUnbind == "SoftwareKeyCannotUnbind");
                because.ItsTrue($"a prod bind waits for attestation ({outcome.ProdRefusal})", outcome.ProdRefusal == "BindAwaitsAttestation");
                because.ItsTrue($"a prod bind isn't live even if a log holds it ({outcome.ProdStatus})", outcome.ProdStatus == "AwaitsAttestation");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void VoidEveryBindACompromisedDeviceSignedOrThatWasResignedFromOne()
    {
        When.A<KeyBindingLogShould>("binds from the phone, re-signs from the tablet, then retires the phone and later marks it compromised",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                KeyBindingSet set = new KeyBindingSet();
                byte[] origin = family.Bind(family.Phone, KeyBindingFamily.SshKey("a"));
                log.Accept(set, origin, family.State(), KeyBindingSource.Push);
                byte[] resign = family.Resign(family.Tablet, origin);
                string resignAccepted = log.Accept(set, resign, family.State(), KeyBindingSource.Push).Outcome.ToString();
                family.Retire(family.Phone);
                KeyBindingJudgement retired = log.Verify(set, family.State());
                family.MarkCompromised(family.Phone);
                KeyBindingJudgement compromised = log.Verify(set, family.State());

                using KeyBindingFamily other = new KeyBindingFamily();
                KeyBindingSet otherSet = new KeyBindingSet();
                byte[] stolen = other.Bind(other.Phone, KeyBindingFamily.SshKey("b"));
                other.Log().Accept(otherSet, stolen, other.State(), KeyBindingSource.Push);
                other.Compromise(other.Phone);
                string stolenStatus = other.Log().Verify(otherSet, other.State()).StatusOf(KeyBindingFamily.Hash(stolen)).ToString()!;
                return new CompromiseOutcome(resignAccepted,
                    retired.StatusOf(KeyBindingFamily.Hash(origin)).ToString()!, retired.StatusOf(KeyBindingFamily.Hash(resign)).ToString()!, retired.Live().Count,
                    compromised.StatusOf(KeyBindingFamily.Hash(resign)).ToString()!, compromised.Live().Count, stolenStatus);
            })
            .TheTest
            .ShouldPass<CompromiseOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the tablet's re-sign is accepted ({outcome.ResignAccepted})", outcome.ResignAccepted == "Accepted");
                because.ItsTrue($"after retiring, the phone's own bind no longer counts ({outcome.RetiredOrigin})", outcome.RetiredOrigin == "SignerNotCurrent");
                because.ItsTrue($"the re-signed copy stays live, which is what re-signing is for ({outcome.RetiredResign})", outcome.RetiredResign == "Live" && outcome.RetiredLive == 1);
                because.ItsTrue($"marking the phone compromised later voids the re-signed copy ({outcome.CompromisedResign})", outcome.CompromisedResign == "AncestorNotTrusted" && outcome.CompromisedLive == 0);
                because.ItsTrue($"a compromised removal voids the binds that device signed ({outcome.StolenStatus})", outcome.StolenStatus == "SignerNotCurrent");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepAKeyRevokedAfterTheUnbindingDeviceIsRemoved()
    {
        When.A<KeyBindingLogShould>("binds from the tablet, unbinds from the phone, then retires and compromises the phone",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                KeyBindingSet set = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                byte[] bind = family.Bind(family.Tablet, key);
                log.Accept(set, bind, family.State(), KeyBindingSource.Push);
                log.Accept(set, family.Unbind(family.Phone, key), family.State(), KeyBindingSource.Push);
                family.Retire(family.Phone);
                string afterRetire = log.Verify(set, family.State()).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!;
                family.MarkCompromised(family.Phone);
                string afterCompromise = log.Verify(set, family.State()).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!;
                return new RemovedUnbinderOutcome(afterRetire, afterCompromise);
            })
            .TheTest
            .ShouldPass<RemovedUnbinderOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the unbind still counts after its signer is retired ({outcome.AfterRetire})", outcome.AfterRetire == "Revoked");
                because.ItsTrue($"and after it's marked compromised ({outcome.AfterCompromise})", outcome.AfterCompromise == "Revoked");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void LetALateUnbindOfAnOriginRevokeItsResignInEitherOrder()
    {
        When.A<KeyBindingLogShould>("re-signs a bind and unbinds its key, in both orders",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                byte[] key = KeyBindingFamily.SshKey("a");

                KeyBindingSet resignFirst = new KeyBindingSet();
                byte[] origin = family.Bind(family.Phone, key);
                log.Accept(resignFirst, origin, family.State(), KeyBindingSource.Push);
                byte[] resign = family.Resign(family.Tablet, origin);
                log.Accept(resignFirst, resign, family.State(), KeyBindingSource.Push);
                log.Accept(resignFirst, family.Unbind(family.Laptop, key), family.State(), KeyBindingSource.Push);
                string lateUnbind = log.Verify(resignFirst, family.State()).StatusOf(KeyBindingFamily.Hash(resign)).ToString()!;

                KeyBindingSet unbindFirst = new KeyBindingSet();
                byte[] origin2 = family.Bind(family.Phone, key);
                log.Accept(unbindFirst, origin2, family.State(), KeyBindingSource.Push);
                log.Accept(unbindFirst, family.Unbind(family.Laptop, key), family.State(), KeyBindingSource.Push);
                byte[] resign2 = family.Resign(family.Tablet, origin2);
                string resignOfRevoked = log.Accept(unbindFirst, resign2, family.State(), KeyBindingSource.Push).Outcome.ToString();
                KeyBindingJudgement judged = log.Verify(unbindFirst, family.State());
                return new LateUnbindOutcome(lateUnbind, resignOfRevoked, judged.StatusOf(KeyBindingFamily.Hash(resign2)).ToString()!, judged.Live().Count);
            })
            .TheTest
            .ShouldPass<LateUnbindOutcome>((because, outcome) =>
            {
                because.ItsTrue($"an unbind after the re-sign revokes the copy ({outcome.LateUnbind})", outcome.LateUnbind == "Revoked");
                because.ItsTrue($"re-signing a revoked bind is stored ({outcome.ResignOfRevoked})", outcome.ResignOfRevoked == "Accepted");
                because.ItsTrue($"but doesn't revive it ({outcome.ResignStatus})", outcome.ResignStatus == "Revoked" && outcome.Live == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void GiveEveryUnbindItsOwnNameAndRefuseADuplicate()
    {
        When.A<KeyBindingLogShould>("binds, unbinds, re-binds and unbinds again from one phone, then unbinds once more",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                KeyBindingSet set = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                List<string> outcomes = new List<string>();
                byte[] first = family.Bind(family.Phone, key);
                outcomes.Add(log.Accept(set, first, family.State(), KeyBindingSource.Push).Outcome.ToString());
                byte[] unbind1 = family.Unbind(family.Phone, key);
                outcomes.Add(log.Accept(set, unbind1, family.State(), KeyBindingSource.Push).Outcome.ToString());
                byte[] rebind = family.Bind(family.Phone, key, new[] { KeyBindingFamily.Hash(unbind1) });
                outcomes.Add(log.Accept(set, rebind, family.State(), KeyBindingSource.Push).Outcome.ToString());
                string rebindLive = log.Verify(set, family.State()).StatusOf(KeyBindingFamily.Hash(rebind)).ToString()!;
                byte[] unbind2 = family.Unbind(family.Phone, key);
                outcomes.Add(log.Accept(set, unbind2, family.State(), KeyBindingSource.Push).Outcome.ToString());
                string duplicate = log.Accept(set, family.Unbind(family.Phone, key), family.State(), KeyBindingSource.Push).Refusal.ToString();
                KeyBindingJudgement judged = log.Verify(set, family.State());
                return new RebindOutcome(string.Join(",", outcomes), rebindLive, KeyBindingFamily.Hash(unbind1) != KeyBindingFamily.Hash(unbind2), judged.Live().Count, judged.HonouredUnbinds.Count, duplicate);
            })
            .TheTest
            .ShouldPass<RebindOutcome>((because, outcome) =>
            {
                because.ItsTrue($"each step is accepted ({outcome.Outcomes})", outcome.Outcomes == "Accepted,Accepted,Accepted,Accepted");
                because.ItsTrue($"the re-bind that acknowledges the first unbind is live ({outcome.RebindLive})", outcome.RebindLive == "Live");
                because.ItsTrue("the two unbinds have different names", outcome.DistinctUnbinds);
                because.ItsTrue($"the key is dead at the end, with both unbinds honoured ({outcome.Live}, {outcome.Honoured})", outcome.Live == 0 && outcome.Honoured == 2);
                because.ItsTrue($"a third unbind is a duplicate ({outcome.Duplicate})", outcome.Duplicate == "DuplicateUnbind");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void EnforceTheLimitsWithoutLettingAThiefBlockTheOwner()
    {
        When.A<KeyBindingLogShould>("fills a small log, refuses a removed phone, and still accepts an unbind",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log(new KeyBindingLimits { MaximumEntries = 6, UnbindReserve = 2, MaximumBindsPerDevice = 3 });
                KeyBindingSet set = new KeyBindingSet();
                List<string> refusals = new List<string>();
                for (int index = 0; index < 4; index++)
                {
                    refusals.Add(log.Accept(set, family.Bind(family.Phone, KeyBindingFamily.SshKey("phone" + index)), family.State(), KeyBindingSource.Push).Refusal.ToString());
                }

                refusals.Add(log.Accept(set, family.Bind(family.Tablet, KeyBindingFamily.SshKey("t1")), family.State(), KeyBindingSource.Push).Refusal.ToString());
                string logFull = log.Accept(set, family.Bind(family.Laptop, KeyBindingFamily.SshKey("l1")), family.State(), KeyBindingSource.Push).Refusal.ToString();
                string unbindWhenFull = log.Accept(set, family.Unbind(family.Laptop, KeyBindingFamily.SshKey("phone0")), family.State(), KeyBindingSource.Push).Outcome.ToString();
                family.Compromise(family.Phone);
                string removedPush = log.Accept(set, family.Bind(family.Phone, KeyBindingFamily.SshKey("late")), family.State(), KeyBindingSource.Push).Refusal.ToString();
                string afterVoid = log.Accept(set, family.Bind(family.Laptop, KeyBindingFamily.SshKey("l2")), family.State(), KeyBindingSource.Push).Outcome.ToString();
                return new LimitsOutcome(string.Join(",", refusals), logFull, unbindWhenFull, removedPush, afterVoid);
            })
            .TheTest
            .ShouldPass<LimitsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a device holds at most three binds, and the log keeps room for unbinds ({outcome.Refusals})", outcome.Refusals == "None,None,None,DeviceFull,None");
                because.ItsTrue($"binds are refused when the log is nearly full ({outcome.LogFull})", outcome.LogFull == "LogFull");
                because.ItsTrue($"an unbind is still accepted ({outcome.UnbindWhenFull})", outcome.UnbindWhenFull == "Accepted");
                because.ItsTrue($"a removed phone's push is refused ({outcome.RemovedPush})", outcome.RemovedPush == "SignerNotCurrent");
                because.ItsTrue($"binds voided by a compromised removal don't count, so the owner can bind again ({outcome.AfterVoid})", outcome.AfterVoid == "Accepted");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HonourAnUnbindFromASettledAwayBranchByItsReceipt()
    {
        When.A<KeyBindingLogShould>("unbinds from a device the reader's chain doesn't list, with no receipt, a good one, a bad one, and one re-issued under a new key",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                using TestDevice branchOnly = new TestDevice("branch phone");
                using TestPublisher publisher = new TestPublisher();
                AccountChainBuilder discarded = family.Chain.Fork(family.Chain.Envelopes.Count).Add(new AddDeviceOperation(branchOnly.Key, null), family.Laptop);
                byte[] key = KeyBindingFamily.SshKey("a");
                byte[] bind = family.Bind(family.Tablet, key);
                byte[] unbind = family.Unbind(branchOnly, key);
                UnbindReceipt receipt = publisher.Receipt(family, unbind);
                string publisherAccepts = family.Log(receiptKeys: publisher).Accept(new KeyBindingSet { }, bind, family.State(discarded), KeyBindingSource.Push).Outcome.ToString();

                KeyBindingJudgement none = Judge(family, publisher, new[] { bind, unbind }, Array.Empty<UnbindReceipt>());
                KeyBindingJudgement good = Judge(family, publisher, new[] { bind, unbind }, new[] { receipt });
                UnbindReceipt forged = receipt with { Signature = publisher.Receipt(family, bind).Signature };
                KeyBindingJudgement bad = Judge(family, publisher, new[] { bind, unbind }, new[] { forged });
                publisher.Rotate(forgetOld: true);
                UnbindReceipt reissued = publisher.Receipt(family, unbind);
                KeyBindingJudgement afterRotation = Judge(family, publisher, new[] { bind, unbind }, new[] { reissued });
                string hash = KeyBindingFamily.Hash(bind);
                return new ReceiptOutcome(publisherAccepts, none.StatusOf(hash).ToString()!, good.StatusOf(hash).ToString()!, good.Warnings.Count,
                    bad.StatusOf(hash).ToString()!, bad.Warnings.Count, afterRotation.StatusOf(hash).ToString()!, afterRotation.Warnings.Count);
            })
            .TheTest
            .ShouldPass<ReceiptOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the bind was accepted ({outcome.PublisherAccepts})", outcome.PublisherAccepts == "Accepted");
                because.ItsTrue($"with no receipt, an unbind from an unlisted device doesn't count ({outcome.NoReceipt})", outcome.NoReceipt == "Live");
                because.ItsTrue($"a receipt keeps it honoured, with no warning ({outcome.GoodReceipt}, {outcome.GoodWarnings})", outcome.GoodReceipt == "Revoked" && outcome.GoodWarnings == 0);
                because.ItsTrue($"a receipt that doesn't verify still honours it, with a warning ({outcome.BadReceipt}, {outcome.BadWarnings})", outcome.BadReceipt == "Revoked" && outcome.BadWarnings == 1);
                because.ItsTrue($"a receipt re-issued under the new host key verifies ({outcome.Rotated}, {outcome.RotatedWarnings})", outcome.Rotated == "Revoked" && outcome.RotatedWarnings == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RejectAProofCopiedIntoAnotherDevicesEntry()
    {
        When.A<KeyBindingLogShould>("copies the phone's proof into a tablet bind, and re-signs a bind",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                KeyBindingSet set = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                KeyBindingEntry phoneBind = family.BindEntry(family.Phone, key);
                byte[] original = KeyBindingFamily.Sign(phoneBind, family.Phone);
                log.Accept(set, original, family.State(), KeyBindingSource.Push);
                KeyBindingEntry copied = phoneBind with { Device = family.Tablet.Fingerprint, DeviceKey = family.Tablet.Key.DeviceSpki };
                string copiedRefusal = log.Accept(set, KeyBindingFamily.Sign(copied, family.Tablet), family.State(), KeyBindingSource.Push).Refusal.ToString();
                KeyBindingSet forced = log.Read(new[] { original, KeyBindingFamily.Sign(copied, family.Tablet) }, Array.Empty<UnbindReceipt>());
                KeyBindingJudgement judgedForced = log.Verify(forced, family.State());
                byte[] resign = family.Resign(family.Tablet, original);
                log.Accept(set, resign, family.State(), KeyBindingSource.Push);
                KeyBindingJudgement judged = log.Verify(set, family.State());
                return new CopiedProofOutcome(copiedRefusal, judgedForced.StatusOf(KeyBindingFamily.Hash(original)).ToString()!,
                    judged.StatusOf(KeyBindingFamily.Hash(original)).ToString()!, judged.StatusOf(KeyBindingFamily.Hash(resign)).ToString()!);
            })
            .TheTest
            .ShouldPass<CopiedProofOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a proof copied into another device's entry is refused ({outcome.CopiedRefusal})", outcome.CopiedRefusal == "ProofInvalid");
                because.ItsTrue($"and doesn't kill the original, even when a log holds both ({outcome.OriginalWithCopy})", outcome.OriginalWithCopy == "Live");
                because.ItsTrue($"a re-sign doesn't kill its origin ({outcome.Origin}, {outcome.Resign})", outcome.Origin == "Live" && outcome.Resign == "Live");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CarryAnEntryToTheOtherPublisherThroughSync()
    {
        When.A<KeyBindingLogShould>("has whoiam.is hold a bind and an unbind the repository lacks, then syncs",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                using TestPublisher whoiam = new TestPublisher();
                KeyBindingLog log = family.Log(receiptKeys: whoiam);
                KeyBindingSet first = new KeyBindingSet();
                KeyBindingSet second = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                byte[] bind = family.Bind(family.Phone, key);
                byte[] unbind = family.Unbind(family.Tablet, key);
                log.Accept(first, bind, family.State(), KeyBindingSource.Push);
                log.Accept(second, bind, family.State(), KeyBindingSource.Push);
                log.Accept(first, unbind, family.State(), KeyBindingSource.Push);
                UnbindReceipt receipt = whoiam.Receipt(family, unbind);
                int onlyFirst = first.OnlyIn(second).Count;
                string beforeSync = log.Verify(second, family.State()).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!;
                string unionStatus = log.Verify(first.Union(second), family.State()).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!;
                string copied = log.Accept(second, unbind, family.State(), KeyBindingSource.Copy, receipt).Outcome.ToString();
                string again = log.Accept(second, unbind, family.State(), KeyBindingSource.Copy, receipt).Outcome.ToString();
                return new SyncOutcome(onlyFirst, beforeSync, unionStatus, copied, again, second.ReceiptsFor(receipt.UnbindHash).Count, second.CopiedUnbinds,
                    log.Verify(second, family.State()).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!);
            })
            .TheTest
            .ShouldPass<SyncOutcome>((because, outcome) =>
            {
                because.ItsTrue($"one entry is only on whoiam.is ({outcome.OnlyFirst})", outcome.OnlyFirst == 1);
                because.ItsTrue($"the repository alone still lists the key ({outcome.BeforeSync})", outcome.BeforeSync == "Live");
                because.ItsTrue($"the union judges it revoked ({outcome.Union})", outcome.Union == "Revoked");
                because.ItsTrue($"the copy is accepted, then held ({outcome.Copied}, {outcome.Again})", outcome.Copied == "Accepted" && outcome.Again == "Held");
                because.ItsTrue($"with its receipt, counted as copied ({outcome.Receipts}, {outcome.CopiedUnbinds})", outcome.Receipts == 1 && outcome.CopiedUnbinds == 1);
                because.ItsTrue($"after sync the repository judges it revoked too ({outcome.AfterSync})", outcome.AfterSync == "Revoked");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnAlteredSignatureAndMakeNoSecondEntry()
    {
        When.A<KeyBindingLogShould>("offers a high-S copy of an accepted unbind",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                KeyBindingSet set = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                log.Accept(set, family.Bind(family.Phone, key), family.State(), KeyBindingSource.Push);
                byte[] unbind = family.Unbind(family.Phone, key);
                log.Accept(set, unbind, family.State(), KeyBindingSource.Push);
                KeyBindingAcceptance altered = log.Accept(set, KeyBindingFamily.HighS(unbind), family.State(), KeyBindingSource.Push);
                KeyBindingSet read = log.Read(new[] { unbind, KeyBindingFamily.HighS(unbind) }, Array.Empty<UnbindReceipt>());
                return new AlteredOutcome(altered.Refusal.ToString(), set.Entries.Count, read.Entries.Count, read.Unreadable.Count);
            })
            .TheTest
            .ShouldPass<AlteredOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the altered copy is refused as malformed ({outcome.Refusal})", outcome.Refusal == "Malformed");
                because.ItsTrue($"the publisher still holds two entries ({outcome.Held})", outcome.Held == 2);
                because.ItsTrue($"a reader keeps the original and drops the copy ({outcome.Read}, {outcome.Unreadable})", outcome.Read == 1 && outcome.Unreadable == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepAReboundKeyLiveThroughAResignAndRefuseAnAddedAcknowledgement()
    {
        When.A<KeyBindingLogShould>("unbinds, re-binds, re-signs from the tablet and retires the phone; then re-signs adding an acknowledgement",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                KeyBindingSet set = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                log.Accept(set, family.Bind(family.Phone, key), family.State(), KeyBindingSource.Push);
                byte[] unbind = family.Unbind(family.Phone, key);
                log.Accept(set, unbind, family.State(), KeyBindingSource.Push);
                byte[] rebind = family.Bind(family.Phone, key, new[] { KeyBindingFamily.Hash(unbind) });
                log.Accept(set, rebind, family.State(), KeyBindingSource.Push);
                byte[] resign = family.Resign(family.Tablet, rebind);
                log.Accept(set, resign, family.State(), KeyBindingSource.Push);
                family.Retire(family.Phone);
                string resignStatus = log.Verify(set, family.State()).StatusOf(KeyBindingFamily.Hash(resign)).ToString()!;

                byte[] other = family.Bind(family.Tablet, KeyBindingFamily.SshKey("b"));
                log.Accept(set, other, family.State(), KeyBindingSource.Push);
                byte[] widened = family.Resign(family.Laptop, other, new[] { KeyBindingFamily.Hash(unbind) });
                string widenedRefusal = log.Accept(set, widened, family.State(), KeyBindingSource.Push).Refusal.ToString();
                KeyBindingSet forced = log.Read(set.Entries.Values.Select(entry => entry.Envelope).Append(widened), Array.Empty<UnbindReceipt>());
                string widenedStatus = log.Verify(forced, family.State()).StatusOf(KeyBindingFamily.Hash(widened)).ToString()!;
                return new ReboundOutcome(resignStatus, widenedRefusal, widenedStatus);
            })
            .TheTest
            .ShouldPass<ReboundOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the re-signed re-bind stays live after the phone is retired ({outcome.ResignStatus})", outcome.ResignStatus == "Live");
                because.ItsTrue($"a re-sign that adds an acknowledgement is refused ({outcome.WidenedRefusal})", outcome.WidenedRefusal == "ResignChanged");
                because.ItsTrue($"and isn't live if a log holds it ({outcome.WidenedStatus})", outcome.WidenedStatus == "ResignChanged");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void FailClosedOnAnUnknownOrUntrustedAncestor()
    {
        When.A<KeyBindingLogShould>("judges a re-sign whose target is missing, one whose origin a never-listed device signed, and a concurrent bind",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                using TestDevice stranger = new TestDevice("stranger");
                KeyBindingLog log = family.Log();
                byte[] key = KeyBindingFamily.SshKey("a");
                byte[] origin = family.Bind(family.Phone, key);
                byte[] resign = family.Resign(family.Tablet, origin);
                string unknownRefusal = log.Accept(new KeyBindingSet(), resign, family.State(), KeyBindingSource.Push).Refusal.ToString();
                string unknownStatus = log.Verify(log.Read(new[] { resign }, Array.Empty<UnbindReceipt>()), family.State()).StatusOf(KeyBindingFamily.Hash(resign)).ToString()!;

                byte[] strangerOrigin = family.Bind(stranger, KeyBindingFamily.SshKey("b"));
                byte[] strangerResign = family.Resign(family.Tablet, strangerOrigin);
                string untrusted = log.Verify(log.Read(new[] { strangerOrigin, strangerResign }, Array.Empty<UnbindReceipt>()), family.State()).StatusOf(KeyBindingFamily.Hash(strangerResign)).ToString()!;

                KeyBindingSet concurrent = new KeyBindingSet();
                byte[] tabletBind = family.Bind(family.Tablet, key);
                log.Accept(concurrent, tabletBind, family.State(), KeyBindingSource.Push);
                log.Accept(concurrent, family.Unbind(family.Phone, key), family.State(), KeyBindingSource.Push);
                byte[] unaware = family.Bind(family.Laptop, key);
                log.Accept(concurrent, unaware, family.State(), KeyBindingSource.Push);
                string concurrentStatus = log.Verify(concurrent, family.State()).StatusOf(KeyBindingFamily.Hash(unaware)).ToString()!;
                return new AncestorOutcome(unknownRefusal, unknownStatus, untrusted, concurrentStatus);
            })
            .TheTest
            .ShouldPass<AncestorOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a publisher refuses a re-sign of a bind it doesn't hold ({outcome.UnknownRefusal})", outcome.UnknownRefusal == "UnknownReplaces");
                because.ItsTrue($"a reader fails it closed ({outcome.UnknownStatus})", outcome.UnknownStatus == "UnknownAncestor");
                because.ItsTrue($"an ancestor not signed by a listed Hardware key fails closed ({outcome.Untrusted})", outcome.Untrusted == "AncestorNotTrusted");
                because.ItsTrue($"a bind made without acknowledging an unbind is revoked by it: unbind wins ({outcome.Concurrent})", outcome.Concurrent == "Revoked");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAReusedNonceAndACopiedUnbindWithoutItsReceipt()
    {
        When.A<KeyBindingLogShould>("binds twice under one nonce, and copies an unbind from an unlisted device with and without its receipt",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                using TestDevice branchOnly = new TestDevice("branch phone");
                using TestPublisher publisher = new TestPublisher();
                KeyBindingLog log = family.Log(receiptKeys: publisher);
                KeyBindingSet set = new KeyBindingSet();
                byte[] first = family.Bind(family.Phone, KeyBindingFamily.SshKey("a"), nonce: "shared-nonce-0000001");
                byte[] second = family.Bind(family.Tablet, KeyBindingFamily.SshKey("b"), nonce: "shared-nonce-0000001");
                log.Accept(set, first, family.State(), KeyBindingSource.Push);
                string reused = log.Accept(set, second, family.State(), KeyBindingSource.Push).Refusal.ToString();
                KeyBindingJudgement forced = log.Verify(log.Read(new[] { first, second }, Array.Empty<UnbindReceipt>()), family.State());

                byte[] unbind = family.Unbind(branchOnly, KeyBindingFamily.SshKey("a"));
                string withoutReceipt = log.Accept(set, unbind, family.State(), KeyBindingSource.Copy).Refusal.ToString();
                string withReceipt = log.Accept(set, unbind, family.State(), KeyBindingSource.Copy, publisher.Receipt(family, unbind)).Outcome.ToString();
                return new NonceOutcome(reused, forced.StatusOf(KeyBindingFamily.Hash(first)).ToString()!, forced.StatusOf(KeyBindingFamily.Hash(second)).ToString()!, withoutReceipt, withReceipt);
            })
            .TheTest
            .ShouldPass<NonceOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a publisher refuses a second origin with the same nonce ({outcome.Reused})", outcome.Reused == "DuplicateNonce");
                because.ItsTrue($"a reader holding both counts neither ({outcome.First}, {outcome.Second})", outcome.First == "ProofInvalid" && outcome.Second == "ProofInvalid");
                because.ItsTrue($"a copied unbind from an unlisted device needs its receipt ({outcome.WithoutReceipt})", outcome.WithoutReceipt == "UnbindNotHonourable");
                because.ItsTrue($"with the receipt it's stored ({outcome.WithReceipt})", outcome.WithReceipt == "Accepted");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void EncodeEachEntryOneWay()
    {
        When.A<KeyBindingLogShould>("round-trips a bind and an unbind, and refuses entries out of their form",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                byte[] key = KeyBindingFamily.SshKey("a");
                KeyBindingEntry bind = family.BindEntry(family.Phone, key);
                byte[] payload = KeyBindingEntryCodec.Encode(bind).Value!;
                AccountKeyCodecResult<KeyBindingEntry> decoded = KeyBindingEntryCodec.Decode(payload);
                bool roundTrips = decoded.Succeeded && KeyBindingEntryCodec.Encode(decoded.Value!).Value!.AsSpan().SequenceEqual(payload);
                string firstLines = string.Join("|", System.Text.Encoding.UTF8.GetString(payload).Split('\n').Take(5));
                bool wrongFingerprint = KeyBindingEntryCodec.Encode(bind with { Fingerprint = new string('0', 64) }).Succeeded;
                bool unbindWithKey = KeyBindingEntryCodec.Encode(bind with { Op = KeyBindingOp.Unbind }).Succeeded;
                bool unsorted = KeyBindingEntryCodec.Encode(bind with { Acknowledges = new[] { new string('b', 64), new string('a', 64) } }).Succeeded;
                bool wrongDevice = KeyBindingEntryCodec.Encode(bind with { Device = family.Tablet.Fingerprint }).Succeeded;
                bool trailing = KeyBindingEntryCodec.Decode(payload.Concat(new byte[] { 0x0a }).ToArray()).Succeeded;
                return new CodecOutcome(roundTrips, firstLines, wrongFingerprint, unbindWithKey, unsorted, wrongDevice, trailing);
            })
            .TheTest
            .ShouldPass<CodecOutcome>((because, outcome) =>
            {
                because.ItsTrue("a bind round-trips to the same bytes", outcome.RoundTrips);
                because.ItsTrue($"the payload starts with the tag, account, level, op and kind ({outcome.FirstLines})", outcome.FirstLines.StartsWith("BAM-KEYBIND-1|account:", StringComparison.Ordinal) && outcome.FirstLines.EndsWith("|level:dev|op:bind|kind:ssh", StringComparison.Ordinal));
                because.ItsTrue("a fingerprint that isn't the key's is refused", !outcome.WrongFingerprint);
                because.ItsTrue("an unbind can't carry a key or proof", !outcome.UnbindWithKey);
                because.ItsTrue("acknowledgements must be ascending", !outcome.Unsorted);
                because.ItsTrue("the device must be the device key's fingerprint", !outcome.WrongDevice);
                because.ItsTrue("a trailing newline isn't the one encoding", !outcome.Trailing);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static KeyBindingJudgement Judge(KeyBindingFamily family, TestPublisher publisher, IEnumerable<byte[]> envelopes, IEnumerable<UnbindReceipt> receipts)
    {
        KeyBindingLog log = family.Log(receiptKeys: publisher);
        return log.Verify(log.Read(envelopes, receipts), family.State());
    }

    private sealed record SoftwareOutcome(string SoftwareBind, string SoftwareUnbind, string ProdRefusal, string ProdStatus);

    private sealed record CompromiseOutcome(string ResignAccepted, string RetiredOrigin, string RetiredResign, int RetiredLive, string CompromisedResign, int CompromisedLive, string StolenStatus);

    private sealed record RemovedUnbinderOutcome(string AfterRetire, string AfterCompromise);

    private sealed record LateUnbindOutcome(string LateUnbind, string ResignOfRevoked, string ResignStatus, int Live);

    private sealed record RebindOutcome(string Outcomes, string RebindLive, bool DistinctUnbinds, int Live, int Honoured, string Duplicate);

    private sealed record LimitsOutcome(string Refusals, string LogFull, string UnbindWhenFull, string RemovedPush, string AfterVoid);

    private sealed record ReceiptOutcome(string PublisherAccepts, string NoReceipt, string GoodReceipt, int GoodWarnings, string BadReceipt, int BadWarnings, string Rotated, int RotatedWarnings);

    private sealed record CopiedProofOutcome(string CopiedRefusal, string OriginalWithCopy, string Origin, string Resign);

    private sealed record SyncOutcome(int OnlyFirst, string BeforeSync, string Union, string Copied, string Again, int Receipts, int CopiedUnbinds, string AfterSync);

    private sealed record AlteredOutcome(string Refusal, int Held, int Read, int Unreadable);

    private sealed record ReboundOutcome(string ResignStatus, string WidenedRefusal, string WidenedStatus);

    private sealed record AncestorOutcome(string UnknownRefusal, string UnknownStatus, string Untrusted, string Concurrent);

    private sealed record NonceOutcome(string Reused, string First, string Second, string WithoutReceipt, string WithReceipt);

    private sealed record CodecOutcome(bool RoundTrips, string FirstLines, bool WrongFingerprint, bool UnbindWithKey, bool Unsorted, bool WrongDevice, bool Trailing);
}
