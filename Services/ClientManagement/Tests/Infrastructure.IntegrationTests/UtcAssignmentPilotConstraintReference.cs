using Npgsql;
using Xunit;

namespace Infrastructure.IntegrationTests;

internal static class UtcAssignmentPilotConstraintReference
{
    internal const string Migration = "20260912180001_PostgreSqlRlsAndRuntimeRoles";
    internal static readonly string[] History =
    [
        "20250425093851_Initial Migration",
        "20260904124417_OrganisationTenantConstraints",
        "20260910165923_ExplicitTenantEnforcement",
        Migration
    ];

    private static readonly string[] Roles =
    [
        "zeka_client_owner", "zeka_client_migrator", "zeka_client_runtime", "zeka_client_closure_recovery"
    ];

    private static readonly string[] LaterTables =
    [
        "OrganisationExportFences", "OrganisationExportFragments", "OrganisationExportInbox", "OrganisationExportOutbox",
        "OrganisationClosureFences", "OrganisationClosureInbox", "OrganisationClosureOutbox",
        "Interactions", "FollowUpActions", "ActionChanges", "IdempotencyReceipts"
    ];

    private static readonly string[] LaterFunctions =
    [
        "zeka.reject_writes_during_closure_fence()",
        "zeka.reject_writes_during_export_fence()",
        "zeka.release_organisation_closure_fence(uuid,uuid,text,bigint,text,integer,uuid,uuid,uuid,timestamp with time zone)"
    ];

    private static readonly string[] LifecycleGuardedTables =
    [
        "Clients", "SocialWorkers", "SocialCases", "Assessments", "ProfessionalAssessments",
        "ProfessionnalExperience", "SchoolRegistrations", "MonitoringReports"
    ];

    private const string BoundaryCtes = """
        WITH later_table AS (SELECT unnest(@laterTables::text[]) AS name),
        later_relation AS (
            SELECT name FROM later_table UNION ALL SELECT name || '_Id_seq' FROM later_table
        ), later_trigger AS (
            SELECT name AS table_name, format('trg_%s_%s_fence', lower(name), lifecycle) AS trigger_name
            FROM unnest(@guardedTables::text[]) AS names(name)
            CROSS JOIN (VALUES ('closure'), ('export')) AS phases(lifecycle)
        ), later_routine AS (
            SELECT p.oid
            FROM pg_catalog.pg_proc AS p
            JOIN pg_catalog.pg_namespace AS n ON n.oid = p.pronamespace
            JOIN unnest(@laterFunctions::text[]) AS f(signature)
                ON replace(format('%I.%I(%s)', n.nspname, p.proname, pg_catalog.oidvectortypes(p.proargtypes)), ' ', '')
                   = replace(f.signature, ' ', '')
            WHERE n.nspname = 'zeka'
        )
        """;

    private const string BoundarySql = BoundaryCtes + """
        SELECT
            (SELECT count(*) FROM later_relation
             WHERE to_regclass(format('public.%I', name)) IS NOT NULL),
            (SELECT count(*) FROM later_trigger AS f
             JOIN pg_trigger AS t ON t.tgrelid = to_regclass(format('public.%I', f.table_name))
              AND t.tgname = f.trigger_name AND NOT t.tgisinternal),
            (SELECT count(*) FROM later_routine);
        """;

