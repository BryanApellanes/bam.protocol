using System.Numerics;

namespace Bam.Protocol.Accounts;

/// <summary>
/// The one DER form a device key's signature takes in an account key chain envelope: strict DER (minimal lengths and
/// integers, nothing after the sequence) with a low S (S at most n/2 on P-256). An ECDSA signature (r, s) also verifies
/// as (r, n - s), and DER allows several spellings of one integer. Either would give one entry two envelopes, and so two
/// hashes for the next entry's <c>prev</c>, so a verifier refuses every form but this one and a writer produces only
/// this one.
/// </summary>
public static class AccountKeyDerSignature
{
    /// <summary>The order of the P-256 group.</summary>
    private static readonly BigInteger Order = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);

    private static readonly BigInteger HalfOrder = Order >> 1;

    /// <summary>
    /// Whether a signature is in the one form an envelope carries: strict DER, both integers in [1, n-1], and S at most
    /// n/2.
    /// </summary>
    /// <param name="der">The signature.</param>
    /// <returns>True for the canonical form.</returns>
    public static bool IsCanonical(byte[] der) => TryParse(der, out BigInteger r, out BigInteger s) && r < Order && s <= HalfOrder;

    /// <summary>
    /// Canonicalizes <paramref name="der"/> when it is a strict DER P-256 ECDSA signature, without throwing.
    /// </summary>
    /// <param name="der">The signature.</param>
    /// <param name="canonical">The low-S form, or empty when <paramref name="der"/> isn't a strict signature.</param>
    /// <returns>Whether it was.</returns>
    public static bool TryCanonicalize(byte[] der, out byte[] canonical)
    {
        if (der is null || !TryParse(der, out BigInteger r, out BigInteger s) || r >= Order || s >= Order)
        {
            canonical = Array.Empty<byte>();
            return false;
        }

        canonical = Encode(r, s > HalfOrder ? Order - s : s);
        return true;
    }

    /// <summary>
    /// The canonical form of a valid P-256 DER signature: strict DER with S replaced by n - S when S is above n/2. Both
    /// forms verify, so a writer calls this on whatever its ECDSA library produced before enveloping it.
    /// </summary>
    /// <param name="der">A DER ECDSA signature, as .NET's <c>DSASignatureFormat.Rfc3279DerSequence</c> produces.</param>
    /// <returns>The canonical signature.</returns>
    /// <exception cref="ArgumentException">The bytes are not a strict DER signature with both integers in [1, n-1].</exception>
    public static byte[] Canonicalize(byte[] der)
    {
        ArgumentNullException.ThrowIfNull(der);
        if (!TryParse(der, out BigInteger r, out BigInteger s) || r >= Order || s >= Order)
        {
            throw new ArgumentException("The bytes are not a strict DER P-256 ECDSA signature.", nameof(der));
        }

        return Encode(r, s > HalfOrder ? Order - s : s);
    }

    private static bool TryParse(byte[] der, out BigInteger r, out BigInteger s)
    {
        r = BigInteger.Zero;
        s = BigInteger.Zero;
        if (der is null || der.Length < 8 || der[0] != 0x30 || der[1] >= 0x80 || der[1] != der.Length - 2)
        {
            return false;
        }

        int position = 2;
        return TryInteger(der, ref position, out r) && TryInteger(der, ref position, out s) && position == der.Length;
    }

    private static bool TryInteger(byte[] der, ref int position, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (position + 2 > der.Length || der[position] != 0x02)
        {
            return false;
        }

        int length = der[position + 1];
        int start = position + 2;
        if (length is 0 or > 33 || start + length > der.Length)
        {
            return false;
        }

        // Positive (no high bit on the first byte), and minimal: a leading zero only when the next byte needs it.
        if ((der[start] & 0x80) != 0 || (der[start] == 0x00 && (length == 1 || (der[start + 1] & 0x80) == 0)))
        {
            return false;
        }

        value = new BigInteger(der.AsSpan(start, length), isUnsigned: true, isBigEndian: true);
        position = start + length;
        return !value.IsZero;
    }

    private static byte[] Encode(BigInteger r, BigInteger s)
    {
        byte[] rBytes = Integer(r);
        byte[] sBytes = Integer(s);
        List<byte> result = new List<byte>(rBytes.Length + sBytes.Length + 2) { 0x30, (byte)(rBytes.Length + sBytes.Length) };
        result.AddRange(rBytes);
        result.AddRange(sBytes);
        return result.ToArray();
    }

    private static byte[] Integer(BigInteger value)
    {
        byte[] magnitude = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        bool pad = (magnitude[0] & 0x80) != 0;
        List<byte> result = new List<byte>(magnitude.Length + 3) { 0x02, (byte)(magnitude.Length + (pad ? 1 : 0)) };
        if (pad)
        {
            result.Add(0x00);
        }

        result.AddRange(magnitude);
        return result.ToArray();
    }
}
