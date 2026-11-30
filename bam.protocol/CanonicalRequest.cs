using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Bam.Protocol;

/// <summary>
/// The text a request proof signs. It binds the signature to one request: the method, the path and query exactly
/// as they appear on the request line, a timestamp, a single-use nonce, and the SHA-256 of the raw body bytes, one
/// per line after a version line. Clients build it through <see cref="RequestProofSigner"/> and hosts rebuild it
/// from the request they received, so both sides use this one definition (bam.protocol#46).
/// <code>
/// BAM-REQUEST-PROOF-1
/// POST
/// /actor-api/hello
/// ?lang=en
/// 1760572800
/// 3f1c9d0a6b2e4f7a8c1d5e9b0a2f4c6d
/// 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08
/// </code>
/// The path and query are the request target's bytes as sent, split at the first <c>?</c>, with no decoding or
/// re-escaping, so a client in any language signs exactly what it puts on the request line.
/// <para>
/// Version 2 (bam.protocol#112) adds the audience, the receiving host's canonical origin (<see cref="CanonicalOrigin"/>),
/// on the line after the version, so a proof made for one host does not verify at another that accepts the same key:
/// <code>
/// BAM-REQUEST-PROOF-2
/// https://www.bamapps.net
/// POST
/// ...
/// </code>
/// The client says which version it signed in <see cref="ProofVersionHeader"/> (absent means 1). The version line is
/// inside the signed text, so removing the header from a version 2 proof makes it fail as version 1; the header cannot
/// be used to downgrade one.
/// </para>
/// </summary>
public static class CanonicalRequest
{
    /// <summary>The first line of a version 1 canonical request.</summary>
    public const string Version = "BAM-REQUEST-PROOF-1";

    /// <summary>The first line of a version 2 canonical request, which adds the audience (bam.protocol#112).</summary>
    public const string Version2 = "BAM-REQUEST-PROOF-2";

    /// <summary>
    /// The request header naming the canonical form a proof was signed in: <c>1</c> or <c>2</c>. Absent means 1, so
    /// clients that predate it keep working where a host still accepts version 1.
    /// </summary>
    public const string ProofVersionHeader = "X-Bam-Proof-Version";

    /// <summary>
    /// The response header a host sets when it refuses a proof's version, listing the versions it accepts (for example
    /// <c>2</c>, or <c>1, 2</c>). It is for diagnosis only: a client never retries at a lower version because a host
    /// said so. Choosing a version is a setting a person changes, because an unsigned answer must not be able to
    /// downgrade a proof.
    /// </summary>
    public const string AcceptedVersionsHeader = "Bam-Proof-Versions";

    /// <summary>The proof versions this library can sign and verify.</summary>
    public static IReadOnlyList<int> KnownVersions { get; } = Array.AsReadOnly(new[] { 1, 2 });

    /// <summary>The request header carrying the proof's timestamp, in Unix seconds.</summary>
    public const string TimestampHeader = "X-Bam-Timestamp";

    /// <summary>
    /// The request header carrying the proof's single-use nonce. It is not <c>X-Bam-Nonce</c>, which the native
    /// transport uses for its session nonce.
    /// </summary>
    public const string NonceHeader = "X-Bam-Proof-Nonce";

    /// <summary>The signature algorithm a client uses unless the host allows another.</summary>
    public const string DefaultAlgorithm = "SHA256WITHECDSA";

    /// <summary>The shortest nonce accepted.</summary>
    public const int MinimumNonceLength = 16;

    /// <summary>The longest nonce accepted.</summary>
    public const int MaximumNonceLength = 128;

    /// <summary>Builds the canonical request text.</summary>
    /// <param name="method">The HTTP method; compared upper-case.</param>
    /// <param name="path">The path as on the request line.</param>
    /// <param name="query">The query as on the request line, including its leading <c>?</c>, or empty.</param>
    /// <param name="timestamp">The proof's timestamp, in Unix seconds.</param>
    /// <param name="nonce">The proof's nonce; must satisfy <see cref="IsWellFormedNonce"/>.</param>
    /// <param name="bodySha256Hex">The lowercase hex SHA-256 of the raw body bytes.</param>
    /// <returns>The text to sign or verify.</returns>
    /// <exception cref="ArgumentException">An input could break the line structure.</exception>
    public static string Compose(string method, string path, string query, long timestamp, string nonce, string bodySha256Hex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(bodySha256Hex);
        if (!IsWellFormedNonce(nonce))
        {
            throw new ArgumentException("The nonce must be 16 to 128 characters of A-Z, a-z, 0-9, '-' or '_'.", nameof(nonce));
        }

        if (ContainsLineBreak(method) || ContainsLineBreak(path) || ContainsLineBreak(query))
        {
            throw new ArgumentException("The method, path and query must not contain line breaks.");
        }

        StringBuilder canonical = new StringBuilder();
        canonical.Append(Version).Append('\n');
        canonical.Append(method.ToUpperInvariant()).Append('\n');
        canonical.Append(path).Append('\n');
        canonical.Append(query).Append('\n');
        canonical.Append(timestamp.ToString(CultureInfo.InvariantCulture)).Append('\n');
        canonical.Append(nonce).Append('\n');
        canonical.Append(bodySha256Hex);
        return canonical.ToString();
    }

