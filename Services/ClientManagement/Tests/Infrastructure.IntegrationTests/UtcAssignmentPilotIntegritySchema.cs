using Npgsql;
using Xunit;

namespace Infrastructure.IntegrationTests;

internal static class UtcAssignmentPilotIntegritySchema
{
    internal const string IntervalConstraint = "CK_SocialCases_UtcAssignmentInterval";
    internal const string OverlapConstraint = "EX_SocialCases_UtcAssignmentOverlap";

    private const string UnknownInterval = """
        ("StartAtUtc" IS NULL AND "EndAtUtc" IS NULL
            AND "StartUtcProvenance" IS NULL AND "EndUtcProvenance" IS NULL)
        """;

    private const string CanonicalInterval = """
        ("StartUtcProvenance" = 1 AND pg_catalog.isfinite("StartAtUtc")
            AND "StartDate" = ("StartAtUtc" AT TIME ZONE 'UTC')
            AND (("EndUtcProvenance" = 1 AND pg_catalog.isfinite("EndAtUtc")
                    AND "EndAtUtc" > "StartAtUtc"
                    AND "EndDate" = ("EndAtUtc" AT TIME ZONE 'UTC'))
              OR ("EndUtcProvenance" = 2 AND "EndAtUtc" IS NULL AND "EndDate" IS NULL))) IS TRUE
        """;

