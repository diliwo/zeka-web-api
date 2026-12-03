using System.Text.Json.Serialization;

namespace ClientManagement.Application.Clients.Queries.MyClients;

public sealed record MyClientListItemDto(int BeneficiaryId, string FirstName, string LastName, DateOnly? DateOfBirth);

public sealed record MyClientsPageDto(IReadOnlyList<MyClientListItemDto> Items, bool HasMore)
{
    public int ContractVersion => 1;
}

public sealed record MyClientAddressDto(string? Street, string? Number, string? Postcode, string? City, string? Country)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Box { get; init; }
}

public sealed record MyClientContactsDto(MyClientAddressDto? Address, string? Phone, string? MobilePhone, string? Email)
{
    public int ContractVersion => 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Emails { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? PhoneNumbers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Gender { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Pronouns { get; init; }
}

public sealed record MyClientCaseDto(DateTime? StartedAtUtc, DateOnly StartDate, DateOnly? EndDate,
    string AssignedSocialWorker);

public sealed record MyClientCaseHistoryDto(IReadOnlyList<MyClientCaseDto> Items)
{
    public int ContractVersion => 1;
}

public static class MyClientsPagination
{
    public const int PageSize = 20;
    public const int MaximumPage = int.MaxValue / PageSize + 1;

    public static bool TryGetOffset(int page, out int offset)
    {
        if (page is < 1 or > MaximumPage)
        {
            offset = 0;
            return false;
        }

        offset = (page - 1) * PageSize;
        return true;
    }
}
