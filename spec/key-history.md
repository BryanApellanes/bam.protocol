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
8. When the reader already verified a chain for this account, it judges the new chain against it as a
   domain judges a push (account-key-chain.md, "Pushing a chain"; bam.protocol#252):
   - `Extended`: the new chain replaces the cached one, with this fetch's time and `ETag`.
   - `Settled`: a recovery passkey listed before the fork settled it for the new chain, which replaces the
     cached one the same way.
   - `AlreadyHeld` (the same chain): the cached chain is renewed with this fetch's time and `ETag` (or the
     cached `ETag`, when this answer carries none the reader keeps), as a `304` renews it.
   - `Behind` (the repository, or a lagging replica, served a prefix): the answer is the cached chain,
     which is kept with the time it was last confirmed.
   - `Fork` or `ConflictBelowHead`: `Rewound`, and the cached chain is kept.

   This decision is made against the cached chain at the moment of writing, not the one the lookup started
   with, so overlapping lookups can't rewind it. Passkey-signed entries, a `settle` among them, verify only
   for a reader configured with its level's relying parties; any other reader refuses them in step 5.
   The cached chain is verified again on every fetch, a `304` included, before anything is decided. Should it
   no longer verify (its relying parties changed, say), it is cut back to the entries before the one refused,
   which still verify and still anchor the account, and the reader logs a warning; the new chain is judged
   against what is left, so a `304` or the same chain served again is then refused, never renewed. When no
   part of it verifies, it is dropped with a warning, and the new chain is verified on its own and stored
   only if it verifies.

### Cache

A reader caches each verified chain with its `ETag` and the time it fetched it. A verifier asks for a
chain that reaches some seq, usually the seq a certificate's `chainRef` names.

A reader measures every age below (the freshness window, the staleness limit, and how long it waits before
asking again) as the larger of two elapsed times since the fetch (bam.protocol#283):
- the time elapsed on a clock that only moves forward, such as a process's monotonic clock, read beside the
  fetch time;
- the wall-clock time elapsed, where a wall clock that now reads earlier than it did at the fetch counts as no
  time elapsed.

Setting the clock back then can't extend how long a cached chain is used, even after it catches up, because
the forward-only clock kept counting. A forward-only clock that stops while the machine sleeps (as several
do) can't extend it either, because the wall clock kept counting. Either clock can only make the reader ask
sooner. A cache doesn't outlive the process, so the forward-only reading never has to survive a restart.
One case is a known limit: on a platform whose forward-only clock stops during sleep, a machine that sleeps
for D while its wall clock is also set back by D or more under-counts on both clocks, so a chain may be used
up to D past its limit. It needs both at once.

- When the cached chain reaches that seq and is younger than the reader's freshness window (default 5
  minutes), the reader uses it without asking.
- Otherwise it asks the repository, sending `If-None-Match`. A `304` renews the cached chain, under the
  same rule as step 8. A `200` goes through the steps above. A `404` means not found, but the reader
  keeps the cached chain as the anchor for step 8: an honest repository keeps every chain it accepted
  (threeheadz-tracker#62 Q7), so a 404 for a chain the reader verified is a signal, not a reason to forget.
- When the repository can't be reached, misses the fetch timeout, breaks off mid-body or answers with
  another status (redirects included: a reader doesn't follow them), it is *down*. A reader given a home
  domain (the account server, whoiam.is: same level, another address, documents at the same
  `keys/{accountId}` path) asks it next, without `If-None-Match`, within its own fetch timeout. The home
  domain's document goes through the same steps, step 8 included, against the same cached chain, so neither
  can rewind what the other served. Its refusal stands, except `Malformed` and `TooLarge`: a document that
  doesn't read says nothing about the account, so the answer is the same as when the home domain is down,
  and the reader logs a warning naming the host (bam.protocol#268). Its `404` doesn't stand either, because
  only the repository is asked to hold every account. The repository's own `Malformed` and `TooLarge` stand. The reader
  keeps only the repository's `ETag`s.
- When neither answers, the reader uses the chain it holds now if it reaches the seq and the repository
  or the home domain confirmed it (a `200` or `304` that left it cached) within the reader's staleness limit (default one day;
  a host may remove the limit). It can't see a removal made since then (Q13), and the limit bounds how
  long an outage can hide one. A forward-only reading earlier than the one taken at the fetch (a broken or injected
  clock) gives no known age either, so neither fresh nor within the limit. A reader that can't read a monotonic clock measures
  ages on the wall clock instead. It must then treat a chain confirmed later than its clock now reads (the
  clock moved back) as having no known age, neither fresh nor within the limit (bam.protocol#280). It still
  can't see a move back by D once the clock has caught up, so such a reader may use a chain up to D past the limit. With no such chain the answer is *unavailable*, which a verifier reads as
  unverified, never as valid.
- The same limit applies when a source answers with an older chain than the one held (a lagging
  repository, or a home domain restored from a backup; `Behind` in step 8): the reader answers with the chain
  it holds only if it was confirmed within the limit, and otherwise the answer is *unavailable*. Only a
  `Behind` answer is held to the limit: a chain the fetch stored is never held back, however long the fetch
  took. After a `Behind` answer the reader doesn't ask again for the same interval as after any other answer
  (bam.protocol#266), so a lagging repository costs one request per interval, not one per lookup. An older chain says nothing
  about removals past its own head, so it doesn't renew the held one. The freshness window must not be
  longer than the staleness limit.
- Every chain a reader returns says when the repository or the home domain last confirmed it, so a verify
  page can say how old its key list is.

The seq a verifier asks for is a lower bound only (bam.protocol#261). A chain that reaches it proves the
signer's entry exists, but not that it is the account's current state: a later entry that removes the
device may exist only in the repository. So reaching the seq never makes a cached chain fresh. Past the
freshness window the reader asks again, whatever seq is asked for, and the freshness window bounds how long
a reader can miss a removal while the repository is up. While it is down, the staleness limit bounds it
(bam.protocol#249).

A caller can't make the reader ask the repository once per lookup, even though a verifier's caller
chooses both the account id and the seq (bam.protocol#260):

- Lookups for one account that arrive while a request for it is in flight share that request. Each
  falls back for its own seq when it fails. A caller that gives up stops waiting, but the request goes on
  for the others, within the fetch timeout.
- For a short interval after the repository answers about an account (default 15 seconds), the reader
  answers that account again without asking. A lookup for a seq past the head it was just served gets
  that head, which the verifier finds has no entry at the seq, as long as the head was confirmed within
  the staleness limit; past that it gets *unavailable*, still without asking (bam.protocol#279). After a chain answer, a cached chain that
  reaches the seq is never answered this way once it is past the freshness window. A lookup after an
  error gets the cached chain if it reaches the seq, even past the freshness window, and otherwise
  *unavailable*, so a repository error can delay seeing a removal by up to the interval (on top of the
  fallback's own rule above). One after a refused document gets the same refusal. A new entry is seen
  within the interval of being published.
- After a `404`, the reader answers not found for that account without asking for a longer interval
  (default 1 minute). An account created meanwhile is found within it.
- The reader remembers these answers for at most as many accounts as its cache holds, dropping the
  oldest first, so unknown account ids can't grow it without bound.

These bounds are per account. Every new account id still costs one request, so a host that lets
anonymous callers reach a verifier also limits how often they can call it.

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
