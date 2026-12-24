using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed partial class BeneficiaryCreationPostgreSqlTests
{
    private const string EarlierInsertSqlState = "PZ058";
    private const string EarlierInsertFault = "Injected beneficiary insert failure";

    [Theory]
    [InlineData("Clients")]
    [InlineData("SocialCases")]
    public async Task Failure_after_earlier_restricted_insert_rolls_back_without_replay(string table)
    {
        var access = new CurrentAccess();
        await SeedWorkerAsync(access);
        var fault = new EarlierInsertFailureObserver();
        var key = Guid.NewGuid().ToString("D");

        // The class owns its disposable database. Use an AFTER trigger so the proof
        // does not depend on whether EF sends the inserts in one command or several.
        var (install, remove) = table switch
        {
            "Clients" => ("""
                CREATE TRIGGER zeka_test_abort_beneficiary_insert AFTER INSERT ON public."Clients"
                FOR EACH ROW EXECUTE FUNCTION public.zeka_test_abort_beneficiary_insert();
                """, """
                DROP TRIGGER zeka_test_abort_beneficiary_insert ON public."Clients";
                """),
            "SocialCases" => ("""
                CREATE TRIGGER zeka_test_abort_beneficiary_insert AFTER INSERT ON public."SocialCases"
                FOR EACH ROW EXECUTE FUNCTION public.zeka_test_abort_beneficiary_insert();
                """, """
                DROP TRIGGER zeka_test_abort_beneficiary_insert ON public."SocialCases";
                """),
            _ => throw new ArgumentOutOfRangeException(nameof(table))
        };

        await Fixture.Database.ExecuteAdministratorAsync($"""
            BEGIN;
            CREATE FUNCTION public.zeka_test_abort_beneficiary_insert()
                RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $fault$
            BEGIN
                RAISE EXCEPTION USING ERRCODE = '{EarlierInsertSqlState}',
                    MESSAGE = '{EarlierInsertFault}', TABLE = TG_TABLE_NAME;
            END;
            $fault$;
            {install}
            COMMIT;
            """);

        try
        {
            await using var app = await HostAsync(access, Fixture.Settings(access.Organisation), fault);
            using var client = app.GetTestClient();
            using var failed = await SendAsync(client, access, key, HttpMethod.Post);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            using (var json = JsonDocument.Parse(await failed.Content.ReadAsStringAsync()))
            {
                var problem = json.RootElement;
                Assert.Equal(500, problem.GetProperty("status").GetInt32());
                Assert.Equal("An error occurred while processing your request.", problem.GetProperty("title").GetString());
                Assert.True(!problem.TryGetProperty("detail", out var detail) || detail.ValueKind == JsonValueKind.Null);
                Assert.False(problem.TryGetProperty("clientId", out _));
            }

            Assert.Equal(1, fault.Attempts);
            Assert.Equal(EarlierInsertSqlState, fault.SqlState);
            Assert.Equal(table, fault.Table);
            Assert.True(fault.SawExpectedFault);

            using var receipt = await SendAsync(client, access, key, HttpMethod.Get);
            Assert.Equal(HttpStatusCode.NotFound, receipt.StatusCode);
            Assert.Equal((0L, 0L, 0L), await ReadCommittedCountsAsync(access.Organisation));
        }
        finally
        {
            await Fixture.Database.ExecuteAdministratorAsync($"""
                BEGIN;
                {remove}
                DROP FUNCTION public.zeka_test_abort_beneficiary_insert();
                COMMIT;
                """);
        }
    }

    private sealed class EarlierInsertFailureObserver : SaveChangesInterceptor
    {
        public int Attempts { get; private set; }
        public string? SqlState { get; private set; }
        public string? Table { get; private set; }
        public bool SawExpectedFault { get; private set; }

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (eventData.Exception.GetBaseException() is PostgresException failure)
            {
                SqlState = failure.SqlState;
                Table = failure.TableName;
                SawExpectedFault = failure.MessageText == EarlierInsertFault;
            }

            return Task.CompletedTask;
        }
    }
}
