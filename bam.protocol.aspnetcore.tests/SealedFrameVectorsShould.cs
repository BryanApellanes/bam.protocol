using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.Sealed;
using Bam.Test;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// Holds the C# sealed-frames code to the known-answer vectors in <c>spec/vectors/sealed-session.json</c> and
/// <c>sealed-frames.json</c> (bam.protocol#116), the files bam.js and bam.py read too. The shared secret is agreed with
/// BouncyCastle from the vectors' private scalars, so the check of the C# key schedule does not lean on the C# ECDH.
/// </summary>
[UnitTestMenu("Sealed Frame Vectors Should", Selector = "sfv")]
public class SealedFrameVectorsShould : UnitTestMenuContainer
{
    [UnitTest]
    public void BuildEachSessionsTranscriptSignatureAndKeys()
    {
        When.A<SealedFrameVectorsShould>("builds the transcript, checks the signature and derives both keys for every session",
            (test) =>
            {
                KeysFile keys = Vectors.Read<KeysFile>("keys.json");
                SealedSessionFile file = Vectors.Read<SealedSessionFile>("sealed-session.json");
                List<string> failures = new List<string>();
                if (file.TranscriptTag != SealedSessionTranscript.Tag)
                {
                    failures.Add($"the transcript tag is {SealedSessionTranscript.Tag}, the vectors say {file.TranscriptTag}");
                }

                int count = 0;
                foreach (SealedSessionCase session in file.Cases)
                {
                    count++;
                    byte[] transcript = SealedSessionTranscript.Build(
                        session.Audience, session.ActorKeyFingerprint, session.SessionId, session.ClientPublicKey, session.ServerPublicKey, session.Expires);
                    if (Convert.ToHexStringLower(transcript) != session.TranscriptUtf8Hex || Encoding.UTF8.GetString(transcript) != session.Transcript)
                    {
                        failures.Add($"{session.Name}: transcript");
                    }

                    if (!SealedPublicKey.TryDecode(session.ClientPublicKey, out byte[] clientSpki) || !SealedPublicKey.TryDecode(session.ServerPublicKey, out byte[] serverSpki))
                    {
                        failures.Add($"{session.Name}: a session key was refused");
                        continue;
                    }

                    byte[] hostKey = Convert.FromBase64String(keys.Find(session.SigningKey).SpkiNamedCurveBase64);
                    if (!SealedSessionTranscript.VerifySignature(transcript, session.Signature, hostKey))
                    {
                        failures.Add($"{session.Name}: signature");
                    }

                    byte[] clientSide = SharedSecret(session.ClientPrivateScalarHex, serverSpki);
                    byte[] serverSide = SharedSecret(session.ServerPrivateScalarHex, clientSpki);
                    if (Convert.ToHexStringLower(clientSide) != session.SharedHex || Convert.ToHexStringLower(serverSide) != session.SharedHex)
                    {
                        failures.Add($"{session.Name}: shared secret");
                    }

                    byte[] salt = SealedFrameKeys.Salt(transcript);
                    if (Convert.ToHexStringLower(salt) != session.SaltHex)
                    {
                        failures.Add($"{session.Name}: salt");
                    }

                    string clientToServer = Convert.ToHexStringLower(KeyDerivation.Hkdf(clientSide, salt, SealedFrameKeys.ClientToServerLabel, AeadKey.KeyLength));
                    string serverToClient = Convert.ToHexStringLower(KeyDerivation.Hkdf(clientSide, salt, SealedFrameKeys.ServerToClientLabel, AeadKey.KeyLength));
                    if (clientToServer != session.KeyClientToServerHex || serverToClient != session.KeyServerToClientHex)
                    {
                        failures.Add($"{session.Name}: frame keys");
                    }
                }

                return new VectorOutcome(count, string.Join("; ", failures));
            })
            .TheTest
            .ShouldPass<VectorOutcome>((because, outcome) => Agree(because, outcome, 2))
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEachRefusedSession()
    {
        When.A<SealedFrameVectorsShould>("refuses every session in sealed-session.json's refused list",
            (test) =>
            {
                KeysFile keys = Vectors.Read<KeysFile>("keys.json");
                SealedSessionFile file = Vectors.Read<SealedSessionFile>("sealed-session.json");
                List<string> failures = new List<string>();
                int count = 0;
                foreach (RefusedSession refused in file.Refused)
                {
                    count++;
                    byte[] pinned = Convert.FromBase64String(keys.Find(refused.PinnedKey).SpkiNamedCurveBase64);
                    bool accepted = SealedPublicKey.TryDecode(refused.ClientPublicKey, out _)
                        && SealedPublicKey.TryDecode(refused.ServerPublicKey, out _)
                        && SealedSessionTranscript.VerifySignature(
                            SealedSessionTranscript.Build(refused.Audience, refused.ActorKeyFingerprint, refused.SessionId, refused.ClientPublicKey, refused.ServerPublicKey, refused.Expires),
                            refused.Signature,
                            pinned);
                    if (accepted)
                    {
                        failures.Add($"{refused.Name} was accepted");
                    }
                }

                return new VectorOutcome(count, string.Join("; ", failures));
            })
            .TheTest
            .ShouldPass<VectorOutcome>((because, outcome) => Agree(because, outcome, 7))
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SealEachFrameAsRecorded()
    {
        When.A<SealedFrameVectorsShould>("seals every frame in sealed-frames.json to its ciphertext and JSON, and opens it again",
            (test) =>
            {
                SealedFramesFile file = Vectors.Read<SealedFramesFile>("sealed-frames.json");
                using SealedFrameKeys keys = SealedFrameKeys.FromKeyBytes(Convert.FromHexString(file.KeyClientToServerHex), Convert.FromHexString(file.KeyServerToClientHex));
                List<string> failures = new List<string>();
                int count = 0;
                foreach (FrameVector vector in file.Frames)
                {
                    count++;
                    FrameDirection direction = DirectionOf(vector.Direction);
                    AeadKey key = direction == FrameDirection.ClientToServer ? keys.ClientToServer : keys.ServerToClient;
                    byte[] plaintext = Convert.FromHexString(vector.PlaintextHex);
                    if (Convert.ToHexStringLower(SealedFrameCodec.AssociatedData(file.SessionId, direction, vector.Sequence, vector.ContentType, vector.Last)) != vector.AssociatedDataUtf8Hex)
                    {
                        failures.Add($"{vector.Name}: associated data");
                    }

                    SealedFrame frame = SealedFrameCodec.Seal(key, file.SessionId, direction, vector.Sequence, vector.ContentType, vector.Last, plaintext);
                    if (frame.Ciphertext != vector.Ciphertext)
                    {
                        failures.Add($"{vector.Name}: ciphertext");
                    }

                    if (JsonSerializer.Serialize(frame) != vector.Json)
                    {
                        failures.Add($"{vector.Name}: JSON {JsonSerializer.Serialize(frame)}");
                    }

                    SealedFrame? read = JsonSerializer.Deserialize<SealedFrame>(vector.Json);
                    SealedFrameOpenResult opened = SealedFrameCodec.Open(key, file.SessionId, direction, vector.Sequence, read!);
                    if (!opened.Opened || !opened.Plaintext!.AsSpan().SequenceEqual(plaintext) || opened.ContentType != vector.ContentType || opened.Last != vector.Last)
                    {
                        failures.Add($"{vector.Name}: open gave {opened.Refusal}");
                    }
                }

                return new VectorOutcome(count, string.Join("; ", failures));
            })
            .TheTest
            .ShouldPass<VectorOutcome>((because, outcome) => Agree(because, outcome, 8))
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEachRefusedFrame()
    {
        When.A<SealedFrameVectorsShould>("refuses every frame in sealed-frames.json's refused list",
            (test) =>
            {
                SealedFramesFile file = Vectors.Read<SealedFramesFile>("sealed-frames.json");
                using SealedFrameKeys keys = SealedFrameKeys.FromKeyBytes(Convert.FromHexString(file.KeyClientToServerHex), Convert.FromHexString(file.KeyServerToClientHex));
                List<string> failures = new List<string>();
                int count = 0;
                foreach (RefusedFrame refused in file.Refused)
                {
                    count++;
                    FrameDirection direction = DirectionOf(refused.Direction);
                    AeadKey key = direction == FrameDirection.ClientToServer ? keys.ClientToServer : keys.ServerToClient;
                    SealedFrame? frame = JsonSerializer.Deserialize<SealedFrame>(refused.Json);
                    SealedFrameOpenResult result = SealedFrameCodec.Open(key, file.SessionId, direction, refused.ExpectedSequence, frame!);
                    if (result.Opened || result.Plaintext is not null)
                    {
                        failures.Add($"{refused.Name} was opened");
                    }
                }

                return new VectorOutcome(count, string.Join("; ", failures));
            })
            .TheTest
            .ShouldPass<VectorOutcome>((because, outcome) => Agree(because, outcome, 13))
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static FrameDirection DirectionOf(string label)
    {
        return label switch
        {
            SealedFrameCodec.ClientToServerLabel => FrameDirection.ClientToServer,
            SealedFrameCodec.ServerToClientLabel => FrameDirection.ServerToClient,
            _ => throw new InvalidOperationException($"Unknown direction '{label}'."),
        };
    }

    // The X coordinate of own-private times peer-public, as exactly 32 bytes.
    private static byte[] SharedSecret(string privateScalarHex, byte[] peerSpki)
    {
        ECPrivateKeyParameters own = Vectors.PrivateKey(privateScalarHex);
        ECPublicKeyParameters peer = Vectors.PublicKey(Convert.ToHexStringLower(peerSpki.AsSpan(peerSpki.Length - 65)));
        ECPoint shared = peer.Q.Multiply(own.D).Normalize();
        return Vectors.Fixed32(shared.AffineXCoord.ToBigInteger());
    }

    private static void Agree(Because because, VectorOutcome outcome, int atLeast)
    {
        because.ItsTrue($"the file held its vectors: {outcome.Checked} checked", outcome.Checked >= atLeast);
        because.ItsTrue("every vector was answered as recorded: " + outcome.Failures, outcome.Failures.Length == 0);
    }

    private sealed record VectorOutcome(int Checked, string Failures);
}

internal sealed record SealedSessionFile(string TranscriptTag, IReadOnlyList<SealedSessionCase> Cases, IReadOnlyList<RefusedSession> Refused);

internal sealed record SealedSessionCase(
    string Name, string Audience, string ActorKeyFingerprint, string SessionId, string ClientPrivateScalarHex, string ClientPublicKey,
    string ServerPrivateScalarHex, string ServerPublicKey, long Expires, string Transcript, string TranscriptUtf8Hex, string SigningKey,
    string Signature, string SharedHex, string SaltHex, string KeyClientToServerHex, string KeyServerToClientHex);

internal sealed record RefusedSession(
    string Name, string PinnedKey, string Audience, string ActorKeyFingerprint, string SessionId, string ClientPublicKey, string ServerPublicKey,
    long Expires, string SigningKey, string Signature);

internal sealed record SealedFramesFile(string SessionId, string KeyClientToServerHex, string KeyServerToClientHex, IReadOnlyList<FrameVector> Frames, IReadOnlyList<RefusedFrame> Refused);

internal sealed record FrameVector(
    string Name, string Direction, ulong Sequence, string ContentType, bool Last, string PlaintextHex, string AssociatedDataUtf8Hex, string Ciphertext, string Json);

internal sealed record RefusedFrame(string Name, string Direction, ulong ExpectedSequence, string Json);
