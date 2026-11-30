using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AuthManager.API;
using AuthManager.API.Endpoints;
using AuthManager.Application.Authentication;
using AuthManager.Application.Authorization;
using AuthManager.Core.Enums;
using AuthManager.Core.Organisations;
using AuthManager.Infrastructure;
using AuthManager.Infrastructure.Authentication;
using AuthManager.Infrastructure.Identity;
using AuthManager.Infrastructure.Identity.Models;
using AuthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Zeka.Authentication;
using Zeka.Authentication.Tests;

namespace Infrastructure.IntegrationTests;

// Client's provider test loads this fixed factory from the separately built Auth test assembly.
// Only BCL types cross that boundary. The Auth fixture uses its own provider and logical database.
public sealed class UtcAssignmentPilotAuthHost : IAsyncDisposable
{
    private const string Origin = "https://utc-pilot.example.invalid";
    private const string Session = "/api/v1/browser-session/";
    private readonly AuthenticationFixture auth = new();
    private readonly AuthorityObservationClock observationClock = new();
    private readonly Dictionary<string, Guid> memberships = new(StringComparer.Ordinal);
    private readonly string workingDirectory = Directory.CreateTempSubdirectory("zeka-utc-auth-").FullName;
    private readonly string adminConnection;
    private readonly string password = string.Concat('Z', 'u', '1', '!', Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
    private WebApplication? app;
    private NpgsqlDataSource? runtimeDataSource;

    private UtcAssignmentPilotAuthHost(string adminConnection) => this.adminConnection = adminConnection;

    public Uri Endpoint => new(app!.Services.GetRequiredService<IServer>().Features
        .Get<IServerAddressesFeature>()!.Addresses.Single());
    public string Issuer => AuthenticationFixture.Issuer;
    public string Audience => AuthenticationFixture.Audience;
    public string AuthAssembly => typeof(AuthDbContext).Assembly.Location;
    public string ProviderAssembly => typeof(NpgsqlConnection).Assembly.Location;
    public string EntityFrameworkAssembly => typeof(DbContext).Assembly.Location;

    public static async Task<IAsyncDisposable> StartAsync(string postgresAdminConnection,
        Guid organisation, X509Certificate2 certificate)
    {
        var clientDatabase = new NpgsqlConnectionStringBuilder(postgresAdminConnection);
        if (clientDatabase.Host != "127.0.0.1" || clientDatabase.Port is <= 0 or > 65535
            || clientDatabase.Database is not { } clientName
            || !clientName.StartsWith("zeka_utc_pilot_", StringComparison.Ordinal)
            || !Guid.TryParseExact(clientName["zeka_utc_pilot_".Length..], "N", out _)
            || organisation != Guid.Parse("319dabc1-e103-4711-860f-ab0d9ba2d2c1")
            || !certificate.HasPrivateKey)
            throw new InvalidOperationException("The private UTC pilot Auth fixture was not admitted.");

        var databaseName = "zeka_utc_auth_" + Guid.NewGuid().ToString("N");
        await using (var connection = new NpgsqlConnection(clientDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using var verify = new NpgsqlCommand(
                "SELECT current_setting('server_version_num')::integer / 10000, current_database()", connection);
            await using (var reader = await verify.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal(17, reader.GetInt32(0));
                Assert.Equal(clientName, reader.GetString(1));
            }
            await using var create = new NpgsqlCommand(
                "CREATE DATABASE " + new NpgsqlCommandBuilder().QuoteIdentifier(databaseName), connection);
            await create.ExecuteNonQueryAsync();
        }

        clientDatabase.Database = databaseName;
        clientDatabase.Pooling = false;
        var fixture = new UtcAssignmentPilotAuthHost(clientDatabase.ConnectionString);
        try
        {
            await fixture.InitializeAsync(organisation, certificate);
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(Guid organisation, X509Certificate2 certificate)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "zeka-web-api.sln")))
            root = root.Parent;
        var bootstrap = await File.ReadAllTextAsync(Path.Combine(root!.FullName,
            "Deployments/database/bootstrap-auth-roles.sql"));
        await ExecuteAsync(bootstrap);
        await using (var db = Administrator())
        {
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("SET ROLE zeka_auth_owner");
            await db.Database.MigrateAsync();
        }
        await ExecuteAsync(bootstrap);
        var runtimeCredential = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        await using (var connection = new NpgsqlConnection(adminConnection))
        {
            await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(
                "SELECT set_config('zeka.runtime_fixture_credential', @credential, true)", connection, tx);
            command.Parameters.AddWithValue("credential", runtimeCredential);
            await command.ExecuteNonQueryAsync();
            command.Parameters.Clear();
            command.CommandText = """
                DO $provision$ BEGIN
                  EXECUTE pg_catalog.format('ALTER ROLE %I PASSWORD %L', 'zeka_auth_runtime',
                    pg_catalog.current_setting('zeka.runtime_fixture_credential'));
                END $provision$;
                """;
            await command.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        var runtime = new NpgsqlConnectionStringBuilder(adminConnection) { Username = "zeka_auth_runtime" };
        runtime.Remove(nameof(NpgsqlConnectionStringBuilder.Password));
        runtimeDataSource = new NpgsqlDataSourceBuilder(runtime.ConnectionString)
            .UsePasswordProvider(_ => runtimeCredential, (_, _) => ValueTask.FromResult(runtimeCredential))
            .Build();

        var hashKey = Path.Combine(workingDirectory, "session-hash-key");
        var fileOptions = new FileStreamOptions
        {
            Access = FileAccess.Write,
            Mode = FileMode.CreateNew
        };
        if (!OperatingSystem.IsWindows())
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(hashKey, fileOptions))
            await file.WriteAsync(RandomNumberGenerator.GetBytes(32));
        var backend = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = workingDirectory
        });
        backend.Logging.ClearProviders();
        backend.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.UseHttps(certificate)));
        backend.Configuration.AddConfiguration(auth.Configuration()).AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["BrowserSession:Origin"] = Origin,
                ["BrowserSession:TrustedProxyPeers:0"] = "127.0.0.1",
                ["BrowserSession:Limits:PerAddress"] = "60",
                ["BrowserSession:Limits:Aggregate"] = "120",
                ["BrowserSession:Limits:MaxPartitions"] = "16",
                ["BrowserSession:Limits:WindowSeconds"] = "60"
            });
        backend.Services.AddDbContext<AuthDbContext>(options =>
            options.UseNpgsql(runtimeDataSource, provider => provider.EnableRetryOnFailure()));
        backend.ConfigureMicrosoftIdentity();
        backend.Services.AddOnboardingPersistenceFoundations(backend.Configuration);
        backend.Services.AddVerificationRegistration(backend.Configuration, backend.Environment);
        AuthManager.API.TenantAuthentication.AddTenantAuthentication(backend.Services, backend.Configuration);
        backend.Services.AddSingleton<IJwksDocumentSource>(new DocumentSource(auth.Jwks()));
        backend.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        var issuer = IssuerContractTests.Create(auth);
        issuer.ConfirmPublication(await issuer.PrepareAsync());
        backend.Services.AddSingleton<ISessionAccessTokenIssuer>(issuer);
        backend.Services.AddSingleton<IAccessTokenIssuer>(issuer);
        backend.Services.AddSingleton<IPublicJwksPublisher>(issuer);
        backend.Services.AddSingleton(new BrowserSessionPolicy
        {
            HashKeyReference = hashKey,
            AccessLifetime = TimeSpan.FromMinutes(5),
            IdleLifetime = TimeSpan.FromHours(8),
            AbsoluteLifetime = TimeSpan.FromDays(7)
        });
        backend.Services.AddScoped<IBrowserSessions, BrowserSessions>();
        backend.Services.AddScoped<IEligibleOrganisations, EligibleOrganisationsResolver>();
        backend.Services.AddScoped<ICurrentTenantAccess>(services =>
            new CurrentTenantAccessResolver(services.GetRequiredService<AuthDbContext>(), observationClock));
        backend.Services.AddScoped<IActiveOrganisationMembership, ActiveOrganisationMembership>();
        backend.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        backend.Services.AddBrowserSessionTransport();
        app = backend.Build();
        app.UseBrowserSessionAttribution();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapBrowserSessions();
        app.MapTenantAccess();
        app.MapIssuerEndpoints();

        using (var scope = app.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var users = new Dictionary<string, User>();
            foreach (var name in new[] { "owner", "worker", "successor", "revoked" })
            {
                var user = User.Create(Email(name), name + ".utc", name, "Fictional", DateTimeOffset.UtcNow);
                user.EmailConfirmed = true;
                Assert.True((await manager.CreateAsync(user, password)).Succeeded);
                users.Add(name, user);
            }

            await using var db = Administrator();
            var now = DateTimeOffset.UtcNow;
            var org = Organisation.Create(organisation, "Synthetic UTC Pilot", users["owner"].Id, now);
            db.Add(org);
            db.Entry(org).Property(x => x.Status).CurrentValue = OrganisationStatus.Active;
            foreach (var (name, user) in users)
            {
                var persisted = await db.Users.SingleAsync(x => x.Id == user.Id);
                db.Entry(persisted).Property(x => x.Status).CurrentValue = UserStatus.Active;
                var membershipId = Guid.NewGuid();
                memberships.Add(name, membershipId);
                db.Add(name == "owner"
                    ? OrganisationMembership.CreateOwner(membershipId, organisation, user.Id, now)
                    : OrganisationMembership.Create(membershipId, organisation, user.Id, PermissionSet.LimitedViewerId, now));
            }
            await db.SaveChangesAsync();
        }
        await app.StartAsync();
    }

    public Guid Membership(string name) => memberships[name];

    public async Task RevokeAsync(string name)
    {
        await using var db = Administrator();
        var membership = await db.Set<OrganisationMembership>().SingleAsync(x => x.Id == memberships[name]);
        Assert.True(membership.Suspend(DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    public async Task<string> SignInAsync(string name, HttpClient http)
    {
        Assert.True(memberships.ContainsKey(name));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Endpoint, Session + "csrf"));
        request.Headers.Add("X-Forwarded-For", "192.0.2.54");
        using var csrfResponse = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, csrfResponse.StatusCode);
        using var csrf = JsonDocument.Parse(await csrfResponse.Content.ReadAsStringAsync());
        using var signIn = new HttpRequestMessage(HttpMethod.Post, new Uri(Endpoint, Session + "sign-in"));
        signIn.Headers.Add("X-Forwarded-For", "192.0.2.54");
        signIn.Headers.Add("Origin", Origin);
        signIn.Headers.Add("X-Zeka-CSRF", csrf.RootElement.GetProperty("csrfToken").GetString());
        signIn.Content = JsonContent.Create(new { email = Email(name), password });
        using var response = await http.SendAsync(signIn);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("accessToken").GetString()
            ?? throw new InvalidOperationException("Real Auth sign-in did not issue an access token.");
    }

    public Task StopAsync() => app!.StopAsync();

    public void SetObservationAge(int seconds)
    {
        if (seconds is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(seconds));
        observationClock.SetAge(seconds);
    }

    private sealed class AuthorityObservationClock : TimeProvider
    {
        private int age;
        internal void SetAge(int seconds) => Volatile.Write(ref age, seconds);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow - TimeSpan.FromSeconds(Volatile.Read(ref age));
    }

    private static string Email(string name) => name + ".utc-pilot@example.invalid";

    private AuthDbContext Administrator() => new(new DbContextOptionsBuilder<AuthDbContext>()
        .UseNpgsql(adminConnection).Options);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(adminConnection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (app is not null) await app.DisposeAsync();
            if (runtimeDataSource is not null) await runtimeDataSource.DisposeAsync();
        }
        finally
        {
            auth.Dispose();
            var key = Path.Combine(workingDirectory, "session-hash-key");
            if (File.Exists(key)) File.Delete(key);
            Directory.Delete(workingDirectory, recursive: false);
        }
    }
}
