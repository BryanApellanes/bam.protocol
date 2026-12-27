using Bam.Encryption;
using Bam.Server;

namespace Bam.Protocol.Client;

public class BamServiceClient : BamClient, IBamServiceClient
{
    public BamServiceClient(IObjectEncoderDecoder objectEncoderDecoder) : base(objectEncoderDecoder)
    {
    }

    public BamServiceClient(IObjectEncoderDecoder objectEncoderDecoder, HostBinding httpBaseAddress) : base(objectEncoderDecoder, httpBaseAddress)
    {
    }

    public BamServiceClient(IObjectEncoderDecoder objectEncoderDecoder, HostBinding httpBaseAddress, HostBinding tcpBaseAddress) : base(objectEncoderDecoder, httpBaseAddress, tcpBaseAddress)
    {
    }

    public BamServiceClient(IObjectEncoderDecoder objectEncoderDecoder, HostBinding httpBaseAddress, HostBinding tcpBaseAddress, HostBinding udpBaseAddress) : base(objectEncoderDecoder, httpBaseAddress, tcpBaseAddress, udpBaseAddress)
    {
    }

    /// <summary>
    /// Starts a session with the host at <paramref name="host"/> and <paramref name="port"/> over plain HTTP. Use
    /// <see cref="StartSession(string, int, bool)"/> for an HTTPS host. A 3xx answer is refused, not followed, so give
    /// the address that answers the call.
    /// </summary>
    public StartSessionResponse StartSession(string host, int port)
    {
        return StartSession(host, port, false);
    }

    /// <summary>
    /// Starts a session with the host at <paramref name="host"/> and <paramref name="port"/>, over HTTPS when
    /// <paramref name="ssl"/> is true. A 3xx answer is refused, not followed, so give the address that answers the call.
    /// </summary>
    public StartSessionResponse StartSession(string host, int port, bool ssl)
    {
        EccPublicKey clientPublicKey = new EccPublicKey();
        StartSessionRequest request = new StartSessionRequest { ClientPublicKey = clientPublicKey };
        ClientSessionManager sessionManager = new ClientSessionManager(
            this.HttpClient ?? CreateDefaultHttpClient(),
            new HostBinding(host, port) { Ssl = ssl }
        );
        return sessionManager.StartSessionAsync(request).Result;
    }
}
