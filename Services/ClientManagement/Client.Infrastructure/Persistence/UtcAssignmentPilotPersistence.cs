using System.Data.Common;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Application.Common.Exceptions;
using ClientManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Zeka.Extensions.MultiTenancy.Abstractions;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed class UtcAssignmentPilotScope
{
    internal const string DatabasePrefix = "zeka_utc_pilot_";
    private int fenced;

    internal UtcAssignmentPilotScope(string host, int port, string database, uint oid, Guid organisationId, int clientId)
    {
        if (host != "127.0.0.1" || port is < 1 or > 65535
            || !database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || database.Length <= DatabasePrefix.Length
            || database.Length > 63 || database.Any(value => value != '_' && !char.IsAsciiLetterOrDigit(value))
            || oid == 0 || organisationId == Guid.Empty || clientId <= 0)
            throw new InvalidOperationException("The assignment pilot requires an owned disposable database and cohort.");

        Host = host;
        Port = port;
        Database = database;
        DatabaseOid = oid;
        OrganisationId = organisationId;
        ClientId = clientId;
    }

    internal string Host { get; }
    internal int Port { get; }
    internal string Database { get; }
    internal uint DatabaseOid { get; }
    internal Guid OrganisationId { get; }
    internal int ClientId { get; }
    internal bool IsFenced => Volatile.Read(ref fenced) != 0;

    internal void DemandCohort(Guid organisationId, int clientId)
    {
        if (organisationId != OrganisationId || clientId != ClientId)
            throw new TenantAccessException(AccessFailure.Denied);
        if (IsFenced)
            throw new TenantAccessException(AccessFailure.Unavailable);
    }

    internal void Fence() => Interlocked.Exchange(ref fenced, 1);
}

