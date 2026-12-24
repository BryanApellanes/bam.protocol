# Actor auth on the wire

This describes what a client sends and reads to call a Bam host as an authenticated actor, exactly
enough to write a client in any language. The C# code in `bam.protocol.aspnetcore` is the
implementation it describes. It does not describe the older native session
(`/bam/session/create`), and it does not cover encrypted bodies: under actor auth, bodies are
plaintext and TLS is the only confidentiality.

The known-answer vectors in [`vectors/`](https://github.com/BryanApellanes/bam.protocol/tree/bam_protocol/spec/vectors) go with this text. A client is correct
when it gives the recorded answer for every vector. Where the text and a vector disagree, the vector
is right and the text has a defect.

Defaults below are the host's defaults. A host can change the ones marked *(setting)*.

## The pieces

| Piece | What it is |
|---|---|
| Handle | The actor's name. A string the actor chooses at registration: an ASCII letter or digit, then up to 63 ASCII letters, digits, `.`, `_` or `-` (`^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`). Compared exactly, but a handle that differs from a registered one only by case can't be registered. |
| Actor key | One ECDSA key pair on P-256 (also called prime256v1 and secp256r1). The private half never leaves the client. |
| Key fingerprint | 64 lowercase hex characters naming a public key. See [Key fingerprint](#key-fingerprint). |
| Client token | A token the client signs with the actor key, good for at most 5 minutes. |
| Server token | A token the host signs, good for 45 minutes *(setting)*, bound to the actor key's fingerprint. |
| Request proof | Four headers that sign one request with the actor key. |

A call goes: register once, wait to be admitted, trade a client token for a server token, then send
each request with the server token and a fresh request proof.

## Encodings

- **Signatures** are ECDSA on P-256 over SHA-256 of the signed bytes. The signature is the ASN.1 DER
  `SEQUENCE { INTEGER r, INTEGER s }`, not the 64-byte `r‖s` form. WebCrypto and JOSE libraries
  produce and expect `r‖s`, so a client converts. `vectors/der-raw.json` has both forms of the same
  signatures. The host refuses `r‖s`.
- **Base64** is standard base64 with padding in headers and JSON bodies. Tokens alone use base64url
  without padding.
- **Text** that is signed is signed as its UTF-8 bytes.
- **Public keys** travel as PEM `SubjectPublicKeyInfo` (`-----BEGIN PUBLIC KEY-----`). Send the
  named-curve form with an uncompressed point, which is what openssl, WebCrypto and most libraries
  write. The host also accepts explicit curve parameters and compressed points.

## Key fingerprint

The fingerprint of an EC public key is the lowercase hex SHA-256 of its DER `SubjectPublicKeyInfo`
written with the named-curve OID and an uncompressed point. Every encoding of one key has that one
fingerprint. For a P-256 key the hashed bytes are the 26-byte prefix
`3059301306072a8648ce3d020106082a8648ce3d030107034200` followed by the 65-byte point
(`04`, X, Y).

    openssl ec -pubin -in key.pem -param_enc named_curve -conv_form uncompressed -outform DER | sha256sum

Vectors: `keys.json`.

## Registration

    POST /actor/register
    Content-Type: application/json

    { "KeySetHandle": "ada", "PublicRsaKeyPem": "", "PublicEccKeyPem": "-----BEGIN PUBLIC KEY-----\n…" }

- No authentication. All three properties must be present. `PublicRsaKeyPem` may be the empty
  string; an actor that only signs tokens and proofs needs no RSA key.
- `Content-Type: application/json` is required. See [Answers before the handler](#answers-before-the-handler).
- `200` with `{ "keySetHandle": "ada" }` when accepted.
- `400` with `{ "messages": ["Registration was not accepted."] }` when the registration is refused.
  The reason is not given: a taken handle (or one that differs from a taken handle only by case), a handle that doesn't match the handle pattern (see
  [The pieces](#the-pieces)), a key already registered under another handle, a revoked key and a malformed key
  all look the same. The pattern keeps handles ASCII, so a host can reserve a prefix with a character
  outside it (such as `owner:`) and no collation can fold another handle onto one.
- `429` with `Retry-After` and `{ "messages": ["Registration is not available right now; try again later."] }`
  when the host keeps key sets in a bounded store that is full. A full store answers this to every
  registration, so it says nothing about the handle or the key. `Retry-After` is the time until the
  earliest key set expires; retry after it.

Registering does not grant access. The host's operator admits a handle, optionally pinned to a key
fingerprint. Until then every later step answers `401`.

`/actor/challenge` and `/actor/confirm` prove possession of the RSA key. They are optional, grant
nothing by themselves, and are not described here.

## Tokens

A token is three base64url segments joined by `.`: header, payload, signature.

- The header is `{"alg":"ES256","typ":"JWT"}`. The host requires `alg` to be exactly `ES256` and refuses a token
  without it or with any other value (bam.protocol#315); it doesn't read `typ`. The key is P-256.
- The payload is a JSON object with these claims:

  | Claim | Type | Meaning |
  |---|---|---|
  | `sub` | string | The handle. |
  | `sid` | string | Any unique string. The C# client uses 32 hex characters. Not otherwise checked. |
  | `iss` | string | In a client token, any string. In a server token, the host's issuer (`bam` by default). |
  | `iat` | integer | Issued at, Unix seconds. |
  | `exp` | integer | Expires at, Unix seconds. |
  | `aud` | string | Client tokens: the audience the host requires. A single string, not an array. |
  | `kfp` | string | Server tokens: the fingerprint of the actor key the token is bound to. |

  `sub`, `sid`, `iss`, `iat` and `exp` are all required. `iat` and `exp` are JSON integers: a
  fraction or a string is refused.
- The signature is over the ASCII bytes of `header.payload` as sent, in DER, base64url without
  padding.

**The header says ES256 but the signature is DER.** A standard JOSE ES256 signature is `r‖s` and is
refused, so stock JWT libraries can neither make nor check these tokens.

The host verifies the signature over the bytes it received, so the layout of the JSON (spacing,
escaping, order) is the signer's choice.

Vectors: `tokens.json`, `csharp-produced.json`.

### Getting a server token

    POST /actor/token
    Content-Type: application/json

    { "ClientToken": "<client token>" }

The host accepts a client token when all of these hold:

1. `exp - iat` is at most 5 minutes *(setting)*.
2. Now is not after `exp`, and not before `iat`, each with 60 seconds of allowance *(setting)*.
3. `aud` equals the host's audience exactly. A host has an audience unless its operator opted out.
   The audience is something the operator tells you, usually the host's public origin.
4. `sub` names a registered handle that has not been revoked.
5. The signature verifies with that handle's registered EC key.
6. The handle, with that key, is admitted.

Answers:

- `200` with `{ "token": "<server token>", "expiresUtc": "2026-09-21T14:58:20.1234567+00:00", "keyFingerprint": "<64 hex>" }`.
- `401` with `{ "messages": ["Authentication failed."] }` when the client token is refused, for
  any of the six reasons. The reasons are not told apart.
- `Content-Type: application/json` is required. See [Answers before the handler](#answers-before-the-handler).

`expiresUtc` is an ISO 8601 time with a `+00:00` offset and from zero to seven fractional digits.
Seven digits is more than some date parsers take (Python's `datetime.fromisoformat` before 3.11
refuses them). The server token's own `exp` claim is the same instant in whole seconds and is
easier to read.

Renew before `expiresUtc`. A client token is single-purpose and short; make a new one for each
request to `/actor/token`.

A host in client-signed-only mode has no `/actor/token`. There the client token itself is the
bearer token on every request.

### Answers before the handler

`/actor/register` and `/actor/token` read their JSON body before any of the rules above run, and
that step has answers of its own:

| Status | Body | When |
|---|---|---|
| `400` | none | The body is not JSON, or a required property is missing. |
| `415` | none | The request has no `Content-Type`. |
| `401` | the text `Authentication failed.` | The `Content-Type` is not JSON and the request carries no valid token. A browser's `fetch` labels a string body `text/plain` unless told otherwise, so this is the answer a browser client gets when it forgets the header. It should be `415`, which is what a caller with a valid token gets; bam.protocol#113 tracks that. |

"None" is what a host outside the Development environment writes. A host run in Development, which
is what `dotnet run` usually gives, writes the exception as plain text in the body of the `400` and
the `415`. The statuses are the same.

So a client must not assume that the body of a `400`, `401` or `415` parses as JSON, and a `401`
from these two endpoints can mean a wrong `Content-Type`.

## Calling a protected endpoint

    Authorization: Bearer <server token>

The host accepts a server token when its `iss` is the host's issuer, it is within its times (the
same 60 seconds of allowance), its signature is the host's, and its `kfp` still equals the
fingerprint of the handle's registered key. After a key rotation or a revocation the token stops
working at once; get a new one.

A refused token answers `401` with the plain-text body `Authentication failed.`

## Request proof

An endpoint that changes things requires a request proof as well as the token. By default that is
every operation needing `Execute` access or more *(setting)*. A proof is four headers, and a fifth
for version 2:

| Header | Value |
|---|---|
| `X-Bam-Body-Signature` | Standard base64 of the DER signature over the canonical text. |
| `X-Bam-Body-Signature-Algorithm` | `SHA256WITHECDSA`. May be omitted. Compared without regard to case. |
| `X-Bam-Timestamp` | Unix seconds, digits only, written without leading zeros. |
| `X-Bam-Proof-Nonce` | 16 to 128 characters of `A-Z a-z 0-9 - _`, never used before with this key. |
| `X-Bam-Proof-Version` | `2` for a version 2 proof. Absent means version 1; `1` may also be sent. Any other value is refused. |

The canonical text is seven fields joined by a single line feed (`\n`), with no line feed at the
end:

    BAM-REQUEST-PROOF-1
    <METHOD, upper case>
    <path>
    <query>
    <timestamp>
    <nonce>
    <lowercase hex SHA-256 of the body bytes>

- **Path and query** come from the request target exactly as it is sent on the request line, split
  at the first `?`. The query keeps its `?`; with no `?` the query is empty. Nothing is decoded,
  re-encoded or normalised: `/a%20b`, `/a/../b` and `/a?` are signed as written.
- The target must start with `/` and hold no `#`.
- **The timestamp field** is the number in plain decimal. The host reads the header as a number
  and signs it written back that way, so a header with leading zeros does not match what was
  signed.
- **The body digest** is over the exact bytes sent. With no body it is the SHA-256 of nothing,
  `e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855`.
- **The timestamp** must be within 5 minutes of the host's clock, either way *(setting)*.
- **The nonce** is single-use for each actor key until its timestamp leaves that window. 16 random
  bytes as 32 hex characters is what the C# client sends.

**Sign what you send.** An HTTP library that rewrites the URL after you sign it (resolving dot
segments, re-encoding characters, dropping an empty query) breaks the proof. Build the target
string yourself, sign it, and send that string.

"As sent" means as the host receives it. A reverse proxy or gateway that rewrites the path between
the client and the host breaks the proof the same way.

A new proof is needed for every request, including a retry.

### Version 2: the proof names its host

A version 1 proof does not name the host it is for. Each host keeps its own record of used nonces,
so a version 1 proof captured at one host verifies at any other host that knows the same key, within
the time window. Version 2 (bam.protocol#112) closes that: its canonical text has the receiving
host's origin on the line after the version line, and the other six lines are version 1's, unchanged:

    BAM-REQUEST-PROOF-2
    <audience: the host's canonical origin>
    <METHOD, upper case>
    <path>
    <query>
    <timestamp>
    <nonce>
    <lowercase hex SHA-256 of the body bytes>

- **The audience** is the host's origin in one canonical form: scheme (`http` or `https`) and host
  in lower case, the port left out when it is the scheme's default, and nothing after the authority:
  `https://www.bamapps.net`, `https://localhost:8443`. No path, query, fragment or user information
  (not even an empty one, `https://@host`), no trailing dot on the host, and a port written without
  leading zeros.
- **The audience is ASCII.** An internationalised host is configured and signed in its `xn--` form
  (`https://xn--bcher-kva.example`, not `https://bücher.example`), and a host refuses the Unicode
  form at start-up. This keeps every client off IDNA altogether: IDNA 2003 (Python's built-in `idna`
  codec) and IDNA 2008 (.NET, browsers) map some characters differently, `ß` for one, and would sign
  different bytes. A client that builds the audience from a Unicode host address converts it first, as
  the C# client does with `Uri.IdnHost`.
- **An IP address** is written in its one standard spelling: IPv4 as four plain decimal numbers
  (`http://127.0.0.1:8080`), IPv6 in brackets, lower case and compressed as RFC 5952 describes
  (`http://[::1]:8080`), with no zone id. Any other spelling (`http://127.1`, `http://0x7f.0.0.1`,
  `http://[0:0:0:0:0:0:0:1]`) is refused rather than rewritten, so a client signing the text as written
  never disagrees with the host.
- The `audiences` and `refusedAudiences` lists in `request-proof-v2.json` pin these rules.
- **The host checks it against its own configured origin** *(setting: `RequestProofAudience`)*,
  never against the request's `Host` header, so a proof made for another host fails even when the
  same key is admitted at both. The client signs the origin its operator says the host has; by
  default the C# client uses the origin of the address it was built with.
- **A host reachable under several names** lists them all *(setting: `RequestProofAudiences`, used
  instead of `RequestProofAudience`, never with it)*. The origin built from the request's scheme and
  `Host` header then only picks one of the listed origins, and the proof is checked against that one.
  A request whose origin is not listed is refused before its signature is checked, so no nonce is
  spent and an unlisted origin can never be signed for. Behind a proxy, the original scheme and host
  must be forwarded. A list of one behaves like the single setting and ignores `Host`.
- **The version is signed**, so the header cannot be used to downgrade a proof: a version 2 proof
  sent without its header is checked as version 1 and fails, and so does a relabelled one.
- **Which versions a host accepts** is a setting *(`AcceptedProofVersions`; unset means 1)*. The
  rollover is: accept 1; accept 1 and 2 while clients move, during which the host logs a warning
  for each key still signing version 1 (at most once an hour per key); then accept only 2. A proof in
  a version the host does not accept is answered `401` with `Bam-Proof-Versions: <accepted, comma
  separated>`. That header is for diagnosis: a client changes its proof version by configuration,
  and never lowers it because a host's answer asked.

Until a host accepts only version 2, do not use one key at hosts that do not trust each other.

Answers when a proof is refused:

| Status | Meaning | What to do |
|---|---|---|
| `401` | The proof is not acceptable: missing or malformed header, timestamp outside the window, signature does not verify (including a version 2 proof made for another host), nonce already used. | Fix it. Check the clock first. |
| `401` with `Bam-Proof-Versions` | The proof's version is not one this host accepts. | Configure the client for a version the host lists. |
| `429` with `Retry-After` | This key has too many unexpired nonces recorded. | Wait, then send again with a new proof. |
| `503` with `Retry-After` | The host cannot check or record proofs right now. | Wait, then send again with a new proof. |

The body is a problem document (`application/problem+json`) whose `detail` says why.

Vectors: `canonical-request.json`, `signatures.json`, `request-proof.json`, `request-proof-v2.json`,
`csharp-produced.json`.

## Invoking an operation

    POST /invoke
    Authorization: Bearer <server token>
    Content-Type: application/json
    (the four proof headers, when the operation requires a proof)

    { "OperationIdentifier": "Sample.Greeter+Greet, Sample", "Arguments": { "name": "Ada" } }

- `OperationIdentifier` is `<type full name>+<method name>, <assembly name>`. Text after a second
  comma (a version, a culture) is ignored. The host serves only the types its operator registered.
- `Arguments` maps parameter names to JSON values. Names are matched without regard to case. It may
  be left out for an operation that takes none.
- The path `/invoke` is the default *(setting)*. The body may be up to 1 MiB *(setting)*.

Answers:

| Status | Meaning |
|---|---|
| `200` | The return value as JSON. Property names are as the C# type declares them, usually PascalCase. |
| `400` | The body is not an invocation, or an argument is missing or cannot be converted. |
| `401` | The token was refused, or the proof was refused. |
| `403` | The actor's access is too low for the operation, or the operation is anonymous, which `/invoke` does not serve. |
| `413` | The body is too large. |
| `429`, `503` | See [Request proof](#request-proof). |
| `461` | The operation is not available: not registered, or not a public method. |
| `500` | The operation threw. The body does not say why. |

Errors other than the `401` for a refused token are problem documents.

## JSON bodies

This section is about `/actor/register` and `/actor/token`. `/invoke` reads and writes its JSON
with a different serializer and is described above.

- The host matches request property names without regard to case, and every listed property must be
  present.
- The host writes response property names in camelCase by default. A host can change its JSON
  settings, so a client reads response names without regard to case.

Vectors: `messages.json`.

## What a client must get right

1. Convert signatures between `r‖s` and DER, in both directions.
2. Sign the request target it actually sends.
3. Use a new nonce and a current timestamp for every request.
4. Keep the clock within the window; a `401` on every proof is usually the clock.
5. Renew the server token before it expires, and after any `401`.
6. Keep the private key where other code cannot read it.
