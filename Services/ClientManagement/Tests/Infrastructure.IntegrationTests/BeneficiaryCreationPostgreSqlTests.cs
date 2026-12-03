using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using ClientManagement.API;
using ClientManagement.API.Controllers;
using ClientManagement.API.Services;
using ClientManagement.Application;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Core.Entities;
using ClientManagement.Infrastructure;
using ClientManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Zeka.Extensions.MultiTenancy.AspNetCore;

namespace Infrastructure.IntegrationTests;

[Trait("Evidence", "ApplicationConformance")]
public sealed partial class BeneficiaryCreationPostgreSqlTests(BeneficiaryCreationRuntimeDatabase fixture)
    : IClassFixture<BeneficiaryCreationRuntimeDatabase>
{
    private BeneficiaryCreationRuntimeDatabase Fixture { get; } = fixture;

    [Fact]
    public async Task Restricted_creation_commits_one_client_self_assignment_and_receipt_under_current_scope()
    {
        var access = new CurrentAccess();
        var worker = await SeedWorkerAsync(access);
        var settings = Fixture.Settings(access.Organisation);
        await using var app = await HostAsync(access, settings);
        using var client = app.GetTestClient();
        var key = Guid.NewGuid().ToString("D");
        string[] emails = ["synthetic.primary@example.test", "synthetic.alternate@example.test"];

        using var created = await SendAsync(client, access, key, HttpMethod.Post, emails: emails);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True(created.Headers.CacheControl?.NoStore);
        var clientId = await ReadClientIdAsync(created);

        using var duplicate = await SendAsync(client, access, key, HttpMethod.Post, emails: emails);
        Assert.Equal(HttpStatusCode.Created, duplicate.StatusCode);
        Assert.Equal(clientId, await ReadClientIdAsync(duplicate));
        using var conflicting = await SendAsync(client, access, key, HttpMethod.Post, "Changed", emails: emails);
        Assert.Equal(HttpStatusCode.Conflict, conflicting.StatusCode);
        using (var json = JsonDocument.Parse(await conflicting.Content.ReadAsStringAsync()))
        {
            var field = Assert.Single(json.RootElement.EnumerateObject().ToArray());
            Assert.Equal("code", field.Name);
            Assert.Equal("BENEFICIARY_CREATE_REQUEST_CONFLICT", field.Value.GetString());
        }

        using var receipt = await SendAsync(client, access, key, HttpMethod.Get);
        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        Assert.Equal(clientId, await ReadClientIdAsync(receipt));

        using var contactsRequest = new HttpRequestMessage(HttpMethod.Get,
            $"/api/v1/beneficiaries/my-clients/{clientId}/contacts");
        contactsRequest.Headers.Add("X-Test-User", access.Subject.ToString("D"));
        contactsRequest.Headers.Add("X-Organisation-Id", access.Organisation.ToString("D"));
        using var contacts = await client.SendAsync(contactsRequest);
        Assert.Equal(HttpStatusCode.OK, contacts.StatusCode);
        Assert.True(contacts.Headers.CacheControl?.NoStore);
        using (var json = JsonDocument.Parse(await contacts.Content.ReadAsStringAsync()))
        {
            Assert.Equal(emails, json.RootElement.GetProperty("emails").EnumerateArray()
                .Select(value => value.GetString()));
        }

        await using var readback = await OpenRestrictedAsync();
        await using var tx = await readback.BeginTransactionAsync();
        await SelectOrganisationAsync(tx, access.Organisation);
        Assert.Equal((1L, 1L, 1L), await CountsAsync(tx));
        await using var command = new NpgsqlCommand("""
            SELECT c."Id", c."Ssn", c."ReferenceNumber", c."BirthDate",
                c."CreatorMembershipId", c."CreatorSubjectId", c."CreatedAtUtc",
                s."SocialWorkerId", s."StartedAtUtc", s."StartDate", s."EndDate",
                r."ActorMembershipId", r."Operation", r."ClientKey", r."ResultVersion",
                c."FirstName", c."LastName"
            FROM "Clients" AS c
            JOIN "SocialCases" AS s ON (s."ClientId", s."OrganisationId") = (c."Id", c."OrganisationId")
            JOIN "IdempotencyReceipts" AS r ON (r."ClientId", r."OrganisationId") = (c."Id", c."OrganisationId")
            """, readback, tx);
        await using var row = await command.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(clientId, row.GetInt32(0));
        Assert.All(new[] { 1, 2, 3, 10 }, index => Assert.True(row.IsDBNull(index)));
        Assert.Equal(access.Membership, row.GetGuid(4));
        Assert.Equal(access.Subject, row.GetGuid(5));
        var utc = row.GetDateTime(6);
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
        Assert.Equal(worker, row.GetInt32(7));
        Assert.Equal(utc, row.GetDateTime(8));
        Assert.Equal(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), row.GetDateTime(9));
        Assert.Equal(DateTimeKind.Unspecified, row.GetDateTime(9).Kind);
        Assert.Equal(access.Membership, row.GetGuid(11));
        Assert.Equal("CreateBeneficiary.v1", row.GetString(12));
        Assert.Equal(key, row.GetString(13));
        Assert.Equal(1, row.GetInt32(14));
        Assert.Equal("Synthetic", row.GetString(15));
        Assert.Equal("Beneficiary", row.GetString(16));
        Assert.False(await row.ReadAsync());
    }

    [Fact]
    public async Task Failure_after_the_restricted_receipt_write_rolls_back_all_three_records_without_replay()
    {
        var access = new CurrentAccess();
        await SeedWorkerAsync(access);
        var fault = new RollBackAfterReceipt();
        await using var app = await HostAsync(access, Fixture.Settings(access.Organisation), fault);
        using var client = app.GetTestClient();
        var key = Guid.NewGuid().ToString("D");

        using var failed = await SendAsync(client, access, key, HttpMethod.Post);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        using (var json = JsonDocument.Parse(await failed.Content.ReadAsStringAsync()))
        {
            var problem = json.RootElement;
            Assert.Equal(500, problem.GetProperty("status").GetInt32());
            Assert.Equal("An error occurred while processing your request.", problem.GetProperty("title").GetString());
            Assert.True(!problem.TryGetProperty("detail", out var detail) || detail.ValueKind == JsonValueKind.Null);
        }
        Assert.Equal(1, fault.Attempts);
        Assert.Equal((1L, 1L, 1L), fault.BeforeRollback);

        using var receipt = await SendAsync(client, access, key, HttpMethod.Get);
        Assert.Equal(HttpStatusCode.NotFound, receipt.StatusCode);
        await using var readback = await OpenRestrictedAsync();
        await using var tx = await readback.BeginTransactionAsync();
        await SelectOrganisationAsync(tx, access.Organisation);
        Assert.Equal((0L, 0L, 0L), await CountsAsync(tx));
    }

    [Fact]
    public async Task Foreign_tenant_or_absent_creation_profile_cannot_write_or_read_a_receipt()
    {
        var approved = new CurrentAccess();
        var foreign = new CurrentAccess();
        await SeedWorkerAsync(approved);
        await SeedWorkerAsync(foreign);
        var settings = Fixture.Settings(approved.Organisation);
        await using var approvedHost = await HostAsync(approved, settings);
        await using var foreignHost = await HostAsync(foreign, settings);
        await using var absentHost = await HostAsync(approved, new Dictionary<string, string?>());
        using var approvedClient = approvedHost.GetTestClient();
        using var foreignClient = foreignHost.GetTestClient();
        using var absentClient = absentHost.GetTestClient();
        var key = Guid.NewGuid().ToString("D");

        using var created = await SendAsync(approvedClient, approved, key, HttpMethod.Post);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Get })
        {
            using var denied = await SendAsync(approvedClient, approved, key, method, organisation: foreign.Organisation);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var wrongProfile = await SendAsync(foreignClient, foreign, key, method);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, wrongProfile.StatusCode);
            using var noProfile = await SendAsync(absentClient, approved, key, method);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, noProfile.StatusCode);
        }

        await using var readback = await OpenRestrictedAsync();
        await using (var absentScope = await readback.BeginTransactionAsync())
        {
            var rejection = await Assert.ThrowsAsync<PostgresException>(() => CountsAsync(absentScope));
            Assert.Equal("P0001", rejection.SqlState);
            Assert.Equal("Tenant database context is invalid.", rejection.MessageText);
            await absentScope.RollbackAsync();
        }

        await using var tx = await readback.BeginTransactionAsync();
        await SelectOrganisationAsync(tx, approved.Organisation);
        Assert.Equal((1L, 1L, 1L), await CountsAsync(tx));
        await SelectOrganisationAsync(tx, foreign.Organisation);
        Assert.Equal((0L, 0L, 0L), await CountsAsync(tx));
    }

    [Theory]
    [InlineData("creation-eligibility", false)]
    [InlineData("creation-eligibility", true)]
    [InlineData("creation-receipt", false)]
    [InlineData("creation-receipt", true)]
    public async Task Creation_metadata_reads_reject_framed_request_bodies(string route, bool chunked)
    {
        var access = new CurrentAccess();
        await using var app = await HostAsync(access, Fixture.Settings(access.Organisation));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/clients/{route}");
        request.Headers.Add("X-Test-User", access.Subject.ToString("D"));
        request.Headers.Add("X-Organisation-Id", access.Organisation.ToString("D"));
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        request.Content = chunked ? JsonContent.Create(new { unexpected = true }) : new StringContent("{}");
        if (chunked) request.Headers.TransferEncodingChunked = true;

        using var client = app.GetTestClient();
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private async Task<WebApplication> HostAsync(CurrentAccess access,
        IReadOnlyDictionary<string, string?> settings, IInterceptor? interceptor = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:ClientApiConnection"] = Fixture.Database.RuntimeConnectionString,
            ["FileServerPath"] = Path.GetTempPath()
        });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddTenantContext();
        builder.Services.AddScoped<IOperationIdentity, TenantRequestIdentity>();
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.RemoveAll<ICurrentTenantAccess>();
        builder.Services.AddSingleton<ICurrentTenantAccess>(access);
        if (interceptor is not null) builder.Services.AddSingleton(interceptor);
        builder.Services.AddAuthentication(HeaderAuthentication.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>(HeaderAuthentication.SchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddWebServices(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(ClientsController).Assembly);
        var app = builder.Build();
        app.UseClientRequestPipeline();
        await app.StartAsync();
        return app;
    }

    private async Task<int> SeedWorkerAsync(CurrentAccess access)
    {
        await using var connection = new NpgsqlConnection(Fixture.Database.AdministratorConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await SelectOrganisationAsync(tx, access.Organisation);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
        await using var context = new ApplicationDbContext(options, TenantEnforcementTests.Scope(access.Organisation));
        await context.Database.UseTransactionAsync(tx);
        var worker = new SocialWorker();
        worker.ApplyProjection(access.Membership, 1, Guid.NewGuid(), true, "Synthetic", "Worker",
            Guid.NewGuid().ToString("N"), "Fixture", "FX");
        context.Add(worker);
        await context.SaveChangesAsync();
        await tx.CommitAsync();
        return worker.Id;
    }

    private async Task<NpgsqlConnection> OpenRestrictedAsync()
    {
        var options = new NpgsqlConnectionStringBuilder(Fixture.Database.RuntimeConnectionString) { Pooling = false };
        var connection = new NpgsqlConnection(options.ConnectionString);
        try
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT current_user = 'zeka_client_runtime' AND session_user = current_user", connection);
            Assert.Equal(true, await command.ExecuteScalarAsync());
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task SelectOrganisationAsync(NpgsqlTransaction transaction, Guid organisation)
    {
        await using var command = new NpgsqlCommand(
            "SELECT set_config('zeka.organisation_id', @organisation, true)", transaction.Connection, transaction);
        command.Parameters.AddWithValue("organisation", organisation.ToString("D"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<(long, long, long)> CountsAsync(NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM "Clients"), (SELECT count(*) FROM "SocialCases"),
                (SELECT count(*) FROM "IdempotencyReceipts")
            """, transaction.Connection, transaction);
        await using var row = await command.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        return (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2));
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, CurrentAccess access,
        string key, HttpMethod method, string lastName = "Beneficiary", Guid? organisation = null,
        string[]? emails = null)
    {
        using var request = new HttpRequestMessage(method,
            method == HttpMethod.Post ? "/api/clients" : "/api/clients/creation-receipt");
        request.Headers.Add("X-Test-User", access.Subject.ToString("D"));
        request.Headers.Add("X-Organisation-Id", (organisation ?? access.Organisation).ToString("D"));
        request.Headers.Add("Idempotency-Key", key);
        if (method == HttpMethod.Post)
            request.Content = JsonContent.Create(new { contractVersion = 1, firstName = "Synthetic", lastName, emails });
        return await client.SendAsync(request);
    }

    private static async Task<int> ReadClientIdAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var field = Assert.Single(json.RootElement.EnumerateObject().ToArray());
        Assert.Equal("clientId", field.Name);
        var id = field.Value.GetInt32();
        Assert.True(id > 0);
        return id;
    }

    private sealed class CurrentAccess(Func<bool>? isRevoked = null) : ICurrentTenantAccess
    {
        private int observations;

        public int Observations => Volatile.Read(ref observations);

        public Guid Organisation { get; } = Guid.NewGuid();
        public Guid Membership { get; } = Guid.NewGuid();
        public Guid Subject { get; } = Guid.NewGuid();

        public Task<TenantAccessDecision> ResolveAsync(string subject, Guid selected, CancellationToken token)
        {
            Interlocked.Increment(ref observations);
            return Task.FromResult(subject == Subject.ToString("D") && selected == Organisation
                && isRevoked?.Invoke() != true
                ? new TenantAccessDecision(TenantAccessOutcome.Authorized,
                    new(Organisation, Membership, ["Clients.Create", "Clients.ViewAssigned"], "test", DateTimeOffset.UtcNow))
                : new TenantAccessDecision(TenantAccessOutcome.Denied));
        }
    }

    private sealed class HeaderAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "BeneficiaryCreationTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            Request.Headers.TryGetValue("X-Test-User", out var subject) && subject.Count == 1
                ? AuthenticateResult.Success(new(new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, subject.ToString())], SchemeName)), SchemeName))
                : AuthenticateResult.NoResult());
    }

    private sealed class RollBackAfterReceipt : SaveChangesInterceptor
    {
        public int Attempts { get; private set; }
        public (long, long, long) BeforeRollback { get; private set; }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            var context = Assert.IsType<ApplicationDbContext>(eventData.Context);
            Assert.Equal(3, result);
            Assert.Single(context.ChangeTracker.Entries<IdempotencyReceipt>());
            Attempts++;
            var transaction = Assert.IsType<NpgsqlTransaction>(context.Database.CurrentTransaction?.GetDbTransaction());
            BeforeRollback = await CountsAsync(transaction);
            throw new ReceiptWriteFault();
        }
    }

    private sealed class ReceiptWriteFault : Exception;
}

public sealed class BeneficiaryCreationRuntimeDatabase : IAsyncLifetime
{
    internal PostgreSqlClientRuntimeDatabase Database { get; } = new("zeka_m1_client");
    private readonly Guid initialization = Guid.NewGuid();
    private readonly string source = ReadBuildSource();

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        await Database.ExecuteAdministratorAsync(
            $"COMMENT ON DATABASE zeka_m1_client IS 'zeka-m1-database/v1:{initialization:D}:client:{source}'");
    }

    internal Dictionary<string, string?> Settings(Guid organisation) => new()
    {
        ["BeneficiaryCreationSyntheticScope:Profile"] = "beneficiary-creation/v1",
        ["BeneficiaryCreationSyntheticScope:InitializationId"] = initialization.ToString("D"),
        ["BeneficiaryCreationSyntheticScope:InitializationSource"] = source,
        ["BeneficiaryCreationSyntheticScope:Organisations:0"] = organisation.ToString("D"),
        ["BeneficiaryCreationSyntheticScope:ActiveReceiptKeyVersion"] = "1",
        ["BeneficiaryCreationSyntheticScope:ReceiptHmacKeys:1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
    };

    public Task DisposeAsync() => Database.DisposeAsync();

    private static string ReadBuildSource()
    {
        var version = typeof(ApplicationDbContext).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var source = version?.Split('+').Last();
        if (source is not { Length: 40 } || !source.All(value => value is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new InvalidOperationException("The creation fixture requires a Git-bound Client build.");
        return source;
    }
}
