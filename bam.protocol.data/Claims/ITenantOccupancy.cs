namespace Bam.Protocol.Claims;

/// <summary>
/// A read-only check of whether a tenant still holds people: members, admins, operators or pending acceptances
/// (bam.protocol#356). Onboarding asks it before it removes a tenant; the store that keeps memberships implements it.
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
    /// <param name="tenantId">The tenant to check; a well-formed id by <see cref="TenantIds.IsValid"/>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Whether the tenant is empty, holds people (with the counts), or couldn't be read.</returns>
    Task<TenantOccupancyResult> ReadAsync(string tenantId, CancellationToken cancellationToken = default);
}
