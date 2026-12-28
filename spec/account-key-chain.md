# Account key chain

The account key chain is the signed, hash-linked log that says which device keys and recovery passkeys
speak for an account, and which domains it's linked to (threeheadz-tracker#45, design revision 6). It
lives on the person's devices and is pushed to each linked domain, which verifies it from genesis.

This file is the wire format. Every implementation produces and reads the same bytes: C# in
`Bam.Protocol.Accounts` (bam.protocol), and the clients in bam.js, bam.py and bam.maui. The vectors
in [`vectors/account-key-chain.json`](vectors/account-key-chain.json) pin it, and are written by
`vectors/tools/generate.py`, independently of the C# code.

**Status:** part B of bam.protocol#103, plus part C's first slice (bam.protocol#251). It covers the bytes,
the rules for entries signed by device keys, the WebAuthn envelope's one form, and what a recovery passkey
may sign at once: `remove-device` and `mark-compromised`. The delayed entries (a passkey-signed `add-device`,
and `reset-devices`, with their cancels and the home RP id) arrive with bam.protocol#253. Until then a
verifier refuses the delayed entries with `NotYetSupported` rather than half checking them. The rules for a
push against a domain's accepted chain, and the `settle` entry that decides a fork, came with
bam.protocol#252 ("Pushing a chain", below). The vectors for passkey-signed entries are in
[`vectors/account-key-chain-passkeys.json`](vectors/account-key-chain-passkeys.json), and those for pushes in
[`vectors/account-key-chain-push.json`](vectors/account-key-chain-push.json). Every entry that lists a device
carries both its keys' consent to join (bam.protocol#374, "Consent" below).

## Entries

An entry is a [`TaggedPayload`](../../bam.encryption/bam.encryption/DeviceKeys/TaggedPayload.cs)
with the tag `BAM-ACCOUNT-KEY-1`. That means UTF-8 text: the tag, then one field per line, joined by
a line feed (`0x0A`), with no line feed at the end. A field holds no control character (general
category Cc: U+0000 to U+001F and U+007F to U+009F) and no line or paragraph separator (general
categories Zl and Zp: U+2028 and U+2029). They can't break the framing, but a screen that shows the
fields before someone approves a signature could render one as a line break and make one field look
like two. An entry holding one is invalid, and a verifier refuses it. Only U+000A separates lines:
U+0085 is a control character and refused, and U+2028 and U+2029 are refused rather than treated as
line breaks, so a reader splits on U+000A alone, never with a library's
"split lines". Each field is `key:value`. The fields come in this order, and no others:

```
account:<account id>
seq:<n>
prev:<hash of the previous envelope>
op:<operation>
<the operation's fields, in the order the table gives>
signer:<signer>
```

| Field | Form |
|---|---|
| `account` | The account id: the genesis device key's fingerprint. |
| `seq` | 0 for genesis, then one more for each entry. |
| `prev` | Empty at seq 0. Otherwise the hash of the previous entry's envelope (see Envelope). |
| `op` | One of the operations below. |
| `signer` | A device key's fingerprint, or `passkey:<RP id>:<credential id>`. |

**Spellings.** Each value has exactly one spelling, and a reader refuses any other.
- **A fingerprint, hash or tag** is 64 lowercase hex characters. A key's fingerprint is the SHA-256 of
  its canonical SubjectPublicKeyInfo (`CanonicalSpki` in bam.encryption).
- **A number** is decimal, with no sign and no leading zero.
- **Times** are Unix seconds.
- **Binary values** (public keys, credential ids, COSE keys) are base64url with no padding and with
  unused bits zero.
- **A public key** is a P-256 key as canonical DER SubjectPublicKeyInfo: the named curve with an
  uncompressed point. Any other encoding of the same key is refused, not rewritten, so the fingerprint
  is always over the bytes that were signed.
- **An RP id** is a lowercase DNS name of `a-z`, `0-9`, `.` and `-`.

A reader checks a payload by parsing it, encoding what it parsed, and comparing the bytes. Anything
that doesn't come back byte for byte is refused.

### Operations

