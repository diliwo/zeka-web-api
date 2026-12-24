using System.Data;
using System.Data.Common;
using System.Runtime.ExceptionServices;
using ClientManagement.Application.Clients.Queries.MyClients;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Application.ActionWrites;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Zeka.Extensions.MultiTenancy.Abstractions;
using Zeka.PersistenceSecurity;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed class TenantTransactionAttemptState(ITenantAttemptOrderObserver observer)
{
    private DbTransaction? transaction;
    private Guid organisationId;
    private bool initializing;
    private bool initialized;
    private Guid? attemptId;
    private Guid? transactionId;
    private int? backendProcessId;
    private long sequence;

    public void Begin(DbTransaction value, Guid organisation, Guid efTransactionId, int processId)
    {
        if (transaction is not null || organisation == Guid.Empty || efTransactionId == Guid.Empty || processId <= 0)
            throw new InvalidOperationException("A tenant database attempt is already active or invalid.");
        transaction = value;
        organisationId = organisation;
        initializing = true;
        attemptId = Guid.NewGuid(); transactionId = efTransactionId; backendProcessId = processId; sequence = 0;
        Record(TenantAttemptCommandCategory.Begin);
    }
    public void CompleteInitialization(DbTransaction value, Guid organisation)
    {
        if (!ReferenceEquals(transaction, value) || organisationId != organisation || !initializing)
            throw new InvalidOperationException("Tenant database initialization does not match the active attempt.");
        initializing = false;
        initialized = true;
        Record(TenantAttemptCommandCategory.ContextInitialized);
    }
    public bool Allows(DbCommand command) => initialized && ReferenceEquals(transaction, command.Transaction);
    public bool IsActive => initialized;
    public Guid OrganisationId => organisationId;
    public void RecordCommand(DbCommand command, CommandEventData eventData, bool write)
    {
        if (!Allows(command))
        {
            Record(TenantAttemptCommandCategory.RejectedBeforeDispatch);
            throw new InvalidOperationException("Tenant database command rejected before transaction context initialization.");
        }
        var source = eventData.CommandSource.ToString();
        Record(source.Contains("Sql", StringComparison.Ordinal) ? TenantAttemptCommandCategory.EfRawSql
            : write || StringComparer.Ordinal.Equals(source, "SaveChanges") ? TenantAttemptCommandCategory.EfWrite
            : TenantAttemptCommandCategory.EfRead);
    }
    public void Record(TenantAttemptCommandCategory category)
    {
        try
        {
            observer.Observe(new(attemptId, transactionId, backendProcessId,
                Interlocked.Increment(ref sequence), category));
        }
        catch
        {
            // Evidence is passive: an observer can never affect transaction behavior.
        }
    }
    public void Clear()
    {
        transaction = null; organisationId = Guid.Empty; initializing = false; initialized = false;
        attemptId = null; transactionId = null; backendProcessId = null; sequence = 0;
    }
}

internal sealed class TenantCommandGuard(TenantTransactionAttemptState attempt, ITenantContextAccessor tenant) : DbCommandInterceptor
{
    private void Demand(DbCommand command, CommandEventData eventData, bool write)
    {
        if (!attempt.Allows(command) || attempt.OrganisationId != tenant.Current.OrganisationId.Value)
        {
            attempt.Record(TenantAttemptCommandCategory.RejectedBeforeDispatch);
            throw new InvalidOperationException("Tenant database command rejected before transaction context initialization.");
        }
        attempt.RecordCommand(command, eventData, write);
    }
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    { Demand(command, eventData, false); return result; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    { Demand(command, eventData, false); return ValueTask.FromResult(result); }
    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result)
    { Demand(command, eventData, true); return result; }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    { Demand(command, eventData, true); return ValueTask.FromResult(result); }
    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<object> result)
    { Demand(command, eventData, false); return result; }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    { Demand(command, eventData, false); return ValueTask.FromResult(result); }
}

