# Sealed frames

**Status: settled; no host implements this yet.** It is written first so the C# host, bam.js and bam.py
are built to one text. bam.protocol#116 tracks the C# side; its open points were settled on
2026-12-20 (bam.protocol#116, issuecomment-7901615824). It builds on bam.encryption#38 (the cipher, key
derivation and key agreement) and bam.protocol#112 (`BAM-REQUEST-PROOF-2`, a request proof that names
its host), both merged. Where this text leans on either, it says so.

[Actor auth](actor-auth.md) proves who sent a request and that it was not changed. It does not hide
the request or the answer; TLS does that, between the client and whatever ends the TLS connection.
Sealed frames hide and protect both, between the client and the host itself, whatever sits between
them.

A client that speaks sealed frames first speaks actor auth: it is registered, admitted, and holds a
server token.

The known-answer vectors are in [`vectors/`](https://github.com/BryanApellanes/bam.protocol/tree/bam_protocol/spec/vectors):
`sealed-session.json` and `sealed-frames.json`.

## The pieces

| Piece | What it is |
|---|---|
| Host key | The host's token-signing key. It also signs each session's transcript, through the same signer. A client pins it. |
| Session | Two fresh P-256 keys, one from each side, and what is derived from them. It belongs to one actor. |
| Transcript | The text both sides build that says what the session is: who, where, which keys, until when. |
| Frame keys | Two AES-256 keys derived from the session, one for each direction. |
| Frame | One sealed message: a sequence number and a ciphertext. |

## Encodings

As in [actor auth](actor-auth.md#encodings): base64url has no padding, hex is lower case, and an
ECDSA signature is ASN.1 DER.

A public key on this wire is base64url of its **named-curve, uncompressed SubjectPublicKeyInfo**: 91
bytes, the prefix `3059301306072a8648ce3d020106082a8648ce3d030107034200` and then the 65-byte point.
A receiver refuses any other encoding here, and a point that is not on P-256. (The host's own key is
published the same way.)

## 1. Learn and pin the host key

```
GET /actor/server-key
```

No authentication.

```json
{
  "current": { "publicKey": "<base64url SPKI>", "fingerprint": "<64 hex>" },
  "next":    { "publicKey": "<base64url SPKI>", "fingerprint": "<64 hex>" }
}
```

- `fingerprint` is the [key fingerprint](actor-auth.md#key-fingerprint) of `publicKey`. A client
  computes it and does not trust the field.
- `next` is present only while the host is about to change keys. The host signs tokens and
  transcripts with `current` only, never with `next`; once `next` has been published for a while it
  becomes `current`.
- **One exception: unbind receipts** (`BAM-KEYBIND-RECEIPT-1`, bam.protocol#338). They are neither
  tokens nor transcripts. Before `next` becomes `current`, a publisher re-issues a receipt for every
  unbind it stores, its own and copied ones, signed with `next`, so receipts outlive the key change.
  A reader that can't verify a receipt still honours its unbind, with a warning: a receipt can only
  take access away.
- The host key is the token-signing key, not a key of its own for sessions. Tokens and transcripts
  are signed through one signer that holds the private key; session code asks it to sign and never
  holds the key. Changing the host key ends every open session, and a client that pins re-pins.
- **Pinning.** This answer is only as trustworthy as the connection it came over. A client that
  wants more than TLS gives it is configured with the fingerprint by its operator, out of band, and
  refuses a session signed by any other key. A client adds a `next` fingerprint to its pins only when
  its operator gives it, the same way as the first pin. (`/actor/server-key` is not sealed, so what it
  publishes adds nothing a client should pin.)
- A client with no pin accepts `current` and `next` as published. It is then protected against
  someone who can read the traffic, and not against someone who can stand in for the host.

## 2. Open a session

```
POST /actor/session
Authorization: Bearer <server token>
Content-Type: application/json
<request proof headers>

{ "clientPublicKey": "<base64url SPKI>" }
```

- `clientPublicKey` is a P-256 key pair the client made for this session and uses for nothing
  else.
- The request carries a bearer token and a request proof like any protected request. The proof is
  a `BAM-REQUEST-PROOF-2` proof whose audience is the host's canonical origin (bam.protocol#112). A
  host does not accept a `BAM-REQUEST-PROOF-1` proof here, even while it still accepts one
  elsewhere.
- The host does no key agreement and no signing until the bearer token, the proof and the proof's
  nonce have all passed. Opens are rate-limited per actor, like any protected request (`429`).

```json
{
  "sessionId": "<32 hex>",
  "serverPublicKey": "<base64url SPKI>",
  "expires": 1790003600,
  "signature": "<base64url DER>"
}
```

- `sessionId` is 32 lower-case hex characters the host chose at random.
- `serverPublicKey` is a P-256 key pair the host made for this session and uses for nothing else.
- `expires` is Unix seconds. The host refuses frames after it. It is at most the bearer token's own
  expiry and at most the host's session lifetime after the open, whichever comes first. The
  session lifetime is 30 minutes unless the host is configured otherwise. A session has no idle
  timeout.
- `signature` is the host key's signature over the transcript.
- Refusals are those of any protected endpoint (`401`, `403`, `429`, `503`), and `400` when
  `clientPublicKey` is missing or is not a P-256 key in the encoding above. A host whose session store
  is full answers `503` with `Retry-After` (see "The session store").

## 3. The transcript

Both sides build the same text. It is UTF-8, seven lines joined by `\n`, with no trailing newline:

```
BAM-SESSION-TRANSCRIPT-1
<audience>
<actor key fingerprint>
<sessionId>
<clientPublicKey>
<serverPublicKey>
<expires>
```

- `audience` is the host's canonical origin, the same value a `BAM-REQUEST-PROOF-2` proof names
  (bam.protocol#112): `scheme://host[:port]`, scheme and host in lower case, the port left out when
  it is the scheme's default, no path and no trailing slash (`https://www.bamapps.net`). The client
  uses the value it was configured with, not anything the host sent. The host uses its own
  configuration, never the `Host` header.
- `actor key fingerprint` is the fingerprint of the actor's registered key, the `kfp` claim of the
  server token.
- `clientPublicKey` and `serverPublicKey` are the base64url texts exactly as they went over the
  wire.
- `expires` is the number in plain decimal.

The client verifies `signature` over these bytes with the host key (ECDSA P-256 with SHA-256, as
for tokens) before it derives anything. If it does not verify with a pinned key (or, with no pins,
with `current` or `next`), the client stops and does not use the session.

The first line keeps this signature apart from every other thing the host key signs. A token's
signed text is base64url with a dot in it and can never begin with this line.

## 4. Frame keys

```
shared  = the X coordinate of ECDH(own private key, peer public key), as exactly 32 bytes, big-endian
salt    = SHA-256(transcript)
key c2s = HKDF-SHA256(ikm = shared, salt = salt, info = "BAM-SEALED-FRAME-1 client-to-server", length = 32)
key s2c = HKDF-SHA256(ikm = shared, salt = salt, info = "BAM-SEALED-FRAME-1 server-to-client", length = 32)
```

- `shared` keeps its leading zero bytes. A library that returns the secret as a number, or trims
  it, gives the wrong keys about once in 256 sessions. One of the vectors has a leading zero.
- The `info` texts are ASCII, with one space, and no terminator.
- The client seals with `key c2s` and opens with `key s2c`. The host does the reverse.
- Both sides discard `shared` and their session private key once the two keys exist.

## 5. A frame

A frame is sealed with AES-256-GCM.

```
nonce = direction (4 bytes) ‖ sequence (8 bytes, big-endian)
        direction is 00 00 00 01 from the client, 00 00 00 02 from the host
aad   = UTF-8 of six lines joined by "\n", no trailing newline:
          BAM-SEALED-FRAME-1
          <sessionId>
          <c2s or s2c>
          <sequence in decimal>
          <content type>
          <last or more>
sealed = AES-256-GCM(key, nonce, plaintext, aad)   ciphertext with its 16-byte tag appended
```

- `sequence` starts at 0 for each direction and goes up by one for each frame. The two directions
  count separately.
- `content type` is the media type of the plaintext, as it would have been in `Content-Type`, in
  lower case with no parameters (`application/json`). It may be empty. It holds no control character,
  so it is always one line.
- The last line is `last` on the final frame of a message and `more` on every other frame.
- A sender sends at most 2^20 frames in one direction in one session. To send more, open a new
  session.

On the wire a frame is JSON:

```json
{ "sessionId": "<32 hex>", "sequence": 0, "contentType": "application/json", "last": true, "ciphertext": "<base64url>" }
```

- `last` is `true` on the final frame of a message. A single request or a single answer is one
  frame with `last: true`. A streamed answer is several frames, and only the final one says `true`.
- `last` is protected by the associated data's last line, so a stream cut short can't be passed off
  as complete, and a final frame can't be passed off as one that isn't. It has a line of its own so
  that no content type can stand in for it.
- A request is always one frame: a frame from the client has `last: true`.

## 6. Sending a sealed request

```
POST /invoke
Authorization: Bearer <server token>
Content-Type: application/bam-sealed+json
<request proof headers>

{ "sessionId": "…", "sequence": 3, "contentType": "application/json", "last": true, "ciphertext": "…" }
```

- The plaintext is the body the request would have carried unsealed.
- The request proof is a `BAM-REQUEST-PROOF-2` proof whose audience is the host's canonical origin,
  even while the host still accepts `BAM-REQUEST-PROOF-1` elsewhere. Its body digest covers the sealed
  body, the bytes actually sent. That body names `sessionId`, so
  the proof binds the session without a field of its own.
- The session must belong to the actor the token names: the host checks that the token's actor key
  fingerprint (`kfp`) is the session's. A frame for another actor's session is refused, the same way
  as a frame for a session id the host doesn't know.
- Once the host has opened a request's frame, every answer to that request is sealed, whatever
  its status, unless the session ends first (see "A session that ends mid-answer"): the next `s2c` frame or frames of the session, as one frame with
  `Content-Type: application/bam-sealed+json`, or, for a stream, `text/event-stream` with one frame
  per event in its `data:` line. An error is a sealed problem document
  (`application/problem+json`), not an unsealed one.
- Apart from that, only a request refused before its frame opened gets an unsealed answer: a refusal
  of actor auth (`401`, `403`, `429`, `503`) or a refused frame (`401`, section 7). An unsealed `401`
  never shows that a request wasn't acted on: it may be the end of a session whose request was opened.
- **One request at a time.** A session carries one request and its answer before the next request.
  The client's session itself refuses to seal a request until the previous answer's `last` frame has
  opened, and the host refuses a frame that arrives before it has sent that frame (section 7). So,
  for a client that keeps this rule, the `s2c` frames after request `n` are request `n`'s answer, and
  an answer can't be passed off as another request's. The host's check alone doesn't bind them: an
  in-path party can hold back a request until the host has answered the one before it.
- **A session that ends mid-answer.** The session can end after the host opened a request's frame and
  before it sealed the answer's `last` frame: another frame arrived, the session reached `expires`,
  the host changed its key, evicted the session or restarted. The host can seal nothing more. A single
  answer becomes an unsealed `401`; a stream stops without a `last` frame. The request may have been
  acted on, so the client treats it as a request whose answer was lost in transit and opens a new
  session before anything else.
- **Expiry.** The host opens and seals no frame after `expires`. An answer still being sent then ends
  as above.
- The status line and headers are not sealed and not protected. A host that seals answers puts
  nothing in a header that the sealed body should hide, and a client takes nothing from them but
  whether there is a body to open.

## 7. What a receiver refuses

A receiver opens a frame only if all of these hold, and checks them in this order:

1. The session exists, belongs to this actor, and has not expired.
2. `sequence` is exactly the next one expected for that direction, and below 2^20. Not lower, not
   higher.
3. `contentType` holds no control character, and the tag verifies, with the associated data built
   from the frame's own fields.
4. On the host, the frame says `last: true` (a request is one frame), and the host has sent the
   `last` frame of the previous request's answer (one request at a time, section 6).

- Nothing is decrypted, parsed or acted on before the tag verifies.
- When 2, 3 or 4 fails, the receiver ends the session: it forgets the keys and refuses every later
  frame for that session id. The client opens a new session.
- The host answers a refused frame with `401` and a problem document, and does not say which
  check failed.
- Every frame arrives inside a request that already passed actor auth, so only the actor, or
  someone who can alter the actor's traffic, can send a frame that fails. Ending the session then
  costs the client one round trip to open another.
- Checking the sequence number, opening the frame and advancing the sequence are one step for each
  session and direction. When two requests on one session arrive together with the same sequence
  number, exactly one is opened and the session ends; the opened one's answer is lost as in "A
  session that ends mid-answer" (section 6).
- The host checks `expires` against its own clock and enforces it. A client's check 1 allows for the
  same clock skew it allows in actor auth, and otherwise leaves expiry to the host.

## The session store

The host keeps its open sessions in one store per host process.

- **What it holds:** for each session, its id, its actor (the token's `sub` and key fingerprint), the
  two frame keys, the next sequence number in each direction, the frame counts and `expires`. It
  never holds either session private key.
- **Never at rest.** Frame keys are never written to disk or to a shared or distributed cache, by
  any store. A store that did would give up forward secrecy.
- **Scope.** Sessions don't survive a restart and don't move between processes. A frame for a
  session the host doesn't know is refused with `401` like any other refused frame, and the client
  opens a new session. A host that runs several processes behind one origin needs sticky routing.
- **Expiry.** Expired sessions are swept and their keys forgotten.
- **Per actor:** at most 8 open sessions unless the host is configured otherwise. Opening one more
  ends that actor's oldest session.
- **Per host:** at most 10,000 sessions unless the host is configured otherwise. When the store is
  full, expired sessions are swept first; if it is still full, the open is refused with `503` and
  `Retry-After`. The host never ends one actor's live session to make room for another actor's.

## What a client must get right

- Verify the transcript signature before deriving keys, with a pinned key when it has one.
- Build the transcript from its own configured audience, not from anything the host sent.
- Keep `shared` at 32 bytes.
- Never reuse a sequence number in a direction, including after a failed send. A request that
  failed in transit has used its number; if the client cannot know whether the host saw it, it
  opens a new session.
- Never use a session key pair twice.
- Treat a failed tag as the end of the session, not as a retry.
- Refuse an answer whose final frame does not say `last`.
- After sending a sealed request, accept a result only from a body that opens as the session's next
  `s2c` frame or frames and ends with `last`. Any other answer, whatever its status or
  `Content-Type` (a `200 application/json` included), is a failure, never data: end the session and
  open a new one. Take the outcome from the sealed content type and plaintext, never from the
  status line.
- Keep one request in flight per session, enforced by the session object itself, not left to its
  callers: it refuses (fails or queues) a request while the previous answer's `last` frame hasn't
  opened. This is what binds each answer to its request. A client that sends in parallel (several
  `fetch` calls, several threads) opens a separate session for each concurrent stream.
- When an answer is cut short (an unsealed `401`, or a stream with no `last` frame), treat the
  request as possibly acted on, and open a new session.
- Open a new session when a frame is refused with `401`: the session may have expired, been ended,
  or been lost to a host restart.

## What this does not do

- It does not hide the path, the query, the status or the headers.
- It does not hide who is talking: the bearer token names the actor.
- It does not protect a client with no pinned key from someone who can stand in for the host.
- Forward secrecy holds once both sides have discarded their session private keys. A host that
  keeps session keys or frame keys on disk, or in a shared cache, gives it up; no session store may.
- It does not carry a session across host processes. A replicated host needs sticky routing.
