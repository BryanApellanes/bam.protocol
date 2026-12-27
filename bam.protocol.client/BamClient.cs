using System.Net.Sockets;
using System.Text;
using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Common;
using Bam.Web;
using Bam.Server;
using Bam.Protocol.Server;

namespace Bam.Protocol.Client;

public class BamClient : IBamClient
{
    public static readonly HostBinding DefaultTcpBaseAddress = new BamHostBinding("localhost", BamServer.DefaultTcpPort);

    public static readonly HostBinding DefaultHttpBaseAddress = new HostBinding("localhost", BamServer.DefaultHttpPort);

    public static readonly HostBinding DefaultUdpBaseAddress = new BamHostBinding("localhost", BamServer.DefaultUdpPort);
    
    public BamClient(IObjectEncoderDecoder objectEncoderDecoder) : this(objectEncoderDecoder, DefaultHttpBaseAddress, DefaultTcpBaseAddress, DefaultUdpBaseAddress)
    {
    }

    public BamClient(IObjectEncoderDecoder objectEncoderDecoder, HostBinding httpBaseAddress) : this(objectEncoderDecoder, httpBaseAddress, DefaultTcpBaseAddress, DefaultUdpBaseAddress)
    {
    }

    public BamClient(IObjectEncoderDecoder objectEncoderDecoder, HostBinding httpBaseAddress, HostBinding tcpBaseAddress) : this(objectEncoderDecoder, httpBaseAddress, tcpBaseAddress, DefaultUdpBaseAddress)
    {
    }
    
    public BamClient(IObjectEncoderDecoder objectEncoderDecoder,HostBinding httpBaseAddress, HostBinding tcpBaseAddress, HostBinding udpBaseAddress)
    {
        this.ObjectEncoderDecoder = objectEncoderDecoder;
        this.HttpBaseAddress = httpBaseAddress;
        this.BaseAddress = tcpBaseAddress;
        this.UdpBaseAddress = udpBaseAddress;
        this.Initialize();
    }

    private void Initialize()
    {
        this.HttpClient = CreateDefaultHttpClient();
        HttpMethods = new Dictionary<HttpMethods, HttpMethod>()
        {
            { Protocol.HttpMethods.GET, HttpMethod.Get },
            { Protocol.HttpMethods.POST, HttpMethod.Post },
            { Protocol.HttpMethods.PUT, HttpMethod.Put },
            { Protocol.HttpMethods.PATCH, HttpMethod.Patch },
            { Protocol.HttpMethods.DELETE, HttpMethod.Delete },
            { Protocol.HttpMethods.HEAD, HttpMethod.Head },
            { Protocol.HttpMethods.OPTIONS, HttpMethod.Options },
            { Protocol.HttpMethods.TRACE, HttpMethod.Trace },
        };
        RequestBuilders = new Dictionary<BamClientProtocols, Func<IBamClientRequestBuilder>>()
        {
            { BamClientProtocols.Http, () => new HttpBamClientRequestBuilder() },
            { BamClientProtocols.Tcp, () => new TcpBamClientRequestBuilder() },
            { BamClientProtocols.Udp, () => new UdpBamClientRequestBuilder() }
        };
        ResponseHandlers = new Dictionary<Type, Func<IBamClientRequest, Task<IBamClientResponse>>>()
        {
            { typeof(HttpClientRequest), ReceiveHttpResponseAsync},
            { typeof(TcpClientRequest), ReceiveTcpResponseAsync},
            { typeof(UdpClientRequest), SendUdpAsync},
        };
    }

    /// <summary>
    /// Makes the <see cref="System.Net.Http.HttpClient"/> a client uses when none is given: one that doesn't follow
    /// redirects, so a call's body is never resent to, and a reply never accepted from, an address the call wasn't
    /// sent to (bam.protocol#136).
    /// </summary>
    public static HttpClient CreateDefaultHttpClient()
    {
        return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    }

    /// <summary>
    /// Gets or sets the client HTTP calls go through. The default comes from <see cref="CreateDefaultHttpClient"/> and
    /// doesn't follow redirects: a 3xx answer comes back as a refusal carrying its status (see
    /// <see cref="ReceiveHttpResponseAsync"/>). A client set here is used as given, so its redirect handling is its
    /// owner's choice; give it <c>HttpClientHandler.AllowAutoRedirect = false</c> to keep the same guarantee.
    /// </summary>
    public HttpClient HttpClient // content
    {
        get;
        set;
    } = null!;

    private TcpClient TcpClient // rpc
    {
        get;
        set;
    } = null!;

    private Socket UdpSocket // data and event broadcast
    {
        get;
        set;
    } = null!;

