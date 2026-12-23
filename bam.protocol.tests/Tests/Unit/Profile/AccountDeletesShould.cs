using Bam.Data.Dynamic.Objects;
using Bam.Data.Objects;
using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Common;
using Bam.Protocol.Data.Keys;
using Bam.Protocol.Data.Links;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using Bam.Protocol.Tests.TestClasses;
using Bam.Storage;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Profile;

/// <summary>
/// The profile store's account-deletion members (bam.useraccounts#41): each removes what is left for one handle and
/// nothing of anyone else's, a repeat finds nothing, and a deleted key set's keys stay refused under any handle.
/// </summary>
[UnitTestMenu("Account deletes Should", Selector = "adel")]
public class AccountDeletesShould : UnitTestMenuContainer
{
    [UnitTest]
    public void DeleteEverythingRecordedForAHandleAndNothingElse()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(DeleteEverythingRecordedForAHandleAndNothingElse));

        When.A<EncryptedProfileRepository>("deletes alice's records while bob shares a certificate with her",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                RecordEverything(profiles, "alice");
                RecordEverything(profiles, "bob");
                profiles.SaveCertificate(new CertificateData { Hash = "shared-cert", HashAlgorithm = "SHA256", Pem = "shared" });
                profiles.SaveAgentCertificate(new AgentCertificateData { AgentHandle = "alice", CertificateHash = "shared-cert", CertificateHashAlgorithm = "SHA256" });
                profiles.SaveAgentCertificate(new AgentCertificateData { AgentHandle = "bob", CertificateHash = "shared-cert", CertificateHashAlgorithm = "SHA256" });

                DeleteCounts first = DeleteAll(profiles, "alice");
                DeleteCounts repeat = DeleteAll(profiles, "alice");
                return new DeleteEverythingOutcome(
                    first,
                    repeat,
                    profiles.FindPersonByHandle("alice") == null
                        && profiles.FindProfileByPersonHandle("alice") == null
                        && profiles.FindDeviceByHandle("alice-device") == null
                        && profiles.FindAgentByHandle("alice-agent") == null
                        && profiles.FindAgentCertificateByHandle("alice") == null
                        && profiles.FindCertificateByHash("alice-cert") == null
                        && profiles.FindPublicKeySetByHandle("alice") == null,
                    profiles.FindPersonByHandle("bob") != null
                        && profiles.FindProfileByPersonHandle("bob") != null
                        && profiles.FindDeviceByHandle("bob-device") != null
                        && profiles.FindAgentByHandle("bob-agent") != null
                        && profiles.FindAgentCertificateByHandle("bob") != null
                        && profiles.FindCertificateByHash("bob-cert") != null
                        && profiles.FindPublicKeySetByHandle("bob") != null,
                    profiles.FindCertificateByHash("shared-cert") != null);
            })
        .TheTest
        .ShouldPass<DeleteEverythingOutcome>((because, outcome) =>
        {
            because.ItsTrue($"one profile, person, device and agent went ({outcome.First})",
                outcome.First.Profiles == 1 && outcome.First.People == 1 && outcome.First.Devices == 1 && outcome.First.Agents == 1);
            because.ItsTrue($"both of alice's agent certificates and her own certificate went, three rows ({outcome.First.Certificates})", outcome.First.Certificates == 3);
            because.ItsTrue($"her key set went ({outcome.First.KeySets})", outcome.First.KeySets == 1);
            because.ItsTrue($"a repeat finds nothing ({outcome.Repeat})", outcome.Repeat == new DeleteCounts(0, 0, 0, 0, 0, 0));
            because.ItsTrue("nothing of alice's is found", outcome.AliceGone);
            because.ItsTrue("everything of bob's is still there", outcome.BobKept);
            because.ItsTrue("the certificate bob still refers to stays", outcome.SharedCertificateKept);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseADeletedAccountsKeysUnderAnyHandle()
    {
        RsaPublicPrivateKeyPair aliceKey = new RsaPublicPrivateKeyPair();
        RsaPublicPrivateKeyPair aliceNewKey = new RsaPublicPrivateKeyPair();
        RsaPublicPrivateKeyPair daveOldKey = new RsaPublicPrivateKeyPair();
        RsaPublicPrivateKeyPair daveKey = new RsaPublicPrivateKeyPair();
        RsaPublicPrivateKeyPair carolKey = new RsaPublicPrivateKeyPair();
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseADeletedAccountsKeysUnderAnyHandle));

        When.A<EncryptedProfileRepository>("deletes key sets, then presents their keys again",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "alice", PublicRsaKey = aliceKey.PublicKeyPem });
                int aliceRows = profiles.DeletePublicKeySets("alice");

                // dave rotates once, which leaves a tombstone holding his old key; deleting his key set removes the
                // tombstone too, so his old key must stay refused through the retired record.
                profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "dave", PublicRsaKey = daveOldKey.PublicKeyPem });
                PublicKeySetData daveRotation = new PublicKeySetData { KeySetHandle = "dave", PublicRsaKey = daveKey.PublicKeyPem };
                profiles.RotatePublicKeySet(daveRotation, PublicKeySetRegistrarShould.SignRotation(daveOldKey, daveOldKey.PublicKeyPem, daveRotation));
                int daveRows = profiles.DeletePublicKeySets("dave");

                bool bobRefused = Refused(() => profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "bob", PublicRsaKey = aliceKey.PublicKeyPem }));
                bool daveOldRefused = Refused(() => profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "erin", PublicRsaKey = daveOldKey.PublicKeyPem }));
                bool daveCurrentRefused = Refused(() => profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "frank", PublicRsaKey = daveKey.PublicKeyPem }));

                profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "carol", PublicRsaKey = carolKey.PublicKeyPem });
                PublicKeySetData carolToAlice = new PublicKeySetData { KeySetHandle = "carol", PublicRsaKey = aliceKey.PublicKeyPem };
                bool rotationRefused = Refused(() => profiles.RotatePublicKeySet(carolToAlice, PublicKeySetRegistrarShould.SignRotation(carolKey, carolKey.PublicKeyPem, carolToAlice)));

                bool handleFreed = !Refused(() => profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "alice", PublicRsaKey = aliceNewKey.PublicKeyPem }));
                int retired = store.RetrieveAll<RetiredKeyData>().Count();
                return new RetiredKeysOutcome(aliceRows, daveRows, bobRefused, daveOldRefused, daveCurrentRefused, rotationRefused, handleFreed, retired);
            })
        .TheTest
        .ShouldPass<RetiredKeysOutcome>((because, outcome) =>
        {
            because.ItsTrue($"alice's one row went ({outcome.AliceRows})", outcome.AliceRows == 1);
            because.ItsTrue($"dave's active row and tombstone went ({outcome.DaveRows})", outcome.DaveRows == 2);
            because.ItsTrue("alice's key is refused under another handle", outcome.BobRefused);
            because.ItsTrue("dave's rotated-away key is refused after its tombstone went", outcome.DaveOldRefused);
            because.ItsTrue("dave's current key is refused", outcome.DaveCurrentRefused);
            because.ItsTrue("rotating another handle to a retired key is refused", outcome.RotationRefused);
            because.ItsTrue("the deleted handle itself is free for a new key", outcome.HandleFreed);
            because.ItsTrue($"three keys are retired, each once ({outcome.Retired})", outcome.Retired == 3);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseABlankHandleForEveryDelete()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseABlankHandleForEveryDelete));

        When.A<EncryptedProfileRepository>("is asked to delete for a null, empty or whitespace handle",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                List<Func<string, int>> deletes = new List<Func<string, int>>
                {
                    profiles.DeleteProfiles, profiles.DeletePerson, profiles.DeleteDevices,
                    profiles.DeleteAgents, profiles.DeleteAgentCertificates, profiles.DeletePublicKeySets,
                    profiles.DeleteAgentsOfPerson, profiles.DeleteGroupMemberships
                };
                int refused = 0;
                foreach (Func<string, int> delete in deletes)
                {
                    foreach (string? blank in new[] { null, "", " " })
                    {
                        try
                        {
                            delete(blank!);
                        }
                        catch (ArgumentException)
                        {
                            refused++;
                        }
                    }
                }

                return refused;
            })
        .TheTest
        .ShouldPass<int>((because, refused) =>
        {
            because.ItsTrue($"all 24 calls were refused ({refused})", refused == 24);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FinishACertificateDeleteOnRetry()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(FinishACertificateDeleteOnRetry));

        When.A<EncryptedProfileRepository>("retries a certificate delete that stopped after one certificate (bam.protocol#290 review)",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                foreach (string hash in new[] { "first-cert", "second-cert" })
                {
                    profiles.SaveCertificate(new CertificateData { Hash = hash, HashAlgorithm = "SHA256", Pem = hash });
                    profiles.SaveAgentCertificate(new AgentCertificateData { AgentHandle = "alice", CertificateHash = hash, CertificateHashAlgorithm = "SHA256" });
                }

                // The state a failure after the first certificate leaves: certificates go before the links that find
                // them, so the links are all still there and lead to what's left.
                store.Delete(profiles.FindCertificateByHash("first-cert"));
                int retry = profiles.DeleteAgentCertificates("alice");
                int repeat = profiles.DeleteAgentCertificates("alice");
                bool allGone = profiles.FindCertificateByHash("second-cert") == null && profiles.FindAgentCertificateByHandle("alice") == null;
                return new RetryOutcome(retry, repeat, allGone);
            })
        .TheTest
        .ShouldPass<RetryOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the retry took the second certificate and both links ({outcome.Retry})", outcome.Retry == 3);
            because.ItsTrue($"a repeat finds nothing ({outcome.Repeat})", outcome.Repeat == 0);
            because.ItsTrue("no certificate or link of alice's is left", outcome.AllGone);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheLinksWhenTheStoreRefusesACertificateDelete()
    {
        RefusingObjectDataDeleter? refusing = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(KeepTheLinksWhenTheStoreRefusesACertificateDelete),
            deleter => refusing = new RefusingObjectDataDeleter(deleter));

        When.A<EncryptedProfileRepository>("deletes alice's certificates while the store refuses one (bam.protocol#290 review r2)",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                foreach (string hash in new[] { "first-cert", "second-cert" })
                {
                    profiles.SaveCertificate(new CertificateData { Hash = hash, HashAlgorithm = "SHA256", Pem = hash });
                    profiles.SaveAgentCertificate(new AgentCertificateData { AgentHandle = "alice", CertificateHash = hash, CertificateHashAlgorithm = "SHA256" });
                }

                refusing!.Refuse = data => data is CertificateData certificate && certificate.Hash == "second-cert";
                bool threw = false;
                try
                {
                    profiles.DeleteAgentCertificates("alice");
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }

                // Deleting links first (the order before round 1) would have removed them already, and the repeat
                // below would find nothing and leave second-cert behind.
                int linksAfterRefusal = store.RetrieveAll<AgentCertificateData>().Count(c => c.AgentHandle == "alice");

                // The store doesn't promise an order, so first-cert may or may not have gone before the refusal.
                int certificatesAfterRefusal = store.RetrieveAll<CertificateData>().Count();
                refusing.Refuse = null;
                int repeat = profiles.DeleteAgentCertificates("alice");
                bool allGone = !store.RetrieveAll<CertificateData>().Any() && !store.RetrieveAll<AgentCertificateData>().Any();
                return new RefusalOutcome(threw, linksAfterRefusal, certificatesAfterRefusal, repeat, allGone);
            })
        .TheTest
        .ShouldPass<RefusalOutcome>((because, outcome) =>
        {
            because.ItsTrue("the refusal surfaced as InvalidOperationException", outcome.Threw);
            because.ItsTrue($"both links are still there to find what's left ({outcome.LinksAfterRefusal})", outcome.LinksAfterRefusal == 2);
            because.ItsTrue($"the refused certificate is still there ({outcome.CertificatesAfterRefusal} left)", outcome.CertificatesAfterRefusal >= 1);
            because.ItsTrue($"the repeat took every certificate left and both links ({outcome.Repeat})", outcome.Repeat == outcome.CertificatesAfterRefusal + 2);
            because.ItsTrue("nothing is left", outcome.AllGone);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepASharedGroupWhenAPersonIsDeleted()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(KeepASharedGroupWhenAPersonIsDeleted));

        When.A<EncryptedProfileRepository>("deletes alice while she and bob share a group",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SavePerson(new PersonData { Handle = "alice", FirstName = "alice" });
                profiles.SavePerson(new PersonData { Handle = "bob", FirstName = "bob" });
                profiles.AddPersonToGroup("alice", "admins");
                profiles.AddPersonToGroup("bob", "admins");
                int deleted = profiles.DeletePerson("alice");
                int memberships = store.RetrieveAll<GroupMembershipData>().Count(m => m.PersonHandle == "alice");
                return new GroupOutcome(
                    deleted,
                    memberships,
                    profiles.FindGroupByName("admins") != null,
                    profiles.GetGroupsForPerson("bob").Any(g => g.Name == "admins"),
                    !profiles.GetGroupsForPerson("alice").Any(),
                    profiles.FindPersonByHandle("alice") == null);
            })
        .TheTest
        .ShouldPass<GroupOutcome>((because, outcome) =>
        {
            because.ItsTrue($"one person row went ({outcome.Deleted})", outcome.Deleted == 1);
            because.ItsTrue("the group stays", outcome.GroupKept);
            because.ItsTrue($"DeletePerson took alice's membership rows with her ({outcome.Memberships} left)", outcome.Memberships == 0);
            because.ItsTrue("bob is still in the group", outcome.BobStillMember);
            because.ItsTrue("alice is in no group", outcome.AliceInNoGroup);
            because.ItsTrue("alice is gone", outcome.AliceGone);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RetireAKeyOnceAndMatchItReencoded()
    {
        RsaPublicPrivateKeyPair ginaKey = new RsaPublicPrivateKeyPair();
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RetireAKeyOnceAndMatchItReencoded));

        When.A<EncryptedProfileRepository>("deletes a key set whose key is already retired, then sees it re-encoded",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "gina", PublicRsaKey = ginaKey.PublicKeyPem });
                string fingerprint = PublicKeyFingerprint.Of(ginaKey.PublicKeyPem)!;

                // As a repeat after a part-way failure finds it: the key is retired but its row is still there.
                store.Create(new RetiredKeyData { Fingerprint = fingerprint, RetiredUtc = DateTime.UtcNow });
                int rows = profiles.DeletePublicKeySets("gina");
                int records = store.RetrieveAll<RetiredKeyData>().Count(r => r.Fingerprint == fingerprint);

                // Same key, different bytes: CRLF line endings and a trailing newline.
                string reencoded = ginaKey.PublicKeyPem.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n";
                bool reencodedRefused = Refused(() => profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "hank", PublicRsaKey = reencoded }));
                return new RetireOnceOutcome(rows, records, reencoded != ginaKey.PublicKeyPem, reencodedRefused);
            })
        .TheTest
        .ShouldPass<RetireOnceOutcome>((because, outcome) =>
        {
            because.ItsTrue($"gina's row went ({outcome.Rows})", outcome.Rows == 1);
            because.ItsTrue($"her key is recorded once, not twice ({outcome.Records})", outcome.Records == 1);
            because.ItsTrue("the re-encoded key differs as text", outcome.BytesDiffer);
            because.ItsTrue("and is refused as the same key", outcome.ReencodedRefused);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepGroupMembershipsInTheStore()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(KeepGroupMembershipsInTheStore));

        When.A<EncryptedProfileRepository>("adds, re-adds and removes memberships, read through a second repository on the same store (bam.protocol#291)",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SavePerson(new PersonData { Handle = "alice", FirstName = "alice" });
                profiles.SavePerson(new PersonData { Handle = "bob", FirstName = "bob" });
                profiles.AddPersonToGroup("alice", "admins");
                profiles.AddPersonToGroup("alice", "admins");
                profiles.AddPersonToGroup("alice", "editors");
                profiles.AddPersonToGroup("bob", "admins");
                EncryptedProfileRepository reread = new EncryptedProfileRepository(store);
                List<string> aliceGroups = reread.GetGroupsForPerson("alice").Select(g => g.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
                int aliceRows = store.RetrieveAll<GroupMembershipData>().Count(m => m.PersonHandle == "alice");
                reread.RemovePersonFromGroup("alice", "admins");
                List<string> afterRemove = profiles.GetGroupsForPerson("alice").Select(g => g.Name).ToList();
                return new MembershipOutcome(string.Join(",", aliceGroups), aliceRows, string.Join(",", afterRemove),
                    profiles.GetGroupsForPerson("bob").Any(g => g.Name == "admins"), profiles.FindGroupByName("admins") != null);
            })
        .TheTest
        .ShouldPass<MembershipOutcome>((because, outcome) =>
        {
            because.ItsTrue($"alice is in admins and editors after a reread ({outcome.AliceGroups})", outcome.AliceGroups == "admins,editors");
            because.ItsTrue($"adding twice wrote one row per group ({outcome.AliceRows})", outcome.AliceRows == 2);
            because.ItsTrue($"removing admins leaves editors ({outcome.AfterRemove})", outcome.AfterRemove == "editors");
            because.ItsTrue("bob is still in admins", outcome.BobInAdmins);
            because.ItsTrue("the group itself stays", outcome.AdminsKept);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FindAndDeleteAPersonsAgents()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(FindAndDeleteAPersonsAgents));

        When.A<EncryptedProfileRepository>("saves agents for alice and bob, reads them back and deletes alice's (bam.protocol#291)",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SavePerson(new PersonData { Handle = "alice", FirstName = "alice" });
                profiles.SaveAgent(new AgentData { Handle = "agent-a1", ActorData = new ActorData { Handle = "alice" } });
                profiles.SaveAgent(new AgentData { Handle = "agent-a2", ActorData = new ActorData { Handle = "alice" } });
                profiles.SaveAgent(new AgentData { Handle = "agent-b1", ActorData = new ActorData { Handle = "bob" } });
                profiles.SaveAgent(new AgentData { Handle = "agent-loose" });

                EncryptedProfileRepository reread = new EncryptedProfileRepository(store);
                string? restoredPerson = reread.FindAgentByHandle("agent-a1")?.ActorData?.Handle;
                int aliceAgents = reread.FindAgentsByPersonHandle("alice").Count();
                int deleted = reread.DeleteAgentsOfPerson("alice");
                int repeat = reread.DeleteAgentsOfPerson("alice");
                return new AgentOutcome(restoredPerson, aliceAgents, deleted, repeat,
                    reread.FindAgentByHandle("agent-a1") == null && reread.FindAgentByHandle("agent-a2") == null,
                    reread.FindAgentsByPersonHandle("bob").Count(), reread.FindAgentByHandle("agent-loose") != null,
                    store.RetrieveAll<AgentPersonData>().Count(l => l.PersonHandle == "alice"));
            })
        .TheTest
        .ShouldPass<AgentOutcome>((because, outcome) =>
        {
            because.ItsTrue($"an agent's person is restored after a reread ({outcome.RestoredPerson})", outcome.RestoredPerson == "alice");
            because.ItsTrue($"alice has two agents ({outcome.AliceAgents})", outcome.AliceAgents == 2);
            because.ItsTrue($"both went ({outcome.Deleted}), a repeat finds none ({outcome.Repeat})", outcome.Deleted == 2 && outcome.Repeat == 0);
            because.ItsTrue("neither is found", outcome.AliceAgentsGone);
            because.ItsTrue($"bob keeps his agent ({outcome.BobAgents})", outcome.BobAgents == 1);
            because.ItsTrue("an agent with no person stays", outcome.LooseAgentKept);
            because.ItsTrue($"alice's link rows went ({outcome.AliceLinksLeft})", outcome.AliceLinksLeft == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTwoPeoplesAgentsApartWhenTheyShareAHandle()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(KeepTwoPeoplesAgentsApartWhenTheyShareAHandle));

        When.A<EncryptedProfileRepository>("saves an agent handle for alice and the same handle for mallory, then re-saves alice's row for carol (bam.protocol#293 review)",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                AgentData alices = profiles.SaveAgent(new AgentData { Handle = "laptop", ActorData = new ActorData { Handle = "alice" } });
                profiles.SaveAgent(new AgentData { Handle = "laptop", ActorData = new ActorData { Handle = "mallory" } });
                EncryptedProfileRepository reread = new EncryptedProfileRepository(store);
                List<string> aliceUuids = reread.FindAgentsByPersonHandle("alice").Select(a => a.Uuid).ToList();
                List<string> malloryUuids = reread.FindAgentsByPersonHandle("mallory").Select(a => a.Uuid).ToList();
                bool aliceOnlyHers = aliceUuids.Count == 1 && aliceUuids[0] == alices.Uuid;
                bool malloryNotAlices = malloryUuids.Count == 1 && malloryUuids[0] != alices.Uuid;

                alices.ActorData = new ActorData { Handle = "carol" };
                reread.SaveAgent(alices);
                int aliceAfterResave = reread.FindAgentsByPersonHandle("alice").Count();
                int carolAfterResave = reread.FindAgentsByPersonHandle("carol").Count();
                int linksForRow = store.RetrieveAll<AgentPersonData>().Count(l => l.AgentUuid == alices.Uuid);

                int deleted = reread.DeleteAgentsOfPerson("mallory");
                bool carolKept = reread.FindAgentsByPersonHandle("carol").Count() == 1;
                return new SharedHandleOutcome(aliceOnlyHers, malloryNotAlices, aliceAfterResave, carolAfterResave, linksForRow, deleted, carolKept);
            })
        .TheTest
        .ShouldPass<SharedHandleOutcome>((because, outcome) =>
        {
            because.ItsTrue("alice finds only her own agent row", outcome.AliceOnlyHers);
            because.ItsTrue("mallory doesn't find alice's row", outcome.MalloryNotAlices);
            because.ItsTrue($"after the re-save alice has none ({outcome.AliceAfterResave}) and carol one ({outcome.CarolAfterResave})", outcome.AliceAfterResave == 0 && outcome.CarolAfterResave == 1);
            because.ItsTrue($"the row has one link, not two ({outcome.LinksForRow})", outcome.LinksForRow == 1);
            because.ItsTrue($"deleting mallory's agents deletes one ({outcome.MalloryDeleted})", outcome.MalloryDeleted == 1);
            because.ItsTrue("carol's agent, which shares the handle, stays", outcome.CarolKept);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ForgetAnAgentsPersonWhenItIsDeletedByHandle()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(ForgetAnAgentsPersonWhenItIsDeletedByHandle));

        When.A<EncryptedProfileRepository>("deletes alice's agent by handle, then saves a personless agent under the same handle",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SaveAgent(new AgentData { Handle = "laptop", ActorData = new ActorData { Handle = "alice" } });
                int deleted = profiles.DeleteAgents("laptop");
                int linksLeft = store.RetrieveAll<AgentPersonData>().Count();
                profiles.SaveAgent(new AgentData { Handle = "laptop" });
                AgentData? found = new EncryptedProfileRepository(store).FindAgentByHandle("laptop");
                return new ForgetOutcome(deleted, linksLeft, found != null, found?.ActorData == null, profiles.FindAgentsByPersonHandle("alice").Count());
            })
        .TheTest
        .ShouldPass<ForgetOutcome>((because, outcome) =>
        {
            because.ItsTrue($"one agent went ({outcome.Deleted})", outcome.Deleted == 1);
            because.ItsTrue($"its link went with it ({outcome.LinksLeft} left)", outcome.LinksLeft == 0);
            because.ItsTrue("the new agent is found", outcome.NewFound);
            because.ItsTrue("the new agent has no person", outcome.NoPerson);
            because.ItsTrue($"alice has no agents ({outcome.AliceAgents})", outcome.AliceAgents == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseBadGroupArguments()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseBadGroupArguments));

        When.A<EncryptedProfileRepository>("calls the group members with blank arguments and an unknown person",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SavePerson(new PersonData { Handle = "alice", FirstName = "alice" });
                List<Action> calls = new List<Action>
                {
                    () => profiles.AddPersonToGroup("", "admins"),
                    () => profiles.AddPersonToGroup(" ", "admins"),
                    () => profiles.AddPersonToGroup("alice", ""),
                    () => profiles.AddPersonToGroup("alice", " "),
                    () => profiles.AddPersonToGroup("nobody", "admins"),
                    () => profiles.RemovePersonFromGroup("", "admins"),
                    () => profiles.RemovePersonFromGroup("alice", " "),
                };
                int refused = 0;
                foreach (Action call in calls)
                {
                    try { call(); } catch (ArgumentException) { refused++; }
                }

                return new BadGroupOutcome(refused, calls.Count, !profiles.GetGroupsForPerson(" ").Any(),
                    store.RetrieveAll<GroupMembershipData>().Count(), profiles.FindGroupByName("admins") == null);
            })
        .TheTest
        .ShouldPass<BadGroupOutcome>((because, outcome) =>
        {
            because.ItsTrue($"every call was refused ({outcome.Refused} of {outcome.Calls})", outcome.Refused == outcome.Calls);
            because.ItsTrue("a blank handle is in no group", outcome.BlankInNoGroup);
            because.ItsTrue($"no membership was written ({outcome.Memberships})", outcome.Memberships == 0);
            because.ItsTrue("no group was created for the unknown person", outcome.NoGroupCreated);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheLinksWhenTheStoreRefusesAnAgentDelete()
    {
        RefusingObjectDataDeleter? refusing = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(KeepTheLinksWhenTheStoreRefusesAnAgentDelete),
            deleter => refusing = new RefusingObjectDataDeleter(deleter));

        When.A<EncryptedProfileRepository>("deletes alice's agents while the store refuses one (bam.protocol#293 review r2)",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SaveAgent(new AgentData { Handle = "agent-a1", ActorData = new ActorData { Handle = "alice" } });
                profiles.SaveAgent(new AgentData { Handle = "agent-a2", ActorData = new ActorData { Handle = "alice" } });

                refusing!.Refuse = data => data is AgentData agent && agent.Handle == "agent-a2";
                bool threw = false;
                try
                {
                    profiles.DeleteAgentsOfPerson("alice");
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }

                // Links go after the agents, so both are still there to find what's left. The store promises no order,
                // so agent-a1 may or may not have gone before the refusal.
                int linksAfterRefusal = store.RetrieveAll<AgentPersonData>().Count(l => l.PersonHandle == "alice");
                int agentsAfterRefusal = store.RetrieveAll<AgentData>().Count();
                refusing.Refuse = null;
                int repeat = profiles.DeleteAgentsOfPerson("alice");
                bool allGone = !store.RetrieveAll<AgentData>().Any() && !store.RetrieveAll<AgentPersonData>().Any();
                return new AgentRefusalOutcome(threw, linksAfterRefusal, agentsAfterRefusal, repeat, allGone);
            })
        .TheTest
        .ShouldPass<AgentRefusalOutcome>((because, outcome) =>
        {
            because.ItsTrue("the refusal surfaced as InvalidOperationException", outcome.Threw);
            because.ItsTrue($"both links are still there ({outcome.LinksAfterRefusal})", outcome.LinksAfterRefusal == 2);
            because.ItsTrue($"the refused agent is still there ({outcome.AgentsAfterRefusal} left)", outcome.AgentsAfterRefusal >= 1);
            because.ItsTrue($"the repeat took every agent left ({outcome.Repeat})", outcome.Repeat == outcome.AgentsAfterRefusal);
            because.ItsTrue("no agent or link is left", outcome.AllGone);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepThePersonWhenTheStoreRefusesAMembershipDelete()
    {
        RefusingObjectDataDeleter? refusing = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(KeepThePersonWhenTheStoreRefusesAMembershipDelete),
            deleter => refusing = new RefusingObjectDataDeleter(deleter));

        When.A<EncryptedProfileRepository>("deletes alice while the store refuses one of her memberships (bam.protocol#293 review r2)",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SavePerson(new PersonData { Handle = "alice", FirstName = "alice" });
                profiles.AddPersonToGroup("alice", "admins");
                profiles.AddPersonToGroup("alice", "editors");

                refusing!.Refuse = data => data is GroupMembershipData membership && membership.GroupName == "editors";
                bool threw = false;
                try
                {
                    profiles.DeletePerson("alice");
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }

                bool personKept = profiles.FindPersonByHandle("alice") != null;
                bool editorsKept = store.RetrieveAll<GroupMembershipData>().Any(m => m.PersonHandle == "alice" && m.GroupName == "editors");
                refusing.Refuse = null;
                int repeat = profiles.DeletePerson("alice");
                bool allGone = profiles.FindPersonByHandle("alice") == null && !store.RetrieveAll<GroupMembershipData>().Any();
                return new MembershipRefusalOutcome(threw, personKept, editorsKept, repeat, allGone);
            })
        .TheTest
        .ShouldPass<MembershipRefusalOutcome>((because, outcome) =>
        {
            because.ItsTrue("the refusal surfaced as InvalidOperationException", outcome.Threw);
            because.ItsTrue("the person row stays while a membership is left", outcome.PersonKept);
            because.ItsTrue("the refused membership stays", outcome.EditorsKept);
            because.ItsTrue($"the repeat deleted the person ({outcome.Repeat})", outcome.Repeat == 1);
            because.ItsTrue("no membership or person is left", outcome.AllGone);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void PurgeAHandlesArchivedKeySetsAndRetireTheirKeys()
    {
        RsaPublicPrivateKeyPair aliceKey = new RsaPublicPrivateKeyPair();
        RsaPublicPrivateKeyPair aliceDuplicateKey = new RsaPublicPrivateKeyPair();
        RsaPublicPrivateKeyPair bobKey = new RsaPublicPrivateKeyPair();
        RsaPublicPrivateKeyPair bobDuplicateKey = new RsaPublicPrivateKeyPair();
        PurgingStore store = PurgingStore.Create(nameof(PurgeAHandlesArchivedKeySetsAndRetireTheirKeys));

        When.A<EncryptedProfileRepository>("deletes alice's key sets after the audit archived a duplicate of hers and of bob's (bam.protocol#314)",
            () => store.Profiles,
            (profiles) =>
            {
                DateTime baseline = DateTime.UtcNow;
                PlantKeySet(store.Repository, "alice", aliceKey.PublicKeyPem, baseline);
                PlantKeySet(store.Repository, "alice", aliceDuplicateKey.PublicKeyPem, baseline.AddSeconds(1));
                PlantKeySet(store.Repository, "bob", bobKey.PublicKeyPem, baseline);
                PlantKeySet(store.Repository, "bob", bobDuplicateKey.PublicKeyPem, baseline.AddSeconds(1));
                PublicKeySetRepairResult repair = store.Audit.Repair(store.Audit.FindDuplicates());

                int deleted = profiles.DeletePublicKeySets("alice");
                int repeat = profiles.DeletePublicKeySets("alice");
                List<string> archivedHandles = ArchivedKeySetHandles(store);
                // The audit keeps one row per handle and archives the other; take each archived row's key from its report.
                string aliceArchivedKey = repair.Archived.Single(row => row.KeySetHandle == "alice").PublicRsaKey;
                string bobArchivedKey = repair.Archived.Single(row => row.KeySetHandle == "bob").PublicRsaKey;
                bool aliceDuplicateRefused = Refused(() => profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "erin", PublicRsaKey = aliceArchivedKey }));
                bool bobDuplicateAllowed = !Refused(() => profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "frank", PublicRsaKey = bobArchivedKey }));
                return new ArchivedKeySetsOutcome(repair.Archived.Count, deleted, repeat, archivedHandles,
                    profiles.FindPublicKeySetByHandle("bob") != null, aliceDuplicateRefused, bobDuplicateAllowed);
            })
        .TheTest
        .ShouldPass<ArchivedKeySetsOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the audit archived one duplicate per handle ({outcome.ArchivedByAudit})", outcome.ArchivedByAudit == 2);
            because.ItsTrue($"alice's live row and archived row went ({outcome.Deleted})", outcome.Deleted == 2);
            because.ItsTrue($"a repeat finds nothing ({outcome.Repeat})", outcome.Repeat == 0);
            because.ItsTrue($"only bob's archived row is left ({string.Join(", ", outcome.ArchivedHandles)})", outcome.ArchivedHandles.SequenceEqual(new[] { "bob" }));
            because.ItsTrue("bob's live key set is untouched", outcome.BobLiveKept);
            because.ItsTrue("the key in alice's archived row is retired: refused under another handle", outcome.AliceDuplicateRefused);
            because.ItsTrue("the key in bob's archived row isn't retired", outcome.BobDuplicateAllowed);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LeaveAKeyAnotherHandleStillHoldsUnretired()
    {
        RsaPublicPrivateKeyPair sharedKey = new RsaPublicPrivateKeyPair();
        PurgingStore store = PurgingStore.Create(nameof(LeaveAKeyAnotherHandleStillHoldsUnretired));

        When.A<EncryptedProfileRepository>("deletes alice whose archived row shares a key with bob's live row (bam.protocol#316 review)",
            () => store.Profiles,
            (profiles) =>
            {
                // A legacy store: bob and alice hold the same key, bob's row older; the audit keeps bob's and archives alice's.
                DateTime baseline = DateTime.UtcNow;
                PlantKeySet(store.Repository, "bob", sharedKey.PublicKeyPem, baseline);
                PlantKeySet(store.Repository, "alice", sharedKey.PublicKeyPem, baseline.AddSeconds(1));
                PublicKeySetRepairResult repair = store.Audit.Repair(store.Audit.FindDuplicates());

                int deleted = profiles.DeletePublicKeySets("alice");
                int retiredAfterAlice = store.Repository.RetrieveAll<RetiredKeyData>().Count();

                // bob rotates, keeping the shared key and adding an ECC key, signed with the shared key.
                PublicKeySetData bobRotation = new PublicKeySetData
                {
                    KeySetHandle = "bob",
                    PublicRsaKey = sharedKey.PublicKeyPem,
                    PublicEccKey = new EccPublicPrivateKeyPair().PublicKeyPem,
                };
                bool bobRotated = !RefusedAny(() => profiles.RotatePublicKeySet(bobRotation, PublicKeySetRegistrarShould.SignRotation(sharedKey, sharedKey.PublicKeyPem, bobRotation)));
                bool refusedForCarol = RefusedAny(() => profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "carol", PublicRsaKey = sharedKey.PublicKeyPem }));

                profiles.DeletePublicKeySets("bob");
                bool retiredAfterBob = Refused(() => profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = "dan", PublicRsaKey = sharedKey.PublicKeyPem }));
                return new SharedKeyOutcome(repair.Archived.Count(row => row.KeySetHandle == "alice"), deleted, retiredAfterAlice, bobRotated, refusedForCarol, retiredAfterBob);
            })
        .TheTest
        .ShouldPass<SharedKeyOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the audit archived alice's row ({outcome.AliceArchived})", outcome.AliceArchived == 1);
            because.ItsTrue($"alice's archived row went ({outcome.Deleted})", outcome.Deleted == 1);
            because.ItsTrue($"deleting alice retired nothing bob still holds ({outcome.RetiredAfterAlice})", outcome.RetiredAfterAlice == 0);
            because.ItsTrue("bob can still rotate, keeping the shared key", outcome.BobRotated);
            because.ItsTrue("the shared key is still refused under a third handle while bob holds it", outcome.RefusedForCarol);
            because.ItsTrue("after bob is deleted too, the key is retired", outcome.RetiredAfterBob);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LeaveALiveSharedKeyUnretiredWithoutAnAudit()
    {
        RsaPublicPrivateKeyPair sharedKey = new RsaPublicPrivateKeyPair();
        PurgingStore store = PurgingStore.Create(nameof(LeaveALiveSharedKeyUnretiredWithoutAnAudit));

        When.A<EncryptedProfileRepository>("deletes alice whose live row shares a key with bob's, before any audit (bam.protocol#316 review, round 2)",
            () => store.Profiles,
            (profiles) =>
            {
                DateTime baseline = DateTime.UtcNow;
                PlantKeySet(store.Repository, "bob", sharedKey.PublicKeyPem, baseline);
                PlantKeySet(store.Repository, "alice", sharedKey.PublicKeyPem, baseline.AddSeconds(1));

                int deleted = profiles.DeletePublicKeySets("alice");
                int retired = store.Repository.RetrieveAll<RetiredKeyData>().Count();
                PublicKeySetData bobRotation = new PublicKeySetData
                {
                    KeySetHandle = "bob",
                    PublicRsaKey = sharedKey.PublicKeyPem,
                    PublicEccKey = new EccPublicPrivateKeyPair().PublicKeyPem,
                };
                bool bobRotated = !RefusedAny(() => profiles.RotatePublicKeySet(bobRotation, PublicKeySetRegistrarShould.SignRotation(sharedKey, sharedKey.PublicKeyPem, bobRotation)));
                return new LiveSharedKeyOutcome(deleted, retired, bobRotated);
            })
        .TheTest
        .ShouldPass<LiveSharedKeyOutcome>((because, outcome) =>
        {
            because.ItsTrue($"alice's live row went ({outcome.Deleted})", outcome.Deleted == 1);
            because.ItsTrue($"nothing bob holds was retired ({outcome.Retired})", outcome.Retired == 0);
            because.ItsTrue("bob can still rotate, keeping the shared key", outcome.BobRotated);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepARevokedSharedKeyRefusedAfterTheRevokingHandleIsDeleted()
    {
        RsaPublicPrivateKeyPair sharedKey = new RsaPublicPrivateKeyPair();
        PurgingStore store = PurgingStore.Create(nameof(KeepARevokedSharedKeyRefusedAfterTheRevokingHandleIsDeleted));

        When.A<EncryptedProfileRepository>("deletes alice whose revoked row holds a key bob's active row still has (bam.protocol#316 review, round 2)",
            () => store.Profiles,
            (profiles) =>
            {
                DateTime baseline = DateTime.UtcNow;
                PlantKeySet(store.Repository, "bob", sharedKey.PublicKeyPem, baseline);
                PublicKeySetData aliceRevoked = PlantKeySet(store.Repository, "alice", sharedKey.PublicKeyPem, baseline.AddSeconds(1));
                aliceRevoked.RevokedUtc = baseline.AddSeconds(2);
                store.Repository.Update(aliceRevoked);

                PublicKeySetData bobRotation = new PublicKeySetData
                {
                    KeySetHandle = "bob",
                    PublicRsaKey = sharedKey.PublicKeyPem,
                    PublicEccKey = new EccPublicPrivateKeyPair().PublicKeyPem,
                };
                bool refusedBefore = RefusedAny(() => profiles.RotatePublicKeySet(bobRotation, PublicKeySetRegistrarShould.SignRotation(sharedKey, sharedKey.PublicKeyPem, bobRotation)));
                profiles.DeletePublicKeySets("alice");
                bool refusedAfter = RefusedAny(() => profiles.RotatePublicKeySet(bobRotation, PublicKeySetRegistrarShould.SignRotation(sharedKey, sharedKey.PublicKeyPem, bobRotation)));
                return new RevokedSharedKeyOutcome(refusedBefore, refusedAfter, store.Repository.RetrieveAll<RetiredKeyData>().Count());
            })
        .TheTest
        .ShouldPass<RevokedSharedKeyOutcome>((because, outcome) =>
        {
            because.ItsTrue("bob's rotation keeping the revoked key is refused before the delete", outcome.RefusedBefore);
            because.ItsTrue("and still refused after alice is deleted", outcome.RefusedAfter);
            because.ItsTrue($"the revoked row's key was retired ({outcome.Retired})", outcome.Retired == 1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void StopWhenAnArchivedKeySetCanNotBeRead()
    {
        RsaPublicPrivateKeyPair aliceKey = new RsaPublicPrivateKeyPair();
        PurgingStore store = PurgingStore.Create(nameof(StopWhenAnArchivedKeySetCanNotBeRead));

        When.A<EncryptedProfileRepository>("refuses to report a key-set delete done while an archived row can't be read (bam.protocol#314)",
            () => store.Profiles,
            (profiles) =>
            {
                DateTime baseline = DateTime.UtcNow;
                PlantKeySet(store.Repository, "alice", aliceKey.PublicKeyPem, baseline);
                PlantKeySet(store.Repository, "alice", new RsaPublicPrivateKeyPair().PublicKeyPem, baseline.AddSeconds(1));
                store.Audit.Repair(store.Audit.FindDuplicates());
                string archived = Directory.GetDirectories(ArchivePaths.GetTypeDirectory(store.RootPath, typeof(PublicKeySetData))).Single();
                File.WriteAllText(Path.Combine(archived, nameof(PublicKeySetData.KeySetHandle), "1", "dat"), new string('0', 64));

                string? refusal = null;
                try
                {
                    profiles.DeletePublicKeySets("alice");
                }
                catch (InvalidOperationException ex)
                {
                    refusal = ex.Message;
                }

                return new UnreadableArchiveOutcome(refusal, Directory.Exists(archived));
            })
        .TheTest
        .ShouldPass<UnreadableArchiveOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the delete throws, naming the unreadable row ({outcome.Refusal})", outcome.Refusal is not null && outcome.Refusal.Contains("couldn't be read"));
            because.ItsTrue("the unreadable archived row is kept for an operator", outcome.ArchiveKept);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static PublicKeySetData PlantKeySet(ObjectDataRepository repository, string handle, string rsaPem, DateTime created)
    {
        return repository.Create(new PublicKeySetData
        {
            KeySetHandle = handle,
            PublicRsaKey = rsaPem,
            Created = created,
            Uuid = Guid.NewGuid().ToString(),
            Cuid = Bam.Cuid.Generate()
        });
    }

    private static List<string> ArchivedKeySetHandles(PurgingStore store)
    {
        List<string> handles = new List<string>();
        store.Purger.PurgeAsync<PublicKeySetData>(row =>
        {
            handles.Add(row.KeySetHandle);
            return false;
        }).GetAwaiter().GetResult();
        return handles;
    }

    private static void RecordEverything(EncryptedProfileRepository profiles, string handle)
    {
        profiles.SavePerson(new PersonData { Handle = handle, FirstName = handle });
        profiles.SaveProfile(new ProfileData { PersonHandle = handle, ProfileHandle = handle + "-profile", Name = handle });
        profiles.SaveDevice(new DeviceData { Handle = handle + "-device" });
        profiles.SaveAgent(new AgentData { Handle = handle + "-agent" });
        profiles.SaveCertificate(new CertificateData { Hash = handle + "-cert", HashAlgorithm = "SHA256", Pem = handle });
        profiles.SaveAgentCertificate(new AgentCertificateData { AgentHandle = handle, CertificateHash = handle + "-cert", CertificateHashAlgorithm = "SHA256" });
        profiles.SavePublicKeySet(new PublicKeySetData { KeySetHandle = handle, PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem });
    }

    private static DeleteCounts DeleteAll(EncryptedProfileRepository profiles, string handle)
    {
        return new DeleteCounts(
            profiles.DeleteProfiles(handle),
            profiles.DeletePerson(handle),
            profiles.DeleteDevices(handle + "-device"),
            profiles.DeleteAgents(handle + "-agent"),
            profiles.DeleteAgentCertificates(handle),
            profiles.DeletePublicKeySets(handle));
    }

    /// <summary>
    /// A profile store whose repository can purge its archive, with the audit that archives duplicates into it.
    /// </summary>
    private sealed class PurgingStore
    {
        public required string RootPath { get; init; }

        public required ObjectDataRepository Repository { get; init; }

        public required IObjectDataArchivePurger Purger { get; init; }

        public required PublicKeySetAudit Audit { get; init; }

        public required EncryptedProfileRepository Profiles { get; init; }

        public static PurgingStore Create(string testName)
        {
            string rootPath = Path.GetFullPath($"./.bam/tests/{testName}");
            if (Directory.Exists(rootPath))
            {
                Directory.Delete(rootPath, true);
            }

            AesKey aesKey = new AesKey();
            ICompositeKeyCalculator compositeKeyCalculator = new CompositeKeyCalculator();
            IObjectDataFactory factory = new ObjectDataFactory(new ObjectDataLocatorFactory(new ObjectDataIdentityCalculator()), new JsonObjectDataEncoder());
            IObjectDataStorageManager storageManager = new EncryptedFsObjectDataStorageManager(new RootStorageHolder(rootPath), factory, new AesEncryptor(aesKey), new AesDecryptor(aesKey));
            IObjectDataReader reader = new ObjectDataReader(storageManager);
            IObjectDataIndexer indexer = new ObjectDataIndexer(storageManager, compositeKeyCalculator);
            IObjectDataSearchIndexer searchIndexer = new ObjectDataSearchIndexer(storageManager, indexer);
            IObjectDataArchiver archiver = new ObjectDataArchiver(factory, storageManager, compositeKeyCalculator);
            ObjectDataRepository repository = new ObjectDataRepository(factory, new ObjectDataWriter(factory, storageManager), indexer,
                new ObjectDataDeleter(factory, storageManager, compositeKeyCalculator), archiver, reader,
                new ObjectDataSearcher(searchIndexer, reader, indexer), searchIndexer, compositeKeyCalculator);
            IObjectDataArchivePurger purger = new ObjectDataArchivePurger(factory, storageManager);
            EncryptedProfileRepository profiles = new EncryptedProfileRepository(repository,
                new PublicKeySetRegistrar(repository, KeySetRotationProofChain.Default()),
                new KeySetRevocation(repository, new RsaRevocationAuthority(new RsaSignatureProvider(), new StaticAdminPublicKeySource(null))),
                new PublicKeySetResolver(repository),
                purger);
            return new PurgingStore
            {
                RootPath = rootPath,
                Repository = repository,
                Purger = purger,
                Audit = new PublicKeySetAudit(repository, archiver, searchIndexer),
                Profiles = profiles
            };
        }
    }

    private sealed record ArchivedKeySetsOutcome(int ArchivedByAudit, int Deleted, int Repeat, List<string> ArchivedHandles, bool BobLiveKept, bool AliceDuplicateRefused, bool BobDuplicateAllowed);

    private sealed record UnreadableArchiveOutcome(string? Refusal, bool ArchiveKept);

    private sealed record LiveSharedKeyOutcome(int Deleted, int Retired, bool BobRotated);

    private sealed record RevokedSharedKeyOutcome(bool RefusedBefore, bool RefusedAfter, int Retired);

    private sealed record SharedKeyOutcome(int AliceArchived, int Deleted, int RetiredAfterAlice, bool BobRotated, bool RefusedForCarol, bool RetiredAfterBob);

    /// <summary>
    /// True when registration or rotation refuses the key for any reason: retired, revoked, or held by another handle.
    /// </summary>
    private static bool RefusedAny(Action present)
    {
        try
        {
            present();
            return false;
        }
        catch (KeySetRegistrationException)
        {
            // RevokedKeyMaterialException and PublicKeySetKeyMaterialConflictException both derive from it.
            return true;
        }
    }

    private static bool Refused(Action present)
    {
        try
        {
            present();
            return false;
        }
        catch (RevokedKeyMaterialException)
        {
            return true;
        }
    }

    private sealed record AgentRefusalOutcome(bool Threw, int LinksAfterRefusal, int AgentsAfterRefusal, int Repeat, bool AllGone);

    private sealed record MembershipRefusalOutcome(bool Threw, bool PersonKept, bool EditorsKept, int Repeat, bool AllGone);

    private sealed record SharedHandleOutcome(bool AliceOnlyHers, bool MalloryNotAlices, int AliceAfterResave, int CarolAfterResave, int LinksForRow, int MalloryDeleted, bool CarolKept);

    private sealed record ForgetOutcome(int Deleted, int LinksLeft, bool NewFound, bool NoPerson, int AliceAgents);

    private sealed record BadGroupOutcome(int Refused, int Calls, bool BlankInNoGroup, int Memberships, bool NoGroupCreated);

    private sealed record MembershipOutcome(string AliceGroups, int AliceRows, string AfterRemove, bool BobInAdmins, bool AdminsKept);

    private sealed record AgentOutcome(string? RestoredPerson, int AliceAgents, int Deleted, int Repeat, bool AliceAgentsGone, int BobAgents, bool LooseAgentKept, int AliceLinksLeft);

    private sealed record RefusalOutcome(bool Threw, int LinksAfterRefusal, int CertificatesAfterRefusal, int Repeat, bool AllGone);

    private sealed record RetryOutcome(int Retry, int Repeat, bool AllGone);

    private sealed record GroupOutcome(int Deleted, int Memberships, bool GroupKept, bool BobStillMember, bool AliceInNoGroup, bool AliceGone);

    private sealed record RetireOnceOutcome(int Rows, int Records, bool BytesDiffer, bool ReencodedRefused);

    private sealed record DeleteCounts(int Profiles, int People, int Devices, int Agents, int Certificates, int KeySets);

    private sealed record DeleteEverythingOutcome(DeleteCounts First, DeleteCounts Repeat, bool AliceGone, bool BobKept, bool SharedCertificateKept);

    private sealed record RetiredKeysOutcome(int AliceRows, int DaveRows, bool BobRefused, bool DaveOldRefused, bool DaveCurrentRefused, bool RotationRefused, bool HandleFreed, int Retired);
}
