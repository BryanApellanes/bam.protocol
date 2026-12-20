# Key history

A key repository publishes each account's [key chain](account-key-chain.md) so anyone can check a
signature against it without trusting the repository or the account's home domain (bam.protocol#124;
threeheadz-tracker#62, where socialkeyinfrastructure.io is the repository). One document shape serves
both lookup and history: the chain's raw envelopes, plus a projection of every key's status for people
to read.

The repository is a mirror, never a root of trust. A reader re-verifies the envelopes from genesis and
checks the projection against them. A dishonest repository can withhold a chain or serve a stale one,
but it can't forge one.

This file is the document format and the reader's rules. C# is in `Bam.Protocol.Accounts`
(`KeyHistoryDocument`, `KeyHistoryDocumentCodec`, `KeyHistoryProjection`, `HttpAccountChainSource`).
The vectors in [`vectors/key-history.json`](vectors/key-history.json) are written by
`vectors/tools/generate.py`, independently of the C# code.

**Status:** the document and the reader. The repository's push intake (`POST /keys/chain`) and its
stores are server-side work that builds on this file (framework lane).

## Levels

Each level has its own repository: dev, test and prod (threeheadz-tracker#62 Q12). A reader is set up
for exactly one level, with no default, and refuses another level's document. The chain carries its
level in genesis (bam.protocol#235), so the level check is made twice: once on the document's `level`,
and again when the verifier reads genesis.

A reader's configuration for a level (`RepositoryLevel`) is:

| Field | Meaning |
|---|---|
| `Level` | `dev`, `test` or `prod`. It sets the verifier's expected level. |
| `BaseUri` | The repository's base address, ending in `/`. HTTPS, or HTTP to a loopback host for local work. |
| `TrustedReceiptDomains` | The domains whose `BAM-RECEIPT-1` receipts count at this level (Q6). Read by the receipt work in bam.protocol#199. |

## Endpoints

| Endpoint | Result |
|---|---|
| `GET {BaseUri}keys/{accountId}` | The account's document. `200` with `application/json`, or `404` when the repository has no chain for the account. An `ETag` header names the head; a request with `If-None-Match` gets `304` while the head is unchanged. |
| `GET {BaseUri}keys/by-fingerprint/{fingerprint}` | The document of the account whose chain lists that key (server side). |

`accountId` and `fingerprint` are 64 lowercase hex digits. A reader never puts anything else in the
path. There is no lookup by handle: handles are in the chain only as salted tags (#45 D6), so a handle
lookup goes to the domain that holds the salt.

## Document

A JSON object in UTF-8. Every field is required. A reader ignores fields it doesn't know, and refuses a known
field written twice and any string that isn't valid text (invalid UTF-8, or an escape that leaves a lone
surrogate).

| Field | Type | Meaning |
|---|---|---|
| `level` | string | `dev`, `test` or `prod`: the repository's level. |
| `accountId` | string | The account id: the genesis device key's fingerprint, 64 lowercase hex digits. |
| `headSeq` | integer | The seq of the last entry. |
| `headHash` | string | The hash of the last envelope, as the next entry's `prev` would carry it. |
| `envelopes` | array of strings | Every encoded envelope, genesis first, in standard base64 with padding and no spaces or line breaks. 1 to 1024 of them, each 1 to 262 144 bytes. |
| `keys` | array of key lines | Each device key and request key the chain ever listed, in the order it listed them: by the seq of the entry, each device key before its request key. For display only. |

A key line:

| Field | Type | Meaning |
|---|---|---|
| `fingerprint` | string | The key's fingerprint, 64 lowercase hex digits. |
| `role` | string | `device` or `request`. |
| `name` | string | The device's name as the chain wrote it. Apps write a neutral label such as "Phone 1" (Q17). |
| `protection` | string | `software`, `hardware` or `strongbox`. |
| `addedSeq` | integer | The seq of the `genesis` or `add-device` entry that listed it. |
| `removal` | object or null | Null while the key is current. |

A removal:

| Field | Type | Meaning |
|---|---|---|
| `reason` | string | `retired` or `compromised`. |
| `removedSeq` | integer | The seq of the `remove-device` entry. A later `mark-compromised` doesn't change it. |
| `compromisedSince` | integer or null | For `compromised`, the Unix time in seconds since which the key may have been in someone else's hands. Null for `retired`. |

The two keys of one device share its status: removing a device removes its request key too. A
`mark-compromised` narrows a retired key to compromised. The time it gives becomes the key's
`compromisedSince`, and `removedSeq` keeps the seq of the removal.

Documents are compared as data, not byte for byte. A repository may order fields and space them as it
likes.

## Reading

A reader (`HttpAccountChainSource`) answers "what chain does this account have?" for a verifier. It
returns a chain only when every step passes:

1. The response is at most the reader's size limit (default 4 MiB). Otherwise: `TooLarge`. (A response that
   doesn't arrive, body included, within the reader's fetch timeout, default 10 seconds, counts as
   unreachable: see Cache.)
2. The document reads under the rules above. Otherwise: `Malformed`.
3. `level` is the reader's level. Otherwise: `WrongLevel`.
4. `accountId` is the account asked for. Otherwise: `WrongAccount`.
5. The envelopes verify from genesis at the reader's level ([Verifying](account-key-chain.md#verifying)).
   Otherwise: `Unverified`, with the chain's refusal code and seq. A document whose envelopes skip an
   entry, carry a bad signature or name another level ends here.
6. The genesis key's fingerprint is the account asked for. Otherwise: `WrongAccount`.
7. The document's `level`, `accountId`, `headSeq`, `headHash` and `keys` equal the projection of the
   verified envelopes. Otherwise: `ProjectionDisagrees`. A repository can't show a compromised key as
   current, or rename a device, even for display.
8. When the reader already verified a chain for this account, the new chain must extend it or be a
   prefix of it. A chain that extends it replaces it. A chain it extends (the repository, or a lagging
   replica, is behind) is answered with the cached chain, which is kept. A chain that differs at or below
   either head is `Rewound`, and the cached chain is kept. This decision is made against the cached chain
   at the moment of writing, not the one the lookup started with, so overlapping lookups can't rewind it.

### Cache

A reader caches each verified chain with its `ETag` and the time it fetched it. A verifier asks for a
chain that reaches some seq, usually the seq a certificate's `chainRef` names.

- When the cached chain reaches that seq and is younger than the reader's freshness window (default 5
  minutes), the reader uses it without asking.
