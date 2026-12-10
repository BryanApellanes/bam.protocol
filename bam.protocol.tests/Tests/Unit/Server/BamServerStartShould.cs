using System.Net;
using System.Net.Sockets;
using Bam.Protocol.Server;
using Bam.Server;
using Bam.Test;

namespace Bam.Protocol.Tests;

/// <summary>
/// Pins bam.protocol#205: <see cref="BamServer.StartAsync"/> faults when a listener can't bind, closes any listener that
/// did bind, and fires <see cref="BamServer.Started"/> only when every listener bound.
/// </summary>
[UnitTestMenu("BamServer start should")]
public class BamServerStartShould : UnitTestMenuContainer
{
    [UnitTest]
    public void FaultWhenTheTcpPortIsInUseAndCloseTheHttpListener()
    {
        BamServerOptions options = new BamServerOptions().UseFreePorts();
        When.A<BamServer>("starts while another socket holds its TCP port",
            () => new BamServer(options),
            (server) =>
            {
                TcpListener blocker = new TcpListener(IPAddress.Any, options.TcpPort);
                blocker.Start();
                try
                {
                    return StartAndObserve(server, options);
                }
                finally
                {
                    blocker.Stop();
                }
            })
        .TheTest
        .ShouldPass<StartOutcome>((because, outcome) =>
        {
            AssertFailedStart(because, outcome, $"TCP {IPAddress.Any}:{options.TcpPort}");
            because.ItsTrue("the HTTP listener that had bound is closed", outcome.HttpPrefixFree);
            because.ItsTrue("and so is the UDP port, which was never bound", outcome.UdpPortFree);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FaultWhenTheHttpPrefixIsTaken()
    {
        BamServerOptions options = new BamServerOptions().UseFreePorts();
        When.A<BamServer>("starts while another listener holds its HTTP prefix",
            () => new BamServer(options),
            (server) =>
            {
                HttpListener blocker = new HttpListener();
                blocker.Prefixes.Add(Prefix(options));
                blocker.Start();
                try
                {
                    return StartAndObserve(server, options);
                }
                finally
                {
                    blocker.Close();
                }
            })
        .TheTest
        .ShouldPass<StartOutcome>((because, outcome) =>
        {
            AssertFailedStart(because, outcome, $"HTTP {options.HttpHostBinding}");
            because.ItsTrue("the TCP port was left free", outcome.TcpPortFree);
            because.ItsTrue("and so was the UDP port", outcome.UdpPortFree);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FaultWhenTheUdpPortIsInUseAndCloseTheOtherListeners()
    {
        BamServerOptions options = new BamServerOptions().UseFreePorts();
        When.A<BamServer>("starts while another socket holds its UDP port",
            () => new BamServer(options),
            (server) =>
            {
                using UdpClient blocker = new UdpClient(new IPEndPoint(IPAddress.Any, options.UdpPort));
                return StartAndObserve(server, options);
            })
        .TheTest
        .ShouldPass<StartOutcome>((because, outcome) =>
        {
            AssertFailedStart(because, outcome, $"UDP {IPAddress.Any}:{options.UdpPort}");
            because.ItsTrue("the TCP listener that had bound is closed", outcome.TcpPortFree);
            because.ItsTrue("and so is the HTTP listener", outcome.HttpPrefixFree);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void StartAndFireStartedWhenEveryListenerBinds()
    {
        BamServerOptions options = new BamServerOptions().UseFreePorts();
        When.A<BamServer>("starts with every port free",
            () => new BamServer(options),
            (server) =>
            {
                bool started = false;
                server.Started += (_, _) => started = true;
                server.StartAsync().GetAwaiter().GetResult();
                bool held = !TcpPortFree(options.TcpPort) && !UdpPortFree(options.UdpPort) && !HttpPrefixFree(options);
                server.Stop();
                bool released = TcpPortFree(options.TcpPort) && UdpPortFree(options.UdpPort) && HttpPrefixFree(options);
                return new RunOutcome(started, server.LastExceptionMessage, held, released);
            })
        .TheTest
        .ShouldPass<RunOutcome>((because, outcome) =>
        {
            because.ItsTrue("Started fired", outcome.StartedFired);
            because.ItsTrue($"no start failure was recorded ({outcome.LastExceptionMessage})", string.IsNullOrEmpty(outcome.LastExceptionMessage));
            because.ItsTrue("its HTTP, TCP and UDP listeners were bound while it ran", outcome.ListenersHeld);
            because.ItsTrue("and all three were released when it stopped", outcome.PortsReleased);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FaultWhenAnotherServerInThisProcessHoldsTheHttpBinding()
    {
        BamServerOptions firstOptions = new BamServerOptions().UseFreePorts();
        BamServerOptions secondOptions = new BamServerOptions().UseFreePorts();
        secondOptions.HttpHostBinding = firstOptions.HttpHostBinding;
        When.A<BamServer>("starts on an HTTP binding a running server in this process holds",
            () => new BamServer(secondOptions),
            (second) =>
            {
                BamServer first = new BamServer(firstOptions);
                first.StartAsync().GetAwaiter().GetResult();
                try
                {
                    StartOutcome outcome = StartAndObserve(second, secondOptions);
                    return new SharedBindingOutcome(outcome, !HttpPrefixFree(firstOptions), !TcpPortFree(firstOptions.TcpPort));
                }
                finally
                {
                    first.Stop();
                }
            })
        .TheTest
        .ShouldPass<SharedBindingOutcome>((because, outcome) =>
        {
            AssertFailedStart(because, outcome.Second, $"HTTP {secondOptions.HttpHostBinding}");
            because.ItsTrue("the second server's TCP and UDP ports were left free", outcome.Second.TcpPortFree && outcome.Second.UdpPortFree);
            because.ItsTrue("the first server still holds the HTTP binding", outcome.FirstStillHoldsHttp);
            because.ItsTrue("and its TCP port", outcome.FirstStillHoldsTcp);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LeaveARunningServerRunningWhenStartIsCalledAgain()
    {
        BamServerOptions options = new BamServerOptions().UseFreePorts();
        When.A<BamServer>("is started a second time while it runs",
            () => new BamServer(options),
            (server) =>
            {
                server.StartAsync().GetAwaiter().GetResult();
                try
                {
                    Exception? thrown = null;
                    try
                    {
                        server.StartAsync().GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        thrown = ex;
                    }

                    bool held = !TcpPortFree(options.TcpPort) && !UdpPortFree(options.UdpPort) && !HttpPrefixFree(options);
                    return new RestartOutcome(thrown?.GetType().Name, held);
                }
                finally
                {
                    server.Stop();
                }
            })
        .TheTest
        .ShouldPass<RestartOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the second start faulted with {nameof(BamServerStartException)} ({outcome.Thrown})", outcome.Thrown == nameof(BamServerStartException));
            because.ItsTrue("and the running server still holds its HTTP, TCP and UDP listeners", outcome.ListenersStillHeld);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static StartOutcome StartAndObserve(BamServer server, BamServerOptions options)
    {
        bool started = false;
        bool startFailed = false;
        server.Started += (_, _) => started = true;
        server.StartExceptionThrown += (_, _) => startFailed = true;
        Exception? thrown = null;
        try
        {
            server.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        return new StartOutcome(thrown?.GetType().Name, thrown?.Message, started, startFailed, server.LastExceptionMessage,
            TcpPortFree(options.TcpPort), UdpPortFree(options.UdpPort), HttpPrefixFree(options));
    }

    private static void AssertFailedStart(Because because, StartOutcome outcome, string listener)
    {
        because.ItsTrue($"StartAsync faulted with {nameof(BamServerStartException)} ({outcome.Thrown}: {outcome.Message})", outcome.Thrown == nameof(BamServerStartException));
        because.ItsTrue($"its message names the listener that didn't bind, {listener} ({outcome.Message})", outcome.Message?.Contains(listener, StringComparison.Ordinal) == true);

        because.ItsTrue("Started didn't fire", !outcome.StartedFired);
        because.ItsTrue("StartExceptionThrown did", outcome.StartExceptionFired);
        because.ItsTrue($"LastExceptionMessage holds the cause ({outcome.LastExceptionMessage})", !string.IsNullOrEmpty(outcome.LastExceptionMessage));
    }

    private static string Prefix(BamServerOptions options)
    {
        string prefix = options.HttpHostBinding.ToString();
        return prefix.EndsWith("/", StringComparison.Ordinal) ? prefix : prefix + "/";
    }

    private static bool TcpPortFree(int port)
    {
        try
        {
            TcpListener probe = new TcpListener(IPAddress.Any, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static bool UdpPortFree(int port)
    {
        try
        {
            using UdpClient probe = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static bool HttpPrefixFree(BamServerOptions options)
    {
        HttpListener probe = new HttpListener();
        try
        {
            probe.Prefixes.Add(Prefix(options));
            probe.Start();
            return true;
        }
        catch (HttpListenerException)
        {
            return false;
        }
        finally
        {
            probe.Close();
        }
    }

    private sealed record StartOutcome(string? Thrown, string? Message, bool StartedFired, bool StartExceptionFired, string? LastExceptionMessage,
        bool TcpPortFree, bool UdpPortFree, bool HttpPrefixFree);

    private sealed record SharedBindingOutcome(StartOutcome Second, bool FirstStillHoldsHttp, bool FirstStillHoldsTcp);

    private sealed record RestartOutcome(string? Thrown, bool ListenersStillHeld);

    private sealed record RunOutcome(bool StartedFired, string? LastExceptionMessage, bool ListenersHeld, bool PortsReleased);
}