    private Dictionary<HttpMethods, HttpMethod> HttpMethods
    {
        get;
        set;
    } = null!;

    private Dictionary<BamClientProtocols, Func<IBamClientRequestBuilder>> RequestBuilders
    {
        get;
        set;
    } = null!;

    private Dictionary<Type, Func<IBamClientRequest, Task<IBamClientResponse>>> ResponseHandlers
    {
        get;
        set;
    } = null!;
    
    private IObjectEncoderDecoder ObjectEncoderDecoder { get; }

    public HostBinding HttpBaseAddress { get; set; }
    public HostBinding BaseAddress { get; set; }
    public HostBinding UdpBaseAddress { get; set; }

    public IClientSessionState SessionState { get; set; } = null!;

    /// <summary>
    /// Gets or sets the hook that sees each outgoing HTTP request after its body is serialized, and each
    /// answer. Null, the default, sends requests exactly as before. It applies to the HTTP path only.
    /// </summary>
    public IBamClientRequestDecorator? RequestDecorator { get; set; }
    private ClientRequestSecurityProvider SecurityProvider { get; } = new ClientRequestSecurityProvider();

    /// <summary>
    /// Establishes a BAM protocol session against <see cref="HttpBaseAddress"/> (session creation is always
    /// an HTTP call, regardless of which transport subsequent invocations use) and assigns the result to
    /// <see cref="SessionState"/>. Every request requires an established session — see
    /// <c>ServerSessionInitializationHandler</c> — independent of whether the invoked method allows
    /// <c>[AnonymousAccess]</c>; anonymous access only exempts actor/JWT authentication, not session
    /// establishment itself. This overload covers the anonymous case only: it does not attach an
    /// authorization token, so it is not sufficient for methods that require actor identity.
    /// </summary>
    public async Task EstablishSessionAsync()
    {
        ClientSessionManager sessionManager = new ClientSessionManager(HttpClient, HttpBaseAddress);
        SessionState = await sessionManager.StartSessionAsync();
    }

    public IBamClientRequest CreateHttpRequest(string path)
    {
        return CreateRequestBuilder(BamClientProtocols.Http)
            .BaseAddress(HttpBaseAddress)
            .Path(path)
            .Build();
    }

    public IBamClientRequest CreateTcpRequest(string path)
    {
        return CreateRequestBuilder(BamClientProtocols.Tcp)
            .BaseAddress(BaseAddress)
            .Path(path)
            .Build();
    }

    public IBamClientRequest CreateUdpRequest(string path, object content)
    {
        return CreateRequestBuilder(BamClientProtocols.Udp)
            .BaseAddress(UdpBaseAddress)
            .Path(path)
            .Content(content)
            .Build();
    }
    
    public IBamClientRequestBuilder CreateRequestBuilder(BamClientProtocols protocol)
    {
        return RequestBuilders[protocol]();
    }

    public async Task<IBamClientResponse> ReceiveResponseAsync(IBamClientRequest request)
    {
        // TODO: determine if the request is an http request, tcp request or udp request
        // See https://github.com/BryanApellanes/Bam.Net/blob/e6f1132b6eedb4fd1372011ce945fdaf775cf588/legacy/Bam.Net.Server/Streaming/StreamingClient.cs#L12
        // and https://github.com/BryanApellanes/Bam.Net/blob/e6f1132b6eedb4fd1372011ce945fdaf775cf588/legacy/Bam.Net.Server/Streaming/StreamingServer.cs#L19
        Type requestType = request.GetType();
        if (ResponseHandlers.ContainsKey(requestType))
        {
            return await ResponseHandlers[requestType](request);
        }

        throw new UnsupportedRequestTypeException(requestType);
    }

    /// <summary>
    /// Sends an HTTP request and returns the answer. A 3xx answer is refused rather than followed: the response
    /// carries the 3xx status, and its content is a refusal naming that status and the origin of the
    /// <c>Location</c> header only, never the answer's body.
    /// </summary>
    public async Task<IBamClientResponse> ReceiveHttpResponseAsync(IBamClientRequest request)
    {
        HttpClient client = this.HttpClient ?? CreateDefaultHttpClient();
        IBamClientRequestDecorator? decorator = RequestDecorator;
        HttpRequestMessage requestMessage = await CreateDecoratedHttpRequestMessageAsync(request, decorator);
        HttpResponseMessage responseMessage = await client.SendAsync(requestMessage);
        if (RedirectRefusal.IsRedirect(responseMessage))
        {
            return Refuse(responseMessage);
        }

        if (decorator is not null && await decorator.ShouldResendAsync(requestMessage, responseMessage))
        {
            // A sent message cannot be sent again, so the request is built and decorated afresh. Once only.
            responseMessage.Dispose();
            requestMessage = await CreateDecoratedHttpRequestMessageAsync(request, decorator);
            responseMessage = await client.SendAsync(requestMessage);
            if (RedirectRefusal.IsRedirect(responseMessage))
            {
                return Refuse(responseMessage);
            }
        }

        return new BamClientResponse(responseMessage);
    }

