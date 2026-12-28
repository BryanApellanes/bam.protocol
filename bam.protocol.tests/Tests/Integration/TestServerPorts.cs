using System.Net;
using System.Net.Sockets;
using Bam.Protocol.Server;
using Bam.Server;

namespace Bam.Protocol.Tests;

/// <summary>
/// Gives an integration test's <see cref="BamServer"/> ports the OS reports free (bam.protocol#193). A listener that
/// still doesn't bind faults <see cref="BamServer.StartAsync"/>, naming it (bam.protocol#205).
/// </summary>
/// <remarks>
/// A port derived from the server's random name (<see cref="BamServerOptions.UseNameBasedPort"/>) can collide with a
/// port in use or one Windows reserves (the excluded port ranges Hyper-V and WinNAT hold). Before bam.protocol#205,
/// <see cref="BamServer.Start"/> recorded such a failure instead of throwing, and the client saw "connection refused"
/// later, far from the cause.
/// </remarks>
internal static class TestServerPorts
{
    /// <summary>
    /// Sets <paramref name="options"/> to a free HTTP port, a free TCP port and a free UDP port, with TCP and UDP bound to
    /// loopback.
    /// </summary>
    /// <remarks>
    /// <see cref="BamServerOptions"/> defaults TCP and UDP to <see cref="IPAddress.Any"/>, which a real server needs. A test
    /// server listening on 0.0.0.0 makes Windows Defender Firewall prompt for every new test exe path (each build and each
    /// worktree), so test servers bind loopback instead (bam.protocol#364). HTTP already binds localhost.
    /// </remarks>
    /// <param name="options">The server options.</param>
    /// <returns>The same options, for chaining.</returns>
    public static BamServerOptions UseFreePorts(this BamServerOptions options)
    {
        options.UseNameBasedPort = false;
        options.TcpIPAddress = IPAddress.Loopback;
        options.UdpIPAddress = IPAddress.Loopback;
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
    /// Sets <paramref name="builder"/> to a free HTTP port, a free TCP port and a free UDP port, with TCP and UDP bound to
    /// loopback (bam.protocol#364).
    /// </summary>
    /// <param name="builder">The server builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static BamServerBuilder UseFreePorts(this BamServerBuilder builder)
    {
        BamServerOptions free = new BamServerOptions().UseFreePorts();
        return builder.UseNameBasedPort(false)
            .TcpIPAddress(IPAddress.Loopback.ToString())
            .UdpIPAddress(IPAddress.Loopback.ToString())
            .HttpPort(free.HttpPort).TcpPort(free.TcpPort).UdpPort(free.UdpPort);
    }
}
