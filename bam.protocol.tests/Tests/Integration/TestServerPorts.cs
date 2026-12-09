using System.Net;
using System.Net.Sockets;
using Bam.Protocol.Server;
using Bam.Server;

namespace Bam.Protocol.Tests;

/// <summary>
/// Gives an integration test's <see cref="BamServer"/> ports the OS reports free, and fails the test at once when the
/// server didn't start (bam.protocol#193).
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
        int httpPort = FreeTcpPort();
        options.HttpPort = httpPort;
        options.HttpHostBinding = new HostBinding(httpPort);
        options.TcpPort = FreeTcpPort();
        options.UdpPort = FreeUdpPort();
        return options;
    }

    /// <summary>Throws when the server recorded an exception while starting.</summary>
    /// <param name="server">The started server.</param>
    /// <exception cref="InvalidOperationException">The server's listeners didn't all start.</exception>
    public static void ThrowIfStartFailed(this BamServer server)
    {
        if (!string.IsNullOrEmpty(server.LastExceptionMessage))
        {
            throw new InvalidOperationException($"The test server didn't start: {server.LastExceptionMessage}");
        }
    }

    private static int FreeTcpPort()
    {
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static int FreeUdpPort()
    {
        using UdpClient client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)client.Client.LocalEndPoint!).Port;
    }
}
