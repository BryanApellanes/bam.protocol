using System.Runtime.CompilerServices;

// BoundedResponseReader moved here with the OAuth client (bam.protocol#346); the rest of bam.protocol.client still reads
// its replies through it, and it stays internal.
[assembly: InternalsVisibleTo("bam.protocol.client")]
