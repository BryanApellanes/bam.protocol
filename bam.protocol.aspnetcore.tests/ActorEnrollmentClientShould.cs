using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.AspNetCore;
using Bam.Protocol.Client;
using Bam.Protocol.Client.Enrollment;
using Bam.Test;
using Bam.UserAccounts;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>Covers <see cref="ActorEnrollmentClient"/> and <see cref="ActorKeys"/> (bam.protocol#117).</summary>
[UnitTestMenu("ActorEnrollmentClient should", Selector = "aec")]
public class ActorEnrollmentClientShould
{
    [UnitTest]
    public void EnrollAnActorThatCanThenCallTheHost()
    {
        When.A<ActorEnrollmentClientShould>("enrolls ada against a running host with persistent stores, then invokes as ada",
            () => this,
            _ =>
            {
                string dataRoot = PersistentActorStoresShould.NewDataRoot();
                try
                {
                    using (PersistentActorStoresShould.RunningHost host = PersistentActorStoresShould.RunningHost.Start(dataRoot))
                    using (ActorKeys keys = ActorKeys.Generate(RsaKeyLength._2048))
                    using (ActorEnrollmentClient client = new ActorEnrollmentClient(host.Address))
                    {
                        string registered = client.EnrollAsync("ada", keys).GetAwaiter().GetResult();
                        string who = host.Client("ada", keys.EccPrivateKey()).InvokeAsync<string>("WhoAmI").GetAwaiter().GetResult();
                        return new EnrollOutcome(registered, who);
                    }
                }
                finally
                {
                    PersistentActorStoresShould.Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<EnrollOutcome>((because, outcome) =>
            {
                because.ItsTrue("the host registers the handle asked for", outcome.Registered == "ada");
                because.ItsTrue($"the confirmed actor is admitted and calls as itself ({outcome.Who})", outcome.Who.Contains("ada", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReportTheHostsRefusalsByStep()
    {
        When.A<ActorEnrollmentClientShould>("registers a taken handle, and confirms a handle with keys that aren't registered under it",
            () => this,
            _ =>
            {
                string dataRoot = PersistentActorStoresShould.NewDataRoot();
                try
                {
                    using (PersistentActorStoresShould.RunningHost host = PersistentActorStoresShould.RunningHost.Start(dataRoot))
                    using (ActorKeys first = ActorKeys.Generate(RsaKeyLength._2048))
                    using (ActorKeys second = ActorKeys.Generate(RsaKeyLength._2048))
                    using (ActorEnrollmentClient client = new ActorEnrollmentClient(host.Address))
                    {
                        client.RegisterAsync("bea", first).GetAwaiter().GetResult();
                        ActorEnrollmentException? taken = Refusal(() => client.RegisterAsync("bea", second).GetAwaiter().GetResult());
                        ActorEnrollmentException? wrongKey = Refusal(() => client.ConfirmAsync("bea", second).GetAwaiter().GetResult());
                        return new RefusalOutcome(taken?.Step, taken?.StatusCode ?? -1, taken is null ? string.Empty : string.Join("|", taken.Messages),
                            wrongKey?.Step, wrongKey?.StatusCode ?? -1);
                    }
                }
                finally
                {
                    PersistentActorStoresShould.Remove(dataRoot);
                }
            })
            .TheTest
            .ShouldPass<RefusalOutcome>((because, outcome) =>
            {
                because.ItsTrue("a taken handle is refused at registration", outcome.TakenStep == ActorEnrollmentStep.Register && outcome.TakenStatus == 400);
                because.ItsTrue("with the host's own words and nothing more", outcome.TakenMessages == "Registration was not accepted.");
                because.ItsTrue("a signature by another RSA key is refused at confirmation", outcome.WrongKeyStep == ActorEnrollmentStep.Confirm && outcome.WrongKeyStatus == 401);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SignChallengesTheWayTheHostVerifiesThem()
    {
        When.A<ActorEnrollmentClientShould>("signs a challenge and checks it with the host's RSA challenge verifier, and with the wrong challenge",
            () => this,
            _ =>
            {
                using (ActorKeys keys = ActorKeys.Generate(RsaKeyLength._2048))
                {
                    byte[] challengeBytes = Encoding.UTF8.GetBytes("a challenge the host made");
                    byte[] otherBytes = Encoding.UTF8.GetBytes("some other challenge");
                    byte[] signature = Convert.FromBase64String(keys.SignChallenge(Convert.ToBase64String(challengeBytes)));
                    RsaChallengeSignatureVerifier verifier = new RsaChallengeSignatureVerifier(new RsaSignatureProvider());
                    RsaPublicKey publicKey = new RsaPublicKey(keys.PublicRsaKeyPem);
                    bool verifies = verifier.Verify(new ConfirmationChallenge { ChallengeBytes = challengeBytes }, signature, publicKey).Success;
                    bool verifiesOther = verifier.Verify(new ConfirmationChallenge { ChallengeBytes = otherBytes }, signature, publicKey).Success;
                    bool refusesNonBase64 = Throws<FormatException>(() => keys.SignChallenge("not base64!"));

                    // A host that sends a rotation payload as its challenge must not get a rotation signature back.
                    Bam.Protocol.Data.Profile.PublicKeySetData current = new Bam.Protocol.Data.Profile.PublicKeySetData { KeySetHandle = "ada", PublicRsaKey = keys.PublicRsaKeyPem };
                    RsaPublicPrivateKeyPair attacker = new RsaPublicPrivateKeyPair(RsaKeyLength._2048);
                    Bam.Protocol.Data.Profile.PublicKeySetData proposed = new Bam.Protocol.Data.Profile.PublicKeySetData { KeySetHandle = "ada", PublicRsaKey = attacker.PublicKeyPem };
                    string payload = Bam.Protocol.Data.KeySetRotationPayload.Compose(current.PublicRsaKey.Sha256(), proposed);
                    byte[] oracle = Convert.FromBase64String(keys.SignChallenge(Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))));
                    Bam.Protocol.Profile.RsaKeySetRotationVerifier rotation = new Bam.Protocol.Profile.RsaKeySetRotationVerifier(new RsaSignatureProvider());
                    bool oracleRotates = rotation.Verify(current, proposed, oracle).Success;

                    // The same check accepts a real rotation signature, so the refusal above is the signing, not the check.
                    Bam.Protocol.Data.Profile.PublicKeySetData attackerCurrent = new Bam.Protocol.Data.Profile.PublicKeySetData { KeySetHandle = "ada", PublicRsaKey = attacker.PublicKeyPem };
                    string attackerPayload = Bam.Protocol.Data.KeySetRotationPayload.Compose(attacker.PublicKeyPem.Sha256(), proposed);
                    byte[] real = new RsaSignatureProvider().Sign(attacker, attackerPayload, Bam.Protocol.Profile.RsaKeySetRotationVerifier.Algorithm).SignatureBytes;
                    bool realRotates = rotation.Verify(attackerCurrent, proposed, real).Success;

                    bool refusesShortKeys = Throws<ArgumentOutOfRangeException>(() => ActorKeys.Generate(RsaKeyLength._1024).Dispose());
                    ActorKeys disposed = ActorKeys.Generate(RsaKeyLength._2048);
                    disposed.Dispose();
                    bool refusesAfterDispose = Throws<ObjectDisposedException>(() => disposed.SignChallenge("Y2g="))
                        && Throws<ObjectDisposedException>(() => disposed.EccPrivateKey());
                    return new SigningOutcome(verifies, verifiesOther, refusesNonBase64, oracleRotates, realRotates, refusesShortKeys, refusesAfterDispose);
                }
            })
            .TheTest
            .ShouldPass<SigningOutcome>((because, outcome) =>
            {
                because.ItsTrue("the host's verifier accepts the signature: SHA512WITHRSA over the challenge's base64 text", outcome.Verifies);
                because.ItsTrue("and doesn't accept it for another challenge", !outcome.VerifiesOther);
                because.ItsTrue("a challenge that isn't base64 is refused", outcome.RefusesNonBase64);
                because.ItsTrue("a rotation payload sent as a challenge doesn't come back as a rotation signature", !outcome.OracleRotates);
                because.ItsTrue("while a real rotation signature does verify", outcome.RealRotates);
                because.ItsTrue("an RSA key under 2048 bits is refused", outcome.RefusesShortKeys);
                because.ItsTrue("disposed keys don't sign", outcome.RefusesAfterDispose);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepKeysInNamedStorageAndLoadThemBack()
    {
        When.A<ActorEnrollmentClientShould>("saves keys for cy in file key storage, loads them, and loads a handle never saved",
            () => this,
            _ =>
            {
                string root = Path.Combine(Path.GetTempPath(), "bam-aec-" + Guid.NewGuid().ToString("N"));
                try
                {
                    FileNamedKeyStorage storage = new FileNamedKeyStorage(root);
                    using (ActorKeys saved = ActorKeys.Generate(RsaKeyLength._2048))
                    {
                        saved.Save(storage, "cy");
                        using (ActorKeys? loaded = ActorKeys.Load(storage, "cy"))
                        {
                            ActorKeys? missing = ActorKeys.Load(storage, "nobody");
                            bool loadedSigns = false;
                            if (loaded != null)
                            {
                                byte[] challenge = Encoding.UTF8.GetBytes("after a reload");
                                byte[] signature = Convert.FromBase64String(loaded.SignChallenge(Convert.ToBase64String(challenge)));
                                loadedSigns = new RsaChallengeSignatureVerifier(new RsaSignatureProvider())
                                    .Verify(new ConfirmationChallenge { ChallengeBytes = challenge }, signature, new RsaPublicKey(saved.PublicRsaKeyPem)).Success;
                            }
                            bool refusesColliding = Throws<ArgumentException>(() => saved.Save(storage, "c/y")) && Throws<ArgumentException>(() => ActorKeys.Load(storage, "c y"));
                            bool refusesLong = Throws<ArgumentException>(() => ActorKeys.EccKeyName(new string('a', 65)));
                            bool acceptsRealHandles = ActorKeys.IsValidHandle("lumberjack-client.01_A") && ActorKeys.IsValidHandle(new string('a', 64));
                            bool caseSafe = !string.Equals(ActorKeys.RsaKeyName("Ada"), ActorKeys.RsaKeyName("ada"), StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(ActorKeys.EccKeyName("a_b"), ActorKeys.EccKeyName("a.b"), StringComparison.OrdinalIgnoreCase)
                                && Throws<ArgumentException>(() => ActorKeys.RsaKeyName("a/b"));
                            bool keptApart = false;
                            using (ActorKeys upper = ActorKeys.Generate(RsaKeyLength._2048))
                            {
                                upper.Save(storage, "Cy");
                                using (ActorKeys? lower = ActorKeys.Load(storage, "cy"))
                                {
                                    keptApart = lower != null && lower.RsaFingerprint == saved.RsaFingerprint && upper.RsaFingerprint != saved.RsaFingerprint;
                                    if (lower != null)
                                    {
                                        // Keys that were loaded save again intact.
                                        lower.Save(storage, "cy2");
                                        using (ActorKeys? resaved = ActorKeys.Load(storage, "cy2"))
                                        {
                                            keptApart = keptApart && resaved?.RsaFingerprint == saved.RsaFingerprint && resaved?.EccFingerprint == saved.EccFingerprint;
                                        }
                                    }
                                }
                            }
                            return new StorageOutcome(loaded != null, saved.RsaFingerprint == loaded?.RsaFingerprint, saved.EccFingerprint == loaded?.EccFingerprint,
                                loadedSigns, missing is null, saved.EccFingerprint, ActorKeys.RsaKeyName("cy"), ActorKeys.EccKeyName("cy"),
                                refusesColliding, refusesLong, acceptsRealHandles, caseSafe, keptApart);
                        }
                    }
                }
                finally
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, recursive: true);
                    }
                }
            })
            .TheTest
            .ShouldPass<StorageOutcome>((because, outcome) =>
            {
                because.ItsTrue("saved keys load back", outcome.Loaded);
                because.ItsTrue("as the same RSA key", outcome.SameRsa);
                because.ItsTrue("and the same ECC key", outcome.SameEcc);
                because.ItsTrue("and the reloaded RSA key still signs challenges the host accepts", outcome.LoadedSigns);
                because.ItsTrue("a handle never saved loads as null", outcome.MissingIsNull);
                because.ItsTrue("fingerprints are 64 lower-case hex digits", outcome.EccFingerprint.Length == 64 && outcome.EccFingerprint.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));
                because.ItsTrue($"each key has its own name, with the handle readable in it ({outcome.RsaName})",
                    outcome.RsaName.StartsWith("actor-cy-", StringComparison.Ordinal) && outcome.RsaName.EndsWith("-rsa", StringComparison.Ordinal)
                    && outcome.EccName == outcome.RsaName.Substring(0, outcome.RsaName.Length - 3) + "ecc");
                because.ItsTrue("handles that differ only in case, or by '_' against '.', get different names whatever the file system's case rules", outcome.CaseSafe);
                because.ItsTrue("saving Cy leaves cy's keys alone", outcome.KeptApart);
                because.ItsTrue("a handle storage would fold into another's file (a slash, a space) is refused", outcome.RefusesColliding);
                because.ItsTrue("a handle over 64 characters is refused", outcome.RefusesLong);
                because.ItsTrue("letters, digits, '.', '_' and '-' up to 64 are accepted", outcome.AcceptsRealHandles);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseRedirectsAndReadBodiesThatArentRefusals()
    {
        When.A<ActorEnrollmentClientShould>("gets a redirect, a full store, a plain-text 401 and an unusable 200 from a scripted host",
            () => this,
            _ =>
            {
                using (ActorKeys keys = ActorKeys.Generate(RsaKeyLength._2048))
                {
                    ScriptedHandler redirect = new ScriptedHandler(() =>
                    {
                        HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.Found);
                        response.Headers.Location = new Uri("https://elsewhere.test/actor/register");
                        return response;
                    });
                    ScriptedHandler full = new ScriptedHandler(() =>
                    {
                        HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                        {
                            Content = new StringContent("{\"messages\":[\"Registration is not available right now; try again later.\"]}", Encoding.UTF8, "application/json")
                        };
                        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                        return response;
                    });
                    ScriptedHandler plain = new ScriptedHandler(() => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Authentication failed.") });
                    ScriptedHandler unusable = new ScriptedHandler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>a sign-in page</html>") });
                    ScriptedHandler followed = new ScriptedHandler(() => Json(HttpStatusCode.OK, "{\"keySetHandle\":\"dee\"}"), new Uri("https://elsewhere.test/actor/register"));
                    ScriptedHandler otherHandle = new ScriptedHandler(() => Json(HttpStatusCode.OK, "{\"keySetHandle\":\"someone-else\"}"));
                    ScriptedHandler huge = new ScriptedHandler(() => Json(HttpStatusCode.BadRequest, "{\"messages\":[\"" + new string('x', 70 * 1024) + "\"]}"));

                    ActorEnrollmentException? redirected = Refuse(redirect, keys);
                    ActorEnrollmentException? fullStore = Refuse(full, keys);
                    ActorEnrollmentException? plainText = Refuse(plain, keys);
                    ActorEnrollmentException? notJson = Refuse(unusable, keys);
                    ActorEnrollmentException? followedRedirect = Refuse(followed, keys);
                    ActorEnrollmentException? renamed = Refuse(otherHandle, keys);
                    ActorEnrollmentException? oversized = Refuse(huge, keys);
                    return new ScriptedOutcome(redirected?.StatusCode ?? -1, redirect.Calls, redirect.LastUri,
                        fullStore?.StatusCode ?? -1, fullStore?.RetryAfter, fullStore?.Messages.Count ?? -1,
                        plainText?.StatusCode ?? -1, plainText?.Messages.Count ?? -1, notJson?.StatusCode ?? -1,
                        followedRedirect != null, renamed?.StatusCode ?? -1, oversized?.StatusCode ?? -1, oversized?.Messages.Count ?? -1);
                }
            })
            .TheTest
            .ShouldPass<ScriptedOutcome>((because, outcome) =>
            {
                because.ItsTrue("a redirect is refused, not followed", outcome.RedirectStatus == 302 && outcome.RedirectCalls == 1);
                because.ItsTrue($"registration goes to the host's own /actor/register ({outcome.RegisterUri})", outcome.RegisterUri == "https://host.test/actor/register");
                because.ItsTrue("a full store gives its Retry-After", outcome.FullStatus == 429 && outcome.RetryAfter == TimeSpan.FromSeconds(7) && outcome.FullMessages == 1);
                because.ItsTrue("a plain-text body is read as no messages", outcome.PlainStatus == 401 && outcome.PlainMessages == 0);
                because.ItsTrue("a 200 that isn't the answer is refused as unusable", outcome.UnusableStatus == 0);
                because.ItsTrue("an answer from another address (a supplied client followed a redirect) is refused", outcome.FollowedRefused);
                because.ItsTrue("a registration answer naming another handle is refused", outcome.RenamedStatus == 0);
                because.ItsTrue("a refusal body that says it is over 64 KiB is read as no messages", outcome.OversizedStatus == 400 && outcome.OversizedMessages == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void StopReadingABodyWithoutALengthAtTheCap()
    {
        When.A<ActorEnrollmentClientShould>("gets an endless refusal and an endless 200, neither with a Content-Length",
            () => this,
            _ =>
            {
                using (ActorKeys keys = ActorKeys.Generate(RsaKeyLength._2048))
                {
                    EndlessStream refusalBody = new EndlessStream("{\"messages\":[\"");
                    EndlessStream answerBody = new EndlessStream("{\"keySetHandle\":\"dee");
                    ScriptedHandler refusal = new ScriptedHandler(() => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(refusalBody) });
                    ScriptedHandler answer = new ScriptedHandler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(answerBody) });
                    ActorEnrollmentException? refused = Refuse(refusal, keys);
                    ActorEnrollmentException? unusable = Refuse(answer, keys);
                    return new EndlessOutcome(refused?.StatusCode ?? -1, refused?.Messages.Count ?? -1, refusalBody.Served,
                        unusable?.StatusCode ?? -1, answerBody.Served);
                }
            })
            .TheTest
            .ShouldPass<EndlessOutcome>((because, outcome) =>
            {
                because.ItsTrue("an endless refusal is read as no messages", outcome.RefusalStatus == 400 && outcome.RefusalMessages == 0);
                because.ItsTrue($"and no more than the cap of it is read ({outcome.RefusalServed} bytes)", outcome.RefusalServed <= 64 * 1024 + 1);
                because.ItsTrue("an endless 200 is refused as unusable", outcome.AnswerStatus == 0);
                because.ItsTrue($"and no more than the cap of it is read ({outcome.AnswerServed} bytes)", outcome.AnswerServed <= 64 * 1024 + 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void GiveUpOnABodyThatStallsAtTheClientsTimeout()
    {
        When.A<ActorEnrollmentClientShould>("gets headers and then a body that never arrives, from a client with a 500 ms timeout",
            () => this,
            _ =>
            {
                using (ActorKeys keys = ActorKeys.Generate(RsaKeyLength._2048))
                {
                    ScriptedHandler stalled = new ScriptedHandler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
                    Stopwatch watch = Stopwatch.StartNew();
                    Exception? thrown = null;
                    using (HttpClient http = new HttpClient(stalled) { Timeout = TimeSpan.FromMilliseconds(500) })
                    using (ActorEnrollmentClient client = new ActorEnrollmentClient(new Uri("https://host.test/"), http))
                    {
                        try
                        {
                            client.RegisterAsync("dee", keys).GetAwaiter().GetResult();
                        }
                        catch (Exception ex)
                        {
                            thrown = ex;
                        }
                    }
                    watch.Stop();
                    return new StallOutcome(thrown?.GetType().Name ?? "none", watch.Elapsed);
                }
            })
            .TheTest
            .ShouldPass<StallOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the call ends with a timeout ({outcome.Thrown})", outcome.Thrown == nameof(TimeoutException));
                because.ItsTrue($"soon after the client's timeout ({outcome.Elapsed.TotalMilliseconds:0} ms)", outcome.Elapsed < TimeSpan.FromSeconds(10));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAHostThatIsntAnAbsoluteWebAddress()
    {
        When.A<ActorEnrollmentClientShould>("is built for a relative address, an ftp address, and a site address with a path",
            () => this,
            _ =>
            {
                bool relative = Throws<ArgumentException>(() => new ActorEnrollmentClient(new Uri("/actor", UriKind.Relative)).Dispose());
                bool ftp = Throws<ArgumentException>(() => new ActorEnrollmentClient(new Uri("ftp://host.test/")).Dispose());
                string origin;
                string defaultRegister;
                using (ActorEnrollmentClient client = new ActorEnrollmentClient(new Uri("https://dev.example.test/app/clients")))
                {
                    origin = client.Host.ToString();
                    defaultRegister = client.RegisterEndpoint.ToString();
                }

                bool userInfo = Throws<ArgumentException>(() => new ActorEnrollmentClient(new Uri("https://user:secret@host.test/")).Dispose());
                string relativeBase = RegisterAt("https://gw.test/app/", "app/actor/");
                string rootedBase = RegisterAt("https://gw.test/app/", "/app/actor");
                bool offOrigin = Throws<ArgumentException>(() => RegisterAt("https://gw.test/", "https://elsewhere.test/actor/"))
                    && Throws<ArgumentException>(() => RegisterAt("https://gw.test/", "//elsewhere.test/actor/"));

                ScriptedHandler underBase = new ScriptedHandler(() => Json(HttpStatusCode.OK, "{\"keySetHandle\":\"dee\"}"));
                using (ActorKeys keys = ActorKeys.Generate(RsaKeyLength._2048))
                using (HttpClient http = new HttpClient(underBase, disposeHandler: false))
                using (ActorEnrollmentClient client = new ActorEnrollmentClient(new Uri("https://gw.test/app/"), http, new ActorEnrollmentClientOptions { EnrollmentPath = "app/actor/" }))
                {
                    client.RegisterAsync("dee", keys).GetAwaiter().GetResult();
                }

                ActorEnrollmentException escaped = new ActorEnrollmentException(ActorEnrollmentStep.Register, 400, new[] { "bad\u001b[31m\nline" });
                bool printable = !escaped.Message.Any(char.IsControl) && escaped.Message.Contains("bad[31mline", StringComparison.Ordinal)
                    && escaped.Messages[0] == "bad\u001b[31m\nline";
                return new AddressOutcome(relative, ftp, origin, defaultRegister, userInfo, relativeBase, rootedBase, offOrigin, underBase.LastUri, printable);
            })
            .TheTest
            .ShouldPass<AddressOutcome>((because, outcome) =>
            {
                because.ItsTrue("a relative address is refused", outcome.RefusesRelative);
                because.ItsTrue("an ftp address is refused", outcome.RefusesFtp);
                because.ItsTrue("a site address is reduced to its origin", outcome.Origin == "https://dev.example.test/");
                because.ItsTrue($"by default the endpoints are at /actor on the origin ({outcome.DefaultRegister})", outcome.DefaultRegister == "https://dev.example.test/actor/register");
                because.ItsTrue("an address with a user name or password is refused", outcome.RefusesUserInfo);
                because.ItsTrue($"an enrollment path finds a host under a path base ({outcome.RelativeBase}, {outcome.RootedBase})",
                    outcome.RelativeBase == "https://gw.test/app/actor/register" && outcome.RootedBase == "https://gw.test/app/actor/register");
                because.ItsTrue("an enrollment path on another origin is refused", outcome.RefusesOffOrigin);
                because.ItsTrue($"and registration goes there ({outcome.SentUnderBase})", outcome.SentUnderBase == "https://gw.test/app/actor/register");
                because.ItsTrue("a host's control characters stay out of the message a CLI prints, and in Messages", outcome.Printable);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheEnrollmentBodiesWireShape()
    {
        When.A<ActorEnrollmentClientShould>("writes and reads the challenge and confirm bodies with web JSON settings, now that they live in bam.protocol",
            () => this,
            _ =>
            {
                JsonSerializerOptions web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                string challengeRequest = JsonSerializer.Serialize(new ActorChallengeRequest { PersonHandle = "ada" }, web);
                string confirmRequest = JsonSerializer.Serialize(new ActorConfirmRequest { PersonHandle = "ada", SignatureBase64 = "c2ln" }, web);
                string confirmResponse = JsonSerializer.Serialize(new ActorConfirmResponse { Confirmed = true }, web);
                ActorChallengeResponse? challenge = JsonSerializer.Deserialize<ActorChallengeResponse>("{\"ChallengeBase64\":\"Y2g=\",\"ExpiresUtc\":\"2026-12-04T10:00:00Z\"}", web);
                bool missingRefused = Throws<JsonException>(() => JsonSerializer.Deserialize<ActorConfirmRequest>("{\"personHandle\":\"ada\"}", web));
                bool forwarded = Type.GetType("Bam.Protocol.AspNetCore.ActorAuthFailure, bam.protocol.aspnetcore") == typeof(ActorAuthFailure)
                    && Type.GetType("Bam.Protocol.AspNetCore.ActorRegistrationRequest, bam.protocol.aspnetcore") == typeof(ActorRegistrationRequest);
                return new WireOutcome(challengeRequest, confirmRequest, confirmResponse, challenge?.ChallengeBase64 ?? string.Empty,
                    typeof(ActorRegistrationRequest).Assembly.GetName().Name ?? string.Empty, typeof(ActorRegistrationRequest).Namespace ?? string.Empty, missingRefused, forwarded);
            })
            .TheTest
            .ShouldPass<WireOutcome>((because, outcome) =>
            {
                because.ItsTrue("a challenge request is written in camelCase", outcome.ChallengeRequest == "{\"personHandle\":\"ada\"}");
                because.ItsTrue("a confirm request carries the handle and signature", outcome.ConfirmRequest == "{\"personHandle\":\"ada\",\"signatureBase64\":\"c2ln\"}");
                because.ItsTrue("a confirm answer carries confirmed", outcome.ConfirmResponse == "{\"confirmed\":true}");
                because.ItsTrue("a challenge is read without regard to case", outcome.ChallengeBase64 == "Y2g=");
                because.ItsTrue("a body missing a required property is refused", outcome.MissingRefused);
                because.ItsTrue("the records live in bam.protocol", outcome.Assembly == "bam.protocol");
                because.ItsTrue("under the namespace they were published under", outcome.Namespace == "Bam.Protocol.AspNetCore");
                because.ItsTrue("and code built against bam.protocol.aspnetcore still finds them there", outcome.Forwarded);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static ActorEnrollmentException? Refusal(Action call)
    {
        try
        {
            call();
            return null;
        }
        catch (ActorEnrollmentException refused)
        {
            return refused;
        }
    }

    private static ActorEnrollmentException? Refuse(ScriptedHandler handler, ActorKeys keys)
    {
        using (HttpClient http = new HttpClient(handler, disposeHandler: false))
        using (ActorEnrollmentClient client = new ActorEnrollmentClient(new Uri("https://host.test/"), http))
        {
            return Refusal(() => client.RegisterAsync("dee", keys).GetAwaiter().GetResult());
        }
    }

    private static string RegisterAt(string host, string enrollmentPath)
    {
        using (ActorEnrollmentClient client = new ActorEnrollmentClient(new Uri(host), null, new ActorEnrollmentClientOptions { EnrollmentPath = enrollmentPath }))
        {
            return client.RegisterEndpoint.ToString();
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static bool Throws<TException>(Action call) where TException : Exception
    {
        try
        {
            call();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    /// <summary>
    /// Answers every request with the response it's given, and counts the requests. Given <c>movedTo</c>, it answers as a
    /// redirect-following handler does: from the address it was redirected to.
    /// </summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage> _answer;
        private readonly Uri? _movedTo;

        public ScriptedHandler(Func<HttpResponseMessage> answer, Uri? movedTo = null)
        {
            _answer = answer;
            _movedTo = movedTo;
        }

        public int Calls { get; private set; }

        public string LastUri { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri?.ToString() ?? string.Empty;
            if (_movedTo != null)
            {
                request.RequestUri = _movedTo;
            }

            HttpResponseMessage response = _answer();
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    /// <summary>A body that starts with a prefix and then never ends, and counts what was read from it.</summary>
    private sealed class EndlessStream : Stream
    {
        private readonly byte[] _prefix;

        public EndlessStream(string prefix)
        {
            _prefix = Encoding.UTF8.GetBytes(prefix);
        }

        public long Served { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Served; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(count, 4096);
            for (int i = 0; i < n; i++)
            {
                long at = Served + i;
                buffer[offset + i] = at < _prefix.Length ? _prefix[at] : (byte)'x';
            }

            Served += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A body that sends nothing until it is cancelled.</summary>
    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed record StallOutcome(string Thrown, TimeSpan Elapsed);
    private sealed record EndlessOutcome(int RefusalStatus, int RefusalMessages, long RefusalServed, int AnswerStatus, long AnswerServed);
    private sealed record EnrollOutcome(string Registered, string Who);
    private sealed record RefusalOutcome(ActorEnrollmentStep? TakenStep, int TakenStatus, string TakenMessages, ActorEnrollmentStep? WrongKeyStep, int WrongKeyStatus);
    private sealed record SigningOutcome(bool Verifies, bool VerifiesOther, bool RefusesNonBase64, bool OracleRotates, bool RealRotates, bool RefusesShortKeys, bool RefusesAfterDispose);
    private sealed record StorageOutcome(bool Loaded, bool SameRsa, bool SameEcc, bool LoadedSigns, bool MissingIsNull, string EccFingerprint, string RsaName, string EccName,
        bool RefusesColliding, bool RefusesLong, bool AcceptsRealHandles, bool CaseSafe, bool KeptApart);
    private sealed record ScriptedOutcome(int RedirectStatus, int RedirectCalls, string RegisterUri, int FullStatus, TimeSpan? RetryAfter, int FullMessages, int PlainStatus, int PlainMessages, int UnusableStatus,
        bool FollowedRefused, int RenamedStatus, int OversizedStatus, int OversizedMessages);
    private sealed record AddressOutcome(bool RefusesRelative, bool RefusesFtp, string Origin, string DefaultRegister, bool RefusesUserInfo, string RelativeBase,
        string RootedBase, bool RefusesOffOrigin, string SentUnderBase, bool Printable);
    private sealed record WireOutcome(string ChallengeRequest, string ConfirmRequest, string ConfirmResponse, string ChallengeBase64, string Assembly, string Namespace, bool MissingRefused, bool Forwarded);
}
