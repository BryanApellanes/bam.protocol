using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bam.Test;
using Org.BouncyCastle.X509;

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

    [UnitTest]
    public void RefuseNestingAParserReadsPastTheScan()
    {
        // Round 2 of the #204 review: each of these got past the screen, and the first two then overflowed BouncyCastle.
        When.A<DerNestingShould>("checks a constructed OCTET STRING, an extension of 200 string segments nesting 5,000 levels between them, a five-byte tag number before 5,000 levels, a length running past the data before 40 levels, a five-octet length before 5,000 and 40 levels in an extension and before 5,000 in the key bits, a tagged element of OCTET STRINGs nesting 5,000 levels between them in an extension and in the structure, the same of BIT STRINGs, and a constructed string at the top",
            () => this,
            _ => new ParserParityOutcome(
                DerNesting.IsWithin(new byte[] { 0x30, 0x06, 0x24, 0x04, 0x04, 0x02, 0x05, 0x00 }),
                DerNesting.IsWithin(CertificateWithExtension(SegmentedString(200, 25))),
                DerNesting.IsWithin(CertificateWithExtension(Concat(new byte[] { 0xBF, 0x81, 0x80, 0x80, 0x80, 0x00, 0x80 }, IndefiniteSequences(5_000)))),
                DerNesting.IsWithin(CertificateWithExtension(Concat(new byte[] { 0x30, 0x84, 0x7F, 0xFF, 0xFF, 0xFF }, IndefiniteSequences(40)))),
                DerNesting.IsWithin(CertificateWithExtension(FiveOctetLength(5_000))),
                DerNesting.IsWithin(CertificateWithExtension(FiveOctetLength(40))),
                DerNesting.IsWithin(CertificateWithKeyBits(FiveOctetLength(5_000))),
                CertificateManager.CertificateDer(Pem(CertificateWithExtension(FiveOctetLength(5_000)))) is null,
                CertificateManager.CertificateDer(Pem(CertificateWithKeyBits(FiveOctetLength(5_000)))) is null,
                DerNesting.IsWithin(CertificateWithExtension(TaggedSegments(500, 10, indefinite: true))),
                DerNesting.IsWithin(Concat(new byte[] { 0x30, 0x82, 0x28, 0xA4 }, TaggedSegments(200, 25, indefinite: false))),
                DerNesting.IsWithin(CertificateWithExtension(TaggedBitSegments(500, 10))),
                DerNesting.IsWithin(CertificateWithExtension(SegmentedString(2, 2)))))
            .TheTest
            .ShouldPass<ParserParityOutcome>((because, outcome) =>
            {
                because.ItsTrue("a constructed string in the DER structure is refused (DER forbids it)", !outcome.ConstructedInStructure);
                because.ItsTrue("segments are joined, so nesting split across 200 segments is refused", !outcome.SegmentedDeep);
                because.ItsTrue("a tag number longer than four bytes doesn't end the scan", !outcome.FiveByteTag);
                because.ItsTrue("a length running past the data doesn't end the scan", !outcome.LengthOverrun);
                because.ItsTrue("a five-octet length with leading zeros doesn't end the scan (5,000 levels)", !outcome.FiveOctetLengthDeep);
                because.ItsTrue("nor at 40 levels", !outcome.FiveOctetLengthForty);
                because.ItsTrue("nor in the public key bits, which BouncyCastle decodes later on the caller's stack", !outcome.FiveOctetLengthInKey);
                because.ItsTrue("CertificateDer refuses the extension case", outcome.CertificateDerRefusesExtension);
                because.ItsTrue("CertificateDer refuses the key-bits case", outcome.CertificateDerRefusesKey);
                because.ItsTrue("a tagged element's OCTET STRING children are joined, as an implicit-tag parse joins them (in an extension)", !outcome.TaggedJoinInExtension);
                because.ItsTrue("and in the DER structure", !outcome.TaggedJoinInStructure);
                because.ItsTrue("a tagged element of BIT STRINGs is joined too, pad bytes dropped", !outcome.TaggedBitJoin);
                because.ItsTrue("4 levels split across 2 segments pass", outcome.SegmentedShallow);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void BoundTheScanWorkAndDocumentWhatIsNotScanned()
    {
        // Round 4 of the #204 review. A ladder of [0] { OCTET STRING { ... } } is scanned twice per rung (as the tag's
        // joined string and as the OCTET STRING itself), so the work doubles with each rung while the depth stays legal:
        // only the scan budget refuses it. Primitive tagged content is the documented boundary: it is not scanned.
        When.A<DerNestingShould>("checks a 15-rung, a 6-rung and a 3-rung tagged-string ladder, a 12-rung one in an extension, and 5,000 levels inside a primitive [0]",
            () => this,
            _ => new BudgetOutcome(
                DerNesting.IsWithin(TaggedStringLadder(15)),
                DerNesting.IsWithin(TaggedStringLadder(6)),
                DerNesting.IsWithin(TaggedStringLadder(3)),
                DerNesting.IsWithin(CertificateWithExtension(TaggedStringLadder(12))),
                DerNesting.IsWithin(Concat(new byte[] { 0x30, 0x82, 0x27, 0x14, 0x80, 0x82, 0x27, 0x10 }, IndefiniteSequences(5_000)))))
            .TheTest
            .ShouldPass<BudgetOutcome>((because, outcome) =>
            {
                because.ItsTrue("15 rungs, within the depth limit, are refused by the scan budget alone", !outcome.FifteenRungs);
                because.ItsTrue("6 rungs, where the budget starts refusing, are refused (a looser budget shows up here)", !outcome.SixRungs);
                because.ItsTrue("3 rungs pass, so the shape itself isn't refused", outcome.ThreeRungs);
                because.ItsTrue("12 rungs in an extension are refused", !outcome.TwelveRungsInExtension);
                because.ItsTrue("primitive tagged content is not scanned: the documented boundary", outcome.PrimitiveTaggedPasses);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverPassWhatOverflowsBouncyCastle()
    {
        // The property the screen exists for: whatever it passes, BouncyCastle parses on a default 1 MB stack and returns
        // or throws, rather than overflowing and taking the process with it.
        When.A<DerNestingShould>("parses with BouncyCastle, and reads the public key of, on a 1 MB stack, every certificate in a set of hostile and ordinary ones (in an extension and in the key bits) that the screen passes",
            () => this,
            _ =>
            {
                List<byte[]> values = new List<byte[]>
                {
                    IndefiniteSequences(3), IndefiniteSequences(40), IndefiniteSequences(5_500),
                    NonMinimalSequences(3), NonMinimalSequences(1_500),
                    SegmentedString(2, 2), SegmentedString(200, 25),
                    Concat(new byte[] { 0xBF, 0x81, 0x80, 0x80, 0x80, 0x00, 0x80 }, IndefiniteSequences(5_000)),
                    Concat(new byte[] { 0x30, 0x84, 0x7F, 0xFF, 0xFF, 0xFF }, IndefiniteSequences(5_000)),
                    FiveOctetLength(40), FiveOctetLength(5_000),
                    TaggedSegments(500, 10, indefinite: true), TaggedSegments(2, 2, indefinite: true),
                    TaggedBitSegments(500, 10), TaggedBitSegments(2, 2),
                    NestedSequences(20), NestedSequences(4_000),
                };
                List<byte[]> certificates = new List<byte[]>();
                foreach (byte[] value in values)
                {
                    certificates.Add(CertificateWithExtension(value));
                    certificates.Add(CertificateWithKeyBits(value));
                }
                int passed = 0;
                int parsedCleanly = 0;
                foreach (byte[] certificate in certificates)
                {
                    if (!DerNesting.IsWithin(certificate))
                    {
                        continue;
                    }
                    passed++;
                    if (ParsesOnDefaultStack(certificate))
                    {
                        parsedCleanly++;
                    }
                }
                byte[] real = SelfSignedCertificate();
                return new GuardOutcome(certificates.Count, passed, parsedCleanly, DerNesting.IsWithin(real) && ParsesOnDefaultStack(real));
            })
            .TheTest
            .ShouldPass<GuardOutcome>((because, outcome) =>
            {
                because.ItsTrue($"every certificate the screen passed ({outcome.Passed} of {outcome.Checked}) was parsed without overflowing the stack", outcome.ParsedCleanly == outcome.Passed);
                because.ItsTrue("the shallow ones pass, so the parse was really exercised", outcome.Passed >= 3);
                because.ItsTrue("a real certificate passes and parses", outcome.RealCertificate);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    /// <summary>
    /// Parses <paramref name="certificate"/> with BouncyCastle on a thread with a 1 MB stack, then reads its public key,
    /// which BouncyCastle decodes only then. True when both returned or threw; a stack overflow ends the process, which
    /// fails the run.
    /// </summary>
    private static bool ParsesOnDefaultStack(byte[] certificate)
    {
        bool finished = false;
        Thread thread = new Thread(() =>
        {
            try
            {
                new X509CertificateParser().ReadCertificate(certificate)?.GetPublicKey();
            }
            catch (Exception)
            {
                // A clean refusal is fine; only a crash is not.
            }
            finished = true;
        }, 1024 * 1024);
        thread.Start();
        thread.Join();
        return finished;
    }

    /// <summary>
    /// A constructed OCTET STRING of <paramref name="segments"/> primitive segments, each holding
    /// <paramref name="levelsPerSegment"/> indefinite-length SEQUENCE headers, so the nesting runs across the segments.
    /// </summary>
    internal static byte[] SegmentedString(int segments, int levelsPerSegment)
    {
        byte[] segment = Concat(new byte[] { 0x04, (byte)(levelsPerSegment * 2) }, IndefiniteSequences(levelsPerSegment));
        int length = segments * segment.Length;
        byte[] value = new byte[length + 4];
        value[0] = 0x24;
        value[1] = 0x82;
        value[2] = (byte)(length >> 8);
        value[3] = (byte)length;
        for (int index = 0; index < segments; index++)
        {
            segment.CopyTo(value, 4 + (index * segment.Length));
        }
        return value;
    }

    /// <summary><paramref name="depth"/> indefinite levels inside a SEQUENCE whose length takes five octets, three of them zero.</summary>
    internal static byte[] FiveOctetLength(int depth)
    {
        byte[] inner = IndefiniteSequences(depth);
        return Concat(new byte[] { 0x30, 0x85, 0x00, 0x00, 0x00, (byte)(inner.Length >> 8), (byte)inner.Length }, inner);
    }

    /// <summary>A certificate whose RSA public key bits are <paramref name="keyBits"/>, signed with a throwaway ECDSA key.</summary>
    internal static byte[] CertificateWithKeyBits(byte[] keyBits)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        PublicKey key = new PublicKey(new Oid("1.2.840.113549.1.1.1"), new AsnEncodedData(new byte[] { 0x05, 0x00 }), new AsnEncodedData(keyBits));
        CertificateRequest request = new CertificateRequest(new X500DistinguishedName("CN=der-nesting"), key, HashAlgorithmName.SHA256);
        using X509Certificate2 certificate = request.Create(new X500DistinguishedName("CN=der-nesting"), X509SignatureGenerator.CreateForECDsa(signer), DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1), new byte[] { 1 });
        return certificate.RawData;
    }

    /// <summary>
    /// A constructed [0] holding <paramref name="segments"/> OCTET STRINGs, each of <paramref name="levelsPerSegment"/>
    /// indefinite SEQUENCE headers, so the nesting runs across them once joined; indefinite or a two-byte definite length.
    /// </summary>
    internal static byte[] TaggedSegments(int segments, int levelsPerSegment, bool indefinite)
    {
        byte[] segment = Concat(new byte[] { 0x04, (byte)(levelsPerSegment * 2) }, IndefiniteSequences(levelsPerSegment));
        byte[] children = new byte[segments * segment.Length];
        for (int index = 0; index < segments; index++)
        {
            segment.CopyTo(children, index * segment.Length);
        }
        return indefinite
            ? Concat(Concat(new byte[] { 0xA0, 0x80 }, children), new byte[] { 0x00, 0x00 })
            : Concat(new byte[] { 0xA0, 0x82, (byte)(children.Length >> 8), (byte)children.Length }, children);
    }

    /// <summary>
    /// An indefinite constructed [0] holding <paramref name="segments"/> BIT STRINGs, each a zero pad byte and
    /// <paramref name="levelsPerSegment"/> indefinite SEQUENCE headers.
    /// </summary>
    internal static byte[] TaggedBitSegments(int segments, int levelsPerSegment)
    {
        byte[] segment = Concat(new byte[] { 0x03, (byte)((levelsPerSegment * 2) + 1), 0x00 }, IndefiniteSequences(levelsPerSegment));
        byte[] children = new byte[segments * segment.Length];
        for (int index = 0; index < segments; index++)
        {
            segment.CopyTo(children, index * segment.Length);
        }
        return Concat(Concat(new byte[] { 0xA0, 0x80 }, children), new byte[] { 0x00, 0x00 });
    }

    /// <summary>
    /// A SEQUENCE of 5,500 NULLs wrapped <paramref name="rungs"/> times as <c>[0] { OCTET STRING { ... } }</c>, in DER.
    /// </summary>
    internal static byte[] TaggedStringLadder(int rungs)
    {
        AsnWriter writer = new AsnWriter(AsnEncodingRules.DER);
        writer.PushSequence();
        for (int index = 0; index < 5_500; index++)
        {
            writer.WriteNull();
        }
        writer.PopSequence();
        byte[] inner = writer.Encode();
        for (int rung = 0; rung < rungs; rung++)
        {
            AsnWriter wrap = new AsnWriter(AsnEncodingRules.DER);
            Asn1Tag tag = new Asn1Tag(TagClass.ContextSpecific, 0, true);
            wrap.PushSequence(tag);
            wrap.WriteOctetString(inner);
            wrap.PopSequence(tag);
            inner = wrap.Encode();
        }
        return inner;
    }

    private static string Pem(byte[] der) => new string(PemEncoding.Write("CERTIFICATE", der));

    private static byte[] Concat(byte[] first, byte[] second)
    {
        byte[] joined = new byte[first.Length + second.Length];
        first.CopyTo(joined, 0);
        second.CopyTo(joined, first.Length);
        return joined;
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

    private sealed record ParserParityOutcome(bool ConstructedInStructure, bool SegmentedDeep, bool FiveByteTag, bool LengthOverrun, bool FiveOctetLengthDeep, bool FiveOctetLengthForty, bool FiveOctetLengthInKey, bool CertificateDerRefusesExtension, bool CertificateDerRefusesKey, bool TaggedJoinInExtension, bool TaggedJoinInStructure, bool TaggedBitJoin, bool SegmentedShallow);

    private sealed record BudgetOutcome(bool FifteenRungs, bool SixRungs, bool ThreeRungs, bool TwelveRungsInExtension, bool PrimitiveTaggedPasses);

    private sealed record GuardOutcome(int Checked, int Passed, int ParsedCleanly, bool RealCertificate);

    private sealed record BerOutcome(bool IndefiniteDeep, bool NonMinimalDeep, bool IndefiniteForty, bool IndefiniteShallow);
}
