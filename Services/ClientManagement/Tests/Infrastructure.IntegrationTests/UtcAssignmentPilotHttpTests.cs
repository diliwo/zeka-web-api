using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClientManagement.API;
using ClientManagement.API.Controllers;
using ClientManagement.API.Services;
using ClientManagement.Application;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Application.Common.Exceptions;
using ClientManagement.Core.Entities;
using ClientManagement.Infrastructure;
using ClientManagement.Infrastructure.Authorization;
using ClientManagement.Infrastructure.Persistence;
using ClientManagement.Tests.Common;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Xunit;
using Zeka.Authentication;
using Zeka.Extensions.MultiTenancy.AspNetCore;

namespace Infrastructure.IntegrationTests;

public sealed class UtcAssignmentPilotHttpTests
{
    private const string MyClients = "/api/v1/beneficiaries/my-clients/pages/1";
    private static Guid Organisation => UtcAssignmentPilotDatabase.Organisation;

    [Fact]
    public async Task Disposable_Auth_HTTPS_requires_its_exact_CA_on_the_loopback_listener()
    {
        var (root, leaf) = UtcAssignmentPilotAuth.CreateCertificates();
        using var rootLifetime = root;
        using var leafLifetime = leaf;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.UseHttps(leaf)));
        await using var app = builder.Build();
        app.MapGet("/ready", () => Results.Ok());
        await app.StartAsync();

        var endpoint = new Uri(new Uri(app.Urls.Single()), "/ready");
        using var trusted = new HttpClient(UtcAssignmentPilotAuth.CreateHandler(root)) { Timeout = TimeSpan.FromSeconds(5) };
        using var ready = await trusted.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using var untrusted = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        await Assert.ThrowsAsync<HttpRequestException>(() => untrusted.GetAsync(endpoint));
    }

    [Fact]
    public Task Real_Auth_authorizes_one_adjacent_UTC_append_and_the_restricted_provider_guards_it() =>
        VerifyAssignmentAsync(loseAcknowledgement: false);

    [Fact]
    public Task Real_Auth_preserves_committed_UTC_append_when_acknowledgement_is_lost() =>
        VerifyAssignmentAsync(loseAcknowledgement: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_Auth_maps_provider_interval_rejection_to_conflict_without_fencing(bool deferred)
    {
        await using var database = new UtcAssignmentPilotDatabase();
        await database.InitializeAsync();
        await using var auth = await UtcAssignmentPilotAuth.StartAsync(database);
        var owner = await auth.SignInAsync("owner");
        var worker = await auth.SignInAsync("worker");
        var clock = new PilotClock();
        var scenario = await SeedAsync(database, auth, clock);
        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, Organisation, scenario.ClientId, isOpen: true));
        var initial = await ReadTimelineAsync(database, scenario.ClientId);
        Assert.Single(initial);
        var fault = new ProviderIntervalFault(clock.GetUtcNow(), deferred);
        var probes = new AuthorityProbes();
        var notices = new Notices();
        await using var app = await StartClientAsync(database, auth, scenario.ClientId, clock, probes, notices,
            providerIntervalFault: fault);
        using var http = app.GetTestClient();

        await ExpectAsync(http, worker, scenario.ClientId, auth.Membership("successor"), HttpStatusCode.Forbidden);
        Assert.Equal(0, fault.Attempts);
        probes.Begin(owner);
        using var request = Request(owner, scenario.ClientId, auth.Membership("successor"));
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        var authority = probes.End();
        Assert.Equal(2, authority.Count());
        Assert.Single(authority.Where(probe => !probe.Target && probe.Status == HttpStatusCode.OK));
        Assert.Single(authority.Where(probe => probe.Target && probe.Status == HttpStatusCode.NoContent));
        Assert.All(authority, probe => Assert.True(probe.OriginalBearer));
        Assert.Equal(1, fault.Attempts);
        Assert.Equal(deferred ? 1 : 0, fault.SuccessfulStatements);
        Assert.Equal(initial, await ReadTimelineAsync(database, scenario.ClientId));
        Assert.Empty(notices.Cases);

        // A confirmed abort leaves the same host able to serve an independently authorized read.
        clock.BeforeHandover = true;
        using var read = await GetAsync(http, worker, Identity(scenario.ClientId));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        await ExpectAsync(http, owner, scenario.ClientId, Guid.Empty, HttpStatusCode.Forbidden);
        Assert.Equal(1, fault.Attempts);
        Assert.Empty(notices.Cases);
    }

    private static async Task VerifyAssignmentAsync(bool loseAcknowledgement)
    {
        await using var database = new UtcAssignmentPilotDatabase();
        await database.InitializeAsync();
        await using var auth = await UtcAssignmentPilotAuth.StartAsync(database);
        var owner = await auth.SignInAsync("owner");
        var worker = await auth.SignInAsync("worker");
        var successor = await auth.SignInAsync("successor");
        await auth.RevokeAsync("revoked");

        var clock = new PilotClock();
        var scenario = await SeedAsync(database, auth, clock);
        await UtcAssignmentPilotIntegritySchema.InstallAsync(database);
        Assert.True(await UtcAssignmentPilotIntegritySchema.SetAdmissionAsync(database, Organisation, scenario.ClientId, isOpen: true));
        var probes = new AuthorityProbes();
        var notices = new Notices();
        var initial = await ReadTimelineAsync(database, scenario.ClientId);
        Assert.Single(initial);
        Assert.Equal(clock.GetUtcNow(), initial[0].End);
        Assert.Empty(await ReadTimelineAsync(database, scenario.ClientId, Guid.NewGuid()));

        if (loseAcknowledgement)
        {
            var acknowledgement = new CommitAcknowledgementFault(afterProviderCommit: false);
            await using (var uncertain = await StartClientAsync(database, auth, scenario.ClientId, clock, probes, notices, acknowledgement))
            {
                using var caller = uncertain.GetTestClient();
                clock.BeforeHandover = true;
                using (var before = await GetAsync(caller, worker, Identity(scenario.ClientId)))
                    Assert.Equal(HttpStatusCode.OK, before.StatusCode);
                clock.BeforeHandover = false;
                probes.Begin(owner);
                await ExpectAsync(caller, owner, scenario.ClientId, auth.Membership("successor"), HttpStatusCode.ServiceUnavailable);
                Assert.Equal(1, acknowledgement.InsertsBeforeFailedCommit);
                Assert.Equal(1, acknowledgement.Writes.Attempts);
                Assert.Equal(initial, await ReadTimelineAsync(database, scenario.ClientId));
                Assert.Null(acknowledgement.CommittedCaseId);
                Assert.Empty(notices.Cases);
                // The first host stays fenced. This is an explicit new request to verify that refusal.
                await ExpectAsync(caller, owner, scenario.ClientId, auth.Membership("successor"), HttpStatusCode.ServiceUnavailable);
                Assert.Equal(1, acknowledgement.InsertsBeforeFailedCommit);
                Assert.Equal(1, acknowledgement.Writes.Attempts);
                Assert.Equal(1, probes.End().Count(probe => probe.Target));
            }

            // A fresh host and independently authenticated request follow the durable rollback readback.
            owner = await auth.SignInAsync("owner");
        }

        var lostAcknowledgement = loseAcknowledgement ? new CommitAcknowledgementFault(afterProviderCommit: true) : null;
        await using var app = await StartClientAsync(database, auth, scenario.ClientId, clock, probes, notices, lostAcknowledgement);
        using var http = app.GetTestClient();
        await ExpectAsync(http, worker, scenario.ClientId, auth.Membership("successor"), HttpStatusCode.Forbidden);
        await ExpectAsync(http, owner, scenario.ClientId, auth.Membership("successor"), HttpStatusCode.Forbidden, Guid.NewGuid());
        await ExpectAsync(http, owner, scenario.ClientId, auth.Membership("revoked"), HttpStatusCode.Forbidden);
        Assert.Equal(initial, await ReadTimelineAsync(database, scenario.ClientId));
        Assert.Empty(notices.Cases);

        auth.SetObservationAge(15);
        await ExpectAsync(http, owner, scenario.ClientId, auth.Membership("successor"), HttpStatusCode.ServiceUnavailable);
        auth.SetObservationAge(0);
        probes.AfterNextTarget = () => AdvanceWorkerProjectionAsync(database, scenario.SuccessorWorkerId);
        await ExpectAsync(http, owner, scenario.ClientId, auth.Membership("successor"), HttpStatusCode.ServiceUnavailable);
        Assert.Null(probes.AfterNextTarget);
        Assert.Equal(initial, await ReadTimelineAsync(database, scenario.ClientId));
        Assert.Empty(notices.Cases);

        clock.BeforeHandover = true;
        await ExpectAsync(http, owner, scenario.ClientId, auth.Membership("successor"), HttpStatusCode.Conflict);
        clock.BeforeHandover = false;
        Assert.Equal(initial, await ReadTimelineAsync(database, scenario.ClientId));
        Assert.Empty(notices.Cases);

        if (lostAcknowledgement is null)
        {
            probes.Begin(owner);
            using var first = Request(owner, scenario.ClientId, auth.Membership("successor"));
            using var second = Request(owner, scenario.ClientId, auth.Membership("successor"));
            var responses = await Task.WhenAll(http.SendAsync(first), http.SendAsync(second));
            try
            {
                Assert.Equal(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict },
                    responses.Select(response => response.StatusCode).OrderBy(status => (int)status));
            }
            finally
            {
                foreach (var response in responses) response.Dispose();
            }
            var confirmedHistory = await ReadTimelineAsync(database, scenario.ClientId);
            Assert.Equal(2, confirmedHistory.Length);
            Assert.Equal(initial[0], confirmedHistory[0]);
            Assert.Equal(scenario.SuccessorWorkerId, confirmedHistory[1].Worker);
            Assert.Equal(initial[0].End, confirmedHistory[1].Start);
            Assert.Equal(DateTime.SpecifyKind(confirmedHistory[1].Start.UtcDateTime, DateTimeKind.Unspecified), confirmedHistory[1].LegacyStart);
            Assert.Equal((short)1, confirmedHistory[1].StartProvenance);
            Assert.Equal((short)2, confirmedHistory[1].EndProvenance);
            Assert.Null(confirmedHistory[1].End);
            Assert.Null(confirmedHistory[1].LegacyEnd);
            Assert.Equal(confirmedHistory[1].Id, Assert.Single(notices.Cases));

            var confirmedAuthority = probes.End();
            Assert.Equal(2, confirmedAuthority.Count(probe => !probe.Target && probe.Status == HttpStatusCode.OK));
            Assert.Equal(2, confirmedAuthority.Count(probe => probe.Target && probe.Status == HttpStatusCode.NoContent));
            Assert.All(confirmedAuthority, probe => Assert.True(probe.OriginalBearer));

            using var current = await GetAsync(http, successor, MyClients);
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
            using var currentPayload = JsonDocument.Parse(await current.Content.ReadAsStringAsync());
            Assert.Equal(scenario.ClientId, Assert.Single(currentPayload.RootElement.GetProperty("items").EnumerateArray())
                .GetProperty("beneficiaryId").GetInt32());
            using var former = await GetAsync(http, worker, MyClients);
            Assert.Equal(HttpStatusCode.OK, former.StatusCode);
            using var formerPayload = JsonDocument.Parse(await former.Content.ReadAsStringAsync());
            Assert.Empty(formerPayload.RootElement.GetProperty("items").EnumerateArray());
            using (var actualIdentity = await GetAsync(http, successor, Identity(scenario.ClientId)))
            {
                Assert.Equal(HttpStatusCode.OK, actualIdentity.StatusCode);
                using var payload = JsonDocument.Parse(await actualIdentity.Content.ReadAsStringAsync());
                Assert.Equal(scenario.ClientId, payload.RootElement.GetProperty("beneficiaryId").GetInt32());
            }
            using (var previousIdentity = await GetAsync(http, worker, Identity(scenario.ClientId)))
                Assert.Equal(HttpStatusCode.NotFound, previousIdentity.StatusCode);
            using (var absentIdentity = await GetAsync(http, successor, Identity(int.MaxValue)))
                Assert.Equal(HttpStatusCode.NotFound, absentIdentity.StatusCode);
            using var legacy = await GetAsync(http, owner, $"/api/clients/{scenario.ClientId}");
            Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
            Assert.True(legacy.Headers.CacheControl?.NoStore);

            await auth.StopAsync();
            await ExpectAsync(http, owner, scenario.ClientId, auth.Membership("successor"), HttpStatusCode.ServiceUnavailable);
            Assert.Equal(confirmedHistory, await ReadTimelineAsync(database, scenario.ClientId));
            Assert.Single(notices.Cases);
            return;
        }

        probes.Begin(owner);
        using var append = Request(owner, scenario.ClientId, auth.Membership("successor"));
        using var reply = await http.SendAsync(append);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.StatusCode);
        Assert.DoesNotContain("Synthetic", await reply.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        var observed = probes.End();
        Assert.Equal(2, observed.Count());
        Assert.Single(observed.Where(probe => !probe.Target && probe.Status == HttpStatusCode.OK));
        Assert.Single(observed.Where(probe => probe.Target && probe.Status == HttpStatusCode.NoContent));
        Assert.All(observed, probe => Assert.True(probe.OriginalBearer));
        Assert.Equal(0, lostAcknowledgement.InsertsBeforeFailedCommit);
        Assert.Equal(1, lostAcknowledgement.Writes.Attempts);
        Assert.Empty(notices.Cases);

        // Adjudicate through a new restricted connection before any further request.
        var actual = await ReadTimelineAsync(database, scenario.ClientId);
        Assert.Equal(2, actual.Length);
        Assert.Equal(initial[0], actual[0]);
        Assert.Equal(lostAcknowledgement.CommittedCaseId, actual[1].Id);
        Assert.Equal(scenario.SuccessorWorkerId, actual[1].Worker);
        Assert.Equal(initial[0].End, actual[1].Start);
        Assert.Equal(AsMirror(actual[1].Start), actual[1].LegacyStart);
        Assert.Equal((short)1, actual[1].StartProvenance);
        Assert.Equal((short)2, actual[1].EndProvenance);
        Assert.Null(actual[1].End);
        Assert.Null(actual[1].LegacyEnd);
        Assert.False(actual[1].SoftDeleted);

        // Use the same live host and genuine sessions. An empty target can never be an append,
        // and would be Forbidden without the uncertainty fence. Do not retry the lost request.
        probes.Begin(successor);
        using var fencedRead = await GetAsync(http, successor, MyClients);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, fencedRead.StatusCode);
        var readAuthority = Assert.Single(probes.End());
        Assert.False(readAuthority.Target);
        Assert.True(readAuthority.OriginalBearer);
        Assert.Equal(HttpStatusCode.OK, readAuthority.Status);
        Assert.DoesNotContain("\"items\"", await fencedRead.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        probes.Begin(owner);
        await ExpectAsync(http, owner, scenario.ClientId, Guid.Empty, HttpStatusCode.ServiceUnavailable);
        Assert.Empty(probes.End());
        Assert.Equal(1, lostAcknowledgement.Writes.Attempts);
        Assert.Empty(notices.Cases);
        Assert.Equal(actual, await ReadTimelineAsync(database, scenario.ClientId));
    }

    private static async Task<WebApplication> StartClientAsync(UtcAssignmentPilotDatabase database,
        UtcAssignmentPilotAuth auth, int clientId, TimeProvider clock, AuthorityProbes probes, Notices notices,
        CommitAcknowledgementFault? acknowledgement = null, ProviderIntervalFault? providerIntervalFault = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:ClientApiConnection"] = database.RuntimeConnectionString,
            ["FileServerPath"] = Path.GetTempPath(),
            ["TenantAuthorization:AuthManagementUrl"] = auth.Endpoint.AbsoluteUri,
            ["Authentication:Issuer"] = auth.Issuer,
            ["Authentication:Audience"] = auth.Audience,
            ["Authentication:JwksUri"] = new Uri(auth.Endpoint, "/.well-known/jwks.json").AbsoluteUri,
            ["Authentication:ClockSkew"] = "00:00:00",
            ["Authentication:JwksRefreshInterval"] = "00:00:10",
            ["Authentication:JwksMaximumStaleness"] = "00:05:00"
        });
        builder.Services.AddTenantAuthentication(builder.Configuration);
        builder.Services.AddSingleton<IJwksDocumentSource>(auth);
        builder.Services.AddSingleton(clock);
        builder.Services.AddTenantContext();
        builder.Services.AddScoped<TenantRequestIdentity>();
        builder.Services.AddScoped<IOperationIdentity>(sp => sp.GetRequiredService<TenantRequestIdentity>());
        builder.Services.AddScoped<ITenantAccessCredential>(sp => sp.GetRequiredService<TenantRequestIdentity>());
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddHttpClient(nameof(ICurrentTenantAccess))
            .ConfigurePrimaryHttpMessageHandler(() => auth.CreateHandler())
            .AddHttpMessageHandler(() => new ObserveAuthority(probes));
        builder.Services.AddWebServices(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(ClientsController).Assembly);
        builder.Services.AddSingleton(database.BindClient(clientId));
        builder.Services.AddScoped<UtcAssignmentPilotDbContext>();
        builder.Services.AddScoped<ApplicationDbContext>(sp => sp.GetRequiredService<UtcAssignmentPilotDbContext>());
        builder.Services.AddScoped<UtcAssignmentPilotStore>();
        builder.Services.AddScoped<UtcAssignmentPilotWriter>();
        builder.Services.AddSingleton<INotificationHandler<UtcAssignmentPilotCommitted>>(notices);
        builder.Services.AddUtcAssignmentPilotReaders();
        if (providerIntervalFault is not null) builder.Services.AddSingleton<IInterceptor>(providerIntervalFault);
        if (acknowledgement is not null)
        {
            builder.Services.AddSingleton<IInterceptor>(acknowledgement);
            builder.Services.AddSingleton<IInterceptor>(acknowledgement.Writes);
        }
        var app = builder.Build();
        app.MapPost("/_utc-assignment-pilot/{clientId:int}", async (int clientId, Append request,
            UtcAssignmentPilotWriter writer, CancellationToken token) =>
        {
            try
            {
                var id = await writer.AppendAsync(clientId, request.WorkerMembershipId, token);
                return Results.Created("", new { id });
            }
            catch (SocialCaseTimelineMutationException) { return Results.Conflict(); }
            catch (TenantCommitIndeterminateException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        }).WithMetadata(new UtcAssignmentPilotWriterEndpoint()).RequireAuthorization();
        app.UseRouting();
        app.UseUtcAssignmentPilotRequestFence();
        app.UseClientRequestPipeline();
        await app.StartAsync();
        return app;
    }

    private static async Task<(int ClientId, int SuccessorWorkerId)> SeedAsync(UtcAssignmentPilotDatabase database,
        UtcAssignmentPilotAuth auth, PilotClock clock)
    {
        await using var connection = new NpgsqlConnection(database.RuntimeConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await SetTenantAsync(connection, tx);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
        await using var context = new ApplicationDbContext(options, TenantEnforcementTests.Scope(Organisation));
        await context.Database.UseTransactionAsync(tx);
        var predecessor = NewWorker("worker");
        var successor = NewWorker("successor");
        var revoked = NewWorker("revoked");
        var client = SyntheticClient.Create(SyntheticClient.Niss());
        var instant = await PostgreSqlNowAsync(connection, tx);
        var end = new DateTimeOffset(instant.Ticks - instant.Ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        clock.Handover = end;
        var start = end.AddHours(-2);
        var prior = new SocialCase(client, AsMirror(start), predecessor) { EndDate = AsMirror(end) };
        context.AddRange(prior, successor, revoked);
        await context.SaveChangesAsync();

        await using var command = new NpgsqlCommand("""
            UPDATE public."SocialCases"
            SET "StartAtUtc" = @start, "EndAtUtc" = @end,
                "StartUtcProvenance" = 1, "EndUtcProvenance" = 1
            WHERE "OrganisationId" = @organisation AND "SchoolRegistrationId" = @case AND "ClientId" = @client;
            """, connection, tx);
        command.Parameters.AddWithValue("start", NpgsqlDbType.TimestampTz, start);
        command.Parameters.AddWithValue("end", NpgsqlDbType.TimestampTz, end);
        command.Parameters.AddWithValue("organisation", Organisation);
        command.Parameters.AddWithValue("case", prior.Id);
        command.Parameters.AddWithValue("client", client.Id);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        await tx.CommitAsync();
        return (client.Id, successor.Id);

        SocialWorker NewWorker(string label)
        {
            var member = new SocialWorker();
            member.ApplyProjection(auth.Membership(label), 1, Guid.NewGuid(), true, "Fictional", label,
                Guid.NewGuid().ToString("N"), "UTC Pilot", "UTC");
            return member;
        }
    }

    private static async Task AdvanceWorkerProjectionAsync(UtcAssignmentPilotDatabase database, int workerId)
    {
        await using var connection = new NpgsqlConnection(database.RuntimeConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await SetTenantAsync(connection, tx);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
        await using var context = new ApplicationDbContext(options, TenantEnforcementTests.Scope(Organisation));
        await context.Database.UseTransactionAsync(tx);
        var worker = await context.SocialWorkers.SingleAsync(row => row.Id == workerId);
        var version = worker.ProjectionVersion + 1;
        worker.ApplyProjection(worker.OrganisationMembershipId, version, Guid.NewGuid(), true,
            worker.FirstName, worker.LastName, worker.UserName, worker.TeamName, worker.TeamAcronym);
        Assert.Equal(1, await context.SaveChangesAsync());
        await tx.CommitAsync();
    }

    private static string Identity(int clientId) => $"/api/v1/beneficiaries/{clientId}/identity";

    private static DateTime AsMirror(DateTimeOffset utc) => DateTime.SpecifyKind(utc.UtcDateTime, DateTimeKind.Unspecified);

    private static async Task<DateTimeOffset> PostgreSqlNowAsync(NpgsqlConnection connection, NpgsqlTransaction tx)
    {
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection, tx);
        var utc = Assert.IsType<DateTime>(await command.ExecuteScalarAsync());
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
        return new DateTimeOffset(utc);
    }

    private static async Task SetTenantAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid? tenant = null)
    {
        await using var set = new NpgsqlCommand("SELECT set_config('zeka.organisation_id', @organisation, true)", connection, tx);
        set.Parameters.AddWithValue("organisation", (tenant ?? Organisation).ToString("D"));
        await set.ExecuteNonQueryAsync();
    }

    private static async Task<PersistedCase[]> ReadTimelineAsync(UtcAssignmentPilotDatabase database, int clientId,
        Guid? tenant = null)
    {
        var settings = new NpgsqlConnectionStringBuilder(database.RuntimeConnectionString) { Pooling = false };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await SetTenantAsync(connection, tx, tenant);
        // Use an independently opened runtime-role transaction rather than tracked state.
        await using (var identity = new NpgsqlCommand("SELECT current_user::text, session_user::text", connection, tx))
        await using (var roles = await identity.ExecuteReaderAsync())
        {
            Assert.True(await roles.ReadAsync());
            Assert.Equal("zeka_client_runtime", roles.GetString(0));
            Assert.Equal("zeka_client_runtime", roles.GetString(1));
            Assert.False(await roles.ReadAsync());
        }
        await using var command = new NpgsqlCommand("""
            SELECT "SchoolRegistrationId", "SocialWorkerId", "StartAtUtc", "EndAtUtc",
                   "StartDate", "EndDate", "StartUtcProvenance", "EndUtcProvenance", "Softdelete"
            FROM public."SocialCases" WHERE "OrganisationId" = @organisation AND "ClientId" = @client
            ORDER BY "SchoolRegistrationId";
            """, connection, tx);
        command.Parameters.AddWithValue("organisation", Organisation);
        command.Parameters.AddWithValue("client", clientId);
        await using var reader = await command.ExecuteReaderAsync();
        var cases = new List<PersistedCase>();
        while (await reader.ReadAsync())
            cases.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetFieldValue<DateTimeOffset>(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3), reader.GetDateTime(4),
                reader.IsDBNull(5) ? null : reader.GetDateTime(5), reader.GetInt16(6), reader.GetInt16(7), reader.GetBoolean(8)));
        return cases.ToArray();
    }

    private static async Task ExpectAsync(HttpClient client, string bearer, int clientId, Guid membership,
        HttpStatusCode expected, Guid? organisation = null)
    {
        using var request = Request(bearer, clientId, membership, organisation);
        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }

    private static HttpRequestMessage Request(string bearer, int clientId, Guid membership, Guid? organisation = null)
    {
        var request = WithAuthority(HttpMethod.Post, $"/_utc-assignment-pilot/{clientId}", bearer, organisation);
        request.Content = JsonContent.Create(new Append(membership));
        return request;
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string bearer, string path)
    {
        using var request = WithAuthority(HttpMethod.Get, path, bearer);
        return await client.SendAsync(request);
    }

    private static HttpRequestMessage WithAuthority(HttpMethod method, string path, string bearer, Guid? organisation = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Add("X-Organisation-Id", (organisation ?? Organisation).ToString("D"));
        return request;
    }

    private sealed record Append(Guid WorkerMembershipId);
    private sealed record PersistedCase(int Id, int Worker, DateTimeOffset Start, DateTimeOffset? End,
        DateTime LegacyStart, DateTime? LegacyEnd, short StartProvenance, short EndProvenance, bool SoftDeleted);

    private sealed class PilotClock : TimeProvider
    {
        internal DateTimeOffset Handover { get; set; }
        internal bool BeforeHandover { get; set; }
        public override DateTimeOffset GetUtcNow() => BeforeHandover ? Handover.AddTicks(-TimeSpan.TicksPerMicrosecond) : Handover;
    }

    private sealed class Notices : INotificationHandler<UtcAssignmentPilotCommitted>
    {
        internal ConcurrentQueue<int> Cases { get; } = new();
        public Task Handle(UtcAssignmentPilotCommitted notification, CancellationToken cancellationToken)
        {
            Cases.Enqueue(notification.CaseId);
            return Task.CompletedTask;
        }
    }

    // Failure is raised after EF executed the INSERT and before Npgsql sends COMMIT.
    // The application sees uncertain acknowledgement without manufacturing an acknowledged commit.
    private sealed class CommitAcknowledgementFault(bool afterProviderCommit) : DbTransactionInterceptor
    {
        internal int InsertsBeforeFailedCommit { get; private set; }
        internal int? CommittedCaseId { get; private set; }
        internal CaseInserts Writes { get; } = new();

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!Writes.BelongsTo(transaction, eventData.TransactionId))
                return ValueTask.FromResult(result);

            Assert.False(result.IsSuppressed);
            if (afterProviderCommit)
                return ValueTask.FromResult(result);

            InsertsBeforeFailedCommit++;
            throw new InvalidOperationException("Synthetic failure before provider COMMIT.");
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!afterProviderCommit || !Writes.BelongsTo(transaction, eventData.TransactionId))
                return Task.CompletedTask;

            // EF awaits this callback after PostgreSQL commits, but before CommitAsync returns
            // to the executor. This simulates acknowledgement loss at that boundary, without a network fault.
            Assert.Null(CommittedCaseId);
            var context = eventData.Context ?? throw new InvalidOperationException("The test did not observe the writing context.");
            CommittedCaseId = Assert.Single(context.ChangeTracker.Entries<SocialCase>()
                .Where(entry => entry.State == EntityState.Unchanged && entry.Entity.Id > 0)).Entity.Id;
            throw new PostgresException("Synthetic loss of acknowledgement after provider COMMIT.",
                "ERROR", "ERROR", PostgresErrorCodes.ExclusionViolation,
                schemaName: "public", tableName: "SocialCases", constraintName: "EX_SocialCases_UtcAssignmentOverlap");
        }
    }

    private sealed class ProviderIntervalFault(DateTimeOffset boundary, bool deferred) : DbCommandInterceptor
    {
        internal int Attempts { get; private set; }
        internal int SuccessfulStatements { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!IsAssignmentInsert(command, eventData))
                return ValueTask.FromResult(result);

            Attempts++;
            Assert.Equal(1, Attempts);
            Assert.False(result.HasResult);
            var prior = boundary.AddTicks(-TimeSpan.TicksPerMicrosecond);
            var utcStart = Assert.Single(command.Parameters.OfType<NpgsqlParameter>().Where(parameter =>
                parameter.NpgsqlDbType == NpgsqlDbType.TimestampTz
                && parameter.Value is DateTimeOffset instant && instant == boundary));
            utcStart.Value = prior;
            if (deferred)
            {
                var legacyStart = Assert.Single(command.Parameters.OfType<NpgsqlParameter>().Where(parameter =>
                    parameter.NpgsqlDbType == NpgsqlDbType.Timestamp
                    && parameter.Value is DateTime mirror && mirror == AsMirror(boundary)));
                legacyStart.Value = AsMirror(prior);
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (IsAssignmentInsert(command, eventData))
                SuccessfulStatements++;
            return ValueTask.FromResult(result);
        }

        private static bool IsAssignmentInsert(DbCommand command, CommandEventData eventData) =>
            eventData.Context is UtcAssignmentPilotDbContext
            && eventData.CommandSource == CommandSource.SaveChanges
            && command.CommandText.TrimStart().StartsWith("INSERT INTO ", StringComparison.Ordinal)
            && command.CommandText.Contains("\"SocialCases\"", StringComparison.Ordinal);
    }

    private sealed class CaseInserts : DbCommandInterceptor
    {
        private readonly ConcurrentDictionary<Guid, DbTransaction> transactions = new();
        private int attempts;

        internal int Attempts => Volatile.Read(ref attempts);

        internal bool BelongsTo(DbTransaction transaction, Guid transactionId) =>
            transactions.TryGetValue(transactionId, out var recorded) && ReferenceEquals(recorded, transaction);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is UtcAssignmentPilotDbContext context
                && eventData.CommandSource == CommandSource.SaveChanges
                && command.CommandText.TrimStart().StartsWith("INSERT INTO ", StringComparison.Ordinal)
                && command.CommandText.Contains("\"SocialCases\"", StringComparison.Ordinal))
            {
                var current = context.Database.CurrentTransaction
                    ?? throw new InvalidOperationException("The test INSERT had no transaction.");
                var transaction = command.Transaction
                    ?? throw new InvalidOperationException("The test command had no transaction.");
                transactions.TryAdd(current.TransactionId, transaction);
                Interlocked.Increment(ref attempts);
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed record Probe(bool Target, HttpStatusCode Status, bool OriginalBearer);

    private sealed class AuthorityProbes
    {
        private string? bearer;
        private readonly ConcurrentQueue<Probe> records = new();
        internal Func<Task>? AfterNextTarget { get; set; }
        internal void Begin(string original)
        {
            records.Clear();
            bearer = original;
        }
        internal Probe[] End()
        {
            bearer = null;
            return records.ToArray();
        }
        internal async Task ObserveAsync(HttpRequestMessage request, HttpStatusCode status)
        {
            var target = request.RequestUri!.AbsolutePath.Contains("/memberships/", StringComparison.Ordinal);
            if (bearer is { } original)
                records.Enqueue(new(target, status,
                    string.Equals(original, request.Headers.Authorization?.Parameter, StringComparison.Ordinal)));
            if (target && status == HttpStatusCode.NoContent && AfterNextTarget is { } afterTarget)
            {
                AfterNextTarget = null;
                await afterTarget();
            }
        }
    }

    private sealed class ObserveAuthority(AuthorityProbes probes) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            await probes.ObserveAsync(request, response.StatusCode);
            return response;
        }
    }
}
