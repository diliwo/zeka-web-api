using System.Security.Cryptography;
using System.Text.Json;
using ClientManagement.Application.Common.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed class BeneficiaryCreationSyntheticScope
{
    private readonly string? identity;
    private readonly Dictionary<int, byte[]> receiptKeys = [];
    public int ActiveKeyVersion { get; }
    private readonly HashSet<Guid> organisations = [];
    public bool IsConfigured { get; }

    public BeneficiaryCreationSyntheticScope(IConfiguration configuration)
    {
        var section = configuration.GetSection("BeneficiaryCreationSyntheticScope");
        IsConfigured = section.Exists();
        var source = section["InitializationSource"];
        if (section["Profile"] != "beneficiary-creation/v1"
            || !Guid.TryParseExact(section["InitializationId"], "D", out var id) || id == Guid.Empty
            || source is not { Length: 40 } || !source.All(IsLowerHex))
            return;

        foreach (var item in section.GetSection("Organisations").GetChildren())
        {
            if (!Guid.TryParseExact(item.Value, "D", out var organisation)
                || organisation == Guid.Empty || !organisations.Add(organisation))
                return;
        }

        var configuredKeys = section.GetSection("ReceiptHmacKeys").GetChildren().Take(5).ToArray();
        if (organisations.Count is < 1 or > 3 || configuredKeys.Length is < 1 or > 4
            || !TryReadVersion(section["ActiveReceiptKeyVersion"], out var activeVersion))
            return;

        foreach (var item in configuredKeys)
        {
            var bytes = new byte[32];
            if (!TryReadVersion(item.Key, out var version) || receiptKeys.ContainsKey(version)
                || !Convert.TryFromBase64String(item.Value ?? string.Empty, bytes, out var length)
                || length != bytes.Length || bytes.All(value => value == 0))
            {
                CryptographicOperations.ZeroMemory(bytes);
                foreach (var key in receiptKeys.Values) CryptographicOperations.ZeroMemory(key);
                receiptKeys.Clear();
                return;
            }
            receiptKeys.Add(version, bytes);
        }
        if (!receiptKeys.ContainsKey(activeVersion))
        {
            foreach (var key in receiptKeys.Values) CryptographicOperations.ZeroMemory(key);
            receiptKeys.Clear();
            return;
        }

        identity = $"zeka-m1-database/v1:{id:D}:client:{source}";
        ActiveKeyVersion = activeVersion;
    }

    public byte[] Sign<T>(int version, T value)
    {
        if (identity is null || !receiptKeys.TryGetValue(version, out var receiptKey)) throw Unavailable();
        var input = JsonSerializer.SerializeToUtf8Bytes(value);
        try { return HMACSHA256.HashData(receiptKey, input); }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    public async Task DemandAsync(ApplicationDbContext database, TenantTransactionAttemptState attempt,
        MyClientsSyntheticScope oldScope, Guid organisation, CancellationToken cancellationToken)
    {
        var connection = database.Database.GetDbConnection();
        var transaction = database.Database.CurrentTransaction?.GetDbTransaction();
        if (identity is null || transaction is null || !attempt.IsActive || attempt.OrganisationId != organisation
            || !organisations.Contains(organisation) || oldScope.IsConfigured
            || connection.Database != "zeka_m1_client")
            throw Unavailable();

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT pg_catalog.shobj_description(d.oid, 'pg_database') = @identity
                AND current_user = 'zeka_client_runtime' AND session_user = current_user
                AND pg_catalog.current_setting('server_version_num')::integer / 10000 = 17
                AND (SELECT count(*) FROM pg_catalog.pg_class AS c
                    JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
                    WHERE n.nspname = 'public'
                      AND c.relname IN ('Clients','SocialCases','SocialWorkers','IdempotencyReceipts')
                      AND c.relkind = 'r' AND c.relrowsecurity AND c.relforcerowsecurity
                      AND pg_catalog.pg_get_userbyid(c.relowner) = 'zeka_client_owner') = 4
                AND (SELECT count(*) FROM pg_catalog.pg_policies
                    WHERE schemaname = 'public'
                      AND tablename IN ('Clients','SocialCases','SocialWorkers','IdempotencyReceipts')
                      AND permissive = 'PERMISSIVE' AND cmd = 'ALL'
                      AND 'zeka_client_runtime' = ANY(roles)
                      AND qual = '("OrganisationId" = zeka.current_organisation_id())'
                      AND with_check = qual) = 4
                AND NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_policies
                    WHERE schemaname = 'public'
                      AND tablename IN ('Clients','SocialCases','SocialWorkers','IdempotencyReceipts')
                      AND ('public' = ANY(roles) OR ('zeka_client_runtime' = ANY(roles)
                           AND (qual IS DISTINCT FROM '("OrganisationId" = zeka.current_organisation_id())'
                                OR with_check IS DISTINCT FROM qual))))
                AND EXISTS (
                    SELECT 1 FROM pg_catalog.pg_index AS i
                    JOIN pg_catalog.pg_class AS c ON c.oid = i.indexrelid
                    WHERE i.indrelid = 'public."Clients"'::regclass
                      AND c.relname = 'IX_Clients_OrganisationId_ReferenceNumber'
                      AND i.indisunique AND i.indisvalid AND NOT i.indnullsnotdistinct)
                AND NOT EXISTS (
                    SELECT 1 FROM (VALUES
                        ('Clients', 'CreatorMembershipId', 'uuid', false),
                        ('Clients', 'CreatorSubjectId', 'uuid', false),
                        ('Clients', 'CreatedAtUtc', 'timestamp with time zone', false),
                        ('Clients', 'Ssn', 'text', false),
                        ('Clients', 'ReferenceNumber', 'text', false),
                        ('Clients', 'BirthDate', 'date', false),
                        ('Clients', 'GenderIdentity', 'character varying(100)', false),
                        ('Clients', 'Pronouns', 'character varying(100)', false),
                        ('Clients', 'Address_Box', 'character varying(30)', false),
                        ('Clients', 'EmailAddresses', 'text[]', false),
                        ('Clients', 'PhoneNumbers', 'text[]', false),
                        ('SocialCases', 'StartedAtUtc', 'timestamp with time zone', false)
                    ) AS expected(relation, name, type, required)
                    WHERE NOT EXISTS (
                        SELECT 1 FROM pg_catalog.pg_attribute AS a
                        JOIN pg_catalog.pg_class AS c ON c.oid = a.attrelid
                        JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
                        WHERE n.nspname = 'public' AND c.relname = expected.relation
                            AND a.attname = expected.name AND NOT a.attisdropped AND a.attnum > 0
                            AND pg_catalog.format_type(a.atttypid, a.atttypmod) = expected.type
                            AND a.attnotnull = expected.required AND NOT a.atthasdef))
            FROM pg_catalog.pg_database AS d
            WHERE d.datname = pg_catalog.current_database() AND pg_catalog.pg_get_userbyid(d.datdba) = 'postgres'
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "identity";
        parameter.Value = identity;
        command.Parameters.Add(parameter);
        if (!attempt.Allows(command) || await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw Unavailable();
    }

    internal static bool TryReadVersion(string? text, out int version) =>
        int.TryParse(text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out version)
        && version > 0 && text == version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsLowerHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';
    internal static TenantAccessException Unavailable() => new(AccessFailure.Unavailable);
}