    /// <summary>Builds the canonical request text in a given version.</summary>
    /// <param name="proofVersion">1 or 2.</param>
    /// <param name="audience">
    /// For version 2, the receiving host's origin; it is put in canonical form by <see cref="CanonicalOrigin"/>.
    /// Version 1 has no audience, so this must be null.
    /// </param>
    /// <param name="method">The HTTP method; compared upper-case.</param>
    /// <param name="path">The path as on the request line.</param>
    /// <param name="query">The query as on the request line, including its leading <c>?</c>, or empty.</param>
    /// <param name="timestamp">The proof's timestamp, in Unix seconds.</param>
    /// <param name="nonce">The proof's nonce; must satisfy <see cref="IsWellFormedNonce"/>.</param>
    /// <param name="bodySha256Hex">The lowercase hex SHA-256 of the raw body bytes.</param>
    /// <returns>The text to sign or verify.</returns>
    /// <exception cref="ArgumentException">
    /// The version is unknown; the audience is missing for version 2, present for version 1, or not an origin; or an
    /// input could break the line structure.
    /// </exception>
    public static string Compose(int proofVersion, string? audience, string method, string path, string query, long timestamp, string nonce, string bodySha256Hex)
    {
        if (proofVersion == 1)
        {
            if (audience is not null)
            {
                throw new ArgumentException("A version 1 proof has no audience; pass null.", nameof(audience));
            }

            return Compose(method, path, query, timestamp, nonce, bodySha256Hex);
        }

        if (proofVersion != 2)
        {
            throw new ArgumentException("The proof version must be 1 or 2.", nameof(proofVersion));
        }

        if (audience is null)
        {
            throw new ArgumentException("A version 2 proof needs an audience: the receiving host's origin.", nameof(audience));
        }

        string origin = CanonicalOrigin(audience);
        string version1 = Compose(method, path, query, timestamp, nonce, bodySha256Hex);
        // Replace the version 1 line with the version 2 line and the audience; every later line keeps its v1 order and form.
        return Version2 + "\n" + origin + "\n" + version1.Substring(Version.Length + 1);
    }

    /// <summary>
    /// Puts an origin in the canonical form a version 2 proof signs: <c>scheme://host[:port]</c>, with the scheme and
    /// host lower-case, the port only when it is not the scheme's default, and no path, query, fragment or user
    /// information. <c>https://WWW.BamApps.net:443/</c> becomes <c>https://www.bamapps.net</c>. The text must be ASCII:
    /// an internationalised host is written in its <c>xn--</c> form, so every client signs the same bytes whatever IDNA
    /// variant its platform uses. An IPv6 address is written in brackets; a port, when given, without leading zeros.
    /// </summary>
    /// <param name="origin">An absolute <c>http</c> or <c>https</c> URI whose path is empty or <c>/</c>.</param>
    /// <returns>The canonical origin.</returns>
    /// <exception cref="ArgumentException">The value is not such an origin.</exception>
    public static string CanonicalOrigin(string origin)
    {
        if (!TryCanonicalOrigin(origin, out string? canonical))
        {
            throw new ArgumentException("The audience must be an origin in ASCII: http or https, a host (an internationalised one in its xn-- form), an optional port, and no path, query, fragment or user information (for example https://www.bamapps.net).", nameof(origin));
        }

        return canonical!;
    }

    /// <summary>Tries <see cref="CanonicalOrigin"/> without throwing.</summary>
    /// <param name="origin">The candidate origin.</param>
    /// <param name="canonical">The canonical origin, or null.</param>
    /// <returns>True when the value is an origin.</returns>
    public static bool TryCanonicalOrigin(string? origin, out string? canonical)
    {
        canonical = null;
        if (string.IsNullOrEmpty(origin))
        {
            return false;
        }

        // ASCII only: an internationalised host is written in its xn-- form, so no client has to agree with this one on
        // an IDNA variant (IDNA 2003 and 2008 differ on characters such as ß). No '@' anywhere: an origin has no user
        // information, and "https://@host" parses with an empty UserInfo.
        foreach (char c in origin)
        {
            if (c <= ' ' || c > '~' || c == '@')
            {
                return false;
            }
        }

        int schemeEnd = origin.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            return false;
        }

