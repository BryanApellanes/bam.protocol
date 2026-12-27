using System.Diagnostics;
using System.Security.Cryptography;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Client.Mcp;
using Bam.Protocol.Client.Oauth;
using Bam.Protocol.Tests.Unit.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests;

/// <summary>
/// A device key that can't sign (bam.protocol#344): the token client, the session and the HTTP handler report it as an
/// <see cref="OauthClientException"/> with the store's <see cref="DeviceKeySigningException"/> inside, the session falls
/// back to a token that's still good, and a store that never answers is cut off by the token client's time limit.  Any
/// signer's <see cref="CryptographicException"/> is reported the same way, and a store that blocks its thread is cut off too.
/// </summary>
[UnitTestMenu("DPoP signing failure should", Selector = "dpsf")]
public class DpopSigningFailureShould : UnitTestMenuContainer
{
    private const string ClientId = "connectd-android-dev";
    private const string Scope = "dpop.connectd.dev";
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public void ReportAKeyThatCantSignAsAnOauthClientException()
    {
        When.A<string>("deletes the device key, then refreshes, redeems, asks the session for tokens and calls the resource", () => "deleted key", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            HttpClient http = new HttpClient(world);
            using InMemoryDeviceKeyStore store = new InMemoryDeviceKeyStore();
            DeviceKeyDpopProofSigner key = DeviceKeyDpopProofSigner.CreateAsync(store, Scope, DeviceKeyProtection.Software).GetAwaiter().GetResult().Value!;
            OauthServerProfile profile = new OauthDiscovery(http).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            DpopTokenClient tokens = new DpopTokenClient(http, profile, ClientId, key, world.Clock);
            OauthTokens expiring = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromSeconds(30));
            OauthTokens tenMinutes = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromMinutes(10));
            store.DeleteAsync(key.KeyId).GetAwaiter().GetResult();

