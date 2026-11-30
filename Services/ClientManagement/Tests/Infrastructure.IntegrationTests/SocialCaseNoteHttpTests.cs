using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using ClientManagement.Application.Common.Authorization;
using Microsoft.AspNetCore.TestHost;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed partial class DossierLookupHttpTests
{
    private const string SupportNotePath = "/api/supports";
    private const string StoredSupportNote = "Original synthetic support note";
    private const string SubmittedSupportNote = "Edited synthetic support note";
    private const string TimelineRefusal = "SOCIAL_CASE_TIMELINE_MUTATION_UNAVAILABLE";

    // The shared host substitutes authentication and current access, while the Client
    // route, MediatR policies, tenant runtime role, and PostgreSQL writes remain real.
    [Theory]
    [Trait("Slice", "SocialCaseNoteHttp")]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task SocialCaseNote_WithSubstitutedAuth_PersistsOnlyNoteWithExactBoundsAndInvalidLegacyNiss(
        bool assignedOnly, bool bounded, bool manageAssignments)
    {
        var access = NoteAccess(assignedOnly);
        if (manageAssignments)
            access.Permissions = ["Clients.EditAll", "Clients.ManageAssignments"];
        var before = await SeedSupportNoteAsync(access.Organisation, access.Membership, bounded);
        Assert.Equal(DateTimeKind.Unspecified, before.Start.Kind);
        Assert.Equal(0L, before.Start.Ticks % 10);
        Assert.NotEqual(0L, before.Start.Ticks % TimeSpan.TicksPerMillisecond);
        Assert.Equal(bounded, before.End.HasValue);

        await using var app = await Host(access);
        using var http = Client(app, access.Organisation);
        using var response = await PostSupportNoteAsync(http, JsonSerializer.Serialize(SupportNoteFields(before)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(before.Id, body.RootElement.GetInt32());
        Assert.Equal(before with { Note = SubmittedSupportNote }, await ReadSupportNoteAsync(access.Organisation, before.Id));
    }

    [Fact]
    [Trait("Slice", "SocialCaseNoteHttp")]
    public async Task SocialCaseNote_WithSubstitutedAuth_RejectsEveryOmittedFieldAndMalformedOrDuplicateEcho()
    {
        var access = NoteAccess(assignedOnly: false);
        var before = await SeedSupportNoteAsync(access.Organisation, access.Membership);
        await using var app = await Host(access);
        using var http = Client(app, access.Organisation);

        foreach (var field in SupportNoteFields(before).Keys)
        {
            var omitted = SupportNoteFields(before);
            omitted.Remove(field);
            await AssertBadNoteEchoAsync(http, JsonSerializer.Serialize(omitted));
        }

        var start = SupportWallTimestamp(before.Start);
        (string Field, object? Value)[] wrongValues =
        [
            ("supportId", 0), ("clientId", null), ("socialWorkerId", "7"),
            ("startDate", null), ("startDate", "2031-02-29T08:09:00"),
            ("startDate", start + "Z"), ("startDate", start + "+01:00"), ("startDate", start + "0"),
            ("endDate", false), ("endDate", start + "Z"), ("endDate", start + "0"),
            ("note", false), ("note", new string('x', 256))
        ];
        foreach (var (field, value) in wrongValues)
        {
            var malformed = SupportNoteFields(before);
            malformed[field] = value;
            await AssertBadNoteEchoAsync(http, JsonSerializer.Serialize(malformed));
        }

        var nulNote = SupportNoteFields(before);
        nulNote["note"] = "invalid\0note";
        await AssertBadNoteEchoAsync(http, JsonSerializer.Serialize(nulNote));

        var invalidUnicode = SupportNoteFields(before);
        invalidUnicode["note"] = "unicode-marker";
        await AssertBadNoteEchoAsync(http,
            JsonSerializer.Serialize(invalidUnicode).Replace("unicode-marker", @"\uD800", StringComparison.Ordinal));

        var complete = JsonSerializer.Serialize(SupportNoteFields(before));
        await AssertBadNoteEchoAsync(http, complete[..^1] + ",\"endDate\":null}");
        await AssertBadNoteEchoAsync(http, complete[..^1] + ",\"ENDDATE\":null}");
        await AssertBadNoteEchoAsync(http, complete[..^1] + ",\"unexpected\":true}");
        await AssertBadNoteEchoAsync(http, complete[..^1]);
        await AssertBadNoteEchoAsync(http, "[]");
        Assert.Equal(0, access.Calls);
        Assert.Equal(before, await ReadSupportNoteAsync(access.Organisation, before.Id));
    }

    [Fact]
    [Trait("Slice", "SocialCaseNoteHttp")]
    public async Task SocialCaseNote_WithSubstitutedAuth_ConcealsEchoValuesInTheFixedTimelineMismatchResponse()
    {
        var access = NoteAccess(assignedOnly: true);
        var before = await SeedSupportNoteAsync(access.Organisation, access.Membership);
        await using var app = await Host(access);
        using var http = Client(app, access.Organisation);

        (string Field, object Value)[] changed =
        [
            ("clientId", before.ClientId + 1),
            ("socialWorkerId", before.WorkerId + 1),
            ("startDate", SupportWallTimestamp(before.Start.AddTicks(10))),
            ("endDate", SupportWallTimestamp(before.Start.AddHours(1)))
        ];
        foreach (var (field, value) in changed)
        {
            var echo = SupportNoteFields(before);
            echo[field] = value;
            using var response = await PostSupportNoteAsync(http, JsonSerializer.Serialize(echo));
            await AssertTimelineRefusalAsync(response);
        }

        Assert.Equal(before, await ReadSupportNoteAsync(access.Organisation, before.Id));
    }

    [Fact]
    [Trait("Slice", "SocialCaseNoteHttp")]
    public async Task SocialCaseNote_WithSubstitutedAuth_GivesTheSame404ForUnknownHiddenAndForeignCases()
    {
        var access = NoteAccess(assignedOnly: true);
        var otherTenant = Guid.NewGuid();
        var hiddenAssignment = await SeedSupportNoteAsync(access.Organisation, Guid.NewGuid());
        var deleted = await SeedSupportNoteAsync(access.Organisation, access.Membership, deleted: true);
        var foreign = await SeedSupportNoteAsync(otherTenant, Guid.NewGuid());
        await using var app = await Host(access);
        using var http = Client(app, access.Organisation);

        var missing = await AssertSupportNoteNotFoundAsync(http, hiddenAssignment with { Id = int.MaxValue });
        Assert.Equal(missing, await AssertSupportNoteNotFoundAsync(http, hiddenAssignment));
        Assert.Equal(missing, await AssertSupportNoteNotFoundAsync(http, deleted));
        Assert.Equal(missing, await AssertSupportNoteNotFoundAsync(http, foreign));

        Assert.Equal(hiddenAssignment, await ReadSupportNoteAsync(access.Organisation, hiddenAssignment.Id));
        Assert.Equal(deleted, await ReadSupportNoteAsync(access.Organisation, deleted.Id));
        Assert.Equal(foreign, await ReadSupportNoteAsync(otherTenant, foreign.Id));
    }

    [Fact]
    [Trait("Slice", "SocialCaseNoteHttp")]
    public async Task SocialCaseNote_WithSubstitutedAuth_DoesNotReuseAFormerGrantAfterRevocationOrUnavailability()
    {
        var access = NoteAccess(assignedOnly: true);
        var before = await SeedSupportNoteAsync(access.Organisation, access.Membership);
        await using var app = await Host(access);
        using var http = Client(app, access.Organisation);
        var json = JsonSerializer.Serialize(SupportNoteFields(before));

        using var anonymous = app.GetTestClient();
        using var challenge = await PostSupportNoteAsync(anonymous, json);
        Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
        Assert.Equal(0, access.Calls);

        using var accepted = await PostSupportNoteAsync(http, json);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var nextNote = SupportNoteFields(before);
        nextNote["note"] = "Different synthetic note after removal of access";
        json = JsonSerializer.Serialize(nextNote);

        access.Permissions = [];
        using var forbidden = await PostSupportNoteAsync(http, json);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Empty(await forbidden.Content.ReadAsStringAsync());

        access.Outcome = TenantAccessOutcome.Unavailable;
        using var unavailable = await PostSupportNoteAsync(http, json);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.Empty(await unavailable.Content.ReadAsStringAsync());
        Assert.Equal(3, access.Calls);
        Assert.Equal(before with { Note = SubmittedSupportNote }, await ReadSupportNoteAsync(access.Organisation, before.Id));
    }

    [Theory]
    [Trait("Slice", "SocialCaseNoteHttp")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task SocialCaseNote_WithSubstitutedAuth_FencesCreateCloseAndRepeatedDelete(
        bool assignedOnly, bool manageAssignments)
    {
        var access = NoteAccess(assignedOnly);
        if (!assignedOnly)
            access.Permissions = manageAssignments
                ? ["Clients.EditAll", "Clients.Delete", "Clients.ManageAssignments"]
                : ["Clients.EditAll", "Clients.Delete"];
        var before = await SeedSupportNoteAsync(access.Organisation, access.Membership);
        await using var app = await Host(access);
        using var http = Client(app, access.Organisation);

        var create = SupportNoteFields(before);
        create["supportId"] = null;
        using var creation = await PostSupportNoteAsync(http, JsonSerializer.Serialize(create));
        await AssertTimelineRefusalAsync(creation);

        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var closing = await http.PutAsync(SupportNotePath + "/close", content);
        await AssertTimelineRefusalAsync(closing);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var deletion = await http.DeleteAsync($"{SupportNotePath}/{before.Id}");
            if (assignedOnly)
            {
                Assert.Equal(HttpStatusCode.Forbidden, deletion.StatusCode);
                Assert.Empty(await deletion.Content.ReadAsStringAsync());
            }
            else
            {
                await AssertTimelineRefusalAsync(deletion);
            }
        }

        Assert.Equal(4, access.Calls);
        Assert.Equal(before, await ReadSupportNoteAsync(access.Organisation, before.Id));
    }

    private static Access NoteAccess(bool assignedOnly) => new(assignedOnly)
    {
        Permissions = [assignedOnly ? "Clients.EditAssigned" : "Clients.EditAll"]
    };

    private static string SupportWallTimestamp(DateTime value) =>
        value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> SupportNoteFields(SupportNoteSnapshot support) => new()
    {
        ["supportId"] = support.Id,
        ["clientId"] = support.ClientId,
        ["socialWorkerId"] = support.WorkerId,
        ["startDate"] = SupportWallTimestamp(support.Start),
        ["endDate"] = support.End is { } end ? SupportWallTimestamp(end) : null,
        ["note"] = SubmittedSupportNote
    };

    private static async Task<HttpResponseMessage> PostSupportNoteAsync(HttpClient client, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.PostAsync(SupportNotePath, content);
    }

    private static async Task AssertBadNoteEchoAsync(HttpClient client, string body)
    {
        using var response = await PostSupportNoteAsync(client, body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(SubmittedSupportNote, problem);
        using var json = JsonDocument.Parse(problem);
        Assert.Equal("The support note request is invalid.", json.RootElement.GetProperty("title").GetString());
        Assert.False(json.RootElement.TryGetProperty("errors", out _));
    }

    private static async Task AssertTimelineRefusalAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(StoredSupportNote, problem);
        Assert.DoesNotContain(SubmittedSupportNote, problem);
        using var json = JsonDocument.Parse(problem);
        Assert.Equal(TimelineRefusal, json.RootElement.GetProperty("reason").GetString());
        Assert.All(json.RootElement.EnumerateObject(), field =>
            Assert.Contains(field.Name, new[] { "type", "title", "status", "reason", "traceId" }));
    }

    private static async Task<string> AssertSupportNoteNotFoundAsync(HttpClient client, SupportNoteSnapshot support)
    {
        using var response = await PostSupportNoteAsync(client, JsonSerializer.Serialize(SupportNoteFields(support)));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(StoredSupportNote, problem);
        Assert.DoesNotContain(SubmittedSupportNote, problem);
        using var json = JsonDocument.Parse(problem);
        Assert.Equal("The specified support was not found.", json.RootElement.GetProperty("detail").GetString());
        return JsonSerializer.Serialize(json.RootElement.EnumerateObject().Where(field => field.Name != "traceId")
            .OrderBy(field => field.Name).ToDictionary(field => field.Name, field => field.Value.Clone()));
    }

    private async Task<SupportNoteSnapshot> SeedSupportNoteAsync(Guid organisation, Guid membership,
        bool bounded = false, bool deleted = false)
    {
        var clientId = await Seed(organisation, membership);
        var start = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(-3).AddHours(8).AddTicks(1_234_560),
            DateTimeKind.Unspecified);
        DateTime? end = bounded ? start.AddDays(5).AddTicks(7_654_320) : null;
        var id = await UseMyClientsSeedAsync(organisation, async (connection, transaction) =>
        {
            await using var client = new NpgsqlCommand("""
                UPDATE public."Clients" SET "Ssn" = @invalidNiss
                WHERE "OrganisationId" = @organisation AND "Id" = @client;
                """, connection, transaction);
            client.Parameters.AddWithValue("invalidNiss", "X" + clientId.ToString("D10", CultureInfo.InvariantCulture));
            client.Parameters.AddWithValue("organisation", organisation);
            client.Parameters.AddWithValue("client", clientId);
            Assert.Equal(1, await client.ExecuteNonQueryAsync());

            await using var support = new NpgsqlCommand("""
                UPDATE public."SocialCases"
                SET "StartDate" = @start, "EndDate" = @end, "Note" = @note, "Softdelete" = @deleted
                WHERE "OrganisationId" = @organisation AND "ClientId" = @client
                RETURNING "SchoolRegistrationId";
                """, connection, transaction);
            support.Parameters.AddWithValue("start", NpgsqlDbType.Timestamp, start);
            support.Parameters.AddWithValue("end", NpgsqlDbType.Timestamp, (object?)end ?? DBNull.Value);
            support.Parameters.AddWithValue("note", StoredSupportNote);
            support.Parameters.AddWithValue("deleted", deleted);
            support.Parameters.AddWithValue("organisation", organisation);
            support.Parameters.AddWithValue("client", clientId);
            return Assert.IsType<int>(await support.ExecuteScalarAsync());
        });
        return await ReadSupportNoteAsync(organisation, id);
    }

    private Task<SupportNoteSnapshot> ReadSupportNoteAsync(Guid organisation, int id) =>
        UseMyClientsSeedAsync(organisation, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand("""
                SELECT "SchoolRegistrationId", "ClientId", "SocialWorkerId", "StartDate", "EndDate", "Note", "Softdelete"
                FROM public."SocialCases" WHERE "OrganisationId" = @organisation AND "SchoolRegistrationId" = @case;
                """, connection, transaction);
            command.Parameters.AddWithValue("organisation", organisation);
            command.Parameters.AddWithValue("case", id);
            await using var rows = await command.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            var result = new SupportNoteSnapshot(rows.GetInt32(0), rows.GetInt32(1), rows.GetInt32(2),
                rows.GetDateTime(3), rows.IsDBNull(4) ? null : rows.GetDateTime(4),
                rows.IsDBNull(5) ? null : rows.GetString(5), rows.GetBoolean(6));
            Assert.False(await rows.ReadAsync());
            return result;
        });

    private sealed record SupportNoteSnapshot(int Id, int ClientId, int WorkerId, DateTime Start,
        DateTime? End, string? Note, bool Deleted);
}
