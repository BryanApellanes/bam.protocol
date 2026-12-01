using System.Text.Json.Serialization;

namespace Bam.Protocol.Sealed;

/// <summary>
/// One sealed message on the wire (spec/sealed-frames.md section 5): the session it belongs to, its sequence number in
/// its direction, the media type of its plaintext, whether it ends its message, and the AES-256-GCM ciphertext with
/// its tag, base64url without padding. Its JSON is <c>{"sessionId","sequence","contentType","last","ciphertext"}</c>
/// in that order.
/// </summary>
public sealed record SealedFrame
{
    /// <summary>The media type of a request or answer body that is a sealed frame.</summary>
    public const string MediaType = "application/bam-sealed+json";

    /// <summary>The session id: 32 lower-case hex characters.</summary>
    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }

    /// <summary>The frame's number in its direction, from 0.</summary>
    [JsonPropertyName("sequence")]
    public required ulong Sequence { get; init; }

    /// <summary>The plaintext's media type, lower case with no parameters. May be empty.</summary>
    [JsonPropertyName("contentType")]
    public string ContentType { get; init; } = string.Empty;

    /// <summary>True on the final frame of a message.</summary>
    [JsonPropertyName("last")]
    public bool Last { get; init; }

    /// <summary>The ciphertext with its 16-byte tag appended, base64url without padding.</summary>
    [JsonPropertyName("ciphertext")]
    public required string Ciphertext { get; init; }
}
