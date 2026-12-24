using System.Data;
using ClientManagement.API.Services;
using ClientManagement.Application.Clients.Queries.GetBeneficiaryIdentity;
using ClientManagement.Application.Clients.Queries.LookupBeneficiaries;
using ClientManagement.Application.Clients.Queries.MyClients;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Application.Lifecycle;
using ClientManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Infrastructure.IntegrationTests;

internal sealed class UtcAssignmentPilotWriterEndpoint { }

internal static class UtcAssignmentPilotReaderHost
{
    internal static IServiceCollection AddUtcAssignmentPilotReaders(this IServiceCollection services)
    {
        services.AddScoped<IUtcAssignmentPilotReadScope, UtcAssignmentPilotReadScope>();
        services.RemoveAll<IClientExportFixtureScope>();
        services.AddSingleton<IClientExportFixtureScope, UtcAssignmentPilotExportFence>();
        return services;
    }

    internal static void UseUtcAssignmentPilotRequestFence(this WebApplication app)
    {
        app.Use(next => async http =>
        {
            var endpoint = http.GetEndpoint();
            var requestType = endpoint?.Metadata.GetMetadata<TenantRequestPolicyAttribute>()?.RequestType;
            if (requestType == typeof(LookupBeneficiariesQuery)
                || requestType == typeof(GetMyClientsPageQuery)
                || requestType == typeof(GetMyClientContactsQuery)
                || requestType == typeof(GetBeneficiaryIdentityQuery)
                || endpoint?.Metadata.GetMetadata<UtcAssignmentPilotWriterEndpoint>() is not null)
            {
                await next(http);
                return;
            }

            // The dedicated host exposes only switched reads and the exact append-only writer.
            http.Response.Headers.CacheControl = "no-store";
            http.Response.StatusCode = StatusCodes.Status404NotFound;
        });
    }
}

internal sealed class UtcAssignmentPilotExportFence : IClientExportFixtureScope
{
    public void Demand(Guid organisationId) => throw new InvalidOperationException("client_export_utc_pilot_fenced");
}

internal sealed class UtcAssignmentPilotReadScope(UtcAssignmentPilotDbContext database,
    UtcAssignmentPilotStore store, TenantOperation operation, TimeProvider clock) : IUtcAssignmentPilotReadScope
{
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        store.Scope.DemandCohort(operation.OrganisationId, store.Scope.ClientId);
        if (operation.MembershipId == Guid.Empty
            || database.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.RepeatableRead)
            throw new TenantAccessException(AccessFailure.Unavailable);

        var asOf = clock.GetUtcNow();
        await store.VerifyDatabaseAsync(cancellationToken);
        var history = await store.ReadHistoryAsync(cancellationToken);
        var current = history.SingleOrDefault(period => period.Contains(asOf));
        if (current is null)
        {
            database.SetPilotAssignedMembership(null);
            return;
        }

        if (current.SoftDeleted)
            throw new TenantAccessException(AccessFailure.Unavailable);

        var worker = await database.SocialWorkers.AsNoTracking()
            .Where(w => w.OrganisationId == store.Scope.OrganisationId && w.Id == current.WorkerId)
            .Select(w => new { w.OrganisationMembershipId, w.Softdelete, w.ProjectionVersion, w.LastProjectionEventId })
            .SingleOrDefaultAsync(cancellationToken);
        if (worker is not { Softdelete: false, ProjectionVersion: > 0 }
            || worker.OrganisationMembershipId == Guid.Empty || worker.LastProjectionEventId == Guid.Empty)
            throw new TenantAccessException(AccessFailure.Unavailable);

        database.SetPilotAssignedMembership(worker.OrganisationMembershipId);
    }
}
