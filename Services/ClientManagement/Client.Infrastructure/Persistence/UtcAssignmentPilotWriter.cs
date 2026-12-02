using System.Diagnostics;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Application.Common.Exceptions;
using ClientManagement.Infrastructure.Authorization;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed record UtcAssignmentPilotCommitted(int CaseId) : INotification;

internal sealed class UtcAssignmentPilotWriter(
    UtcAssignmentPilotStore store, ApplicationDbContext database, TenantOperation operation,
    ICurrentTenantAccess currentAccess, TenantTransactionExecutor transactions,
    IClientParentLock locks, TimeProvider clock, PostCommitNotifications notifications)
{
    private static readonly TimeSpan AuthorityBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaximumFutureSkew = TimeSpan.FromSeconds(30);

    internal async Task<int> AppendAsync(int clientId, Guid targetMembershipId, CancellationToken cancellationToken)
    {
        var organisation = operation.OrganisationId;
        store.Scope.DemandCohort(organisation, clientId);
        if (targetMembershipId == Guid.Empty) throw new TenantAccessException(AccessFailure.Denied);
        if (currentAccess is not CurrentTenantAccessClient authority) throw AuthorityUnavailable();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var started = Stopwatch.GetTimestamp();
        deadline.CancelAfter(AuthorityBudget);
        try
        {
            var actor = await operation.AuthorizeAssignmentAsync(authority.ResolveOnceAsync, deadline.Token);
            var target = await transactions.ExecuteOnceAsync(async token =>
            {
                await store.VerifyDatabaseAsync(token);
                var clientExists = await database.Clients.AsNoTracking().AnyAsync(
                    client => client.OrganisationId == organisation && client.Id == clientId && !client.Softdelete, token);
                if (!clientExists) throw new TenantAccessException(AccessFailure.Denied);
                return await ReadTargetAsync(organisation, targetMembershipId, token)
                    ?? throw new TenantAccessException(AccessFailure.Denied);
            }, deadline.Token);

            DemandRemainingBudget(started);
            if (!await authority.VerifyActiveMembershipOnceAsync(organisation, targetMembershipId, deadline.Token))
                throw new TenantAccessException(AccessFailure.Denied);

            var start = default(DateTimeOffset);
            var caseId = await transactions.ExecutePilotAssignmentOnceAsync(async token =>
            {
                await store.VerifyDatabaseAsync(token);
                await locks.LockAsync(clientId, token);
                await locks.LockWorkerAsync(target.Id, token);
                if (target != await ReadTargetAsync(organisation, targetMembershipId, token))
                    throw new TenantAccessException(AccessFailure.Unavailable);
                var history = await store.ReadHistoryAsync(token);
                start = CaptureStart(clock);
                DemandFreshAuthority(started, actor.ObservedAtUtc, start);
                if (history.Any(row => row.EndAtUtc is null || row.EndAtUtc > start)
                    || (history.Count > 0 && !history.Any(row => !row.SoftDeleted && row.EndAtUtc == start)))
                    throw new SocialCaseTimelineMutationException();

                var id = await store.AppendAsync(target.Id, start, token);
                notifications.Enqueue(new UtcAssignmentPilotCommitted(id));
                return id;
            }, databaseNow =>
            {
                store.Scope.DemandCohort(organisation, clientId);
                DemandFreshAuthority(started, actor.ObservedAtUtc, databaseNow);
                if (start > databaseNow) throw AuthorityUnavailable();
            }, deadline.Token);

            await notifications.PublishAsync(cancellationToken);
            return caseId;
        }
        catch (TenantCommitIndeterminateException)
        {
            store.Scope.Fence();
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw AuthorityUnavailable();
        }
        catch (NpgsqlException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw AuthorityUnavailable();
        }
    }

    private async Task<WorkerProjection?> ReadTargetAsync(Guid organisation, Guid membershipId,
        CancellationToken cancellationToken)
    {
        var candidates = await database.SocialWorkers.AsNoTracking()
            .Where(worker => worker.OrganisationId == organisation && worker.OrganisationMembershipId == membershipId)
            .Select(worker => new WorkerProjection(worker.Id, worker.ProjectionVersion,
                worker.LastProjectionEventId, worker.Softdelete))
            .Take(2).ToListAsync(cancellationToken);
        return candidates.Count == 1 && candidates[0] is { Id: > 0, Version: > 0, SoftDeleted: false } target
            && target.EventId != Guid.Empty ? target : null;
    }

    private static DateTimeOffset CaptureStart(TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        if (now == DateTimeOffset.MinValue || now == DateTimeOffset.MaxValue || now.Offset != TimeSpan.Zero)
            throw new TenantAccessException(AccessFailure.Unavailable);
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
    }

    private static void DemandFreshAuthority(long started, DateTimeOffset observedAtUtc, DateTimeOffset now)
    {
        DemandRemainingBudget(started);
        var age = now - observedAtUtc;
        if (age < -MaximumFutureSkew || age > AuthorityBudget) throw AuthorityUnavailable();
    }

    private static void DemandRemainingBudget(long started)
    {
        if (Stopwatch.GetElapsedTime(started) > AuthorityBudget) throw AuthorityUnavailable();
    }

    private static TenantAccessException AuthorityUnavailable() =>
        new(AccessFailure.Unavailable, TenantAccessDiagnostics.DependencyUnavailable);

    private sealed record WorkerProjection(int Id, long Version, Guid EventId, bool SoftDeleted);
}
