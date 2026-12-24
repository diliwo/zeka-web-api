using Zeka.WorkerCredentials;
using Zeka.WorkerCredentials.Testing;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using ClientManagement.API.Services;
using ClientManagement.Application.Supports.Commands.UpsertSupport;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Core.Entities;
using ClientManagement.Core.Interfaces;
using ClientManagement.Infrastructure.Messaging;
using ClientManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;
using Zeka.Contracts.Staff.V1;
using Zeka.Extensions.MultiTenancy.Abstractions;
using Zeka.Extensions.MultiTenancy.AspNetCore;
using Zeka.PersistenceSecurity;
using Zeka.PersistenceSecurity.Tests;

namespace Infrastructure.IntegrationTests;

[Trait("Issue", "46")]
[Trait("Evidence", "ApplicationConformance")]
public sealed class ClientFirstSqlPathEvidenceTests(PostgreSqlClientRuntimeDatabase database)
    : IClassFixture<PostgreSqlClientRuntimeDatabase>
{
    [Fact]
    public async Task Client_http_get_and_post_prove_first_sql_order_on_restricted_runtime()
    {
        var organisation = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var storedStart = DateTime.SpecifyKind(DateTime.Today.AddDays(-4), DateTimeKind.Unspecified);
        var support = new SocialCase(ClientManagement.Tests.Common.SyntheticClient.Create(
            ClientManagement.Tests.Common.SyntheticClient.Niss(sequence: 91)),
            storedStart, NewWorker(membership), "first-sql-original");
        await using (var connection = new NpgsqlConnection(database.AdministratorConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await SetSeedTenantAsync(connection, transaction, organisation);
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
            await using var seed = new ApplicationDbContext(options, TenantEnforcementTests.Scope(organisation));
            await seed.Database.UseTransactionAsync(transaction);
            seed.Add(support);
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var evidence = new TenantAttemptEvidenceCollector();
        await using var app = await StartHttpApplicationAsync(organisation, evidence, membership, all: true);
        using var client = app.GetTestClient();
        SetTenantHeaders(client, organisation);

        var get = await client.GetAsync("/api/Clients");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        AssertCompleteAttempts(evidence, TenantAttemptCommandCategory.EfRead, 1);

        evidence.Clear();
        var post = await client.PostAsJsonAsync("/api/Supports", new UpsertSupportCommand
        {
            SupportId = support.Id,
            ClientId = support.ClientId,
            SocialWorkerId = support.SocialWorkerId,
            StartDate = storedStart,
            EndDate = null,
            Note = "first-sql-updated"
        });
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        AssertCompleteAttempts(evidence, TenantAttemptCommandCategory.EfWrite, 1);
    }

    [Fact]
    public async Task Beneficiary_creation_rejects_identity_overrides_and_legacy_input_before_any_SQL()
    {
        var organisation = Guid.NewGuid();
        var evidence = new TenantAttemptEvidenceCollector();
        await using var app = await StartHttpApplicationAsync(organisation, evidence);
        using var client = app.GetTestClient();
        SetTenantHeaders(client, organisation);
        var key = Guid.NewGuid().ToString("D");

        string[] invalidBodies =
        [
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","socialWorkerId":1}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","creatorMembershipId":"forged"}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","organisationId":"forged"}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","teamId":1}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","startAtUtc":"2026-01-01T10:00:00Z"}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","niss":"legacy"}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","referenceNumber":"legacy"}""",
            """{"contractVersion":1,"firstName":"Synthetic","firstName":"Duplicate","lastName":"Person"}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","dateOfBirth":"2000-01-01T10:00:00Z"}""",
            """{"contractVersion":2,"firstName":"Synthetic","lastName":"Person"}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","phoneNumbers":["not a number"]}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","emails":["invalid email"]}""",
            """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person","phoneNumbers":["123","234","345","456","567","678"]}"""
        ];

        foreach (var body in invalidBodies)
        {
            using var response = await PostAsync(body, [key]);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var rejected = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Synthetic", rejected, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("forged", rejected, StringComparison.OrdinalIgnoreCase);
        }

        const string valid = """{"contractVersion":1,"firstName":"Synthetic","lastName":"Person"}""";
        foreach (var keys in new string[][] { [], ["invalid"], [key, Guid.NewGuid().ToString("D")] })
        {
            using var response = await PostAsync(valid, keys);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
        Assert.Empty(evidence.Snapshot());

        client.DefaultRequestHeaders.Remove("X-Organisation-Id");
        client.DefaultRequestHeaders.Add("X-Organisation-Id", Guid.NewGuid().ToString("D"));
        using var foreign = await PostAsync(valid, [key]);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.True(foreign.Headers.CacheControl?.NoStore);
        Assert.Empty(evidence.Snapshot());

        async Task<HttpResponseMessage> PostAsync(string body, string[] keys)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/clients")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
            if (keys.Length > 0) request.Headers.TryAddWithoutValidation("Idempotency-Key", keys);
            return await client.SendAsync(request);
        }
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Supports_http_mediatr_enforces_tenant_and_resource_authorization(bool all)
    {
        var ownOrganisation = Guid.NewGuid();
        var otherOrganisation = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var storedStart = DateTime.SpecifyKind(DateTime.Today.AddDays(-4), DateTimeKind.Unspecified);
        int ownSupportId; int ownClientId; int ownWorkerId;
        int unassignedSupportId; int unassignedClientId; int unassignedWorkerId;
        int hiddenSupportId; int hiddenClientId; int hiddenWorkerId;
        var seedOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(database.AdministratorConnectionString).Options;
        await using (var connection = new NpgsqlConnection(database.AdministratorConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await SetSeedTenantAsync(connection, transaction, ownOrganisation);
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
            await using var seed = new ApplicationDbContext(options, TenantEnforcementTests.Scope(ownOrganisation));
            await seed.Database.UseTransactionAsync(transaction);
            var own = new SocialCase(ClientManagement.Tests.Common.SyntheticClient.Create(
                ClientManagement.Tests.Common.SyntheticClient.Niss(sequence: 85)),
                storedStart, NewWorker(membership), "own-original");
            var unassigned = new SocialCase(ClientManagement.Tests.Common.SyntheticClient.Create(
                ClientManagement.Tests.Common.SyntheticClient.Niss(sequence: 86)),
                storedStart, NewWorker(Guid.NewGuid()), "unassigned-original");
            unassigned.Client.ReferenceNumber = "unassigned-reference";
            seed.AddRange(own, unassigned);
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
            ownSupportId = own.Id; ownClientId = own.ClientId; ownWorkerId = own.SocialWorkerId;
            unassignedSupportId = unassigned.Id; unassignedClientId = unassigned.ClientId;
            unassignedWorkerId = unassigned.SocialWorkerId;
        }
        await using (var connection = new NpgsqlConnection(database.AdministratorConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await SetSeedTenantAsync(connection, transaction, otherOrganisation);
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
            await using var seed = new ApplicationDbContext(options, TenantEnforcementTests.Scope(otherOrganisation));
            await seed.Database.UseTransactionAsync(transaction);
            var hidden = new SocialCase(ClientManagement.Tests.Common.SyntheticClient.Create(
                ClientManagement.Tests.Common.SyntheticClient.Niss(sequence: 87)),
                storedStart, NewWorker(Guid.NewGuid()), "hidden-original");
            seed.Add(hidden);
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
            hiddenSupportId = hidden.Id; hiddenClientId = hidden.ClientId; hiddenWorkerId = hidden.SocialWorkerId;
        }

        await using var app = await StartHttpApplicationAsync(ownOrganisation,
            new TenantAttemptEvidenceCollector(), membership, all);
        using var client = app.GetTestClient();
        SetTenantHeaders(client, ownOrganisation);
        UpsertSupportCommand Command(int id, int clientId, int workerId, string note) => new()
        {
            SupportId = id, ClientId = clientId, SocialWorkerId = workerId,
            StartDate = storedStart, EndDate = null, Note = note
        };

        var allowed = await client.PostAsJsonAsync("/api/Supports",
            Command(ownSupportId, ownClientId, ownWorkerId, "own-updated"));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        var hiddenResponse = await client.PostAsJsonAsync("/api/Supports",
            Command(hiddenSupportId, hiddenClientId, hiddenWorkerId, "hidden-forged"));
        var missing = await client.PostAsJsonAsync("/api/Supports",
            Command(int.MaxValue, hiddenClientId, hiddenWorkerId, "missing-forged"));
        Assert.Equal(HttpStatusCode.NotFound, hiddenResponse.StatusCode);
        Assert.Equal(missing.StatusCode, hiddenResponse.StatusCode);

        var forgedIdentity = await client.PostAsJsonAsync("/api/Supports",
            Command(ownSupportId, hiddenClientId, ownWorkerId, "cross-tenant-reparent"));
        Assert.Equal(HttpStatusCode.Conflict, forgedIdentity.StatusCode);

        var unassignedResponse = await client.PostAsJsonAsync("/api/Supports",
            Command(unassignedSupportId, unassignedClientId, unassignedWorkerId, "unassigned-update"));
        Assert.Equal(all ? HttpStatusCode.OK : HttpStatusCode.NotFound, unassignedResponse.StatusCode);
        if (!all) Assert.Equal(missing.StatusCode, unassignedResponse.StatusCode);

        client.DefaultRequestHeaders.Remove("X-Organisation-Id");
        client.DefaultRequestHeaders.Add("X-Organisation-Id", otherOrganisation.ToString());
        var wrongSelection = await client.PostAsJsonAsync("/api/Supports",
            Command(hiddenSupportId, hiddenClientId, hiddenWorkerId, "selected-other"));
        Assert.Equal(HttpStatusCode.Forbidden, wrongSelection.StatusCode);

        // An explicit denial is not the same contract as contradictory successful authority.
        var contradictoryEvidence = new TenantAttemptEvidenceCollector();
        await using (var contradictoryApp = await StartHttpApplicationAsync(ownOrganisation,
            contradictoryEvidence, membership, all, contradictSelection: true))
        {
            using var contradictoryClient = contradictoryApp.GetTestClient();
            SetTenantHeaders(contradictoryClient, otherOrganisation);
            var contradictory = await contradictoryClient.PostAsJsonAsync("/api/Supports",
                Command(hiddenSupportId, hiddenClientId, hiddenWorkerId, "contradictory-authority"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, contradictory.StatusCode);
            Assert.Empty(contradictoryEvidence.Snapshot());
        }

        await using var verifyOwn = new ApplicationDbContext(seedOptions, TenantEnforcementTests.Scope(ownOrganisation));
        var saved = await verifyOwn.SocialCases.SingleAsync(x => x.Id == ownSupportId);
        Assert.Equal("own-updated", saved.Note);
        Assert.Equal(ownClientId, saved.ClientId);
        Assert.Equal(ownWorkerId, saved.SocialWorkerId);
        Assert.Equal(storedStart, saved.StartDate);
        Assert.Null(saved.EndDate);
        Assert.Equal(all ? "unassigned-update" : "unassigned-original",
            (await verifyOwn.SocialCases.SingleAsync(x => x.Id == unassignedSupportId)).Note);
        Assert.Equal(2, await verifyOwn.SocialCases.CountAsync());
        await using var verifyOther = new ApplicationDbContext(seedOptions, TenantEnforcementTests.Scope(otherOrganisation));
        Assert.Equal("hidden-original", (await verifyOther.SocialCases.SingleAsync(x => x.Id == hiddenSupportId)).Note);
        Assert.Equal(1, await verifyOther.SocialCases.CountAsync());
    }

    private static SocialWorker NewWorker(Guid membership)
    {
        var worker = new SocialWorker();
        worker.ApplyProjection(membership, 1, Guid.NewGuid(), true, "Synthetic", "Worker",
            membership.ToString("N"), "Team", "T");
        return worker;
    }

    private static async Task SetSeedTenantAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid organisation)
    {
        await using var context = new NpgsqlCommand(
            "SELECT set_config('zeka.organisation_id', @organisation, true)", connection, transaction);
        context.Parameters.AddWithValue("organisation", organisation.ToString());
        await context.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Client_consumer_proves_first_sql_order_on_restricted_runtime()
    {
        var organisation = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var evidence = new TenantAttemptEvidenceCollector();
        var configuration = RuntimeConfiguration();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        ClientManagement.Infrastructure.DependencyInjection.AddInfrastructure(services, configuration);
        services.AddSingleton<IInterceptor>(evidence);
        services.RemoveAll<IHostedService>();
        services.RemoveAll<ITenantAttemptOrderObserver>();
        services.AddSingleton<ITenantAttemptOrderObserver>(evidence);
        services.AddSingleton<IHttpClientFactory>(new ConsumerHttpClientFactory());
        await using var provider = services.BuildServiceProvider();

        var consumer = new StaffProjectionConsumer(provider.GetRequiredService<IServiceScopeFactory>(), configuration,
            WorkerCredentialFixture.For([organisation], WorkerCredentialEncoding.ClientProfile));
        await consumer.Handle(new StaffProjectionChangedV1(organisation, membership, 1, true,
            "Synthetic", "Consumer", "consumer", "Team", "T"));

        var attempts = AssertCompleteAttempts(evidence, TenantAttemptCommandCategory.EfRead, 2);
        Assert.Contains(attempts[1], item => item.Category == TenantAttemptCommandCategory.EfWrite);
    }

    private async Task<WebApplication> StartHttpApplicationAsync(Guid organisation,
        TenantAttemptEvidenceCollector evidence, Guid? membership = null, bool? all = null, bool contradictSelection = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        var configuration = RuntimeConfiguration();
        builder.Configuration.AddConfiguration(configuration);
        builder.Services.AddTenantContext();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<TenantRequestIdentity>();
        builder.Services.AddScoped<IOperationIdentity>(sp => sp.GetRequiredService<TenantRequestIdentity>());
        builder.Services.AddScoped<ClientManagement.Infrastructure.Authorization.ITenantAccessCredential>(
            sp => sp.GetRequiredService<TenantRequestIdentity>());
        builder.Services.AddSingleton<ICurrentUserService, CurrentUserService>();
        builder.Services.AddAuthentication(TestAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization();
        ClientManagement.Application.DependencyInjection.AddApplication(builder.Services);
        ClientManagement.Infrastructure.DependencyInjection.AddInfrastructure(builder.Services, builder.Configuration);
        builder.Services.AddSingleton<IInterceptor>(evidence);
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.RemoveAll<ITenantAttemptOrderObserver>();
        builder.Services.AddSingleton<ITenantAttemptOrderObserver>(evidence);
        builder.Services.RemoveAll<ICurrentTenantAccess>();
        builder.Services.AddScoped<ICurrentTenantAccess>(_ => new Access(organisation, membership, all, contradictSelection));
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(ClientManagement.API.Controllers.ClientsController).Assembly);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseMiddleware<TenantAccessMiddleware>();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private ConfigurationManager RuntimeConfiguration()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:ClientApiConnection"] = database.RuntimeConnectionString,
            ["TenantAuthorization:AuthManagementUrl"] = "https://auth.invalid/",
            ["TenantWorker:SubjectId"] = WorkerCredentialFixture.Subject.ToString("D"),
            ["TenantWorker:BearerToken"] = "synthetic-test-token",
            ["FileServerPath"] = Path.GetTempPath()
        });
        return configuration;
    }

    private static TenantAttemptOrderEvent[][] AssertCompleteAttempts(TenantAttemptEvidenceCollector evidence,
        TenantAttemptCommandCategory required, int expectedAttempts) =>
        TenantAttemptEvidenceAssertions.CompleteAttempts(evidence.Snapshot(), evidence.BackendPids(),
            required, expectedAttempts);

    private static void SetTenantHeaders(HttpClient client, Guid organisation)
    {
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-test-token");
        client.DefaultRequestHeaders.Add("X-Organisation-Id", organisation.ToString());
    }

    private sealed class Access(Guid organisation, Guid? membership, bool? all, bool contradictSelection) : ICurrentTenantAccess
    {
        public Task<TenantAccessDecision> ResolveAsync(string authenticatedSubjectId, Guid selectedOrganisationId,
            CancellationToken cancellationToken) => Task.FromResult(
            selectedOrganisationId != organisation && !contradictSelection
                ? new TenantAccessDecision(TenantAccessOutcome.Denied)
                : new TenantAccessDecision(TenantAccessOutcome.Authorized,
            new(organisation, membership ?? Guid.NewGuid(),
                all.HasValue
                    ? ["Clients.ViewAll", "Clients.Create", all.Value ? "Clients.EditAll" : "Clients.EditAssigned"]
                    : ["Clients.ViewAll", "Clients.Create"],
                "test", DateTimeOffset.UtcNow)));
    }

    private sealed class TestAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Issue45Test";
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "subject"),
                new Claim(ClaimTypes.Name, "synthetic")], SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), SchemeName)));
        }
    }

    private sealed class ConsumerHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ConsumerAuthorityHandler(), disposeHandler: true);
    }

    private sealed class ConsumerAuthorityHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.Contains("/memberships/"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    ContractVersion = 1,
                    SubjectId = WorkerCredentialFixture.Subject.ToString("D"),
                    OrganisationId = Guid.Parse(request.RequestUri.Segments.Last()),
                    OrganisationMembershipId = Guid.NewGuid(),
                    EffectivePermissionCodes = new[] { "TeamConfiguration.ManageStaffProfiles" },
                    DecisionVersion = "test",
                    ObservedAtUtc = DateTimeOffset.UtcNow
                })
            });
        }
    }
}

