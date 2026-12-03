using System.Globalization;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using ClientManagement.Application.BeneficiaryCreation;

namespace ClientManagement.API.Controllers;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class BeneficiaryCreationEndpointAttribute : Attribute;

internal static class BeneficiaryCreationRequest
{
    internal const int MaximumBodyBytes = 16 * 1024;
    internal const string KeyHeader = "Idempotency-Key";
    internal const int MaximumContacts = 5;
    internal const int MaximumAddressBoxLength = 30;

    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "contractVersion", "firstName", "lastName", "dateOfBirth", "gender", "pronouns",
        "street", "number", "box", "city", "zip", "country", "emails", "phoneNumbers"
    };

    internal static bool TryReadKey(IHeaderDictionary headers, out string key)
    {
        key = string.Empty;
        if (!headers.TryGetValue(KeyHeader, out var values) || values.Count != 1
            || !Guid.TryParseExact(values[0], "D", out var value) || value == Guid.Empty)
            return false;

        key = value.ToString("D");
        return StringComparer.Ordinal.Equals(values[0], key);
    }

    internal static async Task<CreateBeneficiaryV1?> ParseAsync(Stream body, DateOnly today,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[MaximumBodyBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await body.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0) break;
            length += read;
        }
        if (length == 0 || length > MaximumBodyBytes) return null;

        try
        {
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 3 });
            return ParseObject(json.RootElement, today);
        }
        catch (Exception error) when (error is JsonException or InvalidWireInput or ArgumentException)
        {
            return null;
        }
    }

    private static CreateBeneficiaryV1 ParseObject(JsonElement root, DateOnly today)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidWireInput();
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!Fields.Contains(property.Name) || !values.TryAdd(property.Name, property.Value))
                throw new InvalidWireInput();
        }

        if (!values.TryGetValue("contractVersion", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var number) || number != 1)
            throw new InvalidWireInput();

        return new(
            RequiredText(values, "firstName", 100), RequiredText(values, "lastName", 100),
            ReadDate(values, today), OptionalText(values, "gender", 80), OptionalText(values, "pronouns", 80),
            OptionalText(values, "street", 160), OptionalText(values, "number", 32), OptionalText(values, "box", MaximumAddressBoxLength),
            OptionalText(values, "city", 100), OptionalText(values, "zip", 20), OptionalText(values, "country", 100),
            ReadContacts(values, "emails", 254, IsEmail), ReadContacts(values, "phoneNumbers", 40, IsPhone));
    }

    private static string RequiredText(Dictionary<string, JsonElement> values, string name, int maximum) =>
        OptionalText(values, name, maximum) ?? throw new InvalidWireInput();

    private static string? OptionalText(Dictionary<string, JsonElement> values, string name, int maximum) =>
        values.TryGetValue(name, out var field) && field.ValueKind != JsonValueKind.Null
            ? ReadText(field, maximum)
            : null;

    private static string ReadText(JsonElement value, int maximum)
    {
        if (value.ValueKind != JsonValueKind.String) throw new InvalidWireInput();
        var text = value.GetString()!.Trim().Normalize(NormalizationForm.FormC);
        if (text.Length == 0 || text.Length > maximum || text.Any(char.IsControl))
            throw new InvalidWireInput();
        return text;
    }

    private static DateOnly? ReadDate(Dictionary<string, JsonElement> values, DateOnly today)
    {
        if (!values.TryGetValue("dateOfBirth", out var field) || field.ValueKind == JsonValueKind.Null)
            return null;
        if (field.ValueKind != JsonValueKind.String
            || !DateOnly.TryParseExact(field.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || date == DateOnly.MinValue || date > today)
            throw new InvalidWireInput();
        return date;
    }

    private static IReadOnlyList<string> ReadContacts(Dictionary<string, JsonElement> values,
        string name, int maximumLength, Func<string, bool> valid)
    {
        if (!values.TryGetValue(name, out var contacts) || contacts.ValueKind == JsonValueKind.Null)
            return [];
        if (contacts.ValueKind != JsonValueKind.Array || contacts.GetArrayLength() > MaximumContacts)
            throw new InvalidWireInput();

        var result = new List<string>(contacts.GetArrayLength());
        foreach (var value in contacts.EnumerateArray())
        {
            var contact = ReadText(value, maximumLength);
            if (!valid(contact)) throw new InvalidWireInput();
            result.Add(contact);
        }
        return result;
    }

    private static bool IsEmail(string value) =>
        MailAddress.TryCreate(value, out var address) && StringComparer.Ordinal.Equals(address.Address, value);

    private static bool IsPhone(string value)
    {
        var digits = 0;
        foreach (var character in value.AsSpan(value.StartsWith('+') ? 1 : 0))
        {
            if (char.IsAsciiDigit(character)) digits++;
            else if (character is not (' ' or '-' or '(' or ')' or '.')) return false;
        }
        return digits is >= 3 and <= 15;
    }

    private sealed class InvalidWireInput : Exception;
}