    private const string InstallGuard = $$"""
        CREATE POLICY rls_socialcases_owner_history_select ON public."SocialCases"
            FOR SELECT TO zeka_client_owner
            USING ("OrganisationId" = zeka.current_organisation_id());

        ALTER TABLE public."SocialCases"
            ADD CONSTRAINT "{{IntervalConstraint}}" CHECK ({{UnknownInterval}} OR ({{CanonicalInterval}})),
            ADD CONSTRAINT "{{OverlapConstraint}}" EXCLUDE USING gist (
                "OrganisationId" WITH =, "ClientId" WITH =,
                pg_catalog.tstzrange("StartAtUtc", "EndAtUtc", '[)') WITH &&
            ) WHERE ("StartUtcProvenance" = 1) DEFERRABLE INITIALLY DEFERRED;

        CREATE TABLE public."SocialCaseAssignmentAdmissions" (
            "OrganisationId" uuid NOT NULL,
            "ClientId" integer NOT NULL,
            "IsOpen" boolean NOT NULL DEFAULT false,
            PRIMARY KEY ("OrganisationId", "ClientId"),
            FOREIGN KEY ("ClientId", "OrganisationId") REFERENCES public."Clients" ("Id", "OrganisationId")
        );
        ALTER TABLE public."SocialCaseAssignmentAdmissions" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE public."SocialCaseAssignmentAdmissions" FORCE ROW LEVEL SECURITY;
        CREATE POLICY rls_socialcase_assignment_admissions_owner
            ON public."SocialCaseAssignmentAdmissions" FOR ALL TO zeka_client_owner
            USING ("OrganisationId" = zeka.current_organisation_id())
            WITH CHECK ("OrganisationId" = zeka.current_organisation_id());
        REVOKE ALL ON TABLE public."SocialCaseAssignmentAdmissions" FROM PUBLIC, zeka_client_runtime;

        CREATE FUNCTION zeka.guard_socialcase_assignment() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER
            SET search_path = pg_catalog, public, pg_temp
        AS $guard$
        DECLARE
            tenant_id uuid;
            admitted boolean;
        BEGIN
            tenant_id := zeka.current_organisation_id();
            IF TG_OP = 'DELETE' THEN
                RAISE insufficient_privilege USING MESSAGE = 'Assignment change is not admitted.';
            END IF;
            IF NEW."OrganisationId" IS DISTINCT FROM tenant_id THEN
                RAISE insufficient_privilege USING MESSAGE = 'Assignment change is not admitted.';
            END IF;
            IF TG_OP = 'UPDATE' THEN
                IF OLD."OrganisationId" IS DISTINCT FROM tenant_id
                   OR OLD."ClientId" IS DISTINCT FROM NEW."ClientId"
                   OR OLD."SchoolRegistrationId" IS DISTINCT FROM NEW."SchoolRegistrationId"
                   OR OLD."Softdelete" IS DISTINCT FROM NEW."Softdelete" THEN
                    RAISE insufficient_privilege USING MESSAGE = 'Assignment change is not admitted.';
                END IF;

                -- Notes and their modification audit may change under the existing runtime policy.
                IF ROW(OLD."SocialWorkerId", OLD."StartAtUtc", OLD."EndAtUtc",
                       OLD."StartUtcProvenance", OLD."EndUtcProvenance", OLD."StartDate", OLD."EndDate",
                       OLD."ReasonOfClosure", OLD."Created", OLD."CreatedBy")
                   IS NOT DISTINCT FROM
                   ROW(NEW."SocialWorkerId", NEW."StartAtUtc", NEW."EndAtUtc",
                       NEW."StartUtcProvenance", NEW."EndUtcProvenance", NEW."StartDate", NEW."EndDate",
                       NEW."ReasonOfClosure", NEW."Created", NEW."CreatedBy") THEN
                    RETURN NEW;
                END IF;
                IF OLD."StartUtcProvenance" IS NULL THEN
                    RAISE insufficient_privilege USING MESSAGE = 'Assignment change is not admitted.';
                END IF;
            ELSIF NEW."Softdelete" THEN
                RAISE insufficient_privilege USING MESSAGE = 'Assignment change is not admitted.';
            END IF;

            IF NEW."StartAtUtc" IS NULL AND NEW."EndAtUtc" IS NULL
               AND NEW."StartUtcProvenance" IS NULL AND NEW."EndUtcProvenance" IS NULL THEN
                RAISE insufficient_privilege USING MESSAGE = 'Assignment change is not admitted.';
            END IF;
            SELECT a."IsOpen" INTO admitted FROM public."SocialCaseAssignmentAdmissions" AS a
            WHERE a."OrganisationId" = tenant_id AND a."ClientId" = NEW."ClientId"
            FOR SHARE;
            -- The validated CHECK leaves only canonical or wholly unknown history.
            IF admitted IS NOT TRUE OR EXISTS (
                SELECT 1 FROM public."SocialCases" AS s
                WHERE s."OrganisationId" = tenant_id AND s."ClientId" = NEW."ClientId"
                  AND s."StartUtcProvenance" IS NULL
            ) THEN
                RAISE insufficient_privilege USING MESSAGE = 'Assignment change is not admitted.';
            END IF;
            RETURN NEW;
        END;
        $guard$;
        REVOKE ALL ON FUNCTION zeka.guard_socialcase_assignment() FROM PUBLIC, zeka_client_runtime;
        CREATE TRIGGER trg_socialcase_assignment_guard
            BEFORE INSERT OR UPDATE OR DELETE ON public."SocialCases"
            FOR EACH ROW EXECUTE FUNCTION zeka.guard_socialcase_assignment();
        ALTER TABLE public."SocialCases" ENABLE ALWAYS TRIGGER trg_socialcase_assignment_guard;
        """;

