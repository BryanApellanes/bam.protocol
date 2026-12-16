using Bam.Protocol.Server;
using Bam.Test;
using NSubstitute;

namespace Bam.Protocol.Tests;

/// <summary>
/// Pins bam.protocol#227: one <see cref="DefaultBamResponseProvider"/> answers every request a server handles, so a
/// response must be built from its own request's initialization even when another request starts while it is being
/// processed.
/// </summary>
[UnitTestMenu("DefaultBamResponseProvider should")]
public class DefaultBamResponseProviderShould : UnitTestMenuContainer
{
    [UnitTest]
    public void AnswerEachOverlappingRequestOnItsOwnStream()
    {
        HoldFirstRequestProcessor processor = new HoldFirstRequestProcessor();
        When.A<DefaultBamResponseProvider>("answers request A, and request B starts and finishes while A is still processing",
            () => new DefaultBamResponseProvider(Substitute.For<IAuthorizationCalculator>(), processor),
            (provider) =>
            {
                MemoryStream streamA = new MemoryStream();
                MemoryStream streamB = new MemoryStream();
                BamServerInitializationContext initializationA = Initialization("A", streamA);
                BamServerInitializationContext initializationB = Initialization("B", streamB);

                Task<IBamResponse> answerA = Task.Run(() => provider.CreateResponse(initializationA));
                bool aStarted = processor.FirstEntered.Wait(TimeSpan.FromSeconds(10));
                IBamResponse responseB = provider.CreateResponse(initializationB);
                processor.ReleaseFirst.Set();
                IBamResponse responseA = answerA.Wait(TimeSpan.FromSeconds(10)) ? answerA.Result : throw new TimeoutException("request A never finished");

                return new OverlapOutcome(
                    aStarted,
                    ReferenceEquals(responseA.OutputStream, streamA),
                    (responseA as BamResponse<object>)?.Content as string,
                    ReferenceEquals(responseB.OutputStream, streamB),
                    (responseB as BamResponse<object>)?.Content as string);
            })
        .TheTest
        .ShouldPass<OverlapOutcome>((because, outcome) =>
        {
            because.ItsTrue("request A was still processing when B started", outcome.AStartedFirst);
            because.ItsTrue("A's response writes to A's stream, not B's", outcome.AOnItsOwnStream);
            because.ItsTrue($"A's response carries A's result ({outcome.AContent})", outcome.AContent == "A");
            because.ItsTrue("B's response writes to B's stream", outcome.BOnItsOwnStream);
            because.ItsTrue($"B's response carries B's result ({outcome.BContent})", outcome.BContent == "B");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void SendAccessDeniedWithTheSameBodyShape()
    {
        When.A<DefaultBamResponseProvider>("answers a request whose access is denied",
            () => new DefaultBamResponseProvider(Substitute.For<IAuthorizationCalculator>(), Substitute.For<IBamRequestProcessor>()),
            (provider) =>
            {
                MemoryStream stream = new MemoryStream();
                IBamResponse response = provider.CreateResponse(Initialization("denied", stream, BamAccess.Denied));
                return new DeniedOutcome(response.StatusCode, ReferenceEquals(response.OutputStream, stream), (response as BamResponse<object>)?.Content as AccessDeniedContent);
            })
        .TheTest
        .ShouldPass<DeniedOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the status is 403 ({outcome.StatusCode})", outcome.StatusCode == 403);
            because.ItsTrue("it writes to the denied request's stream", outcome.OnItsOwnStream);
            because.ItsTrue($"the body says Access Denied ({outcome.Content?.Message})", outcome.Content?.Message == "Access Denied");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static BamServerInitializationContext Initialization(string name, Stream output, BamAccess access = BamAccess.Execute)
    {
        IAuthorizationCalculation calculation = Substitute.For<IAuthorizationCalculation>();
        calculation.Access.Returns(access);
        IBamServerContext serverContext = Substitute.For<IBamServerContext>();
        serverContext.OutputStream.Returns(output);
        serverContext.AuthorizationCalculation.Returns(calculation);
        serverContext.RequestId.Returns(name);
        return new TcpBamServerInitializationContext { ServerContext = serverContext, Status = InitializationStatus.Success };
    }

    /// <summary>
    /// Holds the first request inside processing until the test releases it, and returns each request's id as its result.
    /// </summary>
    private sealed class HoldFirstRequestProcessor : IBamRequestProcessor
    {
        private int _calls;

        public ManualResetEventSlim FirstEntered { get; } = new ManualResetEventSlim(false);

        public ManualResetEventSlim ReleaseFirst { get; } = new ManualResetEventSlim(false);

        public object ProcessRequestContext(IBamServerContext serverContext)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                FirstEntered.Set();
                ReleaseFirst.Wait(TimeSpan.FromSeconds(10));
            }

            return serverContext.RequestId;
        }
    }

    private sealed record OverlapOutcome(bool AStartedFirst, bool AOnItsOwnStream, string? AContent, bool BOnItsOwnStream, string? BContent);

    private sealed record DeniedOutcome(int StatusCode, bool OnItsOwnStream, AccessDeniedContent? Content);
}
