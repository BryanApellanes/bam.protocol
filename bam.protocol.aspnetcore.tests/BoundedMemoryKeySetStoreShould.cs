using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Bam.DependencyInjection;
using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using Bam.Protocol.Server;
using Bam.Test;
using Bam.UserAccounts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// Pins the in-memory, bounded key-set store and named-key storage (bam.protocol#119): capacity, expiry, removal,
/// the registrar's admission rules, thread safety, and a running host that registers, issues a token and serves a
/// proof-signed call on these stores alone.
/// </summary>
[UnitTestMenu("Bounded Memory Key Set Store Should", Selector = "bmks")]
public class BoundedMemoryKeySetStoreShould : UnitTestMenuContainer
{
    private const string Audience = "https://host.test";
    private const string JsonType = "application/json";
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public void RegisterAnEccOnlyKeySetAndResolveItByHandleAndKey()
    {
        When.A<BoundedMemoryKeySetStoreShould>("registers an ECC-only key set and resolves it",
            (test) =>
            {
                EccKeyPair pair = TestKeys.NewEcc();
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(null, new FixedClock(Start));
                PublicKeySetData registered = store.Register(new PublicKeySetData { KeySetHandle = "ada", PublicRsaKey = string.Empty, PublicEccKey = pair.PublicPem, RevokedUtc = Start.UtcDateTime, Created = DateTime.MinValue });
                registered.PublicEccKey = "changed by the caller";
                PublicKeySetData? byHandle = store.ResolveByHandle("ada");
                PublicKeySetData? byKey = store.ResolveByKeyMaterial(pair.PublicPem);
                return new RegisterOutcome(byHandle, byKey, store.ResolveByHandle("Ada"), PublicKeyFingerprint.Of(pair.PublicPem), pair.PublicPem, store.Count);
            })
            .TheTest
            .ShouldPass<RegisterOutcome>((because, outcome) =>
            {
                because.ItsTrue("the handle resolves to the registered key", outcome.ByHandle?.PublicEccKey == outcome.Pem);
                because.ItsTrue("the key resolves to the handle", outcome.ByKey?.KeySetHandle == "ada");
                because.ItsTrue("the ECC fingerprint is stamped with the canonical fingerprint /actor/token returns", outcome.ByHandle?.PublicEccKeyFingerprint == outcome.Fingerprint && outcome.Fingerprint != null);
                because.ItsTrue("a caller-supplied revocation and creation time are replaced", outcome.ByHandle?.RevokedUtc == null && outcome.ByHandle?.Created == Start.UtcDateTime);
                because.ItsTrue("handles are case-sensitive", outcome.OtherCase == null);
                because.ItsTrue("the store holds one key set", outcome.Count == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseWhatTheRegistrarRefuses()
    {
        When.A<BoundedMemoryKeySetStoreShould>("registers a taken handle, a claimed key, bad keys and a blank handle",
            (test) =>
            {
                EccKeyPair pair = TestKeys.NewEcc();
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(null, new FixedClock(Start));
                store.Register(Ecc("ada", pair));
                List<string> refusals = new List<string>
                {
                    Refusal(() => store.Register(Ecc("ada", TestKeys.NewEcc()))),
                    Refusal(() => store.Register(Ecc("bob", pair))),
                    Refusal(() => store.Register(new PublicKeySetData { KeySetHandle = "cy", PublicRsaKey = string.Empty, PublicEccKey = string.Empty })),
                    Refusal(() => store.Register(new PublicKeySetData { KeySetHandle = "cy", PublicRsaKey = string.Empty, PublicEccKey = "not a key" })),
                    Refusal(() => store.Register(new PublicKeySetData { KeySetHandle = "cy", PublicRsaKey = TestKeys.NewEcc().PublicPem, PublicEccKey = string.Empty })),
                    Refusal(() => store.Register(Ecc(" ", TestKeys.NewEcc()))),
                    Refusal(() => store.Rotate(Ecc("ada", TestKeys.NewEcc()), Array.Empty<byte>())),
                };
                return new RefusalOutcome(refusals, store.ResolveByHandle("ada")?.PublicEccKey == pair.PublicPem, store.Count);
            })
            .TheTest
            .ShouldPass<RefusalOutcome>((because, outcome) =>
            {
                because.ItsTrue("refusals: " + string.Join(", ", outcome.Refusals), outcome.Refusals.SequenceEqual(new[]
                {
                    nameof(PublicKeySetConflictException),
                    nameof(PublicKeySetKeyMaterialConflictException),
                    nameof(InvalidPublicKeySetException),
                    nameof(InvalidPublicKeySetException),
                    nameof(InvalidPublicKeySetException),
                    nameof(ArgumentException),
                    nameof(InvalidKeySetRotationException),
                }));
                because.ItsTrue("the first registration is unchanged", outcome.FirstUnchanged);
                because.ItsTrue("nothing else was stored", outcome.Count == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefusePastCapacityUntilAKeySetGoes()
    {
        When.A<BoundedMemoryKeySetStoreShould>("fills a store of two, then removes one",
            (test) =>
            {
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { Capacity = 2 }, new FixedClock(Start));
                store.Register(Ecc("a", TestKeys.NewEcc()));
                store.Register(Ecc("b", TestKeys.NewEcc()));
                string full = Refusal(() => store.Register(Ecc("c", TestKeys.NewEcc())));
                int capacity = 0;
                try
                {
                    store.Register(Ecc("c", TestKeys.NewEcc()));
                }
                catch (KeySetCapacityExceededException exception)
                {
                    capacity = exception.Capacity;
                }
                bool removed = store.Remove("a");
                string afterRemove = Refusal(() => store.Register(Ecc("c", TestKeys.NewEcc())));
                return new CapacityOutcome(full, capacity, removed, afterRemove, store.Count);
            })
            .TheTest
            .ShouldPass<CapacityOutcome>((because, outcome) =>
            {
                because.ItsTrue("the third registration is refused for capacity: " + outcome.Full, outcome.Full == nameof(KeySetCapacityExceededException));
                because.ItsTrue("the refusal is a registration refusal the endpoint already catches", typeof(KeySetRegistrationException).IsAssignableFrom(typeof(KeySetCapacityExceededException)));
                because.ItsTrue("the refusal carries the capacity", outcome.Capacity == 2);
                because.ItsTrue("removing one makes room: " + outcome.AfterRemove, outcome.Removed && outcome.AfterRemove == "registered" && outcome.Count == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ForgetAKeySetOnceItsLifetimeHasPassed()
    {
        When.A<BoundedMemoryKeySetStoreShould>("registers a key set and moves the clock past its lifetime",
            (test) =>
            {
                FixedClock clock = new FixedClock(Start);
                EccKeyPair pair = TestKeys.NewEcc();
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { Capacity = 1, KeySetLifetime = TimeSpan.FromMinutes(15) }, clock);
                store.Register(Ecc("ada", pair));
                clock.Now = Start.AddMinutes(15).AddTicks(-1);
                bool liveJustBefore = store.ResolveByHandle("ada") != null;
                string fullJustBefore = Refusal(() => store.Register(Ecc("bob", TestKeys.NewEcc())));
                clock.Now = Start.AddMinutes(15);
                bool handleGone = store.ResolveByHandle("ada") == null;
                bool keyGone = store.ResolveByKeyMaterial(pair.PublicPem) == null;
                bool claimsGone = !store.FindKeyMaterialClaims(Ecc("other", pair)).Any();
                int countAfter = store.Count;
                string again = Refusal(() => store.Register(Ecc("ada", pair)));
                return new ExpiryOutcome(liveJustBefore, fullJustBefore, handleGone, keyGone, claimsGone, countAfter, again);
            })
            .TheTest
            .ShouldPass<ExpiryOutcome>((because, outcome) =>
            {
                because.ItsTrue("it resolves until the last tick of its lifetime", outcome.LiveJustBefore);
                because.ItsTrue("and still holds its place: " + outcome.FullJustBefore, outcome.FullJustBefore == nameof(KeySetCapacityExceededException));
                because.ItsTrue("at the end of its lifetime neither its handle, its key nor a material claim resolves", outcome.HandleGone && outcome.KeyGone && outcome.ClaimsGone);
                because.ItsTrue("and it no longer counts", outcome.CountAfter == 0);
                because.ItsTrue("the handle and key can register again: " + outcome.Again, outcome.Again == "registered");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverResolveARemovedKeySet()
    {
        When.A<BoundedMemoryKeySetStoreShould>("removes a key set, twice",
            (test) =>
            {
                EccKeyPair pair = TestKeys.NewEcc();
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(null, new FixedClock(Start));
                store.Register(Ecc("ada", pair));
                bool first = store.Remove("ada");
                bool second = store.Remove("ada");
                bool unknown = store.Remove("nobody") || store.Remove(string.Empty);
                bool gone = store.ResolveByHandle("ada") == null && store.Resolve("ada") == null && store.ResolveByKeyMaterial(pair.PublicPem) == null;
                string again = Refusal(() => store.Register(Ecc("bob", pair)));
                return new RemoveOutcome(first, second, unknown, gone, again);
            })
            .TheTest
            .ShouldPass<RemoveOutcome>((because, outcome) =>
            {
                because.ItsTrue("the first remove removes it, a second finds nothing", outcome.First && !outcome.Second && !outcome.Unknown);
                because.ItsTrue("a removed key set never resolves", outcome.Gone);
                because.ItsTrue("its key may register under another handle: " + outcome.Again, outcome.Again == "registered");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AdmitExactlyCapacityUnderConcurrentRegistration()
    {
        When.A<BoundedMemoryKeySetStoreShould>("registers 200 handles from many threads into a store of 50 while resolving",
            (test) =>
            {
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { Capacity = 50 }, new FixedClock(Start));
                List<EccKeyPair> pairs = Enumerable.Range(0, 200).Select(_ => TestKeys.NewEcc()).ToList();
                int registered = 0;
                int full = 0;
                int other = 0;
                int resolvedWrong = 0;
                Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 16 }, index =>
                {
                    try
                    {
                        store.Register(Ecc("h" + index, pairs[index]));
                        Interlocked.Increment(ref registered);
                    }
                    catch (KeySetCapacityExceededException)
                    {
                        Interlocked.Increment(ref full);
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref other);
                    }

                    PublicKeySetData? resolved = store.ResolveByHandle("h" + index);
                    if (resolved != null && resolved.PublicEccKey != pairs[index].PublicPem)
                    {
                        Interlocked.Increment(ref resolvedWrong);
                    }
                });
                return new ConcurrencyOutcome(registered, full, other, resolvedWrong, store.Count);
            })
            .TheTest
            .ShouldPass<ConcurrencyOutcome>((because, outcome) =>
            {
                because.ItsTrue($"exactly 50 were admitted and 150 refused for capacity ({outcome.Registered} admitted, {outcome.Full} full, {outcome.Other} other)", outcome.Registered == 50 && outcome.Full == 150 && outcome.Other == 0);
                because.ItsTrue("no resolve returned another handle's key", outcome.ResolvedWrong == 0);
                because.ItsTrue("the store holds 50", outcome.Count == 50);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseBoundsThatCannotHold()
    {
        When.A<BoundedMemoryKeySetStoreShould>("creates stores with a capacity of 0 and a lifetime of 0",
            (test) => new List<string>
            {
                Refusal(() => new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { Capacity = 0 })),
                Refusal(() => new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { KeySetLifetime = TimeSpan.Zero })),
                Refusal(() => new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { MaxHandleLength = 0 })),
                Refusal(() => new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { MaxKeyLength = 0 })),
                Refusal(() => new ServiceCollection().AddInMemoryActorStores(new ActorAuthenticationOptions(), new BoundedMemoryKeySetStoreOptions { Capacity = 0 })),
                Refusal(() => new BoundedMemoryKeySetStore()),
            })
            .TheTest
            .ShouldPass<List<string>>((because, refusals) =>
            {
                because.ItsTrue("bad bounds are refused, at registration time too, and the defaults are accepted: " + string.Join(", ", refusals),
                    refusals.SequenceEqual(new[] { nameof(ArgumentOutOfRangeException), nameof(ArgumentOutOfRangeException), nameof(ArgumentOutOfRangeException), nameof(ArgumentOutOfRangeException), nameof(ArgumentOutOfRangeException), "registered" }));
                because.ItsTrue("the defaults are 1000, 30 minutes, 256 characters and 16 KB",
                    BoundedMemoryKeySetStoreOptions.DefaultCapacity == 1000 && BoundedMemoryKeySetStoreOptions.DefaultKeySetLifetime == TimeSpan.FromMinutes(30)
                    && BoundedMemoryKeySetStoreOptions.DefaultMaxHandleLength == 256 && BoundedMemoryKeySetStoreOptions.DefaultMaxKeyLength == 16 * 1024);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepNamedKeysApartFromTheCallersArrays()
    {
        When.A<BoundedMemoryKeySetStoreShould>("saves a key, clears the caller's array, and changes the returned one",
            (test) =>
            {
                MemoryNamedKeyStorage keys = new MemoryNamedKeyStorage();
                byte[] saved = new byte[] { 1, 2, 3 };
                bool accepted = keys.SaveNamedKey("k", saved);
                Array.Clear(saved);
                byte[]? first = keys.GetNamedKey("k");
                first![0] = 9;
                byte[]? second = keys.GetNamedKey("k");
                string blankName = Refusal(() => keys.SaveNamedKey(" ", new byte[] { 1 }));
                return new NamedKeyOutcome(accepted, second, keys.GetNamedKey("missing") == null && keys.GetNamedKey(string.Empty) == null, blankName);
            })
            .TheTest
            .ShouldPass<NamedKeyOutcome>((because, outcome) =>
            {
                because.ItsTrue("the stored key is unaffected by either array", outcome.Accepted && outcome.Stored != null && outcome.Stored.SequenceEqual(new byte[] { 1, 2, 3 }));
                because.ItsTrue("a missing name gives null", outcome.MissingIsNull);
                because.ItsTrue("a blank name is refused: " + outcome.BlankName, outcome.BlankName == nameof(ArgumentException));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ServeRegistrationTokenAndAProvedCallOnTheInMemoryStoresAlone()
    {
        When.A<BoundedMemoryKeySetStoreShould>("runs a host on the in-memory stores: register ECC-only, token, proved call, then a taken handle and a full store",
            (test) => RunAsync(async (host, clock) =>
            {
                EccKeyPair pair = TestKeys.NewEcc();
                string body = "{\"KeySetHandle\":\"ada\",\"PublicRsaKeyPem\":\"\",\"PublicEccKeyPem\":" + Quote(pair.PublicPem) + "}";
                Answer registered = await host.PostAsync("/actor/register", body, null);
                Answer issued = await host.PostAsync("/actor/token", "{\"ClientToken\":" + Quote(ClientToken(pair, "ada")) + "}", null);
                string token = Regex.Match(issued.Body, "\"token\":\"([^\"]+)\"").Groups[1].Value;
                string fingerprint = Regex.Match(issued.Body, "\"keyFingerprint\":\"([^\"]+)\"").Groups[1].Value;
                Answer proved = await host.SendAsync("/things", "{}", token, pair);
                Answer taken = await host.PostAsync("/actor/register", "{\"KeySetHandle\":\"ada\",\"PublicRsaKeyPem\":\"\",\"PublicEccKeyPem\":" + Quote(TestKeys.NewEcc().PublicPem) + "}", null);
                Answer second = await host.PostAsync("/actor/register", "{\"KeySetHandle\":\"bob\",\"PublicRsaKeyPem\":\"\",\"PublicEccKeyPem\":" + Quote(TestKeys.NewEcc().PublicPem) + "}", null);
                Answer full = await host.PostAsync("/actor/register", "{\"KeySetHandle\":\"cy\",\"PublicRsaKeyPem\":\"\",\"PublicEccKeyPem\":" + Quote(TestKeys.NewEcc().PublicPem) + "}", null);
                Answer challenge = await host.PostAsync("/actor/challenge", "{\"PersonHandle\":\"ada\"}", null);
                Answer confirm = await host.PostAsync("/actor/confirm", "{\"PersonHandle\":\"ada\",\"SignatureBase64\":\"AAAA\"}", null);
                clock.Now = clock.Now.AddMinutes(15);
                Answer expired = await host.SendAsync("/things", "{}", token, pair);
                Answer afterExpiry = await host.PostAsync("/actor/register", "{\"KeySetHandle\":\"ada\",\"PublicRsaKeyPem\":\"\",\"PublicEccKeyPem\":" + Quote(pair.PublicPem) + "}", null);
                return new PipelineOutcome(registered, issued, fingerprint, PublicKeyFingerprint.Of(pair.PublicPem) ?? string.Empty, proved, taken, second, full, challenge, confirm, expired, afterExpiry);
            }))
            .TheTest
            .ShouldPass<PipelineOutcome>((because, outcome) =>
            {
                because.ItsTrue("an ECC-only registration is accepted: " + outcome.Registered, outcome.Registered.Status == 200);
                because.ItsTrue("a token is issued without confirmation: " + outcome.Issued, outcome.Issued.Status == 200);
                because.ItsTrue("the token's fingerprint is the key's canonical fingerprint", outcome.TokenFingerprint == outcome.KeyFingerprint && outcome.KeyFingerprint.Length == 64);
                because.ItsTrue("the proof-signed call is served: " + outcome.Proved, outcome.Proved.Status == 200 && outcome.Proved.Body == "done");
                because.ItsTrue("a taken handle is the generic 400: " + outcome.Taken, outcome.Taken.Status == 400 && outcome.Taken.Body.Contains("Registration was not accepted.", StringComparison.Ordinal));
                because.ItsTrue("the second handle fills the store of two: " + outcome.Second, outcome.Second.Status == 200);
                because.ItsTrue("a full store is 429 with the capacity message: " + outcome.Full,
                    outcome.Full.Status == 429 && outcome.Full.ContentType.StartsWith(JsonType, StringComparison.Ordinal) && outcome.Full.Body.Contains(ActorEnrollmentEndpoints.CapacityMessage, StringComparison.Ordinal));
                because.ItsTrue("and Retry-After is the time until the earliest key set expires: " + outcome.Full.RetryAfter, outcome.Full.RetryAfter == "900");
                because.ItsTrue("once the key set's lifetime passes, its token is refused: " + outcome.Expired, outcome.Expired.Status == 401);
                because.ItsTrue("and the handle and key register again: " + outcome.AfterExpiry, outcome.AfterExpiry.Status == 200);
                because.ItsTrue("with no confirmation registered by the host, /actor/challenge still answers: " + outcome.Challenge, outcome.Challenge.Status == 200);
                because.ItsTrue("and /actor/confirm is the generic 401: " + outcome.Confirm, outcome.Confirm.Status == 401 && outcome.Confirm.Body.Contains("Confirmation was not accepted.", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void WireTheSameStoresIntoAServiceRegistry()
    {
        When.A<BoundedMemoryKeySetStoreShould>("adds the in-memory stores to a ServiceRegistry, with and without a confirmation flow already registered",
            (test) =>
            {
                ActorAuthenticationOptions options = new ActorAuthenticationOptions();
                ServiceRegistry registry = new ServiceRegistry();
                registry.AddInMemoryActorStores(options, new BoundedMemoryKeySetStoreOptions { Capacity = 3 });
                BoundedMemoryKeySetStore store = registry.Get<BoundedMemoryKeySetStore>();
                bool oneInstance = ReferenceEquals(store, registry.Get<IPublicKeySetResolver>()) && ReferenceEquals(store, registry.Get<IPublicKeySetRegistrar>());
                byte[]? serverKey = registry.Get<INamedKeyStorage>().GetNamedKey(options.ServerKeyName);
                IAccountConfirmation confirmation = registry.Get<IAccountConfirmation>();
                bool refuses = !confirmation.VerifySignedChallenge("ada", new byte[] { 1 }).Confirmed;

                FakeAccountConfirmation hosts = new FakeAccountConfirmation(Array.Empty<byte>());
                ServiceRegistry withOwn = new ServiceRegistry();
                withOwn.For<IAccountConfirmation>().UseSingleton<IAccountConfirmation>(hosts);
                withOwn.AddInMemoryActorStores(options);
                bool keptOwn = ReferenceEquals(hosts, withOwn.Get<IAccountConfirmation>());
                return new RegistryOutcome(oneInstance, store.Options.Capacity, serverKey != null && serverKey.Length > 0, confirmation is RefusingAccountConfirmation && refuses, keptOwn);
            })
            .TheTest
            .ShouldPass<RegistryOutcome>((because, outcome) =>
            {
                because.ItsTrue("one store serves as resolver and registrar", outcome.OneInstance);
                because.ItsTrue("the store options are the ones passed", outcome.Capacity == 3);
                because.ItsTrue("a server key is generated under the server key name", outcome.HasServerKey);
                because.ItsTrue("the refusing confirmation is registered when the host has none", outcome.Refusing);
                because.ItsTrue("a host's own confirmation is kept", outcome.KeptOwn);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverConfirmWithTheRefusingConfirmation()
    {
        When.A<BoundedMemoryKeySetStoreShould>("creates a refusing challenge and verifies a signature",
            (test) =>
            {
                RefusingAccountConfirmation confirmation = new RefusingAccountConfirmation(new FixedClock(Start));
                ConfirmationChallenge first = confirmation.CreateChallenge("ada");
                ConfirmationChallenge second = confirmation.CreateChallenge("ada");
                ConfirmationResult result = confirmation.VerifySignedChallenge("ada", first.ChallengeBytes);
                return new ConfirmationOutcome(first.ChallengeBytes.Length, !first.ChallengeBytes.SequenceEqual(second.ChallengeBytes), first.ExpiresUtc == Start.UtcDateTime, result.Confirmed);
            })
            .TheTest
            .ShouldPass<ConfirmationOutcome>((because, outcome) =>
            {
                because.ItsTrue("each challenge is 32 random bytes", outcome.Length == 32 && outcome.Differ);
                because.ItsTrue("and has already expired", outcome.AlreadyExpired);
                because.ItsTrue("nothing is ever confirmed", !outcome.Confirmed);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnOversizedHandleOrKeyBeforeStoringIt()
    {
        When.A<BoundedMemoryKeySetStoreShould>("registers a long handle, and a valid key padded before and after, against small limits",
            (test) =>
            {
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { MaxHandleLength = 8, MaxKeyLength = 1024 }, new FixedClock(Start));
                EccKeyPair pair = TestKeys.NewEcc();
                List<string> refusals = new List<string>
                {
                    Refusal(() => store.Register(Ecc("ninechars", TestKeys.NewEcc()))),
                    Refusal(() => store.Register(EccPem("padded", pair.PublicPem + new string('\n', 2000)))),
                    Refusal(() => store.Register(EccPem("lead", new string('x', 2000) + pair.PublicPem))),
                    Refusal(() => store.Register(new PublicKeySetData { KeySetHandle = "rsa", PublicRsaKey = new string('x', 1025), PublicEccKey = pair.PublicPem })),
                };
                int countAfterRefusals = store.Count;
                string atLimit = Refusal(() => store.Register(Ecc("eightchr", pair)));
                return new OversizeOutcome(refusals, countAfterRefusals, atLimit, store.ResolveByHandle("eightchr")?.PublicEccKey.Length ?? 0, pair.PublicPem.Length);
            })
            .TheTest
            .ShouldPass<OversizeOutcome>((because, outcome) =>
            {
                because.ItsTrue("a long handle, a padded key either side and a long RSA slot are each refused as invalid: " + string.Join(", ", outcome.Refusals),
                    outcome.Refusals.All(refusal => refusal == nameof(InvalidPublicKeySetException)));
                because.ItsTrue("nothing over a limit is stored", outcome.CountAfterRefusals == 0);
                because.ItsTrue("a handle at the limit with an ordinary key registers, stored at its own length: " + outcome.AtLimit, outcome.AtLimit == "registered" && outcome.StoredKeyLength == outcome.OrdinaryKeyLength);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AnswerAFullStoreTheSameWhateverTheHandleOrKey()
    {
        When.A<BoundedMemoryKeySetStoreShould>("fills a store of one, then registers a taken handle, a claimed key and a free handle",
            (test) =>
            {
                FixedClock clock = new FixedClock(Start);
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { Capacity = 1, KeySetLifetime = TimeSpan.FromMinutes(15) }, clock);
                EccKeyPair pair = TestKeys.NewEcc();
                store.Register(Ecc("ada", pair));
                clock.Now = Start.AddMinutes(5);
                List<string> refusals = new List<string>
                {
                    Refusal(() => store.Register(Ecc("ada", TestKeys.NewEcc()))),
                    Refusal(() => store.Register(Ecc("bob", pair))),
                    Refusal(() => store.Register(Ecc("cy", TestKeys.NewEcc()))),
                };
                TimeSpan? retryAfter = null;
                try
                {
                    store.Register(Ecc("di", TestKeys.NewEcc()));
                }
                catch (KeySetCapacityExceededException exception)
                {
                    retryAfter = exception.RetryAfter;
                }
                return new FullStoreOutcome(refusals, retryAfter);
            })
            .TheTest
            .ShouldPass<FullStoreOutcome>((because, outcome) =>
            {
                because.ItsTrue("a full store refuses a taken handle, a claimed key and a free handle alike, for capacity: " + string.Join(", ", outcome.Refusals),
                    outcome.Refusals.All(refusal => refusal == nameof(KeySetCapacityExceededException)));
                because.ItsTrue("the refusal says when the earliest key set expires: " + outcome.RetryAfter, outcome.RetryAfter == TimeSpan.FromMinutes(10));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void TreatAReEncodedKeyAsTheSameKey()
    {
        When.A<BoundedMemoryKeySetStoreShould>("registers a key, then the same key with its line endings flipped under another handle",
            (test) =>
            {
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions(), new FixedClock(Start));
                EccKeyPair pair = TestKeys.NewEcc();
                // Flip the line endings, whichever the platform wrote.
                string crlf = pair.PublicPem.Contains("\r\n", StringComparison.Ordinal)
                    ? pair.PublicPem.Replace("\r\n", "\n", StringComparison.Ordinal)
                    : pair.PublicPem.Replace("\n", "\r\n", StringComparison.Ordinal);
                store.Register(Ecc("ada", pair));
                string again = Refusal(() => store.Register(EccPem("bob", crlf)));
                string? resolved = store.ResolveByKeyMaterial(crlf)?.KeySetHandle;
                List<string> claims = store.FindKeyMaterialClaims(EccPem("bob", crlf)).Select(claim => claim.KeySetHandle).ToList();
                return new ReEncodedOutcome(crlf != pair.PublicPem, again, resolved, claims);
            })
            .TheTest
            .ShouldPass<ReEncodedOutcome>((because, outcome) =>
            {
                because.ItsTrue("the re-encoding differs as text", outcome.Differs);
                because.ItsTrue("it conflicts with the stored key: " + outcome.Again, outcome.Again == nameof(PublicKeySetKeyMaterialConflictException));
                because.ItsTrue("and resolves, and is claimed, as the stored handle", outcome.Resolved == "ada" && outcome.Claims.SequenceEqual(new[] { "ada" }));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NumberKeySetsItselfAndOrderClaimsByCreationThenId()
    {
        When.A<BoundedMemoryKeySetStoreShould>("registers two key sets at one instant, one with a caller-supplied id, then finds both as claims",
            (test) =>
            {
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions(), new FixedClock(Start));
                EccKeyPair first = TestKeys.NewEcc();
                EccKeyPair second = TestKeys.NewEcc();
                PublicKeySetData withId = Ecc("ada", first);
                withId.Id = 999;
                ulong firstId = store.Register(withId).Id;
                ulong secondId = store.Register(Ecc("bob", second)).Id;
                // The candidate lists the later key first, so the order comes from the sort, not the lookup.
                List<string> claims = store.FindKeyMaterialClaims(new PublicKeySetData { KeySetHandle = "cy", PublicRsaKey = second.PublicPem, PublicEccKey = first.PublicPem })
                    .Select(claim => claim.KeySetHandle).ToList();
                return new NumberingOutcome(firstId, secondId, store.ResolveByHandle("ada")?.Id ?? 0, claims);
            })
            .TheTest
            .ShouldPass<NumberingOutcome>((because, outcome) =>
            {
                because.ItsTrue("the store numbers key sets itself, ignoring the caller's id", outcome.FirstId == 1 && outcome.SecondId == 2 && outcome.StoredFirstId == 1);
                because.ItsTrue("claims made at one instant come back in id order: " + string.Join(", ", outcome.Claims), outcome.Claims.SequenceEqual(new[] { "ada", "bob" }));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepAKeySetWhoseLifetimeTheClockCannotAdd()
    {
        When.A<BoundedMemoryKeySetStoreShould>("registers with a lifetime of TimeSpan.MaxValue and moves the clock a century on",
            (test) =>
            {
                FixedClock clock = new FixedClock(Start);
                BoundedMemoryKeySetStore store = new BoundedMemoryKeySetStore(new BoundedMemoryKeySetStoreOptions { KeySetLifetime = TimeSpan.MaxValue }, clock);
                string registered = Refusal(() => store.Register(Ecc("ada", TestKeys.NewEcc())));
                clock.Now = Start.AddYears(100);
                return new LongLifetimeOutcome(registered, store.ResolveByHandle("ada") != null);
            })
            .TheTest
            .ShouldPass<LongLifetimeOutcome>((because, outcome) =>
            {
                because.ItsTrue("the registration succeeds rather than overflowing: " + outcome.Registered, outcome.Registered == "registered");
                because.ItsTrue("and the key set still resolves", outcome.StillResolves);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static PublicKeySetData Ecc(string handle, EccKeyPair pair)
    {
        return EccPem(handle, pair.PublicPem);
    }

    private static PublicKeySetData EccPem(string handle, string publicPem)
    {
        return new PublicKeySetData { KeySetHandle = handle, PublicRsaKey = string.Empty, PublicEccKey = publicPem };
    }

    private static string Refusal(Action action)
    {
        try
        {
            action();
            return "registered";
        }
        catch (Exception exception)
        {
            return exception.GetType().Name;
        }
    }

    private static string Quote(string value)
    {
        return System.Text.Json.JsonSerializer.Serialize(value);
    }

    private static string ClientToken(EccKeyPair pair, string handle)
    {
        BamJwtToken token = new BamJwtToken(Guid.NewGuid().ToString("N"), handle, "client", TimeSpan.FromMinutes(2)) { Audience = Audience };
        return token.Encode(pair.PrivateKey.Value);
    }

    private static T RunAsync<T>(Func<PipelineHost, FixedClock, Task<T>> calls)
    {
        return RunCoreAsync(calls).GetAwaiter().GetResult();
    }

    private static async Task<T> RunCoreAsync<T>(Func<PipelineHost, FixedClock, Task<T>> calls)
    {
        // The store's clock only: the token and proof checks keep the real clock, so proofs signed now stay fresh.
        FixedClock clock = new FixedClock(DateTimeOffset.UtcNow);
        ActorAuthenticationOptions options = new ActorAuthenticationOptions { Enabled = true, OpenEnrollment = true, ClientTokenAudience = Audience };
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddInMemoryActorStores(options, new BoundedMemoryKeySetStoreOptions { Capacity = 2, KeySetLifetime = TimeSpan.FromMinutes(15) }, clock);
        builder.Services.AddActorAuthentication(options);
        WebApplication app = builder.Build();
        app.UseRouting();
        app.UseActorAuthentication();
        app.MapActorEnrollment();
        app.MapActorToken();
        app.MapPost("/things", () => Results.Text("done"))
            .WithMetadata(new RequiredAccessAttribute(BamAccess.Execute))
            .AddEndpointFilter<RequestProofEndpointFilter>();
        await app.StartAsync();
        try
        {
            using HttpClient client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return await calls(new PipelineHost(client), clock);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed record Answer(int Status, string ContentType, string Body, string? RetryAfter);

    private sealed record RegisterOutcome(PublicKeySetData? ByHandle, PublicKeySetData? ByKey, PublicKeySetData? OtherCase, string? Fingerprint, string Pem, int Count);

    private sealed record RefusalOutcome(List<string> Refusals, bool FirstUnchanged, int Count);

    private sealed record CapacityOutcome(string Full, int Capacity, bool Removed, string AfterRemove, int Count);

    private sealed record ExpiryOutcome(bool LiveJustBefore, string FullJustBefore, bool HandleGone, bool KeyGone, bool ClaimsGone, int CountAfter, string Again);

    private sealed record RemoveOutcome(bool First, bool Second, bool Unknown, bool Gone, string Again);

    private sealed record ConcurrencyOutcome(int Registered, int Full, int Other, int ResolvedWrong, int Count);

    private sealed record RegistryOutcome(bool OneInstance, int Capacity, bool HasServerKey, bool Refusing, bool KeptOwn);

    private sealed record ConfirmationOutcome(int Length, bool Differ, bool AlreadyExpired, bool Confirmed);

    private sealed record NamedKeyOutcome(bool Accepted, byte[]? Stored, bool MissingIsNull, string BlankName);

    private sealed record PipelineOutcome(Answer Registered, Answer Issued, string TokenFingerprint, string KeyFingerprint, Answer Proved, Answer Taken, Answer Second, Answer Full, Answer Challenge, Answer Confirm, Answer Expired, Answer AfterExpiry);

    private sealed record OversizeOutcome(List<string> Refusals, int CountAfterRefusals, string AtLimit, int StoredKeyLength, int OrdinaryKeyLength);

    private sealed record FullStoreOutcome(List<string> Refusals, TimeSpan? RetryAfter);

    private sealed record ReEncodedOutcome(bool Differs, string Again, string? Resolved, List<string> Claims);

    private sealed record NumberingOutcome(ulong FirstId, ulong SecondId, ulong StoredFirstId, List<string> Claims);

    private sealed record LongLifetimeOutcome(string Registered, bool StillResolves);

    private sealed class PipelineHost
    {
        private readonly HttpClient _client;

        internal PipelineHost(HttpClient client)
        {
            _client = client;
        }

        internal Task<Answer> PostAsync(string path, string body, string? bearer)
        {
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(JsonType);
            if (bearer is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
            }
            return ReadAsync(request);
        }

        internal Task<Answer> SendAsync(string path, string body, string bearer, EccKeyPair prover)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(bytes) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(JsonType);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
            RequestProofSigner.Sign(new PrivateKeyProvider(prover.PrivateKey.Value), "POST", new Uri(_client.BaseAddress!, path), bytes, DateTimeOffset.UtcNow).ApplyTo(request);
            return ReadAsync(request);
        }

        private async Task<Answer> ReadAsync(HttpRequestMessage request)
        {
            using HttpResponseMessage response = await _client.SendAsync(request);
            string? retryAfter = response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values) ? values.FirstOrDefault() : null;
            return new Answer((int)response.StatusCode, response.Content.Headers.ContentType?.ToString() ?? string.Empty, await response.Content.ReadAsStringAsync(), retryAfter);
        }
    }
}
