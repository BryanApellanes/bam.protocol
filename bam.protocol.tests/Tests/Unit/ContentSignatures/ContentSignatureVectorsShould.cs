using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.ContentSignatures;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.ContentSignatures;

/// <summary>
/// Holds the C# content signature code to spec/vectors/content-signature.json, which spec/vectors/tools/generate.py
/// writes independently of this code, certificates included (bam.protocol#122).
/// </summary>
[UnitTestMenu("Content signature vectors Should", Selector = "csv")]
public class ContentSignatureVectorsShould : UnitTestMenuContainer
{
    [UnitTest]
    public void VerifyEachValidVectorAndWriteTheSameBytes()
    {
        When.A<ContentSignatureVectorsShould>("decodes, re-encodes and verifies every valid vector",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                List<string> problems = new List<string>();
                int count = 0;
                foreach (JsonElement vector in document.RootElement.GetProperty("valid").EnumerateArray())
                {
                    count++;
                    string name = vector.GetProperty("name").GetString()!;
                    byte[] content = Bytes(vector, "contentBase64");
                    byte[] envelope = Bytes(vector, "envelopeBase64");
                    byte[] payloadBytes = Encoding.UTF8.GetBytes(vector.GetProperty("payloadText").GetString()!);
                    JsonElement expect = vector.GetProperty("expect");

                    ContentSignatureCodecResult<ContentSignatureEnvelope> decoded = ContentSignatureEnvelopeCodec.Decode(envelope);
                    ContentSignatureCodecResult<ContentSignaturePayload> payload = ContentSignaturePayloadCodec.Decode(payloadBytes);
                    if (!decoded.Succeeded || !payload.Succeeded)
                    {
                        problems.Add($"{name}: {decoded.Error ?? payload.Error}");
                        continue;
                    }

                    ContentSignaturePayload expected = new ContentSignaturePayload(expect.GetProperty("accountId").GetString()!, expect.GetProperty("type").GetString()!,
                        expect.GetProperty("length").GetInt64(), expect.GetProperty("sha256").GetString()!, expect.GetProperty("signed").GetInt64());
                    bool sameBytes = decoded.Value!.Payload.AsSpan().SequenceEqual(payloadBytes)
                        && ContentSignatureEnvelopeCodec.Encode(decoded.Value).AsSpan().SequenceEqual(envelope)
                        && ContentSignaturePayloadCodec.Encode(payload.Value!).AsSpan().SequenceEqual(payloadBytes)
                        && ContentSignaturePayloadCodec.Encode(ContentSignaturePayload.For(expected.AccountId, expected.Type, content, DateTimeOffset.FromUnixTimeSeconds(expected.Signed))).AsSpan().SequenceEqual(payloadBytes)
                        && Convert.ToHexStringLower(decoded.Value.Signature) == vector.GetProperty("signatureHex").GetString();
                    if (!sameBytes || payload.Value != expected)
                    {
                        problems.Add($"{name}: bytes or fields differ");
                    }

                    ContentSignatureResult result = Verifier().VerifyAsync(content, envelope).GetAwaiter().GetResult();
                    if (!result.Verified || result.AccountId != expected.AccountId || result.Type != expected.Type
                        || result.ReferenceTime.ToUnixTimeSeconds() != expect.GetProperty("referenceTime").GetInt64() || result.TimeFromReceipt)
                    {
                        problems.Add($"{name}: {result}");
                    }
                }

                return new VectorOutcome(count, problems.ToArray());
            })
            .TheTest
            .ShouldPass<VectorOutcome>((because, outcome) =>
            {
                because.ItsTrue($"there are valid vectors ({outcome.Count})", outcome.Count >= 4);
                because.ItsTrue($"each decodes, re-encodes to the same bytes and verifies ({string.Join("; ", outcome.Problems)})", outcome.Problems.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEachRefusedVectorWithItsCode()
    {
        When.A<ContentSignatureVectorsShould>("verifies every refused vector, every malformed payload and every malformed envelope",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement root = document.RootElement;
                List<string> problems = new List<string>();
                int count = 0;
                foreach (JsonElement vector in root.GetProperty("refused").EnumerateArray())
                {
                    count++;
                    ContentSignatureResult result = Verifier().VerifyAsync(Bytes(vector, "contentBase64"), Bytes(vector, "envelopeBase64")).GetAwaiter().GetResult();
                    string? certificateCode = vector.TryGetProperty("certificateCode", out JsonElement code) ? code.GetString() : null;
                    if (result.Refusal.ToString() != vector.GetProperty("refusal").GetString() || (certificateCode != null && result.CertificateCode != certificateCode))
                    {
                        problems.Add($"{vector.GetProperty("name").GetString()}: {result} ({result.CertificateCode})");
                    }
                }

                foreach (JsonElement vector in root.GetProperty("malformedPayloads").EnumerateArray())
                {
                    count++;
                    ContentSignatureCodecResult<ContentSignaturePayload> payload = ContentSignaturePayloadCodec.Decode(Bytes(vector, "payloadBase64"));
                    if (payload.Refusal != ContentSignatureRefusal.MalformedPayload)
                    {
                        problems.Add($"payload {vector.GetProperty("name").GetString()}: {payload.Refusal}");
                    }
                }

                foreach (JsonElement vector in root.GetProperty("malformedEnvelopes").EnumerateArray())
                {
                    count++;
                    ContentSignatureCodecResult<ContentSignatureEnvelope> envelope = ContentSignatureEnvelopeCodec.Decode(Bytes(vector, "envelopeBase64"));
                    if (envelope.Refusal.ToString() != vector.GetProperty("refusal").GetString())
                    {
                        problems.Add($"envelope {vector.GetProperty("name").GetString()}: {envelope.Refusal}");
                    }
                }

                ContentSignatureCodecResult<ContentSignatureEnvelope> eight = ContentSignatureEnvelopeCodec.Decode(Bytes(root.GetProperty("eightReceipts"), "envelopeBase64"));
                if (!eight.Succeeded || eight.Value!.Receipts.Count != root.GetProperty("eightReceipts").GetProperty("receiptCount").GetInt32())
                {
                    problems.Add($"eight receipts: {eight.Error}");
                }

                return new VectorOutcome(count, problems.ToArray());
            })
            .TheTest
            .ShouldPass<VectorOutcome>((because, outcome) =>
            {
                because.ItsTrue($"there are refusal vectors ({outcome.Count})", outcome.Count >= 65);
                because.ItsTrue($"each is refused with its code, and eight receipts decode ({string.Join("; ", outcome.Problems)})", outcome.Problems.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReadEachInlineVector()
    {
        When.A<ContentSignatureVectorsShould>("reads every inline text vector",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                List<string> problems = new List<string>();
                int count = 0;
                foreach (JsonElement vector in document.RootElement.GetProperty("inline").EnumerateArray())
                {
                    count++;
                    string name = vector.GetProperty("name").GetString()!;
                    byte[] post = Encoding.UTF8.GetBytes(vector.GetProperty("postText").GetString()!);
                    string expected = vector.GetProperty("result").GetString()!;
                    ContentSignatureResult? result = Verifier().VerifyInlineAsync(post).GetAwaiter().GetResult();
                    string actual = result is null ? "None" : result.Verified ? "Signed" : result.Refusal.ToString();
                    if (actual != expected)
                    {
                        problems.Add($"{name}: {actual} ({result})");
                        continue;
                    }

                    ContentSignatureInlineRead read = ContentSignatureInline.Read(post);
                    if (expected == "Signed" && (!read.Content.AsSpan().SequenceEqual(Bytes(vector, "contentBase64")) || !read.Envelope.AsSpan().SequenceEqual(Bytes(vector, "envelopeBase64"))))
                    {
                        problems.Add($"{name}: the content or envelope read differs");
                    }

                    if (expected == "None" && !read.Content.AsSpan().SequenceEqual(post))
                    {
                        problems.Add($"{name}: a text with no signature is hashed whole");
                    }
                }

                return new VectorOutcome(count, problems.ToArray());
            })
            .TheTest
            .ShouldPass<VectorOutcome>((because, outcome) =>
            {
                because.ItsTrue($"there are inline vectors ({outcome.Count})", outcome.Count >= 15);
                because.ItsTrue($"each reads as the vector says ({string.Join("; ", outcome.Problems)})", outcome.Problems.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SignWithTheVectorProcessKeyAndCarryItInline()
    {
        When.A<ContentSignatureVectorsShould>("signs a post with the vector process key, carries it inline, and refuses text it can't carry",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement signer = document.RootElement.GetProperty("signer");
                using ECDsa processKey = ProcessKey(signer);
                byte[] post = Encoding.UTF8.GetBytes("Signed here in C#.\nTwo lines.");
                ContentSignaturePayload payload = ContentSignaturePayload.For(signer.GetProperty("accountId").GetString()!, "text/plain", post, DateTimeOffset.FromUnixTimeSeconds(signer.GetProperty("processNotBefore").GetInt64() + 60));
                byte[] envelope = ContentSigner.Sign(processKey, payload, Bytes(signer, "processCertificateBase64"), Bytes(signer, "deviceCertificateBase64"));
                ContentSignatureResult detached = Verifier().VerifyAsync(post, envelope).GetAwaiter().GetResult();
                byte[] inline = ContentSignatureInline.Append(post, envelope);
                ContentSignatureResult? carried = Verifier().VerifyInlineAsync(inline).GetAwaiter().GetResult();
                string? appendRefusal = Refusal(() => ContentSignatureInline.Append(Encoding.UTF8.GetBytes("Hello\nbam-signature: is how I sign"), envelope));
                string? oneLineRefusal = Refusal(() => ContentSignatureInline.Append(Encoding.UTF8.GetBytes("bam-signature: is how I sign"), envelope));
                string? payloadRefusal = Refusal(() => ContentSignaturePayloadCodec.Encode(payload with { Type = "Text/Plain" }));
                using ECDsa otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                string? keyRefusal = Refusal(() => ContentSigner.Sign(otherKey, payload, Bytes(signer, "processCertificateBase64"), Bytes(signer, "deviceCertificateBase64")));
                ContentSignatureResult refusedByRules = new ContentSignatureVerifier(new DetachedSignatureVerifier(), new RefusingRules()).VerifyAsync(post, envelope).GetAwaiter().GetResult();
                CapturingRules capturing = new CapturingRules();
                new ContentSignatureVerifier(new DetachedSignatureVerifier(), capturing).VerifyAsync(post, envelope).GetAwaiter().GetResult();
                return new SignOutcome(detached.ToString(), carried?.ToString(), appendRefusal, oneLineRefusal, payloadRefusal, keyRefusal, refusedByRules.Refusal, refusedByRules.CertificateCode,
                    AccountKeyDerSignatureIsCanonical(envelope), capturing.ChainRefAccount == payload.AccountId && capturing.SameProcessCertificate);
            })
            .TheTest
            .ShouldPass<SignOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the detached signature verifies ({outcome.Detached})", outcome.Detached.StartsWith("Verified ", StringComparison.Ordinal));
                because.ItsTrue($"so does the same envelope carried inline ({outcome.Inline})", outcome.Inline?.StartsWith("Verified ", StringComparison.Ordinal) == true);
                because.ItsTrue("the signature is written with a low S", outcome.LowS);
                because.ItsTrue($"a text whose last line starts with the prefix is not carried inline ({outcome.AppendRefusal})", outcome.AppendRefusal?.Contains("detached", StringComparison.Ordinal) == true);
                because.ItsTrue($"nor is a one-line text that starts with it ({outcome.OneLineRefusal})", outcome.OneLineRefusal?.Contains("detached", StringComparison.Ordinal) == true);
                because.ItsTrue($"a payload outside its rules is not written ({outcome.PayloadRefusal})", outcome.PayloadRefusal is not null);
                because.ItsTrue($"a key the process certificate doesn't name is refused at signing ({outcome.KeyRefusal})", outcome.KeyRefusal?.Contains("not the key", StringComparison.Ordinal) == true);
                because.ItsTrue("the rules get the process certificate the signature verified under, and its chainRef names the payload's account", outcome.RulesSawTheSigner);
                because.ItsTrue($"a refusal from the certificate rules carries their code ({outcome.RulesRefusal} {outcome.RulesCode})", outcome.RulesRefusal == ContentSignatureRefusal.CertificateRefused && outcome.RulesCode == RefusingRules.Code);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    /// <summary>
    /// Pins what the C# verifier does today with a process certificate whose issuer is nested to the part limit: its
    /// outer walk passes it to the rules intact, and the platform loader keeps the issuer's value opaque on a 1 MB stack
    /// (bam.protocol#200). bam.protocol#202 inverts the first half: once DER inside tbsCertificate is the verifier's,
    /// this certificate is refused at step 3 as <c>BadSignature</c>, as bam.js and bam.py already do, and the vector
    /// moves from <c>csharpOnly</c> into <c>refused</c>.
    /// </summary>
    [UnitTest]
    public void PassAnIssuerNestedToThePartLimitToTheRulesIntact()
    {
        When.A<ContentSignatureVectorsShould>("verifies a post whose process certificate's issuer is nested to the part limit, on a 1 MB stack",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement signer = document.RootElement.GetProperty("signer");
                byte[] certificate = Bytes(document.RootElement.GetProperty("csharpOnly"), "nestedIssuerProcessCertificateBase64");
                using ECDsa processKey = ProcessKey(signer);
                byte[] post = Encoding.UTF8.GetBytes("Signed under a process certificate with a deep issuer.");
                ContentSignaturePayload payload = ContentSignaturePayload.For(signer.GetProperty("accountId").GetString()!, "text/plain", post, DateTimeOffset.FromUnixTimeSeconds(signer.GetProperty("processNotBefore").GetInt64() + 60));
                byte[] envelope = ContentSigner.Sign(processKey, payload, certificate, Bytes(signer, "deviceCertificateBase64"));

                // A recursive parse of this certificate would overflow a small stack. Run on 1 MB, the Windows default;
                // the rules here complete synchronously, so the whole verification stays on this thread.
                CapturingRules capturing = new CapturingRules();
                ContentSignatureResult? reached = null;
                ContentSignatureResult? refused = null;
                Exception? thrown = null;
                Thread thread = new Thread(() =>
                {
                    // An exception here would end the test host, not fail the test, so carry it out instead.
                    try
                    {
                        reached = new ContentSignatureVerifier(new DetachedSignatureVerifier(), capturing).VerifyAsync(post, envelope).GetAwaiter().GetResult();
                        refused = new ContentSignatureVerifier(new DetachedSignatureVerifier(), new RefusingRules()).VerifyAsync(post, envelope).GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        thrown = ex;
                    }
                }, 1024 * 1024);
                thread.Start();
                thread.Join();
                return new NestedIssuerOutcome(certificate.Length, thrown?.ToString(), reached?.Verified == true, capturing.SameProcessCertificate, refused?.Refusal, refused?.CertificateCode);
            })
            .TheTest
            .ShouldPass<NestedIssuerOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the certificate fills a part ({outcome.CertificateBytes} bytes)", outcome.CertificateBytes > 60000 && outcome.CertificateBytes <= 65536);
                because.ItsTrue($"verifying it threw nothing ({outcome.Thrown})", outcome.Thrown is null);
                because.ItsTrue("it passes the verifier's own steps and reaches the rules (until bam.protocol#202)", outcome.ReachedRules);
                because.ItsTrue("with exactly the part's bytes", outcome.RulesSawTheBytes);
                because.ItsTrue($"and the rules' refusal is the verifier's answer ({outcome.Refusal} {outcome.Code})",
                    outcome.Refusal == ContentSignatureRefusal.CertificateRefused && outcome.Code == RefusingRules.Code);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnEnvelopeOverTheLimitsBeforeReadingIt()
    {
        When.A<ContentSignatureVectorsShould>("decodes an envelope one byte over 262 144 bytes, and one with a 65 537-byte part",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                byte[] valid = Bytes(document.RootElement.GetProperty("valid")[0], "envelopeBase64");
                byte[] tooLarge = new byte[ContentSignatureEnvelopeCodec.MaximumEnvelopeBytes + 1];
                valid.CopyTo(tooLarge, 0);
                byte[] longPart = new byte[valid.Length + 4 + ContentSignatureEnvelopeCodec.MaximumPartBytes + 1];
                valid.CopyTo(longPart, 0);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(longPart.AsSpan(valid.Length), ContentSignatureEnvelopeCodec.MaximumPartBytes + 1);
                byte[] atLimitPart = new byte[valid.Length + 4 + ContentSignatureEnvelopeCodec.MaximumPartBytes];
                valid.CopyTo(atLimitPart, 0);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(atLimitPart.AsSpan(valid.Length), ContentSignatureEnvelopeCodec.MaximumPartBytes);
                return new LimitOutcome(ContentSignatureEnvelopeCodec.Decode(tooLarge).Refusal, ContentSignatureEnvelopeCodec.Decode(longPart).Refusal,
                    ContentSignatureEnvelopeCodec.Decode(atLimitPart).Value?.Receipts.Count);
            })
            .TheTest
            .ShouldPass<LimitOutcome>((because, outcome) =>
            {
                because.ItsTrue($"one byte over the envelope limit is EnvelopeTooLarge ({outcome.TooLarge})", outcome.TooLarge == ContentSignatureRefusal.EnvelopeTooLarge);
                because.ItsTrue($"a part one byte over its limit is MalformedEnvelope ({outcome.LongPart})", outcome.LongPart == ContentSignatureRefusal.MalformedEnvelope);
                because.ItsTrue($"a receipt part exactly at its limit decodes ({outcome.AtLimitReceipts})", outcome.AtLimitReceipts == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void BuildTheDeviceCertificateOnThisPlatformWithOnlyTheChainRefUnhandled()
    {
        // The account-key-chain "chainRef" rule: the device certificate is its own root, nothing else is trusted, no
        // store or network is used, and the only status allowed is the unhandled critical chainRef (Windows:
        // HasNotSupportedCriticalExtension, with or without InvalidExtension; OpenSSL: the same flag .NET maps
        // X509_V_ERR_UNHANDLED_CRITICAL_EXTENSION to). CI runs this on Linux; it is run on Windows locally.
        When.A<ContentSignatureVectorsShould>("builds the vector device certificate at the signing time, its own root and nothing else trusted",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement signer = document.RootElement.GetProperty("signer");
                using X509Certificate2 device = X509CertificateLoader.LoadCertificate(Bytes(signer, "deviceCertificateBase64"));
                using X509Chain chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(device);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.DisableCertificateDownloads = true;
                chain.ChainPolicy.VerificationTime = DateTimeOffset.FromUnixTimeSeconds(signer.GetProperty("processNotBefore").GetInt64() + 3600).UtcDateTime;
                chain.Build(device);
                X509ChainStatusFlags flags = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, status) => all | status.Status);
                X509ChainStatusFlags allowed = X509ChainStatusFlags.HasNotSupportedCriticalExtension | X509ChainStatusFlags.InvalidExtension;
                return new PlatformOutcome(flags, (flags & ~allowed) == X509ChainStatusFlags.NoError && flags.HasFlag(X509ChainStatusFlags.HasNotSupportedCriticalExtension),
                    chain.ChainElements.Count, chain.ChainPolicy.ExtraStore.Count);
            })
            .TheTest
            .ShouldPass<PlatformOutcome>((because, outcome) =>
            {
                because.ItsTrue($"only the unhandled critical extension is reported ({outcome.Flags})", outcome.OnlyTheChainRef);
                because.ItsTrue($"the chain is the certificate alone ({outcome.Elements})", outcome.Elements == 1);
                because.ItsTrue("with nothing in the extra store", outcome.ExtraStore == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static bool AccountKeyDerSignatureIsCanonical(byte[] envelope) => Bam.Protocol.Accounts.AccountKeyDerSignature.IsCanonical(ContentSignatureEnvelopeCodec.Decode(envelope).Value!.Signature);

    private static ContentSignatureVerifier Verifier() => new ContentSignatureVerifier(new DetachedSignatureVerifier(), new AcceptingRules());

    private static ECDsa ProcessKey(JsonElement signer)
    {
        string spki = signer.GetProperty("processKey").GetProperty("spkiBase64Url").GetString()!;
        byte[] point = Convert.FromBase64String(spki.Replace('-', '+').Replace('_', '/') + new string('=', (4 - spki.Length % 4) % 4))[^64..];
        return ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = Convert.FromHexString(signer.GetProperty("processKey").GetProperty("privateScalarHex").GetString()!),
            Q = new ECPoint { X = point[..32], Y = point[32..] },
        });
    }

    private static byte[] Bytes(JsonElement element, string property) => Convert.FromBase64String(element.GetProperty(property).GetString()!);

    private static JsonDocument Load() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", "content-signature.json")));

    private static string? Refusal(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Stands in for socialkeyinfrastructure.io#77's rules: accepts, at the signer's time.</summary>
    private sealed class AcceptingRules : IContentCertificateRules
    {
        public Task<ContentCertificateVerdict> CheckAsync(ContentCertificateCheck check, CancellationToken cancellationToken)
            => Task.FromResult(ContentCertificateVerdict.Accept(check.Payload.SignedAt, false));
    }

    private sealed class RefusingRules : IContentCertificateRules
    {
        public const string Code = "KeyNotCurrent";

        public Task<ContentCertificateVerdict> CheckAsync(ContentCertificateCheck check, CancellationToken cancellationToken)
            => Task.FromResult(ContentCertificateVerdict.Refuse(Code, "The device key was removed."));
    }

    private sealed class CapturingRules : IContentCertificateRules
    {
        public string? ChainRefAccount { get; private set; }

        public bool SameProcessCertificate { get; private set; }

        public Task<ContentCertificateVerdict> CheckAsync(ContentCertificateCheck check, CancellationToken cancellationToken)
        {
            ChainRefAccount = check.ProcessChainRef.AccountId;
            SameProcessCertificate = check.ProcessCertificate.RawData.AsSpan().SequenceEqual(check.Envelope.ProcessCertificate);
            return Task.FromResult(ContentCertificateVerdict.Accept(check.Payload.SignedAt, false));
        }
    }

    private sealed record VectorOutcome(int Count, string[] Problems);

    private sealed record NestedIssuerOutcome(int CertificateBytes, string? Thrown, bool ReachedRules, bool RulesSawTheBytes, ContentSignatureRefusal? Refusal, string? Code);

    private sealed record SignOutcome(string Detached, string? Inline, string? AppendRefusal, string? OneLineRefusal, string? PayloadRefusal, string? KeyRefusal, ContentSignatureRefusal RulesRefusal, string? RulesCode, bool LowS, bool RulesSawTheSigner);

    private sealed record LimitOutcome(ContentSignatureRefusal TooLarge, ContentSignatureRefusal LongPart, int? AtLimitReceipts);

    private sealed record PlatformOutcome(X509ChainStatusFlags Flags, bool OnlyTheChainRef, int Elements, int ExtraStore);
}
