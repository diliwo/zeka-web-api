using MediatR;
using Zeka.Extensions.MultiTenancy.Abstractions;

namespace ClientManagement.Application.Common.Authorization;

public interface ICaseWorkerProjectionRead
{
    Task<bool> IsActiveAsync(Guid organisation, Guid membershipId, long projectionVersion, CancellationToken cancellationToken);
}

[RequiresTenantPermission("Clients.ManageAssignments")]
public sealed record CaseWorkerActivationStatus(Guid MembershipId, long ProjectionVersion) : IRequest<bool>;

public sealed class CaseWorkerActivationStatusHandler(IStaffMembershipLink memberships,
    ICaseWorkerProjectionRead projections, ITenantContextAccessor tenant) : IRequestHandler<CaseWorkerActivationStatus, bool>
{
    public async Task<bool> Handle(CaseWorkerActivationStatus request, CancellationToken cancellationToken)
    {
        var organisation = tenant.Current.OrganisationId.Value;
        if (!await memberships.VerifyAsync(organisation, request.MembershipId, requireActive: true, cancellationToken))
            throw new TenantAccessException(AccessFailure.Denied);
        return await projections.IsActiveAsync(organisation, request.MembershipId, request.ProjectionVersion, cancellationToken);
    }
}
