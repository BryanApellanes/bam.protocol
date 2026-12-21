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
/// the keys are forgotten and every later frame is refused. It carries one request at a time (section 6), at both ends:
/// the client end seals a request (always one frame, <c>last</c>) only after the previous answer's last frame has
/// opened, and refuses, and ends the session on, an answer frame when no request is outstanding; the host end seals
/// answer frames only while a request is outstanding, and refuses, and ends the session on, a request that arrives
/// before it has sealed the previous answer's last frame. Safe to use from several threads.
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
    private readonly SealedChannelRole _role;
    private bool _ended;

    // Between a request and its answer's last frame: on the client, from sealing the request; on the host, from opening it.
    private bool _answerPending;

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
        _role = role;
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
    /// <exception cref="InvalidOperationException">The session has ended or has sent its last allowed frame; on the
    /// client end, the previous request's answer hasn't ended yet (one request at a time; open another session to send in
    /// parallel); on the host end, no request is waiting for an answer.</exception>
    /// <exception cref="ArgumentException">On the client end, <paramref name="last"/> is false: a request is one frame.</exception>
    public SealedFrame Seal(string contentType, bool last, ReadOnlySpan<byte> plaintext)
    {
        lock (_lock)
        {
            if (_ended)
            {
                throw new InvalidOperationException("The sealed session has ended; open a new one.");
            }

            if (_role == SealedChannelRole.Client)
            {
                if (!last)
                {
                    throw new ArgumentException("A request is one frame, so it is always the last of its message.", nameof(last));
                }

                if (_answerPending)
                {
                    throw new InvalidOperationException("The previous request's answer hasn't ended (or was lost in transit); a session carries one request at a time. Open another session.");
                }
            }
            else if (!_answerPending)
            {
                throw new InvalidOperationException("No request is waiting for an answer on this session.");
            }

            if (_nextSend >= SealedFrameCodec.FrameLimit)
            {
                EndLocked();
                throw new InvalidOperationException("The sealed session has sent its last allowed frame; open a new one.");
            }

            // The number is spent only once the codec has sealed the frame: a content type it refuses throws before
            // anything is sent, so the next frame still carries the number the other end expects.
            SealedFrame frame = SealedFrameCodec.Seal(_sendKey, SessionId, _sendDirection, _nextSend, contentType, last, plaintext);
            _nextSend++;
            if (_role == SealedChannelRole.Client)
            {
                _answerPending = true;
            }
            else if (last)
            {
                _answerPending = false;
            }

            return frame;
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
            if (result.Opened && _role == SealedChannelRole.Server && _answerPending)
            {
                // A second request before this end sealed the first one's answer: refused after its tag, as section 7
                // check 4 orders it, and the session ends.
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(result.Plaintext);
                EndLocked();
                return SealedFrameOpenResult.Refused(SealedFrameRefusal.AnswerPending);
            }

            if (result.Opened && _role == SealedChannelRole.Client && !_answerPending)
            {
                // An answer frame with no request outstanding: it can't be bound to a request, so it is refused and the
                // session ends.
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(result.Plaintext);
                EndLocked();
                return SealedFrameOpenResult.Refused(SealedFrameRefusal.NoRequestPending);
            }

            if (result.Opened)
            {
                _nextReceive++;
                if (_role == SealedChannelRole.Server)
                {
                    _answerPending = true;
                }
                else if (result.Last)
                {
                    _answerPending = false;
                }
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
