using System.Text;
using Bam.Encryption;
using Bam.Server;

namespace Bam.Protocol.Client;

public class ClientSessionManager : IClientSessionManager
{
    public ClientSessionManager(HttpClient httpClient, HostBinding hostBinding)
    {
        this.HttpClient = httpClient;
        this.HostBinding = hostBinding;
    }

    protected HttpClient HttpClient { get; }
    protected HostBinding HostBinding { get; }

    public async Task<StartSessionResponse> StartSessionAsync(StartSessionRequest request)
    {
        // The scheme follows HostBinding.Ssl, as the client's other HTTP calls do. HostBinding.ToString() isn't used:
        // BamHostBinding overrides it with a bam:// address.
        string scheme = HostBinding.Ssl ? "https" : "http";
        string url = $"{scheme}://{HostBinding.HostName}:{HostBinding.Port}{BamSessionPaths.Create}";
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            ClientPublicKey = request.ClientPublicKey?.Pem
        });
        StringContent content = new StringContent(json, Encoding.UTF8, "application/json");

        HttpResponseMessage httpResponse = await HttpClient.PostAsync(url, content);
        if (RedirectRefusal.IsRedirect(httpResponse))
        {
            // A client that doesn't follow redirects hands the 3xx back; it is refused, never parsed as a session.
            throw new BamProtocolException(RedirectRefusal.Describe(httpResponse));
        }

        string responseJson = await httpResponse.Content.ReadAsStringAsync();

        var doc = System.Text.Json.JsonDocument.Parse(responseJson);
        string sessionId = doc.RootElement.GetProperty("SessionId").GetString()!;
        string nonce = doc.RootElement.GetProperty("Nonce").GetString()!;
        string serverPublicKeyPem = doc.RootElement.GetProperty("ServerPublicKey").GetString()!;

        EccPublicKey serverPublicKey = new EccPublicKey(serverPublicKeyPem);
        StartSessionResponse response = new StartSessionResponse(nonce, serverPublicKey, Stream.Null, (int)httpResponse.StatusCode);
        response.SessionId = sessionId;
        return response;
    }

    public async Task<IClientSessionState> StartSessionAsync()
    {
        EccPublicPrivateKeyPair clientKeyPair = new EccPublicPrivateKeyPair();
        EccPublicKey clientPublicKey = clientKeyPair.GetEccPublicKey();

        StartSessionRequest request = new StartSessionRequest { ClientPublicKey = clientPublicKey };
        StartSessionResponse response = await StartSessionAsync(request);

        return new ClientSessionState(
            response.SessionId,
            response.Nonce,
            response.ServerPublicKey,
            clientKeyPair
        );
    }
}
