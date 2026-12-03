using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Net;
using System.Text.Json;
using ClientManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed partial class BeneficiaryCreationPostgreSqlTests
{
    [Fact]
    public async Task Concurrent_same_key_creates_return_one_durably_assigned_beneficiary()
    {
        var access = new CurrentAccess();
        await SeedWorkerAsync(access);
        var probe = new FirstCreationReceiptRead();
        await using var app = await HostAsync(access, Fixture.Settings(access.Organisation), probe);
        await using var monitor = await OpenRestrictedAsync();
        using var firstClient = app.GetTestClient();
        using var secondClient = app.GetTestClient();
        var key = Guid.NewGuid().ToString("D");

        var firstRequest = SendAsync(firstClient, access, key, HttpMethod.Post);
        var ready = await Task.WhenAny(probe.FirstRead, firstRequest).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(probe.FirstRead, ready);

        Task<HttpResponseMessage> secondRequest;
        bool blocked;
        try
        {
            secondRequest = SendAsync(secondClient, access, key, HttpMethod.Post);
            blocked = await WaitForAdvisoryWaitAsync(monitor, await probe.FirstRead, secondRequest);
        }
        finally
        {
            probe.Resume();
        }

        await Task.WhenAll(firstRequest, secondRequest);
        using var first = await firstRequest;
        using var second = await secondRequest;
        Assert.True(blocked, "PostgreSQL must observe the second request waiting behind the first.");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var clientId = await ReadClientIdAsync(first);
        Assert.Equal(clientId, await ReadClientIdAsync(second));
        Assert.Equal(2, probe.ReceiptReads);
        Assert.Equal(2, access.Observations);
        Assert.Equal((1L, 1L, 1L), await ReadCommittedCountsAsync(access.Organisation));

        using var receipt = await SendAsync(firstClient, access, key, HttpMethod.Get);
        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        Assert.Equal(clientId, await ReadClientIdAsync(receipt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lost_creation_commit_ack_renews_authority_without_replaying_the_write(bool revokeAfterCommit)
    {
        var fault = new LostCreationCommitAcknowledgement();
        var access = new CurrentAccess(() => revokeAfterCommit && fault.AcknowledgementLost);
        await SeedWorkerAsync(access);
        await using var app = await HostAsync(access, Fixture.Settings(access.Organisation), fault);
        using var client = app.GetTestClient();
        var key = Guid.NewGuid().ToString("D");

        using var response = await SendAsync(client, access, key, HttpMethod.Post);

        Assert.True(fault.AcknowledgementLost);
        Assert.Equal(2, access.Observations);
        Assert.Equal((1L, 1L, 1L), await ReadCommittedCountsAsync(access.Organisation));
        if (revokeAfterCommit)
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain("clientId", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal([IsolationLevel.ReadCommitted], fault.Started);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal([IsolationLevel.ReadCommitted, IsolationLevel.RepeatableRead], fault.Started);
            var clientId = await ReadClientIdAsync(response);
            using var receipt = await SendAsync(client, access, key, HttpMethod.Get);
            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
            Assert.Equal(clientId, await ReadClientIdAsync(receipt));
        }
    }

    [Fact]
    public async Task Worker_deactivation_winning_the_database_lock_race_prevents_assignment()
    {
        var access = new CurrentAccess();
        var workerId = await SeedWorkerAsync(access);
        await using var app = await HostAsync(access, Fixture.Settings(access.Organisation));
        await using var monitor = await OpenRestrictedAsync();
        await using var projection = await OpenRestrictedAsync();
        await using var transaction = await projection.BeginTransactionAsync();
        await SelectOrganisationAsync(transaction, access.Organisation);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(projection).Options;
        await using var context = new ApplicationDbContext(options, TenantEnforcementTests.Scope(access.Organisation));
        await context.Database.UseTransactionAsync(transaction);
        var worker = await context.SocialWorkers.SingleAsync(w =>
            w.Id == workerId && w.OrganisationId == access.Organisation);
        worker.ApplyProjection(access.Membership, 2, Guid.NewGuid(), false, worker.FirstName, worker.LastName,
            worker.UserName, "Fixture", "FX");
        Assert.Equal(1, await context.SaveChangesAsync());

        using var client = app.GetTestClient();
        var key = Guid.NewGuid().ToString("D");
        var creating = SendAsync(client, access, key, HttpMethod.Post);
        var blocked = await WaitForAdvisoryWaitAsync(monitor, projection.ProcessID, creating);
        await transaction.CommitAsync();
        using var response = await creating;

        Assert.True(blocked, "PostgreSQL must observe creation waiting for the competing projection transaction.");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var failure = Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal("code", failure.Name);
        Assert.Equal("BENEFICIARY_CREATE_WORKER_UNAVAILABLE", failure.Value.GetString());
        Assert.Equal((0L, 0L, 0L), await ReadCommittedCountsAsync(access.Organisation));
        using var receipt = await SendAsync(client, access, key, HttpMethod.Get);
        Assert.Equal(HttpStatusCode.NotFound, receipt.StatusCode);
    }

    private async Task<(long, long, long)> ReadCommittedCountsAsync(Guid organisation)
    {
        await using var connection = await OpenRestrictedAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await SelectOrganisationAsync(transaction, organisation);
        return await CountsAsync(transaction);
    }

    private static async Task<bool> WaitForAdvisoryWaitAsync(NpgsqlConnection observer, int blocker,
        Task<HttpResponseMessage> request)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_stat_activity AS activity
                WHERE activity.datname = pg_catalog.current_database() AND activity.usename = current_user
                  AND activity.wait_event_type = 'Lock' AND activity.wait_event = 'advisory'
                  AND @blocker = ANY(pg_catalog.pg_blocking_pids(activity.pid))
            )
            """, observer);
        command.Parameters.AddWithValue("blocker", blocker);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!request.IsCompleted)
        {
            if (await command.ExecuteScalarAsync(deadline.Token) is true) return true;
            await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
        }

        return false;
    }

    private sealed class FirstCreationReceiptRead : DbCommandInterceptor
    {
        private readonly TaskCompletionSource<int> firstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int receiptReads;

        public Task<int> FirstRead => firstRead.Task;
        public int ReceiptReads => Volatile.Read(ref receiptReads);

        public void Resume() => resumed.TrySetResult();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"IdempotencyReceipts\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"ClientKey\" =", StringComparison.Ordinal)
                && Interlocked.Increment(ref receiptReads) == 1)
            {
                firstRead.SetResult(Assert.IsType<NpgsqlConnection>(command.Connection).ProcessID);
                await resumed.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class LostCreationCommitAcknowledgement : DbTransactionInterceptor
    {
        private readonly ConcurrentQueue<IsolationLevel> started = new();
        private int acknowledgementLost;

        public IsolationLevel[] Started => started.ToArray();
        public bool AcknowledgementLost => Volatile.Read(ref acknowledgementLost) != 0;

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            started.Enqueue(result.IsolationLevel);
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            // EF sends the real COMMIT before this callback. Fail only the first acknowledgement.
            if (Interlocked.Exchange(ref acknowledgementLost, 1) == 0)
                throw new IOException("Synthetic post-COMMIT acknowledgement loss.");
            return Task.CompletedTask;
        }
    }
}
