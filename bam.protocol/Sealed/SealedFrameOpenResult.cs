namespace Bam.Protocol.Sealed;

/// <summary>Why a frame was not opened. The host never tells the sender which one (spec section 7).</summary>
public enum SealedFrameRefusal
{
    /// <summary>The frame opened.</summary>
    None,

    /// <summary>The frame names another session.</summary>
    WrongSession,

    /// <summary>The sequence number is not the next one expected: lower (a replay) or higher (a gap).</summary>
    OutOfSequence,

    /// <summary>The sequence number is at or past the per-direction limit.</summary>
    PastLimit,

    /// <summary>The ciphertext is not base64url, or is too short to hold a tag.</summary>
    Malformed,

    /// <summary>The tag does not verify: the frame, its fields or its direction were changed.</summary>
    Tampered,

    /// <summary>The session already ended, after an earlier refusal or when it was closed.</summary>
    SessionEnded,

    /// <summary>A client-to-server frame that isn't the last of its message: a request is one frame.</summary>
    NotLast,

    /// <summary>A request that arrived before the host sealed the previous request's answer: one request at a time.</summary>
    AnswerPending,

    /// <summary>An answer frame that arrived when the client had no request outstanding.</summary>
    NoRequestPending,
}

/// <summary>The outcome of opening a <see cref="SealedFrame"/>.</summary>
public sealed class SealedFrameOpenResult
{
    private SealedFrameOpenResult(SealedFrameRefusal refusal, byte[]? plaintext, string contentType, bool last)
    {
        Refusal = refusal;
        Plaintext = plaintext;
        ContentType = contentType;
        Last = last;
    }

    /// <summary>Why the frame was refused, or <see cref="SealedFrameRefusal.None"/>.</summary>
    public SealedFrameRefusal Refusal { get; }

    /// <summary>True when the frame opened.</summary>
    public bool Opened => Refusal == SealedFrameRefusal.None;

    /// <summary>The plaintext, when the frame opened.</summary>
    public byte[]? Plaintext { get; }

    /// <summary>The plaintext's media type, as the tag vouched for it.</summary>
    public string ContentType { get; }

    /// <summary>Whether the frame ends its message, as the tag vouched for it.</summary>
    public bool Last { get; }

    internal static SealedFrameOpenResult Success(byte[] plaintext, string contentType, bool last)
    {
        return new SealedFrameOpenResult(SealedFrameRefusal.None, plaintext, contentType, last);
    }

    internal static SealedFrameOpenResult Refused(SealedFrameRefusal refusal)
    {
        return new SealedFrameOpenResult(refusal, null, string.Empty, false);
    }
}
