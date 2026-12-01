using System.Globalization;
using System.Text;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Sealed;

/// <summary>
/// Seals and opens single frames (spec/sealed-frames.md sections 5 and 7). It keeps no state: the caller supplies the
/// key, the direction and the sequence number, and <see cref="SealedChannel"/> keeps those for a live session. Both
/// the client and the host use this one definition of the nonce and the associated data.
/// </summary>
public static class SealedFrameCodec
{
    /// <summary>The associated-data line for client-to-server frames.</summary>
    public const string ClientToServerLabel = "c2s";

    /// <summary>The associated-data line for server-to-client frames.</summary>
    public const string ServerToClientLabel = "s2c";

    /// <summary>What is appended to the content type line when a frame is the last of its message.</summary>
    public const string LastMarker = ";last";

    /// <summary>The most frames one direction of a session carries: sequence numbers run below this.</summary>
    public const ulong FrameLimit = SequenceNonce.SessionFrameLimit;

    /// <summary>Seals one frame.</summary>
    /// <param name="key">The key for <paramref name="direction"/>.</param>
    /// <param name="sessionId">The session id.</param>
    /// <param name="direction">Who is sending.</param>
    /// <param name="sequence">The frame's number in its direction; below <see cref="FrameLimit"/>.</param>
    /// <param name="contentType">The plaintext's media type, lower case with no parameters, or empty.</param>
    /// <param name="last">True on the final frame of a message.</param>
    /// <param name="plaintext">The body to seal.</param>
    /// <returns>The frame.</returns>
    public static SealedFrame Seal(AeadKey key, string sessionId, FrameDirection direction, ulong sequence, string contentType, bool last, ReadOnlySpan<byte> plaintext)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(contentType);
        if (!SequenceNonce.TryCreate(direction, sequence, FrameLimit, out byte[] nonce))
        {
            throw new ArgumentOutOfRangeException(nameof(sequence), sequence, $"A direction carries at most {FrameLimit} frames; open a new session.");
        }

        byte[] associatedData = AssociatedData(sessionId, direction, sequence, contentType, last);
        byte[] sealedBytes = key.Seal(nonce, plaintext, associatedData);
        return new SealedFrame
        {
            SessionId = sessionId,
            Sequence = sequence,
            ContentType = contentType,
            Last = last,
            Ciphertext = Base64UrlEncoder.Default.Encode(sealedBytes),
        };
    }

    /// <summary>
    /// Opens one frame, checking in the spec's order: the session, then the sequence number, then the tag. Nothing is
    /// decrypted before the session and sequence checks pass, and no plaintext is returned unless the tag verifies.
    /// </summary>
    /// <param name="key">The key for <paramref name="direction"/>.</param>
    /// <param name="sessionId">The session the receiver holds.</param>
    /// <param name="direction">Who sent the frame.</param>
    /// <param name="expectedSequence">The next sequence number the receiver expects in that direction.</param>
    /// <param name="frame">The frame.</param>
    /// <returns>The plaintext, or why the frame was refused.</returns>
    public static SealedFrameOpenResult Open(AeadKey key, string sessionId, FrameDirection direction, ulong expectedSequence, SealedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(frame);
        if (!string.Equals(frame.SessionId, sessionId, StringComparison.Ordinal))
        {
            return SealedFrameOpenResult.Refused(SealedFrameRefusal.WrongSession);
        }

        if (frame.Sequence >= FrameLimit)
        {
            return SealedFrameOpenResult.Refused(SealedFrameRefusal.PastLimit);
        }

        if (frame.Sequence != expectedSequence)
        {
            return SealedFrameOpenResult.Refused(SealedFrameRefusal.OutOfSequence);
        }

        string contentType = frame.ContentType ?? string.Empty;
        byte[] sealedBytes;
        try
        {
            sealedBytes = Base64UrlEncoder.Default.Decode(frame.Ciphertext ?? string.Empty);
        }
        catch (FormatException)
        {
            return SealedFrameOpenResult.Refused(SealedFrameRefusal.Malformed);
        }

        if (sealedBytes.Length < AeadKey.TagLength || !SequenceNonce.TryCreate(direction, frame.Sequence, FrameLimit, out byte[] nonce))
        {
            return SealedFrameOpenResult.Refused(SealedFrameRefusal.Malformed);
        }

        byte[] associatedData;
        try
        {
            associatedData = AssociatedData(sessionId, direction, frame.Sequence, contentType, frame.Last);
        }
        catch (ArgumentException)
        {
            // A content type with a control character can never have been sealed by a sender following the spec.
            return SealedFrameOpenResult.Refused(SealedFrameRefusal.Malformed);
        }

        AeadOpenResult opened = key.Open(nonce, sealedBytes, associatedData);
        if (!opened.Succeeded || opened.Plaintext is null)
        {
            return SealedFrameOpenResult.Refused(opened.Status == AeadOpenStatus.Tampered ? SealedFrameRefusal.Tampered : SealedFrameRefusal.Malformed);
        }

        return SealedFrameOpenResult.Success(opened.Plaintext, contentType, frame.Last);
    }

    /// <summary>
    /// The associated data of a frame: five lines under <c>BAM-SEALED-FRAME-1</c>, with <see cref="LastMarker"/>
    /// appended to the content type line of a last frame.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="direction">Who is sending.</param>
    /// <param name="sequence">The frame's number.</param>
    /// <param name="contentType">The plaintext's media type, or empty.</param>
    /// <param name="last">True on the final frame of a message.</param>
    /// <returns>The UTF-8 bytes.</returns>
    /// <exception cref="ArgumentException">A field holds a control character or is not valid text.</exception>
    public static byte[] AssociatedData(string sessionId, FrameDirection direction, ulong sequence, string contentType, bool last)
    {
        // Composed here, not through TaggedPayload.Build: that builds signed payloads and refuses this tag, which is
        // never signed. The line rules are the same: no field may hold a control character.
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(contentType);
        string[] fields =
        [
            sessionId,
            Label(direction),
            sequence.ToString(CultureInfo.InvariantCulture),
            last ? contentType + LastMarker : contentType,
        ];
        foreach (string field in fields)
        {
            if (field.Any(char.IsControl))
            {
                throw new ArgumentException("A frame field contains a control character.");
            }
        }

        try
        {
            return new UTF8Encoding(false, true).GetBytes(TaggedPayload.SealedFrame + "\n" + string.Join("\n", fields));
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("A frame field is not valid text (a lone surrogate).");
        }
    }

    /// <summary>The associated-data label of a direction.</summary>
    /// <param name="direction">The direction.</param>
    /// <returns><c>c2s</c> or <c>s2c</c>.</returns>
    public static string Label(FrameDirection direction)
    {
        return direction switch
        {
            FrameDirection.ClientToServer => ClientToServerLabel,
            FrameDirection.ServerToClient => ServerToClientLabel,
            _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Not a frame direction."),
        };
    }
}