internal sealed class TenantTransactionExecutor(ApplicationDbContext database, ITenantContextAccessor tenant,
    TenantTransactionAttemptState attempt, PostCommitNotifications notifications,
    ActionWriteAuthorityScope actionAuthority) : ITenantTransactionExecutor, IMyClientsReadSnapshot
{
    private sealed class NonRetryableAttemptFailure(ExceptionDispatchInfo original)
        : Exception("A non-replaying tenant attempt failed.")
    {
        public ExceptionDispatchInfo Original { get; } = original;
    }

    public Task ExecuteAsync(Func<CancellationToken, Task> work, CancellationToken cancellationToken) =>
        ExecuteAsync(async token => { await work(token); return true; }, cancellationToken);
    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        var organisation = tenant.Current.OrganisationId.Value;
        if (organisation == Guid.Empty) throw new InvalidOperationException("Tenant context is not established.");
        return await database.Database.CreateExecutionStrategy().ExecuteAsync(
            () => ExecuteAttemptAsync(work, organisation, ordinaryActivity: false, cancellationToken));
    }
    public Task ExecuteOrdinaryAsync(Func<CancellationToken, Task> work, CancellationToken cancellationToken) =>
        ExecuteOrdinaryAsync(async token => { await work(token); return true; }, cancellationToken);
    public async Task<T> ExecuteOrdinaryAsync<T>(Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        var organisation = tenant.Current.OrganisationId.Value;
        if (organisation == Guid.Empty) throw new InvalidOperationException("Tenant context is not established.");
        return await database.Database.CreateExecutionStrategy().ExecuteAsync(
            () => ExecuteAttemptAsync(work, organisation, ordinaryActivity: true, cancellationToken));
    }
    public Task<T> ExecuteLifecycleAsync<T>(Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken) => ExecuteAsync(work, cancellationToken);
    public Task ExecuteLifecycleAsync(Func<CancellationToken, Task> work,
        CancellationToken cancellationToken) => ExecuteAsync(work, cancellationToken);
    public Task<T> ExecuteOnceAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        var organisation = tenant.Current.OrganisationId.Value;
        if (organisation == Guid.Empty) throw new InvalidOperationException("Tenant context is not established.");
        return ExecuteOneAttemptAsync(work, organisation, ordinaryActivity: false, cancellationToken);
    }
    public Task<T> ExecuteOrdinaryOnceAsync<T>(Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken) => ExecuteOrdinaryOnceAsync(work, null, null, cancellationToken);

    internal Task<T> ExecutePilotAssignmentOnceAsync<T>(Func<CancellationToken, Task<T>> work,
        Action<DateTimeOffset> validateFinal, CancellationToken cancellationToken) =>
        ExecuteOrdinaryOnceAsync(work, validateFinal,
            database as UtcAssignmentPilotDbContext
                ?? throw new InvalidOperationException("The assignment pilot requires its scoped database context."),
            cancellationToken);

    private Task<T> ExecuteOrdinaryOnceAsync<T>(Func<CancellationToken, Task<T>> work,
        Action<DateTimeOffset>? validateFinal, UtcAssignmentPilotDbContext? assignmentPilot,
        CancellationToken cancellationToken)
    {
        var organisation = tenant.Current.OrganisationId.Value;
        if (organisation == Guid.Empty) throw new InvalidOperationException("Tenant context is not established.");
        // A remote authority decision must never be replayed.
        return ExecuteOneAttemptAsync(work, organisation, ordinaryActivity: true, cancellationToken,
            validateFinal: validateFinal, assignmentPilot: assignmentPilot);
    }

    internal async Task VerifyPilotDatabaseAsync(UtcAssignmentPilotScope scope, CancellationToken cancellationToken)
    {
        var organisation = tenant.Current.OrganisationId.Value;
        scope.DemandCohort(organisation, scope.ClientId);
        var connection = AssertNpgsql(database.Database.GetDbConnection());
        var transaction = database.Database.CurrentTransaction?.GetDbTransaction();
        if (!attempt.IsActive || attempt.OrganisationId != organisation || transaction is null
            || !StringComparer.Ordinal.Equals(connection.Host, scope.Host) || connection.Port != scope.Port
            || !StringComparer.Ordinal.Equals(connection.Database, scope.Database))
            throw new TenantAccessException(AccessFailure.Unavailable);

        await using var command = connection.CreateCommand();
        command.Transaction = (NpgsqlTransaction)transaction;
        if (!attempt.Allows(command)) throw new TenantAccessException(AccessFailure.Unavailable);
        command.CommandText = "SELECT oid, current_user FROM pg_catalog.pg_database WHERE datname = pg_catalog.current_database()";
        await using var row = await command.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken) || row.GetFieldValue<uint>(0) != scope.DatabaseOid
            || !StringComparer.Ordinal.Equals(row.GetString(1), "zeka_client_runtime")
            || await row.ReadAsync(cancellationToken))
            throw new TenantAccessException(AccessFailure.Unavailable);
    }

    public Task<T> ExecuteReadSnapshotAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        var organisation = tenant.Current.OrganisationId.Value;
        if (organisation == Guid.Empty) throw new TenantAccessException(AccessFailure.Denied);
        return ExecuteOneAttemptAsync(read, organisation, ordinaryActivity: false, cancellationToken,
            IsolationLevel.RepeatableRead);
    }

    internal async Task<bool> MatchesMyClientsFixtureAsync(string expectedDatabase, string expectedDatabaseIdentity,
        CancellationToken cancellationToken)
    {
        var transaction = database.Database.CurrentTransaction?.GetDbTransaction();
        if (transaction is null || transaction.IsolationLevel != IsolationLevel.RepeatableRead
            || !attempt.IsActive || attempt.OrganisationId != tenant.Current.OrganisationId.Value)
            return false;

        var connection = database.Database.GetDbConnection();
        if (!string.Equals(connection.Database, expectedDatabase, StringComparison.Ordinal))
            return false;

        await using var marker = connection.CreateCommand();
        marker.Transaction = transaction;
        marker.CommandText = """
            SELECT pg_catalog.shobj_description(d.oid, 'pg_database')
            FROM pg_catalog.pg_database AS d
            WHERE d.datname = pg_catalog.current_database()
                AND pg_catalog.pg_get_userbyid(d.datdba) = 'postgres'
            """;
        if (!attempt.Allows(marker)) return false;
        return await marker.ExecuteScalarAsync(cancellationToken) is string value
            && string.Equals(value, expectedDatabaseIdentity, StringComparison.Ordinal);
    }

    internal async Task<string?> ReadMyClientsFixtureFingerprintAsync(CancellationToken cancellationToken)
    {
        var transaction = database.Database.CurrentTransaction?.GetDbTransaction();
        if (transaction is null || transaction.IsolationLevel != IsolationLevel.RepeatableRead
            || !attempt.IsActive || attempt.OrganisationId != tenant.Current.OrganisationId.Value)
            return null;

        await using var command = database.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction;
        // The runtime RLS context and explicit tenant predicate both apply. Only assignment metadata
        // is included in the fixture seal, including rows hidden by soft-deletion.
        command.CommandText = """
            WITH clients AS (
                SELECT 1 AS kind, "Id" AS id, 'client:' || "Id" || ':' || "Softdelete"::int AS line
                FROM public."Clients" WHERE "OrganisationId" = @organisation
                ORDER BY "Id" LIMIT @cap_plus_one
            ), workers AS (
                SELECT 2 AS kind, "SocialWorkerId" AS id,
                    'worker:' || "SocialWorkerId" || ':' || "OrganisationMembershipId" || ':'
                    || "ProjectionVersion" || ':' || "LastProjectionEventId" || ':' || "Softdelete"::int AS line
                FROM public."SocialWorkers" WHERE "OrganisationId" = @organisation
                ORDER BY "SocialWorkerId" LIMIT @cap_plus_one
            ), cases AS (
                SELECT 3 AS kind, "SchoolRegistrationId" AS id,
                    CASE WHEN "StartDate" BETWEEN TIMESTAMP '0001-01-01' AND TIMESTAMP '9999-12-31 23:59:59.999999'
                        AND ("EndDate" IS NULL OR "EndDate" BETWEEN TIMESTAMP '0001-01-01'
                            AND TIMESTAMP '9999-12-31 23:59:59.999999')
                    THEN 'case:' || "SchoolRegistrationId" || ':' || "ClientId" || ':' || "SocialWorkerId" || ':'
                        || pg_catalog.to_char("StartDate", 'YYYY-MM-DD"T"HH24:MI:SS.US') || ':'
                        || COALESCE(pg_catalog.to_char("EndDate", 'YYYY-MM-DD"T"HH24:MI:SS.US'), '-')
                        || ':' || "Softdelete"::int END AS line
                FROM public."SocialCases" WHERE "OrganisationId" = @organisation
                ORDER BY "SchoolRegistrationId" LIMIT @cap_plus_one
            )
            SELECT CASE WHEN count(*) FILTER (WHERE kind = 1) >= @cap_plus_one
                OR count(*) FILTER (WHERE kind = 2) >= @cap_plus_one
                OR count(*) FILTER (WHERE kind = 3) >= @cap_plus_one
                OR count(line) <> count(*) THEN NULL
            ELSE pg_catalog.encode(pg_catalog.sha256(pg_catalog.convert_to(
                COALESCE(pg_catalog.string_agg(line || E'\n', '' ORDER BY kind, id), ''), 'UTF8')), 'hex')
            END
            FROM (SELECT * FROM clients UNION ALL SELECT * FROM workers UNION ALL SELECT * FROM cases) AS evidence
            """;
        var organisation = command.CreateParameter();
        organisation.ParameterName = "organisation";
        organisation.Value = attempt.OrganisationId;
        command.Parameters.Add(organisation);
        var limit = command.CreateParameter();
        limit.ParameterName = "cap_plus_one";
        limit.Value = MyClientsSyntheticScope.MaxRowsPerFixtureTable + 1;
        command.Parameters.Add(limit);

        return attempt.Allows(command) ? await command.ExecuteScalarAsync(cancellationToken) as string : null;
    }

    private async Task<T> ExecuteOneAttemptAsync<T>(Func<CancellationToken, Task<T>> work,
        Guid organisation, bool ordinaryActivity, CancellationToken cancellationToken,
        IsolationLevel? isolationLevel = null, Action<DateTimeOffset>? validateFinal = null,
        UtcAssignmentPilotDbContext? assignmentPilot = null)
    {
        try
        {
            // EF requires the configured strategy around a user transaction. Hide every failure from its
            // retry classifier, then rethrow the exact original: no body/authority decision can replay.
            return await database.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                try
                {
                    return await ExecuteAttemptAsync(work, organisation, ordinaryActivity, cancellationToken,
                        isolationLevel, validateFinal, assignmentPilot);
                }
                catch (Exception error) { throw new NonRetryableAttemptFailure(ExceptionDispatchInfo.Capture(error)); }
            });
        }
        catch (NonRetryableAttemptFailure failure)
        {
            failure.Original.Throw();
            throw;
        }
    }
    private async Task<T> ExecuteAttemptAsync<T>(Func<CancellationToken, Task<T>> work, Guid organisation,
        bool ordinaryActivity, CancellationToken cancellationToken, IsolationLevel? isolationLevel = null,
        Action<DateTimeOffset>? validateFinal = null, UtcAssignmentPilotDbContext? assignmentPilot = null)
    {
        // Consumed for one mutation attempt only. Receipt-only ambiguous-commit reconciliation is a
        // separate read attempt in the same DI scope and must not recheck an aged authority decision.
        var finalGuard = actionAuthority.ConsumeFinalGuard();
        cancellationToken.ThrowIfCancellationRequested();
        notifications.Clear();
        IDbContextTransaction? transaction = null;
        var commitStarted = false;
        try
        {
            await database.Database.OpenConnectionAsync(cancellationToken);
            transaction = isolationLevel is { } level
                ? await database.Database.BeginTransactionAsync(level, cancellationToken)
                : await database.Database.BeginTransactionAsync(cancellationToken);
            var dbTransaction = transaction.GetDbTransaction();
            var connection = AssertNpgsql(database.Database.GetDbConnection());
            attempt.Begin(dbTransaction, organisation, transaction.TransactionId, connection.ProcessID);
            await InitializeAsync(database.Database.GetDbConnection(), dbTransaction, organisation, cancellationToken);
            attempt.CompleteInitialization(dbTransaction, organisation);
            if (ordinaryActivity)
                await DemandOrdinaryActivityAllowedAsync(
                    database.Database.GetDbConnection(), dbTransaction, organisation, cancellationToken);
            var result = await work(cancellationToken);
            if (finalGuard || validateFinal is not null)
            {
                // This is deliberately the last SQL in the write transaction, after all handler DML.
                // PostgreSQL time, not the application clock, decides freshness after any lock wait.
                await using var finalClock = database.Database.GetDbConnection().CreateCommand();
                finalClock.Transaction = dbTransaction;
                finalClock.CommandText = "SELECT pg_catalog.clock_timestamp()";
                var instant = await finalClock.ExecuteScalarAsync(cancellationToken);
                if (instant is not DateTime postgresUtc)
                    throw new TenantAccessException(AccessFailure.Unavailable);
                var databaseNow = new DateTimeOffset(DateTime.SpecifyKind(postgresUtc, DateTimeKind.Utc));
                if (finalGuard) actionAuthority.ValidateFinal(databaseNow);
                validateFinal?.Invoke(databaseNow);
            }
            commitStarted = true;
            if (assignmentPilot is not null)
                await assignmentPilot.CommitAssignmentAsync(transaction, cancellationToken);
            else
            {
                try { await transaction.CommitAsync(cancellationToken); }
                catch (Exception exception) { throw new TenantCommitIndeterminateException(exception); }
            }
            attempt.Record(TenantAttemptCommandCategory.Commit);
            return result;
        }
        catch (Exception error)
        {
            if (transaction is not null)
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    attempt.Record(TenantAttemptCommandCategory.Rollback);
                }
                catch { }
            database.ChangeTracker.Clear();
            notifications.Clear();
            if (assignmentPilot is not null && !commitStarted
                && UtcAssignmentPilotDbContext.IsTransientStatementFailure(error))
                throw new TenantAccessException(AccessFailure.Unavailable);
            throw;
        }
        finally
        {
            attempt.Clear();
            if (transaction is not null) await transaction.DisposeAsync();
            await database.Database.CloseConnectionAsync();
        }
    }
    private static NpgsqlConnection AssertNpgsql(DbConnection connection) => connection as NpgsqlConnection
        ?? throw new InvalidOperationException("Tenant transaction evidence requires PostgreSQL.");
    private static async Task InitializeAsync(DbConnection connection, DbTransaction transaction, Guid organisation,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select pg_catalog.set_config('zeka.organisation_id', @organisation_id, true)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "organisation_id";
        parameter.Value = organisation.ToString("D").ToLowerInvariant();
        command.Parameters.Add(parameter);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (!StringComparer.Ordinal.Equals(value as string, parameter.Value as string))
            throw new InvalidOperationException("Tenant database context initialization failed.");
    }

    private static async Task DemandOrdinaryActivityAllowedAsync(DbConnection connection, DbTransaction transaction,
        Guid organisation, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT NOT EXISTS (
              SELECT 1 FROM public."OrganisationClosureFences"
              WHERE "OrganisationId" = @organisation_uuid AND "ReleasedAt" IS NULL)
            FROM (SELECT pg_catalog.pg_advisory_xact_lock(
                    pg_catalog.hashtextextended(pg_catalog.lower(@organisation_id), 0))) AS barrier;
            """;
        var textParameter = command.CreateParameter();
        textParameter.ParameterName = "organisation_id";
        textParameter.Value = organisation.ToString("D");
        command.Parameters.Add(textParameter);
        var uuidParameter = command.CreateParameter();
        uuidParameter.ParameterName = "organisation_uuid";
        uuidParameter.Value = organisation;
        command.Parameters.Add(uuidParameter);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw new InvalidOperationException("organisation_closure_fence_active");
    }
}
