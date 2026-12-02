using ClientManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using Zeka.PersistenceSecurity;

namespace Infrastructure.IntegrationTests;

internal sealed class UtcAssignmentPilotDatabase : IAsyncDisposable
{
    internal static readonly Guid Organisation = Guid.Parse("319dabc1-e103-4711-860f-ab0d9ba2d2c1");
    private const string BaselineMigration = "20261013163209_ClientActionWritePrerequisite";
    private const string Alter = """
        ALTER TABLE public."SocialCases"
            ADD COLUMN "StartAtUtc" timestamp(6) with time zone,
            ADD COLUMN "EndAtUtc" timestamp(6) with time zone,
            ADD COLUMN "StartUtcProvenance" smallint,
            ADD COLUMN "EndUtcProvenance" smallint;
        """;
    private const string Columns = """
        SELECT a.attname, pg_catalog.format_type(a.atttypid, a.atttypmod),
               a.attnotnull, a.atthasdef, a.attidentity = '', a.attgenerated = '',
               a.attacl IS NULL,
               pg_catalog.has_column_privilege('zeka_client_runtime', a.attrelid, a.attnum, 'SELECT'),
               pg_catalog.has_column_privilege('zeka_client_runtime', a.attrelid, a.attnum, 'INSERT'),
               pg_catalog.has_column_privilege('zeka_client_runtime', a.attrelid, a.attnum, 'UPDATE')
        FROM pg_catalog.pg_attribute AS a
        WHERE a.attrelid = 'public."SocialCases"'::regclass
          AND NOT a.attisdropped AND a.attname IN
            ('StartAtUtc', 'EndAtUtc', 'StartUtcProvenance', 'EndUtcProvenance')
        ORDER BY a.attname COLLATE "C";
        """;
    private static readonly string[] ExpectedColumns =
    [
        "EndAtUtc:timestamp(6) with time zone",
        "EndUtcProvenance:smallint",
        "StartAtUtc:timestamp(6) with time zone",
        "StartUtcProvenance:smallint"
    ];

    private readonly string name = "zeka_utc_pilot_" + Guid.NewGuid().ToString("N");
    private readonly PostgreSqlClientRuntimeDatabase fixture;
    private uint oid;

    public UtcAssignmentPilotDatabase() => fixture = new(name);

    internal string RuntimeConnectionString => BindLoopback(fixture.RuntimeConnectionString);
    internal string MigratorConnectionString => BindLoopback(fixture.MigratorConnectionString);
    internal string AdministratorConnectionString => BindLoopback(fixture.AdministratorConnectionString);

    internal UtcAssignmentPilotScope BindClient(int clientId)
    {
        if (oid == 0) throw new InvalidOperationException("The UTC pilot database has not been admitted.");
        var runtime = new NpgsqlConnectionStringBuilder(RuntimeConnectionString);
        return new(runtime.Host!, runtime.Port, name, oid, Organisation, clientId);
    }

