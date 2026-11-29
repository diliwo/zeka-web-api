using ClientManagement.Application.Clients.Queries.GetBeneficiaryIdentity;
using ClientManagement.Application.Clients.Queries.MyClients;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed partial class MyClientsAssignmentReads(ApplicationDbContext database,
    TenantTransactionExecutor transaction, TenantOperation operation, MyClientsSyntheticScope scope,
    TimeProvider clock, ILogger<MyClientsAssignmentReads> logger) : IMyClientsAssignmentReads
{
    public bool IsConfigured => scope.IsConfigured;

    public async Task<MyClientsPageDto> PageAsync(int offset, CancellationToken cancellationToken)
    {
        var visible = await VisibleAsync(null, cancellationToken);
        var rows = await visible.OrderBy(c => c.LastName).ThenBy(c => c.FirstName).ThenBy(c => c.Id)
            .Skip(offset).Take(MyClientsPagination.PageSize + 1)
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.BirthDate }).ToListAsync(cancellationToken);

        return new MyClientsPageDto(rows.Take(MyClientsPagination.PageSize)
            .Select(c => new MyClientListItemDto(c.Id, c.FirstName, c.LastName, DateOnly.FromDateTime(c.BirthDate)))
            .ToArray(), rows.Count > MyClientsPagination.PageSize);
    }

    public async Task<MyClientContactsDto?> ContactsAsync(int beneficiaryId, CancellationToken cancellationToken)
    {
        var visible = await VisibleAsync(beneficiaryId, cancellationToken);
        var row = await visible.Select(c => new
        {
            Street = EF.Property<string?>(c, "AddressStreet"),
            Number = EF.Property<string?>(c, "AddressNumber"),
            Postcode = EF.Property<string?>(c, "AddressPostalCode"),
            City = EF.Property<string?>(c, "AddressCity"),
            Country = EF.Property<string?>(c, "AddressCountry"),
            c.Phone,
            c.MobilePhone,
            c.Email
        }).SingleOrDefaultAsync(cancellationToken);

        if (row is null) return null;
        var address = row.Street is null && row.Number is null && row.Postcode is null
            && row.City is null && row.Country is null
            ? null
            : new MyClientAddressDto(row.Street, row.Number, row.Postcode, row.City, row.Country);
        return new MyClientContactsDto(address, row.Phone?.PhoneNumber, row.MobilePhone?.PhoneNumber,
            row.Email?.EmailAddress);
    }

    public async Task<BeneficiaryIdentityDto?> IdentityAsync(int beneficiaryId, CancellationToken cancellationToken)
    {
        var visible = await VisibleAsync(beneficiaryId, cancellationToken);
        return await visible.Select(c => new BeneficiaryIdentityDto(c.Id, c.LastName + " " + c.FirstName))
            .SingleOrDefaultAsync(cancellationToken);
    }

    private async Task<IQueryable<Client>> VisibleAsync(int? beneficiaryId, CancellationToken cancellationToken)
    {
        // Only explicitly sealed fixture intervals have UTC wall-value provenance.
        var instant = DateTime.SpecifyKind(clock.GetUtcNow().UtcDateTime, DateTimeKind.Unspecified);
        var worker = await RequireFixtureAsync(cancellationToken);
        var organisation = operation.OrganisationId;
        var active = database.SocialCases.AsNoTracking().Where(s => s.OrganisationId == organisation
            && !s.Softdelete && s.StartDate <= instant && (s.EndDate == null || instant < s.EndDate));
        var mine = active.Where(s => s.SocialWorkerId == worker);

        var clients = database.Clients.AsNoTracking()
            .Where(c => c.OrganisationId == organisation && !c.Softdelete && c.Id > 0);
        if (beneficiaryId is { } id)
            clients = clients.Where(c => c.Id == id);

        var candidates = clients.Where(c => mine.Any(s => s.ClientId == c.Id));
        if (await candidates.AnyAsync(c => active.Count(s => s.ClientId == c.Id) > 1, cancellationToken))
            TenantAccessDiagnostics.Observe(() => AssignmentOverlap(logger));
        return candidates.Where(c => active.Count(s => s.ClientId == c.Id) == 1);
    }

    private async Task<int> RequireFixtureAsync(CancellationToken cancellationToken)
    {
        var organisation = operation.OrganisationId;
        var expectedFingerprint = scope.Fingerprint(organisation);
        if (scope.Database is null || scope.DatabaseIdentity is null
            || expectedFingerprint is null || operation.MembershipId == Guid.Empty
            || !await transaction.MatchesMyClientsFixtureAsync(scope.Database, scope.DatabaseIdentity, cancellationToken))
            throw new TenantAccessException(AccessFailure.Unavailable);

        var actual = await transaction.ReadMyClientsFixtureFingerprintAsync(cancellationToken);
        if (!string.Equals(actual, expectedFingerprint, StringComparison.Ordinal))
            throw new TenantAccessException(AccessFailure.Unavailable);

        var membership = operation.MembershipId;
        var worker = await database.SocialWorkers.AsNoTracking()
            .Where(w => w.OrganisationId == organisation && w.OrganisationMembershipId == membership
                && w.Id > 0 && !w.Softdelete && w.ProjectionVersion > 0 && w.LastProjectionEventId != Guid.Empty)
            .Select(w => (int?)w.Id).SingleOrDefaultAsync(cancellationToken);
        return worker ?? throw new TenantAccessException(AccessFailure.Unavailable);
    }

    [LoggerMessage(EventId = 1704, Level = LogLevel.Warning, Message = "MY_CLIENTS_ASSIGNMENT_OVERLAP")]
    private static partial void AssignmentOverlap(ILogger logger);
}
