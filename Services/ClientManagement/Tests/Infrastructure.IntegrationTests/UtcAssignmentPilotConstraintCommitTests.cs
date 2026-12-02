using Npgsql;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed partial class UtcAssignmentPilotIntegrityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Constraint_witness_stages_both_overlaps_and_rejects_the_later_commit(bool open, bool sameWorker)
    {
        await ProveConstraintWitnessAsync(open ? null : Boundary.AddHours(3), open ? null : Boundary.AddHours(2),
            sameWorker, rollbackFirst: false);
    }

    [Fact]
    public async Task Constraint_witness_commits_the_staged_writer_after_its_blocker_rolls_back()
    {
        await ProveConstraintWitnessAsync(Boundary.AddHours(3), null, sameWorker: false, rollbackFirst: true);
    }

    private static async Task ProveConstraintWitnessAsync(DateTimeOffset? firstEnd, DateTimeOffset? secondEnd,
        bool sameWorker, bool rollbackFirst)
    {
        await using var database = UtcAssignmentPilotDatabase.CreateConstraintWitness();
        await database.InitializeAsync();
        var cohort = await SeedAsync(database, Organisation, 1);
        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        await database.VerifyConstraintWitnessAfterInstallAsync();
        Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, Organisation, cohort.Client, true));

        await using var first = await OpenRuntimeAsync(database, Organisation);
        await using var second = await OpenRuntimeAsync(database, Organisation);
        await using var observer = await OpenRuntimeAsync(database, Organisation);
        Assert.NotEqual(first.Connection.ProcessID, second.Connection.ProcessID);
        using var stageDeadline = new CancellationTokenSource(WitnessTimeout);
        var firstId = await InsertAsync(first, cohort, cohort.Worker, Boundary, firstEnd,
            cancellationToken: stageDeadline.Token);
        var secondStart = Boundary.AddHours(1);
        var secondWorker = sameWorker ? cohort.Worker : cohort.SecondWorker;
        var secondId = await InsertAsync(second, cohort, secondWorker, secondStart, secondEnd,
            cancellationToken: stageDeadline.Token);
        Assert.NotEqual(firstId, secondId);

        // Only the second INSERT sees a potential overlap. Its deferred recheck waits on the first transaction.
        using var commitDeadline = new CancellationTokenSource(WitnessTimeout);
        var secondCommit = TryCommitAsync(second, commitDeadline.Token);
        try
        {
            Assert.True(await WaitForExclusionRecheckAsync(observer, secondCommit, first.Connection.ProcessID,
                second.Connection.ProcessID, commitDeadline.Token),
                "The second COMMIT did not wait for the first PostgreSQL transaction ID.");
            if (rollbackFirst)
            {
                await first.Transaction.RollbackAsync(commitDeadline.Token);
                Assert.True(await secondCommit is null, "The staged second assignment did not commit after the first transaction rolled back.");
            }
            else
            {
                await first.Transaction.CommitAsync(commitDeadline.Token);
                var rejected = await secondCommit;
                Assert.NotNull(rejected);
                Assert.Equal(PostgresErrorCodes.ExclusionViolation, rejected!.SqlState);
                Assert.Equal("public", rejected.SchemaName);
                Assert.Equal("SocialCases", rejected.TableName);
                Assert.Equal(OverlapConstraint, rejected.ConstraintName);
            }
        }
        finally
        {
            if (!secondCommit.IsCompleted)
                await RollBackOverlappingWritesAsync(first, second, secondCommit, commitDeadline);
        }

        var expected = rollbackFirst
            ? (secondId, cohort.Client, secondWorker, secondStart, secondEnd)
            : (firstId, cohort.Client, cohort.Worker, Boundary, firstEnd);
        await AssertConstraintWitnessRowsAsync(database, Organisation, expected);
    }

    private static async Task<bool> WaitForExclusionRecheckAsync(Session observer, Task pending, int holderPid,
        int waiterPid, CancellationToken cancellationToken)
    {
        await using var command = observer.Command("""
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_locks AS holder
                JOIN pg_catalog.pg_locks AS waiter USING (locktype, transactionid)
                WHERE holder.pid = @holder AND waiter.pid = @waiter
                  AND holder.granted AND NOT waiter.granted
                  AND holder.locktype = 'transactionid'
                  AND holder.mode = 'ExclusiveLock' AND waiter.mode = 'ShareLock'
                  AND holder.pid = ANY(pg_catalog.pg_blocking_pids(waiter.pid))
            );
            """);
        command.Parameters.AddWithValue("holder", holderPid);
        command.Parameters.AddWithValue("waiter", waiterPid);
        while (!pending.IsCompleted)
        {
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
                return true;
            await Task.Delay(50, cancellationToken);
        }
        return false;
    }

    private static async Task AssertConstraintWitnessRowsAsync(UtcAssignmentPilotDatabase database, Guid tenant,
        params (int Id, int Client, int Worker, DateTimeOffset Start, DateTimeOffset? End)[] expected)
    {
        Assert.False(new NpgsqlConnectionStringBuilder(database.RuntimeConnectionString).Pooling);
        await using var session = await OpenRuntimeAsync(database, tenant);
        using var deadline = new CancellationTokenSource(WitnessTimeout);
        await using var command = session.Command("""
            SELECT "SchoolRegistrationId", "ClientId", "SocialWorkerId", "StartAtUtc", "EndAtUtc",
                   "StartDate", "EndDate", "StartUtcProvenance", "EndUtcProvenance", "Softdelete"
            FROM public."SocialCases" ORDER BY "SchoolRegistrationId";
            """);
        await using var reader = await command.ExecuteReaderAsync(deadline.Token);
        foreach (var row in expected)
        {
            Assert.True(await reader.ReadAsync(deadline.Token));
            Assert.Equal(row.Id, reader.GetInt32(0));
            Assert.Equal(row.Client, reader.GetInt32(1));
            Assert.Equal(row.Worker, reader.GetInt32(2));
            Assert.Equal(row.Start, reader.GetFieldValue<DateTimeOffset>(3));
            Assert.Equal<DateTimeOffset?>(row.End, reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4));
            Assert.Equal(row.Start.ToUniversalTime().DateTime, reader.GetDateTime(5));
            Assert.Equal<DateTime?>(row.End?.ToUniversalTime().DateTime, reader.IsDBNull(6) ? null : reader.GetDateTime(6));
            Assert.Equal((short)1, reader.GetInt16(7));
            Assert.Equal((short)(row.End.HasValue ? 1 : 2), reader.GetInt16(8));
            Assert.False(reader.GetBoolean(9));
        }
        Assert.False(await reader.ReadAsync(deadline.Token));
    }
}
