using Bam.Data.Objects;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using Bam.Protocol.Profile.Registration;
using Bam.Test;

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
                return new EmptyOutcome(removed, again, unknown, profiles.FindOrganizationByHandle("contoso") is null, profiles.FindOrganizationByHandle("fabrikam") is not null, blank);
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

    private sealed record EmptyOutcome(bool Removed, bool Again, bool Unknown, bool ContosoGone, bool FabrikamKept, string Blank);

    private sealed record HeldOutcome(string WithPerson, bool ContosoKept, string WithAddress, bool NorthwindKept, bool NeighbourRemoved, bool RemovedOnceEmpty);
}
