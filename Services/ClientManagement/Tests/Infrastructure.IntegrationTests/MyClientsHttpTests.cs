using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Core.Entities;
using ClientManagement.Infrastructure.Persistence;
using ClientManagement.Tests.Common;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed partial class DossierLookupHttpTests
{
    private const string MyClientsPage = "/api/v1/beneficiaries/my-clients/pages/1";
    private const string InitializationSource = "d0e6d6756d3c0a38506472085fa885289cf58bbb";
    private static readonly DateTimeOffset Handover = new(2026, 9, 14, 14, 15, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("America/New_York", "Pacific/Auckland")]
    [InlineData("Pacific/Auckland", "America/New_York")]
    public async Task My_clients_reads_use_same_day_half_open_handover_in_separate_zones(
        string clockZone, string databaseZone)
    {
        var access = new Access(assignedOnly: false);
        var nextMembership = Guid.NewGuid();
        var id = await SeedMyClients(access.Organisation,
            (access.Membership, Handover.AddHours(-2), Handover),
            (nextMembership, Handover, null));
        var otherWorker = await SeedMyClients(access.Organisation,
            (Guid.NewGuid(), Handover.AddHours(-4), null));
        var overlapping = await SeedMyClients(access.Organisation,
            (access.Membership, Handover.AddHours(-4), null),
            (nextMembership, Handover.AddHours(-3), null));
        var future = await SeedMyClients(access.Organisation,
            (access.Membership, Handover.AddHours(2), null));
        var ended = await SeedMyClients(access.Organisation,
            (access.Membership, Handover.AddHours(-4), Handover.AddHours(-3)));
        var foreign = await SeedMyClients(Guid.NewGuid(), (access.Membership, Handover.AddHours(-4), null));
        var settings = await BindMyClientsAsync(access.Organisation, databaseZone);
        var clock = new MyClientsClock(Handover.AddTicks(-10), clockZone);
        var logs = new LookupLogs();
        await using var app = await Host(access, logs, settings, clock);
        using var http = Client(app, access.Organisation);

        Assert.Equal(new[] { id }, await MyClientsItems(http));
        using (var response = await http.GetAsync(ContactsRoute(id)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(new[] { "address", "contractVersion", "email", "mobilePhone", "phone" }, Keys(payload.RootElement));
            Assert.Equal(new[] { "city", "country", "number", "postcode", "street" },
                Keys(payload.RootElement.GetProperty("address")));
        }
        using (var identity = await http.GetAsync(IdentityRoute(id)))
            Assert.Equal(HttpStatusCode.OK, identity.StatusCode);

        foreach (var hidden in new[] { otherWorker, overlapping, future, ended, foreign, int.MaxValue })
        {
            await ExpectNoMyClientsData(http, ContactsRoute(hidden), HttpStatusCode.NotFound);
            await ExpectNoMyClientsData(http, IdentityRoute(hidden), HttpStatusCode.NotFound);
        }
        Assert.Equal(15, clock.Calls);

        clock.Instant = Handover;
        Assert.Empty(await MyClientsItems(http));
        await ExpectNoMyClientsData(http, ContactsRoute(id), HttpStatusCode.NotFound);
        await ExpectNoMyClientsData(http, IdentityRoute(id), HttpStatusCode.NotFound);

        access.Membership = nextMembership;
        Assert.Equal(new[] { id }, await MyClientsItems(http));
        using (var identity = await http.GetAsync(IdentityRoute(id)))
            Assert.Equal(HttpStatusCode.OK, identity.StatusCode);
        Assert.Equal(20, clock.Calls);
        var overlap = logs.Messages.Where(message => message.Contains("MY_CLIENTS_ASSIGNMENT_OVERLAP", StringComparison.Ordinal));
        Assert.NotEmpty(overlap);
        Assert.All(overlap, message => Assert.Equal("MY_CLIENTS_ASSIGNMENT_OVERLAP", message));
    }

    [Fact]
    public async Task My_clients_refuses_unknown_or_mixed_provenance_and_unlinked_staff()
    {
        var access = new Access(assignedOnly: false);
        var membership = access.Membership;
        var id = await SeedMyClients(access.Organisation, (membership, Handover.AddHours(-1), null));
        var clock = new MyClientsClock(Handover);
        await using (var noScope = await Host(access, clock: clock))
        using (var http = Client(noScope, access.Organisation))
        {
            await ExpectNoMyClientsData(http, MyClientsPage, HttpStatusCode.ServiceUnavailable);
            await ExpectNoMyClientsData(http, ContactsRoute(id), HttpStatusCode.ServiceUnavailable);
            // Legacy ViewAll identity remains available on its existing contract outside synthetic scope.
            using var identity = await http.GetAsync(IdentityRoute(id));
            Assert.Equal(HttpStatusCode.OK, identity.StatusCode);
        }

        var admitted = await BindMyClientsAsync(access.Organisation);
        await using (var wrongMarker = await Host(access, settings: new Dictionary<string, string?>(admitted)
        {
            ["MyClientsSyntheticScope:InitializationId"] = Guid.NewGuid().ToString("D")
        }, clock: clock))
        using (var http = Client(wrongMarker, access.Organisation))
        {
            await ExpectNoMyClientsData(http, MyClientsPage, HttpStatusCode.ServiceUnavailable);
            await ExpectNoMyClientsData(http, IdentityRoute(id), HttpStatusCode.ServiceUnavailable);
        }

        await using var app = await Host(access, settings: admitted, clock: clock);
        using var admittedHttp = Client(app, access.Organisation);
        Assert.Equal(new[] { id }, await MyClientsItems(admittedHttp));
        access.Membership = Guid.NewGuid();
        await ExpectNoMyClientsData(admittedHttp, MyClientsPage, HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(admittedHttp, ContactsRoute(id), HttpStatusCode.ServiceUnavailable);

        access.Membership = membership;
        await SeedMyClients(access.Organisation, (membership, Handover.AddHours(-1), null));
        await ExpectNoMyClientsData(admittedHttp, MyClientsPage, HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(admittedHttp, ContactsRoute(id), HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(admittedHttp, IdentityRoute(id), HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task My_clients_refuses_a_different_installer_source_on_the_same_database()
    {
        var access = new Access(assignedOnly: true);
        var id = await SeedMyClients(access.Organisation, (access.Membership, Handover.AddMinutes(-15), null));
        var admitted = await BindMyClientsAsync(access.Organisation);
        var mismatched = new Dictionary<string, string?>(admitted)
        {
            ["MyClientsSyntheticScope:InitializationSource"] = new string('1', 40)
        };
        await using var app = await Host(access, settings: mismatched, clock: new MyClientsClock(Handover));
        using var http = Client(app, access.Organisation);
        await ExpectNoMyClientsData(http, MyClientsPage, HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(http, ContactsRoute(id), HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(http, IdentityRoute(id), HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task My_clients_contacts_are_reauthorized_and_projection_never_hydrates_invalid_niss()
    {
        var access = new Access(assignedOnly: true);
        var id = await SeedMyClients(access.Organisation, (access.Membership, Handover.AddMinutes(-15), null));
        await UseMyClientsSeedAsync(access.Organisation, async (connection, tx) =>
        {
            await using var edit = new NpgsqlCommand("""
                UPDATE public."Clients" SET "Ssn" = 'invalid fixture',
                    "Address_Number" = NULL, "Address_Street" = NULL, "Address_PostalCode" = NULL,
                    "Address_City" = NULL, "Address_Country" = NULL, "Phone_PhoneNumber" = NULL,
                    "MobilePhone_PhoneNumber" = NULL, "Email_EmailAddress" = NULL WHERE "Id" = @id
                """, connection, tx);
            edit.Parameters.AddWithValue("id", id);
            Assert.Equal(1, await edit.ExecuteNonQueryAsync());
            return true;
        });
        var scope = await BindMyClientsAsync(access.Organisation);
        var clock = new MyClientsClock(Handover);
        await using var app = await Host(access, settings: scope, clock: clock);
        using var http = Client(app, access.Organisation);
        Assert.Equal(new[] { id }, await MyClientsItems(http));
        Assert.Equal(1, access.Calls); // Contacts are a distinct request and authority decision.

        using (var contacts = await http.GetAsync(ContactsRoute(id)))
        {
            Assert.Equal(HttpStatusCode.OK, contacts.StatusCode);
            Assert.True(contacts.Headers.CacheControl?.NoStore);
            using var payload = JsonDocument.Parse(await contacts.Content.ReadAsStringAsync());
            Assert.All(new[] { "address", "email", "mobilePhone", "phone" }, field =>
                Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty(field).ValueKind));
        }

        access.Permissions = [];
        await ExpectNoMyClientsData(http, ContactsRoute(id), HttpStatusCode.Forbidden);
        access.Outcome = TenantAccessOutcome.Unauthenticated;
        await ExpectNoMyClientsData(http, ContactsRoute(id), HttpStatusCode.Unauthorized);
        access.Outcome = TenantAccessOutcome.Unavailable;
        await ExpectNoMyClientsData(http, ContactsRoute(id), HttpStatusCode.ServiceUnavailable);
        Assert.Equal(5, access.Calls);
        Assert.Equal(2, clock.Calls); // Refused authority never reached the provider read.
    }

    [Fact]
    public async Task My_clients_pages_only_own_cases_and_refuses_a_changed_staff_projection()
    {
        var access = new Access(assignedOnly: false);
        var assigned = new List<int>();
        for (var i = 0; i < 22; i++)
            assigned.Add(await SeedMyClients(access.Organisation, (access.Membership, Handover.AddMinutes(-15), null)));
        var other = Guid.NewGuid();
        await SeedMyClients(access.Organisation, (other, Handover.AddMinutes(-15), null));
        var settings = await BindMyClientsAsync(access.Organisation);
        await using var app = await Host(access, settings: settings, clock: new MyClientsClock(Handover));
        using var http = Client(app, access.Organisation);
        Assert.Equal(assigned.Take(20), await MyClientsItems(http, hasMore: true));
        Assert.Equal(assigned.Skip(20), await MyClientsItems(http, "/api/v1/beneficiaries/my-clients/pages/2"));
        Assert.Empty(await MyClientsItems(http, "/api/v1/beneficiaries/my-clients/pages/3"));

        await UseMyClientsSeedAsync(access.Organisation, async (connection, tx) =>
        {
            await using var edit = new NpgsqlCommand("""
                UPDATE public."SocialWorkers" SET "ProjectionVersion" = "ProjectionVersion" + 1
                WHERE "OrganisationId" = @organisation AND "OrganisationMembershipId" = @membership
                """, connection, tx);
            edit.Parameters.AddWithValue("organisation", access.Organisation);
            edit.Parameters.AddWithValue("membership", access.Membership);
            Assert.Equal(1, await edit.ExecuteNonQueryAsync());
            return true;
        });

        await ExpectNoMyClientsData(http, MyClientsPage, HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(http, ContactsRoute(assigned[0]), HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(http, IdentityRoute(assigned[0]), HttpStatusCode.ServiceUnavailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task My_clients_fixture_seal_rejects_out_of_domain_postgresql_intervals(bool unboundedLookalike)
    {
        var access = new Access(assignedOnly: true);
        var id = await SeedMyClients(access.Organisation, (access.Membership, Handover.AddMinutes(-15), null));
        var binding = await BindMyClientsAsync(access.Organisation);
        await using var app = await Host(access, settings: binding, clock: new MyClientsClock(Handover));
        using var http = Client(app, access.Organisation);
        Assert.Equal(new[] { id }, await MyClientsItems(http));

        await UseMyClientsSeedAsync(access.Organisation, async (connection, tx) =>
        {
            await using var edit = new NpgsqlCommand("""
                UPDATE public."SocialCases"
                SET "StartDate" = CASE WHEN @unbounded THEN "StartDate" ELSE TIMESTAMP '2026-09-14 14:00:00 BC' END,
                    "EndDate" = CASE WHEN @unbounded THEN TIMESTAMP 'infinity' ELSE "EndDate" END
                WHERE "OrganisationId" = @organisation AND "ClientId" = @id
                """, connection, tx);
            edit.Parameters.AddWithValue("unbounded", unboundedLookalike);
            edit.Parameters.AddWithValue("organisation", access.Organisation);
            edit.Parameters.AddWithValue("id", id);
            Assert.Equal(1, await edit.ExecuteNonQueryAsync());
            return true;
        });
        await ExpectNoMyClientsData(http, MyClientsPage, HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(http, ContactsRoute(id), HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(http, IdentityRoute(id), HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task My_clients_direct_unauthenticated_challenges_are_no_store_before_authority_resolution()
    {
        var access = new Access(assignedOnly: true);
        await using var app = await Host(access);
        using var anonymous = app.GetTestClient();
        foreach (var path in new[] { MyClientsPage, ContactsRoute(42) })
        {
            using var response = await anonymous.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(0, access.Calls);
    }

    [Fact]
    public async Task My_clients_proves_an_unprojected_owner_empty_but_refuses_either_identity_mismatch()
    {
        var access = new Access(assignedOnly: false);
        var owner = Guid.NewGuid();
        var ownerMembership = access.Membership;
        var workerMembership = Guid.NewGuid();
        var clientId = await SeedMyClients(access.Organisation, (workerMembership, Handover.AddMinutes(-15), null));
        var settings = await BindMyClientsAsync(access.Organisation);
        AttestOwner(settings, owner, ownerMembership);
        await using var app = await Host(access, settings: settings, clock: new MyClientsClock(Handover));
        using var ownerHttp = Client(app, access.Organisation, owner.ToString("D"));
        Assert.Empty(await MyClientsItems(ownerHttp));
        await ExpectNoMyClientsData(ownerHttp, ContactsRoute(clientId), HttpStatusCode.NotFound);
        await ExpectNoMyClientsData(ownerHttp, IdentityRoute(clientId), HttpStatusCode.NotFound);

        using var workerHttp = Client(app, access.Organisation, Guid.NewGuid().ToString("D"));
        await ExpectNoMyClientsData(workerHttp, MyClientsPage, HttpStatusCode.ServiceUnavailable);

        access.Membership = workerMembership;
        await ExpectNoMyClientsData(ownerHttp, MyClientsPage, HttpStatusCode.ServiceUnavailable);
        Assert.Equal(new[] { clientId }, await MyClientsItems(workerHttp));

        access.Membership = ownerMembership;
        access.Permissions = ["Clients.ViewAssigned"];
        await ExpectNoMyClientsData(ownerHttp, MyClientsPage, HttpStatusCode.ServiceUnavailable);
        access.Permissions = [];
        await ExpectNoMyClientsData(ownerHttp, MyClientsPage, HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("SubjectId")]
    [InlineData("MembershipId")]
    public async Task My_clients_refuses_malformed_non_worker_attestation(string malformed)
    {
        var access = new Access(assignedOnly: false);
        var owner = Guid.NewGuid();
        var settings = await BindMyClientsAsync(access.Organisation);
        AttestOwner(settings, owner, access.Membership);
        settings[$"MyClientsSyntheticScope:Organisations:0:NonWorkerOwner:{malformed}"] = "malformed";
        await using var app = await Host(access, settings: settings, clock: new MyClientsClock(Handover));
        using var http = Client(app, access.Organisation, owner.ToString("D"));
        await ExpectNoMyClientsData(http, MyClientsPage, HttpStatusCode.ServiceUnavailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task My_clients_refuses_a_non_worker_attestation_if_any_projection_exists(bool softDeleted)
    {
        var access = new Access(assignedOnly: false);
        var owner = Guid.NewGuid();
        var id = await SeedMyClients(access.Organisation, (access.Membership, Handover.AddMinutes(-15), null));
        if (softDeleted)
        {
            await UseMyClientsSeedAsync(access.Organisation, async (connection, tx) =>
            {
                await using var edit = new NpgsqlCommand("""
                    UPDATE public."SocialWorkers" SET "Softdelete" = TRUE
                    WHERE "OrganisationId" = @organisation AND "OrganisationMembershipId" = @membership
                    """, connection, tx);
                edit.Parameters.AddWithValue("organisation", access.Organisation);
                edit.Parameters.AddWithValue("membership", access.Membership);
                Assert.Equal(1, await edit.ExecuteNonQueryAsync());
                return true;
            });
        }
        var settings = await BindMyClientsAsync(access.Organisation);
        AttestOwner(settings, owner, access.Membership);
        await using var app = await Host(access, settings: settings, clock: new MyClientsClock(Handover));
        using var http = Client(app, access.Organisation, owner.ToString("D"));
        await ExpectNoMyClientsData(http, MyClientsPage, HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(http, ContactsRoute(id), HttpStatusCode.ServiceUnavailable);
        await ExpectNoMyClientsData(http, IdentityRoute(id), HttpStatusCode.ServiceUnavailable);
    }

    private static void AttestOwner(Dictionary<string, string?> settings, Guid subject, Guid membership)
    {
        settings["MyClientsSyntheticScope:Organisations:0:NonWorkerOwner:SubjectId"] = subject.ToString("D");
        settings["MyClientsSyntheticScope:Organisations:0:NonWorkerOwner:MembershipId"] = membership.ToString("D");
    }

    private static string ContactsRoute(int id) => $"/api/v1/beneficiaries/my-clients/{id}/contacts";

    private static async Task ExpectNoMyClientsData(HttpClient http, string path, HttpStatusCode expected)
    {
        using var response = await http.GetAsync(path);
        Assert.Equal(expected, response.StatusCode);
        var payload = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("displayName", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("beneficiaryId", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("email", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("items", payload, StringComparison.Ordinal);
    }

    private static async Task<int[]> MyClientsItems(HttpClient http, string route = MyClientsPage, bool hasMore = false)
    {
        using var response = await http.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = payload.RootElement;
        Assert.Equal(new[] { "contractVersion", "hasMore", "items" }, Keys(root));
        Assert.Equal(hasMore, root.GetProperty("hasMore").GetBoolean());
        return root.GetProperty("items").EnumerateArray().Select(row =>
        {
            Assert.Equal(new[] { "beneficiaryId", "dateOfBirth", "firstName", "lastName" }, Keys(row));
            Assert.Equal("1980-03-15", row.GetProperty("dateOfBirth").GetString());
            return row.GetProperty("beneficiaryId").GetInt32();
        }).ToArray();
    }

    private Task<int> SeedMyClients(Guid organisation, params (Guid Worker, DateTimeOffset Start, DateTimeOffset? End)[] cases) =>
        UseMyClientsSeedAsync(organisation, async (connection, tx) =>
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
            await using var context = new ApplicationDbContext(options, TenantEnforcementTests.Scope(organisation));
            await context.Database.UseTransactionAsync(tx);
            var client = SyntheticClient.Create(SyntheticClient.Niss(sequence: Interlocked.Increment(ref sequence)));
            client.ReferenceNumber = Guid.NewGuid().ToString("N");
            context.Add(client);
            foreach (var (membership, start, end) in cases)
            {
                var worker = await context.SocialWorkers.SingleOrDefaultAsync(w => w.OrganisationMembershipId == membership);
                if (worker is null)
                {
                    worker = new SocialWorker();
                    worker.ApplyProjection(membership, 1, Guid.NewGuid(), true, "Synthetic", "Worker",
                        Guid.NewGuid().ToString("N"), "Team", "T");
                }
                context.Add(new SocialCase(client, start.UtcDateTime, worker) { EndDate = end?.UtcDateTime });
            }
            await context.SaveChangesAsync();
            return client.Id;
        });

    private async Task<Dictionary<string, string?>> BindMyClientsAsync(Guid organisation, string dbZone = "Etc/UTC")
    {
        var initializationId = Guid.NewGuid();
        var binding = await UseMyClientsSeedAsync(organisation, async (connection, tx) =>
        {
            using var quotedName = new NpgsqlCommandBuilder();
            await using var marker = new NpgsqlCommand(
                $"COMMENT ON DATABASE {quotedName.QuoteIdentifier(connection.Database)} IS 'zeka-m1-database/v1:{initializationId:D}:client:{InitializationSource}'",
                connection, tx);
            await marker.ExecuteNonQueryAsync();

            await using var rows = new NpgsqlCommand("""
                SELECT "Id", "Softdelete" FROM public."Clients"
                    WHERE "OrganisationId" = @organisation ORDER BY "Id";
                SELECT "SocialWorkerId", "OrganisationMembershipId", "ProjectionVersion", "LastProjectionEventId", "Softdelete"
                    FROM public."SocialWorkers" WHERE "OrganisationId" = @organisation ORDER BY "SocialWorkerId";
                SELECT "SchoolRegistrationId", "ClientId", "SocialWorkerId", "StartDate", "EndDate", "Softdelete"
                    FROM public."SocialCases" WHERE "OrganisationId" = @organisation ORDER BY "SchoolRegistrationId";
                """, connection, tx);
            rows.Parameters.AddWithValue("organisation", organisation);
            var text = new StringBuilder();
            await using var reader = await rows.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                text.Append(CultureInfo.InvariantCulture, $"client:{reader.GetInt32(0)}:{Flag(1)}\n");
            Assert.True(await reader.NextResultAsync());
            while (await reader.ReadAsync())
                text.Append(CultureInfo.InvariantCulture,
                    $"worker:{reader.GetInt32(0)}:{reader.GetGuid(1):D}:{reader.GetInt64(2)}:{reader.GetGuid(3):D}:{Flag(4)}\n");
            Assert.True(await reader.NextResultAsync());
            while (await reader.ReadAsync())
                text.Append(CultureInfo.InvariantCulture,
                    $"case:{reader.GetInt32(0)}:{reader.GetInt32(1)}:{reader.GetInt32(2)}:{Wall(3)}:{Wall(4)}:{Flag(5)}\n");
            return (connection.Database, Hash: Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))
                .ToLowerInvariant());

            int Flag(int i) => reader.GetBoolean(i) ? 1 : 0;
            string Wall(int i) => reader.IsDBNull(i) ? "-"
                : reader.GetDateTime(i).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
        });
        return new Dictionary<string, string?>
        {
            ["ConnectionStrings:ClientApiConnection"] = new NpgsqlConnectionStringBuilder(database.RuntimeConnectionString)
            {
                Timezone = dbZone
            }.ConnectionString,
            ["MyClientsSyntheticScope:Database"] = binding.Database,
            ["MyClientsSyntheticScope:InitializationId"] = initializationId.ToString("D"),
            ["MyClientsSyntheticScope:InitializationSource"] = InitializationSource,
            ["MyClientsSyntheticScope:Organisations:0:OrganisationId"] = organisation.ToString("D"),
            ["MyClientsSyntheticScope:Organisations:0:Fingerprint"] = binding.Hash
        };
    }

    private async Task<T> UseMyClientsSeedAsync<T>(Guid organisation, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> action)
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
        var result = await action(connection, tx);
        await tx.CommitAsync();
        return result;
    }

    private sealed class MyClientsClock(DateTimeOffset instant, string zone = "Etc/UTC") : TimeProvider
    {
        public DateTimeOffset Instant { get; set; } = instant;
        public int Calls { get; private set; }
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.FindSystemTimeZoneById(zone);
        public override DateTimeOffset GetUtcNow()
        {
            Calls++;
            return Instant;
        }
    }
}
