using System.Globalization;
using System.Text.Json;
using ClientManagement.Application.Supports.Commands.UpsertSupport;

namespace ClientManagement.API.Controllers;

internal static class SupportNoteRequest
{
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss";
    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        "supportId", "clientId", "socialWorkerId", "startDate", "endDate", "note"
    };

    public static async Task<UpsertSupportCommand?> ReadAsync(Stream body, CancellationToken cancellationToken)
    {
        try
        {
            using var json = await JsonDocument.ParseAsync(body, new JsonDocumentOptions { MaxDepth = 4 },
                cancellationToken);
            return ReadCommand(json.RootElement);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static UpsertSupportCommand? ReadCommand(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.EnumerateObject())
        {
            if (!Fields.Contains(property.Name) || !values.TryAdd(property.Name, property.Value))
                return null;
        }

        if (!values.TryGetValue("supportId", out var supportId))
            return null;
        if (supportId.ValueKind == JsonValueKind.Null)
            return new UpsertSupportCommand();

        if (values.Count != Fields.Count
            || !TryReadId(supportId, out var support)
            || !TryReadId(values["clientId"], out var client)
            || !TryReadId(values["socialWorkerId"], out var worker)
            || !TryReadTimestamp(values["startDate"], out var start)
            || !TryReadEndDate(values["endDate"], out var end)
            || !TryReadNote(values["note"], out var note))
            return null;

        return new UpsertSupportCommand
        {
            SupportId = support, ClientId = client, SocialWorkerId = worker,
            StartDate = start, EndDate = end, Note = note
        };
    }

    private static bool TryReadId(JsonElement field, out int value)
    {
        value = 0;
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out value) && value > 0;
    }

    private static bool TryReadEndDate(JsonElement field, out DateTime? date)
    {
        date = null;
        if (field.ValueKind == JsonValueKind.Null)
            return true;
        if (!TryReadTimestamp(field, out var timestamp))
            return false;

        date = timestamp;
        return true;
    }

    private static bool TryReadTimestamp(JsonElement field, out DateTime timestamp)
    {
        timestamp = default;
        if (field.ValueKind != JsonValueKind.String)
            return false;

        var value = field.GetString()!;
        var format = value.Length switch
        {
            19 => TimestampFormat,
            >= 21 and <= 26 => TimestampFormat + "'.'" + new string('f', value.Length - 20),
            _ => null
        };
        return format is not null
            && DateTime.TryParseExact(value, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp)
            && timestamp != DateTime.MinValue;
    }

    private static bool TryReadNote(JsonElement field, out string? note)
    {
        note = null;
        if (field.ValueKind == JsonValueKind.Null)
            return true;
        if (field.ValueKind != JsonValueKind.String)
            return false;

        note = field.GetString();
        return note is { Length: <= 255 } && !note.Contains('\0');
    }
}
