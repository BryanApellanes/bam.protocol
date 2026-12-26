# Access directory

A level's access directory says which groups of actors hold which access level on which resources
(bam.protocol#242; the design is threeheadz-tracker#70, approved by the owner 2026-12-18). It's an
append-only, hash-linked log of signed **statements**. Every host keeps a copy, re-verifies it from
genesis, and checks each call against the verified projection. `bam.protocol.access` implements it.

## Names

Each value has exactly one spelling, and a reader refuses any other.

| Value | Form |
|---|---|
| Group name | 1 to 4 segments joined by `/`. A segment is a lowercase letter or digit, then up to 63 of `a-z`, `0-9`, `.`, `_` and `-`. Examples: `owner`, `bambot/operators`, `agents/bryan`. |
| Member | `account:<id>`, a person (the id is a handle today and the account id once #62 lands); `actor:<handle>@<fingerprint>`, one key-bound actor; or `group:<name>`. A handle has the segment form above. A fingerprint is 64 lowercase hex: the SHA-256 of the key's canonical SubjectPublicKeyInfo, the same value `PublicKeyFingerprint` gives and actor admission uses. |
| Resource | `bam://*` for everything, or `bam://<product>` then up to 8 segments joined by `/`. A product is lowercase `a-z`, `0-9`, `.` and `-`. A segment is a letter or digit, then up to 127 of `A-Z`, `a-z`, `0-9`, `.`, `_` and `-`. There's no empty segment, no trailing slash, no query, fragment or percent-encoding. A resource's parent drops its last segment; a product's parent is `bam://*`. |
| Level | `read`, `execute` or `write`. Nothing grants `denied`: there are no deny entries. |
| Directory | `dev`, `test` or `prod`. |
| Number, time | Decimal with no sign and no leading zero. Times are Unix seconds. |
| Hash | 64 lowercase hex. |

## Statements

A statement's payload is UTF-8 text: the tag `BAM-ACCESS-1` (reserved in bam.encryption's
`TaggedPayload.Access`), then one `key:value` field per line, joined by a line feed with none at the end.
The fields come in this order, and no others:

```
directory:<dev|test|prod>
seq:<n>
prev:<hash of the previous envelope; empty at seq 0>
op:<operation>
<the operation's fields, in the order below>
time:<unix seconds>
signer:<fingerprint of the signing key>
```

| op | Fields |
|---|---|
| `genesis` | `member:<actor:...>` |
| `create-group` | `group:`, `managedby:`, `description:` (at most 200 characters, no control characters, no line or paragraph separators) |
| `add-member`, `remove-member` | `group:`, `member:` |
| `grant` | `group:`, `resource:`, `level:` |
| `revoke` | `group:`, `resource:` |

A reader parses a payload, encodes what it parsed and compares the bytes. Anything that doesn't come back byte for
byte is refused.

## Envelope

```
"BAMACS1"   (7 ASCII bytes)
3 parts     (each: 4-byte big-endian length, then that many bytes)
```

1. The payload.
2. The signer's ECDSA P-256 signature over the payload with SHA-256, as strict DER with a low S (S at most n/2;
   `AccountKeyDerSignature.Canonicalize` writes it). Any other form is refused.
3. The signer's public key as canonical DER SubjectPublicKeyInfo. Its fingerprint must equal the payload's
   `signer`, so the signed payload fixes the key.

Each part is 1 to 65 536 bytes. An envelope with the wrong magic, a part cut short or out of range, or bytes after
the last part is refused. The next statement's `prev` is the lowercase hex SHA-256 of the whole envelope.

A log file holds one envelope per line as base64url without padding, each line ended by a line feed.

## Verifying

A verifier runs at one level and for one owner, the fingerprint of the key that must have signed genesis (the host's
owner pin), with no default for either. It takes the envelopes from genesis in order. It stops at the first statement
that fails and returns `Refused(code, seq)`; otherwise `Verified(directory)`. A log with no statements is refused
(`NoGenesis`). It never throws for bad input.

For each statement, in order:
1. **Structure:** within the host's statement limit (default 10 000); the envelope and payload decode.
2. **Place:** `directory` is the verifier's level; `seq` is the position; `prev` is the hash of the envelope before;
   `time` is not earlier than the statement before.
3. **Signer:** the envelope's key is canonical and its fingerprint is `signer`; the signature is strict DER with a low
   S and verifies.
4. **Rules:**
   - Genesis is the first statement and only the first. It's signed by the key of the actor it names, and that key is
     the owner the verifier expects (`WrongOwner` otherwise). It creates `owner` (managed by itself), adds that actor,
     and grants `owner` `write` on `bam://*`.
   - A key **manages** group G when an `actor:` member with the key's fingerprint is in G's managing group, directly
     or through groups in it.
   - `create-group`: the name is new and isn't its own manager; the managing group exists; the signer manages it.
   - `add-member`: the group exists; the signer manages it; the member isn't already in it. A group member must exist,
     mustn't already contain the group (no loops), and no chain of groups may exceed 4 groups.
   - `remove-member`: the group exists; the signer manages it; the member is in it; afterwards `owner` still reaches a
     key-bound actor, so someone can always sign.
   - `grant` and `revoke`: the group exists; the signer manages it **and holds `write` on the resource**, so managing a
     group never lets anyone give it more than they hold; `owner`'s `write` on `bam://*` can't be changed or revoked.
     A grant already in place at that level is refused, and so is revoking one that isn't there.

A host **accepting** a new statement (appending, not re-verifying a stored log) also refuses one whose `time` is more
than 5 minutes ahead of its own clock (`TimeInFuture`). Without that bound, one statement signed with a far-future
time would make every later statement signed with the real time fail as `TimeWentBack`, and the log is append-only.

## Evaluating

A principal is an `actor:` ref (handle and fingerprint both match) or an `account:` ref. Its groups are those that
list it, then every group that contains those, transitively. Its level on a resource is the highest grant, to any of
its groups, on the resource or any ancestor up to `bam://*`; with none it's `denied`.

## Sources

`FileAccessDirectorySource` (dev and test only; prod doesn't load from a file) reads the log file every 30 seconds and,
when its bytes have changed, re-verifies it from genesis against the configured owner. It fails closed:
- a log that doesn't verify, or content that isn't UTF-8 or base64url, gives no directory at once;
- a log that doesn't extend the last one verified (fewer statements, or a different history) gives no directory, so an
  older file can't bring back a removed member. This holds after the grace period too. It's remembered in memory only:
  a restarted host accepts any log that verifies against the owner, as `HttpAccountChainSource` does for account chains;
- an unreadable file keeps the last verified copy for the grace period (10 minutes), then gives no directory.

`AccessLogFile.Write` writes a temporary file and moves it into place, so a reader never sees part of a log.

With no directory, a host denies every non-anonymous call except its configured owner pin (design Q10).

## Refusal codes

`TooManyStatements`, `Malformed`, `WrongDirectory`, `WrongSeq`, `WrongPrev`, `TimeWentBack`, `WrongSignerKey`,
`NonCanonicalSignature`, `BadSignature`, `GenesisOutOfPlace`, `GenesisSigner`, `NotAManager`, `NoWriteOnResource`,
`UnknownGroup`, `GroupExists`, `AlreadyMember`, `NotAMember`, `WouldCycle`, `TooDeep`, `WouldOrphanOwner`, `SameGrant`,
`UnknownGrant`, `OwnerGrantFixed`, `NoGenesis`, `WrongOwner`, `TimeInFuture`.
