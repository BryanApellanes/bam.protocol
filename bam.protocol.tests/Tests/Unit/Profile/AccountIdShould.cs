using System.Text.RegularExpressions;
using Bam.Data.Dynamic.Objects;
using Bam.Data.Objects;
using Bam.Protocol.Access;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Common;
using Bam.Protocol.Data.Links;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Data.Retired;
using Bam.Protocol.Profile;
using Bam.Protocol.Profile.Registration;
using Bam.Storage;
using Bam.Test;
using Newtonsoft.Json;

namespace Bam.Protocol.Tests.Unit.Profile;

/// <summary>
/// A person's account id (bam.protocol#355): its form, that it is assigned once and kept, that it is never given to a
/// second account, and that one existing person gets exactly one id however many first assignments race.
/// </summary>
[UnitTestMenu("Account id Should", Selector = "acid")]
public class AccountIdShould : UnitTestMenuContainer
{
    // bam.useraccounts' SignUpPolicy.DefaultHandlePattern, the sign-up handle rule an account id must fail. bam.protocol
    // can't reference bam.useraccounts, so the pattern is pinned here.
    private const string SignUpDefaultHandlePattern = "^[a-z0-9][a-z0-9-]{2,31}$";

    private const int GeneratedIds = 1000;

    [UnitTest]
    public void HaveAFormThatIsAMemberButNeverASignUpHandleAKeyChainIdOrAGuid()
    {
        When.A<string>($"makes {GeneratedIds} account ids",
            () => AccountIds.Prefix,
            (_) =>
            {
                List<string> ids = new List<string>();
                for (int i = 0; i < GeneratedIds; i++)
                {
                    ids.Add(AccountIds.New());
                }

                return new FormOutcome(
                    ids[0],
                    ids.All(AccessText.IsHandle),
                    ids.All(id => MemberRef.TryParse("account:" + id, out MemberRef? member) && member!.Kind == MemberKind.Account && member.Value == id),
                    ids.Any(id => Regex.IsMatch(id, SignUpDefaultHandlePattern, RegexOptions.CultureInvariant)),
                    ids.Any(AccessText.IsHex64),
                    ids.Any(id => Guid.TryParseExact(id, "N", out Guid _) || Regex.IsMatch(id, "^[0-9a-f]{32}$")),
                    ids.All(AccountIds.IsAccountId),
                    ids.Distinct(StringComparer.Ordinal).Count());
            })
        .TheTest
        .ShouldPass<FormOutcome>((because, outcome) =>
        {
            because.ItsTrue($"an id starts with '{AccountIds.Prefix}' and is {AccountIds.Length} characters ({outcome.Sample})", outcome.Sample.StartsWith(AccountIds.Prefix, StringComparison.Ordinal) && outcome.Sample.Length == AccountIds.Length);
            because.ItsTrue("every id passes AccessText.IsHandle", outcome.AllAreHandles);
            because.ItsTrue("every id parses as account:<id>", outcome.AllAreAccountMembers);
            because.ItsTrue("no id passes the default sign-up handle rule", !outcome.AnyPassSignUp);
            because.ItsTrue("no id is 64 hex, the form of a key chain id", !outcome.AnyHex64);
            because.ItsTrue("no id is a plain 32-hex GUID", !outcome.AnyGuid);
            because.ItsTrue("every id is recognized as an account id", outcome.AllRecognized);
            because.ItsTrue($"every id is different ({outcome.Distinct} of {GeneratedIds})", outcome.Distinct == GeneratedIds);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RecognizeOnlyTheAccountIdForm()
    {
        When.A<string>("checks values that are almost account ids",
            () => AccountIds.Prefix,
            (prefix) =>
            {
                string hex = new string('a', 32);
                List<string> rejected = new List<string>
                {
                    hex,
                    prefix + new string('a', 31),
                    prefix + new string('a', 33),
                    prefix + new string('A', 32),
                    prefix + new string('g', 32),
                    "acct-" + hex,
                    "_" + hex + "acct",
                    new string('a', 64),
                    string.Empty,
                };
                return new RecognitionOutcome(
                    AccountIds.IsAccountId(prefix + "0123456789abcdef0123456789abcdef"),
                    AccountIds.IsAccountId(null),
                    rejected.Where(AccountIds.IsAccountId).ToList());
            })
        .TheTest
        .ShouldPass<RecognitionOutcome>((because, outcome) =>
        {
            because.ItsTrue("the prefix and 32 lowercase hex is an account id", outcome.ValidAccepted);
            because.ItsTrue("null isn't an account id", !outcome.NullAccepted);
            because.ItsTrue($"near misses aren't account ids ({string.Join(", ", outcome.WronglyAccepted)})", outcome.WronglyAccepted.Count == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void BeAssignedAtSignUpAndKeptWhenTheProfileIsSaved()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(BeAssignedAtSignUpAndKeptWhenTheProfileIsSaved));
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<ProfileManager>("registers alice, then saves her person record twice, once carrying another id",
            () => new ProfileManager(profiles),
            (manager) =>
            {
                IProfile profile = manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "alice", FirstName = "Alice", LastName = "First" });
                string? assigned = profiles.FindPersonByHandle("alice")?.AccountId;

                profiles.SavePerson(new PersonData { Handle = "alice", Name = "Alice Renamed", FirstName = "Alice", LastName = "Renamed" });
                string? afterPlainSave = profiles.FindPersonByHandle("alice")?.AccountId;

                PersonData returned = profiles.SavePerson(new PersonData { Handle = "alice", Name = "Alice Again", FirstName = "Alice", LastName = "Again", AccountId = AccountIds.New() });
                PersonData? stored = profiles.FindPersonByHandle("alice");

                return new KeptOutcome(assigned, afterPlainSave, returned.AccountId, stored?.AccountId, stored?.LastName, profiles.EnsureAccountId("alice"), JsonConvert.SerializeObject(profile),
                    store.RetrieveAll<PersonData>().Count(p => p.Handle == "alice"));
            })
        .TheTest
        .ShouldPass<KeptOutcome>((because, outcome) =>
        {
            because.ItsTrue($"sign-up assigned an account id ({outcome.Assigned})", AccountIds.IsAccountId(outcome.Assigned));
            because.ItsTrue($"a save without an id kept it ({outcome.AfterPlainSave})", outcome.AfterPlainSave == outcome.Assigned);
            because.ItsTrue($"a save carrying another id kept it ({outcome.Returned}, stored {outcome.AfterOtherIdSave})", outcome.Returned == outcome.Assigned && outcome.AfterOtherIdSave == outcome.Assigned);
            because.ItsTrue($"the save's other fields were written ({outcome.LastName})", outcome.LastName == "Again");
            because.ItsTrue($"alice is still one row ({outcome.Rows})", outcome.Rows == 1);
            because.ItsTrue($"EnsureAccountId returns the same id ({outcome.Ensured})", outcome.Ensured == outcome.Assigned);
            because.ItsTrue("the profile sign-up returns doesn't carry the id", !outcome.ProfileJson.Contains(outcome.Assigned!, StringComparison.Ordinal));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void NeverBeGivenToASecondAccountWithTheSameHandle()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(NeverBeGivenToASecondAccountWithTheSameHandle));
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<ProfileManager>("registers bob, deletes him, then registers bob again",
            () => new ProfileManager(profiles),
            (manager) =>
            {
                manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "bob", FirstName = "Bob", LastName = "First" });
                string? first = profiles.FindPersonByHandle("bob")?.AccountId;
                profiles.DeleteProfiles("bob");
                profiles.DeletePerson("bob");
                string? afterDelete = profiles.EnsureAccountId("bob");

                manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "bob", FirstName = "Bob", LastName = "Second" });
                string? second = profiles.FindPersonByHandle("bob")?.AccountId;

                return new ReuseOutcome(first, afterDelete, second, store.RetrieveAll<RetiredAccountIdData>().Any(r => r.AccountId == first));
            })
        .TheTest
        .ShouldPass<ReuseOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the first bob had an id ({outcome.First})", AccountIds.IsAccountId(outcome.First));
            because.ItsTrue("a deleted person has no account id", outcome.AfterDelete == null);
            because.ItsTrue($"the second bob has a new id ({outcome.Second})", AccountIds.IsAccountId(outcome.Second) && outcome.Second != outcome.First);
            because.ItsTrue("the first id is retired, so it is never assigned again", outcome.FirstRetired);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void SkipACandidateThatALiveOrDeletedPersonHolds()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(SkipACandidateThatALiveOrDeletedPersonHolds));
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);
        string retiredId = AccountIds.New();
        string liveId = AccountIds.New();
        string freshId = AccountIds.New();

        When.A<EncryptedProfileRepository>("assigns an id when the first candidates are a deleted person's id and a live person's id",
            () => profiles,
            (repository) =>
            {
                Queue<string> forDeleted = new Queue<string>(new[] { retiredId });
                repository.AccountIdSource = forDeleted.Dequeue;
                repository.SavePerson(new PersonData { Handle = "dave", Name = "Dave", FirstName = "Dave", LastName = "Deleted" });
                repository.DeletePerson("dave");

                Queue<string> forLive = new Queue<string>(new[] { liveId });
                repository.AccountIdSource = forLive.Dequeue;
                repository.SavePerson(new PersonData { Handle = "erin", Name = "Erin", FirstName = "Erin", LastName = "Live" });

                Queue<string> candidates = new Queue<string>(new[] { retiredId, liveId, freshId });
                repository.AccountIdSource = candidates.Dequeue;
                PersonData frank = repository.SavePerson(new PersonData { Handle = "frank", Name = "Frank", FirstName = "Frank", LastName = "New" });

                return new ClashOutcome(frank.AccountId, repository.FindPersonByHandle("erin")?.AccountId, candidates.Count);
            })
        .TheTest
        .ShouldPass<ClashOutcome>((because, outcome) =>
        {
            because.ItsTrue($"erin kept the id she was given ({outcome.Live})", outcome.Live == liveId);
            because.ItsTrue($"frank got neither the deleted person's id nor erin's, but the next candidate ({outcome.Assigned})", outcome.Assigned == freshId);
            because.ItsTrue($"every candidate was tried ({outcome.CandidatesLeft} left)", outcome.CandidatesLeft == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void GiveAnExistingPersonOneIdWhenEightFirstAssignmentsRace()
    {
        const int Racers = 8;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(GiveAnExistingPersonOneIdWhenEightFirstAssignmentsRace));
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<EncryptedProfileRepository>($"plants carol with no account id, then assigns one from {Racers} threads released together",
            () => profiles,
            (repository) =>
            {
                // A person saved before account ids existed: written straight to the store, with no id.
                store.Create(new PersonData { Handle = "carol", Name = "Carol", FirstName = "Carol", LastName = "Existing" });
                string? before = store.Query<PersonData>(p => p.Handle == "carol").FirstOrDefault()?.AccountId;

                using Barrier barrier = new Barrier(Racers);
                string?[] results = new string?[Racers];
                int failures = 0;
                List<Thread> threads = new List<Thread>();
                for (int i = 0; i < Racers; i++)
                {
                    int racer = i;
                    Thread thread = new Thread(() =>
                    {
                        barrier.SignalAndWait();
                        try
                        {
                            results[racer] = repository.EnsureAccountId("carol");
                        }
                        catch (Exception)
                        {
                            Interlocked.Increment(ref failures);
                        }
                    });
                    threads.Add(thread);
                    thread.Start();
                }

                foreach (Thread thread in threads)
                {
                    thread.Join();
                }

                List<PersonData> rows = store.RetrieveAll<PersonData>().Where(p => p.Handle == "carol").ToList();
                return new RaceOutcome(before, results.Distinct(StringComparer.Ordinal).ToList(), failures, rows.Count, rows.FirstOrDefault()?.AccountId, repository.EnsureAccountId("nobody"));
            })
        .TheTest
        .ShouldPass<RaceOutcome>((because, outcome) =>
        {
            because.ItsTrue("carol started with no id", outcome.Before == null);
            because.ItsTrue($"nothing failed ({outcome.Failures})", outcome.Failures == 0);
            because.ItsTrue($"every thread got the same id ({string.Join(", ", outcome.DistinctResults)})", outcome.DistinctResults.Count == 1 && AccountIds.IsAccountId(outcome.DistinctResults[0]));
            because.ItsTrue($"carol is still one row ({outcome.Rows})", outcome.Rows == 1);
            because.ItsTrue($"the stored id is the one returned ({outcome.Stored})", outcome.DistinctResults.Count == 1 && outcome.Stored == outcome.DistinctResults[0]);
            because.ItsTrue("a handle with no person gets no account id", outcome.NoPerson == null);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAHandleInTheFormOfAnAccountId()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseAHandleInTheFormOfAnAccountId));
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<ProfileManager>("registers a person whose handle is an account id, in lower and upper case",
            () => new ProfileManager(profiles),
            (manager) =>
            {
                string id = AccountIds.New();
                return new HandleRefusalOutcome(Refused(manager, id), Refused(manager, id.ToUpperInvariant()), profiles.FindPersonByHandle(id) == null);
            })
        .TheTest
        .ShouldPass<HandleRefusalOutcome>((because, outcome) =>
        {
            because.ItsTrue("an account id is refused as a handle", outcome.LowerRefused);
            because.ItsTrue("an account id in upper case is refused as a handle", outcome.UpperRefused);
            because.ItsTrue("no person was saved under it", outcome.NothingSaved);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnAgentHandleInTheFormOfAnAccountId()
    {
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseAnAgentHandleInTheFormOfAnAccountId));
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<ProfileManager>("registers an agent whose handle is an account id, in lower and upper case, then one with an ordinary handle",
            () => new ProfileManager(profiles),
            (manager) =>
            {
                string id = AccountIds.New();
                bool lowerRefused = AgentRefused(manager, id);
                bool upperRefused = AgentRefused(manager, " " + id.ToUpperInvariant());
                AgentData ordinary = manager.RegisterAgent(new AgentRegistrationData { Handle = "laptop", Name = "laptop" });
                return new AgentHandleRefusalOutcome(lowerRefused, upperRefused, profiles.FindAgentByHandle(id) == null, ordinary.Handle);
            })
        .TheTest
        .ShouldPass<AgentHandleRefusalOutcome>((because, outcome) =>
        {
            because.ItsTrue("an account id is refused as an agent handle", outcome.LowerRefused);
            because.ItsTrue("an account id in upper case with a space is refused as an agent handle", outcome.UpperRefused);
            because.ItsTrue("no agent was saved under it", outcome.NothingSaved);
            because.ItsTrue($"an ordinary agent handle is still accepted ({outcome.OrdinaryHandle})", outcome.OrdinaryHandle == "laptop");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ChooseTheSameRowForAHandleWhateverOrderTheRowsAreStoredOrListedIn()
    {
        List<PickConfiguration> configurations = new List<PickConfiguration>
        {
            new PickConfiguration(EarlyStoredFirst: true, ListedDescending: false),
            new PickConfiguration(EarlyStoredFirst: false, ListedDescending: false),
            new PickConfiguration(EarlyStoredFirst: true, ListedDescending: true),
            new PickConfiguration(EarlyStoredFirst: false, ListedDescending: true),
        };

        When.A<List<PickConfiguration>>("plants two rows for each of three handles, in both insertion orders and both listing orders, then finds, ensures and saves each",
            () => configurations,
            (configs) => configs.Select(PickRows).ToList())
        .TheTest
        .ShouldPass<List<PickOutcome>>((because, outcomes) =>
        {
            because.ItsTrue($"the store's first-listed row differed between listing orders ({string.Join(", ", outcomes.Select(o => o.FirstListed).Distinct())})", outcomes.Select(o => o.FirstListed).Distinct().Count() == 2);
            foreach (PickOutcome outcome in outcomes)
            {
                because.ItsTrue($"{outcome.Configuration}: two rows were planted for dup ({outcome.DupRows})", outcome.DupRows == 2);
                because.ItsTrue($"{outcome.Configuration}: with no ids, the earliest created row is found ({outcome.DupFound})", outcome.DupFound == "Early");
                because.ItsTrue($"{outcome.Configuration}: EnsureAccountId gave its id to the earliest row", outcome.EnsuredOnEarly);
                because.ItsTrue($"{outcome.Configuration}: the later row still has no id", outcome.LateStillWithout);
                because.ItsTrue($"{outcome.Configuration}: SavePerson wrote over the earliest row and kept its id", outcome.SavedOverEarly);
                because.ItsTrue($"{outcome.Configuration}: SavePerson left the later row alone", outcome.LateUntouched);
                because.ItsTrue($"{outcome.Configuration}: with equal created times, the lower uuid is found ({outcome.TieFound})", outcome.TieFound == "Low");
                because.ItsTrue($"{outcome.Configuration}: a row that has an id is found over an earlier one without ({outcome.HeldFound})", outcome.HeldFound == "Holder");
                because.ItsTrue($"{outcome.Configuration}: EnsureAccountId returns that row's id", outcome.HeldKeptId);
            }
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ThrowAndStoreNoIdWhenAssigningOneFailsToWrite()
    {
        FailingWriter? writer = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(ThrowAndStoreNoIdWhenAssigningOneFailsToWrite), parts =>
        {
            writer = new FailingWriter(parts.Writer, typeof(PersonData));
            return (parts with { Writer = writer }).Build();
        });
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<EncryptedProfileRepository>("plants carol with no account id, assigns one twice while person writes fail, then once they work",
            () => profiles,
            (repository) =>
            {
                store.Create(new PersonData { Handle = "carol", Name = "Carol", FirstName = "Carol", LastName = "Existing" });

                writer!.Failing = true;
                WriteAttempt first = TryEnsure(repository, "carol");
                WriteAttempt second = TryEnsure(repository, "carol");
                string? storedWhileFailing = store.Query<PersonData>(p => p.Handle == "carol").FirstOrDefault()?.AccountId;
                int failedWrites = writer.Failed;

                writer.Failing = false;
                string? recovered = repository.EnsureAccountId("carol");
                List<PersonData> rows = store.RetrieveAll<PersonData>().Where(p => p.Handle == "carol").ToList();
                return new FailedAssignOutcome(first, second, failedWrites, storedWhileFailing, recovered, rows.Count, rows.FirstOrDefault()?.AccountId);
            })
        .TheTest
        .ShouldPass<FailedAssignOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the fault fired on both attempts ({outcome.FailedWrites} failed writes)", outcome.FailedWrites == 2);
            because.ItsTrue($"the first attempt threw and returned no id ({outcome.First.Returned})", outcome.First.Threw && outcome.First.Returned == null);
            because.ItsTrue($"the second attempt threw and returned no id ({outcome.Second.Returned})", outcome.Second.Threw && outcome.Second.Returned == null);
            because.ItsTrue($"no id was stored while writes failed ({outcome.StoredWhileFailing})", outcome.StoredWhileFailing == null);
            because.ItsTrue($"once writes work, an id is assigned ({outcome.Recovered})", AccountIds.IsAccountId(outcome.Recovered));
            because.ItsTrue($"the stored id is the one returned ({outcome.Stored})", outcome.Stored == outcome.Recovered);
            because.ItsTrue($"carol is still one row ({outcome.Rows})", outcome.Rows == 1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void KeepThePersonWhenRetiringTheirIdFailsToWrite()
    {
        FailingWriter? writer = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(KeepThePersonWhenRetiringTheirIdFailsToWrite), parts =>
        {
            writer = new FailingWriter(parts.Writer, typeof(RetiredAccountIdData));
            return (parts with { Writer = writer }).Build();
        });
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<EncryptedProfileRepository>("saves dave, deletes him while retired-id writes fail, then deletes him once they work",
            () => profiles,
            (repository) =>
            {
                string? id = repository.SavePerson(new PersonData { Handle = "dave", Name = "Dave", FirstName = "Dave", LastName = "Kept" }).AccountId;

                writer!.Failing = true;
                bool threw = false;
                try
                {
                    repository.DeletePerson("dave");
                }
                catch (ObjectDataWriteException)
                {
                    threw = true;
                }
                PersonData? keptPerson = repository.FindPersonByHandle("dave");
                bool retiredWhileFailing = store.RetrieveAll<RetiredAccountIdData>().Any(r => r.AccountId == id);

                writer.Failing = false;
                int deleted = repository.DeletePerson("dave");
                return new FailedRetireOutcome(id, threw, writer.Failed, keptPerson?.AccountId, retiredWhileFailing, deleted,
                    repository.FindPersonByHandle("dave") == null, store.RetrieveAll<RetiredAccountIdData>().Any(r => r.AccountId == id));
            })
        .TheTest
        .ShouldPass<FailedRetireOutcome>((because, outcome) =>
        {
            because.ItsTrue($"dave had an id ({outcome.Id})", AccountIds.IsAccountId(outcome.Id));
            because.ItsTrue($"the fault fired ({outcome.FailedWrites} failed writes)", outcome.FailedWrites == 1);
            because.ItsTrue("the delete threw", outcome.Threw);
            because.ItsTrue($"dave is still there with his id ({outcome.KeptId})", outcome.KeptId == outcome.Id);
            because.ItsTrue("his id wasn't recorded as retired", !outcome.RetiredWhileFailing);
            because.ItsTrue($"once writes work, the delete removes him ({outcome.Deleted})", outcome.Deleted == 1 && outcome.GoneAfter);
            because.ItsTrue("his id is retired then", outcome.RetiredAfter);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAndOverwriteNothingWhileTheStoredIdIsLocked()
    {
        StoredIdShouldBeRefused(nameof(RefuseAndOverwriteNothingWhileTheStoredIdIsLocked), "locked", path => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
    }

    [UnitTest]
    public void RefuseAndOverwriteNothingWhileTheStoredIdIsEmpty()
    {
        StoredIdShouldBeRefused(nameof(RefuseAndOverwriteNothingWhileTheStoredIdIsEmpty), "emptied", path => new EmptiedFile(path));
    }

    private static void StoredIdShouldBeRefused(string testName, string fault, Func<string, IDisposable> damage)
    {
        ObjectDataStoreParts? storeParts = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(testName, parts =>
        {
            storeParts = parts;
            return parts.Build();
        });
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<EncryptedProfileRepository>($"saves alice, then calls EnsureAccountId and SavePerson while her stored account id is {fault}, then again once it's readable",
            () => profiles,
            (repository) =>
            {
                string? original = repository.SavePerson(new PersonData { Handle = "alice", Name = "Alice", FirstName = "Alice", LastName = "First" }).AccountId;
                string valuePath = AccountIdValuePath(storeParts!, repository.FindPersonByHandle("alice"));

                string? ensureRefusal;
                string? saveRefusal;
                using (damage(valuePath))
                {
                    ensureRefusal = Refusal(() => repository.EnsureAccountId("alice"));
                    saveRefusal = Refusal(() => repository.SavePerson(new PersonData { Handle = "alice", Name = "Alice", FirstName = "Alice", LastName = "Overwritten" }));
                }

                List<PersonData> rows = store.RetrieveAll<PersonData>().Where(p => p.Handle == "alice").ToList();
                return new UnreadableIdOutcome(original, ensureRefusal, saveRefusal, rows.Count, rows.FirstOrDefault()?.AccountId, rows.FirstOrDefault()?.LastName,
                    repository.EnsureAccountId("alice"), store.RetrieveAll<RetiredAccountIdData>().Count());
            })
        .TheTest
        .ShouldPass<UnreadableIdOutcome>((because, outcome) =>
        {
            because.ItsTrue($"alice was given an id ({outcome.Original})", AccountIds.IsAccountId(outcome.Original));
            because.ItsTrue($"EnsureAccountId refused the {fault} id ({outcome.EnsureRefusal})", outcome.EnsureRefusal == nameof(UnreadableObjectDataException));
            because.ItsTrue($"SavePerson refused the {fault} id ({outcome.SaveRefusal})", outcome.SaveRefusal == nameof(UnreadableObjectDataException));
            because.ItsTrue($"alice is still one row ({outcome.Rows})", outcome.Rows == 1);
            because.ItsTrue($"her stored id is unchanged ({outcome.StoredId})", outcome.StoredId == outcome.Original);
            because.ItsTrue($"the refused save wrote nothing ({outcome.LastName})", outcome.LastName == "First");
            because.ItsTrue($"once readable, EnsureAccountId returns the original id ({outcome.Readable})", outcome.Readable == outcome.Original);
            because.ItsTrue($"no id was retired ({outcome.Retired})", outcome.Retired == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseASignUpUnderAHandleTheTakenCheckCouldNotRead()
    {
        LenientReadFault? reader = null;
        ObjectDataStoreParts? storeParts = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseASignUpUnderAHandleTheTakenCheckCouldNotRead), parts =>
        {
            reader = new LenientReadFault(parts.Reader);
            storeParts = parts with { Reader = reader };
            return storeParts.Build();
        });
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<ProfileManager>("registers alice, then registers alice again while her handle can't be read by lenient reads (the taken check) but can by strict ones (the create)",
            () => new ProfileManager(profiles),
            (manager) =>
            {
                manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "alice", FirstName = "Victim", LastName = "Alice" });
                PersonData alice = profiles.FindPersonByHandle("alice");
                string handlePath = ValuePath(storeParts!, alice, nameof(PersonData.Handle));

                reader!.DuringLenientRead = () => new FileStream(handlePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                bool takenCheckMissed = profiles.FindPersonByHandle("alice") == null;
                string? refusal = Refusal(() => manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "alice", FirstName = "Attacker", LastName = "Mallory" }));
                reader.DuringLenientRead = null;

                List<PersonData> rows = store.RetrieveAll<PersonData>().Where(p => p.Handle == "alice").ToList();
                return new TakeoverOutcome(alice.AccountId, takenCheckMissed, refusal, rows.Count, rows.FirstOrDefault()?.FirstName, rows.FirstOrDefault()?.AccountId,
                    store.RetrieveAll<ProfileData>().Count(p => p.PersonHandle == "alice"));
            })
        .TheTest
        .ShouldPass<TakeoverOutcome>((because, outcome) =>
        {
            because.ItsTrue($"alice was given an id ({outcome.OriginalId})", AccountIds.IsAccountId(outcome.OriginalId));
            because.ItsTrue("the fault hid alice from the lenient taken check", outcome.TakenCheckMissed);
            because.ItsTrue($"the second sign-up was refused as taken ({outcome.Refusal})", outcome.Refusal == nameof(PersonHandleTakenException));
            because.ItsTrue($"alice is still one row ({outcome.Rows})", outcome.Rows == 1);
            because.ItsTrue($"her name is unchanged ({outcome.FirstName})", outcome.FirstName == "Victim");
            because.ItsTrue($"her id is unchanged ({outcome.StoredId})", outcome.StoredId == outcome.OriginalId);
            because.ItsTrue($"no second profile was made ({outcome.Profiles})", outcome.Profiles == 1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseToCreateAPersonWhileTheHandlesRowCannotBeRead()
    {
        ObjectDataStoreParts? storeParts = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseToCreateAPersonWhileTheHandlesRowCannotBeRead), parts =>
        {
            storeParts = parts;
            return parts.Build();
        });
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<ProfileManager>("registers alice, registers alice again while her handle is locked, then creates alice directly once it's readable",
            () => new ProfileManager(profiles),
            (manager) =>
            {
                manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "alice", FirstName = "Victim", LastName = "Alice" });
                PersonData alice = profiles.FindPersonByHandle("alice");
                string handlePath = ValuePath(storeParts!, alice, nameof(PersonData.Handle));

                string? lockedRefusal;
                using (new FileStream(handlePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    lockedRefusal = Refusal(() => manager.RegisterPersonProfile(new PersonRegistrationData { Handle = "alice", FirstName = "Attacker", LastName = "Mallory" }));
                }

                string? readableRefusal = Refusal(() => profiles.CreatePerson(new PersonData { Handle = "alice", Name = "Attacker", FirstName = "Attacker", LastName = "Mallory" }));
                List<PersonData> rows = store.RetrieveAll<PersonData>().Where(p => p.Handle == "alice").ToList();
                return new UnreadableCreateOutcome(alice.AccountId, lockedRefusal, readableRefusal, rows.Count, rows.FirstOrDefault()?.FirstName, rows.FirstOrDefault()?.AccountId);
            })
        .TheTest
        .ShouldPass<UnreadableCreateOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a sign-up while alice's row can't be read was refused as unreadable ({outcome.LockedRefusal})", outcome.LockedRefusal == nameof(UnreadableObjectDataException));
            because.ItsTrue($"creating alice while her row is readable was refused as taken ({outcome.ReadableRefusal})", outcome.ReadableRefusal == nameof(PersonHandleTakenException));
            because.ItsTrue($"alice is still one row ({outcome.Rows})", outcome.Rows == 1);
            because.ItsTrue($"her name is unchanged ({outcome.FirstName})", outcome.FirstName == "Victim");
            because.ItsTrue($"her id is unchanged ({outcome.StoredId})", outcome.StoredId == outcome.OriginalId && AccountIds.IsAccountId(outcome.OriginalId));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseToDeleteAPersonWhoseStoredIdCannotBeRead()
    {
        ObjectDataStoreParts? storeParts = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseToDeleteAPersonWhoseStoredIdCannotBeRead), parts =>
        {
            storeParts = parts;
            return parts.Build();
        });
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<EncryptedProfileRepository>("saves alice in a group, deletes her while her stored id is emptied, then deletes her once it's readable",
            () => profiles,
            (repository) =>
            {
                string? id = repository.SavePerson(new PersonData { Handle = "alice", Name = "Alice", FirstName = "Alice", LastName = "Deleted" }).AccountId;
                repository.AddPersonToGroup("alice", "readers");
                string valuePath = AccountIdValuePath(storeParts!, repository.FindPersonByHandle("alice"));

                string? refusal;
                using (new EmptiedFile(valuePath))
                {
                    refusal = Refusal(() => repository.DeletePerson("alice"));
                }

                string? keptId = repository.FindPersonByHandle("alice")?.AccountId;
                int keptMemberships = store.RetrieveAll<GroupMembershipData>().Count(m => m.PersonHandle == "alice");
                bool retiredWhileUnreadable = store.RetrieveAll<RetiredAccountIdData>().Any(r => r.AccountId == id);
                int deleted = repository.DeletePerson("alice");
                return new UnreadableDeleteOutcome(id, refusal, keptId, keptMemberships, retiredWhileUnreadable, deleted,
                    repository.FindPersonByHandle("alice") == null, store.RetrieveAll<RetiredAccountIdData>().Any(r => r.AccountId == id));
            })
        .TheTest
        .ShouldPass<UnreadableDeleteOutcome>((because, outcome) =>
        {
            because.ItsTrue($"alice had an id ({outcome.Id})", AccountIds.IsAccountId(outcome.Id));
            because.ItsTrue($"the delete was refused as unreadable ({outcome.Refusal})", outcome.Refusal == nameof(UnreadableObjectDataException));
            because.ItsTrue($"alice is still there with her id ({outcome.KeptId})", outcome.KeptId == outcome.Id);
            because.ItsTrue($"her membership is still there ({outcome.KeptMemberships})", outcome.KeptMemberships == 1);
            because.ItsTrue("her id wasn't retired while unreadable", !outcome.RetiredWhileUnreadable);
            because.ItsTrue($"once readable, the delete removes her ({outcome.Deleted})", outcome.Deleted == 1 && outcome.GoneAfter);
            because.ItsTrue("her id is retired then", outcome.RetiredAfter);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseToDeleteAPersonWhoseRowCannotBeFoundByItsUuid()
    {
        ObjectDataStoreParts? storeParts = null;
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseToDeleteAPersonWhoseRowCannotBeFoundByItsUuid), parts =>
        {
            storeParts = parts;
            return parts.Build();
        });
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);

        When.A<EncryptedProfileRepository>("saves alice in a group, removes her uuid index entry, then deletes her",
            () => profiles,
            (repository) =>
            {
                PersonData alice = repository.SavePerson(new PersonData { Handle = "alice", Name = "Alice", FirstName = "Alice", LastName = "Indexed" });
                repository.AddPersonToGroup("alice", "readers");

                // The uuid index entry, which the store writes after the id index entry, so a crash between the two leaves it out.
                List<string> uuidIndexPath = new List<string> { storeParts!.StorageManager.GetRootStorageHolder().FullName!, "index-uuid" };
                uuidIndexPath.AddRange(typeof(PersonData).FullName!.Split('.'));
                uuidIndexPath.Add(alice.Uuid);
                string entry = Path.Combine(uuidIndexPath.ToArray());
                bool entryExisted = File.Exists(entry);
                File.Delete(entry);

                string? refusal = Refusal(() => repository.DeletePerson("alice"));
                return new MissingUuidDeleteOutcome(entryExisted, alice.AccountId, refusal, repository.FindPersonByHandle("alice")?.AccountId,
                    store.RetrieveAll<GroupMembershipData>().Count(m => m.PersonHandle == "alice"), store.RetrieveAll<RetiredAccountIdData>().Count());
            })
        .TheTest
        .ShouldPass<MissingUuidDeleteOutcome>((because, outcome) =>
        {
            because.ItsTrue("alice's uuid index entry existed and was removed", outcome.EntryExisted);
            because.ItsTrue($"the delete was refused ({outcome.Refusal})", outcome.Refusal == nameof(UnreadableObjectDataException));
            because.ItsTrue($"alice is still there with her id ({outcome.KeptId})", outcome.KeptId == outcome.Id && AccountIds.IsAccountId(outcome.Id));
            because.ItsTrue($"her membership is still there ({outcome.Memberships})", outcome.Memberships == 1);
            because.ItsTrue($"nothing was retired ({outcome.Retired})", outcome.Retired == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    // The file holding a person's stored AccountId value, found the way the store finds it: the property's latest
    // revision pointer names the value's hash, and the raw storage slot for that hash holds it.
    private static string AccountIdValuePath(ObjectDataStoreParts parts, PersonData person)
    {
        return ValuePath(parts, person, nameof(PersonData.AccountId));
    }

    private static string ValuePath(ObjectDataStoreParts parts, PersonData person, string propertyName)
    {
        IPropertyDescriptor property = new PropertyDescriptor
        {
            ObjectDataKey = parts.Factory.GetObjectData(person).GetObjectKey(),
            PropertyName = propertyName,
            PropertyType = typeof(string)
        };
        string pointer = parts.StorageManager.GetLatestPropertyStorageRevisionSlot(property).FullName!;
        string hash = File.ReadAllText(pointer).Trim();
        FsSlottedStorage raw = (FsSlottedStorage)parts.StorageManager.GetRawStorage();
        return raw.GetHashHexStringStorageSlot(hash).FullName!;
    }

    // The name of the exception an action threw, or null when it threw none.
    private static string? Refusal(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    private static WriteAttempt TryEnsure(EncryptedProfileRepository repository, string handle)
    {
        try
        {
            return new WriteAttempt(false, repository.EnsureAccountId(handle));
        }
        catch (ObjectDataWriteException)
        {
            return new WriteAttempt(true, null);
        }
    }

    private static PickOutcome PickRows(PickConfiguration configuration)
    {
        // The store's own listing order comes from the file system and differs between platforms, so the test sets it:
        // the indexer lists keys in ascending or descending order, which puts each handle's other row first. Lenient and
        // strict reads both list through it.
        string name = $"{nameof(ChooseTheSameRowForAHandleWhateverOrderTheRowsAreStoredOrListedIn)}-{(configuration.EarlyStoredFirst ? "early" : "late")}-{(configuration.ListedDescending ? "descending" : "ascending")}";
        ObjectDataRepository store = PublicKeySetRegistrarShould.CreateObjectDataRepository(name,
            parts => (parts with { Indexer = new OrderedKeysIndexer(parts.Indexer, configuration.ListedDescending) }).Build());
        EncryptedProfileRepository profiles = new EncryptedProfileRepository(store);
        DateTime created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string heldId = AccountIds.New();

        PersonData early = PlantedPerson("dup", "Early", "00000000-0000-0000-0000-00000000000b", created, null);
        PersonData late = PlantedPerson("dup", "Late", "00000000-0000-0000-0000-00000000000a", created.AddHours(1), null);
        PersonData tieLow = PlantedPerson("tie", "Low", "00000000-0000-0000-0000-000000000001", created, null);
        PersonData tieHigh = PlantedPerson("tie", "High", "00000000-0000-0000-0000-000000000002", created, null);
        PersonData heldEarly = PlantedPerson("held", "Earlier", "00000000-0000-0000-0000-000000000003", created, null);
        PersonData holder = PlantedPerson("held", "Holder", "00000000-0000-0000-0000-000000000004", created.AddHours(1), heldId);
        List<PersonData> planted = configuration.EarlyStoredFirst
            ? new List<PersonData> { early, late, tieLow, tieHigh, heldEarly, holder }
            : new List<PersonData> { late, early, tieHigh, tieLow, holder, heldEarly };
        foreach (PersonData person in planted)
        {
            store.Create(person);
        }

        string? firstListed = store.Query<PersonData>(p => p.Handle == "dup").FirstOrDefault()?.LastName;
        string? dupFound = profiles.FindPersonByHandle("dup")?.LastName;
        string? ensured = profiles.EnsureAccountId("dup");
        List<PersonData> afterEnsure = store.RetrieveAll<PersonData>().Where(p => p.Handle == "dup").ToList();
        bool ensuredOnEarly = AccountIds.IsAccountId(ensured) && afterEnsure.Any(p => p.Uuid == early.Uuid && p.AccountId == ensured);
        bool lateStillWithout = afterEnsure.Any(p => p.Uuid == late.Uuid && string.IsNullOrEmpty(p.AccountId));

        profiles.SavePerson(new PersonData { Handle = "dup", Name = "Dup", FirstName = "Dup", LastName = "Saved" });
        List<PersonData> afterSave = store.RetrieveAll<PersonData>().Where(p => p.Handle == "dup").ToList();
        bool savedOverEarly = afterSave.Any(p => p.Uuid == early.Uuid && p.LastName == "Saved" && p.AccountId == ensured);
        bool lateUntouched = afterSave.Any(p => p.Uuid == late.Uuid && p.LastName == "Late" && string.IsNullOrEmpty(p.AccountId));

        string configurationName = $"stored {(configuration.EarlyStoredFirst ? "early first" : "late first")}, keys listed {(configuration.ListedDescending ? "descending" : "ascending")}";
        return new PickOutcome(configurationName, firstListed, afterEnsure.Count, dupFound, ensuredOnEarly, lateStillWithout, savedOverEarly, lateUntouched,
            profiles.FindPersonByHandle("tie")?.LastName, profiles.FindPersonByHandle("held")?.LastName, profiles.EnsureAccountId("held") == heldId);
    }

    // A person row written straight to the store, as a row from before saves overwrote would be.
    private static PersonData PlantedPerson(string handle, string lastName, string uuid, DateTime created, string? accountId)
    {
        // Cuid is set too, because the object key the test indexer sorts by is a hash of Handle, Uuid and Cuid: a random
        // Cuid would make the listing order differ from run to run.
        return new PersonData { Handle = handle, Name = handle, FirstName = handle, LastName = lastName, Uuid = uuid, Cuid = uuid, Created = created, AccountId = accountId };
    }

    private static bool AgentRefused(ProfileManager manager, string handle)
    {
        try
        {
            manager.RegisterAgent(new AgentRegistrationData { Handle = handle, Name = "account-shaped" });
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static bool Refused(ProfileManager manager, string handle)
    {
        try
        {
            manager.RegisterPersonProfile(new PersonRegistrationData { Handle = handle, FirstName = "Account", LastName = "Shaped" });
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private sealed record FormOutcome(string Sample, bool AllAreHandles, bool AllAreAccountMembers, bool AnyPassSignUp, bool AnyHex64, bool AnyGuid, bool AllRecognized, int Distinct);

    private sealed record RecognitionOutcome(bool ValidAccepted, bool NullAccepted, List<string> WronglyAccepted);

    private sealed record KeptOutcome(string? Assigned, string? AfterPlainSave, string? Returned, string? AfterOtherIdSave, string? LastName, string? Ensured, string ProfileJson, int Rows);

    private sealed record ReuseOutcome(string? First, string? AfterDelete, string? Second, bool FirstRetired);

    private sealed record RaceOutcome(string? Before, List<string?> DistinctResults, int Failures, int Rows, string? Stored, string? NoPerson);

    private sealed record ClashOutcome(string? Assigned, string? Live, int CandidatesLeft);

    private sealed record HandleRefusalOutcome(bool LowerRefused, bool UpperRefused, bool NothingSaved);

    private sealed record AgentHandleRefusalOutcome(bool LowerRefused, bool UpperRefused, bool NothingSaved, string OrdinaryHandle);

    private sealed record WriteAttempt(bool Threw, string? Returned);

    private sealed record FailedAssignOutcome(WriteAttempt First, WriteAttempt Second, int FailedWrites, string? StoredWhileFailing, string? Recovered, int Rows, string? Stored);

    private sealed record FailedRetireOutcome(string? Id, bool Threw, int FailedWrites, string? KeptId, bool RetiredWhileFailing, int Deleted, bool GoneAfter, bool RetiredAfter);

    private sealed record UnreadableIdOutcome(string? Original, string? EnsureRefusal, string? SaveRefusal, int Rows, string? StoredId, string? LastName, string? Readable, int Retired);

    private sealed record TakeoverOutcome(string? OriginalId, bool TakenCheckMissed, string? Refusal, int Rows, string? FirstName, string? StoredId, int Profiles);

    private sealed record UnreadableCreateOutcome(string? OriginalId, string? LockedRefusal, string? ReadableRefusal, int Rows, string? FirstName, string? StoredId);

    private sealed record MissingUuidDeleteOutcome(bool EntryExisted, string? Id, string? Refusal, string? KeptId, int Memberships, int Retired);

    private sealed record UnreadableDeleteOutcome(string? Id, string? Refusal, string? KeptId, int KeptMemberships, bool RetiredWhileUnreadable, int Deleted, bool GoneAfter, bool RetiredAfter);

    /// <summary>
    /// A reader that, while <see cref="DuringLenientRead"/> is set, holds what it returns (a lock on a stored file) for the
    /// length of each lenient read, so lenient reads meet the fault and strict reads don't.
    /// </summary>
    private sealed class LenientReadFault : IObjectDataReader
    {
        public LenientReadFault(IObjectDataReader inner)
        {
            this.Inner = inner;
        }

        public Func<IDisposable?>? DuringLenientRead { get; set; }

        private IObjectDataReader Inner { get; }

        public async Task<IObjectDataReadResult> ReadObjectDataAsync(IObjectDataKey dataKey)
        {
            using (DuringLenientRead?.Invoke())
            {
                return await Inner.ReadObjectDataAsync(dataKey);
            }
        }

        public Task<IObjectDataReadResult> ReadObjectDataStrictAsync(IObjectDataKey dataKey) => Inner.ReadObjectDataStrictAsync(dataKey);
    }

    /// <summary>
    /// Empties a file while held and puts its content back when disposed.
    /// </summary>
    private sealed class EmptiedFile : IDisposable
    {
        public EmptiedFile(string path)
        {
            this.Path = path;
            this.Content = File.ReadAllBytes(path);
            File.WriteAllBytes(path, Array.Empty<byte>());
        }

        private string Path { get; }

        private byte[] Content { get; }

        public void Dispose()
        {
            File.WriteAllBytes(Path, Content);
        }
    }

    private sealed record PickConfiguration(bool EarlyStoredFirst, bool ListedDescending);

    private sealed record PickOutcome(string Configuration, string? FirstListed, int DupRows, string? DupFound, bool EnsuredOnEarly, bool LateStillWithout, bool SavedOverEarly, bool LateUntouched, string? TieFound, string? HeldFound, bool HeldKeptId);

    /// <summary>
    /// An indexer that lists a type's keys in a set order, ascending or descending, in place of the order the file
    /// system gives, to show a handle's row is chosen without regard to listing order.
    /// </summary>
    private sealed class OrderedKeysIndexer : IObjectDataIndexer
    {
        public OrderedKeysIndexer(IObjectDataIndexer inner, bool descending)
        {
            this.Inner = inner;
            this.Descending = descending;
        }

        private IObjectDataIndexer Inner { get; }

        private bool Descending { get; }

        public Task<IObjectDataIndexResult> IndexAsync(object data) => Inner.IndexAsync(data);

        public Task<IObjectDataIndexResult> IndexAsync(IObjectData data) => Inner.IndexAsync(data);

        public Task<IObjectDataKey?> LookupAsync<T>(ulong id) => Inner.LookupAsync<T>(id);

        public Task<IObjectDataKey?> LookupAsync(Type type, ulong id) => Inner.LookupAsync(type, id);

        public Task<IObjectDataKey?> LookupByUuidAsync<T>(string uuid) => Inner.LookupByUuidAsync<T>(uuid);

        public Task<IObjectDataKey?> LookupByUuidAsync(Type type, string uuid) => Inner.LookupByUuidAsync(type, uuid);

        public async Task<IEnumerable<IObjectDataKey>> GetAllKeysAsync(Type type) => Order(await Inner.GetAllKeysAsync(type));

        public async Task<IEnumerable<IObjectDataKey>> GetAllKeysAsync<T>() => Order(await Inner.GetAllKeysAsync<T>());

        private List<IObjectDataKey> Order(IEnumerable<IObjectDataKey> keys)
        {
            return Descending
                ? keys.OrderByDescending(key => key.Key, StringComparer.Ordinal).ToList()
                : keys.OrderBy(key => key.Key, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// A writer that fails the writes of one type, as a full disk would, without writing anything, while
    /// <see cref="Failing"/> is set.
    /// </summary>
    private sealed class FailingWriter : IObjectDataWriter
    {
        public FailingWriter(IObjectDataWriter inner, Type failedType)
        {
            this.Inner = inner;
            this.FailedType = failedType;
        }

        public bool Failing { get; set; }

        public int Failed { get; private set; }

        private IObjectDataWriter Inner { get; }

        private Type FailedType { get; }

        public Task<IObjectDataWriteResult> WriteAsync(object data) => Inner.WriteAsync(data);

        public Task<IObjectDataWriteResult> WriteAsync(IObjectData data)
        {
            if (Failing && FailedType.IsInstanceOfType(data.Data))
            {
                Failed++;
                IObjectDataWriteResult failed = new ObjectDataWriteResult(data) { Success = false, Message = "test fault: the disk is full" };
                return Task.FromResult(failed);
            }

            return Inner.WriteAsync(data);
        }
    }
}
