using Bam.Data.SQLite;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Server;
using Bam.Protocol.Data.Server.Dao.Repository;
using Bam.Protocol.Profile;
using Bam.Protocol.Profile.Registration;
using Bam.Test;
using NSubstitute;


namespace Bam.Protocol.Tests.Unit.Profile;

[UnitTestMenu("AccountManager Should", Selector = "ams")]
public class AccountManagerShould : UnitTestMenuContainer
{
    private static ServerSessionSchemaRepository CreateServerRepository(string testName)
    {
        return new ServerSessionSchemaRepository()
        {
            Database = new SQLiteDatabase(new FileInfo($"./.bam/tests/{testName}.sqlite"))
        };
    }

    private static IProfileManager CreateMockProfileManager(string personHandle = "testPerson", string profileHandle = "testProfile")
    {
        IProfileManager profileManager = Substitute.For<IProfileManager>();
        IProfile mockProfile = Substitute.For<IProfile>();
        mockProfile.PersonHandle.Returns(personHandle);
        mockProfile.ProfileHandle.Returns(profileHandle);
        profileManager.RegisterPersonProfile(Arg.Any<PersonRegistrationData>()).Returns(mockProfile);
        return profileManager;
    }

    [UnitTest]
    public void RegisterAccount()
    {
        When.A<AccountManager>("registers an account",
            () => new AccountManager(
                CreateMockProfileManager(),
                new SessionSchemaAccountRepository(CreateServerRepository(nameof(RegisterAccount))),
                new ServerIdentity("test.server.com")),
            (manager) =>
            {
                PersonRegistrationData registration = new PersonRegistrationData
                {
                    FirstName = "Test",
                    LastName = "User",
                    Email = "test@example.com",
                };
                AccountData account = manager.RegisterAccount(registration);
                return account;
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<AccountData>("PersonHandle is set", a => !string.IsNullOrEmpty(a.PersonHandle));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RegisterAccountCreatesProfile()
    {
        IProfileManager mockProfileManager = CreateMockProfileManager();

        When.A<AccountManager>("creates a profile during registration",
            () => new AccountManager(
                mockProfileManager,
                new SessionSchemaAccountRepository(CreateServerRepository(nameof(RegisterAccountCreatesProfile))),
                new ServerIdentity("test.server.com")),
            (manager) =>
            {
                PersonRegistrationData registration = new PersonRegistrationData
                {
                    FirstName = "Test",
                    LastName = "User",
                };
                manager.RegisterAccount(registration);
                return mockProfileManager;
            })
        .TheTest
        .ShouldPass(because =>
        {
            IProfileManager pm = because.TheResult.As<IProfileManager>();
            pm.Received(1).RegisterPersonProfile(Arg.Any<PersonRegistrationData>());
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RegisterAccountCreatesServerAccountData()
    {
        ServerSessionSchemaRepository repo = CreateServerRepository(nameof(RegisterAccountCreatesServerAccountData));

        When.A<AccountManager>("persists server account data",
            () => new AccountManager(
                CreateMockProfileManager("person1", "profile1"),
                new SessionSchemaAccountRepository(repo),
                new ServerIdentity("my.server.com")),
            (manager) =>
            {
                PersonRegistrationData registration = new PersonRegistrationData
                {
                    FirstName = "Test",
                    LastName = "User",
                };
                manager.RegisterAccount(registration);
                return repo;
            })
        .TheTest
        .ShouldPass(because =>
        {
            ServerSessionSchemaRepository r = because.TheResult.As<ServerSessionSchemaRepository>();
            ServerAccountData? saved = r.OneServerAccountDataWhere(c => c.ProfileHandle == "profile1");
            because.ItsTrue("ServerAccountData was persisted", saved != null);
            because.ItsTrue("ProfileHandle is correct", saved?.ProfileHandle == "profile1");
            because.ItsTrue("Issuer is correct", saved?.Issuer == "my.server.com");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void DeleteTheServerAccountsOfOneProfileHandle()
    {
        // A fresh database each run, so counts from an earlier run don't carry over.
        File.Delete($"./.bam/tests/{nameof(DeleteTheServerAccountsOfOneProfileHandle)}.sqlite");
        ServerSessionSchemaRepository repo = CreateServerRepository(nameof(DeleteTheServerAccountsOfOneProfileHandle));

        When.A<SessionSchemaAccountRepository>("deletes profile1's accounts and leaves profile2's (bam.useraccounts#41)",
            () => new SessionSchemaAccountRepository(repo),
            (accounts) =>
            {
                accounts.Save(new ServerAccountData { ProfileHandle = "profile1", Issuer = "one.server" });
                accounts.Save(new ServerAccountData { ProfileHandle = "profile1", Issuer = "two.server" });
                accounts.Save(new ServerAccountData { ProfileHandle = "profile2", Issuer = "one.server" });
                int first = accounts.DeleteByProfileHandle("profile1");
                int repeat = accounts.DeleteByProfileHandle("profile1");
                int blanksRefused = 0;
                foreach (string? blank in new[] { null, "", " " })
                {
                    try
                    {
                        accounts.DeleteByProfileHandle(blank!);
                    }
                    catch (ArgumentException)
                    {
                        blanksRefused++;
                    }
                }

                int left1 = repo.ServerAccountDatasWhere(c => c.ProfileHandle == "profile1").Count();
                int left2 = repo.ServerAccountDatasWhere(c => c.ProfileHandle == "profile2").Count();
                return new AccountDeleteOutcome(first, repeat, blanksRefused, left1, left2);
            })
        .TheTest
        .ShouldPass<AccountDeleteOutcome>((because, outcome) =>
        {
            because.ItsTrue($"both of profile1's accounts went ({outcome.First})", outcome.First == 2);
            because.ItsTrue($"a repeat finds none ({outcome.Repeat})", outcome.Repeat == 0);
            because.ItsTrue($"null, empty and whitespace handles were refused ({outcome.BlanksRefused})", outcome.BlanksRefused == 3);
            because.ItsTrue($"none of profile1's are left ({outcome.Profile1Left})", outcome.Profile1Left == 0);
            because.ItsTrue($"profile2's account stays ({outcome.Profile2Left})", outcome.Profile2Left == 1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private sealed record AccountDeleteOutcome(int First, int Repeat, int BlanksRefused, int Profile1Left, int Profile2Left);
}
