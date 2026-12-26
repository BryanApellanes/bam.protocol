using System.Runtime.CompilerServices;

// bam.protocol's content signatures and compact JWS share the account chain's text helpers (AccountKeyText); they moved
// here with the chain (bam.protocol#333) and stay internal.
[assembly: InternalsVisibleTo("bam.protocol")]
