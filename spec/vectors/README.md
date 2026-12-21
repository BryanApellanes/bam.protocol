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
| `account-key-chain.json` | The [account key chain](../account-key-chain.md) (bam.protocol#103): a ten-entry dev chain (genesis carries `level:dev`, bam.protocol#235; verify it and its refused chains expecting `dev`) with each payload, envelope and hash, the state it folds to, chains a verifier refuses with their code and seq, and malformed payloads and envelopes. Read by `bam.protocol.tests/Tests/Unit/Accounts/AccountKeyChainVectorsShould.cs`. For this file the generator is a second encoder and signer, not a second verifier: the bytes, hashes and state come from it independently, but each refused chain's code and seq are stated by hand. |
| `content-signature.json` | [Content signatures](../content-signature.md) (bam.protocol#122): a device certificate and a process certificate for device b of `account-key-chain.json`, signed text, image and empty content, contents and envelopes refused with their code, malformed payloads and envelopes, the inline text form (signed, not signed, refused), and process certificates the certificate rules refuse (socialkeyinfrastructure.io#77). Read by `bam.protocol.tests/Tests/Unit/ContentSignatures/ContentSignatureVectorsShould.cs`. The generator writes its own X.509 DER, so the certificates don't come from .NET either. |
| `key-history.json` | [Key history](../key-history.md) documents (bam.protocol#124) over heads 0, 1, 7, 8 and 9 of the `account-key-chain.json` chain (genesis, a rotation, a retired key, a `mark-compromised` that narrows it, a compromised key), documents a dev reader refuses with their `AccountChainLookupRefusal` code (invalid UTF-8 as `documentBase64`), and a forked document a reader that verified heads 7 to 9 refuses as `Rewound`. Read by `bam.protocol.tests/Tests/Unit/Accounts/KeyHistoryVectorsShould.cs`. The generator projects the key lines itself; each refused document's code is stated by hand. |
| `sealed-session.json` | Sealed frames ([`../sealed-frames.md`](../sealed-frames.md), bam.protocol#116): session transcripts, their signatures, the shared secret and the two frame keys. Sessions a client must refuse. |
| `sealed-frames.json` | Sealed frames: frames in both directions with their nonce, associated data and ciphertext. Frames a receiver must refuse. |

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
