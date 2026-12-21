using System.Net.Http.Json;
using Bam.Data;
using Bam.Data.Repositories;
using Bam.Data.SQLite;
using Bam.DependencyInjection;
using Bam.Encryption;
using Bam.Protocol.Client;
using Bam.Protocol.Profile;
using Bam.Server;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Profile;
using Bam.UserAccounts;
using Bam.UserAccounts.Passkeys;
using Bam.Test;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// bam.protocol#140: a host composed with <see cref="PersistentActorStoresRegistration"/> serves enrollment, confirmation,
/// tokens and <c>/invoke</c> on Kestrel, admits exactly the confirmed actors, and keeps key sets, confirmations and the
/// server key across a restart over the same data root.
/// </summary>
[UnitTestMenu("PersistentActorStores Should", Selector = "pas")]
public class PersistentActorStoresShould : UnitTestMenuContainer
{
    private const string Audience = "https://host.test";

    [UnitTest]
    public void EnrollConfirmAndInvokeAcrossARestart()
    {
        When.A<StoresScenario>("enrolls two actors, confirms one, invokes, restarts the host over the same data root and invokes again",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                try
                {
                    RsaPublicPrivateKeyPair aliceRsa = new RsaPublicPrivateKeyPair();
                    EccKeyPair aliceEcc = TestKeys.NewEcc();
                    RsaPublicPrivateKeyPair bobRsa = new RsaPublicPrivateKeyPair();
                    EccKeyPair bobEcc = TestKeys.NewEcc();

                    string firstWho;
                    int unconfirmedStatus;
                    byte[] serverKeyBefore;
                    using (RunningHost host = RunningHost.Start(dataRoot))
                    {
                        host.Register("alice", aliceRsa, aliceEcc);
                        host.Register("bob", bobRsa, bobEcc);
                        host.Confirm("alice", aliceRsa);
                        firstWho = host.Client("alice", aliceEcc).InvokeAsync<string>("WhoAmI").GetAwaiter().GetResult();
                        unconfirmedStatus = TokenStatusOf(() => host.Client("bob", bobEcc).InvokeAsync<string>("Ping").GetAwaiter().GetResult());
                        serverKeyBefore = ServerKey(dataRoot);
                    }

                    string afterRestart;
                    int reRegisterStatus;
                    using (RunningHost restarted = RunningHost.Start(dataRoot))
                    {
                        afterRestart = restarted.Client("alice", aliceEcc).InvokeAsync<string>("WhoAmI").GetAwaiter().GetResult();
                        reRegisterStatus = restarted.RegisterStatus("alice", new RsaPublicPrivateKeyPair(), TestKeys.NewEcc());
                    }

                    return new StoresOutcome(
                        firstWho,
                        unconfirmedStatus,
                        afterRestart,
                        serverKeyBefore.AsSpan().SequenceEqual(ServerKey(dataRoot)),
                        reRegisterStatus);
                }
                finally
                {
                    Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<StoresOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a confirmed actor invokes through the typed client ({outcome.FirstWho})", outcome.FirstWho.StartsWith("alice@", StringComparison.Ordinal));
                because.ItsTrue($"an enrolled but unconfirmed actor gets no token ({outcome.UnconfirmedTokenStatus})", outcome.UnconfirmedTokenStatus == 401);
                because.ItsTrue($"after a restart the same key set and confirmation still invoke ({outcome.AfterRestart})", outcome.AfterRestart.StartsWith("alice@", StringComparison.Ordinal));
                because.ItsTrue("the server key is the same after the restart", outcome.SameServerKey);
                because.ItsTrue($"the enrolled handle is still taken after the restart ({outcome.ReRegisterStatus})", outcome.ReRegisterStatus == 400);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CarryTheHostsProofSettingsThrough()
    {
        When.A<StoresScenario>("composes a host that accepts only version 2 proofs for its audience, then invokes with v2, v1 and another audience",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                try
                {
                    ActorAuthenticationOptions versionTwo = ActorOptions() with { RequestProofAudience = Audience, AcceptedProofVersions = new[] { 2 } };
                    RsaPublicPrivateKeyPair rsa = new RsaPublicPrivateKeyPair();
                    EccKeyPair ecc = TestKeys.NewEcc();
                    using RunningHost host = RunningHost.Start(dataRoot, versionTwo);
                    host.Register("alice", rsa, ecc);
                    host.Confirm("alice", rsa);
                    string signedForUs = host.Client("alice", ecc, 2, Audience).InvokeAsync<string>("Ping").GetAwaiter().GetResult();
                    int versionOne = InvocationStatusOf(() => host.Client("alice", ecc, 1, null).InvokeAsync<string>("Ping").GetAwaiter().GetResult());
                    int elsewhere = InvocationStatusOf(() => host.Client("alice", ecc, 2, "https://elsewhere.test").InvokeAsync<string>("Ping").GetAwaiter().GetResult());
                    return new ProofOutcome(signedForUs, versionOne, elsewhere);
                }
                finally
                {
                    Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<ProofOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a version 2 proof for the host's audience is accepted ({outcome.SignedForUs})", outcome.SignedForUs == "pong");
                because.ItsTrue($"a version 1 proof is refused when the host accepts only 2 ({outcome.VersionOneStatus})", outcome.VersionOneStatus == 401);
                because.ItsTrue($"a proof for another audience is refused ({outcome.OtherAudienceStatus})", outcome.OtherAudienceStatus == 401);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AdmitOnlyTheKeyAnActorConfirmedWith()
    {
        When.A<StoresScenario>("records a confirmation and asks about the confirmed key, another key, no key and a reload",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                try
                {
                    ServiceRegistry registry = Compose(dataRoot);
                    ConfirmedActorStore store = registry.Get<ConfirmedActorStore>();
                    IActorAdmission admission = registry.Get<IActorAdmission>();
                    string confirmed = new string('a', 64);
                    string rotated = new string('b', 64);
                    store.Record("alice", confirmed.ToUpperInvariant(), DateTime.UtcNow);
                    TestActor alice = new TestActor("alice");
                    ConfirmedActorStore reloaded = new ConfirmedActorStore(registry.Get<IRepository>());
                    store.Record("alice", rotated, DateTime.UtcNow);
                    bool confirmedAdmittedBefore = new ConfirmedActorAdmission(reloaded).IsAdmitted(alice, confirmed);
                    bool rotatedAdmittedBefore = new ConfirmedActorAdmission(reloaded).IsAdmitted(alice, rotated);
                    ConfirmedActorStore afterRotation = new ConfirmedActorStore(registry.Get<IRepository>());
                    ConfirmedActorAdmission admissionAfterRotation = new ConfirmedActorAdmission(afterRotation);
                    int aliceRows = registry.Get<IRepository>().RetrieveAll<ConfirmedActorData>().Count(row => row.Handle == "alice");
                    return new AdmissionOutcome(
                        admission is ConfirmedActorAdmission,
                        reloaded.IsConfirmed("alice", confirmed),
                        admission.IsAdmitted(alice, null),
                        admission.IsAdmitted(new TestActor("mallory"), confirmed),
                        afterRotation.IsConfirmed("alice", rotated) && !afterRotation.IsConfirmed("alice", confirmed),
                        confirmedAdmittedBefore,
                        rotatedAdmittedBefore,
                        admissionAfterRotation.IsAdmitted(alice, rotated) && !admissionAfterRotation.IsAdmitted(alice, confirmed),
                        aliceRows);
                }
                finally
                {
                    Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<AdmissionOutcome>((because, outcome) =>
            {
                because.ItsTrue("AdmitConfirmedActors installs ConfirmedActorAdmission", outcome.IsConfirmedAdmission);
                because.ItsTrue("a confirmation persists and is read back, fingerprint case aside", outcome.ReloadedConfirmed);
                because.ItsTrue("a null fingerprint is refused", !outcome.NullAdmitted);
                because.ItsTrue("a handle that never confirmed is refused", !outcome.StrangerAdmitted);
                because.ItsTrue("a later confirmation replaces the earlier key on reload", outcome.RotationReplaces);
                because.ItsTrue("the confirmed handle is admitted with the key it confirmed with", outcome.ConfirmedKeyAdmitted);
                because.ItsTrue("and refused with a key it holds but never confirmed", !outcome.UnconfirmedKeyAdmitted);
                because.ItsTrue("after re-confirming, only the new key is admitted", outcome.AdmissionFollowsRotation);
                because.ItsTrue($"re-recording leaves one stored row for the handle ({outcome.StoredRows})", outcome.StoredRows == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RecordOnlyASuccessfulConfirmationWithItsEccKey()
    {
        When.A<StoresScenario>("decorates a scripted confirmation: refused, confirmed with an ECC key, confirmed without one",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                try
                {
                    ServiceRegistry registry = Compose(dataRoot);
                    IRepository repository = registry.Get<IRepository>();
                    ConfirmedActorStore store = new ConfirmedActorStore(repository);
                    EccKeyPair ecc = TestKeys.NewEcc();
                    RsaPublicPrivateKeyPair rsa = new RsaPublicPrivateKeyPair();
                    MapResolver keySets = new MapResolver();
                    keySets.Add(new PublicKeySetData { KeySetHandle = "carol", PublicRsaKey = rsa.PublicKeyPem, PublicEccKey = ecc.PublicPem });
                    keySets.Add(new PublicKeySetData { KeySetHandle = "dave", PublicRsaKey = rsa.PublicKeyPem });
                    ScriptedConfirmation inner = new ScriptedConfirmation();
                    RecordingAccountConfirmation recording = new RecordingAccountConfirmation(inner, keySets, store);

                    inner.Confirms = false;
                    ConfirmationResult refused = recording.VerifySignedChallenge("carol", new byte[] { 1 });
                    int rowsAfterRefusal = repository.RetrieveAll<ConfirmedActorData>().Count();
                    bool innerResultReturned = ReferenceEquals(refused, inner.LastResult);

                    inner.Confirms = true;
                    recording.VerifySignedChallenge("carol", new byte[] { 2 });
                    string expected = PublicKeyFingerprint.Of(ecc.PublicPem)!;
                    bool recordedEcc = store.IsConfirmed("carol", expected) && !store.IsConfirmed("carol", PublicKeyFingerprint.Of(rsa.PublicKeyPem));
                    int rowsAfterSuccess = repository.RetrieveAll<ConfirmedActorData>().Count();

                    recording.VerifySignedChallenge("dave", new byte[] { 3 });
                    int rowsWithoutEcc = repository.RetrieveAll<ConfirmedActorData>().Count(row => row.Handle == "dave");
                    return new RecordingOutcome(rowsAfterRefusal, recordedEcc, rowsAfterSuccess, rowsWithoutEcc, innerResultReturned);
                }
                finally
                {
                    Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<RecordingOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a refused confirmation records nothing ({outcome.RowsAfterRefusal})", outcome.RowsAfterRefusal == 0);
                because.ItsTrue("the inner flow's result is returned unchanged", outcome.InnerResultReturned);
                because.ItsTrue("a confirmation records the fingerprint of the key set's ECC key, as the middleware computes it", outcome.RecordedTheEccKey);
                because.ItsTrue($"and only one row ({outcome.RowsAfterSuccess})", outcome.RowsAfterSuccess == 1);
                because.ItsTrue($"a confirmed key set without an ECC key records nothing ({outcome.RowsWithoutEccKey})", outcome.RowsWithoutEccKey == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseConfirmedAdmissionOverAnAllowlist()
    {
        When.A<StoresScenario>("composes confirmation-gated admission on a host that lists admitted handles",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                try
                {
                    ActorAuthenticationOptions allowlist = ActorOptions() with { AdmittedHandles = new[] { "ops", "deployer" } };
                    try
                    {
                        new ServiceRegistry().AddPersistentActorStores(StoreOptions(dataRoot), allowlist);
                        return new AllowlistOutcome(false, string.Empty);
                    }
                    catch (InvalidOperationException refused)
                    {
                        return new AllowlistOutcome(true, refused.Message);
                    }
                }
                finally
                {
                    Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<AllowlistOutcome>((because, outcome) =>
            {
                because.ItsTrue("composition refuses rather than silently dropping the allowlist", outcome.Refused);
                because.ItsTrue($"and says why ({outcome.Message})", outcome.Message.Contains("open enrollment") && outcome.Message.Contains("AdmittedHandles"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReadAnExistingLayoutThroughExplicitPaths()
    {
        When.A<StoresScenario>("composes over gateway-style keys/ and profiles/ paths, registers a key set, then recomposes with and without the paths",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                string outside = NewDataRoot();
                try
                {
                    ActorStoreOptions gatewayLayout = StoreOptions(dataRoot) with { KeysPath = Path.Combine(outside, "keys"), ProfilePath = "profiles" };
                    ServiceRegistry first = new ServiceRegistry().AddPersistentActorStores(gatewayLayout, ActorOptions());
                    EccKeyPair ecc = TestKeys.NewEcc();
                    first.Get<IPublicKeySetRegistrar>().Register(new PublicKeySetData { KeySetHandle = "frank", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem, PublicEccKey = ecc.PublicPem });
                    byte[] serverKey = new FileNamedKeyStorage(Path.Combine(outside, "keys")).GetNamedKey(ActorOptions().ServerKeyName) ?? Array.Empty<byte>();

                    ServiceRegistry again = new ServiceRegistry().AddPersistentActorStores(gatewayLayout, ActorOptions());
                    bool keySetRead = again.Get<IPublicKeySetResolver>().ResolveByHandle("frank")?.PublicEccKey == ecc.PublicPem;
                    byte[] serverKeyAgain = new FileNamedKeyStorage(Path.Combine(outside, "keys")).GetNamedKey(ActorOptions().ServerKeyName) ?? Array.Empty<byte>();
                    bool profilesUsed = Directory.Exists(Path.Combine(dataRoot, "profiles")) && !Directory.Exists(Path.Combine(dataRoot, ActorStoreOptions.ProfileDirectory));
                    bool keysOutside = !Directory.Exists(Path.Combine(dataRoot, ActorStoreOptions.KeysDirectory));
                    return new LayoutOutcome(keySetRead, serverKey.Length > 0 && serverKey.SequenceEqual(serverKeyAgain), profilesUsed, keysOutside,
                        StoreOptions(dataRoot).ResolveProfilePath() == Path.Combine(Path.GetFullPath(dataRoot), ActorStoreOptions.ProfileDirectory));
                }
                finally
                {
                    Remove(dataRoot);
                    Remove(outside);
                }
            })
            .TheTest
            .ShouldPass<LayoutOutcome>((because, outcome) =>
            {
                because.ItsTrue("a key set registered over the explicit paths is read back after recomposing", outcome.KeySetRead);
                because.ItsTrue("the server key kept at the explicit keys path is unchanged", outcome.SameServerKey);
                because.ItsTrue("a relative profile path is taken under the data root, in place of profile/", outcome.ProfilesUsed);
                because.ItsTrue("an absolute keys path is used as given, outside the data root", outcome.KeysOutside);
                because.ItsTrue("without overrides the default layout is unchanged", outcome.DefaultsUnchanged);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepWhatTheHostRegisteredAndRefuseAHalfStoreKey()
    {
        When.A<StoresScenario>("composes over a host admission, then loads a store key whose IV is missing",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                try
                {
                    ServiceRegistry registry = new ServiceRegistry();
                    IActorAdmission hostAdmission = new FixedAdmission();
                    IRequestProofNonceStore hostNonces = new MarkerNonceStore();
                    registry.For<IActorAdmission>().Use(hostAdmission);
                    registry.For<IRequestProofNonceStore>().Use(hostNonces);
                    registry.AddPersistentActorStores(StoreOptions(dataRoot), ActorOptions());
                    ServiceCollection services = new ServiceCollection();
                    services.AddLogging();
                    services.AddActorAuthentication(registry);
                    using ServiceProvider provider = services.BuildServiceProvider();
                    bool noncesKept = ReferenceEquals(registry.Get<IRequestProofNonceStore>(), hostNonces)
                        && ReferenceEquals(provider.GetRequiredService<IRequestProofNonceStore>(), hostNonces);
                    bool admissionBridged = ReferenceEquals(provider.GetRequiredService<IActorAdmission>(), hostAdmission);

                    FileNamedKeyStorage halfKeys = new FileNamedKeyStorage(Path.Combine(dataRoot, "half"));
                    halfKeys.SaveNamedKey(PersistentActorStoresRegistration.StoreKeyName, new byte[32]);
                    bool halfRefused = false;
                    try
                    {
                        PersistentActorStoresRegistration.LoadOrCreateStoreKey(halfKeys);
                    }
                    catch (InvalidOperationException)
                    {
                        halfRefused = true;
                    }

                    return new HostChoiceOutcome(ReferenceEquals(registry.Get<IActorAdmission>(), hostAdmission), halfRefused, noncesKept, admissionBridged);
                }
                finally
                {
                    Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<HostChoiceOutcome>((because, outcome) =>
            {
                because.ItsTrue("an admission the host registered first is kept", outcome.HostAdmissionKept);
                because.ItsTrue("a store key without its IV fails rather than orphaning the stores", outcome.HalfKeyRefused);
                because.ItsTrue("a nonce store the host registered first is kept, in the registry and in the built provider", outcome.NonceStoreKept);
                because.ItsTrue("and the host's admission is what the built provider serves", outcome.AdmissionBridged);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAServerNameOutsideTheHandlePatternBeforeTouchingTheDataRoot()
    {
        When.A<StoresScenario>("composes with ServerName host:test, then a fullwidth lookalike, then api.lumberjack.live",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                try
                {
                    string colon = ServerNameRefusal(dataRoot, "host:test");
                    string lookalike = ServerNameRefusal(dataRoot, "ｈost.test");
                    bool untouched = !Directory.Exists(dataRoot);
                    string valid = ServerNameRefusal(dataRoot, "api.lumberjack.live");
                    return new ServerNameOutcome(colon, lookalike, untouched, valid);
                }
                finally
                {
                    Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<ServerNameOutcome>((because, outcome) =>
            {
                because.ItsTrue($"host:test is refused, naming the setting ({outcome.Colon})", outcome.Colon.Contains("ActorStoreOptions.ServerName", StringComparison.Ordinal));
                because.ItsTrue($"so is a fullwidth lookalike ({outcome.Lookalike})", outcome.Lookalike.Contains("ActorStoreOptions.ServerName", StringComparison.Ordinal));
                because.ItsTrue("nothing was written to the data root", outcome.DataRootUntouched);
                because.ItsTrue($"api.lumberjack.live composes ({outcome.Valid})", outcome.Valid == "composed");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ClaimTheRegistryItBridgesAndRefuseOneUsedForAccounts()
    {
        When.A<StoresScenario>("bridges a registry twice, then a registry already claimed for passkey accounts",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                try
                {
                    ServiceRegistry bridged = Compose(Path.Combine(dataRoot, "bridged"));
                    ActorStoresUse? beforeBridge = ActorStoresClaim.ClaimedUse(bridged);
                    new ServiceCollection().AddActorAuthentication(bridged);
                    ActorStoresUse? afterBridge = ActorStoresClaim.ClaimedUse(bridged);
                    bool secondBridgeAllowed;
                    try
                    {
                        new ServiceCollection().AddActorAuthentication(bridged);
                        secondBridgeAllowed = true;
                    }
                    catch (InvalidOperationException)
                    {
                        secondBridgeAllowed = false;
                    }

                    ServiceRegistry accounts = Compose(Path.Combine(dataRoot, "accounts"));
                    ActorStoresClaim.Claim(accounts, ActorStoresUse.PasskeyAccounts);
                    ServiceCollection services = new ServiceCollection();
                    string refusal = string.Empty;
                    try
                    {
                        services.AddActorAuthentication(accounts);
                    }
                    catch (InvalidOperationException refused)
                    {
                        refusal = refused.Message;
                    }
                    return new ClaimOutcome(beforeBridge, afterBridge, secondBridgeAllowed, refusal, services.Count, ActorStoresClaim.ClaimedUse(accounts));
                }
                finally
                {
                    Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<ClaimOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a composed registry starts unclaimed ({outcome.BeforeBridge})", outcome.BeforeBridge is null);
                because.ItsTrue($"bridging claims it for actor authentication ({outcome.AfterBridge})", outcome.AfterBridge == ActorStoresUse.ActorAuthentication);
                because.ItsTrue("bridging it again is allowed", outcome.SecondBridgeAllowed);
                because.ItsTrue($"a registry used for passkey accounts is refused ({outcome.Refusal})", outcome.Refusal.Contains("passkey accounts", StringComparison.Ordinal));
                because.ItsTrue($"before anything is copied into the service collection ({outcome.ServicesAfterRefusal})", outcome.ServicesAfterRefusal == 0);
                because.ItsTrue("and it stays claimed for passkey accounts", outcome.AccountsUse == ActorStoresUse.PasskeyAccounts);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepAccountsAndActorAuthenticationOffOneRegistryInEitherOrder()
    {
        When.A<StoresScenario>("bridges a registry then makes it a passkey accounts store, and makes a store then bridges it",
            (scenario) =>
            {
                string dataRoot = NewDataRoot();
                try
                {
                    IDatabase database = AccountDatabase(dataRoot);
                    ServiceRegistry bridged = AccountReadyStores(Path.Combine(dataRoot, "bridged"));
                    new ServiceCollection().AddActorAuthentication(bridged);
                    string createRefusal = string.Empty;
                    try
                    {
                        PasskeyAccountStore.Create(new PasskeyAccountStoreOptions { ActorStores = bridged, AccountDatabase = database });
                    }
                    catch (ArgumentException refused)
                    {
                        createRefusal = refused.Message;
                    }
                    bool bridgedHasNoAccounts = !bridged.Contains<IUserAccountService>();

                    ServiceRegistry accounts = PasskeyAccountStore.Create(new PasskeyAccountStoreOptions { ActorStores = AccountReadyStores(Path.Combine(dataRoot, "accounts")), AccountDatabase = database });
                    ServiceCollection services = new ServiceCollection();
                    string bridgeRefusal = string.Empty;
                    try
                    {
                        services.AddActorAuthentication(accounts);
                    }
                    catch (InvalidOperationException refused)
                    {
                        bridgeRefusal = refused.Message;
                    }
                    return new EitherOrderOutcome(createRefusal, bridgedHasNoAccounts, bridgeRefusal, services.Count, accounts.Contains<IUserAccountService>());
                }
                finally
                {
                    System.Data.SQLite.SQLiteConnection.ClearAllPools();
                    try
                    {
                        Remove(dataRoot);
                    }
                    catch (IOException)
                    {
                    }
                }
            })
            .TheTest
            .ShouldPass<EitherOrderOutcome>((because, outcome) =>
            {
                because.ItsTrue($"Create refuses a registry already bridged into actor authentication, admission off ({outcome.CreateRefusal})", outcome.CreateRefusal.Contains("bridged into actor authentication", StringComparison.Ordinal));
                because.ItsTrue("and binds no account services into it", outcome.BridgedHasNoAccounts);
                because.ItsTrue($"the bridge refuses a registry Create already made into an accounts store ({outcome.BridgeRefusal})", outcome.BridgeRefusal.Contains("passkey accounts", StringComparison.Ordinal));
                because.ItsTrue($"and copies nothing into the service collection ({outcome.ServicesAfterRefusal})", outcome.ServicesAfterRefusal == 0);
                because.ItsTrue("while the accounts store keeps its account services", outcome.AccountsStoreIntact);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static ServiceRegistry AccountReadyStores(string dataRoot)
    {
        // Admission off and actor authentication off: the only shape PasskeyAccountStore.Create accepts.
        return new ServiceRegistry().AddPersistentActorStores(
            new ActorStoreOptions { DataRoot = dataRoot, ServerName = "host.test", AdmitConfirmedActors = false },
            new ActorAuthenticationOptions { Enabled = false });
    }

    private static IDatabase AccountDatabase(string dataRoot)
    {
        string directory = Path.Combine(dataRoot, "db");
        Directory.CreateDirectory(directory);
        return new SQLiteDatabase(directory, "accounts");
    }

    private static string ServerNameRefusal(string dataRoot, string serverName)
    {
        try
        {
            new ServiceRegistry().AddPersistentActorStores(new ActorStoreOptions { DataRoot = dataRoot, ServerName = serverName, AdmitConfirmedActors = true }, ActorOptions());
            return "composed";
        }
        catch (ArgumentException refused)
        {
            return refused.Message;
        }
    }

    private static ServiceRegistry Compose(string dataRoot, ActorAuthenticationOptions? actorOptions = null)
    {
        return new ServiceRegistry().AddPersistentActorStores(StoreOptions(dataRoot), actorOptions ?? ActorOptions());
    }

    private static int InvocationStatusOf(Action call)
    {
        try
        {
            call();
            return 200;
        }
        catch (BamInvocationException refused)
        {
            return refused.StatusCode;
        }
    }

    private static ActorStoreOptions StoreOptions(string dataRoot)
    {
        return new ActorStoreOptions { DataRoot = dataRoot, ServerName = "host.test", AdmitConfirmedActors = true };
    }

    private static ActorAuthenticationOptions ActorOptions()
    {
        return new ActorAuthenticationOptions
        {
            Enabled = true,
            EnrolledActorAccess = BamAccess.Execute,
            ClientTokenAudience = Audience,
        };
    }

    private static byte[] ServerKey(string dataRoot)
    {
        return new FileNamedKeyStorage(Path.Combine(dataRoot, ActorStoreOptions.KeysDirectory)).GetNamedKey(ActorOptions().ServerKeyName) ?? Array.Empty<byte>();
    }

    internal static string NewDataRoot()
    {
        return Path.Combine(Path.GetTempPath(), "bam-pas-" + Guid.NewGuid().ToString("N"));
    }

    internal static void Remove(string dataRoot)
    {
        if (Directory.Exists(dataRoot))
        {
            Directory.Delete(dataRoot, recursive: true);
        }
    }

    private static int TokenStatusOf(Action call)
    {
        try
        {
            call();
            return 200;
        }
        catch (ActorAuthException refused)
        {
            return refused.StatusCode;
        }
    }

    /// <summary>A host composed with the two calls, on Kestrel over a loopback port. Shared with ActorEnrollmentClientShould.</summary>
    internal sealed class RunningHost : IDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http;
        private readonly List<ActorAuthRequestDecorator> _decorators = new List<ActorAuthRequestDecorator>();

        private RunningHost(WebApplication app)
        {
            _app = app;
            Address = new Uri(app.Urls.First());
            _http = new HttpClient { BaseAddress = Address };
        }

        public Uri Address { get; }

        public static RunningHost Start(string dataRoot, ActorAuthenticationOptions? actorOptions = null)
        {
            ServiceRegistry actorStores = Compose(dataRoot, actorOptions);
            ServiceRegistry services = new ServiceRegistry();
            services.For<TestInvocationService>().Use<TestInvocationService>();
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddActorAuthentication(actorStores);
            builder.Services.AddBamInvocation(services, new BamInvocationOptions { InvocableTypes = new[] { typeof(TestInvocationService) } });
            WebApplication app = builder.Build();
            app.UseRouting();
            app.UseActorAuthentication();
            app.MapActorEnrollment();
            app.MapActorToken();
            app.MapBamInvocation();
            app.StartAsync().GetAwaiter().GetResult();
            return new RunningHost(app);
        }

        public void Register(string handle, RsaPublicPrivateKeyPair rsa, EccKeyPair ecc)
        {
            int status = RegisterStatus(handle, rsa, ecc);
            if (status != 200)
            {
                throw new InvalidOperationException($"Registering {handle} answered {status}.");
            }
        }

        public int RegisterStatus(string handle, RsaPublicPrivateKeyPair rsa, EccKeyPair ecc)
        {
            ActorRegistrationRequest request = new ActorRegistrationRequest { KeySetHandle = handle, PublicRsaKeyPem = rsa.PublicKeyPem, PublicEccKeyPem = ecc.PublicPem };
            return (int)_http.PostAsJsonAsync("/actor/register", request).GetAwaiter().GetResult().StatusCode;
        }

        public void Confirm(string handle, RsaPublicPrivateKeyPair rsa)
        {
            HttpResponseMessage challenged = _http.PostAsJsonAsync("/actor/challenge", new ActorChallengeRequest { PersonHandle = handle }).GetAwaiter().GetResult();
            ActorChallengeResponse challenge = challenged.Content.ReadFromJsonAsync<ActorChallengeResponse>().GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("No challenge.");
            RsaPrivateKey privateKey = new RsaPrivateKey(rsa.GetAsymmetricCipherKeyPair().Private);
            byte[] signature = privateKey.Sign(Convert.FromBase64String(challenge.ChallengeBase64)).SignatureBytes;
            HttpResponseMessage confirmed = _http.PostAsJsonAsync("/actor/confirm", new ActorConfirmRequest { PersonHandle = handle, SignatureBase64 = Convert.ToBase64String(signature) }).GetAwaiter().GetResult();
            if (!confirmed.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Confirming {handle} answered {(int)confirmed.StatusCode}.");
            }
        }

        public BamClient<TestInvocationService> Client(string handle, EccKeyPair ecc, int proofVersion = 1, string? proofAudience = null)
        {
            return Client(handle, new PrivateKeyProvider(ecc.PrivateKey.Value), proofVersion, proofAudience);
        }

        public BamClient<TestInvocationService> Client(string handle, IPrivateKeyProvider eccKey, int proofVersion = 1, string? proofAudience = null)
        {
            ActorAuthRequestDecorator decorator = new ActorAuthRequestDecorator(
                eccKey,
                handle,
                Address,
                new ActorAuthRequestDecoratorOptions { Audience = Audience, ProofVersion = proofVersion, ProofAudience = proofAudience });
            _decorators.Add(decorator);
            return new BamClient<TestInvocationService>(new HostBinding(Address.Host, Address.Port)) { RequestDecorator = decorator };
        }

        public void Dispose()
        {
            foreach (ActorAuthRequestDecorator decorator in _decorators)
            {
                decorator.Dispose();
            }

            _http.Dispose();
            _app.StopAsync().GetAwaiter().GetResult();
            _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private sealed class FixedAdmission : IActorAdmission
    {
        public bool IsAdmitted(IActor actor, string? keyFingerprint)
        {
            return false;
        }
    }

    /// <summary>Names the thing under test in the test output.</summary>
    private sealed class MarkerNonceStore : IRequestProofNonceStore
    {
        public NonceClaimResult TryClaim(string scope, string nonce, DateTimeOffset expiresAt, DateTimeOffset now) => NonceClaimResult.Claimed;

        public ValueTask<NonceClaimResult> TryClaimAsync(string scope, string nonce, DateTimeOffset expiresAt, DateTimeOffset now, CancellationToken cancellationToken)
            => ValueTask.FromResult(NonceClaimResult.Claimed);
    }

    private sealed class ScriptedConfirmation : IAccountConfirmation
    {
        public bool Confirms { get; set; }

        public ConfirmationResult? LastResult { get; private set; }

        public ConfirmationChallenge CreateChallenge(string personHandle) => new ConfirmationChallenge { PersonHandle = personHandle, ChallengeBytes = new byte[] { 0 }, ExpiresUtc = DateTime.UtcNow.AddMinutes(5) };

        public ConfirmationResult VerifySignedChallenge(string personHandle, byte[] signedChallenge)
        {
            LastResult = new ConfirmationResult { Confirmed = Confirms };
            return LastResult;
        }
    }

    private sealed class MapResolver : IPublicKeySetResolver
    {
        private readonly Dictionary<string, PublicKeySetData> _byHandle = new Dictionary<string, PublicKeySetData>(StringComparer.Ordinal);

        public void Add(PublicKeySetData keySet) => _byHandle[keySet.KeySetHandle] = keySet;

        public PublicKeySetData? ResolveByHandle(string keySetHandle) => _byHandle.TryGetValue(keySetHandle, out PublicKeySetData? found) ? found : null;

        public PublicKeySetData? ResolveByKeyMaterial(string publicKeyPem) => null;

        public IEnumerable<PublicKeySetData> FindKeyMaterialClaims(PublicKeySetData candidate) => Array.Empty<PublicKeySetData>();
    }

    public sealed class StoresScenario
    {
    }

    private sealed record StoresOutcome(string FirstWho, int UnconfirmedTokenStatus, string AfterRestart, bool SameServerKey, int ReRegisterStatus);

    private sealed record ProofOutcome(string SignedForUs, int VersionOneStatus, int OtherAudienceStatus);

    private sealed record AdmissionOutcome(bool IsConfirmedAdmission, bool ReloadedConfirmed, bool NullAdmitted, bool StrangerAdmitted, bool RotationReplaces,
        bool ConfirmedKeyAdmitted, bool UnconfirmedKeyAdmitted, bool AdmissionFollowsRotation, int StoredRows);

    private sealed record RecordingOutcome(int RowsAfterRefusal, bool RecordedTheEccKey, int RowsAfterSuccess, int RowsWithoutEccKey, bool InnerResultReturned);

    private sealed record LayoutOutcome(bool KeySetRead, bool SameServerKey, bool ProfilesUsed, bool KeysOutside, bool DefaultsUnchanged);

    private sealed record AllowlistOutcome(bool Refused, string Message);

    private sealed record ServerNameOutcome(string Colon, string Lookalike, bool DataRootUntouched, string Valid);

    private sealed record EitherOrderOutcome(string CreateRefusal, bool BridgedHasNoAccounts, string BridgeRefusal, int ServicesAfterRefusal, bool AccountsStoreIntact);

    private sealed record ClaimOutcome(ActorStoresUse? BeforeBridge, ActorStoresUse? AfterBridge, bool SecondBridgeAllowed, string Refusal, int ServicesAfterRefusal, ActorStoresUse? AccountsUse);

    private sealed record HostChoiceOutcome(bool HostAdmissionKept, bool HalfKeyRefused, bool NonceStoreKept, bool AdmissionBridged);
}
