using Microsoft.Extensions.Configuration;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed class MyClientsSyntheticScope(bool isConfigured, string? database, string? databaseIdentity,
    IReadOnlyDictionary<Guid, MyClientsCohort> cohorts)
{
    private const string SectionName = "MyClientsSyntheticScope";
    public const int MaxRowsPerFixtureTable = 500;

    public bool IsConfigured { get; } = isConfigured;
    public string? Database { get; } = database;
    public string? DatabaseIdentity { get; } = databaseIdentity;

    public MyClientsCohort? Cohort(Guid organisationId) => cohorts.GetValueOrDefault(organisationId);

    public static MyClientsSyntheticScope Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var unavailable = new MyClientsSyntheticScope(section.Exists(), null, null, new Dictionary<Guid, MyClientsCohort>());
        var database = section["Database"];
        var initializationId = section["InitializationId"];
        var initializationSource = section["InitializationSource"];
        if (string.IsNullOrWhiteSpace(database)
            || !Guid.TryParseExact(initializationId, "D", out var id) || id == Guid.Empty
            || !string.Equals(initializationId, id.ToString("D"), StringComparison.Ordinal)
            || !IsLowerHex(initializationSource, 40))
            return unavailable;

        // Bind to the database identity already set by the local-stack installer.
        var databaseIdentity = $"zeka-m1-database/v1:{initializationId}:client:{initializationSource}";

        var cohorts = new Dictionary<Guid, MyClientsCohort>();
        foreach (var item in section.GetSection("Organisations").GetChildren())
        {
            var fingerprint = item["Fingerprint"];
            if (!Guid.TryParseExact(item["OrganisationId"], "D", out var organisation) || organisation == Guid.Empty
                || fingerprint is null || !IsLowerHex(fingerprint, 64)
                || !TryReadNonWorkerOwner(item.GetSection("NonWorkerOwner"), out var nonWorker)
                || !cohorts.TryAdd(organisation, new MyClientsCohort(fingerprint, nonWorker)))
                return unavailable;
        }

        return cohorts.Count == 0
            ? unavailable
            : new MyClientsSyntheticScope(true, database, databaseIdentity, cohorts);
    }

    private static bool TryReadNonWorkerOwner(IConfigurationSection section, out MyClientsNonWorkerOwner? owner)
    {
        owner = null;
        if (!section.Exists()) return true;
        if (section.Value is not null || section.GetChildren().Count() != 2
            || !TryReadCanonicalId(section["SubjectId"], out var subject)
            || !TryReadCanonicalId(section["MembershipId"], out var membership))
            return false;
        owner = new MyClientsNonWorkerOwner(subject, membership);
        return true;
    }

    private static bool TryReadCanonicalId(string? text, out Guid id) =>
        Guid.TryParseExact(text, "D", out id) && id != Guid.Empty
            && string.Equals(text, id.ToString("D"), StringComparison.Ordinal);

    private static bool IsLowerHex(string? value, int length) => value?.Length == length
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal sealed record MyClientsCohort(string Fingerprint, MyClientsNonWorkerOwner? NonWorkerOwner);
internal sealed record MyClientsNonWorkerOwner(Guid SubjectId, Guid MembershipId);