    internal async Task InitializeAsync()
    {
        await fixture.InitializeAsync();
        string[] history;
        await using (var migrator = new NpgsqlConnection(BindLoopback(fixture.MigratorConnectionString)))
        {
            await migrator.OpenAsync();
            var databaseOid = await VerifyIdentityAsync(migrator, "zeka_client_migrator");
            history = await MigrationHistoryAsync(migrator);
            Assert.Equal(BaselineMigration, history.Last());
            var before = await RelationSecurityAsync(migrator);
            Assert.Empty(await ReadColumnsAsync(migrator));

            await using var tx = await migrator.BeginTransactionAsync();
            await ExecuteAsync(migrator, tx, "SET LOCAL ROLE zeka_client_owner");
            Assert.Equal(databaseOid, await VerifyIdentityAsync(migrator, "zeka_client_owner", tx, "zeka_client_migrator"));
            await ExecuteAsync(migrator, tx, Alter);
            Assert.Equal(ExpectedColumns, await ReadColumnsAsync(migrator, tx));
            Assert.Equal(before, await RelationSecurityAsync(migrator, tx));
            await tx.CommitAsync();

            Assert.Equal(databaseOid, await VerifyIdentityAsync(migrator, "zeka_client_migrator"));
            Assert.Equal(history, await MigrationHistoryAsync(migrator));
            Assert.Equal(before, await RelationSecurityAsync(migrator));
            await using var deployment = new DeploymentDbContext(
                new DbContextOptionsBuilder<DeploymentDbContext>().UseNpgsql(migrator).Options);
            await RlsSecurityManifestVerifier.VerifyAsync(deployment, typeof(ApplicationDbContext).Assembly);
            oid = databaseOid;
        }

        await using var runtime = new NpgsqlConnection(RuntimeConnectionString);
        await runtime.OpenAsync();
        Assert.Equal(oid, await VerifyIdentityAsync(runtime, "zeka_client_runtime"));
        Assert.Equal(ExpectedColumns, await ReadColumnsAsync(runtime));
        await new RuntimeDatabaseIdentityValidator(RuntimeConnectionString, "zeka_client_runtime").StartAsync(default);
    }

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    private string BindLoopback(string connectionString)
    {
        var connection = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        if (connection.Database != name || connection.Port is <= 0 or > 65535
            || connection.Host is not ("127.0.0.1" or "localhost"))
            throw new InvalidOperationException("The UTC pilot fixture is not the assigned loopback database.");
        connection.Host = "127.0.0.1";
        return connection.ConnectionString;
    }

    private async Task<uint> VerifyIdentityAsync(NpgsqlConnection connection, string currentRole,
        NpgsqlTransaction? tx = null, string? loginRole = null)
    {
        await using var command = new NpgsqlCommand("""
            SELECT d.oid, d.datname, current_setting('server_version_num')::integer / 10000,
                   current_user::text, session_user::text
            FROM pg_catalog.pg_database AS d
            WHERE d.datname = current_database();
            """, connection, tx);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var observedOid = reader.GetFieldValue<uint>(0);
        Assert.NotEqual(0U, observedOid);
        Assert.Equal(name, reader.GetString(1));
        Assert.Equal(17, reader.GetInt32(2));
        Assert.Equal(currentRole, reader.GetString(3));
        Assert.Equal(loginRole ?? currentRole, reader.GetString(4));
        Assert.False(await reader.ReadAsync());
        return observedOid;
    }

    private static async Task<string?> RelationSecurityAsync(NpgsqlConnection connection, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand("""
            SELECT pg_catalog.pg_get_userbyid(c.relowner), c.relrowsecurity, c.relforcerowsecurity, c.relacl::text
            FROM pg_catalog.pg_class AS c
            WHERE c.oid = 'public."SocialCases"'::regclass AND c.relkind = 'r';
            """, connection, tx);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("zeka_client_owner", reader.GetString(0));
        Assert.True(reader.GetBoolean(1));
        Assert.True(reader.GetBoolean(2));
        var acl = reader.IsDBNull(3) ? null : reader.GetString(3);
        Assert.False(await reader.ReadAsync());
        return acl;
    }

    private static async Task<string[]> MigrationHistoryAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("""
            SELECT "MigrationId" FROM public."__EFMigrationsHistory" ORDER BY "MigrationId";
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var history = new List<string>();
        while (await reader.ReadAsync())
            history.Add(reader.GetString(0));
        return history.ToArray();
    }

    private static async Task<string[]> ReadColumnsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(Columns, connection, tx);
        await using var reader = await command.ExecuteReaderAsync();
        var columns = new List<string>();
        while (await reader.ReadAsync())
        {
            columns.Add($"{reader.GetString(0)}:{reader.GetString(1)}");
            Assert.False(reader.GetBoolean(2));
            Assert.False(reader.GetBoolean(3));
            for (var field = 4; field < reader.FieldCount; field++) Assert.True(reader.GetBoolean(field));
        }
        return columns.ToArray();
    }

    internal static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        await command.ExecuteNonQueryAsync();
    }
}
