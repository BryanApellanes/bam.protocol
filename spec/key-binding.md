# Key binding log

An account binds SSH and OpenPGP keys it holds elsewhere (a laptop, a YubiKey, a smartcard) by
signing entries with a Hardware device key. The log is a **set**, not a line: entries have no seq
or prev, so two phones writing offline can't fork it. Code: `Bam.Protocol.Accounts`
(`KeyBindingEntry`, `KeyBindingEntryCodec`, `KeyBindingLog`, `UnbindReceipt`). Design:
threeheadz-tracker#102, revision 7.1, §4.

## Entry

A `BAM-KEYBIND-1` payload, built with `TaggedPayload.Build`: the tag, then these lines in this
order, joined by `\n`, with no trailing newline.

| Line | Value |
|---|---|
| `account:` | the account id (64 hex) |
| `level:` | `dev`, `test` or `prod` |
| `op:` | `bind` or `unbind` |
| `kind:` | `ssh` or `openpgp` |
| `key:` | the bound key's blob, base64url; empty for an unbind |
| `fingerprint:` | lowercase hex SHA-256 of the blob. A reader computes it and refuses a bind whose line differs |
| `label:` | up to 64 code points, no control characters; empty for an unbind |
| `device:` | the signing device key's fingerprint |
| `devicekey:` | the signing device key's canonical SPKI, base64url; its fingerprint must be `device` |
| `proof:` | the possession proof, base64url; empty for an unbind |
| `nonce:` | 16 to 128 base64url characters, fresh on every entry |
| `replaces:` | for a re-signed bind, the hash of the bind it replaces; otherwise empty |
| `acknowledges:` | the unbinds this bind has seen, as hashes, ascending, comma-separated; may be empty |

An unbind carries only a fingerprint: its `key`, `label`, `proof`, `replaces` and `acknowledges`
are empty. A payload is accepted only if encoding what it parsed to gives the same bytes.

The envelope is the account key chain's DER envelope (`BAMAKE1`, kind 1). The signature must be
strict DER with a low S (`AccountKeyDerSignature`) and verify against `devicekey`. **An entry's
name is the SHA-256 of its payload**, so an altered signature can't make a second entry.

## Possession proof

The bound key signs `bind <kind> <level> <accountId> <fingerprint> <device> <nonce>`, where
`device` and `nonce` are the **origin** bind's (the first bind in a `replaces` chain). A proof
copied into another device's entry doesn't verify. Proofs are checked through
`IPossessionProofVerifier`, one per kind; a kind with no verifier fails closed. The SSH adapter
checks an SSHSIG signature with namespace `bam-keybind@whoiam.is` (bam.ssh#34).

## Unbind receipt

A publisher's acceptance of an unbind, signed with its host key, strict low-S DER over:

```
BAM-KEYBIND-RECEIPT-1
account:<account id>
level:<level>
unbind:<unbind hash>
publisher:<host name>
publisherkey:<host key fingerprint>
head:<publisher's chain head hash>
```

The tag is reserved in bam.encryption, so `UnbindReceipt.Payload` builds it, never
`TaggedPayload.Build`. Before a host key changes, the publisher re-issues every receipt it stores
under `next` (see [sealed-frames.md](sealed-frames.md), section 1). A receipt that doesn't verify
still honours its unbind, with a warning.

## What a publisher accepts

- A pushed entry's signer must be a **current** device key at the publisher's chain head, and
  Hardware (or StrongBox). Software keys can neither bind nor unbind.
- Prod binds wait for device attestation (bam.maui#116).
- An origin bind needs a proof that verifies. A **pushed** origin also needs a nonce no other origin
  carries. A **copied** origin is stored even when its nonce is taken by exactly one held origin,
  and even at a limit, so the publisher holds both
  and a reader voids both (rule 3); otherwise an old proof replayed at the publisher that lacked the
  original could stay live there. A re-signed bind must name a bind the publisher holds and carry
  exactly its key, proof and `acknowledges`.
- An unbind needs a bind of its fingerprint the publisher holds. A **pushed** unbind is refused as
  a duplicate when every such bind is already revoked, so each further pushed unbind needs a new
  bind first. A **copied** unbind is never a duplicate: two publishers that each took an unbind of
  the same key store each other's and converge.
- A copied entry (from the other publisher's sync) is stored even if its signer has since been
  removed. A copied unbind whose signer isn't listed needs its receipt.
- **Receipts are owed.** The publisher must hold a receipt for every unbind it accepts, pushed or
  copied. When an answer has `NeedsReceipt`, the publisher issues its own receipt and offers the
  unbind again with it; `UnbindsWithoutReceipt` lists any still owed. Without one, an unbind whose
  signer existed only on a branch that a settle later discards stops counting, and the key comes
  back.
- Limits: 512 entries per account and 32 origin binds per device. Binds that can never be live
  (signer compromised or not listed) don't count. Binds are refused before unbinds when the log is
  nearly full, and copied unbinds have a cap of their own (128). At most 4 receipts are kept per
  unbind; past that, a receipt that verifies replaces one that doesn't, and any other is dropped.
- A publisher stores where each entry came from (`StoredKeyBindingEntry`) and reloads with it, so
  the copied-unbind cap holds across a restart.
- A reader sets aside an envelope that doesn't open, a receipt that isn't well formed (including a
  signature over 72 bytes), and a receipt that doesn't match a held unbind's account and level, and
  judges the rest. A possession proof verifier returns false for a bad proof; if one throws, the proof
  counts as invalid.

## Which binds are live

At the reader's chain head, a bind B of fingerprint F is live when:

1. B's own signer is a current Hardware device key.
2. Every bind in B's `replaces` chain is known (an unknown hash fails closed), was signed by a
   Hardware device key the chain lists, and that key was never removed or marked as compromised.
   A signer that was only retired doesn't void B; that's what re-signing is for.
3. Each re-signed bind in the chain copies its target exactly, and the origin's proof verifies,
   with a nonce no other origin with a valid proof carries.
4. No honoured unbind of F exists that B's `acknowledges` doesn't name.

An unbind is **honoured** when its signer is listed on the chain with protection other than
software, or a receipt covers it. Unbinds can only take access away, so an unbind wins over a
concurrent bind that didn't see it, and nothing can discard an honoured unbind.

Not yet: a compromised signer's entries that carry a home-domain `BAM-RECEIPT-1` dated before the
compromise will count once bam.protocol#199 exists; until then they don't.
