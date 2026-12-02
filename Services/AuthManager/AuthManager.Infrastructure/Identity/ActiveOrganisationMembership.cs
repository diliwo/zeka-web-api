using AuthManager.Application.Authorization;
using AuthManager.Core.Enums;
using AuthManager.Core.Organisations;
using AuthManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthManager.Infrastructure.Identity;

public sealed class ActiveOrganisationMembership(AuthDbContext database)
    : IActiveOrganisationMembership, ICaseWorkerMembershipDirectory
{
    public Task<bool> ExistsAsync(Guid organisationId, Guid membershipId, CancellationToken cancellationToken,
        bool requireActive = true) =>
        database.OrganisationMemberships.AsNoTracking().AnyAsync(m => m.Id == membershipId
            && m.OrganisationId == organisationId && (!requireActive || m.Status == MembershipStatus.Active), cancellationToken);

    public Task<CaseWorkerCandidate[]> ListAsync(Guid organisationId, CancellationToken cancellationToken) =>
        ActiveProfiles(organisationId).OrderBy(profile => profile.LastName).ThenBy(profile => profile.FirstName)
            .ThenBy(profile => profile.MembershipId)
            .Select(profile => new CaseWorkerCandidate(profile.MembershipId, profile.FirstName + " " + profile.LastName))
            .ToArrayAsync(cancellationToken);

    public Task<CaseWorkerProfile?> ReadAsync(Guid organisationId, Guid membershipId, CancellationToken cancellationToken) =>
        ActiveProfiles(organisationId).SingleOrDefaultAsync(profile => profile.MembershipId == membershipId, cancellationToken);

    private IQueryable<CaseWorkerProfile> ActiveProfiles(Guid organisationId) =>
        from membership in database.OrganisationMemberships.AsNoTracking()
        join user in database.Users.AsNoTracking() on membership.UserId equals user.Id
        where membership.OrganisationId == organisationId && membership.Status == MembershipStatus.Active
            && user.Status == UserStatus.Active && user.UserName != null
        select new CaseWorkerProfile(membership.Id, user.FirstName, user.LastName, user.UserName!);
}
