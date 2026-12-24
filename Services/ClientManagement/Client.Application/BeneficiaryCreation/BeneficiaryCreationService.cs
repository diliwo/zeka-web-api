using System.Diagnostics;
using ClientManagement.Application.Clients.Queries.MyClients;
using ClientManagement.Application.Common.Authorization;

namespace ClientManagement.Application.BeneficiaryCreation;

public sealed class BeneficiaryCreationService(
    TenantOperation operation,
    ITenantTransactionExecutor transactions,
    IClientParentLock locks,
    IBeneficiaryCreationStore store,
    TimeProvider clock,
    IMyClientsReadSnapshot snapshots)
{
    private static readonly TimeSpan AuthorityBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaximumFutureSkew = TimeSpan.FromSeconds(30);

    public Task<BeneficiaryCreationEligibility> EligibilityAsync(CancellationToken cancellationToken) =>
        WithAuthorityAsync(requireCreate: true, (actor, started, token) =>
            ReadSnapshotAsync(async databaseToken =>
            {
                await store.VerifyProfileAsync(actor, databaseToken);
                var worker = await store.ResolveWorkerAsync(actor, databaseToken);
                await CheckAuthorityAsync(actor, started, databaseToken);
                return IsActive(worker)
                    ? new BeneficiaryCreationEligibility("active", worker!.DisplayName)
                    : new BeneficiaryCreationEligibility("unavailable", null);
            }, token), cancellationToken);

    public Task<int?> ReadReceiptAsync(string key, CancellationToken cancellationToken) =>
        ReadSavedAsync(key, null, requireCreate: false, cancellationToken);

    public async Task<int> CreateAsync(CreateBeneficiaryV1 input, string key, CancellationToken cancellationToken)
    {
        try
        {
            return await WithAuthorityAsync(requireCreate: true, (actor, started, token) =>
                transactions.ExecuteOrdinaryOnceAsync(databaseToken =>
                    CreateAttemptAsync(actor, started, input, key, databaseToken), token), cancellationToken);
        }
        catch (Exception error) when (error is TenantCommitIndeterminateException or BeneficiaryCreationReceiptCollisionException)
        {
            // A new authority observation and a read-only transaction can recover a committed result.
            // Neither a provider collision nor an uncertain COMMIT permits replaying the write.
            return await ReadSavedAsync(key, input, requireCreate: true, cancellationToken)
                ?? throw new BeneficiaryCreationOutcomeUnconfirmedException();
        }
    }

    private async Task<int> CreateAttemptAsync(BeneficiaryCreationActor actor, long started,
        CreateBeneficiaryV1 input, string key, CancellationToken cancellationToken)
    {
        await store.VerifyProfileAsync(actor, cancellationToken);
        var saved = await store.FindSavedAsync(actor, key, input, cancellationToken);
        if (saved.HasValue)
        {
            await CheckAuthorityAsync(actor, started, cancellationToken);
            if (saved.Value <= 0) throw new TenantAccessException(AccessFailure.Unavailable);
            return saved.Value;
        }

        var worker = await store.ResolveWorkerAsync(actor, cancellationToken);
        if (!IsActive(worker)) throw new BeneficiaryCreationWorkerUnavailableException();

        await locks.LockWorkerAsync(worker!.Id, cancellationToken);
        if (worker != await store.ResolveWorkerAsync(actor, cancellationToken))
            throw new BeneficiaryCreationWorkerUnavailableException();

        var now = clock.GetUtcNow();
        DemandFresh(actor, started, now);
        var startsAt = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);

        var clientId = await store.CreateAsync(actor, worker, input, key, startsAt, cancellationToken);
        var databaseNow = await CheckAuthorityAsync(actor, started, cancellationToken);
        if (startsAt > databaseNow || clientId <= 0)
            throw new TenantAccessException(AccessFailure.Unavailable);
        return clientId;
    }

    private Task<int?> ReadSavedAsync(string key, CreateBeneficiaryV1? input, bool requireCreate,
        CancellationToken cancellationToken) =>
        WithAuthorityAsync(requireCreate, (actor, started, token) =>
            ReadSnapshotAsync(async databaseToken =>
            {
                await store.VerifyProfileAsync(actor, databaseToken);
                var saved = await store.FindSavedAsync(actor, key, input, databaseToken);
                await CheckAuthorityAsync(actor, started, databaseToken);
                if (saved is <= 0) throw new TenantAccessException(AccessFailure.Unavailable);
                return saved;
            }, token), cancellationToken);

    private async Task<T> ReadSnapshotAsync<T>(Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            return await snapshots.ExecuteReadSnapshotAsync(read, cancellationToken);
        }
        catch (TenantCommitIndeterminateException)
        {
            // A failed read-only COMMIT leaves the receipt result unverified.
            throw new TenantAccessException(AccessFailure.Unavailable);
        }
    }

    private async Task<T> WithAuthorityAsync<T>(bool requireCreate,
        Func<BeneficiaryCreationActor, long, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var started = Stopwatch.GetTimestamp();
        deadline.CancelAfter(AuthorityBudget);
        try
        {
            var actor = await operation.AuthorizeBeneficiaryCreationAsync(requireCreate, deadline.Token);
            return await work(actor, started, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TenantAccessException(AccessFailure.Unavailable);
        }
        catch (TimeoutException)
        {
            throw new TenantAccessException(AccessFailure.Unavailable);
        }
    }

    private async Task<DateTimeOffset> CheckAuthorityAsync(BeneficiaryCreationActor actor, long started,
        CancellationToken cancellationToken)
    {
        // This is the final PostgreSQL read in the write attempt, after worker locking and persistence.
        var databaseNow = await store.ReadDatabaseUtcAsync(cancellationToken);
        DemandFresh(actor, started, databaseNow);
        return databaseNow;
    }

    private static void DemandFresh(BeneficiaryCreationActor actor, long started, DateTimeOffset now)
    {
        var age = now - actor.ObservedAtUtc;
        if (now.Offset != TimeSpan.Zero || now == DateTimeOffset.MinValue || now == DateTimeOffset.MaxValue
            || Stopwatch.GetElapsedTime(started) > AuthorityBudget || age < -MaximumFutureSkew || age > AuthorityBudget)
            throw new TenantAccessException(AccessFailure.Unavailable);
    }

    private static bool IsActive(BeneficiaryCreationWorker? worker) =>
        worker is { Id: > 0, Version: > 0 } && worker.ProjectionEventId != Guid.Empty
        && !string.IsNullOrWhiteSpace(worker.DisplayName);
}