| `op` | Fields, in order | Who may sign it |
|---|---|---|
| `genesis` | `device`, `request`, `name`, `protection`, `level`, `nonce`, `devicesig`, `requestsig` | The device key it lists. Only at seq 0, and seq 0 is always genesis. |
| `add-device` | `device`, `request`, `name`, `protection`, `nonce`, `devicesig`, `requestsig` | A current device key whose protection isn't `software` (D8). A recovery passkey after a delay (part C). |
| `remove-device` | `fingerprint`, `reason`, `since` | Any current device key, including the one removed, except that a `software` key may remove only `software` keys (D8). A recovery passkey, unless the key is the last current device key. |
| `add-recovery` | `rptag`, `credential`, `cosekey` | A current device key whose protection isn't `software`. |
| `remove-recovery` | `rptag`, `credential` | A current device key whose protection isn't `software`. |
| `link` | `domaintag`, `handletag`, `nonce` | A current device key. |
| `unlink` | `domaintag` | A current device key. |
| `mark-compromised` | `fingerprint`, `since` | A current device key, except that a `software` key may mark only `software` keys (D8). A recovery passkey. |
| `reset-devices` | `device`, `request`, `name`, `protection`, `cancelled`, `nonce`, `devicesig`, `requestsig` | A recovery passkey on the home domain (part C). |
| `settle` | `forkseq`, `discarded` | A recovery passkey. It changes no keys: it decides a fork when the chain is pushed (see "Pushing a chain"). |