            Dictionary<string, string> results = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["refresh"] = Failure(() => tokens.RefreshAsync(expiring.RefreshToken!).GetAwaiter().GetResult()),
                ["redeem"] = Failure(() => tokens.RedeemAsync("code-1", "verifier-1", new Uri("https://dev.connectd.io/app/signed-in")).GetAwaiter().GetResult()),
                ["an expiring session"] = Failure(() => new DpopTokenSession(tokens, expiring, key, world.Clock).GetAccessTokenAsync().GetAwaiter().GetResult()),
            };

            DpopTokenSession good = new DpopTokenSession(tokens, tenMinutes, key, world.Clock);
            string fallback = good.GetAccessTokenAsync(TimeSpan.FromMinutes(30), CancellationToken.None).GetAwaiter().GetResult();
            int callsBefore = world.ResourceCalls.Count;
            HttpClient proved = new HttpClient(new DpopHttpHandler(good, world));
            results["the handler"] = Failure(() => proved.GetAsync(McpWorld.Resource).GetAwaiter().GetResult().Dispose());
            McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(good, world)), McpWorld.Resource);
            string mcpResult;
            try
            {
                mcp.ListToolsAsync().GetAwaiter().GetResult();
                mcpResult = "ok";
            }
            catch (McpClientException ex)
            {
                mcpResult = ex.InnerException is OauthClientException { InnerException: DeviceKeySigningException } ? "mcp:signing" : "mcp:" + ex.InnerException?.GetType().Name;
            }

            return new SigningFailureOutcome(results, fallback == tenMinutes.AccessToken, world.ResourceCalls.Count - callsBefore, mcpResult, world.TokenRequests);
        })
        .TheTest
        .ShouldPass<SigningFailureOutcome>((because, outcome) =>
        {
            List<string> wrong = outcome.Results.Where(pair => pair.Value != "oauth:signing").Select(pair => $"{pair.Key}={pair.Value}").ToList();
            because.ItsTrue($"each failure is an OauthClientException around the store's DeviceKeySigningException ({string.Join(", ", wrong)})", wrong.Count == 0);
            because.ItsTrue("a session whose token still has ten minutes uses it when the refresh can't be signed", outcome.FellBack);
            because.ItsTrue($"no request goes to the resource or the token endpoint unsigned ({outcome.ResourceCalls} resource, {outcome.TokenRequests} token)", outcome.ResourceCalls == 0 && outcome.TokenRequests == 0);
            because.ItsTrue($"and the MCP client reports it as its own exception ({outcome.Mcp})", outcome.Mcp == "mcp:signing");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void CutOffAKeyStoreThatNeverAnswers()
    {
        When.A<string>("refreshes with a key store that never answers and an HttpClient timeout of 300 ms", () => "hanging store", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            HttpClient http = new HttpClient(world) { Timeout = TimeSpan.FromMilliseconds(300) };
            using InMemoryDeviceKeyStore inner = new InMemoryDeviceKeyStore();
            HangingStore store = new HangingStore(inner);
            DeviceKeyDpopProofSigner key = DeviceKeyDpopProofSigner.CreateAsync(store, Scope, DeviceKeyProtection.Software).GetAwaiter().GetResult().Value!;
            OauthServerProfile profile = new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            DpopTokenClient tokens = new DpopTokenClient(http, profile, ClientId, key, world.Clock);
            OauthTokens expiring = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromSeconds(30));
            DpopTokenSession session = new DpopTokenSession(tokens, expiring, key, world.Clock);
            Stopwatch watch = Stopwatch.StartNew();
            string first = Failure(() => session.GetAccessTokenAsync().GetAwaiter().GetResult());
            string second = Failure(() => session.GetAccessTokenAsync().GetAwaiter().GetResult());
            watch.Stop();
            string cancelled;
            using (CancellationTokenSource cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
            {
                try
                {
                    tokens.RefreshAsync(expiring.RefreshToken!, cancel.Token).GetAwaiter().GetResult();
                    cancelled = "ok";
                }
                catch (OperationCanceledException)
                {
                    cancelled = "cancelled";
                }
                catch (OauthClientException)
                {
                    cancelled = "oauth";
                }
            }

            return new HangingOutcome(first, second, watch.Elapsed, cancelled, world.TokenRequests);
        })
        .TheTest
        .ShouldPass<HangingOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the refresh fails once the time limit passes ({outcome.First})", outcome.First == "oauth:timeout");
            because.ItsTrue($"and the next caller isn't stuck behind it ({outcome.Second})", outcome.Second == "oauth:timeout");
            because.ItsTrue($"both within seconds, not forever ({outcome.Elapsed.TotalSeconds:0.0} s)", outcome.Elapsed < TimeSpan.FromSeconds(10));
            because.ItsTrue($"the caller's own cancellation is still a cancellation ({outcome.Cancelled})", outcome.Cancelled == "cancelled");
            because.ItsTrue($"and nothing reached the token endpoint ({outcome.TokenRequests})", outcome.TokenRequests == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ReportAnySignersCryptographicExceptionAsAnOauthClientException()
    {
        When.A<string>("uses a signer that isn't a device key and throws CryptographicException, then refreshes, redeems, asks the session for tokens and calls the resource", () => "broken signer", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            HttpClient http = new HttpClient(world);
            using DpopProofSigner real = DpopProofSigner.Create();
            BrokenSigner key = new BrokenSigner(real);
            OauthServerProfile profile = new OauthDiscovery(http).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            DpopTokenClient tokens = new DpopTokenClient(http, profile, ClientId, key, world.Clock);
            OauthTokens expiring = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromSeconds(30));
            OauthTokens tenMinutes = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromMinutes(10));

            Dictionary<string, string> results = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["refresh"] = Failure(() => tokens.RefreshAsync(expiring.RefreshToken!).GetAwaiter().GetResult()),
                ["redeem"] = Failure(() => tokens.RedeemAsync("code-1", "verifier-1", new Uri("https://dev.connectd.io/app/signed-in")).GetAwaiter().GetResult()),
                ["an expiring session"] = Failure(() => new DpopTokenSession(tokens, expiring, key, world.Clock).GetAccessTokenAsync().GetAwaiter().GetResult()),
            };

            DpopTokenSession good = new DpopTokenSession(tokens, tenMinutes, key, world.Clock);
            string fallback = good.GetAccessTokenAsync(TimeSpan.FromMinutes(30), CancellationToken.None).GetAwaiter().GetResult();
            int callsBefore = world.ResourceCalls.Count;
            HttpClient proved = new HttpClient(new DpopHttpHandler(good, world));
            results["the handler"] = Failure(() => proved.GetAsync(McpWorld.Resource).GetAwaiter().GetResult().Dispose());
            return new BrokenSignerOutcome(results, fallback == tenMinutes.AccessToken, world.ResourceCalls.Count - callsBefore, world.TokenRequests, key.Calls);
        })
        .TheTest
        .ShouldPass<BrokenSignerOutcome>((because, outcome) =>
        {
            List<string> wrong = outcome.Results.Where(pair => pair.Value != "oauth:" + nameof(CryptographicException)).Select(pair => $"{pair.Key}={pair.Value}").ToList();
            because.ItsTrue($"each failure is an OauthClientException around the signer's CryptographicException ({string.Join(", ", wrong)})", wrong.Count == 0);
            because.ItsTrue("a session whose token still has ten minutes uses it when the refresh can't be signed", outcome.FellBack);
            because.ItsTrue($"no request goes to the resource or the token endpoint unsigned ({outcome.ResourceCalls} resource, {outcome.TokenRequests} token)", outcome.ResourceCalls == 0 && outcome.TokenRequests == 0);
            because.ItsTrue($"and the signer was asked each time ({outcome.SignerCalls} calls)", outcome.SignerCalls >= 5);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void CutOffAKeyStoreThatBlocksItsThread()
    {
        When.A<string>("refreshes, signs out and calls the resource with a key store that blocks the thread it signs on, and an HttpClient timeout of 300 ms", () => "blocking store", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            HttpClient http = new HttpClient(world) { Timeout = TimeSpan.FromMilliseconds(300) };
            using InMemoryDeviceKeyStore inner = new InMemoryDeviceKeyStore();
            using BlockingStore store = new BlockingStore(inner);
            DeviceKeyDpopProofSigner key = DeviceKeyDpopProofSigner.CreateAsync(store, Scope, DeviceKeyProtection.Software).GetAwaiter().GetResult().Value!;
            OauthServerProfile profile = new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            DpopTokenClient tokens = new DpopTokenClient(http, profile, ClientId, key, world.Clock);
            OauthTokens expiring = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromSeconds(30));
            OauthTokens tenMinutes = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromMinutes(10));
            DpopTokenSession session = new DpopTokenSession(tokens, expiring, key, world.Clock);
            try
            {
                Stopwatch watch = Stopwatch.StartNew();
                string refresh = Failure(() => tokens.RefreshAsync(expiring.RefreshToken!).GetAwaiter().GetResult());
                TimeSpan refreshTook = watch.Elapsed;
                watch.Restart();
                string sessionResult = Failure(() => session.GetAccessTokenAsync().GetAwaiter().GetResult());
                string signOut = Failure(() => session.RevokeAsync().GetAwaiter().GetResult());
                TimeSpan sessionTook = watch.Elapsed;
                watch.Restart();
                HttpClient proved = new HttpClient(new DpopHttpHandler(new DpopTokenSession(tokens, tenMinutes, key, world.Clock), world)) { Timeout = TimeSpan.FromMilliseconds(300) };
                string handler = Failure(() => proved.GetAsync(McpWorld.Resource).GetAwaiter().GetResult().Dispose());
                TimeSpan handlerTook = watch.Elapsed;
                return new BlockingOutcome(refresh, refreshTook, sessionResult, signOut, world.Revocations.Count, sessionTook, handler, handlerTook, store.Blocked, world.TokenRequests);
            }
            finally
            {
                store.Release();
            }
        })
        .TheTest
        .ShouldPass<BlockingOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the store really blocked its thread ({outcome.Blocked} times)", outcome.Blocked >= 3);
            because.ItsTrue($"the refresh fails once the time limit passes ({outcome.Refresh}, {outcome.RefreshTook.TotalMilliseconds:0} ms)", outcome.Refresh == "oauth:timeout" && outcome.RefreshTook < TimeSpan.FromSeconds(2));
            because.ItsTrue($"the session's refresh fails the same way ({outcome.Session})", outcome.Session == "oauth:timeout");
            because.ItsTrue($"and signing out isn't held by it ({outcome.SignOut}, {outcome.Revocations} revocation, {outcome.SessionTook.TotalMilliseconds:0} ms)", outcome.SignOut == "ok" && outcome.Revocations == 1 && outcome.SessionTook < TimeSpan.FromSeconds(3));
            because.ItsTrue($"the handler's request is cut off by the HttpClient's timeout ({outcome.Handler}, {outcome.HandlerTook.TotalMilliseconds:0} ms)", outcome.Handler != "ok" && outcome.HandlerTook < TimeSpan.FromSeconds(2));
            because.ItsTrue($"and nothing reached the token endpoint ({outcome.TokenRequests})", outcome.TokenRequests == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    /// <summary>"oauth:signing" for an OauthClientException around a DeviceKeySigningException, "oauth:timeout" around a cancellation, else what was thrown.</summary>
    private static string Failure(Action action)
    {
        try
        {
            action();
            return "ok";
        }
        catch (OauthClientException ex)
        {
            return ex.InnerException switch
            {
                DeviceKeySigningException => "oauth:signing",
                OperationCanceledException => "oauth:timeout",
                _ => "oauth:" + (ex.InnerException?.GetType().Name ?? "none"),
            };
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    /// <summary>A store that keeps its keys in an inner store but never answers a signature request, even when cancelled.</summary>
    private sealed class HangingStore : IDeviceKeyStore
    {
        private readonly IDeviceKeyStore _inner;

        public HangingStore(IDeviceKeyStore inner)
        {
            _inner = inner;
        }

        public Task<DeviceKeyCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => _inner.GetCapabilitiesAsync(cancellationToken);

        public Task<DeviceKeyResult<DeviceKeyInfo>> CreateAsync(DeviceKeyCreateRequest request, CancellationToken cancellationToken = default) => _inner.CreateAsync(request, cancellationToken);

        public Task<DeviceKeyResult<DeviceKeyInfo>> GetAsync(DeviceKeyId id, CancellationToken cancellationToken = default) => _inner.GetAsync(id, cancellationToken);

        public Task<DeviceKeyResult<IReadOnlyList<DeviceKeyInfo>>> ListAsync(string scope, CancellationToken cancellationToken = default) => _inner.ListAsync(scope, cancellationToken);

        public Task<DeviceKeyResult<bool>> DeleteAsync(DeviceKeyId id, CancellationToken cancellationToken = default) => _inner.DeleteAsync(id, cancellationToken);

        public Task<DeviceKeyResult<DeviceKeySignature>> SignAsync(DeviceKeyId id, byte[] data, string? promptReason = null, CancellationToken cancellationToken = default)
        {
            return new TaskCompletionSource<DeviceKeyResult<DeviceKeySignature>>().Task;
        }
    }

    /// <summary>A signer that isn't a device key: it has a real key's public half but can't sign.</summary>
    private sealed class BrokenSigner : IDpopProofSigner
    {
        private readonly DpopProofSigner _real;
        private int _calls;

        public BrokenSigner(DpopProofSigner real)
        {
            _real = real;
        }

        public Jwk Jwk => _real.Jwk;

        public string Thumbprint => _real.Thumbprint;

        public int Calls => _calls;

        public Task<string> ProofAsync(string method, Uri uri, DateTimeOffset now, string? accessToken = null, string? nonce = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            throw new CryptographicException("The key can't sign.");
        }
    }

    /// <summary>A store that signs on the calling thread and blocks it, as a store that signs synchronously does when its key hangs.</summary>
    private sealed class BlockingStore : IDeviceKeyStore, IDisposable
    {
        private readonly IDeviceKeyStore _inner;
        private readonly ManualResetEventSlim _released = new ManualResetEventSlim(false);
        private int _blocked;

        public BlockingStore(IDeviceKeyStore inner)
        {
            _inner = inner;
        }

        public int Blocked => _blocked;

        public void Release() => _released.Set();

        public void Dispose()
        {
            _released.Set();
        }

        public Task<DeviceKeyCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => _inner.GetCapabilitiesAsync(cancellationToken);

        public Task<DeviceKeyResult<DeviceKeyInfo>> CreateAsync(DeviceKeyCreateRequest request, CancellationToken cancellationToken = default) => _inner.CreateAsync(request, cancellationToken);

        public Task<DeviceKeyResult<DeviceKeyInfo>> GetAsync(DeviceKeyId id, CancellationToken cancellationToken = default) => _inner.GetAsync(id, cancellationToken);

        public Task<DeviceKeyResult<IReadOnlyList<DeviceKeyInfo>>> ListAsync(string scope, CancellationToken cancellationToken = default) => _inner.ListAsync(scope, cancellationToken);

        public Task<DeviceKeyResult<bool>> DeleteAsync(DeviceKeyId id, CancellationToken cancellationToken = default) => _inner.DeleteAsync(id, cancellationToken);

        public Task<DeviceKeyResult<DeviceKeySignature>> SignAsync(DeviceKeyId id, byte[] data, string? promptReason = null, CancellationToken cancellationToken = default)
        {
            // Blocks without watching the token, then signs: the work is done before a task is returned.
            Interlocked.Increment(ref _blocked);
            _released.Wait(TimeSpan.FromSeconds(5));
            return _inner.SignAsync(id, data, promptReason, cancellationToken);
        }
    }

    private sealed record SigningFailureOutcome(Dictionary<string, string> Results, bool FellBack, int ResourceCalls, string Mcp, int TokenRequests);

    private sealed record HangingOutcome(string First, string Second, TimeSpan Elapsed, string Cancelled, int TokenRequests);

    private sealed record BrokenSignerOutcome(Dictionary<string, string> Results, bool FellBack, int ResourceCalls, int TokenRequests, int SignerCalls);

    private sealed record BlockingOutcome(string Refresh, TimeSpan RefreshTook, string Session, string SignOut, int Revocations, TimeSpan SessionTook, string Handler, TimeSpan HandlerTook, int Blocked, int TokenRequests);
}
