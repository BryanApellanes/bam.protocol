using Bam.Data.Objects;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Links;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using Bam.Protocol.Profile.Registration;
using Bam.Test;
using Bam.Protocol.Tests.TestClasses;

namespace Bam.Protocol.Tests.Unit.Profile;

/// <summary>
/// Deleting an organization (bam.protocol#341): onboarding undoes an organization it created, and must never take one
/// that holds anyone's data.
/// </summary>
[UnitTestMenu("Organization delete Should", Selector = "odel")]
public class OrganizationDeleteShould : UnitTestMenuContainer
{
    [UnitTest]
    public void DeleteAnEmptyOrganizationOnceAndLeaveOthers()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(DeleteAnEmptyOrganizationOnceAndLeaveOthers));

        When.A<ProfileManager>("removes contoso, which holds nothing, while fabrikam stays",
            () => new ProfileManager(new EncryptedProfileRepository(store)),
            (profiles) =>
            {
                profiles.RegisterOrganization(new OrganizationRegistrationData { Handle = "contoso", Name = "Contoso" });
                profiles.RegisterOrganization(new OrganizationRegistrationData { Handle = "fabrikam", Name = "Fabrikam" });
                bool removed = profiles.RemoveOrganization("contoso");
                bool again = profiles.RemoveOrganization("contoso");
                bool unknown = profiles.RemoveOrganization("nobody");
                string blank = Catch(() => profiles.RemoveOrganization(" "));
                bool contosoGone = profiles.FindOrganizationByHandle("contoso") is null;
                string reRegistered = Catch(() => profiles.RegisterOrganization(new OrganizationRegistrationData { Handle = "contoso", Name = "Someone else" }) is not null);
                string otherCase = Catch(() => profiles.RegisterOrganization(new OrganizationRegistrationData { Handle = "CONTOSO", Name = "Someone else" }) is not null);
                string fresh = Catch(() => profiles.RegisterOrganization(new OrganizationRegistrationData { Handle = "contoso2", Name = "Contoso 2" }) is not null);
                IProfileManager asked = profiles;
                string retired = $"{asked.IsRetiredOrganizationHandle("contoso")},{asked.IsRetiredOrganizationHandle("Contoso")},{asked.IsRetiredOrganizationHandle("fabrikam")},{asked.IsRetiredOrganizationHandle("contoso2")}";
                return new EmptyOutcome(removed, again, unknown, contosoGone, profiles.FindOrganizationByHandle("fabrikam") is not null, blank, reRegistered, otherCase, fresh, profiles.FindOrganizationByHandle("contoso") is null, retired);
            })
        .TheTest
        .ShouldPass<EmptyOutcome>((because, outcome) =>
        {
            because.ItsTrue("the first remove reports it removed contoso", outcome.Removed);
            because.ItsTrue("a repeat finds nothing to remove", !outcome.Again);
            because.ItsTrue("an unknown handle removes nothing", !outcome.Unknown);
            because.ItsTrue("contoso is no longer found", outcome.ContosoGone);
            because.ItsTrue("fabrikam is still there", outcome.FabrikamKept);
            because.ItsTrue($"a blank handle is refused ({outcome.Blank})", outcome.Blank.StartsWith(nameof(ArgumentException), StringComparison.Ordinal));
            because.ItsTrue($"the deleted handle stays reserved, with an exception callers can catch ({outcome.ReRegistered})", outcome.ReRegistered == "OrganizationHandleRetiredException: The handle 'contoso' belonged to a deleted organization and can't be registered again.");
            because.ItsTrue($"in any case ({outcome.OtherCase})", outcome.OtherCase.StartsWith(nameof(OrganizationHandleRetiredException) + ":", StringComparison.Ordinal));
            because.ItsTrue($"and the manager's interface can tell first ({outcome.Retired})", outcome.Retired == "True,True,False,False");
            because.ItsTrue($"a different handle still registers ({outcome.Fresh})", outcome.Fresh == "no exception");
            because.ItsTrue("and nothing took contoso again", outcome.StillGone);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnOrganizationThatHoldsPeopleOrRecords()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseAnOrganizationThatHoldsPeopleOrRecords));

        When.A<EncryptedProfileRepository>("refuses contoso while alice is in its group, and northwind while it has an address",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                ProfileManager manager = new ProfileManager(profiles);
                manager.RegisterOrganization(new OrganizationRegistrationData { Handle = "contoso", Name = "Contoso" });
                manager.RegisterOrganization(new OrganizationRegistrationData { Handle = "contosoltd", Name = "Contoso Ltd" });
                manager.RegisterOrganization(new OrganizationRegistrationData { Handle = "northwind", Name = "Northwind" });
                profiles.SavePerson(new PersonData { Handle = "alice", FirstName = "alice" });
                profiles.AddPersonToGroup("alice", EncryptedProfileRepository.TenantGroupPrefix("contoso") + "members");
                store.Create(new OrganizationMailingAddress { OrganizationHandle = "northwind" });

                string withPerson = Catch(() => manager.RemoveOrganization("contoso"));
                bool contosoKept = manager.FindOrganizationByHandle("contoso") is not null;
                string withAddress = Catch(() => profiles.DeleteOrganization("northwind") > 0);
                bool northwindKept = manager.FindOrganizationByHandle("northwind") is not null;

                // tenant/contoso/ is not tenant/contosoltd/: bob in contosoltd's group must not hold contoso, and
                // alice in contoso's must not hold contosoltd.
                profiles.SavePerson(new PersonData { Handle = "bob", FirstName = "bob" });
                profiles.AddPersonToGroup("bob", EncryptedProfileRepository.TenantGroupPrefix("contosoltd") + "members");
                profiles.RemovePersonFromGroup("alice", EncryptedProfileRepository.TenantGroupPrefix("contoso") + "members");
                bool removedOnceEmpty = manager.RemoveOrganization("contoso");
                profiles.RemovePersonFromGroup("bob", EncryptedProfileRepository.TenantGroupPrefix("contosoltd") + "members");
                profiles.AddPersonToGroup("alice", EncryptedProfileRepository.TenantGroupPrefix("contoso") + "members");
                bool neighbourRemoved = manager.RemoveOrganization("contosoltd");
                return new HeldOutcome(withPerson, contosoKept, withAddress, northwindKept, neighbourRemoved, removedOnceEmpty);
            })
        .TheTest
        .ShouldPass<HeldOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a person in its group stops the delete ({outcome.WithPerson})",
                outcome.WithPerson.StartsWith(nameof(InvalidOperationException), StringComparison.Ordinal) && outcome.WithPerson.Contains("1 person in its groups", StringComparison.Ordinal));
            because.ItsTrue("and contoso is left in place", outcome.ContosoKept);
            because.ItsTrue($"a mailing address stops it too ({outcome.WithAddress})",
                outcome.WithAddress.StartsWith(nameof(InvalidOperationException), StringComparison.Ordinal) && outcome.WithAddress.Contains("a mailing address", StringComparison.Ordinal));
            because.ItsTrue("and northwind is left in place", outcome.NorthwindKept);
            because.ItsTrue("a group of contoso's doesn't count against contosoltd", outcome.NeighbourRemoved);
            because.ItsTrue("once alice leaves, contoso can be removed, though bob is in contosoltd's group", outcome.RemovedOnceEmpty);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseACertificateExtraPropertiesASharedHandleOrAnUnreadableMembership()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseACertificateExtraPropertiesASharedHandleOrAnUnreadableMembership));

        When.A<EncryptedProfileRepository>("refuses adatum with a certificate, litware with extra properties, tailspin registered twice, Acme with alice in tenant/acme/, then anything once a membership can't be read",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                ProfileManager manager = new ProfileManager(profiles);
                foreach (string handle in new[] { "adatum", "litware", "tailspin", "tailspin", "Acme", "zeta" })
                {
                    manager.RegisterOrganization(new OrganizationRegistrationData { Handle = handle, Name = handle });
                }
                store.Create(new OrganizationCertificateData { OrganizationHandle = "adatum", CertificateHash = "aa", CertificateHashAlgorithm = "SHA256" });
                store.Create(new OrganizationAdditionalProperties { OrganizationHandle = "litware", AdditionalPropertyHandle = "colour" });
                profiles.SavePerson(new PersonData { Handle = "alice", FirstName = "alice" });
                profiles.AddPersonToGroup("alice", EncryptedProfileRepository.TenantGroupPrefix("acme") + "members");

                string withCertificate = Catch(() => manager.RemoveOrganization("adatum"));
                string withProperties = Catch(() => manager.RemoveOrganization("litware"));
                string shared = Catch(() => manager.RemoveOrganization("tailspin"));
                int tailspins = store.Query<OrganizationData>(o => o.Handle == "tailspin").Count();
                string otherCase = Catch(() => manager.RemoveOrganization("Acme"));

                store.Create(new GroupMembershipData { PersonHandle = "carol", GroupName = null! });
                string unreadable = Catch(() => manager.RemoveOrganization("zeta"));
                bool allKept = new[] { "adatum", "litware", "Acme", "zeta" }.All(h => manager.FindOrganizationByHandle(h) is not null);
                return new RecordsOutcome(withCertificate, withProperties, shared, tailspins, otherCase, unreadable, allKept);
            })
        .TheTest
        .ShouldPass<RecordsOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a certificate stops it ({outcome.WithCertificate})", Refused(outcome.WithCertificate, "a certificate"));
            because.ItsTrue($"additional properties stop it ({outcome.WithProperties})", Refused(outcome.WithProperties, "additional properties"));
            because.ItsTrue($"two organizations under one handle stop it ({outcome.Shared})", Refused(outcome.Shared, "2 organizations have the handle 'tailspin'"));
            because.ItsTrue($"and both tailspins are left ({outcome.Tailspins})", outcome.Tailspins == 2);
            because.ItsTrue($"alice in tenant/acme/ holds Acme ({outcome.OtherCase})", Refused(outcome.OtherCase, "1 person in its groups"));
            because.ItsTrue($"a membership whose group can't be read stops it ({outcome.Unreadable})", Refused(outcome.Unreadable, "a group membership that can't be read"));
            because.ItsTrue("and every refused organization is left in place", outcome.AllKept);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static bool Refused(string outcome, string named) =>
        outcome.StartsWith(nameof(InvalidOperationException), StringComparison.Ordinal) && outcome.Contains(named, StringComparison.Ordinal);

    private static string Catch(Func<bool> action)
    {
        try
        {
            action();
            return "no exception";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    [UnitTest]
    public void TreatCaseVariantsAsOneHandleAndRetireItBeforeDeleting()
    {
        RefusingObjectDataDeleter? refusing = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(TreatCaseVariantsAsOneHandleAndRetireItBeforeDeleting),
            deleter => refusing = new RefusingObjectDataDeleter(deleter));

        When.A<EncryptedProfileRepository>("deletes contoso while Contoso exists, northwind while NORTHWIND holds a certificate, and woodgrove while the store refuses the delete (bam.protocol#345 review r2)",
            () => new EncryptedProfileRepository(store),
            (profiles) =>
            {
                profiles.SaveOrganization(new OrganizationData { Handle = "contoso", Name = "Contoso" });
                profiles.SaveOrganization(new OrganizationData { Handle = "Contoso", Name = "Contoso again" });
                string variants = Catch(() => profiles.DeleteOrganization("contoso") > 0);

                profiles.SaveOrganization(new OrganizationData { Handle = "northwind", Name = "Northwind" });
                store.Create(new OrganizationCertificateData { OrganizationHandle = "NORTHWIND", CertificateHash = "nw-cert", CertificateHashAlgorithm = "SHA256" });
                string certificate = Catch(() => profiles.DeleteOrganization("northwind") > 0);

                profiles.SaveOrganization(new OrganizationData { Handle = "woodgrove", Name = "Woodgrove" });
                refusing!.Refuse = data => data is OrganizationData organization && organization.Handle == "woodgrove";
                string refused = Catch(() => profiles.DeleteOrganization("woodgrove") > 0);
                refusing.Refuse = null;

                return new VariantsOutcome(variants, profiles.IsRetiredOrganizationHandle("contoso"), certificate, profiles.IsRetiredOrganizationHandle("northwind"),
                    refused, profiles.FindOrganizationByHandle("woodgrove") is not null, profiles.IsRetiredOrganizationHandle("woodgrove"));
            })
        .TheTest
        .ShouldPass<VariantsOutcome>((because, outcome) =>
        {
            because.ItsTrue($"contoso and Contoso are one handle, so neither is deleted ({outcome.Variants})", Refused(outcome.Variants, "2 organizations have the handle 'contoso'"));
            because.ItsTrue("and the handle isn't retired", !outcome.ContosoRetired);
            because.ItsTrue($"a certificate under NORTHWIND holds northwind ({outcome.Certificate})", Refused(outcome.Certificate, "a certificate"));
            because.ItsTrue("so northwind isn't retired either", !outcome.NorthwindRetired);
            because.ItsTrue($"a refused delete fails ({outcome.Refused})", Refused(outcome.Refused, "refused to delete"));
            because.ItsTrue("woodgrove is left in place", outcome.WoodgroveKept);
            because.ItsTrue("but its handle was retired first, so it's reserved, never free", outcome.WoodgroveRetired);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private sealed record VariantsOutcome(string Variants, bool ContosoRetired, string Certificate, bool NorthwindRetired, string Refused, bool WoodgroveKept, bool WoodgroveRetired);

    private sealed record EmptyOutcome(bool Removed, bool Again, bool Unknown, bool ContosoGone, bool FabrikamKept, string Blank, string ReRegistered, string OtherCase, string Fresh, bool StillGone, string Retired);

    private sealed record RecordsOutcome(string WithCertificate, string WithProperties, string Shared, int Tailspins, string OtherCase, string Unreadable, bool AllKept);

    private sealed record HeldOutcome(string WithPerson, bool ContosoKept, string WithAddress, bool NorthwindKept, bool NeighbourRemoved, bool RemovedOnceEmpty);
}
