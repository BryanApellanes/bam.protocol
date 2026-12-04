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
                    return new SigningOutcome(verifies, verifiesOther, refusesNonBase64);
                }
            })
            .TheTest
            .ShouldPass<SigningOutcome>((because, outcome) =>
            {
                because.ItsTrue("the host's verifier accepts the signature: SHA512WITHRSA over the challenge's base64 text", outcome.Verifies);
                because.ItsTrue("and doesn't accept it for another challenge", !outcome.VerifiesOther);
                because.ItsTrue("a challenge that isn't base64 is refused", outcome.RefusesNonBase64);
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
                            return new StorageOutcome(loaded != null, saved.RsaFingerprint == loaded?.RsaFingerprint, saved.EccFingerprint == loaded?.EccFingerprint,
                                loadedSigns, missing is null, saved.EccFingerprint, ActorKeys.RsaKeyName("cy"), ActorKeys.EccKeyName("cy"));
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
                because.ItsTrue("each key has its own name", outcome.RsaName == "actor-cy-rsa" && outcome.EccName == "actor-cy-ecc");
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

                    ActorEnrollmentException? redirected = Refuse(redirect, keys);
                    ActorEnrollmentException? fullStore = Refuse(full, keys);
                    ActorEnrollmentException? plainText = Refuse(plain, keys);
                    ActorEnrollmentException? notJson = Refuse(unusable, keys);
                    return new ScriptedOutcome(redirected?.StatusCode ?? -1, redirect.Calls, redirect.LastUri,
                        fullStore?.StatusCode ?? -1, fullStore?.RetryAfter, fullStore?.Messages.Count ?? -1,
                        plainText?.StatusCode ?? -1, plainText?.Messages.Count ?? -1, notJson?.StatusCode ?? -1);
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
                using (ActorEnrollmentClient client = new ActorEnrollmentClient(new Uri("https://dev.example.test/app/clients")))
                {
                    origin = client.Host.ToString();
                }
                return new AddressOutcome(relative, ftp, origin);
            })
            .TheTest
            .ShouldPass<AddressOutcome>((because, outcome) =>
            {
                because.ItsTrue("a relative address is refused", outcome.RefusesRelative);
                because.ItsTrue("an ftp address is refused", outcome.RefusesFtp);
                because.ItsTrue("a site address is reduced to its origin", outcome.Origin == "https://dev.example.test/");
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
                return new WireOutcome(challengeRequest, confirmRequest, confirmResponse, challenge?.ChallengeBase64 ?? string.Empty,
                    typeof(ActorRegistrationRequest).Assembly.GetName().Name ?? string.Empty, typeof(ActorRegistrationRequest).Namespace ?? string.Empty, missingRefused);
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

    /// <summary>Answers every request with the response it's given, and counts the requests.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage> _answer;

        public ScriptedHandler(Func<HttpResponseMessage> answer)
        {
            _answer = answer;
        }

        public int Calls { get; private set; }

        public string LastUri { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri?.ToString() ?? string.Empty;
            return Task.FromResult(_answer());
        }
    }

    private sealed record EnrollOutcome(string Registered, string Who);
    private sealed record RefusalOutcome(ActorEnrollmentStep? TakenStep, int TakenStatus, string TakenMessages, ActorEnrollmentStep? WrongKeyStep, int WrongKeyStatus);
    private sealed record SigningOutcome(bool Verifies, bool VerifiesOther, bool RefusesNonBase64);
    private sealed record StorageOutcome(bool Loaded, bool SameRsa, bool SameEcc, bool LoadedSigns, bool MissingIsNull, string EccFingerprint, string RsaName, string EccName);
    private sealed record ScriptedOutcome(int RedirectStatus, int RedirectCalls, string RegisterUri, int FullStatus, TimeSpan? RetryAfter, int FullMessages, int PlainStatus, int PlainMessages, int UnusableStatus);
    private sealed record AddressOutcome(bool RefusesRelative, bool RefusesFtp, string Origin);
    private sealed record WireOutcome(string ChallengeRequest, string ConfirmRequest, string ConfirmResponse, string ChallengeBase64, string Assembly, string Namespace, bool MissingRefused);
}
