using System.Text.Json;
using ClientManagement.Application.Clients.Queries.MyClients;
using Xunit;

namespace ClientManagement.Application.UnitTests;

public sealed class MyClientsContractTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Initial_page_carries_only_navigation_names_and_date_only_birth_date()
    {
        var page = new MyClientsPageDto([new(42, "Camille", "Example", new DateOnly(2000, 1, 2))], true);

        var wire = JsonSerializer.SerializeToElement(page, WebJson);

        AssertFields(wire, "contractVersion", "items", "hasMore");
        Assert.Equal(1, wire.GetProperty("contractVersion").GetInt32());
        Assert.True(wire.GetProperty("hasMore").GetBoolean());
        var item = Assert.Single(wire.GetProperty("items").EnumerateArray());
        AssertFields(item, "beneficiaryId", "firstName", "lastName", "dateOfBirth");
        Assert.Equal(42, item.GetProperty("beneficiaryId").GetInt32());
        Assert.Equal("Camille", item.GetProperty("firstName").GetString());
        Assert.Equal("Example", item.GetProperty("lastName").GetString());
        Assert.Equal("2000-01-02", item.GetProperty("dateOfBirth").GetString());
    }

    [Fact]
    public void Contact_response_contains_only_approved_optional_fields()
    {
        var contacts = new MyClientContactsDto(new("Example street", "7", null, "Example city", null),
            null, null, "fictional@example.invalid");

        var wire = JsonSerializer.SerializeToElement(contacts, WebJson);

        AssertFields(wire, "contractVersion", "address", "phone", "mobilePhone", "email");
        Assert.Equal(1, wire.GetProperty("contractVersion").GetInt32());
        Assert.Equal("fictional@example.invalid", wire.GetProperty("email").GetString());
        Assert.Equal(JsonValueKind.Null, wire.GetProperty("phone").ValueKind);
        Assert.Equal(JsonValueKind.Null, wire.GetProperty("mobilePhone").ValueKind);
        var address = wire.GetProperty("address");
        AssertFields(address, "street", "number", "postcode", "city", "country");
        Assert.Equal("Example street", address.GetProperty("street").GetString());
        Assert.Equal("7", address.GetProperty("number").GetString());
        Assert.Equal("Example city", address.GetProperty("city").GetString());
        Assert.Equal(JsonValueKind.Null, address.GetProperty("postcode").ValueKind);
        Assert.Equal(JsonValueKind.Null, address.GetProperty("country").ValueKind);
    }

    [Fact]
    public void Contacts_allow_a_missing_address()
    {
        var wire = JsonSerializer.SerializeToElement(new MyClientContactsDto(null, null, null, null), WebJson);

        Assert.Equal(JsonValueKind.Null, wire.GetProperty("address").ValueKind);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 20)]
    [InlineData(3, 40)]
    [InlineData(MyClientsPagination.MaximumPage, 2_147_483_640)]
    public void One_based_page_has_a_fixed_size_and_a_valid_offset(int page, int expectedOffset)
    {
        Assert.Equal(20, MyClientsPagination.PageSize);
        Assert.True(MyClientsPagination.TryGetOffset(page, out var offset));
        Assert.Equal(expectedOffset, offset);
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(0)]
    [InlineData(MyClientsPagination.MaximumPage + 1)]
    [InlineData(int.MaxValue)]
    public void Non_positive_pages_and_offsets_that_overflow_are_rejected(int page)
    {
        Assert.False(MyClientsPagination.TryGetOffset(page, out _));
    }

    private static void AssertFields(JsonElement value, params string[] expected)
        => Assert.Equal(expected.Order(), value.EnumerateObject().Select(property => property.Name).Order());
}
