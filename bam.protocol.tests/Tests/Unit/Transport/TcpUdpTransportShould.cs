using System.Net;
using System.Net.Sockets;
using System.Text;
using Bam.Console;
using Bam.Data.Objects;
using Bam.DependencyInjection;
using Bam.Encryption;
using Bam.Protocol.Client;
using Bam.Protocol.Server;
using Bam.Server;
using Bam.Services;
using Bam.Web;
using Bam.Test;

namespace Bam.Protocol.Tests;

[UnitTestMenu("TCP/UDP transport should", "tcpudp")]
public class TcpUdpTransportShould : UnitTestMenuContainer
{
    public TcpUdpTransportShould(ServiceRegistry serviceRegistry) : base(serviceRegistry)
    {
    }

    [UnitTest]
    public void ParseBamProtocolRequestFromStream()
    {
        string requestBody = "This is the TCP/UDP request body";
        string requestStream = $@"GET bam://test.com/tcp/path BAM/2.0
Content-Type: application/json; charset=utf-8
X-Bam-Custom: custom-value

{requestBody}
";

        After.Setup(reg =>
        {
            reg.For<BamRequestReader>()
                .Use(new BamRequestReader(new BamRequestReaderOptions(new BamServerOptions())));
        })
        .When<BamRequestReader>("parses BAM/2.0 request from stream", (reader) =>
        {
            MemoryStream stream = new MemoryStream(Encoding.ASCII.GetBytes(requestStream));
            return reader.ReadRequest(stream);
        })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<IBamRequest>("Content equals request body", r => requestBody.Equals(r.Content))
                .As<IBamRequest>("Headers contain content-type", r => r.Headers.ContainsKey("content-type"))
                .As<IBamRequest>("Headers contain x-bam-custom", r => r.Headers.ContainsKey("x-bam-custom"))
                .As<BamRequest>("Method is GET", r => "GET".Equals(r.Line?.Method.ToString()))
                .As<BamRequest>("RequestUri is bam://test.com/tcp/path", r => "bam://test.com/tcp/path".Equals(r.Line?.RequestUri))
                .As<BamRequest>("ProtocolVersion is BAM/2.0", r => "BAM/2.0".Equals(r.Line?.ProtocolVersion));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ReadAndParseTcpClientRequest()
    {
        string bamRequest = $@"GET bam://test.com/tcp/path BAM/2.0
Content-Type: application/json; charset=utf-8

test body
";
        int port = GetAvailablePort();

        After.Setup(reg =>
        {
            reg.For<BamRequestReader>()
                .Use(new BamRequestReader(new BamRequestReaderOptions(new BamServerOptions())));
        })
        .When<BamRequestReader>("parses BAM/2.0 request from TcpClient with headers and request line", (reader) =>
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            try
            {
                TcpClient sender = new TcpClient();
                sender.Connect(IPAddress.Loopback, port);
                NetworkStream senderStream = sender.GetStream();
                byte[] data = Encoding.UTF8.GetBytes(bamRequest);
                senderStream.Write(data, 0, data.Length);
                senderStream.Flush();
                sender.Client.Shutdown(SocketShutdown.Send);

                TcpClient serverSide = listener.AcceptTcpClient();

                IBamRequest result = reader.ReadRequest(serverSide);

                sender.Close();
                serverSide.Close();

                return result;
            }
            finally
            {
                listener.Stop();
            }
        })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<IBamRequest>("Content is 'test body'", r => "test body".Equals(r.Content))
                .As<IBamRequest>("Headers is not null (parsed)", r => r.Headers != null)
                .As<BamRequest>("Line is not null (parsed)", r => r.Line != null)
                .As<BamRequest>("Method is GET", r => "GET".Equals(r.Line?.Method.ToString()))
                .As<BamRequest>("RequestUri is bam://test.com/tcp/path", r => "bam://test.com/tcp/path".Equals(r.Line?.RequestUri))
                .As<BamRequest>("ProtocolVersion is BAM/2.0", r => "BAM/2.0".Equals(r.Line?.ProtocolVersion))
                .As<IBamRequest>("Headers contain content-type", r => r.Headers?.ContainsKey("content-type") == true);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public async Task AcceptTcpConnectionAndCreateContext()
    {
        bool tcpClientConnected = false;

        After.Setup(reg =>
        {
            reg.For<BamServer>()
                .Use(() => new BamServerBuilder()
                    .UseFreePorts()
                    .OnTcpClientConnected((sender, args) => tcpClientConnected = true)
                    .Build());
        })
        .When<BamServer>("accepts a TCP connection and fires TcpClientConnected", async (server) =>
        {
            BamServerInfo info = server.GetInfo();
            Message.PrintLine($"TCP test server: TcpPort={info.TcpPort}", ConsoleColor.Cyan);

            await server.StartAsync();
            await Task.Delay(200);

            try
            {
                TcpClient client = new TcpClient();
                client.Connect("127.0.0.1", info.TcpPort);
                NetworkStream stream = client.GetStream();
                string request = "GET bam://test.com/path BAM/2.0\n\n";
                byte[] data = Encoding.UTF8.GetBytes(request);
                stream.Write(data, 0, data.Length);
                client.Client.Shutdown(SocketShutdown.Send);

                await Task.Delay(500);
                client.Close();
            }
            finally
            {
                server.Stop();
            }

            return (object)tcpClientConnected;
        })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult.As<bool>("TcpClientConnected event was fired", b => b);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public async Task TcpServerSendsResponse()
    {
        string responseText = string.Empty;

        After.Setup(reg =>
        {
            reg.For<BamServer>().Use(() => new BamServerBuilder().UseFreePorts().Build());
        })
        .When<BamServer>("sends a response back over TCP", async (server) =>
        {
            BamServerInfo info = server.GetInfo();
            Message.PrintLine($"TCP response test: TcpPort={info.TcpPort}", ConsoleColor.Cyan);

            await server.StartAsync();
            await Task.Delay(200);

            try
            {
                TcpClient client = new TcpClient();
                client.Connect("127.0.0.1", info.TcpPort);
                NetworkStream stream = client.GetStream();

                string request = "GET bam://test.com/path BAM/2.0\nContent-Type: application/json\n\ntest body\n";
                byte[] data = Encoding.UTF8.GetBytes(request);
                stream.Write(data, 0, data.Length);
                client.Client.Shutdown(SocketShutdown.Send);

                using MemoryStream responseBuffer = new MemoryStream();
                byte[] buffer = new byte[4096];
                int bytesRead;
                while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    responseBuffer.Write(buffer, 0, bytesRead);
                }

                responseText = Encoding.UTF8.GetString(responseBuffer.ToArray());
                client.Close();
            }
            finally
            {
                server.Stop();
            }

            return (object)responseText;
        })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<string>("Response is not empty", text => !string.IsNullOrEmpty(text))
                .As<string>("Response starts with BAM/2.0", text => text.StartsWith("BAM/2.0"));
            Message.PrintLine($"[TCP Response] {because.Result}", ConsoleColor.Green);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public async Task ReceiveUdpDataOnServer()
    {
        // The event is raised on a pool thread after the receive, so the test waits on it rather than sleeping
        // (bam.protocol#221, bam.protocol#48).
        TaskCompletionSource<byte[]> received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int udpPort = GetAvailableUdpPort();

        After.Setup(reg =>
        {
            reg.For<BamServer>()
                .Use(() => new BamServerBuilder()
                    .UseFreePorts()
                    .UdpPort(udpPort)
                    .OnUdpDataReceived((sender, args) => received.TrySetResult(args.UdpData ?? Array.Empty<byte>()))
                    .Build());
        })
        .When<BamServer>("receives UDP data and fires UdpDataReceived event", async (server) =>
        {
            BamServerInfo info = server.GetInfo();
            Message.PrintLine($"UDP test server: UdpPort={info.UdpPort}", ConsoleColor.Cyan);

            // Start binds the UDP client before it returns (bam.protocol#205), so a datagram sent now is queued.
            await server.StartAsync();
            try
            {
                using UdpClient udpClient = new UdpClient();
                string request = "PUT bam://test.com/udp/path BAM/2.0\nContent-Type: application/json\n\nudp test body\n";
                byte[] data = Encoding.UTF8.GetBytes(request);
                udpClient.Send(data, data.Length, "127.0.0.1", info.UdpPort);
                byte[]? payload = await WithinDatagramWait(received.Task);
                return new ServerReceiveOutcome(payload is not null, payload?.Length ?? 0);
            }
            finally
            {
                server.Stop();
            }
        })
        .TheTest
        .ShouldPass<ServerReceiveOutcome>((because, outcome) =>
        {
            because.ItsTrue($"UdpDataReceived fired within {DatagramWait.TotalSeconds} s", outcome.Fired);
            because.ItsTrue($"and carried the datagram ({outcome.Length} bytes)", outcome.Length > 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void UdpRequestSendsViaHandler()
    {
        // Bound before the client is made, on a port the OS chose, so nothing else can hold it (bam.protocol#48).
        UdpClient listener = LoopbackListener();
        int udpPort = PortOf(listener);

        After.Setup(reg =>
        {
            reg.For<BamClient>()
                .Use(new BamClient(
                    new JsonObjectDataEncoder(),
                    BamClient.DefaultHttpBaseAddress,
                    BamClient.DefaultTcpBaseAddress,
                    new BamHostBinding("localhost", udpPort)));
        })
        .When<BamClient>("sends UDP request through ReceiveResponseAsync", (client) =>
        {
            try
            {
                Task<byte[]?> receive = ReceiveOne(listener);
                IBamClientRequest request = client.CreateUdpRequest("/udp/path", "test content");
                IBamClientResponse response = client.ReceiveResponseAsync(request).GetAwaiter().GetResult();
                byte[]? data = receive.GetAwaiter().GetResult();
                return new UdpSendOutcome(response.Content, data is not null, data is null ? string.Empty : Encoding.UTF8.GetString(data));
            }
            finally
            {
                listener.Close();
            }
        })
        .TheTest
        .ShouldPass<UdpSendOutcome>((because, outcome) =>
        {
            because.ItsTrue($"response indicates UDP_SENT ({outcome.ResponseContent})", outcome.ResponseContent == "UDP_SENT");
            because.ItsTrue($"a datagram arrived within {DatagramWait.TotalSeconds} s", outcome.Received);
            because.ItsTrue("received data contains BAM/2.0", outcome.Raw.Contains("BAM/2.0", StringComparison.Ordinal));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void BamResponseWorksWithoutHttpContext()
    {
        After.Setup(reg =>
        {
            TcpBamServerInitializationContext context = new TcpBamServerInitializationContext();
            context.ServerContext = new BamServerContext
            {
                RequestType = RequestType.Tcp,
                OutputStream = new MemoryStream()
            };
            reg.For<BamServerInitializationContext>().Use(context);
        })
        .When<BamServerInitializationContext>("constructs BamResponse<T> without HttpContext", (context) =>
        {
            try
            {
                BamResponse<string> response = new BamResponse<string>(context, 200);
                return new object[] { true, response.StatusCode };
            }
            catch (Exception ex)
            {
                return new object[] { false, ex.GetType().Name };
            }
        })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .As<object[]>("BamResponse<T> constructed without NullReferenceException", r => (bool)r[0])
                .As<object[]>("StatusCode is 200", r => 200.Equals(r[1]));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public async Task TcpRoundtrip()
    {
        int tcpPort = GetAvailablePort();

        After.Setup(reg =>
        {
            reg.For<BamServer>()
                .Use(() => new BamServerBuilder()
                    .UseFreePorts()
                    .TcpPort(tcpPort)
                    .Build());
            reg.For<BamClient>()
                .Use(new BamClient(
                    new JsonObjectDataEncoder(),
                    BamClient.DefaultHttpBaseAddress,
                    new BamHostBinding("localhost", tcpPort)));
        })
        .When<BamServer>("handles a full TCP roundtrip", async (server, reg) =>
        {
            await server.StartAsync();
            await Task.Delay(200);

            try
            {
                BamClient client = reg.Get<BamClient>();
                IBamClientRequest request = client.CreateTcpRequest("/test/roundtrip");
                IBamClientResponse response = await client.ReceiveResponseAsync(request);
                return response;
            }
            finally
            {
                server.Stop();
            }
        })
        .TheTest
        .ShouldPass(because =>
        {
            IBamClientResponse response = because.TheResult.As<IBamClientResponse>();
            because.TheResult
                .IsNotNull()
                .As<IBamClientResponse>("Response content is not empty", r => !string.IsNullOrEmpty(r.Content))
                .As<IBamClientResponse>("Response contains BAM/2.0", r => r.Content.Contains("BAM/2.0"))
                .As<IBamClientResponse>("Status code is non-zero", r => r.StatusCode != 0);
            Message.PrintLine($"[TCP Roundtrip] StatusCode={response.StatusCode}, Content={response.Content}", ConsoleColor.Green);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void TcpRequestIncludesSecurityHeaders()
    {
        int port = GetAvailablePort();
        EccPublicPrivateKeyPair clientKeyPair = new EccPublicPrivateKeyPair();
        EccPublicPrivateKeyPair serverKeyPair = new EccPublicPrivateKeyPair();

        After.Setup(reg =>
        {
            BamClient client = new BamClient(
                new JsonObjectDataEncoder(),
                BamClient.DefaultHttpBaseAddress,
                new BamHostBinding("localhost", port));
            client.SessionState = new ClientSessionState(
                "tcp-session-id",
                "tcp-nonce-value",
                serverKeyPair.GetEccPublicKey(),
                clientKeyPair);
            reg.For<BamClient>().Use(client);
        })
        .When<BamClient>("sends TCP request with security headers when SessionState is set", (client) =>
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            try
            {
                IBamClientRequest request = client.CreateTcpRequest("/secure/path");
                request.Content = "secure payload";

                Task<IBamClientResponse> sendTask = client.ReceiveResponseAsync(request);

                TcpClient serverSide = listener.AcceptTcpClient();
                using MemoryStream buffer = new MemoryStream();
                NetworkStream stream = serverSide.GetStream();
                byte[] readBuf = new byte[4096];
                int bytesRead;
                while ((bytesRead = stream.Read(readBuf, 0, readBuf.Length)) > 0)
                {
                    buffer.Write(readBuf, 0, bytesRead);
                }

                string rawRequest = Encoding.UTF8.GetString(buffer.ToArray());
                serverSide.Close();

                return rawRequest;
            }
            finally
            {
                listener.Stop();
            }
        })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<string>("has session ID header", raw => raw!.Contains($"{Headers.SessionId}:"))
                .As<string>("has body signature header", raw => raw!.Contains($"{Headers.BodySignature}:"))
                .As<string>("has nonce header", raw => raw!.Contains($"{Headers.Nonce}:"))
                .As<string>("has nonce hash header", raw => raw!.Contains($"{Headers.NonceHash}:"))
                .As<string>("plaintext body is not present (encrypted)", raw => !raw!.Contains("secure payload"));
            Message.PrintLine($"[TCP Security Headers] Raw request:\n{because.Result}", ConsoleColor.Green);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void UdpRequestIncludesSecurityHeaders()
    {
        UdpClient listener = LoopbackListener();
        int udpPort = PortOf(listener);
        EccPublicPrivateKeyPair clientKeyPair = new EccPublicPrivateKeyPair();
        EccPublicPrivateKeyPair serverKeyPair = new EccPublicPrivateKeyPair();

        After.Setup(reg =>
        {
            BamClient client = new BamClient(
                new JsonObjectDataEncoder(),
                BamClient.DefaultHttpBaseAddress,
                BamClient.DefaultTcpBaseAddress,
                new BamHostBinding("localhost", udpPort));
            client.SessionState = new ClientSessionState(
                "udp-session-id",
                "udp-nonce-value",
                serverKeyPair.GetEccPublicKey(),
                clientKeyPair);
            reg.For<BamClient>().Use(client);
        })
        .When<BamClient>("sends UDP request with security headers when SessionState is set", (client) =>
        {
            try
            {
                Task<byte[]?> receive = ReceiveOne(listener);
                IBamClientRequest request = client.CreateUdpRequest("/secure/udp", "secure udp payload");
                client.ReceiveResponseAsync(request).GetAwaiter().GetResult();
                byte[]? data = receive.GetAwaiter().GetResult();
                return new UdpSendOutcome("UDP_SENT", data is not null, data is null ? string.Empty : Encoding.UTF8.GetString(data));
            }
            finally
            {
                listener.Close();
            }
        })
        .TheTest
        .ShouldPass<UdpSendOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a datagram arrived within {DatagramWait.TotalSeconds} s", outcome.Received);
            because.ItsTrue("has session ID header", outcome.Raw.Contains($"{Headers.SessionId}:", StringComparison.Ordinal));
            because.ItsTrue("has body signature header", outcome.Raw.Contains($"{Headers.BodySignature}:", StringComparison.Ordinal));
            because.ItsTrue("has nonce header", outcome.Raw.Contains($"{Headers.Nonce}:", StringComparison.Ordinal));
            because.ItsTrue("has nonce hash header", outcome.Raw.Contains($"{Headers.NonceHash}:", StringComparison.Ordinal));
            because.ItsTrue("plaintext body is not present (encrypted)", !outcome.Raw.Contains("secure udp payload", StringComparison.Ordinal));
            Message.PrintLine($"[UDP Security Headers] Raw request:\n{outcome.Raw}", ConsoleColor.Green);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    /// <summary>How long a UDP test waits for its datagram before failing with a clear message.</summary>
    private static readonly TimeSpan DatagramWait = TimeSpan.FromSeconds(10);

    /// <summary>A listener bound on loopback to a port the OS chose, so no other process can already hold it.</summary>
    private static UdpClient LoopbackListener()
    {
        return new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    }

    private static int PortOf(UdpClient client)
    {
        return ((IPEndPoint)client.Client.LocalEndPoint!).Port;
    }

    /// <summary>Receives one datagram, or returns null when none arrives within <see cref="DatagramWait"/>.</summary>
    private static async Task<byte[]?> ReceiveOne(UdpClient listener)
    {
        using CancellationTokenSource timeout = new CancellationTokenSource(DatagramWait);
        try
        {
            UdpReceiveResult result = await listener.ReceiveAsync(timeout.Token);
            return result.Buffer;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> WithinDatagramWait(Task<byte[]> received)
    {
        try
        {
            return await received.WaitAsync(DatagramWait);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// A UDP port that was free when probed with a UDP bind. <see cref="GetAvailablePort"/> probes TCP, which says nothing
    /// about the same number for UDP.
    /// </summary>
    private static int GetAvailableUdpPort()
    {
        using UdpClient probe = LoopbackListener();
        return PortOf(probe);
    }

    private static int GetAvailablePort()
    {
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record ServerReceiveOutcome(bool Fired, int Length);

    private sealed record UdpSendOutcome(string ResponseContent, bool Received, string Raw);
}
