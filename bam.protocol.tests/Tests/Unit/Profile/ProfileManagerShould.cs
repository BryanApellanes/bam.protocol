using Bam.Data.Dynamic.Objects;
using Bam.Data.Objects;
using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Common;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using Bam.Protocol.Profile.Registration;
using Bam.Storage;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Profile;

[UnitTestMenu("ProfileManager Should", Selector = "pms")]
public class ProfileManagerShould : UnitTestMenuContainer
{
    private static IProfileRepository CreateRepository(string testName)
    {
        string rootPath = $"./.bam/tests/{testName}";
        // Start from a clean store: each run's AES key is new, so rows a previous run left can't be read, and a
        // strict read refuses them (bam.data.objects#39).
        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, true);
        }
        AesKey aesKey = new AesKey();
        ICompositeKeyCalculator compositeKeyCalculator = new CompositeKeyCalculator();
        IObjectDataIdentityCalculator identityCalculator = new ObjectDataIdentityCalculator();
        IObjectDataLocatorFactory locatorFactory = new ObjectDataLocatorFactory(identityCalculator);
        IObjectEncoderDecoder encoderDecoder = new JsonObjectDataEncoder();
        IObjectDataFactory factory = new ObjectDataFactory(locatorFactory, encoderDecoder);
        IRootStorageHolder rootStorage = new RootStorageHolder(rootPath);
        IObjectDataStorageManager storageManager = new EncryptedFsObjectDataStorageManager(rootStorage, factory, new AesEncryptor(aesKey), new AesDecryptor(aesKey));
        IObjectDataWriter writer = new ObjectDataWriter(factory, storageManager);
        IObjectDataReader reader = new ObjectDataReader(storageManager);
        IObjectDataIndexer indexer = new ObjectDataIndexer(storageManager, compositeKeyCalculator);
        IObjectDataSearchIndexer searchIndexer = new ObjectDataSearchIndexer(storageManager, indexer);
        IObjectDataSearcher searcher = new ObjectDataSearcher(searchIndexer, reader, indexer);
        IObjectDataDeleter deleter = new ObjectDataDeleter(factory, storageManager, compositeKeyCalculator);
        IObjectDataArchiver archiver = new ObjectDataArchiver(factory, storageManager, compositeKeyCalculator);
        ObjectDataRepository repo = new ObjectDataRepository(factory, writer, indexer, deleter, archiver, reader, searcher, searchIndexer, compositeKeyCalculator);
        return new EncryptedProfileRepository(repo);
    }

    [UnitTest]
    public void RefuseAPersonHandleThatIsTaken()
    {
        IProfileRepository repository = CreateRepository(nameof(RefuseAPersonHandleThatIsTaken));

        When.A<ProfileManager>("registers alice, puts her in a group, then registers alice again (bam.protocol#295)",
            () => new ProfileManager(repository),
            (manager) =>
            {
                manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "alice", FirstName = "Alice", LastName = "First" });
                repository.AddPersonToGroup("alice", "admins");
                string? refusedHandle = null;
                try
                {
                    manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "alice", FirstName = "Mallory", LastName = "Second" });
                }
                catch (PersonHandleTakenException ex)
                {
                    refusedHandle = ex.Handle;
                }

                IProfile other = manager.RegisterPersonProfile(new PersonRegistrationData { FirstName = "No", LastName = "Handle" });
                return new TakenHandleOutcome(refusedHandle, repository.FindPersonByHandle("alice")?.FirstName,
                    repository.GetGroupsForPerson("alice").Any(g => g.Name == "admins"), other.PersonHandle);
            })
        .TheTest
        .ShouldPass<TakenHandleOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the second alice was refused ({outcome.RefusedHandle})", outcome.RefusedHandle == "alice");
            because.ItsTrue($"alice is still the first person ({outcome.AliceFirstName})", outcome.AliceFirstName == "Alice");
            because.ItsTrue("alice keeps her group", outcome.AliceStillAdmin);
            because.ItsTrue($"a registration with no handle gets a fresh one ({outcome.GeneratedHandle})", !string.IsNullOrEmpty(outcome.GeneratedHandle) && outcome.GeneratedHandle != "alice");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LetOnlyOneOfManyConcurrentRegistrationsTakeAHandle()
    {
        const int Racers = 8;
        DuplicateFixture fixture = CreateDuplicateFixture(nameof(LetOnlyOneOfManyConcurrentRegistrationsTakeAHandle));

        When.A<ProfileManager>($"registers 'racer' from {Racers} threads released together (bam.protocol#296 review)",
            () => new ProfileManager(fixture.ProfileRepository),
            (manager) =>
            {
                using Barrier barrier = new Barrier(Racers);
                int succeeded = 0;
                int refused = 0;
                int otherFailures = 0;
                List<Thread> threads = new List<Thread>();
                for (int i = 0; i < Racers; i++)
                {
                    int racer = i;
                    Thread thread = new Thread(() =>
                    {
                        barrier.SignalAndWait();
                        try
                        {
                            manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "racer", FirstName = $"Racer{racer}", LastName = "Thread" });
                            Interlocked.Increment(ref succeeded);
                        }
                        catch (PersonHandleTakenException)
                        {
                            Interlocked.Increment(ref refused);
                        }
                        catch (Exception)
                        {
                            Interlocked.Increment(ref otherFailures);
                        }
                    });
                    threads.Add(thread);
                    thread.Start();
                }

                foreach (Thread thread in threads)
                {
                    thread.Join();
                }

                return new RaceOutcome(succeeded, refused, otherFailures, fixture.ObjectDataRepository.RetrieveAll<PersonData>().Count(p => p.Handle == "racer"));
            })
        .TheTest
        .ShouldPass<RaceOutcome>((because, outcome) =>
        {
            because.ItsTrue($"exactly one registration succeeded ({outcome.Succeeded})", outcome.Succeeded == 1);
            because.ItsTrue($"the rest were refused as taken ({outcome.Refused})", outcome.Refused == Racers - 1);
            because.ItsTrue($"nothing failed another way ({outcome.OtherFailures})", outcome.OtherFailures == 0);
            because.ItsTrue($"one person row has the handle ({outcome.Rows})", outcome.Rows == 1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnAgentHandleThatIsTaken()
    {
        DuplicateFixture fixture = CreateDuplicateFixture(nameof(RefuseAnAgentHandleThatIsTaken));

        When.A<ProfileManager>("registers alice's laptop agent, then mallory's agent under the same handle (bam.protocol#294)",
            () => new ProfileManager(fixture.ProfileRepository),
            (manager) =>
            {
                manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "alice", FirstName = "Alice", LastName = "A" });
                manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "mallory", FirstName = "Mallory", LastName = "M" });
                AgentData alices = manager.RegisterAgent(new AgentRegistrationData { Handle = "laptop", Name = "alice@laptop", PersonHandle = "alice" });
                string? refusedHandle = null;
                try
                {
                    manager.RegisterAgent(new AgentRegistrationData { Handle = "laptop", Name = "mallory@laptop", PersonHandle = "mallory" });
                }
                catch (AgentHandleTakenException ex)
                {
                    refusedHandle = ex.Handle;
                }

                AgentData generated = manager.RegisterAgent(new AgentRegistrationData { Name = "mallory@phone", PersonHandle = "mallory" });
                alices.Name = "alice@laptop renamed";
                fixture.ProfileRepository.SaveAgent(alices);
                return new TakenAgentOutcome(refusedHandle,
                    fixture.ObjectDataRepository.RetrieveAll<AgentData>().Count(a => a.Handle == "laptop"),
                    manager.FindAgentByHandle("laptop")?.ActorData?.Handle,
                    generated.Handle);
            })
        .TheTest
        .ShouldPass<TakenAgentOutcome>((because, outcome) =>
        {
            because.ItsTrue($"mallory's laptop was refused ({outcome.RefusedHandle})", outcome.RefusedHandle == "laptop");
            because.ItsTrue($"one agent row has the handle, after a re-save of alice's row too ({outcome.LaptopRows})", outcome.LaptopRows == 1);
            because.ItsTrue($"the laptop is still alice's ({outcome.LaptopPerson})", outcome.LaptopPerson == "alice");
            because.ItsTrue($"an agent with no handle gets a fresh one ({outcome.GeneratedHandle})", !string.IsNullOrEmpty(outcome.GeneratedHandle) && outcome.GeneratedHandle != "laptop");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAHandleHeldByTheOtherKindOfActor()
    {
        DuplicateFixture fixture = CreateDuplicateFixture(nameof(RefuseAHandleHeldByTheOtherKindOfActor));

        When.A<ProfileManager>("registers an agent under a person's handle and a person under an agent's handle (bam.protocol#297 review)",
            () => new ProfileManager(fixture.ProfileRepository),
            (manager) =>
            {
                manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "alice", FirstName = "Alice", LastName = "A" });
                manager.RegisterAgent(new AgentRegistrationData { Handle = "laptop", Name = "alice@laptop", PersonHandle = "alice" });
                string? agentRefused = null;
                string? personRefused = null;
                try
                {
                    manager.RegisterAgent(new AgentRegistrationData { Handle = "alice", Name = "impostor" });
                }
                catch (AgentHandleTakenException ex)
                {
                    agentRefused = ex.Handle;
                }

                try
                {
                    manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "laptop", FirstName = "Mallory", LastName = "M" });
                }
                catch (PersonHandleTakenException ex)
                {
                    personRefused = ex.Handle;
                }

                return new CrossKindOutcome(agentRefused, personRefused,
                    fixture.ObjectDataRepository.RetrieveAll<AgentData>().Count(a => a.Handle == "alice"),
                    fixture.ObjectDataRepository.RetrieveAll<PersonData>().Count(p => p.Handle == "laptop"));
            })
        .TheTest
        .ShouldPass<CrossKindOutcome>((because, outcome) =>
        {
            because.ItsTrue($"an agent can't take alice's handle ({outcome.AgentRefused})", outcome.AgentRefused == "alice");
            because.ItsTrue($"a person can't take the laptop's handle ({outcome.PersonRefused})", outcome.PersonRefused == "laptop");
            because.ItsTrue($"no agent row has alice's handle ({outcome.AgentRowsNamedAlice})", outcome.AgentRowsNamedAlice == 0);
            because.ItsTrue($"no person row has the laptop's handle ({outcome.PersonRowsNamedLaptop})", outcome.PersonRowsNamedLaptop == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LetOnlyOneOfManyConcurrentAgentRegistrationsTakeAHandle()
    {
        const int Racers = 8;
        DuplicateFixture fixture = CreateDuplicateFixture(nameof(LetOnlyOneOfManyConcurrentAgentRegistrationsTakeAHandle));

        When.A<ProfileManager>($"registers agent 'racer' from {Racers} threads released together (bam.protocol#294)",
            () => new ProfileManager(fixture.ProfileRepository),
            (manager) =>
            {
                using Barrier barrier = new Barrier(Racers);
                int succeeded = 0;
                int refused = 0;
                int otherFailures = 0;
                List<Thread> threads = new List<Thread>();
                for (int i = 0; i < Racers; i++)
                {
                    int racer = i;
                    Thread thread = new Thread(() =>
                    {
                        barrier.SignalAndWait();
                        try
                        {
                            manager.RegisterAgent(new AgentRegistrationData { Handle = "racer", Name = $"racer{racer}" });
                            Interlocked.Increment(ref succeeded);
                        }
                        catch (AgentHandleTakenException)
                        {
                            Interlocked.Increment(ref refused);
                        }
                        catch (Exception)
                        {
                            Interlocked.Increment(ref otherFailures);
                        }
                    });
                    threads.Add(thread);
                    thread.Start();
                }

                foreach (Thread thread in threads)
                {
                    thread.Join(TimeSpan.FromMinutes(2));
                }

                return new RaceOutcome(succeeded, refused, otherFailures, fixture.ObjectDataRepository.RetrieveAll<AgentData>().Count(a => a.Handle == "racer"));
            })
        .TheTest
        .ShouldPass<RaceOutcome>((because, outcome) =>
        {
            because.ItsTrue($"exactly one registration succeeded ({outcome.Succeeded})", outcome.Succeeded == 1);
            because.ItsTrue($"the rest were refused as taken ({outcome.Refused})", outcome.Refused == Racers - 1);
            because.ItsTrue($"nothing failed another way ({outcome.OtherFailures})", outcome.OtherFailures == 0);
            because.ItsTrue($"one agent row has the handle ({outcome.Rows})", outcome.Rows == 1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RegisterPersonProfile()
    {
        When.A<ProfileManager>("registers a person profile",
            () => new ProfileManager(CreateRepository(nameof(RegisterPersonProfile))),
            (manager) =>
            {
                PersonRegistrationData registration = new PersonRegistrationData
                {
                    FirstName = "Test",
                    LastName = "User",
                    Phone = "555-1234",
                    Email = "test@example.com",
                };

                IProfile profile = manager.RegisterPersonProfile(registration);
                return profile;
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<IProfile>("ProfileHandle is not empty", p => !string.IsNullOrEmpty(p.ProfileHandle))
                .As<IProfile>("PersonHandle is not empty", p => !string.IsNullOrEmpty(p.PersonHandle))
                .As<IProfile>("Name is set", p => !string.IsNullOrEmpty(p.Name));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FindProfileByProfileHandle()
    {
        When.A<ProfileManager>("finds a profile by profile handle",
            () => new ProfileManager(CreateRepository(nameof(FindProfileByProfileHandle))),
            (manager) =>
            {
                PersonRegistrationData registration = new PersonRegistrationData
                {
                    FirstName = "Find",
                    LastName = "ByHandle",
                    Handle = "findHandle1",
                };

                IProfile registered = manager.RegisterPersonProfile(registration);
                IProfile found = manager.FindProfileByHandle(registered.ProfileHandle);
                return new object[] { registered, found };
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .As<object[]>("found is not null", r => r[1] != null)
                .As<object[]>("ProfileHandle matches", r => ((IProfile)r[1])?.ProfileHandle == ((IProfile)r[0]).ProfileHandle);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FindProfileByPersonHandle()
    {
        When.A<ProfileManager>("finds a profile by person handle",
            () => new ProfileManager(CreateRepository(nameof(FindProfileByPersonHandle))),
            (manager) =>
            {
                PersonRegistrationData registration = new PersonRegistrationData
                {
                    FirstName = "Find",
                    LastName = "ByPerson",
                    Handle = "personHandle1",
                };

                IProfile registered = manager.RegisterPersonProfile(registration);
                IProfile found = manager.FindProfileByHandle(registered.PersonHandle);
                return new object[] { registered, found };
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .As<object[]>("found is not null", r => r[1] != null)
                .As<object[]>("PersonHandle matches", r => ((IProfile)r[1])?.PersonHandle == ((IProfile)r[0]).PersonHandle);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void GetProfileCreatesIfNotExists()
    {
        When.A<ProfileManager>("creates profile if not exists",
            () => new ProfileManager(CreateRepository(nameof(GetProfileCreatesIfNotExists))),
            (manager) =>
            {
                IProfile profile = manager.GetProfile("nonexistent", createIfNotExists: true);
                return profile;
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<IProfile>("ProfileHandle is not empty", p => !string.IsNullOrEmpty(p.ProfileHandle));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void GetProfileReturnsNullIfNotExists()
    {
        When.A<ProfileManager>("returns null if profile not exists",
            () => new ProfileManager(CreateRepository(nameof(GetProfileReturnsNullIfNotExists))),
            (manager) =>
            {
                IProfile profile = manager.GetProfile("nonexistent", createIfNotExists: false);
                return profile;
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.ItsTrue("result is null", because.Result == null);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void CreateProfile()
    {
        When.A<ProfileManager>("creates a blank profile",
            () => new ProfileManager(CreateRepository(nameof(CreateProfile))),
            (manager) =>
            {
                IProfile profile = manager.CreateProfile();
                return profile;
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<IProfile>("ProfileHandle is not empty", p => !string.IsNullOrEmpty(p.ProfileHandle));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ResolvePublicKeyDigestDeterministicallyWhenDuplicateMaterialExists()
    {
        string testName = nameof(ResolvePublicKeyDigestDeterministicallyWhenDuplicateMaterialExists);
        string rootPath = $"./.bam/tests/{testName}";
        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, true);
        }
        DateTime baseline = DateTime.UtcNow;
        DuplicateFixture fixture = CreateDuplicateFixture(testName);

        When.A<ProfileManager>("resolves a public key digest with planted cross-handle duplicates",
            () => new ProfileManager(fixture.ProfileRepository),
            (manager) =>
            {
                PlantProfile(fixture.ObjectDataRepository, "late-claimant", "Late Claimant");
                PlantProfile(fixture.ObjectDataRepository, "original-owner", "Original Owner");
                // the later-created claim is INSERTED first so enumeration order cannot decide
                PlantKeySet(fixture.ObjectDataRepository, "late-claimant", "victim-material", baseline);
                PlantKeySet(fixture.ObjectDataRepository, "original-owner", "victim-material", baseline.AddHours(-1));

                string digest = "victim-material".Sha256();
                IProfile firstCall = manager.FindProfileByPublicKey(digest);
                IProfile secondCall = manager.FindProfileByPublicKey(digest);

                return new DigestDeterminismOutcome(firstCall?.ProfileHandle, secondCall?.ProfileHandle);
            })
        .TheTest
        .ShouldPass<DigestDeterminismOutcome>((because, outcome) =>
        {
            because.ItsTrue("the earliest-created registration wins", "original-owner".Equals(outcome.FirstHandle));
            because.ItsTrue("resolution is stable across calls", string.Equals(outcome.FirstHandle, outcome.SecondHandle));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FindProfileByPublicKeyPem()
    {
        string testName = nameof(FindProfileByPublicKeyPem);
        string rootPath = $"./.bam/tests/{testName}";
        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, true);
        }
        DateTime baseline = DateTime.UtcNow;
        DuplicateFixture fixture = CreateDuplicateFixture(testName);

        When.A<ProfileManager>("resolves a profile from full PEM material",
            () => new ProfileManager(fixture.ProfileRepository),
            (manager) =>
            {
                PlantProfile(fixture.ObjectDataRepository, "pem-owner", "Pem Owner");
                PlantKeySet(fixture.ObjectDataRepository, "pem-owner", "pem-material", baseline);

                IProfile found = manager.FindProfileByPublicKeyPem("pem-material");
                IProfile missing = manager.FindProfileByPublicKeyPem("no-such-material");

                return new PemLookupOutcome(found?.ProfileHandle, missing == null);
            })
        .TheTest
        .ShouldPass<PemLookupOutcome>((because, outcome) =>
        {
            because.ItsTrue("the key set's handle resolves its profile", "pem-owner".Equals(outcome.FoundHandle));
            because.ItsTrue("unregistered material resolves to null", outcome.MissingIsNull);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private sealed record DuplicateFixture(ObjectDataRepository ObjectDataRepository, IProfileRepository ProfileRepository);

    // Mirrors CreateRepository but keeps a handle on the underlying ObjectDataRepository so
    // tests can plant rows directly (bypassing the registrar) — the legacy/tampered-store
    // scenario the deterministic resolution exists for.
    private static DuplicateFixture CreateDuplicateFixture(string testName)
    {
        string rootPath = $"./.bam/tests/{testName}";
        // Start from a clean store: each run's AES key is new, so rows a previous run left can't be read, and a
        // strict read refuses them (bam.data.objects#39).
        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, true);
        }
        AesKey aesKey = new AesKey();
        ICompositeKeyCalculator compositeKeyCalculator = new CompositeKeyCalculator();
        IObjectDataIdentityCalculator identityCalculator = new ObjectDataIdentityCalculator();
        IObjectDataLocatorFactory locatorFactory = new ObjectDataLocatorFactory(identityCalculator);
        IObjectEncoderDecoder encoderDecoder = new JsonObjectDataEncoder();
        IObjectDataFactory factory = new ObjectDataFactory(locatorFactory, encoderDecoder);
        IRootStorageHolder rootStorage = new RootStorageHolder(rootPath);
        IObjectDataStorageManager storageManager = new EncryptedFsObjectDataStorageManager(rootStorage, factory, new AesEncryptor(aesKey), new AesDecryptor(aesKey));
        IObjectDataWriter writer = new ObjectDataWriter(factory, storageManager);
        IObjectDataReader reader = new ObjectDataReader(storageManager);
        IObjectDataIndexer indexer = new ObjectDataIndexer(storageManager, compositeKeyCalculator);
        IObjectDataSearchIndexer searchIndexer = new ObjectDataSearchIndexer(storageManager, indexer);
        IObjectDataSearcher searcher = new ObjectDataSearcher(searchIndexer, reader, indexer);
        IObjectDataDeleter deleter = new ObjectDataDeleter(factory, storageManager, compositeKeyCalculator);
        IObjectDataArchiver archiver = new ObjectDataArchiver(factory, storageManager, compositeKeyCalculator);
        ObjectDataRepository repo = new ObjectDataRepository(factory, writer, indexer, deleter, archiver, reader, searcher, searchIndexer, compositeKeyCalculator);
        return new DuplicateFixture(repo, new EncryptedProfileRepository(repo));
    }

    private static void PlantProfile(ObjectDataRepository repository, string profileHandle, string name)
    {
        repository.Create(new ProfileData
        {
            ProfileHandle = profileHandle,
            Name = name,
            Uuid = Guid.NewGuid().ToString(),
            Cuid = Bam.Cuid.Generate()
        });
    }

    private static void PlantKeySet(ObjectDataRepository repository, string handle, string rsaPem, DateTime created)
    {
        repository.Create(new PublicKeySetData
        {
            KeySetHandle = handle,
            PublicRsaKey = rsaPem,
            Created = created,
            Uuid = Guid.NewGuid().ToString(),
            Cuid = Bam.Cuid.Generate()
        });
    }

    private sealed record DigestDeterminismOutcome(string? FirstHandle, string? SecondHandle);

    private sealed record PemLookupOutcome(string? FoundHandle, bool MissingIsNull);

    private sealed record CrossKindOutcome(string? AgentRefused, string? PersonRefused, int AgentRowsNamedAlice, int PersonRowsNamedLaptop);

    private sealed record TakenAgentOutcome(string? RefusedHandle, int LaptopRows, string? LaptopPerson, string GeneratedHandle);

    private sealed record RaceOutcome(int Succeeded, int Refused, int OtherFailures, int Rows);

    private sealed record TakenHandleOutcome(string? RefusedHandle, string? AliceFirstName, bool AliceStillAdmin, string GeneratedHandle);
}