| Field | Form |
|---|---|
| `device` | The device key: base64url of its canonical SubjectPublicKeyInfo. It signs entries and profiles. |
| `request` | The request key, in the same form and different from `device`. It signs request proofs and issues process certificates, and never signs an entry (D7). The one thing in the chain it signs is its own consent to be listed (see Consent). |
| `name` | A name for people: 1 to 64 Unicode scalar values (code points, not UTF-16 units or bytes), whose first and last are not Unicode White_Space: U+0009 to U+000D, U+0020, U+0085, U+00A0, U+1680, U+2000 to U+200A, U+2028, U+2029, U+202F, U+205F and U+3000. It holds no U+2028 or U+2029 anywhere, as for every field (see Entries), so it can't be shown as two lines. |
| `protection` | `software`, `hardware` or `strongbox`, as the device's store reported it. `software` means limited: the key may not change the account (D8), whatever it is kept in. It promises nothing about where the key is kept. The key of an agent, a server or the `bam` CLI is always listed as `software`, even when hardware holds it (see Consent). |
| `level` | `dev`, `test` or `prod`: the deployment level the chain belongs to (bam.protocol#235; threeheadz-tracker#45, "Deployment levels"). Only `genesis` carries it. Every later entry inherits it through the hash links, so no entry can change it: `reset-devices` replaces the devices, not genesis, and keeps the level. A certificate whose `chainRef` points into the chain belongs to the same level. |
| `fingerprint` | A device key's fingerprint. |
| `reason` | `retired`, or `compromised` (D11). |
| `since` | For `compromised`, the time since which the key may have been in someone else's hands. Empty for `retired`. |
| `rptag`, `domaintag`, `handletag` | `HMAC-SHA256(salt, value)` with a random 16-byte salt per entry (D6). The salts stay on the device and the home domain. |
| `credential` | A passkey's credential id: 1 to 1023 bytes. |
| `cosekey` | The passkey's public key as an encoded COSE_Key, at most 1024 bytes. A verifier accepts only ES256 on P-256 (`kty` 2, `alg` -7, `crv` 1) in `add-recovery`, else `UnsupportedRecoveryKey`, so no recovery that can never sign gets listed. |
| `nonce` | 16 to 128 base64url characters. In `link`, the domain's single-use link nonce. In `genesis`, `add-device` and `reset-devices`, the consent's nonce, which the joining device chose (see Consent); empty only when the entry carries no consent, which a verifier refuses. |
| `devicesig`, `requestsig` | The consent's two signatures, by the listed device key and the listed request key: base64url of a strict DER ECDSA P-256 signature with a low S, at most 72 bytes. Either is empty when it is missing, which a verifier refuses. |
| `cancelled` | The seq of the cancelled recovery `add-device`. |
| `forkseq` | The seq at which two branches of the chain first differ: a decimal, at least 1 (two branches of one account share its genesis; chains that differ at genesis are never settled). |
| `discarded` | The envelope hash, in lowercase hex, of the losing branch's entry at `forkseq`. |

### Consent

A chain lists a device key and its request key only if both keys agreed to join that chain at that level (bam.protocol#374,
threeheadz-tracker#62 design revision 15, "the two-key consent"). So a key is never listed, and never matched to an
account, without its own signature: a stolen device key can't list someone else's keys in its chain, and a device can't
be added to a chain it didn't ask to join. `genesis`, `add-device` and `reset-devices` each carry a consent in three
lines after their other fields: `nonce`, `devicesig` and `requestsig`.

**The payload.** Both listed keys sign the same bytes, a `BAM-ACCOUNT-JOIN-1` payload: UTF-8 text, the tag, then one
`key:value` line per field, joined by a line feed with none at the end, in this order and with the spellings an entry
gives them:

```
BAM-ACCOUNT-JOIN-1
level:<dev, test or prod: the level genesis names>
chain:<the chain id: the account id, the genesis device key's fingerprint>
device:<the listed device key>
request:<the listed request key>
protection:<the listed protection>
nonce:<the consent's nonce>
```

For `genesis`, the chain id is the genesis device key's own fingerprint and the level is genesis's own `level`. The
device's `name` isn't signed: it is for people, and the entry's signer vouches for it.

**The entry carries the nonce and both signatures, and nothing else of the payload.** A verifier rebuilds the payload
from the entry: the chain's level, the entry's `account`, its `device`, `request` and `protection`, and its `nonce`. Then
it checks `devicesig` with the listed device key and `requestsig` with the listed request key, ECDSA P-256 over
SHA-256 of the payload. A consent signed for another chain id, level, key, protection or nonce therefore fails its
signature check. The consent doesn't name the previous entry's hash: the owner's ruling on bam.protocol#374 left it out,
because binding the consent to its place in the chain gains nothing now.

**The rule.** For each `genesis`, `add-device` and `reset-devices`, in Verifying's step 3, right after the entry's place,
whoever signed the entry, checked in this order:
- the `nonce`, `devicesig` and `requestsig` are all present, else `AddedKeyDidNotConsent` (an entry with no consent, or
  with only one of the two signatures);
- both signatures are strict DER with a low S, else `NonCanonicalSignature`: a second form would give the entry a second
  envelope hash;
- both verify over the rebuilt payload, else `AddedKeyDidNotConsent`.

**Who signs.** The joining device signs its own consent with both its keys before the entry is written, and hands the
nonce and the two signatures to whoever writes the entry: the app on a new phone, an agent, a server or the `bam` CLI
joining as a device (the design's Q11). Those non-human joiners are always listed with protection `software`, even when
a TPM or other hardware holds their keys, and they sign `software` in their own consent, so an entry that lists one as
`hardware` or `strongbox` fails the consent check. The app that approves a join refuses to list one that claims more. A
request key signs only this consent, never a chain entry, so threeheadz-tracker#45's
D7 reads "a request key never signs, except its own consent". In C#, `AddedKeyConsent.Payload` builds the bytes,
`AddedKeyConsent.NewNonce` makes a nonce and `AddedKeyConsent.FromSignatures` puts both signatures in their one form;
`AccountKeyChainAppender` refuses an entry without a valid consent before it prompts.

**`reset-devices`** isn't verified yet (bam.protocol#253), but its consent is: the check runs before the delayed-entry
refusal, so a `reset-devices` without its new device's consent is refused as `AddedKeyDidNotConsent`, and one with it as
`NotYetSupported` until bam.protocol#253 lands.

Chains written before this rule (bam.protocol#374) don't decode: their device entries lack the three lines, so they are
refused as `MalformedEntry`. No server stored chains then; dev and test sample chains and profiles made before it are remade.

**A recovery passkey is named by its `rptag` and `credential` together**, the pair `add-recovery` lists it
under and `remove-recovery` removes it by. Its credential id alone never names it. A credential id is
public, and `add-recovery` may list one that is already listed under another `rptag`, with any `cosekey`.
So whoever holds a current device key whose protection isn't `software` can list someone else's credential
id under a fresh salt with a key of their own. The verifier picks the listing whose `rptag` matches the envelope's salt and RP id
(see "Passkey-signed entries"), so signatures stay correct. Anything else that names or compares a recovery
— the push rules, a host, a reader, a UI — must use the pair too (bam.protocol#270: this is kept as a
naming rule rather than refusing the duplicate listing). Two consequences:
- **An entry's signer line doesn't name the recovery by itself.** `passkey:<RP id>:<credential id>` carries
  only the credential id. The `rptag` is `HMAC-SHA256(salt, RP id)` in lowercase hex, computed from the
  envelope's part 6 and the RP id, as "Pushing a chain" does for `settle`. Never label or credit an entry by
  its signer line alone.
- **The pair names a listing, not a key for all time.** After `remove-recovery` the same pair can be listed
  again with another `cosekey`. Any current device key whose protection isn't `software` can do it: the
  `rptag` and credential id are already in the chain, and once the passkey has signed, its salt is public
  too (part 6 of the envelope). Anything that
  compares a recovery across points in the chain also compares its `cosekey`, or the seq that listed it.
  The push rules do this: a `settle` doesn't decide a fork when its branch has an `add-recovery` or
  `remove-recovery` of that recovery at or after the fork, up to the `settle`.

## Envelope

An envelope is how an entry is stored and sent:

```
"BAMAKE1"  (7 ASCII bytes)
kind       (1 byte: 1 = DER, 2 = WebAuthn)
parts      (each: 4-byte big-endian length, then that many bytes)
```

- **DER (kind 1)** has two parts: the payload, then the device key's DER ECDSA signature over it
  (SHA-256). The signature is strict DER (minimal lengths, minimal positive integers, nothing after
  the sequence) with a **low S**: S at most n/2, where n is the order of P-256. ECDSA libraries
  produce either S or n - S, and both verify, so a writer replaces S with n - S when S is above n/2
  (`AccountKeyDerSignature.Canonicalize` in C#), and a verifier refuses any other form as
  `NonCanonicalSignature`.
- **WebAuthn (kind 2)** has six parts:
  1. the payload;
  2. the assertion's authenticatorData;
  3. its clientDataJSON;
  4. its signature over `authenticatorData || SHA-256(clientDataJSON)`;
  5. the RP id in ASCII;
  6. the 16-byte salt of the passkey's recovery tag.

  The challenge is `TaggedPayload.ChallengeFor(payload)`: base64url SHA-256 of the payload. The
  signature is strict DER with a low S, as for kind 1; a writer canonicalizes the authenticator's
  signature before it builds the envelope. Every other byte is signed or bound to something signed:
  parts 1 to 3 are signed directly, part 5 is bound by the rpIdHash and the signer line, and part 6
  by the recovery tag. So a WebAuthn envelope, too, has one encoding and one hash. Its rules are in
  "Passkey-signed entries", below.

**Limits.**
- Every part is 1 to 65 536 bytes, and an envelope is at most 262 144 bytes.
- An envelope with the wrong magic, an unknown kind, a part cut short, the wrong number of parts, or
  bytes after the last part is refused.

**The hash.** The next entry's `prev` is the lowercase hex SHA-256 of the whole envelope. Swapping a
signature changes it, and so does grafting a later entry onto a different history. Each entry has
exactly one envelope encoding (one payload, one signature form), so it has exactly one hash.

## Verifying

A verifier takes the envelopes from genesis, in order, and checks each one in turn. It stops at the
first that fails and returns `Refused(code, seq)`. If every entry passes, it returns `Verified(state)`.
It never throws for bad input.

For each entry, in order:
1. **Structure.** The chain is within the host's entry limit, the envelope within its byte limit, and
   the envelope and payload decode.
2. **Place.** `seq` is the entry's position.
   - At seq 0, `account` is the fingerprint of the device key genesis lists, and genesis's `level` is the level
     the verifier runs at, else `WrongLevel`. A host says which level it accepts, and a verifier has no default:
     a test chain pushed to the prod key repository is refused there, and so is everything signed under it.
   - After seq 0, `account` is the same as genesis, and `prev` is the hash of the envelope before.
3. **Consent.** A `genesis`, `add-device` or `reset-devices` carries both listed keys' consent to join this chain at its
   level (see Consent), whoever signed it, else `AddedKeyDidNotConsent`, or `NonCanonicalSignature` for a consent
   signature not in its one form.
4. **Signer.**
   - Genesis is signed by the key it lists.
   - Every other entry is signed by a device key that is current at that point, or by a listed
     recovery passkey. A request key is refused as `RequestKeyCannotSign`, and a passkey signing
     genesis as `PasskeyCannotSign`.
   - A device key's signature is DER, is in its one form (strict DER, low S), and verifies with
     SHA-256 over the payload.
   - A recovery passkey's assertion passes the checks in "Passkey-signed entries", below.
5. **The operation's rules.**
   - `add-device`:
     - The signer's protection isn't `software`.
     - Neither key has been listed before. A removed key never comes back.
   - `remove-device`, checked in this order:
     - It names a current device key, else `UnknownKey`.
     - A `software` signer may name only a key whose device is `software`, its own included, else
       `SoftwareKeyCannotRemoveHardware` (D8).
     - It removes the key and its request key.
   - `mark-compromised`, checked in this order:
     - It names a removed device key, else `UnknownKey`.
     - A `software` signer may name only a key whose device is `software`, else
       `SoftwareKeyCannotRemoveHardware` (D8).
     - It may only tighten the removal, else `WouldLoosenRemoval`:
       - a `retired` key becomes `compromised` since T;
       - a key already compromised since T₀ needs T earlier than T₀.
   - D8 stops a stolen Software key, a browser profile say, from directly removing or marking compromised a
     `hardware` or `strongbox` key.
   - `add-recovery` and `remove-recovery`, checked in this order:
     - The signer's protection isn't `software`, else `SoftwareKeyCannotChangeRecovery` (the owner's ruling on
       bam.protocol#103, 2026-12-08). A stolen browser profile can neither list its own recovery passkey nor
       strip the owner's.
     - For `add-recovery`, `cosekey` is ES256 on P-256, else `UnsupportedRecoveryKey`.
     - `add-recovery` names a passkey not already listed, else `RecoveryAlreadyListed`; `remove-recovery` one
       that is listed, else `UnknownRecovery`.
   - `link` names a domain not already linked, and `unlink` one that is linked.
   - `settle` is refused as `BadSettle`: only a recovery passkey settles a fork.

A device key may remove the last current device key, itself included. After that only a recovery
passkey can add one (bam.protocol#253). A recovery passkey can't remove the last current device key.

### Passkey-signed entries

A recovery passkey signs as `passkey:<RP id>:<credential id>`. The verifier holds an
`IRelyingPartyPolicy` for its level: the RP ids whose passkeys may sign there, and the exact origins
each allows (the same table the level's passkey sign-in uses). A verifier built without one allows no
RP id, so every passkey-signed entry is refused as `RpIdNotAllowed`. A policy for one level can't be
given to a verifier for another.

The assertion is checked in this order, and the first check that fails gives the code:
1. The envelope is kind 2, else `WrongSignatureKind`.
2. Part 5 is the signer line's RP id, else `BadAssertion`.
3. The policy allows the RP id, else `RpIdNotAllowed`.
4. Among the listed recovery passkeys with the signer's credential id (none: `UnknownRecovery`), one has
   `HMAC-SHA256(part 6, RP id)` in lowercase hex as its `rptag`, else `RpTagMismatch`. That listing's
   `cosekey` checks the signature.
5. clientDataJSON, else `BadAssertion`:
   - it is strict UTF-8 and one JSON object, and no object in it repeats a member (parsers disagree
     about which copy wins, and browsers never repeat one);
   - `type` is `webauthn.get`;
   - `challenge` is `TaggedPayload.ChallengeFor(payload)`;
   - `crossOrigin` is absent or false.

   Then the policy allows its `origin` for the RP id, else `OriginNotAllowed`.
6. authenticatorData, else `BadAssertion`: it parses, with nothing after its last field; its rpIdHash
   is SHA-256 of the RP id; UP and UV are both set; AT is clear; and if ED is set, the extensions are
   a CBOR map. The sign count is ignored: synced passkeys send 0, and the challenge already binds seq
   and prev, so an assertion can't be replayed in another entry.
7. The signature is strict DER with a low S, else `NonCanonicalSignature`.
8. It verifies with ES256 over `authenticatorData || SHA-256(clientDataJSON)` under the recovery's
   `cosekey`, else `BadSignature`.

Then the operation's rules for a passkey:
- `remove-device` names a current device key, else `UnknownKey`, that isn't the last one, else
  `PasskeyCannotRemoveLastDevice`. It takes effect at once. D8 doesn't apply: a passkey isn't a
  Software key.
- `mark-compromised` follows the device-key rules without D8: it names a removed device key, else
  `UnknownKey`, and may only tighten the removal, else `WouldLoosenRemoval`.
- `settle` names a `forkseq` before its own seq, and a `discarded` hash other than the chain's own
  entry at `forkseq`, else `BadSettle`. It changes no keys.
- `add-device` and `reset-devices` are delayed, and refused as `NotYetSupported` until
  bam.protocol#253. Their consent is checked first (Verifying, step 3), so one without it is refused as
  `AddedKeyDidNotConsent`.
- `genesis`, `add-recovery`, `remove-recovery`, `link` and `unlink` are refused as `PasskeyCannotSign`.

**Removal never rewrites history.** Removing a key, or marking it compromised, never undoes an entry
already in the chain, including entries the key wrote after its `compromisedSince`. The chain stays
valid from genesis. `compromisedSince` governs only signatures made outside the chain (profiles,
request proofs, process certificates). A signature's own date is never trusted for this, since the
holder of a stolen key can write any date: such a signature counts only with a trusted domain's
`BAM-RECEIPT-1` receipt whose receipt time is before `compromisedSince` (threeheadz-tracker#45, SKIP
certificates; receipts arrive in part D). A `retired` key is the same with the removal as the
boundary: what it signed outside the chain counts only with a receipt timed before the domain
accepted the entry that removed it. If a stolen key wrote entries before it was removed, the remedy
is a later entry that undoes each one (`unlink`, `remove-recovery`, `remove-device`), signed by a
key that is still current.

### State

A verified chain gives:
- the current device keys, each with its request key, name, protection and the seq that added it;
- the current recovery passkeys and the linked domains;
- the level genesis names;
- the head seq and hash;
- `KeyStatusAt(fingerprint)` for any device or request key:
  - `Current(addedSeq)`;
  - `Removed(reason, compromised since, removedSeq)`, where the latest removal state decides, so
    `mark-compromised` overrides an earlier `retired`;
  - `Unknown`.
- `ResolveChainRef(chainRef, fingerprint, role)`, below.

### Pushing a chain

A domain that holds an accepted chain for an account judges each chain pushed to it with
`AccountKeyChainPush.Judge(accepted, pushed)` (D4, threeheadz-tracker#45; bam.protocol#252). It never throws
for a bad push. It does throw `ArgumentException` when the accepted chain itself doesn't verify, for example
after the verifier's relying-party policy changed: the domain's own record is then broken, and a host has to
catch that and repair the record rather than judge pushes against it. The pushed chain must verify from
genesis on its own, else `Refused(code, seq)` with the verifier's code. Then, by where the two first differ:
- They don't, within the shorter one: `AlreadyHeld` if they are the same length, `Extended(state, firstNewSeq)`
  if the pushed one is longer (or the domain held none, from seq 0), and `Behind` if it is shorter.
- They first differ at seq f, which is always at or below both heads. Checking in this order:
  A recovery *settles from before f* when its listing is in the shared entries below f (so both branches
  hold it) and the branch carrying its `settle` has no `add-recovery` or `remove-recovery` of it at or after
  f, up to that `settle`. A recovery is named by its `rptag` and credential id together, the pair the folder
  lists it under, and a `settle`'s `rptag` is `HMAC-SHA256(salt, RP id)` from its envelope. A credential id
  alone never names one: it is public, and a stolen device can list it again under a fresh salt with its own
  key. Listed before
  f is what stops the holder of a stolen device key from listing their own passkey on their branch, or
  removing and re-adding the owner's, and settling in their own favour. The other branch removing the
  passkey after f doesn't stop it (owner ruling "fork a", bam.protocol#252, following D4 and Q2=a): the
  passkey is the arbiter, so a side of the fork can't take its power away, and a stolen device that pushed
  first can't veto recovery. The cost: a stolen passkey the owner removed only after the fork can still
  settle that fork, unless the accepted chain already carries a settle (rule 1). Removing a passkey before
  any fork revokes it fully.

  Rules 1 and 2 below are one pass over each chain, decoding only. Both chains have verified, and the
  listings below f are read once, so the cost doesn't grow with how many settles a push carries.
  1. `Fork` if the accepted chain carries, at or after f, a `settle` by a recovery that settles from
     before f, whichever fork it names. The first settle wins: that settle endorsed the accepted branch
     through its own entry, so no push rewinds it. That holds for the branch it discarded, for a sibling
     with a fresh entry at its fork, and for a fork below the one it named.
  2. `Settled(state, f, discarded branch)` if the pushed chain carries, at or after f, a `settle` naming f and
     the accepted entry's hash at f, by a recovery that settles from before f.
  3. `ConflictBelowHead(f, envelope hash, signer)` if the pushed entry at f is signed by a device key the
     accepted chain removed: whoever holds it is writing at a seq the accepted branch already settled
     without it. A settle is checked first, because a removal at f can't be told from a concurrent offline
     write, and a settle needs a passkey listed before f, which the holder of a removed device doesn't have.
  4. `Fork(f, held branch, pushed branch)` otherwise, each branch as its envelope hashes from f on.

  f = 0 means the two chains share no genesis: another account's chain, or the same device key starting a
  new one. No recovery is listed below 0 and `forkseq` is at least 1, so nothing settles it: the result is
  `ConflictBelowHead(0, ...)` when the accepted chain removed the genesis device, else `Fork(0, ...)`. A host
  that looked a chain up by account id should check the pushed chain's account id before judging it.

The domain takes the pushed chain only on `Extended` or `Settled`. `Settled` is the one lawful rewind: the
domain replaces its accepted chain with the pushed one. The discarded branch pushed back afterwards is a
`Fork`, never a rewind, whatever settle it carries (rule 1). A reader that caches chains
(`HttpAccountChainSource`, spec/key-history.md) is to judge each fetched chain against its cache the same
way, in place of its plain rewind rule; that switch is the second part of bam.protocol#252.

### chainRef

A certificate that speaks for a key in the chain says which entry listed that key with `chainRef`, a
critical X.509 extension (threeheadz-tracker#45, "SKIP certificates"; socialkeyinfrastructure.io#75,
rules 2 and 3):

- **OID:** `1.3.6.1.4.1.64015.1.1`, under the Three Headz IANA private enterprise number 64015 (see
  [`oids.md`](oids.md)). A 2.25 UUID arc was tried first and refused: Windows' certificate API can't
  carry an arc above 2^64 − 1.
- **Critical:** always. A certificate without exactly one `chainRef` extension, or with one not marked
  critical, has no chain reference.
- **Value:** the DER of

  ```
  ChainRef ::= SEQUENCE {
    accountId     OCTET STRING (SIZE (32)),  -- the account id's 32 bytes
    seq           INTEGER (0..9007199254740991),
    envelopeHash  OCTET STRING (SIZE (32))   -- SHA-256 of that entry's envelope
  }
  ```

  Strict DER: minimal lengths, a minimal integer, nothing after the sequence. Anything else is refused.

A device certificate's `chainRef` names the `genesis` or `add-device` entry that added its device key.
A process certificate, issued by a request key, names the same entry: a request key has no entry of its
own, but is listed beside its device key.

**Resolving.** `ResolveChainRef(chainRef, fingerprint, role)` answers, checking in this order:
1. `WrongAccount`: the account id isn't this chain's;
2. `NoSuchEntry`: the chain has no entry at that seq;
3. `HashMismatch`: that entry's envelope hash differs;
4. `KeyNotListedThere`: the chain never listed the key, listed it at another seq, or listed it in the
   other role (a request key named as a device key, or the reverse);
5. otherwise `Resolved`.

Resolving says where the key was listed, not whether it's still current: that is `KeyStatusAt`'s
answer, and #75's rule 5 applies it.

**Verifying.** Because `chainRef` is critical, a stock X.509 path builder refuses every certificate
that carries it. OpenSSL reports `X509_V_ERR_UNHANDLED_CRITICAL_EXTENSION`. .NET's `X509Chain.Build`
reports `HasNotSupportedCriticalExtension`, and on Windows also `InvalidExtension`, for that element.
This holds on Windows, Linux and Android alike. It is intended: a reader that doesn't understand
`chainRef` must not trust the certificate.

The account chain is the root (threeheadz-tracker#45): there is no root certificate. A device
certificate is self-issued by its device key. A process certificate is signed by the request key,
which has no certificate at all, so no X.509 path exists for it, and a path builder reports
`PartialChain` without ever checking its signature. A verifier therefore anchors each certificate in
the chain, not in a platform trust store.

**For every certificate,** first:
1. **Check its critical extensions against an allow-list**, by reading the extensions themselves,
   never by inferring them from a chain status. The allow-list is `basicConstraints` (2.5.29.19),
   `keyUsage` (2.5.29.15), `extKeyUsage` (2.5.29.37) and `chainRef`. Each allow-listed extension must
   parse as its type. A certificate with any other critical extension, or one that doesn't parse, is
   refused.
2. **Read `chainRef`** with `FromCertificate`. A certificate without exactly one critical `chainRef`
   is refused.

**A device certificate** is then accepted only if:
3. `ResolveChainRef(chainRef, fingerprint of the certificate's own subject key, Device)` answers
   `Resolved`;
4. its self-signature verifies under its own subject key, and it is valid at the time the signature
   is judged at (#75's reference time). With .NET, build it with `CustomRootTrust` holding exactly
   that certificate, no other trust, and `VerificationTime` set to that time. The result may carry only
   `HasNotSupportedCriticalExtension`, with or without `InvalidExtension`, or OpenSSL's
   `X509_V_ERR_UNHANDLED_CRITICAL_EXTENSION`. Any other status (`NotSignatureValid`,
   `NotTimeValid`, `UntrustedRoot`, `PartialChain`, anything) is a refusal.

**A process certificate** gets no platform path build. It is accepted only if:
3. the entry `chainRef` names lists a request key, and `ResolveChainRef(chainRef, that request key's
   fingerprint, Request)` answers `Resolved`. The key comes from the entry, never from the
   certificate or the claim being checked;
4. its signature verifies directly under that request key (for example BouncyCastle's
   `X509Certificate.Verify` with the key's SPKI). This check is what proves the entry's key issued it;
5. its own fields hold: `basicConstraints` is absent or has CA false, `notAfter` is at most 24 hours
   after `notBefore`, and the time the signature is judged at lies between them.

**Then, for both kinds:** apply `KeyStatusAt` after `Resolved` (#75 rule 5). The chain statuses
above are never tolerated in general, and `PartialChain` and `UntrustedRoot` are never tolerated at
all.

### Refusal codes

The codes are:
- `EmptyChain`, `TooManyEntries`, `EnvelopeTooLarge`, `MalformedEnvelope`, `MalformedEntry`;
- `SeqOutOfOrder`, `WrongAccount`, `BadPrev`;
- `SignerNotCurrent`, `RequestKeyCannotSign`, `WrongSignatureKind`, `NonCanonicalSignature`, `BadSignature`;
- `WrongLevel`;
- `SoftwareKeyCannotAddDevice`, `SoftwareKeyCannotRemoveHardware`, `KeyAlreadyListed`, `UnknownKey`, `WouldLoosenRemoval`;
- `RecoveryAlreadyListed`, `UnknownRecovery`, `DomainAlreadyLinked`, `DomainNotLinked`;
- `SoftwareKeyCannotChangeRecovery`, `UnsupportedRecoveryKey`;
- `RpIdNotAllowed`, `OriginNotAllowed`, `BadAssertion`, `RpTagMismatch`;
- `PasskeyCannotSign`, `PasskeyCannotRemoveLastDevice`;
- `BadSettle`;
- `AddedKeyDidNotConsent`;
- `NotYetSupported`.

A refusal of the whole chain (`EmptyChain`, `TooManyEntries`) reports seq -1. Every other refusal
reports the position (0-based) of the entry refused in the chain it was given. For an entry that passed
the seq check, that is its seq; for `SeqOutOfOrder` it is where the entry sits, not the seq it claims.

A host returns the code and logs it with the account id's first characters and the seq, never the
payload.