    private const string RuntimePrivileges = """
        SELECT pg_catalog.has_table_privilege('zeka_client_runtime', 'public."SocialCases"', 'SELECT')
           AND pg_catalog.has_table_privilege('zeka_client_runtime', 'public."SocialCases"', 'INSERT')
           AND pg_catalog.has_table_privilege('zeka_client_runtime', 'public."SocialCases"', 'UPDATE')
           AND pg_catalog.has_table_privilege('zeka_client_runtime', 'public."SocialCases"', 'DELETE')
           AND NOT pg_catalog.has_table_privilege('zeka_client_runtime', 'public."SocialCases"', 'TRUNCATE, TRIGGER')
           AND NOT pg_catalog.has_schema_privilege('zeka_client_runtime', 'public', 'CREATE')
           AND NOT pg_catalog.has_schema_privilege('zeka_client_runtime', 'zeka', 'CREATE')
           AND NOT pg_catalog.has_database_privilege('zeka_client_runtime', current_database(), 'CREATE')
           AND NOT pg_catalog.has_parameter_privilege('zeka_client_runtime', 'session_replication_role', 'SET')
           AND NOT pg_catalog.pg_has_role('zeka_client_runtime', 'zeka_client_owner', 'MEMBER')
           AND NOT pg_catalog.pg_has_role('zeka_client_runtime', 'zeka_client_owner', 'USAGE')
           AND NOT pg_catalog.pg_has_role('zeka_client_runtime', 'zeka_client_owner', 'SET')
           AND NOT pg_catalog.pg_has_role('zeka_client_runtime', 'zeka_client_migrator', 'MEMBER')
           AND NOT pg_catalog.pg_has_role('zeka_client_owner', 'zeka_client_runtime', 'MEMBER')
           AND NOT EXISTS (
               SELECT 1 FROM pg_catalog.pg_roles
               WHERE rolname IN ('zeka_client_runtime', 'zeka_client_migrator', 'zeka_client_owner')
                 AND (rolsuper OR rolbypassrls OR rolcreaterole OR rolcreatedb)
           );
        """;

    private const string BaselineSecurity = """
        SELECT pg_catalog.jsonb_build_object(
            'relation', (SELECT pg_catalog.jsonb_build_array(relowner, relacl, relrowsecurity, relforcerowsecurity)
                FROM pg_catalog.pg_class WHERE oid = 'public."SocialCases"'::regclass),
            'policies', (SELECT pg_catalog.jsonb_agg(p ORDER BY policyname)
                FROM pg_catalog.pg_policies AS p
                WHERE schemaname = 'public' AND tablename = 'SocialCases'
                  AND policyname <> 'rls_socialcases_owner_history_select'),
            'foreignKeys', (SELECT pg_catalog.jsonb_agg(
                    pg_catalog.jsonb_build_array(conname, convalidated, pg_catalog.pg_get_constraintdef(oid))
                    ORDER BY conname)
                FROM pg_catalog.pg_constraint WHERE conrelid = 'public."SocialCases"'::regclass AND contype = 'f')
        )::text;
        """;

    private const string ExtensionSecurity = """
        WITH extension AS (
            SELECT e.oid FROM pg_catalog.pg_extension AS e
            JOIN pg_catalog.pg_namespace AS n ON n.oid = e.extnamespace
            WHERE e.extname = 'btree_gist' AND n.nspname = 'public'
              AND pg_catalog.pg_get_userbyid(e.extowner) = 'postgres'
        ), components AS (
            SELECT d.classid, d.objid
            FROM pg_catalog.pg_depend AS d JOIN extension AS e ON e.oid = d.refobjid
            WHERE d.refclassid = 'pg_catalog.pg_extension'::regclass AND d.deptype = 'e'
        ), component_owners AS (
            SELECT COALESCE(p.proowner, c.opcowner, f.opfowner, o.oprowner, t.typowner, r.relowner) AS owner_id
            FROM components AS d
            LEFT JOIN pg_catalog.pg_proc AS p ON d.classid = 'pg_catalog.pg_proc'::regclass AND d.objid = p.oid
            LEFT JOIN pg_catalog.pg_opclass AS c ON d.classid = 'pg_catalog.pg_opclass'::regclass AND d.objid = c.oid
            LEFT JOIN pg_catalog.pg_opfamily AS f ON d.classid = 'pg_catalog.pg_opfamily'::regclass AND d.objid = f.oid
            LEFT JOIN pg_catalog.pg_operator AS o ON d.classid = 'pg_catalog.pg_operator'::regclass AND d.objid = o.oid
            LEFT JOIN pg_catalog.pg_type AS t ON d.classid = 'pg_catalog.pg_type'::regclass AND d.objid = t.oid
            LEFT JOIN pg_catalog.pg_class AS r ON d.classid = 'pg_catalog.pg_class'::regclass AND d.objid = r.oid
        )
        SELECT EXISTS (SELECT 1 FROM extension) AND EXISTS (SELECT 1 FROM component_owners)
           AND NOT EXISTS (SELECT 1 FROM component_owners
                           WHERE pg_catalog.pg_get_userbyid(owner_id) IS DISTINCT FROM 'postgres');
        """;

