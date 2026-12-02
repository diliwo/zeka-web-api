using ClientManagement.Core.Entities;
using ClientManagement.Infrastructure.Persistence;
using ClientManagement.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed partial class UtcAssignmentPilotIntegrityTests
{
    private const string InsufficientPrivilege = PostgresErrorCodes.InsufficientPrivilege;
    private const string IntervalConstraint = "CK_SocialCases_UtcAssignmentInterval";
    private const string OverlapConstraint = "EX_SocialCases_UtcAssignmentOverlap";
    private static readonly DateTimeOffset Boundary = new(2026, 11, 1, 6, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan WitnessTimeout = TimeSpan.FromSeconds(15);
    private static Guid Organisation => UtcAssignmentPilotDatabase.Organisation;

    [Fact]
    public async Task Owner_history_is_tenant_scoped_and_runtime_cannot_change_admission_or_its_guard()
    {
        await using var database = new UtcAssignmentPilotDatabase();
        await database.InitializeAsync();
        var quarantined = await SeedAsync(database, Organisation, 1, SeedHistory.UnknownSoftDeleted);
        var verified = await SeedAsync(database, Organisation, 2, SeedHistory.VerifiedSoftDeleted);
        var otherTenant = await SeedAsync(database, Guid.NewGuid(), 3, SeedHistory.VerifiedSoftDeleted);
        string before;
        await using (var owner = await OpenOwnerAsync(database, Organisation))
            before = await SecuritySnapshotAsync(owner);

        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        Assert.False(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, Organisation, quarantined.Client, true));
        Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, Organisation, verified.Client, true));

        await using (var owner = await OpenOwnerAsync(database, Organisation))
        {
            Assert.Equal(before, await SecuritySnapshotAsync(owner));
            Assert.Equal(2L, await VisibleHistoryAsync(owner));
            Assert.Equal(1L, await VisibleHistoryAsync(owner, """WHERE "Softdelete" AND "StartUtcProvenance" IS NULL"""));
            Assert.Equal(1L, await VisibleHistoryAsync(owner, """WHERE "Softdelete" AND "StartUtcProvenance" = 1"""));
            Assert.True(await BooleanAsync(owner, """
                SELECT count(*) = 1 FROM pg_catalog.pg_policies
                WHERE schemaname = 'public' AND tablename = 'SocialCases'
                  AND policyname = 'rls_socialcases_owner_history_select'
                  AND cmd = 'SELECT' AND roles = ARRAY['zeka_client_owner'::name]
                  AND qual = '("OrganisationId" = zeka.current_organisation_id())' AND with_check IS NULL;
                """));
            Assert.True(await BooleanAsync(owner, """
                SELECT NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcanlogin
                  AND c.relrowsecurity AND c.relforcerowsecurity AND c.relowner = r.oid
                  AND p.prosecdef AND p.proowner = r.oid
                  AND p.proconfig = ARRAY['search_path=pg_catalog, public, pg_temp']
                  AND t.tgenabled = 'A' AND t.tgfoid = p.oid
                FROM pg_catalog.pg_roles AS r, pg_catalog.pg_class AS c,
                     pg_catalog.pg_proc AS p, pg_catalog.pg_trigger AS t
                WHERE r.rolname = current_user AND c.oid = 'public."SocialCaseAssignmentAdmissions"'::regclass
                  AND p.oid = 'zeka.guard_socialcase_assignment()'::regprocedure
                  AND t.tgrelid = 'public."SocialCases"'::regclass AND t.tgname = 'trg_socialcase_assignment_guard';
                """));
            Assert.Equal(0, await ExecuteAsync(owner, """UPDATE public."SocialCases" SET "Note" = 'owner change';"""));
            Assert.Equal(0, await ExecuteAsync(owner, """DELETE FROM public."SocialCases";"""));
        }
        await RejectAsync(() => OpenOwnerAsync(database, Organisation),
            async owner => await InsertAsync(owner, verified, verified.Worker, Boundary, null));
        await using (var owner = await OpenOwnerAsync(database, otherTenant.Organisation))
            Assert.Equal(1L, await VisibleHistoryAsync(owner));
        await AssertInvalidTenantAsync(() => OpenOwnerAsync(database, null));
        await AssertInvalidTenantAsync(() => OpenOwnerAsync(database, Organisation, malformed: true));

        await using (var runtime = await OpenRuntimeAsync(database, Organisation))
        {
            Assert.Equal(before, await SecuritySnapshotAsync(runtime));
            Assert.Equal(2L, await VisibleHistoryAsync(runtime));
            Assert.True(await BooleanAsync(runtime, """
                SELECT NOT r.rolsuper AND NOT r.rolbypassrls
                  AND NOT pg_catalog.pg_has_role('zeka_client_owner', 'MEMBER')
                  AND NOT pg_catalog.pg_has_role('zeka_client_migrator', 'MEMBER')
                  AND pg_catalog.has_table_privilege('public."SocialCases"', 'SELECT')
                  AND pg_catalog.has_table_privilege('public."SocialCases"', 'INSERT')
                  AND pg_catalog.has_table_privilege('public."SocialCases"', 'UPDATE')
                  AND pg_catalog.has_table_privilege('public."SocialCases"', 'DELETE')
                  AND NOT pg_catalog.has_schema_privilege('public', 'CREATE')
                  AND NOT pg_catalog.has_schema_privilege('zeka', 'CREATE')
                  AND NOT pg_catalog.has_table_privilege('public."SocialCases"', 'TRUNCATE')
                  AND NOT pg_catalog.has_table_privilege('public."SocialCases"', 'TRIGGER')
                  AND NOT pg_catalog.has_table_privilege('public."SocialCaseAssignmentAdmissions"', 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER,REFERENCES')
                  AND NOT pg_catalog.has_function_privilege('zeka.guard_socialcase_assignment()', 'EXECUTE')
                FROM pg_catalog.pg_roles AS r WHERE r.rolname = current_user;
                """));
        }

        string[] deniedCommands =
        [
            "SET LOCAL ROLE zeka_client_owner",
            "CREATE TABLE public.assignment_integrity_permission_witness (id integer)",
            """TRUNCATE public."SocialCases";""",
            """ALTER TABLE public."SocialCases" DISABLE TRIGGER trg_socialcase_assignment_guard;""",
            """SELECT * FROM public."SocialCaseAssignmentAdmissions";""",
            """UPDATE public."SocialCaseAssignmentAdmissions" SET "IsOpen" = TRUE;""",
            """INSERT INTO public."SocialCaseAssignmentAdmissions" DEFAULT VALUES;""",
            "SELECT zeka.guard_socialcase_assignment()"
        ];
        foreach (var sql in deniedCommands)
            await RejectAsync(() => OpenRuntimeAsync(database, Organisation), session => ExecuteAsync(session, sql));

        await using var notes = await OpenRuntimeAsync(database, Organisation);
        Assert.Equal(1, await ChangeAsync(notes, quarantined, """UPDATE public."SocialCases" SET "Note" = 'synthetic note';"""));
        await notes.Transaction.CommitAsync();
        await using var durable = await OpenRuntimeAsync(database, Organisation);
        Assert.Equal(1L, await VisibleHistoryAsync(durable, """WHERE "Note" = 'synthetic note' AND "StartUtcProvenance" IS NULL"""));
    }

    [Fact]
    public async Task Raw_statements_enforce_quarantine_and_shape_while_deferred_overlap_includes_deleted_history()
    {
        await using var database = new UtcAssignmentPilotDatabase();
        await database.InitializeAsync();
        var verified = await SeedAsync(database, Organisation, 1, SeedHistory.VerifiedSoftDeleted);
        var unknown = await SeedAsync(database, Organisation, 2, SeedHistory.UnknownSoftDeleted);
        var absent = await SeedAsync(database, Organisation, 3);
        var missing = await SeedAsync(database, Organisation, 4);
        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, Organisation, verified.Client, true));
        Assert.False(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, Organisation, unknown.Client, true));
        Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, Organisation, absent.Client, false));

        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            async session => await InsertAsync(session, missing, missing.Worker, Boundary, null));
        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            async session => await InsertAsync(session, absent, absent.Worker, Boundary, null));
        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            async session => await InsertAsync(session, unknown, unknown.Worker, Boundary, null));
        await RejectAsync(() => OpenRuntimeAsync(database, Guid.NewGuid()),
            async session => await InsertAsync(session, verified, verified.Worker, Boundary, null));
        foreach (var tenant in new Guid?[] { null, Organisation })
        {
            await AssertInvalidTenantAsync(() => OpenRuntimeAsync(database, tenant, malformed: tenant.HasValue));
            await using var invalid = await OpenRuntimeAsync(database, tenant, malformed: tenant.HasValue);
            await AssertViolationAsync(() => InsertAsync(invalid, verified, verified.Worker, Boundary, null),
                PostgresErrorCodes.RaiseException);
        }

        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            async session => await InsertAsync(session, verified, verified.Worker, Boundary, null, verified: false));
        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            session => ChangeAsync(session, unknown, """
                UPDATE public."SocialCases" SET "StartAtUtc" = "StartDate" AT TIME ZONE 'UTC',
                    "EndAtUtc" = "EndDate" AT TIME ZONE 'UTC', "StartUtcProvenance" = 1, "EndUtcProvenance" = 1;
                """));
        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            session => ChangeAsync(session, verified, """
                UPDATE public."SocialCases" SET "StartAtUtc" = NULL, "EndAtUtc" = NULL,
                    "StartUtcProvenance" = NULL, "EndUtcProvenance" = NULL;
                """));
        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            session => ChangeAsync(session, verified, """UPDATE public."SocialCases" SET "Softdelete" = FALSE;"""));
        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            session => ChangeAsync(session, verified, """UPDATE public."SocialCases" SET "ClientId" = "ClientId" + 1;"""));
        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            session => ChangeAsync(session, verified, """UPDATE public."SocialCases" SET "OrganisationId" = @other;""",
                command => command.Parameters.AddWithValue("other", Guid.NewGuid())));
        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            session => ChangeAsync(session, verified, """DELETE FROM public."SocialCases";"""));

        await using (var bad = await OpenRuntimeAsync(database, Organisation))
            await AssertViolationAsync(() => InsertAsync(bad, verified, verified.Worker, Boundary, Boundary),
                PostgresErrorCodes.CheckViolation, IntervalConstraint);
        await using (var bad = await OpenRuntimeAsync(database, Organisation))
            await AssertViolationAsync(() => InsertAsync(bad, verified, verified.Worker, Boundary, Boundary.AddHours(-1)),
                PostgresErrorCodes.CheckViolation, IntervalConstraint);
        await using (var bad = await OpenRuntimeAsync(database, Organisation))
            await AssertViolationAsync(() => ChangeAsync(bad, verified, """
                UPDATE public."SocialCases" SET "StartDate" = "StartDate" + interval '1 minute';
                """), PostgresErrorCodes.CheckViolation, IntervalConstraint);
        await using (var bad = await OpenRuntimeAsync(database, Organisation))
            await AssertViolationAsync(() => ChangeAsync(bad, verified, """
                UPDATE public."SocialCases" SET "EndUtcProvenance" = NULL;
                """), PostgresErrorCodes.CheckViolation, IntervalConstraint);

        int adjacentId;
        await using (var adjacent = await OpenRuntimeAsync(database, Organisation))
        {
            adjacentId = await InsertAsync(adjacent, verified, verified.SecondWorker, Boundary, null);
            Assert.Equal(1, await ChangeAsync(adjacent, verified, """UPDATE public."SocialCases" SET "SocialWorkerId" = @worker;""",
                command => command.Parameters.AddWithValue("worker", verified.Worker), adjacentId));
            await adjacent.Transaction.CommitAsync();
        }

        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            session => ChangeAsync(session, verified, """UPDATE public."SocialCases" SET "Softdelete" = TRUE;""", id: adjacentId));

        await using (var conflict = await OpenRuntimeAsync(database, Organisation))
        {
            Assert.True(await InsertAsync(conflict, verified, verified.Worker, Boundary.AddHours(-1), Boundary) > 0);
            await AssertViolationAsync(() => conflict.Transaction.CommitAsync(), PostgresErrorCodes.ExclusionViolation, OverlapConstraint);
        }

        await using (var conflict = await OpenRuntimeAsync(database, Organisation))
        {
            Assert.Equal(1, await ChangeAsync(conflict, verified, """
                UPDATE public."SocialCases" SET "StartAtUtc" = "StartAtUtc" - interval '1 minute',
                    "StartDate" = "StartDate" - interval '1 minute';
                """, id: adjacentId));
            await AssertViolationAsync(() => conflict.Transaction.CommitAsync(), PostgresErrorCodes.ExclusionViolation, OverlapConstraint);
        }

        await using (var durable = await OpenRuntimeAsync(database, Organisation))
        {
            Assert.Equal(3L, await VisibleHistoryAsync(durable));
            Assert.Equal(2L, await VisibleHistoryAsync(durable, """WHERE "Softdelete" """));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Independent_runtime_transactions_both_stage_overlaps_and_at_most_one_commits(bool open, bool sameWorker)
    {
        await using var database = new UtcAssignmentPilotDatabase();
        await database.InitializeAsync();
        var cohort = await SeedAsync(database, Organisation, 1);
        var otherClient = await SeedAsync(database, Organisation, 2);
        var otherTenant = await SeedAsync(database, Guid.NewGuid(), 3);
        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        foreach (var admit in new[] { cohort, otherClient, otherTenant })
            Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, admit.Organisation, admit.Client, true));

        await using var first = await OpenRuntimeAsync(database, Organisation);
        await using var second = await OpenRuntimeAsync(database, Organisation);
        await using var observer = await OpenRuntimeAsync(database, Organisation);
        Assert.NotEqual(first.Connection.ProcessID, second.Connection.ProcessID);
        using var firstWriteDeadline = new CancellationTokenSource(WitnessTimeout);
        var firstId = await InsertAsync(first, cohort, cohort.Worker, Boundary, open ? null : Boundary.AddHours(3),
            cancellationToken: firstWriteDeadline.Token);
        using var secondWriteDeadline = new CancellationTokenSource(WitnessTimeout);
        var secondWrite = InsertAsync(second, cohort, sameWorker ? cohort.Worker : cohort.SecondWorker,
            Boundary.AddHours(1), open ? null : Boundary.AddHours(2), cancellationToken: secondWriteDeadline.Token);
        var waitingOnClosureFence = false;
        var awaitedSecondWrite = false;
        var secondId = 0;
        try
        {
            waitingOnClosureFence = await WaitForClosureFenceAsync(observer, secondWrite, cohort.Organisation,
                first.Connection.ProcessID, second.Connection.ProcessID, secondWriteDeadline.Token);
            if (!waitingOnClosureFence)
            {
                awaitedSecondWrite = true;
                secondId = await secondWrite;
            }
        }
        finally
        {
            if (!awaitedSecondWrite)
                await RollBackOverlappingWritesAsync(first, second, secondWrite, secondWriteDeadline);
        }

        Assert.False(waitingOnClosureFence,
            "The existing organisation-closure advisory lock blocked simultaneous PostgreSQL staging.");

        foreach (var independent in new[] { otherClient, otherTenant })
        {
            await using var separate = await OpenRuntimeAsync(database, independent.Organisation);
            using var independentDeadline = new CancellationTokenSource(WitnessTimeout);
            Assert.True(await InsertAsync(separate, independent, independent.Worker, Boundary, null,
                cancellationToken: independentDeadline.Token) > 0);
            await separate.Transaction.CommitAsync(independentDeadline.Token);
        }

        // Both independently inserted before either attempted COMMIT. Neither used the application's client lock.
        using var commitDeadline = new CancellationTokenSource(WitnessTimeout);
        var attempts = await Task.WhenAll(TryCommitAsync(first, commitDeadline.Token),
            TryCommitAsync(second, commitDeadline.Token));
        Assert.Single(attempts, result => result is null);
        var rejected = Assert.Single(attempts.OfType<PostgresException>());
        Assert.Contains(rejected.SqlState, new[] { PostgresErrorCodes.ExclusionViolation, PostgresErrorCodes.DeadlockDetected });
        if (rejected.SqlState == PostgresErrorCodes.ExclusionViolation)
            Assert.Equal(OverlapConstraint, rejected.ConstraintName);

        await using var readback = await OpenRuntimeAsync(database, Organisation);
        var expected = attempts[0] is null ? firstId : secondId;
        await using var row = readback.Command("""
            SELECT "SchoolRegistrationId" FROM public."SocialCases" WHERE "ClientId" = @client;
            """);
        row.Parameters.AddWithValue("client", cohort.Client);
        await using var result = await row.ExecuteReaderAsync();
        Assert.True(await result.ReadAsync());
        Assert.Equal(expected, result.GetInt32(0));
        Assert.False(await result.ReadAsync());
    }

    [Fact]
    public async Task Different_tenants_can_commit_identical_intervals_while_another_tenant_transaction_is_open()
    {
        await using var database = new UtcAssignmentPilotDatabase();
        await database.InitializeAsync();
        var firstClient = await SeedAsync(database, Organisation, 1);
        var otherClient = await SeedAsync(database, Organisation, 2);
        var otherTenant = await SeedAsync(database, Guid.NewGuid(), 3);
        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        foreach (var cohort in new[] { firstClient, otherClient, otherTenant })
            Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, cohort.Organisation, cohort.Client, true));

        var end = Boundary.AddHours(1);
        await using var first = await OpenRuntimeAsync(database, firstClient.Organisation);
        await using var second = await OpenRuntimeAsync(database, otherTenant.Organisation);
        Assert.NotEqual(first.Connection.ProcessID, second.Connection.ProcessID);
        using var concurrentDeadline = new CancellationTokenSource(WitnessTimeout);
        var firstId = await InsertAsync(first, firstClient, firstClient.Worker, Boundary, end,
            cancellationToken: concurrentDeadline.Token);
        var secondId = await InsertAsync(second, otherTenant, otherTenant.Worker, Boundary, end,
            cancellationToken: concurrentDeadline.Token);

        await second.Transaction.CommitAsync(concurrentDeadline.Token);
        await AssertVisibleAsync(otherTenant.Organisation, (secondId, otherTenant.Client));
        await AssertVisibleAsync(firstClient.Organisation);
        await first.Transaction.CommitAsync(concurrentDeadline.Token);

        await using var third = await OpenRuntimeAsync(database, otherClient.Organisation);
        using var separateDeadline = new CancellationTokenSource(WitnessTimeout);
        var thirdId = await InsertAsync(third, otherClient, otherClient.Worker, Boundary, end,
            cancellationToken: separateDeadline.Token);
        await third.Transaction.CommitAsync(separateDeadline.Token);

        await AssertVisibleAsync(firstClient.Organisation, (firstId, firstClient.Client), (thirdId, otherClient.Client));
        await AssertVisibleAsync(otherTenant.Organisation, (secondId, otherTenant.Client));

        async Task AssertVisibleAsync(Guid tenant, params (int Case, int Client)[] expected)
        {
            await using var session = await OpenRuntimeAsync(database, tenant);
            using var readDeadline = new CancellationTokenSource(WitnessTimeout);
            await using var command = session.Command("""
                SELECT "SchoolRegistrationId", "ClientId", "StartAtUtc", "EndAtUtc"
                FROM public."SocialCases" ORDER BY "SchoolRegistrationId";
                """);
            await using var rows = await command.ExecuteReaderAsync(readDeadline.Token);
            foreach (var row in expected)
            {
                Assert.True(await rows.ReadAsync(readDeadline.Token));
                Assert.Equal(row.Case, rows.GetInt32(0));
                Assert.Equal(row.Client, rows.GetInt32(1));
                Assert.Equal(Boundary, rows.GetFieldValue<DateTimeOffset>(2));
                Assert.Equal(end, rows.GetFieldValue<DateTimeOffset>(3));
            }
            Assert.False(await rows.ReadAsync(readDeadline.Token));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revocation_and_effective_writes_order_on_the_admission_row(bool writerFirst)
    {
        await using var database = new UtcAssignmentPilotDatabase();
        await database.InitializeAsync();
        var cohort = await SeedAsync(database, Organisation, 1);
        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, Organisation, cohort.Client, true));

        await using var writer = await OpenRuntimeAsync(database, Organisation);
        await using var revoker = await OpenOwnerAsync(database, Organisation);
        await using var observer = await OpenRuntimeAsync(database, Organisation);

        Task<bool> CloseAsync() => UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(
            revoker.Connection, revoker.Transaction, Organisation, cohort.Client, false);
        Task<int> WriteAsync() => InsertAsync(writer, cohort, cohort.Worker, Boundary, Boundary.AddHours(1));

        if (writerFirst)
        {
            Assert.True(await WriteAsync() > 0);
            var pending = CloseAsync();
            await AssertBlockedByAsync(observer, revoker.Connection.ProcessID, writer.Connection.ProcessID);
            await writer.Transaction.CommitAsync();
            Assert.True(await pending.WaitAsync(WitnessTimeout));
            await revoker.Transaction.CommitAsync();
        }
        else
        {
            Assert.True(await CloseAsync());
            var pending = WriteAsync();
            await AssertBlockedByAsync(observer, writer.Connection.ProcessID, revoker.Connection.ProcessID);
            await revoker.Transaction.CommitAsync();
            await AssertViolationAsync(() => pending.WaitAsync(WitnessTimeout), InsufficientPrivilege);
        }

        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            async session => await InsertAsync(session, cohort, cohort.Worker, Boundary.AddHours(1), null));
        Assert.Equal(writerFirst ? 1L : 0L, await VisibleHistoryAsync(observer));
    }

    private static async Task AssertBlockedByAsync(Session observer, int blockedPid, int blockerPid)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        await using var command = observer.Command("SELECT @blocker = ANY(pg_catalog.pg_blocking_pids(@blocked));");
        command.Parameters.AddWithValue("blocker", blockerPid);
        command.Parameters.AddWithValue("blocked", blockedPid);
        while (started.Elapsed < WitnessTimeout)
        {
            if (await command.ExecuteScalarAsync() is true)
                return;
            await Task.Delay(50);
        }
        Assert.True(false, "The known active transaction did not block the competing transaction on admission.");
    }

    private static async Task<bool> WaitForClosureFenceAsync(Session observer, Task pending, Guid organisation,
        int holderPid, int waiterPid, CancellationToken cancellationToken)
    {
        await using var command = observer.Command("""
            SELECT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_locks AS holder
                JOIN pg_catalog.pg_locks AS waiter
                  USING (locktype, database, classid, objid, objsubid)
                WHERE holder.pid = @holder AND waiter.pid = @waiter
                  AND holder.granted AND NOT waiter.granted
                  AND holder.locktype = 'advisory'
                  AND holder.mode = 'ExclusiveLock' AND waiter.mode = 'ExclusiveLock'
                  AND holder.objsubid = 1
                  AND ((holder.classid::bigint << 32) | holder.objid::bigint) =
                      pg_catalog.hashtextextended(pg_catalog.lower(@organisation::uuid::text), 0)
                  AND holder.pid = ANY(pg_catalog.pg_blocking_pids(waiter.pid))
            );
            """);
        command.Parameters.AddWithValue("holder", holderPid);
        command.Parameters.AddWithValue("waiter", waiterPid);
        command.Parameters.AddWithValue("organisation", organisation);
        while (!pending.IsCompleted)
        {
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
                return true;
            await Task.Delay(50, cancellationToken);
        }
        return false;
    }

    private static async Task RollBackOverlappingWritesAsync(Session first, Session second, Task pending,
        CancellationTokenSource writeDeadline)
    {
        try
        {
            await RollBackAsync(first);
        }
        finally
        {
            try
            {
                await writeDeadline.CancelAsync();
                await pending;
            }
            catch (OperationCanceledException) when (writeDeadline.IsCancellationRequested)
            {
            }
            catch (PostgresException exception) when (writeDeadline.IsCancellationRequested
                && exception.SqlState == PostgresErrorCodes.QueryCanceled)
            {
            }
            finally
            {
                await RollBackAsync(second);
            }
        }
    }

    private static async Task RollBackAsync(Session session)
    {
        if (session.Connection.State != System.Data.ConnectionState.Open || session.Transaction.Connection is null)
            return;
        using var deadline = new CancellationTokenSource(WitnessTimeout);
        await session.Transaction.RollbackAsync(deadline.Token);
    }

    private static async Task<PostgresException?> TryCommitAsync(Session session, CancellationToken cancellationToken)
    {
        try
        {
            await session.Transaction.CommitAsync(cancellationToken);
            return null;
        }
        catch (PostgresException exception)
        {
            return exception;
        }
    }

    private static async Task AssertViolationAsync(Func<Task> execute, string state, string? constraint = null)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(execute);
        Assert.Equal(state, error.SqlState);
        Assert.Equal(constraint, error.ConstraintName);
    }

    private static async Task RejectAsync(Func<Task<Session>> connect, Func<Session, Task> execute)
    {
        await using var session = await connect();
        await AssertViolationAsync(() => execute(session), InsufficientPrivilege);
    }

    private static async Task AssertInvalidTenantAsync(Func<Task<Session>> connect)
    {
        await using var session = await connect();
        await AssertViolationAsync(() => VisibleHistoryAsync(session), PostgresErrorCodes.RaiseException);
    }

    private static async Task<Session> OpenOwnerAsync(UtcAssignmentPilotDatabase database, Guid? organisation,
        bool malformed = false) => await OpenAsync(database.MigratorConnectionString, "zeka_client_owner",
            "zeka_client_migrator", organisation, malformed);

    private static async Task<Session> OpenRuntimeAsync(UtcAssignmentPilotDatabase database, Guid? organisation,
        bool malformed = false) => await OpenAsync(database.RuntimeConnectionString, "zeka_client_runtime",
            "zeka_client_runtime", organisation, malformed);

    private static async Task<Session> OpenAsync(string connectionString, string role, string login, Guid? organisation,
        bool malformed)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync();
            var session = new Session(connection, await connection.BeginTransactionAsync());
            if (role != login)
                await ExecuteAsync(session, "SET LOCAL ROLE zeka_client_owner;");
            Assert.True(await BooleanAsync(session, """
                SELECT current_user::text = @role AND session_user::text = @login;
                """, command =>
            {
                command.Parameters.AddWithValue("role", role);
                command.Parameters.AddWithValue("login", login);
            }));
            if (organisation.HasValue)
            {
                await using var context = session.Command("SELECT set_config('zeka.organisation_id', @tenant, true);");
                context.Parameters.AddWithValue("tenant", malformed ? "invalid-tenant" : organisation.Value.ToString("D"));
                await context.ExecuteNonQueryAsync();
            }
            return session;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<bool> BooleanAsync(Session session, string sql, Action<NpgsqlCommand>? bind = null)
    {
        await using var command = session.Command(sql);
        bind?.Invoke(command);
        return Assert.IsType<bool>(await command.ExecuteScalarAsync());
    }

    private static async Task<int> ExecuteAsync(Session session, string sql)
    {
        await using var command = session.Command(sql);
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> VisibleHistoryAsync(Session session, string where = "")
    {
        await using var command = session.Command("""SELECT count(*) FROM public."SocialCases" """ + where);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    private static async Task<int> ChangeAsync(Session session, Cohort cohort, string sql,
        Action<NpgsqlCommand>? bind = null, int? id = null)
    {
        await using var command = session.Command(sql.TrimEnd(';') + """ WHERE "SchoolRegistrationId" = @case;""");
        command.Parameters.AddWithValue("case", id ?? cohort.Case);
        bind?.Invoke(command);
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> SecuritySnapshotAsync(Session session)
    {
        await using var command = session.Command("""
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(jsonb_build_array(oid, rolname, rolsuper, rolinherit, rolcreaterole,
                         rolcreatedb, rolcanlogin, rolreplication, rolbypassrls) ORDER BY rolname)
                 FROM pg_catalog.pg_roles AS r
                 WHERE r.rolname IN ('zeka_client_owner', 'zeka_client_migrator', 'zeka_client_runtime')),
                (SELECT jsonb_agg(to_jsonb(m) ORDER BY m.roleid, m.member, m.grantor)
                 FROM pg_catalog.pg_auth_members AS m
                 WHERE EXISTS (SELECT FROM pg_catalog.pg_roles AS r
                   WHERE r.oid IN (m.roleid, m.member)
                     AND r.rolname IN ('zeka_client_owner', 'zeka_client_migrator', 'zeka_client_runtime'))),
                (SELECT jsonb_build_array(relowner, relacl, relrowsecurity, relforcerowsecurity)
                 FROM pg_catalog.pg_class WHERE oid = 'public."SocialCases"'::regclass),
                (SELECT jsonb_agg(to_jsonb(p) ORDER BY p.policyname) FROM pg_catalog.pg_policies AS p
                 WHERE schemaname = 'public' AND tablename = 'SocialCases'
                   AND roles = ARRAY['zeka_client_runtime'::name]),
                (SELECT jsonb_agg(jsonb_build_array(nspname, nspowner, nspacl) ORDER BY nspname)
                 FROM pg_catalog.pg_namespace WHERE nspname IN ('public', 'zeka'))
            )::text;
            """);
        return Assert.IsType<string>(await command.ExecuteScalarAsync());
    }

    private static async Task<int> InsertAsync(Session session, Cohort cohort, int worker, DateTimeOffset start,
        DateTimeOffset? end, bool verified = true, CancellationToken cancellationToken = default)
    {
        await using var command = session.Command("""
            INSERT INTO public."SocialCases" (
                "OrganisationId", "ClientId", "SocialWorkerId", "StartDate", "EndDate",
                "StartAtUtc", "EndAtUtc", "StartUtcProvenance", "EndUtcProvenance",
                "Softdelete", "Created", "CreatedBy", "LastModifiedBy")
            VALUES (@tenant, @client, @worker, @start AT TIME ZONE 'UTC', @end AT TIME ZONE 'UTC',
                @utcStart, @utcEnd, @startProof, @endProof, FALSE,
                @start AT TIME ZONE 'UTC', 'integrity fixture', 'integrity fixture')
            RETURNING "SchoolRegistrationId";
            """);
        command.Parameters.AddWithValue("tenant", cohort.Organisation);
        command.Parameters.AddWithValue("client", cohort.Client);
        command.Parameters.AddWithValue("worker", worker);
        command.Parameters.AddWithValue("start", NpgsqlDbType.TimestampTz, start);
        command.Parameters.AddWithValue("end", NpgsqlDbType.TimestampTz, end.HasValue ? end.Value : DBNull.Value);
        command.Parameters.AddWithValue("utcStart", NpgsqlDbType.TimestampTz, verified ? start : DBNull.Value);
        command.Parameters.AddWithValue("utcEnd", NpgsqlDbType.TimestampTz, verified && end.HasValue ? end.Value : DBNull.Value);
        command.Parameters.AddWithValue("startProof", NpgsqlDbType.Smallint, verified ? (short)1 : DBNull.Value);
        command.Parameters.AddWithValue("endProof", NpgsqlDbType.Smallint, verified ? (short)(end.HasValue ? 1 : 2) : DBNull.Value);
        return Assert.IsType<int>(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<Cohort> SeedAsync(UtcAssignmentPilotDatabase database, Guid organisation, int sequence,
        SeedHistory history = SeedHistory.None)
    {
        await using var runtime = await OpenRuntimeAsync(database, organisation);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(runtime.Connection).Options;
        await using var context = new ApplicationDbContext(options, TenantEnforcementTests.Scope(organisation));
        await context.Database.UseTransactionAsync(runtime.Transaction);
        var client = SyntheticClient.Create(SyntheticClient.Niss(sequence: sequence));
        client.ReferenceNumber = $"integrity-fixture-{sequence}";
        var firstWorker = NewWorker("First");
        var secondWorker = NewWorker("Second");
        context.AddRange(client, firstWorker, secondWorker);
        SocialCase? prior = null;
        if (history != SeedHistory.None)
        {
            prior = new SocialCase(client, DateTime.SpecifyKind(Boundary.AddHours(-2).UtcDateTime, DateTimeKind.Unspecified),
                firstWorker)
            {
                EndDate = DateTime.SpecifyKind(Boundary.UtcDateTime, DateTimeKind.Unspecified),
                Softdelete = true
            };
            context.Add(prior);
        }
        await context.SaveChangesAsync();
        var cohort = new Cohort(organisation, client.Id, firstWorker.Id, secondWorker.Id, prior?.Id ?? 0);
        if (history == SeedHistory.VerifiedSoftDeleted)
            Assert.Equal(1, await ChangeAsync(runtime, cohort, """
                UPDATE public."SocialCases" SET "StartAtUtc" = "StartDate" AT TIME ZONE 'UTC',
                    "EndAtUtc" = "EndDate" AT TIME ZONE 'UTC', "StartUtcProvenance" = 1, "EndUtcProvenance" = 1;
                """));
        await runtime.Transaction.CommitAsync();
        return cohort;
    }

    private static SocialWorker NewWorker(string label)
    {
        var worker = new SocialWorker();
        worker.ApplyProjection(Guid.NewGuid(), 1, Guid.NewGuid(), true, "Fictional", label,
            Guid.NewGuid().ToString("N"), "UTC Pilot", "UTC");
        return worker;
    }

    private enum SeedHistory { None, VerifiedSoftDeleted, UnknownSoftDeleted }
    private sealed record Cohort(Guid Organisation, int Client, int Worker, int SecondWorker, int Case);

    private sealed record Session(NpgsqlConnection Connection, NpgsqlTransaction Transaction) : IAsyncDisposable
    {
        internal NpgsqlCommand Command(string sql) => new(sql, Connection, Transaction) { CommandTimeout = 20 };

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }
}