    private static IBamClientResponse Refuse(HttpResponseMessage responseMessage)
    {
        string refusal = RedirectRefusal.Describe(responseMessage);
        // The redirect's body is never surfaced: it is neither the reply asked for nor part of the refusal.
        responseMessage.Content.Dispose();
        return new BamClientResponse(responseMessage, refusal);
    }

    private async Task<HttpRequestMessage> CreateDecoratedHttpRequestMessageAsync(IBamClientRequest request, IBamClientRequestDecorator? decorator)
    {
        HttpRequestMessage requestMessage = CreateHttpRequestMessage(request);
        if (decorator is not null)
        {
            // The bytes read here are the bytes sent: the content is already buffered.
            byte[] body = requestMessage.Content is null ? Array.Empty<byte>() : await requestMessage.Content.ReadAsByteArrayAsync();
            await decorator.DecorateAsync(requestMessage, body);
        }

        return requestMessage;
    }
    
    public async Task<IBamClientResponse> ReceiveTcpResponseAsync(IBamClientRequest bamRequest)
    {
        TcpClientRequest request = (TcpClientRequest)bamRequest;
        TcpClient client = new TcpClient(BaseAddress.HostName, BaseAddress.Port);
        NetworkStream stream = client.GetStream();
        byte[] data = CreateRequestData(request);
        await stream.WriteAsync(data, 0, data.Length);
        client.Client.Shutdown(SocketShutdown.Send);

        using MemoryStream responseBuffer = new MemoryStream();
        byte[] readBuffer = new byte[4096];
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(readBuffer, 0, readBuffer.Length)) > 0)
        {
            responseBuffer.Write(readBuffer, 0, bytesRead);
        }

        client.Close();
        string response = Encoding.UTF8.GetString(responseBuffer.ToArray());
        return new BamClientResponse(response);
    }

    public async Task<IBamClientResponse> SendUdpAsync(IBamClientRequest bamRequest)
    {
        UdpClientRequest request = (UdpClientRequest)bamRequest;
        byte[] data = CreateRequestData(request);
        using UdpClient client = new UdpClient();
        await client.SendAsync(data, data.Length, UdpBaseAddress.HostName, UdpBaseAddress.Port);
        return new BamClientResponse("UDP_SENT");
    }

    private byte[] CreateRequestData(BamClientRequest request)
    {
        StringBuilder data = new StringBuilder();
        data.AppendLine(request.GetRequestLine().ToString());

        string? body = null;
        if (request.Content != null)
        {
            IObjectEncoding encoding = ObjectEncoderDecoder.Encode(request.Content);
            body = encoding.Encoding.GetString(encoding.Value);
        }

        if (SessionState != null && body != null)
        {
            body = SecurityProvider.PrepareRequest(request, body, SessionState);
        }

        if (request.Headers?.Count > 0)
        {
            foreach (KeyValuePair<string, string> keyValuePair in request.Headers)
            {
                data.AppendLine($"{keyValuePair.Key}: {keyValuePair.Value}");
            }
        }

        if (body != null)
        {
            data.AppendLine();
            data.AppendLine(body);
        }

        return Encoding.UTF8.GetBytes(data.ToString());
    }
    
    
    
    private HttpRequestMessage CreateHttpRequestMessage(IBamClientRequest request)
    {
        HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethods[request.HttpMethod], request.GetUrl(this));
        requestMessage.Headers.Add(Headers.ProcessMode, ProcessMode.Current.Mode.ToString());
        requestMessage.Headers.Add(Headers.ProcessLocalIdentifier, ProcessDescriptorData.LocalIdentifier);
        requestMessage.Headers.Add(Headers.ProcessDescriptor, ProcessDescriptorData.Current.ToString());

        string? body = null;
        if (request.Content != null)
        {
            body = request.Content is string s ? s : System.Text.Json.JsonSerializer.Serialize(request.Content);
        }

        if (SessionState != null && body != null)
        {
            SecurityProvider.PrepareHttpRequest(requestMessage, body, SessionState);
        }
        else if (body != null)
        {
            requestMessage.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return requestMessage;
    }
}