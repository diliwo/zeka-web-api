using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using ClientManagement.API;
using ClientManagement.API.Controllers;
using ClientManagement.Application.Clients.Commands.UpdateNativeLanguage;
using ClientManagement.Application.Clients.Queries.GetClients;
using ClientManagement.Core.ValueObjects;
using ClientManagement.Tests.Common;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Application.IntegrationTests;

public sealed class ClientApiContractTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders(); // Test diagnostics must never record request values.
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddWebServices(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(ClientsController).Assembly);
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddMediatR(configuration => configuration.RegisterServicesFromAssembly(typeof(ClientApiContractTests).Assembly));
        _app = builder.Build();
        _app.UseSwagger();
        _app.UseClientRequestPipeline();
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        _http = new HttpClient { BaseAddress = new Uri(address) };
        _http.DefaultRequestHeaders.Add("X-Test-User", "synthetic-user");
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task Search_binds_body_and_never_allows_caching()
    {
        using var response = await _http.PostAsJsonAsync("/api/clients/search",
            new { searchText = SyntheticClient.Niss() });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
    }

    [Fact]
    public async Task Native_language_binds_patch_body_and_rejects_noncanonical_niss_safely()
    {
        var niss = SyntheticClient.Niss();
        using var valid = await _http.PatchAsJsonAsync("/api/clients/native-language", new { clientId = 1, language = "Français" });
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);

        using var invalid = await _http.PatchAsJsonAsync("/api/clients/native-language",
            new { niss = " " + niss, language = "Français" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var body = await invalid.Content.ReadAsStringAsync();
        Assert.False(body.Contains(niss), "Error response must not echo the submitted identifier.");
    }

    [Theory]
    [InlineData("search")]
    [InlineData("native-language")]
    public async Task Missing_or_malformed_body_is_rejected_without_echoing_values(string route)
    {
        var niss = SyntheticClient.Niss();
        var payloads = new[] { "", "null", "{}", "{\"niss\":[\"" + niss + "\"],\"searchText\":[\"" + niss + "\"]}" };
        foreach (var payload in payloads)
        {
            using var request = new HttpRequestMessage(route == "search" ? HttpMethod.Post : HttpMethod.Patch,
                "/api/clients/" + route)
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            };
            using var response = await _http.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False((await response.Content.ReadAsStringAsync()).Contains(niss), "Binding errors must not echo input.");
            if (route == "search") Assert.True(response.Headers.CacheControl?.NoStore);
        }
    }

    [Theory]
    [InlineData("search")]
    [InlineData("native-language")]
    public async Task Sensitive_routes_still_require_authentication(string route)
    {
        _http.DefaultRequestHeaders.Remove("X-Test-User");
        using var request = new HttpRequestMessage(route == "search" ? HttpMethod.Post : HttpMethod.Patch,
            "/api/clients/" + route) { Content = JsonContent.Create(new { }) };
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Legacy_routes_are_removed_and_OpenAPI_describes_body_only_contracts()
    {
        // Placeholders deliberately avoid sending even synthetic NISS values in URLs.
        using var search = await _http.GetAsync("/api/clients/searchtext/synthetic-placeholder");
        using var language = await _http.PostAsync("/api/clients/updatelanguage/synthetic-placeholder/Français", null);
        Assert.Equal(HttpStatusCode.NotFound, search.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, language.StatusCode);

        using var response = await _http.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var paths = document.RootElement.GetProperty("paths");
        var searchOperation = paths.GetProperty("/api/Clients/search").GetProperty("post");
        var languageOperation = paths.GetProperty("/api/Clients/native-language").GetProperty("patch");
        AssertBodyOnly(searchOperation);
        AssertBodyOnly(languageOperation);
        Assert.All(paths.EnumerateObject(), path =>
        {
            Assert.False(path.Name.Contains("searchtext", StringComparison.OrdinalIgnoreCase));
            Assert.False(path.Name.Contains("updatelanguage", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task Support_note_OpenAPI_describes_exact_echoes_and_nullable_end()
    {
        using var response = await _http.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var supports = document.RootElement.GetProperty("paths").GetProperty("/api/Supports");
        var operation = supports.GetProperty("post");
        AssertBodyOnly(operation);

        var schema = operation.GetProperty("requestBody").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");
        string[] fields = ["supportId", "clientId", "socialWorkerId", "startDate", "endDate", "note"];
        Assert.Equal(fields.Order(), schema.GetProperty("required").EnumerateArray().Select(field => field.GetString()).Order());
        var properties = schema.GetProperty("properties");
        Assert.Equal(fields.Order(), properties.EnumerateObject().Select(property => property.Name).Order());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.True(properties.GetProperty("endDate").GetProperty("nullable").GetBoolean());
        Assert.True(properties.GetProperty("note").GetProperty("nullable").GetBoolean());
        Assert.Equal(255, properties.GetProperty("note").GetProperty("maxLength").GetInt32());
        var startPattern = properties.GetProperty("startDate").GetProperty("pattern").GetString()!;
        Assert.Matches(startPattern, "2026-11-30T08:00:00.123456");
        Assert.DoesNotMatch(startPattern, "2026-11-30T08:00:00Z");
        Assert.False(supports.GetProperty("get").TryGetProperty("requestBody", out _));
    }

    [Fact]
    public async Task Beneficiary_creation_OpenAPI_admits_only_v1_fields_and_bodyless_receipt_reads()
    {
        using var response = await _http.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var paths = document.RootElement.GetProperty("paths");
        var create = paths.GetProperty("/api/Clients").GetProperty("post");
        var schema = create.GetProperty("requestBody").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");
        var properties = schema.GetProperty("properties");
        string[] fields =
        [
            "contractVersion", "firstName", "lastName", "dateOfBirth", "gender", "pronouns",
            "street", "number", "box", "city", "zip", "country", "emails", "phoneNumbers"
        ];
        Assert.Equal(fields.Order(), properties.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal(new[] { "contractVersion", "firstName", "lastName" },
            schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).Order());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("date", properties.GetProperty("dateOfBirth").GetProperty("format").GetString());
        Assert.Equal(30, properties.GetProperty("box").GetProperty("maxLength").GetInt32());
        Assert.Equal(5, properties.GetProperty("emails").GetProperty("maxItems").GetInt32());
        Assert.Equal(5, properties.GetProperty("phoneNumbers").GetProperty("maxItems").GetInt32());

        var receipt = paths.GetProperty("/api/Clients/creation-receipt").GetProperty("get");
        AssertKeyHeader(create);
        AssertKeyHeader(receipt);
        Assert.False(receipt.TryGetProperty("requestBody", out _));
        Assert.False(paths.GetProperty("/api/Clients/creation-eligibility").GetProperty("get")
            .TryGetProperty("requestBody", out _));
        Assert.DoesNotContain(paths.EnumerateObject(),
            path => path.Name.Contains("ibis", StringComparison.OrdinalIgnoreCase));

        static void AssertKeyHeader(JsonElement operation)
        {
            var key = Assert.Single(operation.GetProperty("parameters").EnumerateArray());
            Assert.Equal("Idempotency-Key", key.GetProperty("name").GetString());
            Assert.Equal("header", key.GetProperty("in").GetString());
            Assert.True(key.GetProperty("required").GetBoolean());
        }
    }

    [Fact]
    public async Task Beneficiary_creation_rejects_malformed_input_before_calling_the_service()
    {
        const string valid = """{"contractVersion":1,"firstName":"Fictional","lastName":"Beneficiary"}""";
        var key = Guid.NewGuid().ToString("D");
        var cases = new (string Body, string[] Keys)[]
        {
            ("""{"contractVersion":1,"firstName":"Fictional","lastName":"Beneficiary","workerId":299}""", [key]),
            ("""{"contractVersion":1,"firstName":"Fictional","firstName":"Duplicate","lastName":"Beneficiary"}""", [key]),
            ("""{"contractVersion":1,"firstName":"Fictional","lastName":"Beneficiary","dateOfBirth":"2000-01-01T10:00:00Z"}""", [key]),
            ("""{"contractVersion":1,"firstName":"Fictional","lastName":"Beneficiary","emails":["invalid address"]}""", [key]),
            ($$"""{"contractVersion":1,"firstName":"Fictional","lastName":"Beneficiary","box":"{{new string('b', 31)}}"}""", [key]),
            (new string('a', 16 * 1024 + 1), [key]),
            (valid, []),
            (valid, [key, Guid.NewGuid().ToString("D")])
        };
        foreach (var (body, keys) in cases)
        {
            var http = new DefaultHttpContext();
            await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
            http.Request.Body = stream;
            if (keys.Length > 0) http.Request.Headers["Idempotency-Key"] = keys;
            var controller = new ClientsController { ControllerContext = new ControllerContext { HttpContext = http } };

            // No creation service exists in this parser test. Any invalid request that dispatches will fail here.
            var result = await controller.CreateBeneficiary(null!, TimeProvider.System, CancellationToken.None);
            Assert.IsType<BadRequestResult>(result.Result);
        }
    }

    [Theory]
    [InlineData("POST", "/api/clients")]
    [InlineData("GET", "/api/clients/creation-eligibility")]
    [InlineData("GET", "/api/clients/creation-receipt")]
    public async Task Beneficiary_creation_ingress_challenges_anonymous_requests_without_caching(string method, string path)
    {
        _http.DefaultRequestHeaders.Remove("X-Test-User");
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (request.Method == HttpMethod.Post)
            request.Content = JsonContent.Create(new { contractVersion = 1 });
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("same-origin")]
    [InlineData("https://gateway.synthetic.test")]
    [InlineData("https://foreign.synthetic.test")]
    [InlineData("null")]
    public async Task Direct_version_read_succeeds_without_a_cross_origin_grant(string? origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/version");
        SetOrigin(request, origin);
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(await response.Content.ReadAsStringAsync()));
        AssertNoCorsGrant(response);
    }

    [Theory]
    [InlineData("https://gateway.synthetic.test")]
    [InlineData("https://foreign.synthetic.test")]
    [InlineData("null")]
    public async Task Direct_client_does_not_advertise_browser_preflight(string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/version");
        SetOrigin(request, origin);
        request.Headers.Add("Access-Control-Request-Method", "GET");
        request.Headers.Add("Access-Control-Request-Headers", "authorization");
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        AssertNoCorsGrant(response);
    }

    [Fact]
    public async Task Cross_origin_header_does_not_bypass_authentication_on_client_read()
    {
        _http.DefaultRequestHeaders.Remove("X-Test-User");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/clients/1");
        SetOrigin(request, "https://foreign.synthetic.test");
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        AssertNoCorsGrant(response);
    }

    private void SetOrigin(HttpRequestMessage request, string? origin)
    {
        if (origin is null) return;

        request.Headers.TryAddWithoutValidation("Origin", origin == "same-origin"
            ? _http.BaseAddress!.GetLeftPart(UriPartial.Authority)
            : origin);
    }

    private static void AssertNoCorsGrant(HttpResponseMessage response)
    {
        Assert.DoesNotContain(response.Headers, header =>
            header.Key.StartsWith("Access-Control-Allow-", StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertBodyOnly(JsonElement operation)
    {
        Assert.True(operation.TryGetProperty("requestBody", out var body));
        Assert.True(body.GetProperty("required").GetBoolean());
        Assert.True(body.GetProperty("content").TryGetProperty("application/json", out _));
        Assert.False(operation.TryGetProperty("parameters", out _));
    }

    // Substitute only application handlers; routing, MVC binding, filters, authentication
    // requirements, response headers and Swagger generation use the real controller.
    public sealed class SearchHandler : IRequestHandler<GetClientsBySearchTextQuery, ClientsDto>
    {
        public Task<ClientsDto> Handle(GetClientsBySearchTextQuery request, CancellationToken cancellationToken)
        {
            if (request.SearchText != SyntheticClient.Niss()) throw new InvalidOperationException("Body was not bound.");
            return Task.FromResult(new ClientsDto());
        }
    }

    public sealed class LanguageHandler : IRequestHandler<UpdateNativeLanguageCommand, int>
    {
        public Task<int> Handle(UpdateNativeLanguageCommand request, CancellationToken cancellationToken)
        {
            if (request.ClientId != 1) throw new InvalidOperationException("Dossier identity was not bound.");
            if (request.Language != "Français") throw new InvalidOperationException("Body was not bound.");
            return Task.FromResult(1);
        }
    }

    private sealed class TestAuthentication : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger, UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            Request.Headers.ContainsKey("X-Test-User")
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(
                    new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "synthetic-user") }, "test")), "test"))
                : AuthenticateResult.NoResult());
    }
}
