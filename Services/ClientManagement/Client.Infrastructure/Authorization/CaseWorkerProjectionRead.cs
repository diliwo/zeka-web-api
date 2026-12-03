using ClientManagement.Application.Common.Authorization;
using ClientManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ClientManagement.Infrastructure.Authorization;

public sealed class CaseWorkerProjectionRead(ApplicationDbContext database) : ICaseWorkerProjectionRead
{
    public async Task<bool> IsActiveAsync(Guid organisation, Guid membershipId, long projectionVersion,
        CancellationToken cancellationToken)
    {
        var matches = await database.SocialWorkers.AsNoTracking()
            .Where(worker => worker.OrganisationId == organisation && worker.OrganisationMembershipId == membershipId)
            .Select(worker => new { worker.Softdelete, worker.ProjectionVersion, worker.LastProjectionEventId })
            .Take(2).ToArrayAsync(cancellationToken);
        if (matches.Length > 1)
            throw new TenantAccessException(AccessFailure.Unavailable);

        return matches is [{ Softdelete: false } candidate]
            && candidate.LastProjectionEventId != Guid.Empty && candidate.ProjectionVersion >= projectionVersion;
    }
}
