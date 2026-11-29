using Microsoft.Extensions.Configuration;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed class MyClientsSyntheticScope(bool isConfigured, string? database, Guid fixtureId,
    IReadOnlyDictionary<Guid, string> fingerprints)
{
    private const string SectionName = "MyClientsSyntheticScope";
    public const int MaxRowsPerFixtureTable = 500;

    public bool IsConfigured { get; } = isConfigured;
    public string? Database { get; } = database;
    public Guid FixtureId { get; } = fixtureId;

    public string? Fingerprint(Guid organisationId) => fingerprints.GetValueOrDefault(organisationId);

    public static MyClientsSyntheticScope Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var unavailable = new MyClientsSyntheticScope(section.Exists(), null, Guid.Empty,
            new Dictionary<Guid, string>());
        var database = section["Database"];
        if (string.IsNullOrWhiteSpace(database)
            || !Guid.TryParseExact(section["FixtureId"], "D", out var fixture) || fixture == Guid.Empty)
            return unavailable;

        var fingerprints = new Dictionary<Guid, string>();
        foreach (var item in section.GetSection("Organisations").GetChildren())
        {
            var fingerprint = item["Fingerprint"];
            if (!Guid.TryParseExact(item["OrganisationId"], "D", out var organisation) || organisation == Guid.Empty
                || fingerprint is null || !IsFingerprint(fingerprint) || !fingerprints.TryAdd(organisation, fingerprint))
                return unavailable;
        }

        return fingerprints.Count == 0
            ? unavailable
            : new MyClientsSyntheticScope(true, database, fixture, fingerprints);
    }

    private static bool IsFingerprint(string value) => value.Length == 64
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
