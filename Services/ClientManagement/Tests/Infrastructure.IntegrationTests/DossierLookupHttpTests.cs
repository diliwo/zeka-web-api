using System.Net;
using System.Security.Claims;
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
using ClientManagement.Tests.Common;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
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

// Real controller, request identity, MediatR policy, dossier predicate and PostgreSQL runtime/RLS.
// Only authentication and the remote current-access decision use synthetic test adapters.
public sealed partial class DossierLookupHttpTests(PostgreSqlClientRuntimeDatabase database)
    : IClassFixture<PostgreSqlClientRuntimeDatabase>
{
    private static int sequence = 9100;

    [Fact]
    public async Task Case_worker_status_requires_active_tenant_membership_and_exact_local_projection()
    {
        var access = new Access(assignedOnly: false) { Permissions = ["Clients.ManageAssignments"] };
        var worker = Guid.NewGuid();
        var foreignOrganisation = Guid.NewGuid();
        var foreignWorker = Guid.NewGuid();
        var unlinkedWorker = Guid.NewGuid();
        await Seed(foreignOrganisation, foreignWorker);
        var memberships = new ActiveTestStaffMembership(access.Organisation, worker);
        await using var app = await Host(access, staffMemberships: memberships);
        using var caller = Client(app, access.Organisation);
        using var foreignCaller = Client(app, foreignOrganisation);

        foreach (var (target, version) in new[] { (Guid.Empty, "1"), (worker, "bad"), (worker, "0"), (worker, "01") })
            await CheckStatus(caller, target, version, HttpStatusCode.BadRequest);
        Assert.Empty(memberships.Observations);

        await CheckStatus(caller, worker, "1", HttpStatusCode.OK, "pendingProjection");
        await Seed(access.Organisation, worker);
        await CheckStatus(caller, worker, "1", HttpStatusCode.OK, "active");
        await CheckStatus(caller, worker, "2", HttpStatusCode.OK, "pendingProjection");

        await CheckStatus(caller, foreignWorker, "1", HttpStatusCode.Forbidden);
        await CheckStatus(caller, unlinkedWorker, "1", HttpStatusCode.Forbidden);
        await CheckStatus(foreignCaller, worker, "1", HttpStatusCode.Forbidden);
        access.Permissions = [];
        await CheckStatus(caller, worker, "1", HttpStatusCode.Forbidden);

        Assert.Equal(new[]
        {
            (access.Organisation, worker, true),
            (access.Organisation, worker, true),
            (access.Organisation, worker, true),
            (access.Organisation, foreignWorker, true),
            (access.Organisation, unlinkedWorker, true)
        }, memberships.Observations);

        static async Task CheckStatus(HttpClient caller, Guid target, string version, HttpStatusCode expected,
            string? expectedState = null)
        {
            using var response = await caller.GetAsync($"/api/v1/case-workers/{target:D}/activation/{version}");
            Assert.Equal(expected, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            if (expectedState is null) return;

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var field = Assert.Single(json.RootElement.EnumerateObject().ToArray());
            Assert.Equal("status", field.Name);
            Assert.Equal(expectedState, field.Value.GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authorized_dossier_preserves_the_existing_success_schema(bool assignedOnly)
    {
        var access = new Access(assignedOnly);
        var id = await Seed(access.Organisation, access.Membership);
        await using var app = await Host(access);
        using var client = Client(app, access.Organisation);
        using var response = await client.GetAsync($"/api/clients/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(id, json.RootElement.GetProperty("clientId").GetInt32());
        Assert.Equal("Synthetic", json.RootElement.GetProperty("firstName").GetString());
        Assert.Equal("Test street", json.RootElement.GetProperty("address").GetProperty("street").GetString());
        // The existing dossier shape retains its supported fields and omits the two retired identifiers.
        var expected = new[] { "clientId", "civilStatus", "firstName", "lastName",
            "gender", "birthDate", "placeOfBirth", "nationality", "email", "phone", "mobilePhone",
            "supportStaffMemberName", "supportStaffMemberService", "supportStartDate", "supportEndDate",
            "nativeLanguage", "contactLanguage", "address", "age", "socialWorkerName", "supports",
            "lastTrainingName", "lastTrainingNote", "lastTrainingResult", "lastTrainingStartDate",
            "lastTrainingEndDate", "lastJobExperienceCompanyName", "lastJobExperienceContractTypeName",
            "lastJobExperienceFunction", "lastJobExperienceStartDate", "lastJobExperienceEndDate" };
        Assert.Equal(expected.OrderBy(x => x), json.RootElement.EnumerateObject().Select(x => x.Name).OrderBy(x => x));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_and_cross_tenant_dossiers_have_the_same_non_disclosing_404(bool assignedOnly)
    {
        var access = new Access(assignedOnly);
        var foreignId = await Seed(Guid.NewGuid(), Guid.NewGuid());
        await using var app = await Host(access);
        using var client = Client(app, access.Organisation);
        client.DefaultRequestHeaders.Add("Origin", "https://foreign.synthetic.test");
        Assert.Equal(await NotFound(client, int.MaxValue), await NotFound(client, foreignId));
    }

    [Fact]
    public async Task Unassigned_same_tenant_dossier_is_indistinguishable_from_missing()
    {
        var access = new Access(assignedOnly: true);
        var hiddenId = await Seed(access.Organisation, Guid.NewGuid());
        await using var app = await Host(access);
        using var client = Client(app, access.Organisation);
        Assert.Equal(await NotFound(client, int.MaxValue), await NotFound(client, hiddenId));
    }

    [Fact]
    public async Task Revoked_permission_remains_403_for_existing_and_missing_dossiers()
    {
        var access = new Access(assignedOnly: true);
        var id = await Seed(access.Organisation, access.Membership);
        await using var app = await Host(access);
        using var client = Client(app, access.Organisation);
        using var before = await client.GetAsync($"/api/clients/{id}");
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        access.Permissions = [];
        foreach (var target in new[] { id, int.MaxValue })
        {
            using var denied = await client.GetAsync($"/api/clients/{target}");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Empty(await denied.Content.ReadAsStringAsync());
        }
        Assert.Equal(3, access.Calls); // No cached positive decision across requests.
    }

    [Theory]
    [InlineData(TenantAccessOutcome.Unauthenticated, HttpStatusCode.Unauthorized)]
    [InlineData(TenantAccessOutcome.Denied, HttpStatusCode.Forbidden)]
    [InlineData(TenantAccessOutcome.Unavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task Authority_failures_are_never_disguised_as_missing(TenantAccessOutcome outcome, HttpStatusCode status)
    {
        var access = new Access(assignedOnly: false);
        var id = await Seed(access.Organisation, access.Membership);
        access.Outcome = outcome;
        await using var app = await Host(access);
        using var client = Client(app, access.Organisation);
        foreach (var target in new[] { id, int.MaxValue })
        {
            using var response = await client.GetAsync($"/api/clients/{target}");
            Assert.Equal(status, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Unauthenticated_http_request_is_challenged_before_current_access_or_resource_lookup()
    {
        var access = new Access(assignedOnly: false);
        await using var app = await Host(access);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/api/clients/{int.MaxValue}");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, access.Calls);
    }

    private static async Task<string> NotFound(HttpClient client, int id)
    {
        using var response = await client.GetAsync($"/api/clients/{id}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(response.Headers, header =>
            header.Key.StartsWith("Access-Control-Allow-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal(404, root.GetProperty("status").GetInt32());
        Assert.Equal("Not Found", root.GetProperty("title").GetString());
        // MVC's standard client error response may carry an opaque request trace ID.
        // All resource-independent fields must match; no resource ID, instance or detail is allowed.
        Assert.All(root.EnumerateObject(), field =>
            Assert.Contains(field.Name, new[] { "type", "title", "status", "traceId" }));
        return JsonSerializer.Serialize(root.EnumerateObject().Where(x => x.Name != "traceId")
            .OrderBy(x => x.Name).ToDictionary(x => x.Name, x => x.Value.Clone()));
    }

    private async Task<WebApplication> Host(Access access, ILoggerProvider? logs = null,
        IReadOnlyDictionary<string, string?>? settings = null, TimeProvider? clock = null,
        IStaffMembershipLink? staffMemberships = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        if (logs is not null) builder.Logging.AddProvider(logs);
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:ClientApiConnection"] = database.RuntimeConnectionString,
            ["FileServerPath"] = Path.GetTempPath()
        });
        if (settings is not null)
            builder.Configuration.AddInMemoryCollection(settings);
        if (clock is not null)
            builder.Services.AddSingleton(clock);
        builder.Services.AddTenantContext();
        builder.Services.AddScoped<IOperationIdentity, TenantRequestIdentity>();
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.RemoveAll<ICurrentTenantAccess>();
        builder.Services.AddSingleton<ICurrentTenantAccess>(access);
        if (staffMemberships is not null)
            builder.Services.Replace(ServiceDescriptor.Singleton<IStaffMembershipLink>(staffMemberships));
        builder.Services.AddAuthentication(TestAuthentication.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthentication>(TestAuthentication.SchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddWebServices(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(ClientsController).Assembly);
        var app = builder.Build();
        app.UseClientRequestPipeline();
        await app.StartAsync();
        return app;
    }

    private static HttpClient Client(WebApplication app, Guid organisation, string subject = "synthetic-worker")
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-User", subject);
        client.DefaultRequestHeaders.Add("X-Organisation-Id", organisation.ToString("D"));
        return client;
    }

    private async Task<int> Seed(Guid organisation, Guid membership, string firstName = "Synthetic",
        string lastName = "Client", bool assigned = true)
    {
        await using var connection = new NpgsqlConnection(database.AdministratorConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(
            "SELECT set_config('zeka.organisation_id', @organisation, true)", connection, tx))
        {
            command.Parameters.AddWithValue("organisation", organisation.ToString("D"));
            await command.ExecuteNonQueryAsync();
        }
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
        await using var context = new ApplicationDbContext(options, TenantEnforcementTests.Scope(organisation));
        await context.Database.UseTransactionAsync(tx);
        var client = SyntheticClient.Create(SyntheticClient.Niss(sequence: Interlocked.Increment(ref sequence)));
        client.FirstName = firstName;
        client.LastName = lastName;
        client.ReferenceNumber = $"dossier-test-{Guid.NewGuid():N}";
        var worker = await context.SocialWorkers.SingleOrDefaultAsync(w => w.OrganisationMembershipId == membership);
        if (worker is null)
        {
            worker = new SocialWorker();
            worker.ApplyProjection(membership, 1, Guid.NewGuid(), true, "Synthetic", "Worker",
                Guid.NewGuid().ToString("N"), "Team", "T");
        }
        if (assigned) context.Add(new SocialCase(client, DateTime.Today.AddDays(-2), worker));
        else context.Add(client);
        await context.SaveChangesAsync();
        await tx.CommitAsync();
        return client.Id;
    }

    private sealed class Access(bool assignedOnly) : ICurrentTenantAccess
    {
        public Guid Organisation { get; } = Guid.NewGuid();
        public Guid Membership { get; set; } = Guid.NewGuid();
        public string[] Permissions { get; set; } = [assignedOnly ? "Clients.ViewAssigned" : "Clients.ViewAll"];
        public TenantAccessOutcome Outcome { get; set; } = TenantAccessOutcome.Authorized;
        public int Calls { get; private set; }
        public Task<TenantAccessDecision> ResolveAsync(string subject, Guid selected, CancellationToken token)
        {
            Calls++;
            // A current Auth decision denies missing membership for the selected organisation.
            // Returning an authorized foreign grant instead would model a distinct integrity failure (503).
            var outcome = Outcome == TenantAccessOutcome.Authorized && selected != Organisation
                ? TenantAccessOutcome.Denied : Outcome;
            return Task.FromResult(new TenantAccessDecision(outcome, outcome == TenantAccessOutcome.Authorized
                ? new(Organisation, Membership, Permissions, "test", DateTimeOffset.UtcNow) : null));
        }
    }

    private sealed class ActiveTestStaffMembership(Guid organisation, Guid worker) : IStaffMembershipLink
    {
        public List<(Guid Organisation, Guid Membership, bool RequireActive)> Observations { get; } = [];

        public Task<bool> VerifyAsync(Guid organisationId, Guid membershipId, bool requireActive,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Observations.Add((organisationId, membershipId, requireActive));
            return Task.FromResult(requireActive && organisationId == organisation && membershipId == worker);
        }
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "DossierLookupTest";
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            Request.Headers.TryGetValue("X-Test-User", out var subject) && subject.Count == 1
                ? AuthenticateResult.Success(new(new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, subject.ToString())], SchemeName)), SchemeName))
                : AuthenticateResult.NoResult());
    }
}
