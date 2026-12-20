# Content signature

A content signature lets anyone check, later and without asking a server, that a post, a photo or a
video came from an account, and when (bam.protocol#122, part of threeheadz-tracker#55). It is signed
by a short-lived **process key**, whose certificate leads back through the person's device to their
[account key chain](account-key-chain.md). The key structure is socialkeyinfrastructure.io#75's design,
whose section "SKIP certificates" of threeheadz-tracker#45 is normative; this file adds the bytes.

This file is the wire format. Every implementation produces and reads the same bytes: C# in
`Bam.Protocol.ContentSignatures` (bam.protocol), and the clients in bam.js and bam.py. The vectors in
[`vectors/content-signature.json`](vectors/content-signature.json) pin it, and are written by
`vectors/tools/generate.py`, independently of the C# code. They cover the detached form and the
inline text form, including inline texts that must not be split (a last line that only resembles the
prefix) and inline signatures that must be refused (padding, white space inside the base64url, a
non-zero final group).

**Version:** `BAM-CONTENT-1`, the payload tag, and `BAMCSE1`, the envelope magic. A change to either
is a new version; a reader refuses a version it doesn't know.

**Status:** the envelope, the payload and rule 1 below are defined, implemented and tested here.
The certificate rules (2, 3 and 6) are socialkeyinfrastructure.io#77's, and the chain rules (4 and 5),
the `chainRef` codec and the `BAM-RECEIPT-1` receipt are bam.protocol#103's. This file names where each
is checked but doesn't redefine them.

## What is signed

The signature covers the content's exact bytes, through their SHA-256, never a re-encoding of them.

- **Text** is the UTF-8 bytes exactly as published. Nothing is normalised: not Unicode form, not line
  endings, not trailing white space. A client signs the bytes it posts and a verifier hashes the bytes
  it was given. A post that a platform reformats no longer verifies, which is the point: what was
  signed is exactly what is shown.
- **Images and video** are the file's bytes, metadata included. A recompressed, resized or
  re-encoded copy is different bytes and doesn't verify: the result is `ContentMismatch`, which says
  only that this file isn't the signed one, not that anything was forged.

Hashing a canonical rendering instead (decoded pixels, a perceptual hash) would let a recompressed copy
verify, but it would tie every implementation to one image decoder, and two different images could
share a rendering hash. Version 1 doesn't. A later version can add a signed "derived from" statement by
whoever re-encodes, naming the original's hash, which is the approach C2PA manifests take.

## Payload

A payload is a [`TaggedPayload`](../../bam.encryption/bam.encryption/DeviceKeys/TaggedPayload.cs) with
the tag `BAM-CONTENT-1`: UTF-8 text, the tag, then one `key:value` field per line, joined by a line
feed, with no line feed at the end, under the field rules of the [account key chain](account-key-chain.md)
(no control characters, no U+2028 or U+2029). The fields come in this order, and no others:

| Field | Value |
|---|---|
| `account` | The account id: 64 lowercase hex digits, the fingerprint of the chain's genesis device key. |
| `type` | The content's media type: lowercase `type/subtype`, no parameters, 3 to 127 bytes, with exactly one `/`, and otherwise only the characters `a` to `z`, `0` to `9`, and these nine, listed one by one: `!` `#` `$` `&` `-` `^` `_` `.` and `+` (RFC 6838's restricted-name characters, lowercase). The type and the subtype each start with a letter or a digit, so neither is empty. `text/*` content is UTF-8. |
| `length` | The content's length in bytes: a decimal integer, no sign, no leading zero (`0` is itself), at most 2^53 - 1. |
| `sha256` | SHA-256 of the content's bytes: 64 lowercase hex digits. |
| `signed` | When the signer says it signed: Unix seconds, a decimal integer as `length`. Only asserted by the signer (see [Time](#time)). |

A payload with a field missing, out of order, repeated or unknown, a value outside its rule, or bytes
that aren't its one encoding is refused as `MalformedPayload`.

## Envelope

An envelope carries the signature, and the certificates a verifier needs, apart from the content:

```
"BAMCSE1"  (7 ASCII bytes)
kind       (1 byte: 1 = process key)
parts      (each: 4-byte big-endian length, then that many bytes)
```

Kind 1 has four parts, then any number of receipts:
1. the payload;
2. the process key's DER ECDSA signature over the payload (P-256, SHA-256), strict DER with a low S, as
   the account key chain's DER envelope requires (`NonCanonicalSignature` otherwise);
3. the process certificate: exactly one DER X.509 certificate, byte for byte;
4. the device certificate: exactly one DER X.509 certificate, byte for byte;
5. zero or more `BAM-RECEIPT-1` receipts (bam.protocol#103), each the bytes of one receipt envelope.

Parts 3 and 4 are never PEM, BER, a bundle, or a certificate followed by other bytes. Which
strictness is whose:
- **The verifier's:** the certificate's outer structure is DER: the `Certificate` `SEQUENCE`, the
  `tbsCertificate` header, `signatureAlgorithm` and `signatureValue`, each with a minimal definite
  length, and nothing after the certificate. The certificate is signed with ecdsa-with-SHA256
  (1.2.840.10045.4.3.2) and its parameters are absent: `signatureAlgorithm` is exactly
  `30 0A 06 08 2A 86 48 CE 3D 04 03 02`, and `tbsCertificate.signature`, read flat past the version and
  the serial number, is the same bytes. The verifier reads those elements one level deep, without
  recursing, then loads the certificate and requires what it loaded to be exactly the part's bytes. So
  every verifier, and every step of one, reads the same certificate.
- **The certificate rules':** DER inside `tbsCertificate` (names, validity, the key, the extensions),
  and the issuer's signature in `signatureValue`, a DER ECDSA-Sig-Value, checked as the certificate
  verifier checks any certificate.

A part comes from anyone, so it never goes to a recursive ASN.1 parser: a part nested to its
65 536-byte limit exhausts the stack of one.

A content signature is identified by its payload, never by its envelope's bytes: ECDSA signatures,
the certificates' included, are malleable, so two envelopes can carry the same signed payload.

The signature covers the payload alone. Receipts are added after signing, by a domain that received
the content, so attaching one doesn't change what the signer signed.

**Limits.**
- An envelope is at most 262 144 bytes. A longer one is refused as `EnvelopeTooLarge` before anything
  in it is read.
- Every part, receipts included, is 1 to 65 536 bytes, and there are at most 8 receipts (12 parts).
- An envelope with the wrong magic, an unknown kind, a part declared longer than 65 536 bytes, an empty
  part, a part cut short, fewer than four parts, more than twelve, or bytes after the last part is
  refused as `MalformedEnvelope`.

**Carrying it.**
- **Detached:** the envelope's bytes as a file named for the content plus `.bamsig`
  (`photo.jpg.bamsig`).
- **Inline, for text:** the post, then a line feed, then the line `bam-signature:` followed by the
  envelope in base64url without padding.
  - A verifier looks only at the text after the last line feed. If that line starts with exactly
    `bam-signature:` (lowercase, no space before it), the verifier removes that line feed and
    everything after it, and hashes what is left. Otherwise the text has no inline signature.
  - After the prefix comes the base64url, then optionally spaces, tabs or a carriage return, which are
    ignored. The base64url is decoded strictly: only `A-Z`, `a-z`, `0-9`, `-` and `_`, no padding, no
    white space inside it, and a final group whose unused bits are zero. Anything else is
    `MalformedEnvelope`.
  - A signing client should post text with LF line endings (a browser textarea always gives LF), and
    the host must store and serve the posted bytes unchanged, or the hash won't match.
  - A post whose own text ends with a line starting `bam-signature:` is signed with the detached form
    instead.
- Embedding in an image's or video's own metadata (EXIF, XMP, an MP4 box) is not part of version 1: an
  editor that rewrites metadata would break it, and a detached file is enough to start.

## Time

`signed` is chosen by whoever holds the key. So the **reference time** a verifier uses is the receipt
time of a trusted domain's `BAM-RECEIPT-1` for this payload, when the envelope carries one that
verifies and is bound to the SHA-256 of the payload's bytes (part 1); otherwise it is `signed`, and the result says the time is only asserted by the signer
(socialkeyinfrastructure.io#75, "Signing time").

## Verifying

Given the content's bytes, the envelope, and the signer's account key chain:

1. **The envelope and payload decode** (`MalformedEnvelope`, `EnvelopeTooLarge`, `MalformedPayload`).
2. **The content matches:** its length is `length` and its SHA-256 is `sha256` (`ContentMismatch`).
   The content type is reported, not checked against the bytes.
3. **The signature verifies** against the public key in the process certificate
   (`NonCanonicalSignature`, `BadSignature`). This is #75's rule 1. A process certificate that isn't
   exactly one DER X.509 certificate with the canonical P-256 key fails here as `BadSignature`: there
   is no key the signature could verify under.
   - **The account is the certificate's.** The process certificate's critical `chainRef` must name the
     payload's `account`. A `chainRef` naming another account, or none, is `AccountMismatch`. A key
     valid for one account can't sign as another, whatever the certificate rules do next.
   - The device certificate part that isn't exactly one DER certificate is refused before step 4 as
     `CertificateRefused` with the code `MalformedCertificate`.
4. **The certificates and the chain** check under #75's rules 2 to 6, at the reference time, with the
   receipts this envelope carries: the process certificate's issuer, validity and `chainRef`; the
   device certificate; the chain from genesis; the keys' status at the head; the account the verifier
   means to trust. Their codes are the certificate verifier's and the chain verifier's.
   - **The chain is the host's level.** The chain verifier runs at the level the host serves, so content
     signed under a chain of another level (a test chain's keys, on prod) is refused with the chain
     verifier's `WrongLevel` (bam.protocol#235).
   - **The chain is the payload's account's.** The chain checked is the one for the account the payload
     names, which the process certificate's `chainRef` already named. A device certificate whose
     `chainRef` names another account is `WrongAccount`.
   - **A receipt is for this payload.** A receipt counts toward the reference time only when it is
     bound to the SHA-256 of this envelope's payload bytes (part 1), not the content's hash: the payload
     fixes the account, the type and the length as well as the content. A receipt for another payload
     never sets the time.
   - **Which certificate is which** comes from its place in the envelope, never from the certificate:
     part 3 is checked only as a process certificate and part 4 only as a device certificate, under the
     `chainRef` rule in [account-key-chain.md](account-key-chain.md#chainref). A device certificate
     placed in part 3 is held to the process-certificate profile (issued by the request key, not a
     certificate authority, valid for at most 24 hours) and is refused; so is each certificate in the
     vectors' `processCertificatesRefused`.
   - `KeyStatusAt` is asked about the key that resolved: the device certificate's subject key, and for
     the process certificate the request key read from the chain entry its `chainRef` names.
   - A platform build of the device certificate uses no store but that certificate: nothing in
     `ExtraStore`, and no network fetch of issuers or revocation.

bam.protocol offers one entry point that runs steps 1 to 3 and then calls the certificate and chain
rules of step 4 through an interface the caller supplies, so the C# verifier, and the bam.js and bam.py
ports that mirror it, have one place to start.

bam.protocol's interface for step 4 is `IContentCertificateRules`. Its implementation, with the
certificate verifier's codes, is socialkeyinfrastructure.io#77's.

The result names the first step that failed, never a bare false. On success it carries the account id,
the content type, the reference time and whether that time came from a receipt or only from the signer.

### Refusal codes
- `MalformedEnvelope`, `EnvelopeTooLarge`, `MalformedPayload`;
- `ContentMismatch`;
- `NonCanonicalSignature`, `BadSignature`;
- `AccountMismatch`;
- then `CertificateRefused`, carrying the certificate and chain verifiers' own codes, or
  `MalformedCertificate` for a device certificate part that isn't exactly one DER certificate.
