using AuthManager.Application.Authorization;
using AuthManager.Core.Enums;
using AuthManager.Core.Organisations;
using AuthManager.Infrastructure.Identity.Models;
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

    public Task<CaseWorkerCandidate[]> ListAsync(Guid organisationId, CancellationToken cancellationToken) => (
        from membership in ActiveMemberships(organisationId)
        join user in ActiveUsers() on membership.UserId equals user.Id
        orderby user.LastName, user.FirstName, membership.Id
        select new CaseWorkerCandidate(membership.Id, user.FirstName + " " + user.LastName))
        .ToArrayAsync(cancellationToken);

    public Task<CaseWorkerProfile?> ReadAsync(Guid organisationId, Guid membershipId, CancellationToken cancellationToken) => (
        from membership in ActiveMemberships(organisationId)
        join user in ActiveUsers() on membership.UserId equals user.Id
        where membership.Id == membershipId
        select new CaseWorkerProfile(membership.Id, user.FirstName, user.LastName, user.UserName!))
        .SingleOrDefaultAsync(cancellationToken);

    private IQueryable<OrganisationMembership> ActiveMemberships(Guid organisationId) =>
        database.OrganisationMemberships.AsNoTracking()
            .Where(membership => membership.OrganisationId == organisationId && membership.Status == MembershipStatus.Active);

    private IQueryable<User> ActiveUsers() =>
        database.Users.AsNoTracking().Where(user => user.Status == UserStatus.Active && user.UserName != null);
}
