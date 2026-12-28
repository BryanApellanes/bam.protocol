namespace Bam.Protocol.Claims;

/// <summary>
/// A read-only check of whether a tenant still holds people: members, admins, operators or pending acceptances
/// (bam.protocol#356). Onboarding asks it before it removes a tenant; the store that keeps memberships implements it.
/// A pending acceptance is a person who accepted an invitation and is waiting for the owner's signature. An invitation
/// nobody has accepted isn't counted, and undo revokes it, so a tenant whose only people are open invitations reads as
/// <see cref="TenantOccupancyResult.Empty"/>.
/// </summary>
/// <remarks>
/// A caller deciding whether it may remove a tenant must treat <see cref="TenantOccupancyResult.Unreadable"/> as
/// <see cref="TenantOccupancyResult.HoldsPeople"/>: it fails closed, and only <see cref="TenantOccupancyResult.Empty"/>
/// lets a removal go ahead.
/// </remarks>
public interface ITenantOccupancy
{
    /// <summary>
    /// Reads whether the tenant still holds people. Never null, and never throws for an outage: an answer that can't be
    /// read is <see cref="TenantOccupancyResult.Unreadable"/>.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>An id for which <see cref="TenantIds.IsValid"/> is false gives
    /// <see cref="TenantOccupancyResult.Unreadable"/>, never <see cref="TenantOccupancyResult.Empty"/>.</description></item>
    /// <item><description>A well-formed id the store has no record of gives <see cref="TenantOccupancyResult.Empty"/>, so
    /// undo works when a run stopped after the claim and before the organization existed. The store answers
    /// <see cref="TenantOccupancyResult.Empty"/> only when it read successfully and found no rows; a failed or partial
    /// read is <see cref="TenantOccupancyResult.Unreadable"/>.</description></item>
    /// <item><description>A caller the store refuses gives <see cref="TenantOccupancyResult.Unreadable"/>.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="tenantId">The tenant to check. An id for which <see cref="TenantIds.IsValid"/> is false gives
    /// <see cref="TenantOccupancyResult.Unreadable"/>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Whether the tenant is empty, holds people (with the counts), or couldn't be read.</returns>
    Task<TenantOccupancyResult> ReadAsync(string tenantId, CancellationToken cancellationToken = default);
}
