using System.Net;
using Bam.Protocol.Client.Oauth;
using Bam.Protocol.Tests.Unit.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests;

/// <summary>
/// Signing out of a <see cref="DpopTokenSession"/> (bam.protocol#344): <see cref="DpopTokenSession.RevokeAsync"/> ends the
/// session, settles a refresh already running, revokes the newest refresh token, and hands out no token and raises no
/// event afterwards.
/// </summary>
[UnitTestMenu("DpopTokenSession sign-out should", Selector = "dtso")]
public class DpopTokenSessionSignOutShould : UnitTestMenuContainer
{
    private const string ClientId = "connectd-android-dev";
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [UnitTest]
    public void RevokeTheNewestTokenWhenSignedOutDuringARefresh()
    {
        When.A<string>("starts a refresh the server holds, signs out while it's held, then lets the refresh finish", () => "revoke during a refresh", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start)) { RefreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
            using DpopProofSigner key = DpopProofSigner.Create();
            DpopTokenClient tokens = Tokens(world, key);
            OauthTokens first = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromSeconds(30));
            DpopTokenSession session = new DpopTokenSession(tokens, first, key, world.Clock);
            int events = 0;
            session.TokensChanged += (_, _) => Interlocked.Increment(ref events);

            Task<string> waiting = session.GetAccessTokenAsync();
            bool refreshHeld = SpinUntil(() => world.Refreshes == 1);
            Task revoking = session.RevokeAsync();
            Thread.Sleep(200);
            bool revokeWaited = !revoking.IsCompleted && world.Revocations.Count == 0;
            world.RefreshGate!.SetResult();
            revoking.Wait(Wait);

            string newest = session.Current.RefreshToken ?? string.Empty;
            string revoked = world.Revocations.Single().GetValueOrDefault("token") ?? string.Empty;
            string waiter = Refused(() => waiting.GetAwaiter().GetResult());
            string after = Refused(() => session.GetAccessTokenAsync().GetAwaiter().GetResult());
            int refreshes = world.Refreshes;
            string newestAfter = Refused(() => tokens.RefreshAsync(newest).GetAwaiter().GetResult());
            return new DuringRefreshOutcome(refreshHeld, revokeWaited, newest != first.RefreshToken, revoked == newest, Volatile.Read(ref events), waiter, after, refreshes, newestAfter);
        })
        .TheTest
        .ShouldPass<DuringRefreshOutcome>((because, outcome) =>
        {
            because.ItsTrue("the refresh reached the server and was held there", outcome.RefreshHeld);
            because.ItsTrue("signing out waits for the refresh rather than revoking a token it's replacing", outcome.RevokeWaited);
            because.ItsTrue("the refresh rotated the refresh token", outcome.Rotated);
            because.ItsTrue("and the newest refresh token is the one revoked", outcome.RevokedNewest);
            because.ItsTrue($"no TokensChanged is raised for the refresh that finished after sign-out ({outcome.Events})", outcome.Events == 0);
            because.ItsTrue($"the caller waiting on that refresh gets no token ({outcome.Waiter})", outcome.Waiter == "refused");
            because.ItsTrue($"nor does a call after sign-out ({outcome.After})", outcome.After == "refused");
            because.ItsTrue($"which starts no refresh ({outcome.Refreshes} in all)", outcome.Refreshes == 1);
            because.ItsTrue($"and the revoked token is refused at the server ({outcome.NewestAfter})", outcome.NewestAfter == "invalid_grant");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void HandOutNoTokenAndRefreshNothingAfterSignOut()
    {
        When.A<string>("signs out, then asks for a token, with an expiring token and with a good one, and retries a refused revocation", () => "refresh after revoke", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            using DpopProofSigner key = DpopProofSigner.Create();
            DpopTokenClient tokens = Tokens(world, key);
            OauthTokens expiring = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromSeconds(30));
            DpopTokenSession session = new DpopTokenSession(tokens, expiring, key, world.Clock);
            int events = 0;
            session.TokensChanged += (_, _) => Interlocked.Increment(ref events);
            session.RevokeAsync().GetAwaiter().GetResult();
            string expiringAfter = Refused(() => session.GetAccessTokenAsync().GetAwaiter().GetResult());
            string revoked = world.Revocations.Single().GetValueOrDefault("token") ?? string.Empty;

            OauthTokens good = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromMinutes(10));
            DpopTokenSession goodSession = new DpopTokenSession(tokens, good, key, world.Clock);
            string goodBefore = Refused(() => goodSession.GetAccessTokenAsync().GetAwaiter().GetResult());
            world.RevokeAnswer = HttpStatusCode.ServiceUnavailable;
            string firstTry = Refused(() => goodSession.RevokeAsync().GetAwaiter().GetResult());
            string goodAfter = Refused(() => goodSession.GetAccessTokenAsync().GetAwaiter().GetResult());
            world.RevokeAnswer = HttpStatusCode.OK;
            string secondTry = Refused(() => goodSession.RevokeAsync().GetAwaiter().GetResult());
            return new AfterRevokeOutcome(expiringAfter, world.Refreshes, Volatile.Read(ref events), revoked == expiring.RefreshToken, goodBefore, firstTry, goodAfter, secondTry, world.Revocations.Count);
        })
        .TheTest
        .ShouldPass<AfterRevokeOutcome>((because, outcome) =>
        {
            because.ItsTrue($"an expiring token isn't refreshed after sign-out ({outcome.ExpiringAfter}, {outcome.Refreshes} refreshes)", outcome.ExpiringAfter == "refused" && outcome.Refreshes == 0);
            because.ItsTrue($"no event is raised ({outcome.Events})", outcome.Events == 0);
            because.ItsTrue("the refresh token held was revoked", outcome.RevokedHeld);
            because.ItsTrue($"a good token is handed out before sign-out ({outcome.GoodBefore})", outcome.GoodBefore == "ok");
            because.ItsTrue($"a refused revocation is reported ({outcome.FirstTry})", outcome.FirstTry == "temporarily_unavailable");
            because.ItsTrue($"the session is ended all the same, so the good token isn't handed out ({outcome.GoodAfter})", outcome.GoodAfter == "refused");
            because.ItsTrue($"and the revocation can be tried again ({outcome.SecondTry}, {outcome.Revocations} revocations)", outcome.SecondTry == "ok" && outcome.Revocations == 3);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static DpopTokenClient Tokens(McpWorld world, IDpopProofSigner key)
    {
        HttpClient http = new HttpClient(world);
        OauthServerProfile profile = new OauthDiscovery(http).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
        return new DpopTokenClient(http, profile, ClientId, key, world.Clock);
    }

    private static bool SpinUntil(Func<bool> condition)
    {
        DateTime until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                return false;
            }

            Thread.Sleep(10);
        }

        return true;
    }

    /// <summary>The OAuth error code of the refusal, "refused" when it had none, or "ok" when nothing was refused.</summary>
    private static string Refused(Action action)
    {
        try
        {
            action();
            return "ok";
        }
        catch (OauthClientException ex)
        {
            return ex.Error ?? "refused";
        }
    }

    private sealed record DuringRefreshOutcome(bool RefreshHeld, bool RevokeWaited, bool Rotated, bool RevokedNewest, int Events, string Waiter, string After, int Refreshes, string NewestAfter);

    private sealed record AfterRevokeOutcome(string ExpiringAfter, int Refreshes, int Events, bool RevokedHeld, string GoodBefore, string FirstTry, string GoodAfter, string SecondTry, int Revocations);
}
