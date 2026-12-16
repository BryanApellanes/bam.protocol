using System.Net;
using System.Net.Sockets;
using Bam.Logging;
using Bam.Protocol.Server;
using Bam.Server;
using Bam.Test;
using NSubstitute;

namespace Bam.Protocol.Tests;

/// <summary>
/// Pins bam.protocol#213: an HTTP request whose handling throws gets a 500 with a fixed body and a correlation id, not
/// the exception's message; the exception is logged and raised on the server side.
/// </summary>
[UnitTestMenu("BamServer HTTP error should")]
public class BamServerHttpErrorShould : UnitTestMenuContainer
{
    private const string Secret = @"connection to C:\secret\vault.db as admin failed";

    [UnitTest]
    public void SendAFixedBodyAndKeepTheExceptionServerSide()
    {
        BamServerOptions options = new BamServerOptions().UseFreePorts();
        InvalidOperationException thrown = new InvalidOperationException(Secret);
        IBamServerContextProvider provider = Substitute.For<IBamServerContextProvider>();
        provider.CreateServerContext(Arg.Any<HttpListenerContext>(), Arg.Any<string>()).Returns<IBamServerContext>(_ => throw thrown);
        options.ComponentRegistry.For<IBamServerContextProvider>().UseSingleton(provider);
        ILogger logger = Substitute.For<ILogger>();
        options.Logger = logger;

        When.A<BamServer>("answers an HTTP request whose handling throws a message carrying a path",
            () => new BamServer(options),
            (server) =>
            {
                Exception? raised = null;
                server.RequestExceptionThrown += (sender, args) => raised = (args as ErrorEventArgs)?.GetException();
                server.StartAsync().GetAwaiter().GetResult();
                try
                {
                    using HttpClient client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                    HttpResponseMessage response = client.GetAsync(Prefix(options)).GetAwaiter().GetResult();
                    string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    bool logged = logger.ReceivedCalls().Any(call => call.GetArguments().Any(argument => ReferenceEquals(argument, thrown)));
                    return new HttpErrorOutcome((int)response.StatusCode, body, ReferenceEquals(raised, thrown), logged, server.LastExceptionMessage);
                }
                finally
                {
                    server.Stop();
                }
            })
        .TheTest
        .ShouldPass<HttpErrorOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the response is a 500 ({outcome.StatusCode})", outcome.StatusCode == 500);
            because.ItsTrue($"the body doesn't carry the exception's message ({outcome.Body})", !outcome.Body.Contains("secret", StringComparison.OrdinalIgnoreCase) && !outcome.Body.Contains(Secret, StringComparison.Ordinal));
            because.ItsTrue($"the body is the fixed text with a correlation id ({outcome.Body})",
                outcome.Body.StartsWith("Internal server error (CorrelationId=", StringComparison.Ordinal) && outcome.Body.EndsWith(")", StringComparison.Ordinal)
                && outcome.Body.Length > "Internal server error (CorrelationId=)".Length);
            because.ItsTrue("the exception is raised through RequestExceptionThrown", outcome.Raised);
            because.ItsTrue("and logged with it", outcome.Logged);
            because.ItsTrue($"LastExceptionMessage keeps the real message server-side ({outcome.LastExceptionMessage})", outcome.LastExceptionMessage == Secret);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static string Prefix(BamServerOptions options)
    {
        string prefix = options.HttpHostBinding.ToString();
        return prefix.EndsWith("/", StringComparison.Ordinal) ? prefix : prefix + "/";
    }

    private sealed record HttpErrorOutcome(int StatusCode, string Body, bool Raised, bool Logged, string? LastExceptionMessage);
}
