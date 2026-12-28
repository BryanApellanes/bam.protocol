# Actor-auth vectors

Known-answer vectors for [the actor-auth wire](../actor-auth.md). Every implementation reads the
same files: the C# one in `bam.protocol.aspnetcore.tests/WireVectorsShould.cs`, and each client
library in its own tests.

| File | What it pins |
|---|---|
| `keys.json` | Three test keys, and one public key made by openssl, each in three encodings with its one fingerprint. |
| `canonical-request.json` | The text a request proof signs, for a set of methods, targets and bodies. Targets and nonces that are refused. |
| `signatures.json` | Signatures that verify and signatures that must not. |
| `der-raw.json` | The same signatures as DER and as raw `r‖s`. |
| `tokens.json` | Tokens for fixed claims, tokens whose signature must be refused, and signed tokens the host cannot read. |
| `request-proof.json` | Whole requests, with the verdict a host with default settings gives. Replays. |
| `request-proof-v2.json` | Version 2 proofs (bam.protocol#112) judged by a host accepting versions 1 and 2, including a proof made for another host and downgrade attempts. |
| `messages.json` | JSON request and response bodies, including the time format a real host writes. |
| `csharp-produced.json` | Signatures, tokens and proofs written by the C# implementation. |
| `account-key-chain.json` | The [account key chain](../account-key-chain.md) (bam.protocol#103): a ten-entry dev chain (genesis carries `level:dev`, bam.protocol#235; verify it and its refused chains expecting `dev`) with each payload, envelope and hash (every `genesis` and `add-device` carries both listed keys' consent, bam.protocol#374, and the `consent` section gives each one's `BAM-ACCOUNT-JOIN-1` payload), the state it folds to, chains a verifier refuses with their code and seq, and malformed payloads and envelopes. Read by `bam.protocol.tests/Tests/Unit/Accounts/AccountKeyChainVectorsShould.cs`. For this file the generator is a second encoder and signer, not a second verifier: the bytes, hashes and state come from it independently, but each refused chain's code and seq are stated by hand. |
| `content-signature.json` | [Content signatures](../content-signature.md) (bam.protocol#122): a device certificate and a process certificate for device b of `account-key-chain.json`, signed text, image and empty content, contents and envelopes refused with their code, malformed payloads and envelopes, the inline text form (signed, not signed, refused), and process certificates the certificate rules refuse (socialkeyinfrastructure.io#77). Read by `bam.protocol.tests/Tests/Unit/ContentSignatures/ContentSignatureVectorsShould.cs`. The generator writes its own X.509 DER, so the certificates don't come from .NET either. |
| `key-history.json` | [Key history](../key-history.md) documents (bam.protocol#124) over heads 0, 1, 7, 8 and 9 of the `account-key-chain.json` chain (genesis, a rotation, a retired key, a `mark-compromised` that narrows it, a compromised key), documents a dev reader refuses with their `AccountChainLookupRefusal` code (invalid UTF-8 as `documentBase64`), and a forked document a reader that verified heads 7 to 9 refuses as `Rewound`. Read by `bam.protocol.tests/Tests/Unit/Accounts/KeyHistoryVectorsShould.cs`. The generator projects the key lines itself; each refused document's code is stated by hand. |
| `sealed-session.json` | Sealed frames ([`../sealed-frames.md`](../sealed-frames.md), bam.protocol#116): session transcripts, their signatures, the shared secret and the two frame keys. Sessions a client must refuse. |
| `sealed-frames.json` | Sealed frames: frames in both directions with their nonce, associated data and ciphertext. Frames a receiver must refuse. |
| `service-description.json` | `bam-service-description/1` documents (bam.protocol#240) for the fixture service below: what a host serves, what `bam gen` builds from an assembly, an older build, and descriptions a client refuses. See [Service descriptions and client statements](#service-descriptions-and-client-statements). |
| `client-statement.json` | `BAM-CLIENT-STATEMENT-1` (bam.protocol#237): the signed statement over a served body, statements a client refuses with the check that refuses them, and sequences for the remembered-time rule. |

## Service descriptions and client statements

`service-description.json` and `client-statement.json` pin the wire of the generated-service-clients
design (threeheadz-tracker#63, revision 5) **before** the C# implementation, so bam.js#35 and bam.py#7
can be built against them. No C# test reads them yet: bam.protocol#240 and bam.protocol#237 add those
tests, and change these files in the same pull request if the C# output differs. `tools/clients.py`
writes both and asserts every expected outcome against its own reading of the six client checks.

The design asks for statement vectors in a `client-statement/` folder. They are flat files here,
like every other vector, because the GitGuardian check above accepts only plain file names.

The fixture service, in C# (the methods `/invoke` refuses to everyone, `Internal` with no
`[RequiredAccess]` and `Hello` with `[AnonymousAccess]`, are left out of every description):

```csharp
namespace Bam.Sample; // assembly Bam.Sample; members are public properties, written short

public enum OrderStatus { Pending, Shipped, Cancelled }
[Flags] public enum OrderFlags { None = 0, Gift = 1, Express = 2 }
public readonly struct OrderId { public string Value { get; } }   // a typed id: described as string
public sealed class Address { string Line1; string? Line2; string City; string PostalCode; }
public sealed class OrderLine { string Sku; int Quantity; decimal UnitPrice; }
public sealed class Order
{
    OrderId Id; long Number; UInt128 LedgerKey; OrderStatus Status; OrderFlags Flags; Address ShipTo; Address? BillTo;
    List<OrderLine> Lines; DateTimeOffset PlacedAt; DateTimeOffset? ShippedAt;
    Dictionary<string, string> Tags; string? Note;
}

public class SampleService
{
    [RequiredAccess(BamAccess.Read)] public string Echo(string message);
    [RequiredAccess(BamAccess.Read)] public Order? GetOrder(long number);
    [RequiredAccess(BamAccess.Read)] public List<Order> ListOrders(OrderStatus? status, int limit);
    [RequiredAccess(BamAccess.Execute)] public void MarkShipped(long number);
    [RequiredAccess(BamAccess.Execute)] public Order PlaceOrder(Address shipTo, List<OrderLine> lines, OrderFlags flags, string? note);
    [RequiredAccess(BamAccess.Write), RequireRequestProof] public void CancelOrder(long number);
    public void Internal();
    [AnonymousAccess] public string Hello();
}
```

What each part pins, by design section:

| Vector | Design section |
|---|---|
| `service-description.json` `documents` `served` | New Types (`ServiceDescription`, `OperationDescription`, `ParameterDescription` / `TypeReference` / `TypeDescription`); Where the builder lives (`access`, `proof`, `proofRequiredAtOrAbove`); Who sees the list (an Execute-level list leaves out `CancelOrder`); Data types (`bam-wire/1` names and kinds) |
| `documents` `fromAssembly` | Where the builder lives: `proof` is `required` only from `[RequireRequestProof]`, else `unspecified`; no `proofRequiredAtOrAbove` |
| `documents` `servedSpaced` | Signing, check 4: the hash is over the bytes received, so other bytes for the same object carry their own statement |
| `refused` (kind, format, wire format, operation id, identifier) | Peers (`peer` refused); Deferred to the stories (bam.js#35 and bam.py#7: unknown format, a description whose `name` isn't the service asked for (reason `name`), an operation id naming another service or method; bam.js only: `then`, `constructor`; bam.js and bam.py: `__proto__`). `languages` lists the languages that must refuse the document; another may still refuse it under its own identifier rule |
| `client-statement.json` `accepted`, first case | Signing: the eight lines, the header, ECDSA P-256 with SHA-256 in DER, the body and description hashes |
| `accepted` source file, `all`, expected list, five minutes ahead, round trip, `next` | Signing: `language`, `list` and check 3, check 5, check 4 over `servedSpaced`, Keys and pins (a planned key change) |
| `refused` | Signing, What a client checks: each of checks 1 to 5 failing alone; a tampered description (check 4); a wrong statement version; bad signatures (check 1); a missing statement (bam.js#35 and bam.py#7); malformed headers and statements, padding included |
| `sequences` | Signing, check 6 and "What rule 6 covers": a time too far ahead not remembered; an older statement with the same body; an older one with another body; the newest time kept; the same body again raising the time; no maximum age; signed at remembered even ahead of the clock; a replay one second older; an equal time, and the later body kept; a return to an older body; a source file (`js`) judged by body hash; a refused replay sent twice; a change of list, compared within one audience, service and language and not changed by a refusal, and a return to an earlier list (bam.protocol#237); times kept per list, language, service and audience; statements refused for their signature or body hash not remembered |

**Pinned by these vectors; design silent.** Each of these is a choice the design doesn't make. The
C# stories either keep it or change these files:

- **Member names and nesting.** camelCase, as the design's own text writes `kind`, `transports`,
  `access`, `proof` and `proofRequiredAtOrAbove`. A type reference is
  `{"kind", "type", "nullable"}`; an array has `element` and a map has `value` in place of `type`.
  `nullable` is always present. An object type has `members` (each `{"name", "type"}`, with the
  `bam-wire/1` member name); an enum or flags type has `values`, its member names.
- **Enum and flags values.** The design's Data types table settles the wire: an `enum` value is its
  name as declared, and a `[Flags]` value is an array of names. So a description carries names only,
  never numbers (design silent from here on):
  - an `enum`'s `values` are its names in declaration order, a zero-valued name included;
  - a `[Flags]` enum's `values` are its single-bit names in declaration order. The zero value is the
    empty array `[]` and is not listed (`OrderFlags.None` above). A combined value goes on the wire as
    the array of its single-bit names in declaration order (`["Gift","Express"]`);
  - the builder refuses a `[Flags]` enum that declares a combined member (`ReadWrite = Read | Write`)
    or a value with a bit no declared single-bit member names, and names the member. A name could
    otherwise stand for two bits, which an emitter numbering names itself would get wrong;
  - an emitter that writes a C# enum numbers a flags enum's names 1, 2, 4, … in order, and any enum's
    numbers never reach the wire, because `WireFormat` writes names.
- **Primitive names**: `string`, `bool`, `char`, `byte`, `sbyte`, `short`, `ushort`, `int`, `uint`,
  `long`, `ulong`, `int128`, `uint128`, `float`, `double`, `decimal`, `dateTime`, `dateTimeOffset`,
  `dateOnly`, `timeOnly`, `guid`, `uri`, `timeSpan`, `bytes`. A typed id is described as its primitive.
  `uint128` is its own name, so a client knows the range to check.
- **Large numbers are text on the wire, never JSON numbers** (the design's Data types table):
  - `long`, `ulong`, `int128` and `uint128` values are a JSON string of decimal digits, as .NET's
    invariant `ToString()` writes them: an optional `-` for the signed types, no `+`, no leading zeros
    (`"0"` for zero), no exponent, no spaces. bam.js reads them as `bigint`, bam.py as `int`;
  - `decimal` values are a JSON string, `decimal.ToString("G", CultureInfo.InvariantCulture)`: an
    optional `-`, digits, `.` as the separator, no exponent, and the scale kept (`"12.50"` stays
    `"12.50"`). bam.js keeps the string, bam.py reads `decimal.Decimal`;
  - a host refuses a JSON number for a 64-bit member under `bam-wire/1` with 400 naming the member
    (design). Treating the 128-bit types and `decimal` the same way is pinned here.

  Value vectors for these come from the real handler in the `bam-wire/1` story, not from this file.
- **Type names** are the CLR simple name. The builder refuses two described types with one simple name and
  names both, so one shape never silently replaces another. `types` is sorted by name and `operations`
  by method name, both ordinal (by UTF-16 code unit), never by culture.
- **`returns`** is `null` for `void` and `Task`; `Task<T>` is described as `T`.
- **`transports`** is `["http"]` for `kind: "web"`.
- **Member order** follows the design's New Types row (`name`, `kind`, `transports`, `operations`,
  `types`, `format`, `wireFormat`, then `proofRequiredAtOrAbove` from a host). Inside an operation
  the vectors write `name`, `operationIdentifier`, `access`, `proof`, `parameters`, `returns`, which
  differs from the design's row. Readers must not depend on order.
- **No canonical form.** The statement signs the hash of the bytes served, so a description is
  never canonicalized: a client hashes the bytes it received and must not re-serialize them. The
  vectors serve compact JSON (Newtonsoft's `Formatting.None`), UTF-8 with no byte-order mark, and
  `servedSpaced` is the same object as other bytes (indented, reordered, a `\u` escape). A client
  that parses and re-serializes before hashing refuses its good statement.
- **Statement encodings**: base64url without padding (as everywhere on this wire); the header splits
  at its one `.`, and a padded header is refused; the signature is verified over the decoded
  statement bytes before they are parsed. Signatures are not normalized: a high S is accepted (the
  case "a list named all" has one, and the generator asserts it stays so), unlike the account key chain, which requires a low S.
- **Statement parsing**: exactly eight lines, no `\r`, no trailing newline; `signed at` has no
  leading zero; any other first line is refused as a wrong version.
- **Where the verifying key comes from.** A client gets the public key for a pinned fingerprint
  from `GET /actor/server-key` ([sealed-frames](../sealed-frames.md) §1): `publicKey` is base64url of
  the named-curve, uncompressed SubjectPublicKeyInfo, and its fingerprint is the lower-case hex
  SHA-256 of that SPKI. The client computes the fingerprint of the fetched key and checks it against
  its pins before it verifies a statement, and never trusts the published `fingerprint` field. The
  design reuses the endpoint but doesn't say the client fetches from it. No new vector: each key in
  `client-statement.json` gives `spkiBase64url` (the `publicKey` form) with its `fingerprint`, and
  `keys.json` pins the fingerprint rule across encodings.
- **Limits**: "no more than five minutes ahead" is inclusive (`now + 300` is accepted); check 6's
  "not older than" accepts an equal time, even for another body. **A statement has no maximum
  age**: check 5 limits only how far ahead it is (the design: "This version doesn't do that"), so a
  statement signed a day ago is accepted. Check 6 has no tolerance: one second older is older.
- **The remembered time is the newest accepted**, kept per audience, service, language and list.
  Accepting an older statement with the same body doesn't lower it, and a refused statement, for
  any reason, is never remembered. This settles the design's "unless the body hash is the one it
  accepted" (design silent on both readings):
  - the same-body exception compares only with the body of the **newest** accepted statement, never
    with any body accepted before it (after A then a newer B, a replay of A is refused);
  - after an equal time with another body, the later accepted body is the one remembered;
  - going back to a list already seen uses the time kept for that list; a change of list forgets
    nothing;
  - accepting the same body at a newer time raises the remembered time;
  - check 6 applies to every language and compares body hashes, never description hashes;
  - the remembered time is the accepted statement's `signed at`, never the client's clock or the
    smaller of the two.
- **A change of list** is accepted and reported, never refused (bam.protocol#237: an access level
  can really change). An accepted step's `listChange` names the list last accepted for the same
  audience, service and language and the new one when they differ, else `null`; check 6 starts fresh
  for a list the client hasn't seen. The design itself is silent; "last accepted" as the comparison
  is pinned here.
- **For `json`, a description hash that differs from the body hash is refused.** The design says the
  two are the same, but lists no check for it.
- **Which languages refuse a description.** `languages` on a refused description includes `cs` for
  the wrong name, wrong operation id, kind and format cases: the design asks those checks of bam.js
  and bam.py, and these vectors ask the C# emitter for the same. The reserved names leave `cs` out:
  `then` and `constructor` are `js`, and `__proto__` is `js` and `py` (bam.py refuses any
  leading underscore). A language not listed may still refuse under its own identifier rule.
- **`list` values** are `BamAccess` names (`Read`, `Execute`, `Write`) or `all`. The owner's answer
  on who sees the list doesn't change the format.
- **`reason` labels** (`signature`, `audience`, `list`, `body-hash`, `future`, `older`, `version`,
  `malformed`, …) name the check for these vectors. They are not wire values or error codes.

The keys in `client-statement.json` are test keys made the same way as those in `keys.json`, from
labels of their own (`client-statement host`, `client-statement host next`,
`client-statement stranger`). Never use them for anything else.

## Rules for the files

- Bytes are hex or base64. There is no PEM text; wrap a `SubjectPublicKeyInfo` in PEM yourself where
  an API wants it.
- The keys are test keys. Each private scalar is `SHA-256("bam-wire test key: <name>")` reduced into
  `[1, n-1]`. Never use them for anything else.
- ECDSA signatures differ every time most libraries sign, so a vector gives a signature to verify,
  never one to reproduce.

## Where they come from

`tools/generate.py` writes every file except `csharp-produced.json`. It uses only the Python
standard library, and its signatures use RFC 6979 nonces, so running it again writes the same
bytes:

    python spec/vectors/tools/generate.py
    git diff --exit-code spec/vectors

That makes the generator a second implementation, independent of the C# code: the C# tests pass
only when the two agree. The key encodings, fingerprints and signatures were also checked once
with openssl.

CI runs those two commands on every pull request (the `vectors` job in `.github/workflows/ci.yml`)
and fails if anything differs. That check is what lets `.gitguardian.yaml` skip secret scanning
for the generated files, whose test keys would otherwise be flagged on every change: a file listed
there must be one `generate.py` writes, so nothing hand-written can hide in it. A new file the
generator writes goes into `.gitguardian.yaml` in the same change. A real GitGuardian finding
anywhere else is resolved in the GitGuardian dashboard, never in that file:
`ggshield secret ignore` writes entries the check refuses, and the `vectors` job will fail.

`csharp-produced.json` runs the other way. It was written once by the C# implementation
(`EccSignatureProvider.Sign`, `BamJwtToken.Encode`, `RequestProofSigner.Sign`) with the test keys, by a
throwaway test that is not kept,
so a client that verifies it has read real C# output. C# signatures are not deterministic, so the
file is kept as it is and not regenerated.

What a running host answers (status, content type and body, including the answers ASP.NET writes
before a handler runs) is pinned by `bam.protocol.aspnetcore.tests/ActorEndpointAnswersShould.cs`,
not by a vector file.

## Changing the wire

Change the specification and the vectors first, in one pull request with the C# change. A vector
the C# implementation answers differently fails `WireVectorsShould`.