    // Capture only shared objects. Each excluded identity is independently checked in BoundarySql.
    private const string CatalogSql = BoundaryCtes + """
        , managed_role AS (
            SELECT * FROM pg_roles WHERE rolname = ANY(@roles::name[])
        ), managed_schema AS (
            SELECT * FROM pg_namespace WHERE nspname IN ('public', 'zeka')
        ), own_database AS (
            SELECT * FROM pg_database WHERE datname = current_database()
        ), relation AS (
            SELECT c.*, format('%I.%I', n.nspname, c.relname) AS identity
            FROM pg_class AS c JOIN managed_schema AS n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'S', 'v', 'm', 'f')
              AND NOT (n.nspname = 'public' AND EXISTS (SELECT FROM later_relation WHERE name = c.relname))
        ), regular_column AS (
            SELECT a.*, c.identity, format('%s.%I', c.identity, a.attname) AS column_identity
            FROM pg_attribute AS a JOIN relation AS c ON c.oid = a.attrelid AND c.relkind <> 'S'
            WHERE a.attnum > 0 AND NOT a.attisdropped
        ), routine AS (
            SELECT p.*, format('%I.%I(%s)', n.nspname, p.proname, pg_get_function_identity_arguments(p.oid)) AS identity
            FROM pg_proc AS p JOIN managed_schema AS n ON n.oid = p.pronamespace
            WHERE NOT EXISTS (SELECT FROM later_routine AS omitted WHERE omitted.oid = p.oid)
        ), acl_source AS (
            SELECT 'database' AS scope, 'current' AS identity, datacl AS acl FROM own_database
            UNION ALL SELECT 'schema', nspname, nspacl FROM managed_schema
            UNION ALL SELECT 'relation', identity, relacl FROM relation
            UNION ALL SELECT 'column', column_identity, attacl FROM regular_column
            UNION ALL SELECT 'routine', identity, proacl FROM routine
            UNION ALL SELECT 'parameter', parname, paracl FROM pg_parameter_acl
            UNION ALL
                SELECT 'default', format('%I.%s.%s', r.rolname, COALESCE(n.nspname, ''), d.defaclobjtype), d.defaclacl
                FROM pg_default_acl AS d JOIN managed_role AS r ON r.oid = d.defaclrole
                LEFT JOIN pg_namespace AS n ON n.oid = d.defaclnamespace
        ), catalog AS (
            SELECT 'role' AS section, rolname::text AS identity,
                   jsonb_build_array(rolcanlogin, rolsuper, rolinherit, rolcreaterole, rolcreatedb,
                                     rolreplication, rolbypassrls, rolconnlimit, rolvaliduntil, rolconfig) AS details
            FROM managed_role
            UNION ALL
            SELECT 'membership',
                   format('%I.%I.%I', pg_get_userbyid(roleid), pg_get_userbyid(member), pg_get_userbyid(grantor)),
                   jsonb_build_array(admin_option, inherit_option, set_option)
            FROM pg_auth_members AS a
            WHERE EXISTS (SELECT FROM managed_role AS r WHERE r.oid IN (a.roleid, a.member, a.grantor))
            UNION ALL
            SELECT 'database', 'current', jsonb_build_array(pg_get_userbyid(datdba), encoding, datcollate, datctype)
            FROM own_database
            UNION ALL
            SELECT 'schema', nspname, jsonb_build_array(pg_get_userbyid(nspowner)) FROM managed_schema
            UNION ALL
            SELECT 'relation', identity, jsonb_build_array(pg_get_userbyid(relowner), relkind, relrowsecurity,
                                                           relforcerowsecurity, relpersistence, relispartition)
            FROM relation
            UNION ALL
            SELECT 'column', a.column_identity,
                   jsonb_build_array(a.attnum, format_type(a.atttypid, a.atttypmod), a.attnotnull, a.attidentity,
                                     a.attgenerated, pg_get_expr(d.adbin, d.adrelid), n.nspname, l.collname)
            FROM regular_column AS a
            LEFT JOIN pg_attrdef AS d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            LEFT JOIN pg_collation AS l ON l.oid = a.attcollation
            LEFT JOIN pg_namespace AS n ON n.oid = l.collnamespace
            UNION ALL
            SELECT 'sequence definition', c.identity, jsonb_build_array(format_type(s.seqtypid, NULL), seqstart,
                                                                        seqincrement, seqmax, seqmin, seqcache, seqcycle)
            FROM pg_sequence AS s JOIN relation AS c ON c.oid = s.seqrelid
            UNION ALL
            SELECT 'sequence linkage', s.identity,
                   jsonb_build_array(c.identity, a.attname, d.deptype)
            FROM relation AS s JOIN pg_depend AS d ON d.classid = 'pg_class'::regclass
                AND d.objid = s.oid AND d.refclassid = 'pg_class'::regclass AND d.deptype IN ('a', 'i')
            JOIN relation AS c ON c.oid = d.refobjid
            JOIN regular_column AS a ON a.attrelid = c.oid AND a.attnum = d.refobjsubid
            WHERE s.relkind = 'S'
            UNION ALL
            SELECT 'constraint', format('%s.%I', c.identity, k.conname),
                   jsonb_build_array(pg_get_constraintdef(k.oid), k.contype, k.convalidated,
                                     k.condeferrable, k.condeferred, k.connoinherit)
            FROM pg_constraint AS k JOIN relation AS c ON c.oid = k.conrelid
            UNION ALL
            SELECT 'index', format('%s.%I', c.identity, i.relname),
                   jsonb_build_array(pg_get_indexdef(x.indexrelid), x.indisvalid, x.indisready)
            FROM pg_index AS x JOIN relation AS c ON c.oid = x.indrelid JOIN pg_class AS i ON i.oid = x.indexrelid
            UNION ALL
            SELECT 'policy', format('%s.%I', c.identity, p.polname),
                   jsonb_build_array(p.polcmd, p.polpermissive,
                       (SELECT array_agg(CASE WHEN r = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(r)::text END
                                         ORDER BY CASE WHEN r = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(r)::text END COLLATE "C")
                        FROM unnest(p.polroles) AS roles(r)),
                       pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid))
            FROM pg_policy AS p JOIN relation AS c ON c.oid = p.polrelid
            UNION ALL
            SELECT 'routine', p.identity, jsonb_build_array(pg_get_userbyid(p.proowner), p.prokind, p.proconfig,
                   CASE WHEN p.prokind <> 'a' THEN pg_get_functiondef(p.oid) END)
            FROM routine AS p
            UNION ALL
            SELECT 'trigger', format('%s.%I', c.identity, t.tgname),
                   jsonb_build_array(t.tgenabled, pg_get_triggerdef(t.oid))
            FROM pg_trigger AS t JOIN relation AS c ON c.oid = t.tgrelid
            WHERE NOT t.tgisinternal AND NOT EXISTS (
                SELECT FROM later_trigger AS f WHERE f.trigger_name = t.tgname
                  AND to_regclass(format('public.%I', f.table_name)) = c.oid)
            UNION ALL
            SELECT 'effective database', r.rolname,
                   jsonb_build_array(has_database_privilege(r.oid, d.oid, 'CONNECT'),
                                     has_database_privilege(r.oid, d.oid, 'CREATE'),
                                     has_database_privilege(r.oid, d.oid, 'TEMPORARY'))
            FROM managed_role AS r CROSS JOIN own_database AS d
            UNION ALL
            SELECT 'effective schema', format('%I.%I', r.rolname, n.nspname),
                   jsonb_build_array(has_schema_privilege(r.oid, n.oid, 'USAGE'),
                                     has_schema_privilege(r.oid, n.oid, 'CREATE'))
            FROM managed_role AS r CROSS JOIN managed_schema AS n
            UNION ALL
            SELECT 'effective table', format('%I.%s', r.rolname, c.identity),
                   jsonb_build_array(has_table_privilege(r.oid, c.oid, 'SELECT'),
                                     has_table_privilege(r.oid, c.oid, 'INSERT'),
                                     has_table_privilege(r.oid, c.oid, 'UPDATE'),
                                     has_table_privilege(r.oid, c.oid, 'DELETE'),
                                     has_table_privilege(r.oid, c.oid, 'TRUNCATE'),
                                     has_table_privilege(r.oid, c.oid, 'REFERENCES'),
                                     has_table_privilege(r.oid, c.oid, 'TRIGGER'),
                                     has_table_privilege(r.oid, c.oid, 'MAINTAIN'))
            FROM managed_role AS r CROSS JOIN relation AS c WHERE c.relkind <> 'S'
            UNION ALL
            SELECT 'effective column', format('%I.%s', r.rolname, a.column_identity),
                   jsonb_build_array(has_column_privilege(r.oid, a.attrelid, a.attnum, 'SELECT'),
                                     has_column_privilege(r.oid, a.attrelid, a.attnum, 'INSERT'),
                                     has_column_privilege(r.oid, a.attrelid, a.attnum, 'UPDATE'),
                                     has_column_privilege(r.oid, a.attrelid, a.attnum, 'REFERENCES'))
            FROM managed_role AS r CROSS JOIN regular_column AS a
            UNION ALL
            SELECT 'effective sequence', format('%I.%s', r.rolname, c.identity),
                   jsonb_build_array(has_sequence_privilege(r.oid, c.oid, 'USAGE'),
                                     has_sequence_privilege(r.oid, c.oid, 'SELECT'),
                                     has_sequence_privilege(r.oid, c.oid, 'UPDATE'))
            FROM managed_role AS r CROSS JOIN relation AS c WHERE c.relkind = 'S'
            UNION ALL
            SELECT 'effective routine', format('%I.%s', r.rolname, p.identity),
                   jsonb_build_array(has_function_privilege(r.oid, p.oid, 'EXECUTE'))
            FROM managed_role AS r CROSS JOIN routine AS p
            UNION ALL
            SELECT 'acl ' || x.scope, x.identity,
                   jsonb_build_array(x.acl IS NULL,
                      (SELECT jsonb_agg(a.details ORDER BY a.details)
                       FROM (SELECT jsonb_build_array(pg_get_userbyid(grantor),
                                  CASE WHEN grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(grantee)::text END,
                                  privilege_type, is_grantable) AS details
                             FROM aclexplode(x.acl)) AS a))
            FROM acl_source AS x
        )
        SELECT section, identity, details::text
        FROM catalog ORDER BY section COLLATE "C", identity COLLATE "C", details;
        """;

