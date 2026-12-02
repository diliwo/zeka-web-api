using Npgsql;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed partial class UtcAssignmentPilotIntegrityTests
{
    [Fact]
    public async Task Constraint_witness_controls_commit_while_the_first_assignment_is_still_open()
    {
        await using var database = UtcAssignmentPilotDatabase.CreateConstraintWitness();
        await database.InitializeAsync();
        var primary = await SeedAsync(database, Organisation, 1);
        var otherClient = await SeedAsync(database, Organisation, 2);
        var otherTenant = await SeedAsync(database, Guid.NewGuid(), 3);
        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        await database.VerifyConstraintWitnessAfterInstallAsync();

        foreach (var cohort in new[] { primary, otherClient, otherTenant })
            Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(
                database, cohort.Organisation, cohort.Client, true));

        await using var first = await OpenRuntimeAsync(database, primary.Organisation);
        await using var adjacent = await OpenRuntimeAsync(database, primary.Organisation);
        await using var separateClient = await OpenRuntimeAsync(database, otherClient.Organisation);
        await using var separateTenant = await OpenRuntimeAsync(database, otherTenant.Organisation);
        var writers = new[] { first, adjacent, separateClient, separateTenant };
        Assert.Equal(writers.Length, writers.Select(writer => writer.Connection.ProcessID).Distinct().Count());

        var end = Boundary.AddHours(1);
        using var stageDeadline = new CancellationTokenSource(WitnessTimeout);
        var firstId = await InsertAsync(first, primary, primary.Worker, Boundary, end,
            cancellationToken: stageDeadline.Token);
        var adjacentId = await InsertAsync(adjacent, primary, primary.SecondWorker, end, null,
            cancellationToken: stageDeadline.Token);
        var clientId = await InsertAsync(separateClient, otherClient, otherClient.Worker, Boundary, end,
            cancellationToken: stageDeadline.Token);
        var tenantId = await InsertAsync(separateTenant, otherTenant, otherTenant.Worker, Boundary, end,
            cancellationToken: stageDeadline.Token);

        using (var commitDeadline = new CancellationTokenSource(WitnessTimeout))
        {
            await adjacent.Transaction.CommitAsync(commitDeadline.Token);
            await separateClient.Transaction.CommitAsync(commitDeadline.Token);
            await separateTenant.Transaction.CommitAsync(commitDeadline.Token);
        }

        // Every control committed while the first writer still held its open transaction.
        await AssertConstraintWitnessRowsAsync(database, primary.Organisation,
            (adjacentId, primary.Client, primary.SecondWorker, end, null),
            (clientId, otherClient.Client, otherClient.Worker, Boundary, end));
        await AssertConstraintWitnessRowsAsync(database, otherTenant.Organisation,
            (tenantId, otherTenant.Client, otherTenant.Worker, Boundary, end));

        using (var commitDeadline = new CancellationTokenSource(WitnessTimeout))
            await first.Transaction.CommitAsync(commitDeadline.Token);

        await AssertConstraintWitnessRowsAsync(database, primary.Organisation,
            (firstId, primary.Client, primary.Worker, Boundary, end),
            (adjacentId, primary.Client, primary.SecondWorker, end, null),
            (clientId, otherClient.Client, otherClient.Worker, Boundary, end));
        await AssertConstraintWitnessRowsAsync(database, otherTenant.Organisation,
            (tenantId, otherTenant.Client, otherTenant.Worker, Boundary, end));
    }

    [Fact]
    public async Task Constraint_witness_keeps_tenant_admission_and_runtime_denials()
    {
        await using var database = UtcAssignmentPilotDatabase.CreateConstraintWitness();
        await database.InitializeAsync();
        var admitted = await SeedAsync(database, Organisation, 1);
        var unknown = await SeedAsync(database, Organisation, 2, SeedHistory.UnknownSoftDeleted);
        var closed = await SeedAsync(database, Organisation, 3);
        var missing = await SeedAsync(database, Organisation, 4);
        var foreign = await SeedAsync(database, Guid.NewGuid(), 5, SeedHistory.VerifiedSoftDeleted);
        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        await database.VerifyConstraintWitnessAfterInstallAsync();

        Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(
            database, admitted.Organisation, admitted.Client, true));
        Assert.False(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(
            database, unknown.Organisation, unknown.Client, true));
        Assert.Throws<InvalidOperationException>(() => database.BindClient(admitted.Client));

        await using (var owner = await OpenOwnerAsync(database, Organisation))
        {
            Assert.Equal(1L, await VisibleHistoryAsync(owner));
            Assert.Equal(1L, await VisibleHistoryAsync(owner, """WHERE "Softdelete" AND "StartUtcProvenance" IS NULL"""));
            await using var admission = owner.Command("""
                INSERT INTO public."SocialCaseAssignmentAdmissions" ("OrganisationId", "ClientId")
                VALUES (@tenant, @client)
                RETURNING "IsOpen";
                """);
            admission.Parameters.AddWithValue("tenant", closed.Organisation);
            admission.Parameters.AddWithValue("client", closed.Client);
            Assert.False(Assert.IsType<bool>(await admission.ExecuteScalarAsync()));
            await owner.Transaction.CommitAsync();
        }

        await RejectAsync(() => OpenOwnerAsync(database, Organisation),
            async owner => await InsertAsync(owner, admitted, admitted.Worker, Boundary, null));
        await AssertInvalidTenantAsync(() => OpenOwnerAsync(database, null));
        await AssertInvalidTenantAsync(() => OpenOwnerAsync(database, Organisation, malformed: true));

        foreach (var cohort in new[] { unknown, closed, missing })
            await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
                async runtime => await InsertAsync(runtime, cohort, cohort.Worker, Boundary, null));

        await using (var remote = await OpenRuntimeAsync(database, foreign.Organisation))
        {
            Assert.Equal(1L, await VisibleHistoryAsync(remote));
            Assert.Equal(1L, await VisibleHistoryAsync(remote, """WHERE "Softdelete" AND "StartUtcProvenance" = 1"""));
            await AssertViolationAsync(() => InsertAsync(remote, admitted, admitted.Worker, Boundary, null),
                InsufficientPrivilege);
        }

        foreach (var tenant in new Guid?[] { null, Organisation })
        {
            await AssertInvalidTenantAsync(() => OpenRuntimeAsync(database, tenant, malformed: tenant.HasValue));
            await using var invalid = await OpenRuntimeAsync(database, tenant, malformed: tenant.HasValue);
            await AssertViolationAsync(() => InsertAsync(invalid, admitted, admitted.Worker, Boundary, null),
                PostgresErrorCodes.RaiseException);
        }

        await using (var runtime = await OpenRuntimeAsync(database, Organisation))
        {
            var rejection = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertAsync(runtime, admitted, admitted.Worker, Boundary, Boundary));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rejection.SqlState);
            Assert.Equal("public", rejection.SchemaName);
            Assert.Equal("SocialCases", rejection.TableName);
            Assert.Equal(IntervalConstraint, rejection.ConstraintName);
        }

        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            async runtime => await InsertAsync(runtime, admitted, admitted.Worker, Boundary, null, verified: false));
        await RejectAsync(() => OpenRuntimeAsync(database, Organisation),
            runtime => ChangeAsync(runtime, unknown, """
                UPDATE public."SocialCases" SET "StartAtUtc" = "StartDate" AT TIME ZONE 'UTC',
                    "EndAtUtc" = "EndDate" AT TIME ZONE 'UTC', "StartUtcProvenance" = 1, "EndUtcProvenance" = 1;
                """));

        string[] deniedCommands =
        [
            "SET LOCAL ROLE zeka_client_owner",
            "SET LOCAL ROLE zeka_client_migrator",
            "CREATE TABLE public.constraint_witness_permission_probe (id integer)",
            """TRUNCATE public."SocialCases";""",
            """ALTER TABLE public."SocialCases" DISABLE TRIGGER trg_socialcase_assignment_guard;""",
            """SELECT * FROM public."SocialCaseAssignmentAdmissions";""",
            """UPDATE public."SocialCaseAssignmentAdmissions" SET "IsOpen" = TRUE;""",
            """INSERT INTO public."SocialCaseAssignmentAdmissions" DEFAULT VALUES;""",
            "SELECT zeka.guard_socialcase_assignment()"
        ];
        foreach (var sql in deniedCommands)
            await RejectAsync(() => OpenRuntimeAsync(database, Organisation), session => ExecuteAsync(session, sql));

        await using var durable = await OpenRuntimeAsync(database, Organisation);
        Assert.True(await BooleanAsync(durable, """
            SELECT count(*) = 1 AND pg_catalog.bool_and(
                "SchoolRegistrationId" = @case AND "ClientId" = @client AND "SocialWorkerId" = @worker
                AND "Softdelete" AND "StartAtUtc" IS NULL AND "EndAtUtc" IS NULL
                AND "StartUtcProvenance" IS NULL AND "EndUtcProvenance" IS NULL)
            FROM public."SocialCases";
            """, command =>
        {
            command.Parameters.AddWithValue("case", unknown.Case);
            command.Parameters.AddWithValue("client", unknown.Client);
            command.Parameters.AddWithValue("worker", unknown.Worker);
        }));
    }
}
