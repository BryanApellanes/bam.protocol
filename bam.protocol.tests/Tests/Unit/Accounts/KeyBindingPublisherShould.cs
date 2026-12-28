using System.Security.Cryptography;
using Bam.Encryption;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// The publisher side of the binding log after bam.protocol#347's review: limits that hold across a reload, two publishers
/// that converge, the receipt a publisher owes for every unbind, and peer input that is bounded and contained.
/// </summary>
[UnitTestMenu("KeyBindingPublisher Should", Selector = "kbpub")]
public class KeyBindingPublisherShould : UnitTestMenuContainer
{
    [UnitTest]
    public void KeepTheCopiedUnbindCapAcrossAReload()
    {
        When.A<KeyBindingPublisherShould>("copies unbinds up to a cap of one, reloads the log from storage, and copies again",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log(new KeyBindingLimits { MaximumCopiedUnbinds = 1 });
                KeyBindingSet set = new KeyBindingSet();
                log.Accept(set, family.Bind(family.Phone, KeyBindingFamily.SshKey("a")), family.State(), KeyBindingSource.Push);
                log.Accept(set, family.Bind(family.Phone, KeyBindingFamily.SshKey("b")), family.State(), KeyBindingSource.Push);
                string first = log.Accept(set, family.Unbind(family.Tablet, KeyBindingFamily.SshKey("a")), family.State(), KeyBindingSource.Copy).Outcome.ToString();
                byte[] second = family.Unbind(family.Tablet, KeyBindingFamily.SshKey("b"));
                string atCap = log.Accept(set, second, family.State(), KeyBindingSource.Copy).Refusal.ToString();

                KeyBindingSet reloaded = log.Read(set.Entries.Values.Select(entry => new StoredKeyBindingEntry(entry.Envelope, set.SourceOf(entry.Hash)!.Value)), set.Receipts);
                string afterReload = log.Accept(reloaded, second, family.State(), KeyBindingSource.Copy).Refusal.ToString();
                string pushedStillAccepted = log.Accept(reloaded, family.Unbind(family.Tablet, KeyBindingFamily.SshKey("b")), family.State(), KeyBindingSource.Push).Outcome.ToString();
                return new CapOutcome(first, atCap, reloaded.CopiedUnbinds, afterReload, pushedStillAccepted);
            })
            .TheTest
            .ShouldPass<CapOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the first copied unbind is stored ({outcome.First})", outcome.First == "Accepted");
                because.ItsTrue($"the second is refused at the cap ({outcome.AtCap})", outcome.AtCap == "CopiedUnbindsFull");
                because.ItsTrue($"the reloaded log still counts one copied unbind ({outcome.Reloaded})", outcome.Reloaded == 1);
                because.ItsTrue($"so the cap holds after the reload ({outcome.AfterReload})", outcome.AfterReload == "CopiedUnbindsFull");
                because.ItsTrue($"and a pushed unbind isn't held back by it ({outcome.Pushed})", outcome.Pushed == "Accepted");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ConvergeWhenEachPublisherTookAnUnbindOfTheSameKey()
    {
        When.A<KeyBindingPublisherShould>("has the phone's unbind reach whoiam.is and the tablet's reach the repository, syncs both ways, then re-binds",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                KeyBindingSet whoiam = new KeyBindingSet();
                KeyBindingSet repository = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                byte[] bind = family.Bind(family.Phone, key);
                log.Accept(whoiam, bind, family.State(), KeyBindingSource.Push);
                log.Accept(repository, bind, family.State(), KeyBindingSource.Push);
                byte[] phoneUnbind = family.Unbind(family.Phone, key);
                byte[] tabletUnbind = family.Unbind(family.Tablet, key);
                log.Accept(whoiam, phoneUnbind, family.State(), KeyBindingSource.Push);
                log.Accept(repository, tabletUnbind, family.State(), KeyBindingSource.Push);
                string pushedDuplicate = log.Accept(whoiam, family.Unbind(family.Laptop, key), family.State(), KeyBindingSource.Push).Refusal.ToString();
                string toWhoiam = log.Accept(whoiam, tabletUnbind, family.State(), KeyBindingSource.Copy).Outcome.ToString();
                string toRepository = log.Accept(repository, phoneUnbind, family.State(), KeyBindingSource.Copy).Outcome.ToString();
                int lag = whoiam.OnlyIn(repository).Count + repository.OnlyIn(whoiam).Count;

                byte[] rebind = family.Bind(family.Phone, key, new[] { KeyBindingFamily.Hash(phoneUnbind), KeyBindingFamily.Hash(tabletUnbind) });
                log.Accept(whoiam, rebind, family.State(), KeyBindingSource.Push);
                log.Accept(repository, rebind, family.State(), KeyBindingSource.Copy);
                return new ConvergeOutcome(pushedDuplicate, toWhoiam, toRepository, lag,
                    log.Verify(whoiam, family.State()).StatusOf(KeyBindingFamily.Hash(rebind)).ToString()!,
                    log.Verify(repository, family.State()).StatusOf(KeyBindingFamily.Hash(rebind)).ToString()!);
            })
            .TheTest
            .ShouldPass<ConvergeOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a pushed third unbind is still a duplicate ({outcome.PushedDuplicate})", outcome.PushedDuplicate == "DuplicateUnbind");
                because.ItsTrue($"each publisher stores the other's unbind ({outcome.ToWhoiam}, {outcome.ToRepository})", outcome.ToWhoiam == "Accepted" && outcome.ToRepository == "Accepted");
                because.ItsTrue($"so neither holds anything the other lacks ({outcome.Lag})", outcome.Lag == 0);
                because.ItsTrue($"a re-bind that acknowledges both is live at both ({outcome.AtWhoiam}, {outcome.AtRepository})", outcome.AtWhoiam == "Live" && outcome.AtRepository == "Live");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AskForAReceiptAndKeepTheUnbindThroughASettle()
    {
        When.A<KeyBindingPublisherShould>("accepts an unbind from a device only on a branch the chain later discards, with and without the publisher's receipt",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                using TestDevice branchOnly = new TestDevice("branch phone");
                using TestPublisher publisher = new TestPublisher();
                AccountChainBuilder branch = family.Chain.Fork(family.Chain.Envelopes.Count).Add(new AddDeviceOperation(branchOnly.Key, null), family.Laptop);
                KeyBindingLog log = family.Log(receiptKeys: publisher);
                KeyBindingSet set = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                byte[] bind = family.Bind(family.Tablet, key);
                KeyBindingAcceptance bindAnswer = log.Accept(set, bind, family.State(branch), KeyBindingSource.Push);
                byte[] unbind = family.Unbind(branchOnly, key);
                KeyBindingAcceptance unbindAnswer = log.Accept(set, unbind, family.State(branch), KeyBindingSource.Push);
                int owedBefore = set.UnbindsWithoutReceipt.Count;
                string beforeSettle = log.Verify(set, family.State(branch)).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!;
                string settledWithout = log.Verify(set, family.State()).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!;
                KeyBindingAcceptance withReceipt = log.Accept(set, unbind, family.State(branch), KeyBindingSource.Push, publisher.Receipt(family, unbind));
                string settledWith = log.Verify(set, family.State()).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!;
                return new ReceiptOwedOutcome(bindAnswer.NeedsReceipt, unbindAnswer.Outcome.ToString(), unbindAnswer.NeedsReceipt, owedBefore, beforeSettle, settledWithout,
                    withReceipt.Outcome.ToString(), withReceipt.NeedsReceipt, set.UnbindsWithoutReceipt.Count, settledWith);
            })
            .TheTest
            .ShouldPass<ReceiptOwedOutcome>((because, outcome) =>
            {
                because.ItsTrue("a bind owes no receipt", !outcome.BindNeedsReceipt);
                because.ItsTrue($"an accepted unbind with no receipt says one is owed ({outcome.UnbindOutcome})", outcome.UnbindOutcome == "Accepted" && outcome.UnbindNeedsReceipt && outcome.OwedBefore == 1);
                because.ItsTrue($"it revokes the key before the settle ({outcome.BeforeSettle})", outcome.BeforeSettle == "Revoked");
                because.ItsTrue($"without a receipt the key comes back after the settle ({outcome.SettledWithout})", outcome.SettledWithout == "Live");
                because.ItsTrue($"offering it again with the receipt is held and clears the debt ({outcome.WithReceiptOutcome})", outcome.WithReceiptOutcome == "Held" && !outcome.WithReceiptNeedsReceipt && outcome.OwedAfter == 0);
                because.ItsTrue($"and the key stays revoked after the settle ({outcome.SettledWith})", outcome.SettledWith == "Revoked");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void VoidAReplayedProofAtBothPublishers()
    {
        When.A<KeyBindingPublisherShould>("binds and unbinds at whoiam.is, replays the old nonce and proof at the repository, then syncs both ways",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                KeyBindingLog log = family.Log();
                KeyBindingSet whoiam = new KeyBindingSet();
                KeyBindingSet repository = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                byte[] origin = family.Bind(family.Phone, key, nonce: "replayed-nonce-00001");
                log.Accept(whoiam, origin, family.State(), KeyBindingSource.Push);
                byte[] unbind = family.Unbind(family.Laptop, key);
                log.Accept(whoiam, unbind, family.State(), KeyBindingSource.Push);
                byte[] replay = family.Bind(family.Phone, key, new[] { KeyBindingFamily.Hash(unbind) }, "replayed-nonce-00001");
                string replayAtRepository = log.Accept(repository, replay, family.State(), KeyBindingSource.Push).Outcome.ToString();
                string replayPushedToWhoiam = log.Accept(whoiam, replay, family.State(), KeyBindingSource.Push).Refusal.ToString();
                string originCopied = log.Accept(repository, origin, family.State(), KeyBindingSource.Copy).Outcome.ToString();
                log.Accept(repository, unbind, family.State(), KeyBindingSource.Copy);
                string replayCopied = log.Accept(whoiam, replay, family.State(), KeyBindingSource.Copy).Outcome.ToString();
                return new ReplayOutcome(replayAtRepository, replayPushedToWhoiam, originCopied, replayCopied,
                    log.Verify(whoiam, family.State()).Live().Count, log.Verify(repository, family.State()).Live().Count,
                    log.Verify(repository, family.State()).StatusOf(KeyBindingFamily.Hash(replay)).ToString()!);
            })
            .TheTest
            .ShouldPass<ReplayOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the repository, lacking the origin, takes the replay ({outcome.ReplayAtRepository})", outcome.ReplayAtRepository == "Accepted");
                because.ItsTrue($"whoiam.is refuses it pushed ({outcome.ReplayPushedToWhoiam})", outcome.ReplayPushedToWhoiam == "DuplicateNonce");
                because.ItsTrue($"each stores the other's when copied ({outcome.OriginCopied}, {outcome.ReplayCopied})", outcome.OriginCopied == "Accepted" && outcome.ReplayCopied == "Accepted");
                because.ItsTrue($"so the key is dead at both ({outcome.LiveAtWhoiam}, {outcome.LiveAtRepository})", outcome.LiveAtWhoiam == 0 && outcome.LiveAtRepository == 0);
                because.ItsTrue($"the replay is void for its shared nonce ({outcome.ReplayStatus})", outcome.ReplayStatus == "ProofInvalid");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void BoundReceiptsAndContainBadRecords()
    {
        When.A<KeyBindingPublisherShould>("offers ten junk receipts and then a good one, reads a malformed receipt, and judges with a verifier that throws",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                using TestPublisher publisher = new TestPublisher();
                KeyBindingLog log = family.Log(receiptKeys: publisher);
                KeyBindingSet set = new KeyBindingSet();
                byte[] key = KeyBindingFamily.SshKey("a");
                byte[] bind = family.Bind(family.Phone, key);
                log.Accept(set, bind, family.State(), KeyBindingSource.Push);
                byte[] unbind = family.Unbind(family.Phone, key);
                log.Accept(set, unbind, family.State(), KeyBindingSource.Push);
                string unbindHash = KeyBindingFamily.Hash(unbind);
                for (int index = 0; index < 10; index++)
                {
                    using ECDsa stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    log.Accept(set, unbind, family.State(), KeyBindingSource.Push, publisher.Receipt(family, unbind, stranger));
                }

                int afterJunk = set.ReceiptsFor(unbindHash).Count;
                log.Accept(set, unbind, family.State(), KeyBindingSource.Push, publisher.Receipt(family, unbind));
                int afterGood = set.ReceiptsFor(unbindHash).Count;
                bool goodKept = set.ReceiptsFor(unbindHash).Any(receipt => UnbindReceiptCheck.Verifies(receipt, publisher, new DetachedSignatureVerifier()));

                UnbindReceipt malformed = publisher.Receipt(family, unbind) with { UnbindHash = null! };
                KeyBindingSet read = log.Read(new[] { bind, unbind }, new[] { malformed, publisher.Receipt(family, unbind) });

                KeyBindingLog throwing = new KeyBindingLog(new DetachedSignatureVerifier(), new PossessionProofVerifiers(new ThrowingProof()));
                string throwingAccept = throwing.Accept(new KeyBindingSet(), family.Bind(family.Tablet, KeyBindingFamily.SshKey("b")), family.State(), KeyBindingSource.Push).Refusal.ToString();
                string throwingVerify = throwing.Verify(read, family.State()).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!;
                return new BoundsOutcome(afterJunk, afterGood, goodKept, read.Entries.Count, read.Unreadable.Count, read.ReceiptsFor(unbindHash).Count, throwingAccept, throwingVerify);
            })
            .TheTest
            .ShouldPass<BoundsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"junk receipts stop at the cap of four ({outcome.AfterJunk})", outcome.AfterJunk == 4);
                because.ItsTrue($"a receipt that verifies replaces one that doesn't ({outcome.AfterGood}, {outcome.GoodKept})", outcome.AfterGood == 4 && outcome.GoodKept);
                because.ItsTrue($"a malformed receipt is set aside, and the rest is read ({outcome.ReadEntries}, {outcome.Unreadable}, {outcome.ReadReceipts})", outcome.ReadEntries == 2 && outcome.Unreadable == 1 && outcome.ReadReceipts == 1);
                because.ItsTrue($"a verifier that throws makes the proof invalid at the publisher ({outcome.ThrowingAccept})", outcome.ThrowingAccept == "ProofInvalid");
                because.ItsTrue($"and for a reader, without stopping the judgement ({outcome.ThrowingVerify})", outcome.ThrowingVerify == "ProofInvalid");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void StoreTheCopiedOriginThatVoidsAReplayEvenAtALimit()
    {
        When.A<KeyBindingPublisherShould>("fills the repository's per-device and per-log limits with a replay among them, then syncs the real origin",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                ReplayAtLimit device = Replay(family, new KeyBindingLimits { MaximumBindsPerDevice = 3 }, family.Phone);
                ReplayAtLimit log = Replay(family, new KeyBindingLimits { MaximumEntries = 6, UnbindReserve = 2 }, family.Tablet);
                return new LimitReplayOutcome(device.Full, device.OriginCopied, device.ReplayStatus, device.ThirdCopied, log.Full, log.OriginCopied, log.ReplayStatus, log.ThirdCopied);
            })
            .TheTest
            .ShouldPass<LimitReplayOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the repository is at its device limit ({outcome.DeviceFull})", outcome.DeviceFull == "DeviceFull");
                because.ItsTrue($"the real origin is still stored, so the replay is void ({outcome.DeviceOriginCopied}, {outcome.DeviceReplay})", outcome.DeviceOriginCopied == "Accepted" && outcome.DeviceReplay == "ProofInvalid");
                because.ItsTrue($"a third origin with the nonce meets the limit as usual ({outcome.DeviceThird})", outcome.DeviceThird == "DeviceFull");
                because.ItsTrue($"the same at the log limit ({outcome.LogFull}, {outcome.LogOriginCopied}, {outcome.LogReplay}, {outcome.LogThird})",
                    outcome.LogFull == "LogFull" && outcome.LogOriginCopied == "Accepted" && outcome.LogReplay == "ProofInvalid" && outcome.LogThird == "LogFull");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepOnlyReceiptsThatMatchTheirUnbind()
    {
        When.A<KeyBindingPublisherShould>("reads four receipts naming the unbind under another account ahead of the real one, and one with an oversized signature",
            () => this,
            _ =>
            {
                using KeyBindingFamily family = new KeyBindingFamily();
                using TestDevice branchOnly = new TestDevice("branch phone");
                using TestPublisher publisher = new TestPublisher();
                KeyBindingLog log = family.Log();
                byte[] key = KeyBindingFamily.SshKey("a");
                byte[] bind = family.Bind(family.Tablet, key);
                byte[] unbind = family.Unbind(branchOnly, key);
                UnbindReceipt real = publisher.Receipt(family, unbind);
                List<UnbindReceipt> receipts = new List<UnbindReceipt>();
                for (int index = 0; index < 4; index++)
                {
                    receipts.Add(real with { AccountId = Convert.ToHexStringLower(SHA256.HashData(new byte[] { (byte)index })) });
                }

                receipts.Add(real with { Signature = new byte[73] });
                receipts.Add(real);
                KeyBindingSet read = log.Read(new[] { bind, unbind }, receipts);
                return new MatchOutcome(read.Unreadable.Count, read.ReceiptsFor(KeyBindingFamily.Hash(unbind)).Count, read.UnbindsWithoutReceipt.Count,
                    log.Verify(read, family.State()).StatusOf(KeyBindingFamily.Hash(bind)).ToString()!);
            })
            .TheTest
            .ShouldPass<MatchOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the four mismatched receipts and the oversized one are set aside ({outcome.Unreadable})", outcome.Unreadable == 5);
                because.ItsTrue($"the real one is kept ({outcome.Kept}, {outcome.Owed})", outcome.Kept == 1 && outcome.Owed == 0);
                because.ItsTrue($"so the unbind still revokes the key ({outcome.Status})", outcome.Status == "Revoked");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static ReplayAtLimit Replay(KeyBindingFamily family, KeyBindingLimits limits, TestDevice filler)
    {
        KeyBindingLog log = family.Log(limits);
        KeyBindingSet whoiam = new KeyBindingSet();
        KeyBindingSet repository = new KeyBindingSet();
        byte[] key = KeyBindingFamily.SshKey("replayed");
        string nonce = "limit-nonce-" + family.NextNonce();
        byte[] origin = family.Bind(family.Phone, key, nonce: nonce);
        log.Accept(whoiam, origin, family.State(), KeyBindingSource.Push);
        byte[] unbind = family.Unbind(family.Laptop, key);
        log.Accept(whoiam, unbind, family.State(), KeyBindingSource.Push);
        byte[] replay = family.Bind(family.Phone, key, new[] { KeyBindingFamily.Hash(unbind) }, nonce);
        log.Accept(repository, replay, family.State(), KeyBindingSource.Push);
        string full = "None";
        for (int index = 0; index < 8 && full == "None"; index++)
        {
            full = log.Accept(repository, family.Bind(filler, KeyBindingFamily.SshKey(filler.Fingerprint + index)), family.State(), KeyBindingSource.Push).Refusal.ToString();
        }

        string originCopied = log.Accept(repository, origin, family.State(), KeyBindingSource.Copy).Outcome.ToString();
        log.Accept(repository, unbind, family.State(), KeyBindingSource.Copy);
        string third = log.Accept(repository, family.Bind(family.Phone, KeyBindingFamily.SshKey("third"), nonce: nonce), family.State(), KeyBindingSource.Copy).Refusal.ToString();
        return new ReplayAtLimit(full, originCopied, log.Verify(repository, family.State()).StatusOf(KeyBindingFamily.Hash(replay)).ToString()!, third);
    }

    private sealed record ReplayAtLimit(string Full, string OriginCopied, string ReplayStatus, string ThirdCopied);

    private sealed record LimitReplayOutcome(string DeviceFull, string DeviceOriginCopied, string DeviceReplay, string DeviceThird, string LogFull, string LogOriginCopied, string LogReplay, string LogThird);

    private sealed record MatchOutcome(int Unreadable, int Kept, int Owed, string Status);

    private sealed class ThrowingProof : IPossessionProofVerifier
    {
        public KeyBindingKind Kind => KeyBindingKind.Ssh;

        public bool Verify(byte[] publicKey, string statement, byte[] proof) => throw new EndOfStreamException("A truncated blob.");
    }

    private sealed record CapOutcome(string First, string AtCap, int Reloaded, string AfterReload, string Pushed);

    private sealed record ConvergeOutcome(string PushedDuplicate, string ToWhoiam, string ToRepository, int Lag, string AtWhoiam, string AtRepository);

    private sealed record ReceiptOwedOutcome(bool BindNeedsReceipt, string UnbindOutcome, bool UnbindNeedsReceipt, int OwedBefore, string BeforeSettle, string SettledWithout,
        string WithReceiptOutcome, bool WithReceiptNeedsReceipt, int OwedAfter, string SettledWith);

    private sealed record ReplayOutcome(string ReplayAtRepository, string ReplayPushedToWhoiam, string OriginCopied, string ReplayCopied, int LiveAtWhoiam, int LiveAtRepository, string ReplayStatus);

    private sealed record BoundsOutcome(int AfterJunk, int AfterGood, bool GoodKept, int ReadEntries, int Unreadable, int ReadReceipts, string ThrowingAccept, string ThrowingVerify);
}