    internal static async Task<CatalogEntry[]> CaptureAsync(UtcAssignmentPilotDatabase database, bool predecessor)
    {
        await using var connection = new NpgsqlConnection(database.MigratorConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await UtcAssignmentPilotDatabase.ExecuteAsync(connection, transaction, "SET LOCAL search_path = pg_catalog");

        await using (var boundary = CatalogCommand(BoundarySql, connection, transaction))
        await using (var seen = await boundary.ExecuteReaderAsync())
        {
            Assert.True(await seen.ReadAsync());
            Assert.Equal(predecessor ? 0L : 2L * LaterTables.Length, seen.GetInt64(0));
            Assert.Equal(predecessor ? 0L : 2L * LifecycleGuardedTables.Length, seen.GetInt64(1));
            Assert.Equal(predecessor ? 0L : LaterFunctions.LongLength, seen.GetInt64(2));
            Assert.False(await seen.ReadAsync());
        }

        await using var query = CatalogCommand(CatalogSql, connection, transaction);
        query.Parameters.AddWithValue("roles", Roles);
        await using var rows = await query.ExecuteReaderAsync();
        var result = new List<CatalogEntry>();
        while (await rows.ReadAsync())
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        Assert.NotEmpty(result);
        return result.ToArray();
    }

    private static NpgsqlCommand CatalogCommand(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("laterTables", LaterTables);
        command.Parameters.AddWithValue("guardedTables", LifecycleGuardedTables);
        command.Parameters.AddWithValue("laterFunctions", LaterFunctions);
        return command;
    }

    internal sealed record CatalogEntry(string Section, string Identity, string Details);
}
