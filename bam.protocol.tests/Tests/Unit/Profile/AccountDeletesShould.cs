using Bam.Data.Objects;
using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Common;
using Bam.Protocol.Data.Keys;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using Bam.Protocol.Tests.TestClasses;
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
                    profiles.DeleteAgents, profiles.DeleteAgentCertificates, profiles.DeletePublicKeySets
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
            because.ItsTrue($"all 18 calls were refused ({refused})", refused == 18);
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
                // Memberships themselves aren't persisted yet (bam.protocol#291), so only the group row and bob's
                // person row are checked here.
                return new GroupOutcome(
                    deleted,
                    profiles.FindGroupByName("admins") != null,
                    profiles.FindPersonByHandle("bob") != null,
                    profiles.FindPersonByHandle("alice") == null);
            })
        .TheTest
        .ShouldPass<GroupOutcome>((because, outcome) =>
        {
            because.ItsTrue($"one person row went ({outcome.Deleted})", outcome.Deleted == 1);
            because.ItsTrue("the group stays", outcome.GroupKept);
            because.ItsTrue("bob is still there", outcome.BobKept);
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

    private sealed record RefusalOutcome(bool Threw, int LinksAfterRefusal, int CertificatesAfterRefusal, int Repeat, bool AllGone);

    private sealed record RetryOutcome(int Retry, int Repeat, bool AllGone);

    private sealed record GroupOutcome(int Deleted, bool GroupKept, bool BobKept, bool AliceGone);

    private sealed record RetireOnceOutcome(int Rows, int Records, bool BytesDiffer, bool ReencodedRefused);

    private sealed record DeleteCounts(int Profiles, int People, int Devices, int Agents, int Certificates, int KeySets);

    private sealed record DeleteEverythingOutcome(DeleteCounts First, DeleteCounts Repeat, bool AliceGone, bool BobKept, bool SharedCertificateKept);

    private sealed record RetiredKeysOutcome(int AliceRows, int DaveRows, bool BobRefused, bool DaveOldRefused, bool DaveCurrentRefused, bool RotationRefused, bool HandleFreed, int Retired);
}
