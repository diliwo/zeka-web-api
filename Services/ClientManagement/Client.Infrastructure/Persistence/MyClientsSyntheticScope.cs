using Microsoft.Extensions.Configuration;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed class MyClientsSyntheticScope(bool isConfigured, string? database, string? databaseIdentity,
    IReadOnlyDictionary<Guid, string> fingerprints)
{
    private const string SectionName = "MyClientsSyntheticScope";
    public const int MaxRowsPerFixtureTable = 500;

    public bool IsConfigured { get; } = isConfigured;
    public string? Database { get; } = database;
    public string? DatabaseIdentity { get; } = databaseIdentity;

    public string? Fingerprint(Guid organisationId) => fingerprints.GetValueOrDefault(organisationId);

    public static MyClientsSyntheticScope Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var unavailable = new MyClientsSyntheticScope(section.Exists(), null, null, new Dictionary<Guid, string>());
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

        var fingerprints = new Dictionary<Guid, string>();
        foreach (var item in section.GetSection("Organisations").GetChildren())
        {
            var fingerprint = item["Fingerprint"];
            if (!Guid.TryParseExact(item["OrganisationId"], "D", out var organisation) || organisation == Guid.Empty
                || fingerprint is null || !IsLowerHex(fingerprint, 64) || !fingerprints.TryAdd(organisation, fingerprint))
                return unavailable;
        }

        return fingerprints.Count == 0
            ? unavailable
            : new MyClientsSyntheticScope(true, database, databaseIdentity, fingerprints);
    }

    private static bool IsLowerHex(string? value, int length) => value?.Length == length
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