        // Anything after the authority other than a single "/" is a path, query or fragment, which an origin has none of.
        // Checked on the text, because "https://x/?" and "https://x/#" parse with an empty Query and Fragment.
        string afterScheme = origin.Substring(schemeEnd + 3);
        int delimiter = afterScheme.IndexOfAny(new[] { '/', '?', '#' });
        if (delimiter >= 0 && afterScheme.Substring(delimiter) != "/")
        {
            return false;
        }

        // A port, when given, is written plainly: digits with no leading zero. ":" with nothing after it, or ":0443",
        // would parse as a port the client never wrote.
        string authority = delimiter >= 0 ? afterScheme.Substring(0, delimiter) : afterScheme;
        int portStart = authority.LastIndexOf(':');
        if (portStart > authority.LastIndexOf(']'))
        {
            string port = authority.Substring(portStart + 1);
            if (port.Length == 0 || port[0] == '0' || !port.All(char.IsAsciiDigit))
            {
                return false;
            }
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        bool web = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal);
        // A trailing dot names the same host but would canonicalise as a different origin, so it is refused.
        if (!web || uri.UserInfo.Length > 0 || string.IsNullOrEmpty(uri.Host) || uri.Host.EndsWith('.'))
        {
            return false;
        }

        // The host must already be written as it canonicalises: "http://127.1", "http://0x7f.0.0.1",
        // "http://[0:0::1]" and zone ids parse to another spelling, which a client that signs the text as written
        // would not match.
        string host = uri.Host.ToLowerInvariant();
        string writtenHost = portStart > authority.LastIndexOf(']') ? authority.Substring(0, portStart) : authority;
        if (!string.Equals(writtenHost.ToLowerInvariant(), host, StringComparison.Ordinal))
        {
            return false;
        }

        canonical = uri.IsDefaultPort
            ? uri.Scheme + "://" + host
            : uri.Scheme + "://" + host + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>Whether a request target is in origin form: it starts with <c>/</c> and carries no fragment.</summary>
    /// <param name="requestTarget">The request target as on the request line.</param>
    /// <returns>True for an origin-form target, the only form a proof covers.</returns>
    public static bool IsOriginForm(string? requestTarget)
    {
        return !string.IsNullOrEmpty(requestTarget) && requestTarget[0] == '/' && !requestTarget.Contains('#', StringComparison.Ordinal);
    }

    /// <summary>
    /// Splits an origin-form request target into the path and query a proof signs. Absolute-form targets
    /// (<c>http://host/path</c>) are not accepted: servers reduce them by rules that need not agree with any split done
    /// here, so the signed path could differ from the routed one, and a client talking to an origin server never sends
    /// one.
    /// </summary>
    /// <param name="requestTarget">The origin-form request target as on the request line.</param>
    /// <returns>The path and the query with its leading <c>?</c>, or empty.</returns>
    /// <exception cref="ArgumentException">The target is not in origin form (see <see cref="IsOriginForm"/>).</exception>
    public static KeyValuePair<string, string> SplitTarget(string requestTarget)
    {
        ArgumentNullException.ThrowIfNull(requestTarget);
        if (!IsOriginForm(requestTarget))
        {
            throw new ArgumentException("A request proof covers only an origin-form request target: one that starts with '/' and has no fragment.", nameof(requestTarget));
        }

        string target = requestTarget;
        int question = target.IndexOf('?', StringComparison.Ordinal);
        string path = question < 0 ? target : target.Substring(0, question);
        string query = question < 0 ? string.Empty : target.Substring(question);
        return new KeyValuePair<string, string>(path.Length == 0 ? "/" : path, query);
    }

    /// <summary>The lowercase hex SHA-256 of a byte sequence.</summary>
    /// <param name="body">The raw body bytes.</param>
    /// <returns>The digest.</returns>
    public static string BodyDigest(byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Convert.ToHexStringLower(SHA256.HashData(body));
    }

    /// <summary>The lowercase hex SHA-256 of a stream, read from its current position to the end.</summary>
    /// <param name="body">The raw body stream.</param>
    /// <returns>The digest.</returns>
    public static async Task<string> BodyDigestAsync(Stream body)
    {
        ArgumentNullException.ThrowIfNull(body);
        byte[] digest = await SHA256.HashDataAsync(body).ConfigureAwait(false);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>Whether a nonce has the accepted shape: 16 to 128 characters of A-Z, a-z, 0-9, '-' or '_'.</summary>
    /// <param name="nonce">The candidate nonce.</param>
    /// <returns>True when it is well formed.</returns>
    public static bool IsWellFormedNonce(string? nonce)
    {
        if (nonce is null || nonce.Length < MinimumNonceLength || nonce.Length > MaximumNonceLength)
        {
            return false;
        }

        foreach (char c in nonce)
        {
            bool allowed = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsLineBreak(string value)
    {
        return value.Contains('\n', StringComparison.Ordinal) || value.Contains('\r', StringComparison.Ordinal);
    }
}
