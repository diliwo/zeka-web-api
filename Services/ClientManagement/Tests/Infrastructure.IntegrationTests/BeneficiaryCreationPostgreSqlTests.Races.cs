using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Net;
using System.Text.Json;
using ClientManagement.Core.Entities;
using ClientManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed partial class BeneficiaryCreationPostgreSqlTests
{
    [Fact]
    public async Task Concurrent_same_key_creates_return_one_durably_assigned_beneficiary()
    {
        var access = new CurrentAccess();
        await SeedWorkerAsync(access);
        var probe = new ConcurrentReceiptReads();
        await using var app = await HostAsync(access, Fixture.Settings(access.Organisation), probe);
        using var firstClient = app.GetTestClient();
        using var secondClient = app.GetTestClient();
        var key = Guid.NewGuid().ToString("D");

        var firstRequest = SendAsync(firstClient, access, key, HttpMethod.Post);
        var secondRequest = SendAsync(secondClient, access, key, HttpMethod.Post);
        await Task.WhenAll(firstRequest, secondRequest);
        using var first = await firstRequest;
        using var second = await secondRequest;

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var clientId = await ReadClientIdAsync(first);
        Assert.Equal(clientId, await ReadClientIdAsync(second));
        Assert.Equal(3, probe.ReceiptReads);
        Assert.Equal(3, access.Observations);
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
    public async Task Worker_deactivated_after_initial_lookup_cannot_receive_a_new_assignment()
    {
        var access = new CurrentAccess();
        var workerId = await SeedWorkerAsync(access);
        var race = new WorkerLookupRace(token => DeactivateWorkerAsync(access, workerId, token));
        await using var app = await HostAsync(access, Fixture.Settings(access.Organisation), race);
        using var client = app.GetTestClient();
        var key = Guid.NewGuid().ToString("D");

        using var response = await SendAsync(client, access, key, HttpMethod.Post);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var failure = Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal("code", failure.Name);
        Assert.Equal("BENEFICIARY_CREATE_WORKER_UNAVAILABLE", failure.Value.GetString());
        Assert.Equal(2, race.Lookups);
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

    private async Task DeactivateWorkerAsync(CurrentAccess access, int workerId, CancellationToken token)
    {
        await using var connection = await OpenRestrictedAsync();
        await using var transaction = await connection.BeginTransactionAsync(token);
        await SelectOrganisationAsync(transaction, access.Organisation);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
        await using var context = new ApplicationDbContext(options, TenantEnforcementTests.Scope(access.Organisation));
        await context.Database.UseTransactionAsync(transaction, token);
        var worker = await context.SocialWorkers.SingleAsync(w =>
            w.Id == workerId && w.OrganisationId == access.Organisation, token);
        worker.ApplyProjection(access.Membership, 2, Guid.NewGuid(), false, worker.FirstName, worker.LastName,
            worker.UserName, "Fixture", "FX");
        Assert.Equal(1, await context.SaveChangesAsync(token));
        await transaction.CommitAsync(token);
    }

    private sealed class ConcurrentReceiptReads : DbCommandInterceptor
    {
        private readonly TaskCompletionSource bothRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int receiptReads;

        public int ReceiptReads => Volatile.Read(ref receiptReads);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"IdempotencyReceipts\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"ClientKey\" =", StringComparison.Ordinal))
            {
                var read = Interlocked.Increment(ref receiptReads);
                if (read == 2) bothRead.SetResult();
                // Both write attempts observe the same missing receipt before either can write.
                if (read <= 2) await bothRead.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class WorkerLookupRace(Func<CancellationToken, Task> deactivate) : DbCommandInterceptor
    {
        public int Lookups { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"SocialWorkers\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"ProjectionVersion\"", StringComparison.Ordinal)
                && ++Lookups == 1)
            {
                // Commit the competing projection after the first PostgreSQL result and before the worker lock.
                await deactivate(cancellationToken);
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
