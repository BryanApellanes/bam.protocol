using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit;

/// <summary>
/// bam.protocol#191: <see cref="DerNesting"/> screens DER for depth without recursing, so nested input can't overflow
/// the stack of a recursive parser it is meant to protect.
/// </summary>
[UnitTestMenu("DerNesting Should", Selector = "dern")]
public class DerNestingShould : UnitTestMenuContainer
{
    /// <summary>The OID of the BasicConstraints extension, which BouncyCastle decodes eagerly.</summary>
    private const string BasicConstraintsOid = "2.5.29.19";

    [UnitTest]
    public void BoundTheDepthWithoutRecursing()
    {
        When.A<DerNestingShould>("checks nesting at the limit, one past it, 16,384 levels deep, inside an OCTET STRING with and without a trailing byte, with a trailing byte, in BER, and empty",
            () => this,
            _ =>
            {
                byte[] atLimit = NestedSequences(DerNesting.DefaultMaximumDepth);
                byte[] trailing = new byte[atLimit.Length + 1];
                atLimit.CopyTo(trailing, 0);
                byte[] deep = NestedSequences(40);
                byte[] deepThenJunk = new byte[deep.Length + 1];
                deep.CopyTo(deepThenJunk, 0);
                deepThenJunk[^1] = 0xFF;
                return new DepthOutcome(
                    DerNesting.IsWithin(atLimit),
                    DerNesting.IsWithin(NestedSequences(DerNesting.DefaultMaximumDepth + 1)),
                    DerNesting.IsWithin(NestedSequences(16 * 1024)),
                    DerNesting.IsWithin(InOctetString(NestedSequences(DerNesting.DefaultMaximumDepth))),
                    DerNesting.IsWithin(InOctetString(deepThenJunk)),
                    DerNesting.IsWithin(InOctetString(NestedSequences(4))),
                    DerNesting.IsWithin(trailing),
                    DerNesting.IsWithin(new byte[] { 0x30, 0x80, 0x00, 0x00 }),
                    DerNesting.IsWithin(ReadOnlyMemory<byte>.Empty));
            })
            .TheTest
            .ShouldPass<DepthOutcome>((because, outcome) =>
            {
                because.ItsTrue("nesting at the limit passes", outcome.AtLimit);
                because.ItsTrue("one level past it is refused", !outcome.PastLimit);
                because.ItsTrue("16,384 levels are refused, and the walk returns", !outcome.VeryDeep);
                because.ItsTrue("nesting carried inside an OCTET STRING counts", !outcome.DeepInsideOctetString);
                because.ItsTrue("and still counts when junk follows it", !outcome.DeepThenJunkInsideOctetString);
                because.ItsTrue("shallow DER inside an OCTET STRING passes", outcome.ShallowInsideOctetString);
                because.ItsTrue("a trailing byte is refused", !outcome.Trailing);
                because.ItsTrue("an indefinite (BER) length at the top is refused", !outcome.IndefiniteLength);
                because.ItsTrue("nothing is refused", !outcome.Empty);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void PassEveryRealCertificate()
    {
        // The review of #204 found a third of real certificates refused: random signature bytes were read as DER.
        When.A<DerNestingShould>("checks 64 freshly issued RSA-2048 certificates with BasicConstraints and a subject key identifier",
            () => this,
            _ => Enumerable.Range(0, 64).Count(index => !DerNesting.IsWithin(SelfSignedCertificate())))
            .TheTest
            .ShouldPass<int>((because, refused) =>
            {
                because.ItsTrue($"none is refused ({refused} of 64 were)", refused == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseBerNestingCarriedInAnExtension()
    {
        // BouncyCastle decodes BasicConstraints eagerly with BER rules; both of these overflowed its stack (#204 review).
        When.A<DerNestingShould>("checks certificates whose BasicConstraints value is 5,500 indefinite-length SEQUENCEs, 1,500 SEQUENCEs with non-minimal lengths, 40 indefinite-length SEQUENCEs, and 3",
            () => this,
            _ => new BerOutcome(
                DerNesting.IsWithin(CertificateWithExtension(IndefiniteSequences(5_500))),
                DerNesting.IsWithin(CertificateWithExtension(NonMinimalSequences(1_500))),
                DerNesting.IsWithin(CertificateWithExtension(IndefiniteSequences(40))),
                DerNesting.IsWithin(CertificateWithExtension(IndefiniteSequences(3)))))
            .TheTest
            .ShouldPass<BerOutcome>((because, outcome) =>
            {
                because.ItsTrue("5,500 unterminated indefinite levels are refused", !outcome.IndefiniteDeep);
                because.ItsTrue("1,500 non-minimal-length levels are refused", !outcome.NonMinimalDeep);
                because.ItsTrue("40 indefinite levels are refused", !outcome.IndefiniteForty);
                because.ItsTrue("3 indefinite levels pass", outcome.IndefiniteShallow);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    /// <summary>A certificate whose BasicConstraints extension carries <paramref name="value"/> as its raw value.</summary>
    internal static byte[] CertificateWithExtension(byte[] value)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new CertificateRequest("CN=der-nesting", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509Extension(BasicConstraintsOid, value, true));
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.RawData;
    }

    /// <summary><paramref name="depth"/> indefinite-length SEQUENCE headers with no end-of-contents markers.</summary>
    internal static byte[] IndefiniteSequences(int depth)
    {
        byte[] bytes = new byte[depth * 2];
        for (int level = 0; level < depth; level++)
        {
            bytes[level * 2] = 0x30;
            bytes[(level * 2) + 1] = 0x80;
        }
        return bytes;
    }

    /// <summary><paramref name="depth"/> nested SEQUENCEs, each length in a four-byte long form DER forbids.</summary>
    internal static byte[] NonMinimalSequences(int depth)
    {
        byte[] inner = Array.Empty<byte>();
        for (int level = 0; level < depth; level++)
        {
            byte[] outer = new byte[inner.Length + 6];
            outer[0] = 0x30;
            outer[1] = 0x84;
            outer[2] = (byte)(inner.Length >> 24);
            outer[3] = (byte)(inner.Length >> 16);
            outer[4] = (byte)(inner.Length >> 8);
            outer[5] = (byte)inner.Length;
            inner.CopyTo(outer, 6);
            inner = outer;
        }
        return inner;
    }

    internal static byte[] NestedSequences(int depth)
    {
        AsnWriter writer = new AsnWriter(AsnEncodingRules.DER);
        for (int level = 0; level < depth; level++)
        {
            writer.PushSequence();
        }
        for (int level = 0; level < depth; level++)
        {
            writer.PopSequence();
        }
        return writer.Encode();
    }

    private static byte[] InOctetString(byte[] inner)
    {
        AsnWriter writer = new AsnWriter(AsnEncodingRules.DER);
        writer.PushSequence();
        writer.WriteOctetString(inner);
        writer.PopSequence();
        return writer.Encode();
    }

    private static byte[] SelfSignedCertificate()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new CertificateRequest("CN=der-nesting", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.RawData;
    }

    private sealed record DepthOutcome(bool AtLimit, bool PastLimit, bool VeryDeep, bool DeepInsideOctetString, bool DeepThenJunkInsideOctetString, bool ShallowInsideOctetString, bool Trailing, bool IndefiniteLength, bool Empty);

    private sealed record BerOutcome(bool IndefiniteDeep, bool NonMinimalDeep, bool IndefiniteForty, bool IndefiniteShallow);
}
