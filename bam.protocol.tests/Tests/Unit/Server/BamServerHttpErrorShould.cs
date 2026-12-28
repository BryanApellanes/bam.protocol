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
    private const string Forged = "bad\r\n[ERROR] forged entry";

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
                    string correlationId = CorrelationIdIn(body);
                    bool logged = logger.ReceivedCalls().Any(call => call.GetArguments().Any(argument => ReferenceEquals(argument, thrown)));
                    bool loggedWithId = correlationId.Length > 0 && logger.ReceivedCalls().Any(call =>
                        call.GetArguments().Any(argument => ReferenceEquals(argument, thrown))
                        && call.GetArguments().Any(argument => Mentions(argument, correlationId)));
                    return new HttpErrorOutcome((int)response.StatusCode, body, correlationId, ReferenceEquals(raised, thrown), logged, loggedWithId, server.LastExceptionMessage);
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
            because.ItsTrue($"the body is the fixed text with its correlation id ({outcome.Body})", outcome.Body == BamServer.InternalErrorBody(outcome.CorrelationId));
            because.ItsTrue($"the correlation id is 32 hex characters of randomness, not a Cuid ({outcome.CorrelationId})",
                outcome.CorrelationId.Length == 32 && outcome.CorrelationId.All(Uri.IsHexDigit));
            because.ItsTrue("the exception is raised through RequestExceptionThrown", outcome.Raised);
            because.ItsTrue("and logged", outcome.Logged);
            because.ItsTrue("in an entry that carries the same correlation id, so a client's report finds it", outcome.LoggedWithId);
            because.ItsTrue($"LastExceptionMessage keeps the real message server-side ({outcome.LastExceptionMessage})", outcome.LastExceptionMessage == Secret);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void MakeEachCorrelationIdFreshAndOpaque()
    {
        When.A<BamServer>("makes 1,000 correlation ids",
            () => new BamServer(new BamServerOptions().UseFreePorts()),
            (_) => Enumerable.Range(0, 1000).Select(index => BamServer.NewCorrelationId()).ToList())
        .TheTest
        .ShouldPass<List<string>>((because, ids) =>
        {
            because.ItsTrue("each is 32 lowercase hex characters", ids.All(id => id.Length == 32 && id.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))));
            because.ItsTrue("no two are the same", ids.Distinct(StringComparer.Ordinal).Count() == ids.Count);
            because.ItsTrue("no two share a prefix the way a clock or counter would", ids.Select(id => id.Substring(0, 8)).Distinct(StringComparer.Ordinal).Count() > 990);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LogAForgedLineBreakInAnHttpHandlerMessageOnOneLine()
    {
        BamServerOptions options = new BamServerOptions().UseFreePorts();
        InvalidOperationException thrown = new InvalidOperationException(Forged);
        IBamServerContextProvider provider = Substitute.For<IBamServerContextProvider>();
        provider.CreateServerContext(Arg.Any<HttpListenerContext>(), Arg.Any<string>()).Returns<IBamServerContext>(_ => throw thrown);
        options.ComponentRegistry.For<IBamServerContextProvider>().UseSingleton(provider);
        ILogger logger = Substitute.For<ILogger>();
        options.Logger = logger;

        When.A<BamServer>("logs an HTTP handler exception whose message carries CR/LF and a fake entry (bam.protocol#226)",
            () => new BamServer(options),
            (server) =>
            {
                server.StartAsync().GetAwaiter().GetResult();
                try
                {
                    using HttpClient client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                    client.GetAsync(Prefix(options)).GetAwaiter().GetResult();
                    return LoggedEntry(logger, "Error processing http request", thrown);
                }
                finally
                {
                    server.Stop();
                }
            })
        .TheTest
        .ShouldPass<LoggedEntryOutcome>((because, outcome) => AssertOneEscapedLine(because, outcome))
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LogAForgedLineBreakInATcpHandlerMessageOnOneLine()
    {
        BamServerOptions options = new BamServerOptions().UseFreePorts();
        InvalidOperationException thrown = new InvalidOperationException(Forged);
        IBamServerContextProvider provider = Substitute.For<IBamServerContextProvider>();
        provider.CreateServerContext(Arg.Any<TcpClient>(), Arg.Any<string>()).Returns<IBamServerContext>(_ => throw thrown);
        options.ComponentRegistry.For<IBamServerContextProvider>().UseSingleton(provider);
        ILogger logger = Substitute.For<ILogger>();
        options.Logger = logger;

        When.A<TcpRequestServer>("logs a TCP handler exception whose message carries CR/LF and a fake entry (bam.protocol#226)",
            () => new TcpRequestServer(options),
            (server) =>
            {
                using TcpClient client = new TcpClient();
                server.HandleTcpRequestFor(client, "tcp-request");
                return LoggedEntry(logger, "Error processing tcp request", thrown);
            })
        .TheTest
        .ShouldPass<LoggedEntryOutcome>((because, outcome) => AssertOneEscapedLine(because, outcome))
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LogAForgedLineBreakInATcpAcceptLoopMessageOnOneLine()
    {
        BamServerOptions options = new BamServerOptions().UseFreePorts();
        InvalidOperationException thrown = new InvalidOperationException(Forged);
        ILogger logger = Substitute.For<ILogger>();
        options.Logger = logger;

        When.A<TcpRequestServer>("logs an exception escaping a TCP request, whose message carries CR/LF and a fake entry (bam.protocol#226)",
            () => new TcpRequestServer(options) { Throw = thrown },
            (server) =>
            {
                server.StartAsync().GetAwaiter().GetResult();
                try
                {
                    using TcpClient client = new TcpClient();
                    client.Connect(IPAddress.Loopback, options.TcpPort);
                    DateTime deadline = DateTime.UtcNow.AddSeconds(15);
                    LoggedEntryOutcome outcome = LoggedEntry(logger, "Error parsing tcp request", thrown);
                    while (!outcome.Found && DateTime.UtcNow < deadline)
                    {
                        Thread.Sleep(50);
                        outcome = LoggedEntry(logger, "Error parsing tcp request", thrown);
                    }

                    return outcome;
                }
                finally
                {
                    server.Stop();
                }
            })
        .TheTest
        .ShouldPass<LoggedEntryOutcome>((because, outcome) => AssertOneEscapedLine(because, outcome))
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static void AssertOneEscapedLine(Because because, LoggedEntryOutcome outcome)
    {
        because.ItsTrue("the error entry was logged with the exception object whole", outcome.Found);
        because.ItsTrue($"the rendered entry is one line ({outcome.Rendered})", outcome.Rendered.IndexOfAny(['\r', '\n', '\u0085', '\u2028', '\u2029']) < 0);
        because.ItsTrue($"and shows the escapes ({outcome.Rendered})", outcome.Rendered.EndsWith(": bad\\r\\n[ERROR] forged entry", StringComparison.Ordinal));
    }

    private static LoggedEntryOutcome LoggedEntry(ILogger logger, string signatureStart, Exception thrown)
    {
        foreach (NSubstitute.Core.ICall call in logger.ReceivedCalls())
        {
            object?[] arguments = call.GetArguments();
            if (arguments.Length == 3
                && arguments[0] is string signature
                && signature.StartsWith(signatureStart, StringComparison.Ordinal)
                && ReferenceEquals(arguments[1], thrown)
                && arguments[2] is string[] values)
            {
                return new LoggedEntryOutcome(true, string.Format(System.Globalization.CultureInfo.InvariantCulture, signature, values));
            }
        }

        return new LoggedEntryOutcome(false, string.Empty);
    }

    private static string CorrelationIdIn(string body)
    {
        const string start = "(CorrelationId=";
        int at = body.IndexOf(start, StringComparison.Ordinal);
        int end = body.LastIndexOf(')');
        return at < 0 || end <= at ? string.Empty : body.Substring(at + start.Length, end - at - start.Length);
    }

    private static bool Mentions(object? argument, string value)
    {
        return argument switch
        {
            string text => text == value,
            IEnumerable<object?> items => items.Any(item => item is string text && text == value),
            _ => false,
        };
    }

    private static string Prefix(BamServerOptions options)
    {
        string prefix = options.HttpHostBinding.ToString();
        return prefix.EndsWith("/", StringComparison.Ordinal) ? prefix : prefix + "/";
    }

    private sealed record LoggedEntryOutcome(bool Found, string Rendered);

    /// <summary>
    /// Reaches <see cref="BamServer.HandleTcpRequest"/> directly, or makes it throw so the accept loop's own catch logs.
    /// </summary>
    private sealed class TcpRequestServer : BamServer
    {
        public TcpRequestServer(BamServerOptions options) : base(options)
        {
        }

        public Exception? Throw { get; init; }

        public void HandleTcpRequestFor(TcpClient client, string requestId)
        {
            HandleTcpRequest(client, requestId);
        }

        protected override void HandleTcpRequest(TcpClient client, string requestId)
        {
            if (Throw is not null)
            {
                throw Throw;
            }

            base.HandleTcpRequest(client, requestId);
        }
    }

    private sealed record HttpErrorOutcome(int StatusCode, string Body, string CorrelationId, bool Raised, bool Logged, bool LoggedWithId, string? LastExceptionMessage);
}