public sealed class PostgreSqlClientRuntimeDatabase : IAsyncLifetime
{
    private const string MigratorPassword = "test-migrator-password";
    private const string RuntimePassword = "test-runtime-password";
    private const string RecoveryPassword = "test-recovery-password";
    private readonly PostgreSqlContainer postgres;

    public PostgreSqlClientRuntimeDatabase() : this(null) { }

    internal PostgreSqlClientRuntimeDatabase(string? databaseName) =>
        postgres = TenantDatabase.CreatePostgreSqlFixture(databaseName);

    public string AdministratorConnectionString => postgres.GetConnectionString();
    public string RuntimeConnectionString => Connection("zeka_client_runtime", RuntimePassword);
    public string RecoveryConnectionString =>
        Connection("zeka_client_closure_recovery_test", RecoveryPassword);

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        await ExecuteAdministratorAsync(ReadBootstrapScript("bootstrap-client-roles.sql"));
        await ExecuteAdministratorAsync(
            $"ALTER ROLE zeka_client_migrator PASSWORD '{MigratorPassword}'; ALTER ROLE zeka_client_runtime PASSWORD '{RuntimePassword}';");
        await using var deployment = Deployment(Connection("zeka_client_migrator", MigratorPassword));
        await deployment.Database.OpenConnectionAsync();
        await deployment.Database.ExecuteSqlRawAsync("SET ROLE zeka_client_owner");
        await deployment.Database.ExecuteSqlRawAsync(
            "CREATE TABLE \"__OrganisationTenantMap\" (\"TenantName\" text PRIMARY KEY, \"OrganisationId\" uuid NOT NULL UNIQUE)");
        await deployment.GetService<IMigrator>().MigrateAsync();
        await ExecuteAdministratorAsync(ReadBootstrapScript("bootstrap-client-roles.sql"));
        await RlsSecurityManifestVerifier.VerifyAsync(deployment, typeof(ApplicationDbContext).Assembly);
        await new RuntimeDatabaseIdentityValidator(RuntimeConnectionString, "zeka_client_runtime").StartAsync(default);
    }

    public Task DisposeAsync() => postgres.DisposeAsync().AsTask();

    public Task ProvisionNonProductionRecoveryIdentityAsync() => ExecuteAdministratorAsync($"""
        DO $test_identity$
        BEGIN
          IF NOT EXISTS (
            SELECT FROM pg_catalog.pg_roles
            WHERE rolname='zeka_client_closure_recovery_test') THEN
            CREATE ROLE zeka_client_closure_recovery_test
              LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;
          END IF;
        END $test_identity$;
        ALTER ROLE zeka_client_closure_recovery_test
          LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION
          PASSWORD '{RecoveryPassword}';
        GRANT zeka_client_closure_recovery TO zeka_client_closure_recovery_test
          WITH INHERIT TRUE, SET TRUE, ADMIN FALSE;
        """);

    private static DeploymentDbContext Deployment(string connectionString) => new(
        new DbContextOptionsBuilder<DeploymentDbContext>().UseNpgsql(connectionString).Options);

    private string Connection(string username, string password) => new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
    { Username = username, Password = password }.ConnectionString;

    public async Task ExecuteAdministratorAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static string ReadBootstrapScript(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "Deployments", "database", fileName);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
            directory = directory.Parent;
        }
        throw new FileNotFoundException("The reviewed database role bootstrap script was not found.", fileName);
    }
}
