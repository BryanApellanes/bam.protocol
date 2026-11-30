using System.Security.Cryptography;
using Bam.Encryption;

namespace Bam.Protocol.Sealed;

/// <summary>
/// A session's two frame keys (spec/sealed-frames.md section 4), derived from the ECDH agreement with HKDF-SHA256:
/// the salt is SHA-256 of the transcript, and each direction has its own info label. The client seals with
/// <see cref="ClientToServer"/> and opens with <see cref="ServerToClient"/>; the host does the reverse.
/// </summary>
public sealed class SealedFrameKeys : IDisposable
{
    /// <summary>The HKDF info for the client-to-server key.</summary>
    public const string ClientToServerLabel = "BAM-SEALED-FRAME-1 client-to-server";

    /// <summary>The HKDF info for the server-to-client key.</summary>
    public const string ServerToClientLabel = "BAM-SEALED-FRAME-1 server-to-client";

    private SealedFrameKeys(AeadKey clientToServer, AeadKey serverToClient)
    {
        ClientToServer = clientToServer;
        ServerToClient = serverToClient;
    }

    /// <summary>The key frames from the client are sealed with.</summary>
    public AeadKey ClientToServer { get; }

    /// <summary>The key frames from the host are sealed with.</summary>
    public AeadKey ServerToClient { get; }

    /// <summary>Derives both keys. The caller disposes the agreement afterwards, which discards the shared secret.</summary>
    /// <param name="agreement">The session's ECDH agreement.</param>
    /// <param name="transcript">The transcript's bytes (<see cref="SealedSessionTranscript.Build"/>).</param>
    /// <returns>The keys.</returns>
    public static SealedFrameKeys Derive(EcdhAgreement agreement, byte[] transcript)
    {
        ArgumentNullException.ThrowIfNull(agreement);
        ArgumentNullException.ThrowIfNull(transcript);
        byte[] salt = Salt(transcript);
        AeadKey clientToServer = agreement.DeriveAeadKey(salt, ClientToServerLabel);
        try
        {
            return new SealedFrameKeys(clientToServer, agreement.DeriveAeadKey(salt, ServerToClientLabel));
        }
        catch
        {
            clientToServer.Dispose();
            throw;
        }
    }

    /// <summary>Builds the keys from known key bytes. For known-answer tests and an implementation's own checks.</summary>
    /// <param name="clientToServer">The 32-byte client-to-server key.</param>
    /// <param name="serverToClient">The 32-byte server-to-client key.</param>
    /// <returns>The keys.</returns>
    public static SealedFrameKeys FromKeyBytes(ReadOnlySpan<byte> clientToServer, ReadOnlySpan<byte> serverToClient)
    {
        AeadKey first = new AeadKey(clientToServer);
        try
        {
            return new SealedFrameKeys(first, new AeadKey(serverToClient));
        }
        catch
        {
            first.Dispose();
            throw;
        }
    }

    /// <summary>The HKDF salt: SHA-256 of the transcript.</summary>
    /// <param name="transcript">The transcript's bytes.</param>
    /// <returns>32 bytes.</returns>
    public static byte[] Salt(byte[] transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        return SHA256.HashData(transcript);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ClientToServer.Dispose();
        ServerToClient.Dispose();
    }
}