    private const string GuardSecurity = $$"""
        SELECT EXISTS (
            SELECT 1 FROM pg_catalog.pg_class
            WHERE oid = 'public."SocialCaseAssignmentAdmissions"'::regclass
              AND pg_catalog.pg_get_userbyid(relowner) = 'zeka_client_owner'
              AND relrowsecurity AND relforcerowsecurity AND pg_catalog.row_security_active(oid)
        ) AND EXISTS (
            SELECT 1 FROM pg_catalog.pg_proc
            WHERE oid = 'zeka.guard_socialcase_assignment()'::regprocedure
              AND pg_catalog.pg_get_userbyid(proowner) = 'zeka_client_owner' AND prosecdef
              AND proconfig = ARRAY['search_path=pg_catalog, public, pg_temp']
        ) AND EXISTS (
            SELECT 1 FROM pg_catalog.pg_trigger
            WHERE tgrelid = 'public."SocialCases"'::regclass AND tgname = 'trg_socialcase_assignment_guard'
              AND tgfoid = 'zeka.guard_socialcase_assignment()'::regprocedure AND tgenabled = 'A'
        ) AND EXISTS (
            SELECT 1 FROM pg_catalog.pg_constraint
            WHERE conrelid = 'public."SocialCases"'::regclass AND conname = '{{IntervalConstraint}}'
              AND contype = 'c' AND convalidated AND NOT condeferrable
        ) AND EXISTS (
            SELECT 1 FROM pg_catalog.pg_constraint
            WHERE conrelid = 'public."SocialCases"'::regclass AND conname = '{{OverlapConstraint}}'
              AND contype = 'x' AND convalidated AND condeferrable AND condeferred
        )
        AND NOT pg_catalog.has_table_privilege('zeka_client_runtime', 'public."SocialCaseAssignmentAdmissions"',
            'SELECT, INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER, MAINTAIN')
        AND NOT pg_catalog.has_function_privilege('zeka_client_runtime', 'zeka.guard_socialcase_assignment()', 'EXECUTE');
        """;

