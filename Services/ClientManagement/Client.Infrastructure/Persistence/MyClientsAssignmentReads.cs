using ClientManagement.Application.Clients.Queries.GetBeneficiaryIdentity;
using ClientManagement.Application.Clients.Queries.MyClients;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed partial class MyClientsAssignmentReads(ApplicationDbContext database,
    TenantTransactionExecutor transaction, TenantOperation operation, MyClientsSyntheticScope scope,
    TimeProvider clock, ILogger<MyClientsAssignmentReads> logger,
    BeneficiaryCreationSyntheticScope creationScope, BeneficiaryCreationStore creation) : IMyClientsAssignmentReads
{
    public bool IsConfigured => scope.IsConfigured || creationScope.IsConfigured;

    public async Task<MyClientsPageDto> PageAsync(int offset, CancellationToken cancellationToken)
    {
        var visible = await VisibleAsync(null, cancellationToken);
        var rows = await visible.OrderBy(c => c.LastName).ThenBy(c => c.FirstName).ThenBy(c => c.Id)
            .Skip(offset).Take(MyClientsPagination.PageSize + 1)
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.BirthDate }).ToListAsync(cancellationToken);

        return new MyClientsPageDto(rows.Take(MyClientsPagination.PageSize)
            .Select(c => new MyClientListItemDto(c.Id, c.FirstName, c.LastName, c.BirthDate is { } dob ? DateOnly.FromDateTime(dob) : null))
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
            c.Email,
            c.AddressBox,
            c.EmailAddresses,
            c.PhoneNumbers,
            c.GenderIdentity,
            c.Pronouns
        }).SingleOrDefaultAsync(cancellationToken);

        if (row is null) return null;
        var address = row.Street is null && row.Number is null && row.Postcode is null
            && row.City is null && row.Country is null && row.AddressBox is null
            ? null
            : new MyClientAddressDto(row.Street, row.Number, row.Postcode, row.City, row.Country) { Box = row.AddressBox };
        return new MyClientContactsDto(address, row.Phone?.PhoneNumber, row.MobilePhone?.PhoneNumber,
            row.Email?.EmailAddress)
        {
            Emails = row.EmailAddresses, PhoneNumbers = row.PhoneNumbers,
            Gender = row.GenderIdentity, Pronouns = row.Pronouns
        };
    }

    public async Task<BeneficiaryIdentityDto?> IdentityAsync(int beneficiaryId, CancellationToken cancellationToken)
    {
        var visible = await VisibleAsync(beneficiaryId, cancellationToken);
        return await visible.Select(c => new BeneficiaryIdentityDto(c.Id, c.LastName + " " + c.FirstName))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<MyClientCaseHistoryDto?> CaseHistoryAsync(int beneficiaryId, CancellationToken cancellationToken)
    {
        var visible = await VisibleAsync(beneficiaryId, cancellationToken);
        if (!await visible.AnyAsync(cancellationToken)) return null;

        var cases = await database.SocialCases.AsNoTracking().Where(s => s.ClientId == beneficiaryId
            && s.OrganisationId == operation.OrganisationId && !s.Softdelete)
            .OrderByDescending(s => s.StartDate).ThenByDescending(s => s.Id)
            .Select(s => new
            {
                s.StartedAtUtc, s.StartDate, s.EndDate,
                Worker = s.SocialWorker.FirstName + " " + s.SocialWorker.LastName
            }).ToArrayAsync(cancellationToken);
        return new MyClientCaseHistoryDto(cases.Select(s => new MyClientCaseDto(s.StartedAtUtc,
            DateOnly.FromDateTime(s.StartDate), s.EndDate is { } end ? DateOnly.FromDateTime(end) : null,
            s.Worker)).ToArray());
    }

    private async Task<IQueryable<Client>> VisibleAsync(int? beneficiaryId, CancellationToken cancellationToken)
    {
        // Only explicitly sealed fixture intervals have UTC wall-value provenance.
        var instant = clock.GetUtcNow().UtcDateTime;
        var legacyBoundary = DateTime.SpecifyKind(instant, DateTimeKind.Unspecified);
        var organisation = operation.OrganisationId;
        int? worker;
        if (creationScope.IsConfigured)
        {
            await creation.VerifyCohortAsync(organisation, cancellationToken);
            worker = (await creation.WorkerAsync(organisation, operation.MembershipId, cancellationToken))?.Id;
        }
        else
        {
            worker = await RequireFixtureAsync(cancellationToken);
        }
        var clients = database.Clients.AsNoTracking()
            .Where(c => c.OrganisationId == organisation && !c.Softdelete && c.Id > 0);
        if (worker is not { } workerId)
            return clients.Where(_ => false);

        var active = database.SocialCases.AsNoTracking().Where(s => s.OrganisationId == organisation)
            .Where(CurrentAssignment.ActiveAt(instant, legacyBoundary));
        var mine = active.Where(s => s.SocialWorkerId == workerId);
        if (beneficiaryId is { } id)
            clients = clients.Where(c => c.Id == id);

        var candidates = clients.Where(c => mine.Any(s => s.ClientId == c.Id));
        if (await candidates.AnyAsync(c => active.Count(s => s.ClientId == c.Id) > 1, cancellationToken))
            TenantAccessDiagnostics.Observe(() => AssignmentOverlap(logger));
        return candidates.Where(c => active.Count(s => s.ClientId == c.Id) == 1);
    }

    private async Task<int?> RequireFixtureAsync(CancellationToken cancellationToken)
    {
        var organisation = operation.OrganisationId;
        var cohort = scope.Cohort(organisation);
        if (scope.Database is null || scope.DatabaseIdentity is null
            || cohort is null || operation.MembershipId == Guid.Empty
            || !await transaction.MatchesMyClientsFixtureAsync(scope.Database, scope.DatabaseIdentity, cancellationToken))
            throw new TenantAccessException(AccessFailure.Unavailable);

        var actual = await transaction.ReadMyClientsFixtureFingerprintAsync(cancellationToken);
        if (!string.Equals(actual, cohort.Fingerprint, StringComparison.Ordinal))
            throw new TenantAccessException(AccessFailure.Unavailable);

        var membership = operation.MembershipId;
        var worker = await database.SocialWorkers.AsNoTracking()
            .Where(w => w.OrganisationId == organisation && w.OrganisationMembershipId == membership)
            .Select(w => new { w.Id, w.Softdelete, w.ProjectionVersion, w.LastProjectionEventId })
            .SingleOrDefaultAsync(cancellationToken);

        if (cohort.NonWorkerOwner is { } owner)
        {
            var ownerSubject = Guid.TryParseExact(operation.SubjectId, "D", out var subject) && subject == owner.SubjectId;
            var ownerMembership = owner.MembershipId == membership;
            if (ownerSubject || ownerMembership)
            {
                if (ownerSubject && ownerMembership && worker is null && !operation.AssignedOnly)
                    return null;
                throw new TenantAccessException(AccessFailure.Unavailable);
            }
        }

        if (worker is not { Id: > 0, Softdelete: false, ProjectionVersion: > 0 }
            || worker.LastProjectionEventId == Guid.Empty)
            throw new TenantAccessException(AccessFailure.Unavailable);
        return worker.Id;
    }

    [LoggerMessage(EventId = 1704, Level = LogLevel.Warning, Message = "MY_CLIENTS_ASSIGNMENT_OVERLAP")]
    private static partial void AssignmentOverlap(ILogger logger);
}
