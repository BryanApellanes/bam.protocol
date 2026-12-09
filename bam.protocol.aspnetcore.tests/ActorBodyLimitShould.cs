using Bam.Encryption;
using Bam.Protocol.Data.Common;
using Bam.Protocol.Profile;
using Bam.Protocol.Server;
using Bam.Test;
using Bam.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// Covers bam.protocol#126: <see cref="ActorAuthenticationMiddleware"/> bounds every request body by
/// <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/>, before buffering or the proof's digest reads it.
/// </summary>
[UnitTestMenu("Actor body limit should", Selector = "abl")]
public partial class ActorBodyLimitShould : UnitTestMenuContainer
{
    private const long Limit = 16 * 1024;

    private static readonly ActorAuthenticationOptions Bounded = new ActorAuthenticationOptions { MaxRequestBodyBytes = Limit };

    private static readonly IActorAdmission Everyone = new ConfiguredActorAdmission(new ActorAuthenticationOptions { OpenEnrollment = true });

    [UnitTest]
    public void RefuseADeclaredLengthOverTheLimitWithoutReadingIt()
    {
        When.A<ActorAuthenticationOptions>("gets an anonymous request declaring one byte over the limit",
            () => Bounded,
            options =>
            {
                CountingStream source = new CountingStream(new byte[Limit + 1]);
                DefaultHttpContext context = Requests.WithEndpoint(new AnonymousAccessAttribute());
                context.Request.Body = source;
                context.Request.ContentLength = Limit + 1;
                BodyOutcome outcome = Run(context, options, readsBody: true, Verifier(out _));
                return outcome with { SourceBytesRead = source.BytesRead };
            })
            .TheTest
            .ShouldPass<BodyOutcome>((because, outcome) =>
            {
                because.ItsTrue($"it is refused with 413 ({outcome.StatusCode})", outcome.StatusCode == StatusCodes.Status413PayloadTooLarge);
                because.ItsFalse("the pipeline did not continue", outcome.NextCalled);
                because.ItsTrue($"no byte of the body was read ({outcome.SourceBytesRead})", outcome.SourceBytesRead == 0);
                because.ItsTrue($"the body says so ({outcome.ResponseBody})", outcome.ResponseBody == ActorAuthenticationMiddleware.BodyTooLargeMessage);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CutOffAnUnsizedBodyOnceItPassesTheLimit()
    {
        When.A<ActorAuthenticationOptions>("gets an authenticated request with a 64 KiB body and no Content-Length, whose endpoint reads the body",
            () => Bounded,
            options =>
            {
                CountingStream source = new CountingStream(new byte[64 * 1024]);
                DefaultHttpContext context = Requests.WithEndpoint(new RequiredAccessAttribute(BamAccess.Execute));
                IActorTokenVerifier verifier = Verifier(out string token);
                context.Request.Headers[Headers.Authorization] = "Bearer " + token;
                context.Request.Body = source;
                BodyOutcome outcome = Run(context, options, readsBody: true, verifier);
                return outcome with { SourceBytesRead = source.BytesRead };
            })
            .TheTest
            .ShouldPass<BodyOutcome>((because, outcome) =>
            {
                because.ItsTrue("the pipeline reached the endpoint", outcome.NextCalled);
                because.ItsTrue($"the read past the limit ended with 413 ({outcome.StatusCode})", outcome.StatusCode == StatusCodes.Status413PayloadTooLarge);
                because.ItsTrue($"at most one byte past the limit was taken from the body ({outcome.SourceBytesRead} of {Limit})", outcome.SourceBytesRead <= Limit + 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CutOffAnUnsizedBodyOnAnAnonymousRoute()
    {
        When.A<ActorAuthenticationOptions>("gets an anonymous request with a 64 KiB body and no Content-Length, whose endpoint reads the body",
            () => Bounded,
            options =>
            {
                CountingStream source = new CountingStream(new byte[64 * 1024]);
                DefaultHttpContext context = Requests.WithEndpoint(new AnonymousAccessAttribute());
                context.Request.Body = source;
                BodyOutcome outcome = Run(context, options, readsBody: true, Verifier(out _));
                return outcome with { SourceBytesRead = source.BytesRead };
            })
            .TheTest
            .ShouldPass<BodyOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the read past the limit ended with 413 ({outcome.StatusCode})", outcome.StatusCode == StatusCodes.Status413PayloadTooLarge);
                because.ItsTrue($"at most one byte past the limit was taken from the body ({outcome.SourceBytesRead} of {Limit})", outcome.SourceBytesRead <= Limit + 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void LetABodyAtTheLimitThroughAndReadItTwice()
    {
        When.A<ActorAuthenticationOptions>("gets an authenticated request whose body is exactly the limit, and reads it twice",
            () => Bounded,
            options =>
            {
                byte[] body = Enumerable.Range(0, (int)Limit).Select(i => (byte)(i % 251)).ToArray();
                DefaultHttpContext context = Requests.WithEndpoint(new RequiredAccessAttribute(BamAccess.Execute));
                IActorTokenVerifier verifier = Verifier(out string token);
                context.Request.Headers[Headers.Authorization] = "Bearer " + token;
                context.Request.Body = new CountingStream(body);
                byte[]? first = null;
                byte[]? second = null;
                ActorAuthenticationMiddleware middleware = new ActorAuthenticationMiddleware(async ctx =>
                {
                    first = await ReadAllAsync(ctx.Request.Body);
                    ctx.Request.Body.Position = 0;
                    second = await ReadAllAsync(ctx.Request.Body);
                }, options);
                middleware.InvokeAsync(context, verifier, new AnonymousActorProvider(), Everyone).GetAwaiter().GetResult();
                return new RereadOutcome(context.Response.StatusCode, first is not null && first.SequenceEqual(body), second is not null && second.SequenceEqual(body));
            })
            .TheTest
            .ShouldPass<RereadOutcome>((because, outcome) =>
            {
                because.ItsTrue($"it is not refused ({outcome.StatusCode})", outcome.StatusCode == StatusCodes.Status200OK);
                because.ItsTrue("the endpoint reads the whole body", outcome.FirstMatches);
                because.ItsTrue("it can read it again, as the request proof does", outcome.SecondMatches);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void LowerTheServersOwnLimitToTheConfiguredOne()
    {
        When.A<ActorAuthenticationOptions>("gets anonymous requests declaring a length and declaring none on a server whose own limit is 30 MB, and one on a server whose limit is smaller",
            () => Bounded,
            options =>
            {
                ServerLimit high = new ServerLimit(30_000_000);
                DefaultHttpContext highContext = Requests.WithEndpoint(new AnonymousAccessAttribute());
                highContext.Features.Set<IHttpMaxRequestBodySizeFeature>(high);
                highContext.Request.ContentLength = 0;
                Run(highContext, options, readsBody: false, Verifier(out _));
                ServerLimit chunked = new ServerLimit(30_000_000);
                DefaultHttpContext chunkedContext = Requests.WithEndpoint(new AnonymousAccessAttribute());
                chunkedContext.Features.Set<IHttpMaxRequestBodySizeFeature>(chunked);
                chunkedContext.Request.ContentLength = null;
                Run(chunkedContext, options, readsBody: false, Verifier(out _));
                ServerLimit low = new ServerLimit(1024);
                DefaultHttpContext lowContext = Requests.WithEndpoint(new AnonymousAccessAttribute());
                lowContext.Features.Set<IHttpMaxRequestBodySizeFeature>(low);
                lowContext.Request.ContentLength = null;
                Run(lowContext, options, readsBody: false, Verifier(out _));
                return new ServerLimitOutcome(high.MaxRequestBodySize, chunked.MaxRequestBodySize, low.MaxRequestBodySize,
                    ActorAuthenticationMiddleware.ServerLimitFor(100L * 1024 * 1024, null));
            })
            .TheTest
            .ShouldPass<ServerLimitOutcome>((because, outcome) =>
            {
                because.ItsTrue($"with a declared length, a higher server limit is lowered to the configured one ({outcome.High})", outcome.High == Limit);
                because.ItsTrue($"with none, to the limit plus room for chunk framing, at least 64 KiB ({outcome.Chunked}; bam.protocol#188)",
                    outcome.Chunked == Limit + ActorAuthenticationMiddleware.ChunkedFramingFloor);
                because.ItsTrue($"a large limit gets framing room equal to itself ({outcome.LargeChunked})", outcome.LargeChunked == 2L * 100 * 1024 * 1024);
                because.ItsTrue($"a lower one is kept, and never raised ({outcome.Low})", outcome.Low == 1024);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RaiseTheServersLimitOnlyWhenNothingEarlierSetIt()
    {
        // bam.protocol#187: a cap above the server-wide limit used to get Kestrel's 413 below the cap.
        When.A<ActorAuthenticationOptions>("gets anonymous requests on a server whose own limit is 8 KiB, below the 16 KiB cap: at that limit declared and chunked, at a lower limit an earlier middleware set, and through the constructor that doesn't know the server's limit",
            () => Bounded,
            options =>
            {
                const long ServerWide = 8 * 1024;
                IOptions<KestrelServerOptions> kestrel = Options.Create(new KestrelServerOptions());
                kestrel.Value.Limits.MaxRequestBodySize = ServerWide;
                IOptions<KestrelServerOptions> kestrelAtCap = Options.Create(new KestrelServerOptions());
                kestrelAtCap.Value.Limits.MaxRequestBodySize = Limit;
                return new RaiseOutcome(
                    LimitAfter(options, kestrel, ServerWide, 12 * 1024),
                    LimitAfter(options, kestrel, ServerWide, null),
                    LimitAfter(options, kestrel, 4 * 1024, 2 * 1024),
                    LimitAfter(options, null, ServerWide, 12 * 1024),
                    LimitAfter(options, kestrelAtCap, Limit, null),
                    LimitAfter(options, kestrel, ServerWide, 12 * 1024, new RouteLimit(ServerWide)),
                    ActorAuthenticationMiddleware.ShouldSetServerLimit(null, null, Limit),
                    ActorAuthenticationMiddleware.ShouldSetServerLimit(Limit, Limit, Limit));
            })
            .TheTest
            .ShouldPass<RaiseOutcome>((because, outcome) =>
            {
                because.ItsTrue($"with a declared length, the server-wide limit is raised to the cap ({outcome.Declared})", outcome.Declared == Limit);
                because.ItsTrue($"with none, to the cap plus framing room ({outcome.Chunked})", outcome.Chunked == ActorAuthenticationMiddleware.ServerLimitFor(Limit, null));
                because.ItsTrue($"a limit an earlier middleware set is kept ({outcome.SetEarlier})", outcome.SetEarlier == 4 * 1024);
                because.ItsTrue($"without the server's settings nothing is raised ({outcome.Unknown})", outcome.Unknown == 8 * 1024);
                because.ItsTrue($"a server limit equal to the cap is raised for a chunked body to the cap plus framing room ({outcome.ChunkedAtCap}; bam.protocol#188)",
                    outcome.ChunkedAtCap == ActorAuthenticationMiddleware.ServerLimitFor(Limit, null));
                because.ItsTrue($"a route's own limit is kept, even when it equals the server-wide one ({outcome.RouteLimit})", outcome.RouteLimit == 8 * 1024);
                because.ItsTrue("an unlimited request is still lowered", outcome.UnlimitedLowered);
                because.ItsTrue("a limit already at the target is left alone", !outcome.AtTargetSet);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static long? LimitAfter(ActorAuthenticationOptions options, IOptions<KestrelServerOptions>? kestrel, long current, long? declaredLength, RouteLimit? routeLimit = null)
    {
        ServerLimit limit = new ServerLimit(current);
        DefaultHttpContext context = routeLimit is null
            ? Requests.WithEndpoint(new AnonymousAccessAttribute())
            : Requests.WithEndpoint(new AnonymousAccessAttribute(), routeLimit);
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(limit);
        context.Request.ContentLength = declaredLength;
        context.Response.Body = new MemoryStream();
        RequestDelegate next = _ => Task.CompletedTask;
        ActorAuthenticationMiddleware middleware = kestrel is null
            ? new ActorAuthenticationMiddleware(next, options)
            : new ActorAuthenticationMiddleware(next, options, kestrel);
        middleware.InvokeAsync(context, Verifier(out _), new AnonymousActorProvider(), Everyone).GetAwaiter().GetResult();
        return limit.MaxRequestBodySize;
    }

    [UnitTest]
    public void RefuseALimitOutOfRange()
    {
        When.A<ActorAuthenticationOptions>("builds the middleware with limits of 0, -1, the maximum plus one, and the maximum",
            () => new ActorAuthenticationOptions(),
            _ => new RangeOutcome(
                Build(0),
                Build(-1),
                Build(ActorAuthenticationOptions.MaximumRequestBodyBytesLimit + 1),
                Build(ActorAuthenticationOptions.MaximumRequestBodyBytesLimit),
                new ActorAuthenticationOptions().MaxRequestBodyBytes))
            .TheTest
            .ShouldPass<RangeOutcome>((because, outcome) =>
            {
                because.ItsTrue($"zero is refused ({outcome.Zero})", outcome.Zero == nameof(InvalidOperationException));
                because.ItsTrue($"so is a negative limit ({outcome.Negative})", outcome.Negative == nameof(InvalidOperationException));
                because.ItsTrue($"so is one over the maximum ({outcome.OverMax})", outcome.OverMax == nameof(InvalidOperationException));
                because.ItsTrue($"the maximum is accepted ({outcome.AtMax})", outcome.AtMax == "built");
                because.ItsTrue($"the default is 1 MiB ({outcome.Default})", outcome.Default == 1024 * 1024);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static string Build(long limit)
    {
        try
        {
            ActorAuthenticationMiddleware unused = new ActorAuthenticationMiddleware(_ => Task.CompletedTask, new ActorAuthenticationOptions { MaxRequestBodyBytes = limit });
            return unused is null ? "null" : "built";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    private static IActorTokenVerifier Verifier(out string token)
    {
        EccKeyPair pair = TestKeys.NewEcc();
        FakeKeySetResolver resolver = new FakeKeySetResolver().Add(TestKeys.KeySet("alice", pair));
        token = TestKeys.ClientToken(pair, "alice");
        return new SignedActorTokenVerifier(resolver, new ActorAuthenticationOptions());
    }

    private static BodyOutcome Run(DefaultHttpContext context, ActorAuthenticationOptions options, bool readsBody, IActorTokenVerifier verifier)
    {
        bool nextCalled = false;
        context.Response.Body = new MemoryStream();
        ActorAuthenticationMiddleware middleware = new ActorAuthenticationMiddleware(async ctx =>
        {
            nextCalled = true;
            if (readsBody)
            {
                await ReadAllAsync(ctx.Request.Body);
            }
        }, options);
        middleware.InvokeAsync(context, verifier, new AnonymousActorProvider(), Everyone).GetAwaiter().GetResult();
        context.Response.Body.Position = 0;
        string responseBody = new StreamReader(context.Response.Body).ReadToEnd();
        return new BodyOutcome(nextCalled, context.Response.StatusCode, 0, responseBody);
    }

    private static async Task<byte[]> ReadAllAsync(Stream body)
    {
        using MemoryStream copy = new MemoryStream();
        await body.CopyToAsync(copy);
        return copy.ToArray();
    }

    /// <summary>A non-seekable body that counts the bytes taken from it, like a network body.</summary>
    private sealed class CountingStream : Stream
    {
        private readonly MemoryStream _inner;

        public CountingStream(byte[] bytes)
        {
            _inner = new MemoryStream(bytes);
        }

        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int got = _inner.Read(buffer, offset, count);
            BytesRead += got;
            return got;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A server body limit that can still change.</summary>
    private sealed class ServerLimit : IHttpMaxRequestBodySizeFeature
    {
        public ServerLimit(long? limit)
        {
            MaxRequestBodySize = limit;
        }

        public bool IsReadOnly => false;

        public long? MaxRequestBodySize { get; set; }
    }

    private sealed record RaiseOutcome(long? Declared, long? Chunked, long? SetEarlier, long? Unknown, long? ChunkedAtCap, long? RouteLimit, bool UnlimitedLowered, bool AtTargetSet);

    /// <summary>A route's own body limit, as <c>[RequestSizeLimit]</c> records it.</summary>
    private sealed class RouteLimit : IRequestSizeLimitMetadata
    {
        public RouteLimit(long? limit)
        {
            MaxRequestBodySize = limit;
        }

        public long? MaxRequestBodySize { get; }
    }

    private sealed record BodyOutcome(bool NextCalled, int StatusCode, long SourceBytesRead, string ResponseBody);

    private sealed record RereadOutcome(int StatusCode, bool FirstMatches, bool SecondMatches);

    private sealed record ServerLimitOutcome(long? High, long? Chunked, long? Low, long LargeChunked);

    private sealed record RangeOutcome(string Zero, string Negative, string OverMax, string AtMax, long Default);
}
