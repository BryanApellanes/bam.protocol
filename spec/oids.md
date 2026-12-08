# Object identifiers

Every OID bam defines sits under the Three Headz IANA private enterprise number, 64015
(`1.3.6.1.4.1.64015`; code: `ThreeHeadzPen` and `ThreeHeadzPenOidProvider` in `Bam.Protocol.Profile`).
Each arc fits in 64 bits, which Windows' certificate API needs; 2.25 UUID arcs don't, so bam never uses
them.

An arc, once assigned here, is never reused or given another meaning. Add new arcs below the last one.

| OID | Name | Meaning | Spec |
|---|---|---|---|
| `1.3.6.1.4.1.64015` | (the PEN itself) | Already used as the `otherName` type in the subject alternative name that `CustomFieldProvider` writes. Nothing new goes on the bare arc. | — |
| `1.3.6.1.4.1.64015.1` | certificate extensions | Holds the X.509 extensions bam defines. | — |
| `1.3.6.1.4.1.64015.1.1` | `chainRef` | Critical extension: which account key chain entry listed the certificate's key. | [account-key-chain.md](account-key-chain.md#chainref) |
