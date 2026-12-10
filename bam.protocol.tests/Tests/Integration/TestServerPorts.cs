using System.Net;
using System.Net.Sockets;
using Bam.Protocol.Server;
using Bam.Server;

namespace Bam.Protocol.Tests;

/// <summary>
/// Gives an integration test's <see cref="BamServer"/> ports the OS reports free, and fails the test at once when the
/// server's HTTP or TCP listener didn't start (bam.protocol#193).
/// </summary>
/// <remarks>
/// A port derived from the server's random name (<see cref="BamServerOptions.UseNameBasedPort"/>) can collide with a
/// port in use or one Windows reserves (the excluded port ranges Hyper-V and WinNAT hold), and
/// <see cref="BamServer.Start"/> records a listener that failed to start in
/// <see cref="BamServer.LastExceptionMessage"/> rather than throwing. The client then saw "connection refused" later,
/// far from the cause.
/// </remarks>
internal static class TestServerPorts
{
    /// <summary>Sets <paramref name="options"/> to a free HTTP port, a free TCP port and a free UDP port.</summary>
    /// <param name="options">The server options.</param>
    /// <returns>The same options, for chaining.</returns>
    public static BamServerOptions UseFreePorts(this BamServerOptions options)
    {
        options.UseNameBasedPort = false;
        // Hold all three probe sockets open together so the OS can't hand the same port out twice.
        TcpListener httpProbe = new TcpListener(IPAddress.Loopback, 0);
        TcpListener tcpProbe = new TcpListener(IPAddress.Loopback, 0);
        UdpClient udpProbe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        try
        {
            httpProbe.Start();
            tcpProbe.Start();
            int httpPort = ((IPEndPoint)httpProbe.LocalEndpoint).Port;
            options.HttpPort = httpPort;
            options.HttpHostBinding = new HostBinding(httpPort);
            options.TcpPort = ((IPEndPoint)tcpProbe.LocalEndpoint).Port;
            options.UdpPort = ((IPEndPoint)udpProbe.Client.LocalEndPoint!).Port;
        }
        finally
        {
            httpProbe.Stop();
            tcpProbe.Stop();
            udpProbe.Dispose();
        }
        return options;
    }

    /// <summary>
    /// Stops the server and throws when it recorded an exception while starting its HTTP or TCP listener.
    /// </summary>
    /// <remarks>
    /// A failed UDP bind is not detected yet: <see cref="BamServer.Start"/> binds the UDP client inside a background
    /// task, so the failure never reaches <see cref="BamServer.LastExceptionMessage"/>. bam.protocol#205 moves that
    /// bind into <see cref="BamServer.Start"/>.
    /// </remarks>
    /// <param name="server">The started server.</param>
    /// <exception cref="InvalidOperationException">The server's HTTP or TCP listener didn't start.</exception>
    public static void ThrowIfStartFailed(this BamServer server)
    {
        if (!string.IsNullOrEmpty(server.LastExceptionMessage))
        {
            string message = server.LastExceptionMessage;
            server.TryStop();
            throw new InvalidOperationException($"The test server didn't start: {message}");
        }
    }
}
