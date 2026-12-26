using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// A one-shot redirect listener on the loopback address (RFC 8252 section 7.3): it takes a free port on
/// <c>127.0.0.1</c>, waits for the browser to come back to <c>/callback</c>, answers with a short page and stops.
/// It reads at most <see cref="MaxRequestBytes"/> of the request and ignores every other path.
/// </summary>
public sealed class LoopbackRedirect : IDisposable
{
    /// <summary>The path the browser is sent back to.</summary>
    public const string CallbackPath = "/callback";

    /// <summary>The most bytes of a request read.</summary>
    public const int MaxRequestBytes = 16 * 1024;

    private readonly TcpListener _listener;

    private LoopbackRedirect(TcpListener listener)
    {
        _listener = listener;
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Uri = new Uri($"http://127.0.0.1:{port}{CallbackPath}");
    }

    /// <summary>The redirect URI, with the port taken.</summary>
    public Uri Uri { get; }

    /// <summary>Starts listening on a free loopback port.</summary>
    /// <returns>The listener.</returns>
    public static LoopbackRedirect Start()
    {
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new LoopbackRedirect(listener);
    }

    /// <summary>How long one connection may take to send its request line and headers.</summary>
    public static readonly TimeSpan ConnectionReadLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Waits for the browser to come back to <see cref="CallbackPath"/> and returns its query parameters.  Each connection
    /// is served on its own, with <see cref="ConnectionReadLimit"/> to send its request, so a connection a browser opens
    /// ahead of need, one that stalls, or one that breaks can't hold up the callback.  Other paths get a 404.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The callback's query parameters, decoded.</returns>
    public async Task<IReadOnlyDictionary<string, string>> WaitAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<IReadOnlyDictionary<string, string>> callback = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            List<Task> connections = new List<Task>();
            Task<IReadOnlyDictionary<string, string>> answered = callback.Task;
            try
            {
                while (!answered.IsCompleted)
                {
                    Task<TcpClient> accepting = _listener.AcceptTcpClientAsync(stop.Token).AsTask();
                    Task first = await Task.WhenAny(accepting, answered).ConfigureAwait(false);
                    if (first == answered)
                    {
                        break;
                    }

                    TcpClient client = await accepting.ConfigureAwait(false);
                    connections.RemoveAll(task => task.IsCompleted);
                    connections.Add(ServeAsync(client, callback, stop.Token));
                }

                return await answered.ConfigureAwait(false);
            }
            finally
            {
                stop.Cancel();
                try
                {
                    await Task.WhenAll(connections).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Each connection's failure is its own; ServeAsync already swallows them.
                }
            }
        }
    }

    private static async Task ServeAsync(TcpClient client, TaskCompletionSource<IReadOnlyDictionary<string, string>> callback, CancellationToken cancellationToken)
    {
        using (client)
        using (CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            limit.CancelAfter(ConnectionReadLimit);
            try
            {
                NetworkStream stream = client.GetStream();
                string? target = await ReadTargetAsync(stream, limit.Token).ConfigureAwait(false);
                if (target is null || !target.StartsWith(CallbackPath, StringComparison.Ordinal)
                    || (target.Length > CallbackPath.Length && target[CallbackPath.Length] != '?'))
                {
                    await AnswerAsync(stream, "404 Not Found", "Not here.", limit.Token).ConfigureAwait(false);
                    return;
                }

                IReadOnlyDictionary<string, string> query = Query(target);
                if (!callback.TrySetResult(query))
                {
                    await AnswerAsync(stream, "409 Conflict", "This sign-in has already come back. You can close this tab.", limit.Token).ConfigureAwait(false);
                    return;
                }

                // The callback is kept whether or not this page reaches the browser.
                string page = query.ContainsKey("error")
                    ? "The sign-in didn't finish. You can close this tab and go back to the terminal."
                    : "The sign-in came back. You can close this tab and go back to the terminal.";
                // Written under its own limit: once the callback is set, the listener stops, and that would cut this
                // page off if it shared the listener's cancellation.
                using (CancellationTokenSource writing = new CancellationTokenSource(ConnectionReadLimit))
                {
                    await AnswerAsync(stream, "200 OK", page, writing.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is OperationCanceledException || ex is ObjectDisposedException)
            {
                // Not the callback, or a callback whose page couldn't be written: keep listening.
            }
        }
    }

    /// <summary>Stops listening.</summary>
    public void Dispose()
    {
        _listener.Stop();
        _listener.Dispose();
    }

    /// <summary>Reads a query string into its decoded parameters; a repeated name keeps its first value.</summary>
    /// <param name="target">The request target, such as <c>/callback?code=x&amp;state=y</c>.</param>
    /// <returns>The parameters.</returns>
    public static IReadOnlyDictionary<string, string> Query(string target)
    {
        Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);
        int question = target.IndexOf('?');
        if (question < 0)
        {
            return values;
        }

        foreach (string pair in target.Substring(question + 1).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            string name = Uri.UnescapeDataString((equals < 0 ? pair : pair.Substring(0, equals)).Replace('+', ' '));
            string value = equals < 0 ? string.Empty : Uri.UnescapeDataString(pair.Substring(equals + 1).Replace('+', ' '));
            values.TryAdd(name, value);
        }

        return values;
    }

    private static async Task<string?> ReadTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[MaxRequestBytes];
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            read += count;
            if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        string head = Encoding.ASCII.GetString(buffer, 0, read);
        int lineEnd = head.IndexOf("\r\n", StringComparison.Ordinal);
        string[] parts = (lineEnd < 0 ? head : head.Substring(0, lineEnd)).Split(' ');
        return parts.Length == 3 && parts[0] == "GET" ? parts[1] : null;
    }

    private static async Task AnswerAsync(NetworkStream stream, string status, string text, CancellationToken cancellationToken)
    {
        string html = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>bam</title></head><body><p>{WebUtility.HtmlEncode(text)}</p></body></html>";
        byte[] body = Encoding.UTF8.GetBytes(html);
        string head = $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }
}