    internal static async Task InstallAsync(UtcAssignmentPilotDatabase database)
    {
        await using (var installer = new NpgsqlConnection(database.AdministratorConnectionString))
        {
            await installer.OpenAsync();
            await VerifyIdentityAsync(installer, null, "postgres", "postgres");
            Assert.True(await ScalarAsync<bool>(installer, null, RuntimePrivileges));
            await using var tx = await installer.BeginTransactionAsync();
            await UtcAssignmentPilotDatabase.ExecuteAsync(installer, tx, "CREATE EXTENSION btree_gist WITH SCHEMA public");
            Assert.True(await ScalarAsync<bool>(installer, tx, ExtensionSecurity));
            await tx.CommitAsync();
        }

        await using var connection = new NpgsqlConnection(database.MigratorConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await UtcAssignmentPilotDatabase.ExecuteAsync(connection, transaction, "SET LOCAL ROLE zeka_client_owner");
        await VerifyIdentityAsync(connection, transaction, "zeka_client_owner", "zeka_client_migrator");
        var before = await ScalarAsync<string>(connection, transaction, BaselineSecurity);

        await UtcAssignmentPilotDatabase.ExecuteAsync(connection, transaction, InstallGuard);
        Assert.True(await ScalarAsync<bool>(connection, transaction, GuardSecurity));
        Assert.True(await ScalarAsync<bool>(connection, transaction, RuntimePrivileges));
        Assert.Equal(before, await ScalarAsync<string>(connection, transaction, BaselineSecurity));
        await transaction.CommitAsync();
    }

    internal static async Task<bool> SetAdmissionAsync(UtcAssignmentPilotDatabase database,
        Guid organisationId, int clientId, bool isOpen)
    {
        await using var connection = new NpgsqlConnection(database.MigratorConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await UtcAssignmentPilotDatabase.ExecuteAsync(connection, transaction, "SET LOCAL ROLE zeka_client_owner");
        var changed = await SetAdmissionAsync(connection, transaction, organisationId, clientId, isOpen);
        await transaction.CommitAsync();
        return changed;
    }

    internal static async Task<bool> SetAdmissionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid organisationId, int clientId, bool isOpen)
    {
        await VerifyIdentityAsync(connection, transaction, "zeka_client_owner", "zeka_client_migrator");
        await using (var tenant = new NpgsqlCommand(
            "SELECT pg_catalog.set_config('zeka.organisation_id', @tenant, true)", connection, transaction))
        {
            tenant.Parameters.AddWithValue("tenant", organisationId.ToString("D"));
            await tenant.ExecuteNonQueryAsync();
        }

        // Lock the default-closed row before checking history. Only this owner transaction can change its state.
        await using (var prepare = CohortCommand(connection, transaction, organisationId, clientId, """
            INSERT INTO public."SocialCaseAssignmentAdmissions" ("OrganisationId", "ClientId")
            VALUES (@organisation, @client)
            ON CONFLICT ("OrganisationId", "ClientId") DO NOTHING;
            """))
        {
            await prepare.ExecuteNonQueryAsync();
        }
        await using (var lockAdmission = CohortCommand(connection, transaction, organisationId, clientId, """
            SELECT true FROM public."SocialCaseAssignmentAdmissions"
            WHERE "OrganisationId" = @organisation AND "ClientId" = @client FOR UPDATE;
            """))
        {
            Assert.True(Assert.IsType<bool>(await lockAdmission.ExecuteScalarAsync()));
        }

        if (isOpen)
        {
            // The installed exclusion validates overlap. Check every row here, including hidden and unverified history.
            await using var history = CohortCommand(connection, transaction, organisationId, clientId, $$"""
                SELECT NOT EXISTS (
                    SELECT 1 FROM public."SocialCases" WHERE "OrganisationId" = @organisation AND "ClientId" = @client
                      AND NOT ({{CanonicalInterval}})
                );
                """);
            if (!Assert.IsType<bool>(await history.ExecuteScalarAsync()))
                return false;
        }

        await using var change = CohortCommand(connection, transaction, organisationId, clientId, """
            UPDATE public."SocialCaseAssignmentAdmissions" SET "IsOpen" = @open
            WHERE "OrganisationId" = @organisation AND "ClientId" = @client;
            """);
        change.Parameters.AddWithValue("open", isOpen);
        Assert.Equal(1, await change.ExecuteNonQueryAsync());
        return true;
    }

    private static NpgsqlCommand CohortCommand(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid organisationId, int clientId, string sql)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("organisation", organisationId);
        command.Parameters.AddWithValue("client", clientId);
        return command;
    }

    private static async Task VerifyIdentityAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string expectedRole, string expectedLogin)
    {
        await using var command = new NpgsqlCommand("""
            SELECT current_user::text, session_user::text, current_database(),
                   current_setting('server_version_num')::integer / 10000;
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(expectedRole, reader.GetString(0));
        Assert.Equal(expectedLogin, reader.GetString(1));
        Assert.Equal(connection.Database, reader.GetString(2));
        Assert.StartsWith("zeka_utc_pilot_", reader.GetString(2), StringComparison.Ordinal);
        Assert.Equal(17, reader.GetInt32(3));
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return Assert.IsType<T>(await command.ExecuteScalarAsync());
    }
}