- Otherwise it asks the repository, sending `If-None-Match`. A `304` renews the cached chain, under the
  same rule as step 8. A `200` goes through the steps above. A `404` means not found, but the reader
  keeps the cached chain as the anchor for step 8: an honest repository keeps every chain it accepted
  (threeheadz-tracker#62 Q7), so a 404 for a chain the reader verified is a signal, not a reason to forget.
- When the repository can't be reached, misses the fetch timeout, breaks off mid-body or answers with
  another status (redirects included: a reader doesn't follow them), the reader uses the chain it holds now
  (which an overlapping lookup may have extended since this one began)
  if it reaches the seq. It can't see a removal made since then (Q13). With no such chain the answer is
  *unavailable*, which a verifier reads as unverified, never as valid.

The freshness window bounds how long a reader can miss a removal while the repository is up.

The cache is bounded by entries (default 10 000) and by envelope bytes (default 64 MiB, and never less than
three quarters of the size limit, the most envelope bytes a document can carry, so every chain the reader
accepts can be cached); the entries fetched longest ago go first. The protection in
step 8 lasts only as long as the reader holds the chain: a restart or an eviction forgets it, and the
next chain the repository serves is checked from genesis only. A verifier that needs the anchor to
survive keeps its own record of verified heads.

## Vectors

[`vectors/key-history.json`](vectors/key-history.json) holds the documents for heads 0, 1, 7, 8 and 9
of the chain in `account-key-chain.json`. Together they cover genesis, a second device, a retired key,
a `mark-compromised` that narrows it, and a key removed as compromised. It also holds documents a dev
reader refuses, each with its code (one, invalid UTF-8, as `documentBase64` because JSON text can't
carry it), and a forked document: valid on its own, and `Rewound` for a reader that verified heads 7 to 9.
