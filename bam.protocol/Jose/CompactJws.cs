using System.Text.Json;

namespace Bam.Protocol;

/// <summary>
/// A compact JWS split into its three parts and decoded, but not yet verified (bam.protocol#315).
/// </summary>
/// <param name="EncodedHeader">The header as it appeared, base64url.</param>
/// <param name="EncodedPayload">The payload as it appeared, base64url.</param>
/// <param name="Signature">The decoded signature bytes.</param>
/// <param name="Header">The header JSON object.</param>
/// <param name="Payload">The payload JSON object.</param>
public sealed record CompactJws(string EncodedHeader, string EncodedPayload, byte[] Signature, JsonElement Header, JsonElement Payload)
{
    /// <summary>
    /// Gets the text the signature covers: the encoded header, a dot, and the encoded payload.
    /// </summary>
    public string SigningInput => $"{EncodedHeader}.{EncodedPayload}";

    /// <summary>
    /// Gets a string member of the header, or null when it's missing or isn't a string.
    /// </summary>
    /// <param name="name">The member name.</param>
    /// <returns>The value, or null.</returns>
    public string? HeaderString(string name) => StringOf(Header, name);

    /// <summary>
    /// Gets a string member of the payload, or null when it's missing or isn't a string.
    /// </summary>
    /// <param name="name">The member name.</param>
    /// <returns>The value, or null.</returns>
    public string? PayloadString(string name) => StringOf(Payload, name);

    private static string? StringOf(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
