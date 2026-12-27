namespace Bam.Protocol.Claims;

/// <summary>
/// One mark on a <see cref="NameClaim"/>: what was marked, by whom and when.
/// </summary>
/// <param name="Mark">The mark.</param>
/// <param name="MarkedBy">The calling service that wrote the mark, as identified by its pinned key.</param>
/// <param name="AcceptanceId">The acceptance the mark belongs to; set for <see cref="NameMark.Member"/> and null
/// otherwise.</param>
/// <param name="MarkedUtc">When the mark was written, in UTC.</param>
public sealed record NameMarkEntry(NameMark Mark, string MarkedBy, string? AcceptanceId, DateTime MarkedUtc);
