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
    [UnitTest]
    public void BoundTheDepthWithoutRecursing()
    {
        When.A<DerNestingShould>("checks nesting at the limit, one past it, 16,384 levels deep, inside an OCTET STRING, with a trailing byte, in BER, and a real certificate",
            () => this,
            _ =>
            {
                byte[] atLimit = NestedSequences(DerNesting.DefaultMaximumDepth);
                byte[] trailing = new byte[atLimit.Length + 1];
                atLimit.CopyTo(trailing, 0);
                return new DepthOutcome(
                    DerNesting.IsWithin(atLimit),
                    DerNesting.IsWithin(NestedSequences(DerNesting.DefaultMaximumDepth + 1)),
                    DerNesting.IsWithin(NestedSequences(16 * 1024)),
                    DerNesting.IsWithin(InOctetString(NestedSequences(DerNesting.DefaultMaximumDepth))),
                    DerNesting.IsWithin(InOctetString(NestedSequences(4))),
                    DerNesting.IsWithin(trailing),
                    DerNesting.IsWithin(new byte[] { 0x30, 0x80, 0x00, 0x00 }),
                    DerNesting.IsWithin(ReadOnlyMemory<byte>.Empty),
                    DerNesting.IsWithin(SelfSignedCertificate()));
            })
            .TheTest
            .ShouldPass<DepthOutcome>((because, outcome) =>
            {
                because.ItsTrue("nesting at the limit passes", outcome.AtLimit);
                because.ItsTrue("one level past it is refused", !outcome.PastLimit);
                because.ItsTrue("16,384 levels are refused, and the walk returns", !outcome.VeryDeep);
                because.ItsTrue("nesting carried inside an OCTET STRING counts", !outcome.DeepInsideOctetString);
                because.ItsTrue("shallow DER inside an OCTET STRING passes", outcome.ShallowInsideOctetString);
                because.ItsTrue("a trailing byte is refused", !outcome.Trailing);
                because.ItsTrue("an indefinite (BER) length is refused", !outcome.IndefiniteLength);
                because.ItsTrue("nothing is refused", !outcome.Empty);
                because.ItsTrue("a real certificate passes", outcome.RealCertificate);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static byte[] NestedSequences(int depth)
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

    private sealed record DepthOutcome(bool AtLimit, bool PastLimit, bool VeryDeep, bool DeepInsideOctetString, bool ShallowInsideOctetString, bool Trailing, bool IndefiniteLength, bool Empty, bool RealCertificate);
}
