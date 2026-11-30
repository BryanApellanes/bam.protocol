namespace Bam.Protocol.Client;

/// <summary>
/// A hook on <see cref="BamClient"/>'s HTTP path: it sees each outgoing request after its body has been
/// serialized and may add to it (credentials, a proof over the body), and it sees each answer and may ask
/// for the request to be sent once more. A client with no decorator sends exactly what it sent before.
/// </summary>
public interface IBamClientRequestDecorator
{
    /// <summary>Adds to an outgoing request.</summary>
    /// <param name="request">The request about to be sent. Its URI, method and content are final.</param>
    /// <param name="body">The exact body bytes that will be sent; empty for a bodiless request.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>A task that completes when the request is ready to send.</returns>
    Task DecorateAsync(HttpRequestMessage request, byte[] body, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads an answer and says whether the request should be built, decorated and sent once more. The client
    /// asks once per request, so a decorator cannot cause more than one resend.
    /// </summary>
    /// <param name="sent">The request that was sent, as decorated.</param>
    /// <param name="response">The answer to it.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>True to send the request again.</returns>
    Task<bool> ShouldResendAsync(HttpRequestMessage sent, HttpResponseMessage response, CancellationToken cancellationToken = default);
}
