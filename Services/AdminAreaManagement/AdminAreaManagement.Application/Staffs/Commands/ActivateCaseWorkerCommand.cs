using AdminAreaManagement.Application.Common.Authorization;
using AdminAreaManagement.Core.Entities;
using AdminAreaManagement.Core.Interfaces;
using MediatR;
using Zeka.Extensions.MultiTenancy.Abstractions;

namespace AdminAreaManagement.Application.Staffs.Commands;

[RequiresTenantPermission("TeamConfiguration.ManageStaffProfiles")]
[NonRetryableTenantTransaction]
public sealed record ActivateCaseWorkerCommand(Guid MembershipId) : IRequest<long>;

public sealed class ActivateCaseWorkerHandler(IRepositoryManager repository, IStaffMembershipLink memberships,
    IStaffProjectionOutbox outbox, ITenantContextAccessor tenant) : IRequestHandler<ActivateCaseWorkerCommand, long>
{
    public async Task<long> Handle(ActivateCaseWorkerCommand request, CancellationToken cancellationToken)
    {
        var organisation = tenant.Current.OrganisationId.Value;
        // Auth validates the exact system Owner/Admin capability and the active target together.
        var profile = await memberships.ReadActivationProfileAsync(organisation, request.MembershipId, cancellationToken)
            ?? throw new TenantAccessException(AccessFailure.Denied);
        var staff = await repository.StaffMember.FindByMembershipAsync(organisation, profile.MembershipId, cancellationToken);
        if (staff is { Softdelete: false }) return staff.ProjectionVersion;

        Team? existingTeam = null;
        if (staff is null)
        {
            staff = StaffMember.EnableCaseWorker(profile.MembershipId, profile.FirstName, profile.LastName, profile.UserName);
        }
        else
        {
            if (staff.TeamId is { } teamId)
                existingTeam = repository.Team.Get(teamId) ?? throw new TenantAccessException(AccessFailure.Unavailable);
            staff.Softdelete = false;
            staff.AdvanceProjectionVersion();
        }

        outbox.Stage(staff, existingTeam);
        repository.StaffMember.Persist(staff);
        await repository.SaveAsync();
        return staff.ProjectionVersion;
    }
}
