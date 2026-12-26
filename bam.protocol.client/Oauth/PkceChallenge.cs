using System.Security.Cryptography;
using System.Text;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// A PKCE verifier and its S256 challenge (RFC 7636), for one sign-in.
/// </summary>
/// <param name="Verifier">The verifier, sent with the code to the token endpoint.</param>
/// <param name="Challenge">The challenge, sent to the authorization endpoint.</param>
public sealed record PkceChallenge(string Verifier, string Challenge)
{
    /// <summary>The only challenge method used.</summary>
    public const string Method = "S256";

    /// <summary>Makes a new verifier (43 base64url characters from 32 random bytes) and its challenge.</summary>
    /// <returns>The pair.</returns>
    public static PkceChallenge Create()
    {
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return new PkceChallenge(verifier, ChallengeOf(verifier));
    }

    /// <summary>Gets the S256 challenge of a verifier.</summary>
    /// <param name="verifier">The verifier.</param>
    /// <returns>The base64url SHA-256 of its ASCII bytes.</returns>
    public static string ChallengeOf(string verifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(verifier);
        return Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    }

    /// <summary>Makes a random value for <c>state</c>.</summary>
    /// <returns>22 base64url characters from 16 random bytes.</returns>
    public static string NewState() => Base64Url(RandomNumberGenerator.GetBytes(16));

    /// <summary>Describes the pair without the verifier, which is a secret until the code is redeemed.</summary>
    /// <returns>The challenge only.</returns>
    public override string ToString() => $"PkceChallenge {{ Challenge = {Challenge} }}";

    internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
