namespace AuthManager.Application.Authorization;

public interface IActiveOrganisationMembership
{
    Task<bool> ExistsAsync(Guid organisationId, Guid membershipId, CancellationToken cancellationToken,
        bool requireActive = true);
}

public sealed record CaseWorkerCandidate(Guid MembershipId, string DisplayName);

public sealed record CaseWorkerProfile(Guid MembershipId, string FirstName, string LastName, string UserName);

public interface ICaseWorkerMembershipDirectory
{
    Task<CaseWorkerCandidate[]> ListAsync(Guid organisationId, CancellationToken cancellationToken);
    Task<CaseWorkerProfile?> ReadAsync(Guid organisationId, Guid membershipId, CancellationToken cancellationToken);
}
