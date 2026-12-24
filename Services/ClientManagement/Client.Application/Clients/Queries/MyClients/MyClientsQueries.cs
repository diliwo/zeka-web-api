using ClientManagement.Application.Clients.Queries.GetBeneficiaryIdentity;
using ClientManagement.Application.Common.Authorization;
using MediatR;

namespace ClientManagement.Application.Clients.Queries.MyClients;

public interface IMyClientsAssignmentReads
{
    bool IsConfigured { get; }

    Task<MyClientsPageDto> PageAsync(int offset, CancellationToken cancellationToken);
    Task<MyClientContactsDto?> ContactsAsync(int beneficiaryId, CancellationToken cancellationToken);
    Task<BeneficiaryIdentityDto?> IdentityAsync(int beneficiaryId, CancellationToken cancellationToken);
    Task<MyClientCaseHistoryDto?> CaseHistoryAsync(int beneficiaryId, CancellationToken cancellationToken);
}

public interface IMyClientsReadSnapshot
{
    Task<T> ExecuteReadSnapshotAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken);
}

[RequiresTenantPermission("Clients.ViewAll", "Clients.ViewAssigned")]
public sealed record GetMyClientsPageQuery(int Page) : IRequest<MyClientsPageDto>;

[RequiresTenantPermission("Clients.ViewAll", "Clients.ViewAssigned")]
public sealed record GetMyClientContactsQuery(int BeneficiaryId) : IRequest<MyClientContactsDto?>;

[RequiresTenantPermission("Clients.ViewAll", "Clients.ViewAssigned")]
public sealed record GetMyClientCaseHistoryQuery(int BeneficiaryId) : IRequest<MyClientCaseHistoryDto?>;

public sealed class MyClientsQueryHandler(IMyClientsAssignmentReads reads)
    : IRequestHandler<GetMyClientsPageQuery, MyClientsPageDto>,
      IRequestHandler<GetMyClientContactsQuery, MyClientContactsDto?>,
      IRequestHandler<GetMyClientCaseHistoryQuery, MyClientCaseHistoryDto?>
{
    public Task<MyClientsPageDto> Handle(GetMyClientsPageQuery request, CancellationToken cancellationToken)
    {
        if (!MyClientsPagination.TryGetOffset(request.Page, out var offset))
            throw new ArgumentOutOfRangeException(nameof(request), "Invalid My clients page.");
        return reads.PageAsync(offset, cancellationToken);
    }

    public Task<MyClientContactsDto?> Handle(GetMyClientContactsQuery request, CancellationToken cancellationToken) =>
        reads.ContactsAsync(request.BeneficiaryId, cancellationToken);

    public Task<MyClientCaseHistoryDto?> Handle(GetMyClientCaseHistoryQuery request,
        CancellationToken cancellationToken) => reads.CaseHistoryAsync(request.BeneficiaryId, cancellationToken);
}