// The normal context and migration model do not map these fixture-only columns.
// EF keys the model by context type, so the two shapes cannot share a cached model.
internal sealed class UtcAssignmentPilotDbContext(DbContextOptions<ApplicationDbContext> options,
    ITenantContextAccessor tenant, TenantOperation operation, UtcAssignmentPilotScope scope)
    : ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>(options)
        .AddInterceptors(AssignmentCommitInterceptor.Instance).Options, tenant, operation)
{
    internal const string Start = "StartAtUtc";
    internal const string End = "EndAtUtc";
    internal const string StartProof = "StartUtcProvenance";
    internal const string EndProof = "EndUtcProvenance";
    internal UtcAssignmentPilotScope Scope { get; } = scope;
    private Guid? assignedMembership;
    private AssignmentCommit? assignmentCommit;

    internal async Task CommitAssignmentAsync(IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        var pending = new AssignmentCommit(transaction.GetDbTransaction(), transaction.TransactionId);
        assignmentCommit = pending;
        try
        {
            await transaction.CommitAsync(cancellationToken);
            if (!pending.Confirmed)
                throw new InvalidOperationException("The assignment pilot did not observe its provider commit.");
        }
        catch (ProviderCommitAbort abort)
        {
            if (abort.IsConflict) throw new SocialCaseTimelineMutationException();
            throw new TenantAccessException(AccessFailure.Unavailable);
        }
        catch (Exception error)
        {
            throw new TenantCommitIndeterminateException(error);
        }
        finally
        {
            assignmentCommit = null;
        }
    }

    internal static bool IsIntervalViolation(Exception error) => ProviderError(error) is PostgresException
    {
        SqlState: PostgresErrorCodes.CheckViolation,
        SchemaName: "public",
        TableName: "SocialCases",
        ConstraintName: "CK_SocialCases_UtcAssignmentInterval"
    };

    internal static bool IsTransientStatementFailure(Exception error) => error is TimeoutException
        || (ProviderError(error) switch
        {
            PostgresException serverError => IsTransientServerAbort(serverError)
                || serverError.SqlState == PostgresErrorCodes.QueryCanceled,
            NpgsqlException { InnerException: TimeoutException } => true,
            _ => false
        });

    private static NpgsqlException? ProviderError(Exception error) => error switch
    {
        NpgsqlException providerError => providerError,
        DbUpdateException { InnerException: NpgsqlException providerError } => providerError,
        _ => null
    };

    private static bool IsTransientServerAbort(PostgresException error) => error.SqlState is
        PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable;

    private sealed record AssignmentCommit(DbTransaction Transaction, Guid TransactionId)
    {
        public bool Confirmed { get; set; }
    }

    private sealed class ProviderCommitAbort(bool isConflict)
        : Exception("PostgreSQL rejected the pilot assignment before committing.")
    {
        public bool IsConflict { get; } = isConflict;
    }

    private sealed class AssignmentCommitInterceptor : DbTransactionInterceptor
    {
        internal static AssignmentCommitInterceptor Instance { get; } = new();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not UtcAssignmentPilotDbContext { assignmentCommit: { } pending }
                || !ReferenceEquals(pending.Transaction, transaction) || pending.TransactionId != eventData.TransactionId)
                return result;

            if (result.IsSuppressed || pending.Confirmed || transaction is not NpgsqlTransaction provider)
                throw new InvalidOperationException("The assignment pilot cannot confirm its provider commit.");

            // This interceptor runs after the supplied pre-COMMIT interceptors. Own only the actual provider
            // call so a later EF acknowledgement callback cannot impersonate a known PostgreSQL abort.
            try { await provider.CommitAsync(cancellationToken); }
            catch (PostgresException error) when (error is
                {
                    SqlState: PostgresErrorCodes.ExclusionViolation,
                    SchemaName: "public",
                    TableName: "SocialCases",
                    ConstraintName: "EX_SocialCases_UtcAssignmentOverlap"
                })
            {
                throw new ProviderCommitAbort(isConflict: true);
            }
            catch (PostgresException error) when (IsTransientServerAbort(error))
            {
                throw new ProviderCommitAbort(isConflict: false);
            }

            pending.Confirmed = true;
            // EF still runs its acknowledgement callbacks. Suppress only the duplicate provider COMMIT.
            return InterceptionResult.Suppress();
        }
    }

    internal void SetPilotAssignedMembership(Guid? activeMembershipId) => assignedMembership = activeMembershipId;

    private IQueryable<Client> PilotClient(IQueryable<Client> clients) =>
        clients.Where(client => client.Id == Scope.ClientId && client.OrganisationId == Scope.OrganisationId && !client.Softdelete);

    public override IQueryable<T> Visible<T>()
    {
        var visible = base.Visible<T>();
        if (typeof(T) != typeof(Client)) return visible;
        Scope.DemandCohort(operation.OrganisationId, Scope.ClientId);
        return (IQueryable<T>)PilotClient((IQueryable<Client>)visible);
    }

    public override IQueryable<Client> AssignedClients(Guid membership) =>
        !Scope.IsFenced && membership != Guid.Empty && assignedMembership == membership
            ? PilotClient(Clients)
            : Clients.Where(_ => false);

    protected override void ConfigureTenantModel(ModelBuilder builder)
    {
        base.ConfigureTenantModel(builder);
        var @case = builder.Entity<SocialCase>();
        @case.Property<DateTimeOffset?>(Start).HasColumnType("timestamp with time zone").HasPrecision(6);
        @case.Property<DateTimeOffset?>(End).HasColumnType("timestamp with time zone").HasPrecision(6);
        @case.Property<short?>(StartProof);
        @case.Property<short?>(EndProof);
    }
}

internal sealed record UtcAssignmentPilotCase(int Id, int WorkerId, DateTimeOffset StartAtUtc, DateTimeOffset? EndAtUtc,
    bool SoftDeleted)
{
    internal bool Contains(DateTimeOffset instant) =>
        StartAtUtc <= instant && (EndAtUtc is null || instant < EndAtUtc);

    internal static bool IsCanonical(DateTimeOffset value) =>
        value.Offset == TimeSpan.Zero && value.Ticks % 10 == 0
        && value != DateTimeOffset.MinValue && value != DateTimeOffset.MaxValue;
}

internal sealed class UtcAssignmentPilotStore(UtcAssignmentPilotDbContext database, TenantTransactionExecutor transactions)
{
    internal const short ExplicitInstant = 1;
    internal const short ExplicitOpen = 2;
    internal UtcAssignmentPilotScope Scope => database.Scope;

    internal Task VerifyDatabaseAsync(CancellationToken cancellationToken) =>
        transactions.VerifyPilotDatabaseAsync(Scope, cancellationToken);

