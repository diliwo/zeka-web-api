using ClientManagement.Core.Entities;
using ClientManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class BeneficiaryCreationMappingTests(TenantDatabase database) : IClassFixture<TenantDatabase>
{
    [Theory]
    [InlineData("America/New_York")]
    [InlineData("Pacific/Auckland")]
    public async Task Canonical_microsecond_assignment_and_nullable_identifiers_round_trip(string databaseTimeZone)
    {
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Timezone = databaseTimeZone };
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection.ConnectionString).Options;
        var organisation = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var instant = new DateTime(2026, 10, 25, 14, 30, 0, DateTimeKind.Utc).AddTicks(1234560);
        int beneficiaryId;
        await using (var seed = new ApplicationDbContext(options, TenantEnforcementTests.Scope(organisation)))
        {
            var worker = new SocialWorker();
            worker.ApplyProjection(membership, 1, Guid.NewGuid(), true,
                "Fictional", "Worker", Guid.NewGuid().ToString("N"), "", "");
            seed.Add(worker);
            await seed.SaveChangesAsync();

            var first = Client.CreateSelfAssigned("Fictional", "Alpha", new DateOnly(1990, 7, 1),
                "Nonbinary", "they", "4B", ["one@example.test", "two@example.test"],
                ["+32000000001", "+32000000002"], membership, subject, instant);
            var second = Client.CreateSelfAssigned("Fictional", "Beta", null, null, null, null,
                [], [], membership, subject, instant);
            seed.AddRange(SocialCase.StartSelfAssignment(first, worker.Id, instant),
                SocialCase.StartSelfAssignment(second, worker.Id, instant));
            await seed.SaveChangesAsync();
            beneficiaryId = first.Id;
        }

        await using var verify = new ApplicationDbContext(options, TenantEnforcementTests.Scope(organisation));
        var clients = await verify.Clients.AsNoTracking().ToArrayAsync();
        Assert.Equal(2, clients.Length);
        Assert.All(clients, client =>
        {
            Assert.Null(client.Ssn);
            Assert.Null(client.ReferenceNumber);
            Assert.Equal(membership, client.CreatorMembershipId);
            Assert.Equal(subject, client.CreatorSubjectId);
            Assert.Equal(instant, client.CreatedAtUtc);
            Assert.Equal(DateTimeKind.Utc, client.CreatedAtUtc!.Value.Kind);
        });
        var beneficiary = clients.Single(client => client.Id == beneficiaryId);
        Assert.Equal(new DateTime(1990, 7, 1), beneficiary.BirthDate);
        Assert.Equal("4B", beneficiary.AddressBox);
        Assert.Equal("Nonbinary", beneficiary.GenderIdentity);
        Assert.Equal("they", beneficiary.Pronouns);
        Assert.Equal(new[] { "one@example.test", "two@example.test" }, beneficiary.EmailAddresses);
        Assert.Equal(new[] { "+32000000001", "+32000000002" }, beneficiary.PhoneNumbers);
        Assert.Equal(0, await verify.SocialCases.CountAsync(CurrentAssignment.ActiveAt(instant.AddTicks(-10), instant.Date)));
        Assert.Equal(2, await verify.SocialCases.CountAsync(CurrentAssignment.ActiveAt(instant, instant.Date)));
        var cases = await verify.SocialCases.AsNoTracking().ToArrayAsync();
        Assert.All(cases, assignment =>
        {
            Assert.Equal(DateTimeKind.Utc, assignment.StartedAtUtc!.Value.Kind);
            Assert.Equal(instant, assignment.StartedAtUtc);
            Assert.Null(assignment.EndDate);
        });
    }
}
