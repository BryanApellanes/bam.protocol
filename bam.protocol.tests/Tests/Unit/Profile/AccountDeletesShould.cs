using Bam.Data.Objects;
using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Common;
using Bam.Protocol.Data.Keys;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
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

    private sealed record DeleteCounts(int Profiles, int People, int Devices, int Agents, int Certificates, int KeySets);

    private sealed record DeleteEverythingOutcome(DeleteCounts First, DeleteCounts Repeat, bool AliceGone, bool BobKept, bool SharedCertificateKept);

    private sealed record RetiredKeysOutcome(int AliceRows, int DaveRows, bool BobRefused, bool DaveOldRefused, bool DaveCurrentRefused, bool RotationRefused, bool HandleFreed, int Retired);
}
