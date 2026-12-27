# bam.protocol.access

A signed access directory of groups, members and grants (bam.protocol#242; design: threeheadz-tracker#70). The format
and rules are in [spec/access-directory.md](../spec/access-directory.md).

- **Records:** `GroupRecord`, `MemberRef` (`account:`, `actor:handle@fingerprint`, `group:`), `ResourceName`
  (`bam://<product>/...` and `bam://*`), `Grant`.
- **Statements:** `AccessChange` and `AccessStatement`, their strict `AccessStatementCodec` (tag `BAM-ACCESS-1`), the
  `AccessEnvelope` and its codec, and `AccessStatementSigner`.
- **Log:** `AccessStatementLog` verifies a log from genesis and appends to it. Genesis must be signed by the owner the
  host expects (its owner pin), and an empty log is refused. Each statement must be signed by a key that manages the
  group it changes; a grant or revoke also needs `Write` on the resource. An append whose `time` is more than 5
  minutes ahead of the host's clock is refused.
- **Directory:** `AccessDirectory` is the verified projection. `LevelFor(principals, resource)` gives the highest level
  granted to the principals' groups, transitively, on the resource or above it; `Denied` when there's none.
- **Source:** `FileAccessDirectorySource` (dev and test only) re-reads the log file every 30 seconds, re-verifying only
  when its bytes changed. It fails closed at once on a log that doesn't verify, content that can't be decoded, or a
  rollback (remembered past the grace period, though not across a restart), and on an unreadable file after the
  10-minute grace period.

- **Names:** `ResourceNamer` names what a check is about: the product, a service operation from the resolved
  `MethodInfo` (`bam://<product>/service/<Type>/<Method>`), a command, or a route.

Coming in the next change for #242: the principal resolver (including verified OIDC access tokens) and
`DirectoryActorAccessPolicy` with the owner-pin fallback.

## Signing a statement

```csharp
AccessStatementLog log = AccessStatementLog.Load(AccessLogFile.Read(path), AccessDirectoryLevel.Dev, ownerFingerprint).Log!;
string signer = AccessStatementSigner.FingerprintOf(ownerKey);
AccessStatement next = log.Next(AccessChange.AddMember("bambot/operators", MemberRef.Actor("ci", ciFingerprint)), signer, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
AccessVerification result = log.Append(AccessStatementSigner.Sign(next, ownerKey));
AccessLogFile.Write(path, log.Envelopes);
```