    internal async Task<IReadOnlyList<UtcAssignmentPilotCase>> ReadHistoryAsync(CancellationToken cancellationToken)
    {
        await VerifyDatabaseAsync(cancellationToken);
        // A live parent makes the existing parent-visibility filter lossless here. The query
        // does not use Visible<T> or remove tenant filters, and includes soft-deleted cases.
        if (!await database.Clients.AnyAsync(parent => parent.OrganisationId == Scope.OrganisationId
            && parent.Id == Scope.ClientId && !parent.Softdelete, cancellationToken))
            throw new TenantAccessException(AccessFailure.Denied);

        PersistedCase[] rows;
        try
        {
            rows = await database.SocialCases.AsNoTracking()
                .Where(row => row.OrganisationId == Scope.OrganisationId && row.ClientId == Scope.ClientId)
                .Select(row => new PersistedCase(row.Id, row.SocialWorkerId, row.Softdelete, row.StartDate, row.EndDate,
                    EF.Property<DateTimeOffset?>(row, UtcAssignmentPilotDbContext.Start),
                    EF.Property<DateTimeOffset?>(row, UtcAssignmentPilotDbContext.End),
                    EF.Property<short?>(row, UtcAssignmentPilotDbContext.StartProof),
                    EF.Property<short?>(row, UtcAssignmentPilotDbContext.EndProof)))
                .ToArrayAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidCastException or OverflowException)
        {
            throw new TenantAccessException(AccessFailure.Unavailable);
        }
        return ValidateHistory(rows);
    }

    internal async Task<int> AppendAsync(int workerId, DateTimeOffset start, CancellationToken cancellationToken)
    {
        await VerifyDatabaseAsync(cancellationToken);
        if (workerId <= 0 || !UtcAssignmentPilotCase.IsCanonical(start))
            throw new TenantAccessException(AccessFailure.Unavailable);

        var assignment = new SocialCase
        {
            ClientId = Scope.ClientId,
            SocialWorkerId = workerId,
            StartDate = start.DateTime
        };
        assignment.AssignToOrganisation(Scope.OrganisationId);
        var entry = database.SocialCases.Add(assignment);
        entry.Property<DateTimeOffset?>(UtcAssignmentPilotDbContext.Start).CurrentValue = start;
        entry.Property<short?>(UtcAssignmentPilotDbContext.StartProof).CurrentValue = ExplicitInstant;
        entry.Property<short?>(UtcAssignmentPilotDbContext.EndProof).CurrentValue = ExplicitOpen;
        try { await database.SaveChangesAsync(cancellationToken); }
        catch (Exception error) when (UtcAssignmentPilotDbContext.IsIntervalViolation(error))
        {
            throw new SocialCaseTimelineMutationException();
        }
        return assignment.Id;
    }

    internal static IReadOnlyList<UtcAssignmentPilotCase> ValidateHistory(IEnumerable<PersistedCase> rows)
    {
        var history = rows.Select(RequireCanonical).OrderBy(row => row.StartAtUtc).ToArray();
        for (var index = 1; index < history.Length; index++)
        {
            if (history[index - 1].EndAtUtc is not { } end || end > history[index].StartAtUtc)
                throw new TenantAccessException(AccessFailure.Unavailable);
        }
        return history;
    }

    private static UtcAssignmentPilotCase RequireCanonical(PersistedCase row)
    {
        if (row.Id <= 0 || row.WorkerId <= 0 || row.StartProvenance != ExplicitInstant
            || row.StartAtUtc is not { } start || !UtcAssignmentPilotCase.IsCanonical(start)
            || row.LegacyStart != start.DateTime)
            throw new TenantAccessException(AccessFailure.Unavailable);

        var validEnd = row.EndProvenance switch
        {
            ExplicitOpen => row.EndAtUtc is null && row.LegacyEnd is null,
            ExplicitInstant => row.EndAtUtc is { } end && UtcAssignmentPilotCase.IsCanonical(end)
                && end > start && row.LegacyEnd == end.DateTime,
            _ => false
        };
        if (!validEnd)
            throw new TenantAccessException(AccessFailure.Unavailable);

        return new UtcAssignmentPilotCase(row.Id, row.WorkerId, start, row.EndAtUtc, row.SoftDeleted);
    }

    internal sealed record PersistedCase(int Id, int WorkerId, bool SoftDeleted, DateTime LegacyStart, DateTime? LegacyEnd,
        DateTimeOffset? StartAtUtc, DateTimeOffset? EndAtUtc, short? StartProvenance, short? EndProvenance);
}