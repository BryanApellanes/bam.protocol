using Bam.Encryption;

namespace Bam.Protocol.Sealed;

/// <summary>Which end of a sealed session a <see cref="SealedChannel"/> is.</summary>
public enum SealedChannelRole
{
    /// <summary>The client: sends client-to-server frames and receives server-to-client ones.</summary>
    Client,

    /// <summary>The host: sends server-to-client frames and receives client-to-server ones.</summary>
    Server,
}

/// <summary>
/// One end of a live sealed session. It numbers what it sends, expects exactly the next number of what it receives,
/// and ends the session on the first frame that fails the sequence or tag check (spec/sealed-frames.md section 7):
/// the keys are forgotten and every later frame is refused. Safe to use from several threads.
/// </summary>
public sealed class SealedChannel : IDisposable
{
    private readonly object _lock = new object();
    private readonly SealedFrameKeys _keys;
    private readonly AeadKey _sendKey;
    private readonly AeadKey _receiveKey;
    private readonly FrameDirection _sendDirection;
    private readonly FrameDirection _receiveDirection;
    private ulong _nextSend;
    private ulong _nextReceive;
    private bool _ended;

    /// <summary>Takes ownership of <paramref name="keys"/>; the channel disposes them when it ends.</summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="keys">The session's frame keys.</param>
    /// <param name="role">Which end this is.</param>
    public SealedChannel(string sessionId, SealedFrameKeys keys, SealedChannelRole role)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentNullException.ThrowIfNull(keys);
        SessionId = sessionId;
        _keys = keys;
        bool client = role == SealedChannelRole.Client;
        _sendKey = client ? keys.ClientToServer : keys.ServerToClient;
        _receiveKey = client ? keys.ServerToClient : keys.ClientToServer;
        _sendDirection = client ? FrameDirection.ClientToServer : FrameDirection.ServerToClient;
        _receiveDirection = client ? FrameDirection.ServerToClient : FrameDirection.ClientToServer;
    }

    /// <summary>The session id.</summary>
    public string SessionId { get; }

    /// <summary>True once the session has ended: a frame was refused, the send limit was reached, or it was disposed.</summary>
    public bool Ended
    {
        get
        {
            lock (_lock)
            {
                return _ended;
            }
        }
    }

    /// <summary>
    /// Seals the next frame. Its number is used whether or not the frame arrives, so a send that may have failed in
    /// transit is never retried on this session: open a new one.
    /// </summary>
    /// <param name="contentType">The plaintext's media type, lower case with no parameters, or empty.</param>
    /// <param name="last">True on the final frame of a message.</param>
    /// <param name="plaintext">The body.</param>
    /// <returns>The frame.</returns>
    /// <exception cref="InvalidOperationException">The session has ended or has sent its last allowed frame.</exception>
    public SealedFrame Seal(string contentType, bool last, ReadOnlySpan<byte> plaintext)
    {
        lock (_lock)
        {
            if (_ended)
            {
                throw new InvalidOperationException("The sealed session has ended; open a new one.");
            }

            if (_nextSend >= SealedFrameCodec.FrameLimit)
            {
                EndLocked();
                throw new InvalidOperationException("The sealed session has sent its last allowed frame; open a new one.");
            }

            ulong sequence = _nextSend++;
            return SealedFrameCodec.Seal(_sendKey, SessionId, _sendDirection, sequence, contentType, last, plaintext);
        }
    }

    /// <summary>Opens the next frame from the other end.</summary>
    /// <param name="frame">The frame.</param>
    /// <returns>The plaintext, or why it was refused. Any refusal but <see cref="SealedFrameRefusal.WrongSession"/> ends the session.</returns>
    public SealedFrameOpenResult Open(SealedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_lock)
        {
            if (_ended)
            {
                return SealedFrameOpenResult.Refused(SealedFrameRefusal.SessionEnded);
            }

            SealedFrameOpenResult result = SealedFrameCodec.Open(_receiveKey, SessionId, _receiveDirection, _nextReceive, frame);
            if (result.Opened)
            {
                _nextReceive++;
            }
            else if (result.Refusal != SealedFrameRefusal.WrongSession)
            {
                // A frame for another session was never this session's to judge; anything else ends it.
                EndLocked();
            }

            return result;
        }
    }

    /// <summary>Ends the session and forgets its keys.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            EndLocked();
        }
    }

    private void EndLocked()
    {
        if (!_ended)
        {
            _ended = true;
            _keys.Dispose();
        }
    }
}
