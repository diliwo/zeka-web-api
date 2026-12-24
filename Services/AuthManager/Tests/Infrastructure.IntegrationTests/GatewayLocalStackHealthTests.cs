using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ocelot.Configuration.File;
using Xunit;
using Zeka.Authentication.Tests;
using Zeka.Gateway;

namespace Infrastructure.IntegrationTests;

// Runs the production registration, options validation and middleware in Kestrel.
// The fixture CA is trusted only by this client; no certificate trust store is changed.
public sealed class GatewayLocalStackHealthTests : GatewayTransportFixture
{
    [Fact]
    public async Task Production_route_file_satisfies_the_same_exact_browser_allowlist()
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "ApiGateways/Ocelot.ApiGateway/ocelot.json")))
            repository = repository.Parent;
        Assert.NotNull(repository);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "LocalStack", Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Configuration.AddJsonFile(Path.Combine(repository!.FullName, "ApiGateways/Ocelot.ApiGateway/ocelot.json"));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GatewayBrowserTransport:Origin"] = Origin,
            ["GatewayBrowserTransport:DownstreamOrigin"] = "https://auth.example.invalid",
            ["GatewayBrowserTransport:ClientPeers:0"] = "127.0.0.1"
        });
        BrowserTransport.Add(builder);
        await using var app = builder.Build();
        var routes = app.Services.GetRequiredService<IOptions<FileConfiguration>>().Value.Routes
            .Where(route => route.Key?.StartsWith("GatewayBrowserTransport:") == true).ToArray();
        Assert.Equal(11, routes.Length);
        Assert.All(routes, route => Assert.Equal("https", route.DownstreamScheme));
        foreach (var path in new[]
        {
            "/api/v1/browser-session/onboarding/registrations/resend",
            "/api/v1/browser-session/onboarding/registrations/email-verification/exchange"
        })
        {
            var route = Assert.Single(routes, route => route.UpstreamPathTemplate == path);
            Assert.Equal(path, route.DownstreamPathTemplate);
            Assert.Equal(new[] { "POST" }, route.UpstreamHttpMethod);
        }
        await AssertProductionCorsAsync(repository);
    }

    private static async Task AssertProductionCorsAsync(DirectoryInfo repository)
    {
        var downstreamBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        downstreamBuilder.Logging.ClearProviders();
        downstreamBuilder.Configuration.Sources.Clear();
        downstreamBuilder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var legacy = downstreamBuilder.Build();
        var legacyCalls = 0;
        legacy.MapGet("/api/clients/search", () =>
        {
            Interlocked.Increment(ref legacyCalls);
            return Results.NoContent();
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await legacy.StartAsync(deadline.Token);
        var boundAddress = legacy.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        var downstream = new Uri(boundAddress);

        using var child = new Process();
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        var directory = Directory.CreateTempSubdirectory("zeka-gateway-production-");
        var started = false;
        Task? output = null;
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var api = Path.Combine(repository.FullName, "ApiGateways", "Ocelot.ApiGateway");
            var routeFile = JsonNode.Parse(File.ReadAllText(Path.Combine(api, "ocelot.json")),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!;
            var route = Assert.Single(routeFile["Routes"]!.AsArray().Where(candidate =>
                candidate?["UpstreamPathTemplate"]?.GetValue<string>() == "/clients/{url}"));
            Assert.Equal("/api/clients/{url}", route!["DownstreamPathTemplate"]!.GetValue<string>());
            Assert.Equal("http", route["DownstreamScheme"]!.GetValue<string>());
            Assert.Equal("GET", Assert.Single(route["UpstreamHttpMethod"]!.AsArray())!.GetValue<string>().ToUpperInvariant());
            var target = Assert.Single(route["DownstreamHostAndPorts"]!.AsArray())!;
            target["Host"] = downstream.Host;
            target["Port"] = downstream.Port;
            File.WriteAllText(Path.Combine(directory.FullName, "ocelot.json"), routeFile.ToJsonString());
            File.Copy(Path.Combine(api, "appsettings.json"), Path.Combine(directory.FullName, "appsettings.json"));

            var certificatePath = Path.Combine(directory.FullName, "fixture.pfx");
            using var certificates = new Certificates(certificatePath);
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var assembly = Path.Combine(api, "bin", configuration, "net8.0", "Ocelot.ApiGateway.dll");
            Assert.True(File.Exists(assembly), "Build the production Gateway before running its pipeline test.");

            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = directory.FullName, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add(assembly);
            start.Environment.Clear();
            foreach (var variable in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR", "DOTNET_ROOT" })
                if (Environment.GetEnvironmentVariable(variable) is { } value) start.Environment[variable] = value;
            start.Environment["HOME"] = directory.FullName;
            start.Environment["USERPROFILE"] = directory.FullName;
            start.Environment["LOCALAPPDATA"] = directory.FullName;
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "LocalStack";
            start.Environment["ASPNETCORE_URLS"] = "https://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["Kestrel__Certificates__Default__Path"] = certificatePath;
            using var authentication = new AuthenticationFixture();
            foreach (var (key, value) in authentication.Configuration().AsEnumerable())
                if (value is not null) start.Environment[key.Replace(":", "__")] = value;
            // Any unexpected issuer probe stays on loopback.
            var localAuth = new UriBuilder(downstream) { Scheme = Uri.UriSchemeHttps }.Uri.GetLeftPart(UriPartial.Authority);
            start.Environment["Authentication__Issuer"] = localAuth;
            start.Environment["Authentication__JwksUri"] = localAuth + "/.well-known/jwks.json";
            start.Environment["GatewayBrowserTransport__Origin"] = Origin;
            start.Environment["GatewayBrowserTransport__DownstreamOrigin"] = localAuth;
            start.Environment["GatewayBrowserTransport__ClientPeers__0"] = "127.0.0.1";
            child.StartInfo = start;
            reservation.Stop();
            started = child.Start();
            Assert.True(started);
            output = Task.WhenAll(child.StandardOutput.ReadToEndAsync(), child.StandardError.ReadToEndAsync());

            using var client = CreateHttpsClient(certificates.Root, port);
            while (true)
            {
                Assert.False(child.HasExited, "The production Gateway did not start.");
                try
                {
                    using var alive = await client.GetAsync("/health/live", deadline.Token);
                    Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
                    break;
                }
                catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConnectionError)
                {
                    await Task.Delay(50, deadline.Token);
                }
            }

            using (var ready = await client.GetAsync("/health/ready", deadline.Token))
                Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

            const string foreign = "https://other.example.invalid";
            foreach (var disallowedOrigin in new[] { foreign, "null", Origin + ":9443" })
            {
                using var denied = await SendAsync(HttpMethod.Get, CsrfPath, disallowedOrigin);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.True(denied.Headers.CacheControl?.NoStore);
                AssertNoCors(denied);
            }

            // Keep the certificate DNS name and change only the request authority.
            using (var wrongHost = await SendAsync(HttpMethod.Get, CsrfPath, foreign, new Uri(Origin).Host + ":9443"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, wrongHost.StatusCode);
                Assert.True(wrongHost.Headers.CacheControl?.NoStore);
                AssertNoCors(wrongHost);
            }

            foreach (var origin in new[] { null, Origin, foreign })
            {
                using var response = await SendAsync(HttpMethod.Get, "/clients/search", origin);
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                AssertNoCors(response);
            }
            Assert.Equal(3, Volatile.Read(ref legacyCalls));

            using (var limited = await SendAsync(HttpMethod.Get, "/clients/search", "null"))
            {
                Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
                AssertNoCors(limited);
            }
            Assert.Equal(3, Volatile.Read(ref legacyCalls));

            using (var preflight = await SendAsync(HttpMethod.Options, "/clients/search", foreign))
            {
                Assert.Equal(HttpStatusCode.NotFound, preflight.StatusCode);
                AssertNoCors(preflight);
            }
            Assert.Equal(3, Volatile.Read(ref legacyCalls));
            Assert.False(child.HasExited);

            async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? origin, string? host = null)
            {
                using var request = new HttpRequestMessage(method, path);
                if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
                if (host is not null) request.Headers.Host = host;
                if (method == HttpMethod.Options) request.Headers.Add("Access-Control-Request-Method", "GET");
                return await client.SendAsync(request, deadline.Token);
            }
        }
        finally
        {
            if (started)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                if (output is not null) await output;
            }
            directory.Delete(recursive: true);
        }

        static void AssertNoCors(HttpResponseMessage response)
        {
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
            Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
        }
    }

    [Fact]
    public async Task LocalStack_registers_the_gateway_check_and_status_only_health_routes()
    {
        await using var host = await StartAsync();
        var registration = Assert.Single(host.App.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations, item => item.Name == "gateway-browser-transport");
        Assert.Contains("ready", registration.Tags);
        Assert.Equal(TimeSpan.FromSeconds(2), registration.Timeout);
        await AssertHealthAsync(host.Http, "/health/live", HttpStatusCode.OK);
        await AssertHealthAsync(host.Http, "/health/ready", HttpStatusCode.OK);
        Assert.Empty(host.Received);
        Assert.Equal(11, host.Routes.Routes.Count(route => route.Key!.StartsWith("GatewayBrowserTransport:")));
        Assert.All(host.Routes.Routes.Where(route => route.Key!.StartsWith("GatewayBrowserTransport:")), route =>
        {
            Assert.Equal("https", route.DownstreamScheme);
            var destination = Assert.Single(route.DownstreamHostAndPorts);
            Assert.Equal("auth.example.invalid", destination.Host);
            Assert.Equal(443, destination.Port);
        });
        var legacy = Assert.Single(host.Routes.Routes, route => route.Key == "legacy");
        Assert.Equal("legacy.example.invalid", Assert.Single(legacy.DownstreamHostAndPorts).Host);
    }

    [Theory]
    [InlineData(HealthStatus.Healthy, HttpStatusCode.OK)]
    [InlineData(HealthStatus.Degraded, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HealthStatus.Unhealthy, HttpStatusCode.ServiceUnavailable)]
    public async Task Readiness_uses_ready_tagged_checks_and_sanitizes_their_details(
        HealthStatus dependency, HttpStatusCode expected)
    {
        await using var host = await StartAsync(dependency: () => dependency);
        await AssertHealthAsync(host.Http, "/health/live", HttpStatusCode.OK);
        await AssertHealthAsync(host.Http, "/health/ready", expected);
    }

    [Fact]
    public async Task Readiness_rechecks_current_registered_health_without_caching_success()
    {
        var state = HealthStatus.Healthy;
        await using var host = await StartAsync(dependency: () => state);
        await AssertHealthAsync(host.Http, "/health/ready", HttpStatusCode.OK);
        state = HealthStatus.Unhealthy;
        await AssertHealthAsync(host.Http, "/health/ready", HttpStatusCode.ServiceUnavailable);
        state = HealthStatus.Healthy;
        await AssertHealthAsync(host.Http, "/health/ready", HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task Other_environments_do_not_register_or_expose_LocalStack_health(string environment)
    {
        await using var host = await StartAsync(environment);
        Assert.DoesNotContain(host.App.Services.GetServices<IConfigureOptions<HealthCheckServiceOptions>>()
            .SelectMany(options =>
            {
                var value = new HealthCheckServiceOptions();
                options.Configure(value);
                return value.Registrations;
            }), item => item.Name == "gateway-browser-transport");
        foreach (var path in new[] { "/health/live", "/health/ready" })
        {
            using var response = await host.Http.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var browser = await host.Http.GetAsync(CsrfPath);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, browser.StatusCode);
    }

    [Theory]
    [InlineData("GatewayBrowserTransport:Origin", null)]
    [InlineData("GatewayBrowserTransport:Origin", "http://browser.example.invalid")]
    [InlineData("GatewayBrowserTransport:Origin", "https://browser.example.invalid/prefix")]
    [InlineData("GatewayBrowserTransport:Origin", "https://user@browser.example.invalid")]
    [InlineData("GatewayBrowserTransport:DownstreamOrigin", null)]
    [InlineData("GatewayBrowserTransport:DownstreamOrigin", "http://auth.example.invalid")]
    [InlineData("GatewayBrowserTransport:DownstreamOrigin", "https://auth.example.invalid/prefix")]
    [InlineData("GatewayBrowserTransport:DownstreamOrigin", "https://auth.example.invalid/?query=value")]
    [InlineData("GatewayBrowserTransport:DownstreamOrigin", "https://auth.example.invalid/#fragment")]
    [InlineData("GatewayBrowserTransport:ClientPeers:0", null)]
    [InlineData("GatewayBrowserTransport:ClientPeers:0", "invalid")]
    [InlineData("GatewayBrowserTransport:ClientPeers:0", "fe80::1%2")]
    public async Task Invalid_transport_configuration_fails_readiness_and_keeps_liveness(string key, string? value)
    {
        await using var host = await StartAsync(configure: values =>
        {
            if (value is null) values.Remove(key);
            else values[key] = value;
        });
        await AssertHealthAsync(host.Http, "/health/live", HttpStatusCode.OK);
        await AssertHealthAsync(host.Http, "/health/ready", HttpStatusCode.ServiceUnavailable);
        Assert.DoesNotContain(host.Routes.Routes, route => route.Key!.StartsWith("GatewayBrowserTransport:"));
    }

    [Fact]
    public async Task Duplicate_canonical_peers_fail_closed()
    {
        await using var host = await StartAsync(configure: values =>
            values["GatewayBrowserTransport:ClientPeers:1"] = "::ffff:127.0.0.1");
        await AssertHealthAsync(host.Http, "/health/ready", HttpStatusCode.ServiceUnavailable);
    }

    [Theory]
    [InlineData("upstream-path")]
    [InlineData("downstream-path")]
    [InlineData("method")]
    [InlineData("case-insensitive")]
    [InlineData("certificate-bypass")]
    [InlineData("cache")]
    [InlineData("authentication")]
    [InlineData("redirect")]
    [InlineData("cookie-container")]
    [InlineData("tracing")]
    [InlineData("proxy")]
    [InlineData("missing-route")]
    [InlineData("duplicate-route")]
    public async Task Invalid_browser_route_options_fail_readiness_and_remove_only_browser_routes(string mutation)
    {
        await using var host = await StartAsync(mutateRoutes: file =>
        {
            var route = file.Routes[0];
            switch (mutation)
            {
                case "upstream-path": route.UpstreamPathTemplate = "/changed"; break;
                case "downstream-path": route.DownstreamPathTemplate = "/changed"; break;
                case "method": route.UpstreamHttpMethod = ["PUT"]; break;
                case "case-insensitive": route.RouteIsCaseSensitive = false; break;
                case "certificate-bypass": route.DangerousAcceptAnyServerCertificateValidator = true; break;
                case "cache": route.FileCacheOptions.TtlSeconds = 1; break;
                case "authentication": route.AuthenticationOptions.AuthenticationProviderKeys = ["Bearer"]; break;
                case "redirect": route.HttpHandlerOptions.AllowAutoRedirect = true; break;
                case "cookie-container": route.HttpHandlerOptions.UseCookieContainer = true; break;
                case "tracing": route.HttpHandlerOptions.UseTracing = true; break;
                case "proxy": route.HttpHandlerOptions.UseProxy = true; break;
                case "missing-route": file.Routes.RemoveAt(0); break;
                case "duplicate-route": file.Routes.Add(route); break;
                default: throw new ArgumentOutOfRangeException(nameof(mutation));
            }
        });
        await AssertHealthAsync(host.Http, "/health/ready", HttpStatusCode.ServiceUnavailable);
        Assert.Equal("legacy", Assert.Single(host.Routes.Routes).Key);
    }

    [Fact]
    public async Task LocalStack_health_does_not_release_HTTP_browser_business_requests()
    {
        await using var host = await StartAsync();
        await AssertHealthAsync(host.Http, "/health/live", HttpStatusCode.OK);
        using var response = await host.Http.GetAsync(CsrfPath);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Received);
    }

    [Theory]
    [InlineData(CsrfPath)]
    [InlineData("/api/v1/browser-organisations/eligible")]
    [InlineData("/api/v1/tenant-access/11111111-1111-1111-1111-111111111111")]
    [InlineData("/api/v1/browser-organisations/11111111-1111-1111-1111-111111111111/access")]
    public async Task Valid_HTTPS_browser_transport_forwards_the_canonical_peer_and_existing_credentials(string path)
    {
        await using var host = await StartAsync(configure: values =>
            values["GatewayBrowserTransport:ClientPeers:0"] = "::ffff:127.0.0.1");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer synthetic-forwarded-value");
        using var response = await host.Https.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var received = Assert.Single(host.Received);
        Assert.Equal(path, received.Path);
        Assert.Equal("127.0.0.1", received.ForwardedFor);
        Assert.Equal("Bearer synthetic-forwarded-value", received.Authorization);
    }

    [Theory]
    [InlineData("/api/v1/browser-session/onboarding/registrations/resend")]
    [InlineData("/api/v1/browser-session/organisations")]
    [InlineData("/api/v1/browser-session/onboarding/registrations/email-verification/exchange")]
    public async Task Verification_POST_routes_preserve_the_exact_Gateway_transport_boundary(string path)
    {
        await using var host = await StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Origin", Origin);
        using var response = await host.Https.SendAsync(request);
        // This destination observes only the Gateway guard; Auth owns JSON/CSRF and token validation.
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var received = Assert.Single(host.Received);
        Assert.Equal(path, received.Path);
        Assert.Equal("127.0.0.1", received.ForwardedFor);
        foreach (var input in new[] { "query", "origin", "forwarded" })
        {
            using var rejected = new HttpRequestMessage(HttpMethod.Post, input == "query" ? path + "?token=invalid" : path);
            rejected.Headers.Add("Origin", input == "origin" ? "https://other.example.invalid" : Origin);
            if (input == "forwarded") rejected.Headers.Add("X-Forwarded-For", "127.0.0.1");
            using var denied = await host.Https.SendAsync(rejected);
            var expected = input == "query" ? HttpStatusCode.BadRequest
                : input == "origin" ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable;
            Assert.Equal(expected, denied.StatusCode);
            Assert.Equal("no-store", denied.Headers.CacheControl?.ToString());
            Assert.Empty(await denied.Content.ReadAsStringAsync());
            Assert.False(denied.Headers.Contains("Set-Cookie"));
        }
        Assert.Single(host.Received);
    }

    [Theory]
    [InlineData("query", HttpStatusCode.BadRequest)]
    [InlineData("origin", HttpStatusCode.Forbidden)]
    [InlineData("multiple-origins", HttpStatusCode.Forbidden)]
    [InlineData("forwarded", HttpStatusCode.ServiceUnavailable)]
    [InlineData("x-forwarded", HttpStatusCode.ServiceUnavailable)]
    [InlineData("x-original", HttpStatusCode.ServiceUnavailable)]
    public async Task Browser_admission_rejects_unreviewed_inputs_before_forwarding(string input, HttpStatusCode status)
    {
        await using var host = await StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, input == "query" ? CsrfPath + "?value=private" : CsrfPath);
        switch (input)
        {
            case "origin": request.Headers.TryAddWithoutValidation("Origin", "https://other.example.invalid"); break;
            case "multiple-origins": request.Headers.TryAddWithoutValidation("Origin", new[] { Origin, Origin }); break;
            case "forwarded": request.Headers.TryAddWithoutValidation("Forwarded", "for=127.0.0.1"); break;
            case "x-forwarded": request.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1"); break;
            case "x-original": request.Headers.TryAddWithoutValidation("X-Original-URL", "/private"); break;
        }
        using var response = await host.Https.SendAsync(request);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Received);
    }

    [Theory]
    [InlineData("POST", "/api/v1/browser-session/csrf")]
    [InlineData("GET", "/api/v1/Browser-session/csrf")]
    [InlineData("GET", "/api/v1/tenant-access/00000000-0000-0000-0000-000000000000")]
    [InlineData("GET", "/api/v1/tenant-access/not-a-guid")]
    [InlineData("GET", "/api/v1/browser-session/csrf%2f")]
    [InlineData("GET", "/api/v1/browser-session/onboarding/registrations/resend")]
    [InlineData("GET", "/api/v1/browser-session/onboarding/registrations/email-verification/exchange")]
    [InlineData("HEAD", "/api/v1/browser-session/onboarding/registrations/email-verification/exchange")]
    [InlineData("POST", "/api/v1/browser-session/onboarding/registrations/unapproved")]
    [InlineData("GET", "/api/v1/browser-session/organisations")]
    [InlineData("POST", "/api/v1/browser-organisations/11111111-1111-1111-1111-111111111111/access")]
    [InlineData("GET", "/api/v1/browser-organisations/00000000-0000-0000-0000-000000000000/access")]
    [InlineData("GET", "/api/v1/browser-organisations/not-a-guid/access")]
    [InlineData("GET", "/api/v1/browser-organisations/11111111-1111-1111-1111-111111111111/access/extra")]
    [InlineData("GET", "/api/v1/browser-organisations/11111111-1111-1111-1111-111111111111/access/")]
    public async Task Only_exact_reviewed_browser_method_paths_are_admitted(string method, string path)
    {
        await using var host = await StartAsync();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await host.Https.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Empty(host.Received);
    }

    [Fact]
    public async Task Unapproved_peers_and_downstream_exceptions_are_sanitized()
    {
        await using (var unapproved = await StartAsync(configure: values =>
            values["GatewayBrowserTransport:ClientPeers:0"] = "127.0.0.2"))
        {
            using var denied = await unapproved.Https.GetAsync(CsrfPath);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, denied.StatusCode);
            Assert.Empty(unapproved.Received);
        }
        await using var failed = await StartAsync(throwAtDestination: true);
        using var response = await failed.Https.GetAsync(CsrfPath);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

}

public sealed class GatewayBeneficiaryTransportTests : GatewayTransportFixture
{
    [Fact]
    public async Task Client_routes_use_separate_strict_https_and_forward_only_the_selected_authority()
    {
        await using var host = await StartAsync(configure: ConfigureClientTarget);
        const string prefix = "GatewayClientTransport:";
        var routes = host.Routes.Routes.Where(route => route.Key?.StartsWith(prefix, StringComparison.Ordinal) == true).ToArray();
        Assert.Equal(8, routes.Length);
        Assert.Equal(8, routes.Select(route => route.Key).Distinct().Count());
        var expectedRoutes = new (string Key, string Method, string Upstream, string Downstream)[]
        {
            ("POST", "POST", "/api/v1/beneficiaries/lookup", "/api/v1/beneficiaries/lookup"),
            ("GET", "GET", "/api/v1/beneficiaries/{beneficiaryId}/identity",
                "/api/v1/beneficiaries/{beneficiaryId}/identity"),
            ("MyClientsPage", "GET", "/api/v1/beneficiaries/my-clients/pages/{page}",
                "/api/v1/beneficiaries/my-clients/pages/{page}"),
            ("MyClientContacts", "GET", "/api/v1/beneficiaries/my-clients/{beneficiaryId}/contacts",
                "/api/v1/beneficiaries/my-clients/{beneficiaryId}/contacts"),
            ("BeneficiaryCaseHistory", "GET", "/api/v1/beneficiaries/{beneficiaryId}/case-history",
                "/api/v1/beneficiaries/{beneficiaryId}/case-history"),
            ("CreateBeneficiary", "POST", "/api/v1/beneficiaries/create", "/api/clients"),
            ("CreateBeneficiaryEligibility", "GET", "/api/v1/beneficiaries/creation-eligibility",
                "/api/clients/creation-eligibility"),
            ("CreateBeneficiaryReceipt", "GET", "/api/v1/beneficiaries/creation-receipt",
                "/api/clients/creation-receipt")
        };
        Assert.Equal(expectedRoutes, routes.Select(route => (
            route.Key![prefix.Length..], Assert.Single(route.UpstreamHttpMethod),
            route.UpstreamPathTemplate, route.DownstreamPathTemplate)));
        Assert.All(routes, route =>
        {
            Assert.Equal("https", route.DownstreamScheme);
            Assert.Equal("client.example.invalid", Assert.Single(route.DownstreamHostAndPorts).Host);
            Assert.Equal(9443, route.DownstreamHostAndPorts[0].Port);
            if (route.UpstreamPathTemplate is not ("/api/v1/beneficiaries/create"
                or "/api/v1/beneficiaries/creation-eligibility" or "/api/v1/beneficiaries/creation-receipt"))
            {
                Assert.Equal(route.UpstreamPathTemplate, route.DownstreamPathTemplate);
            }
            Assert.True(route.RouteIsCaseSensitive);
            Assert.False(route.DangerousAcceptAnyServerCertificateValidator);
            Assert.Equal(0, route.FileCacheOptions.TtlSeconds);
            Assert.False(route.HttpHandlerOptions.AllowAutoRedirect);
            Assert.False(route.HttpHandlerOptions.UseCookieContainer);
            Assert.False(route.HttpHandlerOptions.UseTracing);
            Assert.False(route.HttpHandlerOptions.UseProxy);
        });
        Assert.Equal("POST", Assert.Single(Assert.Single(routes, route =>
            route.UpstreamPathTemplate == "/api/v1/beneficiaries/lookup").UpstreamHttpMethod));
        Assert.Equal("GET", Assert.Single(Assert.Single(routes, route =>
            route.UpstreamPathTemplate == "/api/v1/beneficiaries/{beneficiaryId}/identity").UpstreamHttpMethod));
        Assert.Equal("GET", Assert.Single(Assert.Single(routes, route =>
            route.UpstreamPathTemplate == "/api/v1/beneficiaries/my-clients/pages/{page}").UpstreamHttpMethod));
        Assert.Equal("GET", Assert.Single(Assert.Single(routes, route =>
            route.UpstreamPathTemplate == "/api/v1/beneficiaries/my-clients/{beneficiaryId}/contacts").UpstreamHttpMethod));
        Assert.All(host.Routes.Routes.Where(route => route.Key?.StartsWith("GatewayBrowserTransport:") == true),
            route => Assert.Equal("auth.example.invalid", Assert.Single(route.DownstreamHostAndPorts).Host));
        await AssertHealthAsync(host.Http, "/health/ready", HttpStatusCode.OK);

        foreach (var (key, method, upstream, _) in expectedRoutes)
        {
            var path = upstream.Replace("{beneficiaryId}", "42", StringComparison.Ordinal)
                .Replace("{page}", "1", StringComparison.Ordinal);
            var organisation = Guid.NewGuid().ToString("D");
            using var request = ClientRequest(new HttpMethod(method), path, organisation);
            if (key == "CreateBeneficiary") request.Headers.Add("Origin", Origin);
            var idempotencyKey = key is "CreateBeneficiary" or "CreateBeneficiaryReceipt"
                ? Guid.NewGuid().ToString("D") : string.Empty;
            if (idempotencyKey.Length != 0) request.Headers.Add("Idempotency-Key", idempotencyKey);
            Assert.True(request.Headers.TryAddWithoutValidation("Cookie", "fixture=" + Guid.NewGuid().ToString("N")));
            using var response = await host.Https.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var received = host.Received[^1];
            Assert.Equal(path, received.Path);
            Assert.Equal(request.Headers.Authorization!.ToString(), received.Authorization);
            Assert.Equal(organisation, received.Organisation);
            Assert.Equal(idempotencyKey, received.IdempotencyKey);
            Assert.Empty(received.Cookie);
            Assert.Empty(received.ForwardedFor);
        }
    }

    [Theory]
    [InlineData("http://client.example.invalid")]
    [InlineData("https://auth.example.invalid")]
    [InlineData(Origin)]
    [InlineData("https://client.example.invalid/another-path")]
    public async Task Invalid_client_target_disables_only_client_routes(string target)
    {
        await using var host = await StartAsync(configure: values =>
            values["GatewayBrowserTransport:ClientDownstreamOrigin"] = target);
        Assert.DoesNotContain(host.Routes.Routes, route => route.Key?.StartsWith("GatewayClientTransport:") == true);
        await AssertHealthAsync(host.Http, "/health/ready", HttpStatusCode.ServiceUnavailable);
        using var request = ClientRequest(HttpMethod.Get, "/api/v1/beneficiaries/42/identity", Guid.NewGuid().ToString("D"));
        using var unavailable = await host.Https.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.True(unavailable.Headers.CacheControl?.NoStore);
        Assert.Empty(host.Received);
        using var auth = await host.Https.GetAsync(CsrfPath);
        Assert.Equal(HttpStatusCode.NoContent, auth.StatusCode);
        Assert.Equal(CsrfPath, Assert.Single(host.Received).Path);
    }

    [Theory]
    [InlineData("method", HttpStatusCode.NotFound)]
    [InlineData("alias", HttpStatusCode.NotFound)]
    [InlineData("query", HttpStatusCode.BadRequest)]
    [InlineData("forwarding", HttpStatusCode.ServiceUnavailable)]
    [InlineData("origin", HttpStatusCode.Forbidden)]
    [InlineData("no-bearer", HttpStatusCode.Unauthorized)]
    [InlineData("no-organisation", HttpStatusCode.Forbidden)]
    [InlineData("duplicate-organisation", HttpStatusCode.Forbidden)]
    public async Task Client_routes_refuse_invalid_method_path_or_authority_before_forwarding(string input, HttpStatusCode status)
    {
        await using var host = await StartAsync(configure: ConfigureClientTarget);
        var path = input switch
        {
            "alias" => "/api/v1/beneficiaries/042/identity",
            "query" => "/api/v1/beneficiaries/42/identity?filter=fixture",
            _ => "/api/v1/beneficiaries/42/identity"
        };
        using var request = ClientRequest(input == "method" ? HttpMethod.Post : HttpMethod.Get, path, Guid.NewGuid().ToString("D"));
        switch (input)
        {
            case "origin": request.Headers.TryAddWithoutValidation("Origin", "https://unapproved.example.invalid"); break;
            case "forwarding": request.Headers.TryAddWithoutValidation("X-Original-For", "127.0.0.2"); break;
            case "no-bearer": request.Headers.Authorization = null; break;
            case "no-organisation": request.Headers.Remove("X-Organisation-Id"); break;
            case "duplicate-organisation": request.Headers.TryAddWithoutValidation("X-Organisation-Id", Guid.NewGuid().ToString("D")); break;
        }
        using var response = await host.Https.SendAsync(request);
        Assert.Equal(status, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Received);
    }

    [Theory]
    [InlineData("POST", "/api/v1/beneficiaries/my-clients/pages/1")]
    [InlineData("POST", "/api/v1/beneficiaries/my-clients/42/contacts")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients")]
    [InlineData("GET", "/api/v1/beneficiaries/My-Clients/pages/1")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/pages/%31")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/pages/1/")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/pages/0")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/pages/01")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/pages/-1")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/pages/2147483648")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/pages/1/extra")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/0/contacts")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/042/contacts")]
    [InlineData("GET", "/api/v1/beneficiaries/my-clients/42/contacts/extra")]
    public async Task My_clients_is_not_a_wildcard_browser_route(string method, string path)
    {
        await using var host = await StartAsync(configure: ConfigureClientTarget);
        using var request = ClientRequest(new HttpMethod(method), path, Guid.NewGuid().ToString("D"));
        request.RequestUri = new Uri(Origin + path, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        using var response = await host.Https.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Received);
    }

    [Theory]
    [InlineData("/api/v1/beneficiaries/my-clients/pages/1")]
    [InlineData("/api/v1/beneficiaries/my-clients/42/contacts")]
    public async Task My_clients_requires_existing_client_transport_checks(string path)
    {
        await using var host = await StartAsync(configure: ConfigureClientTarget);
        var organisation = Guid.NewGuid().ToString("D");
        using var withQuery = ClientRequest(HttpMethod.Get, path + "?organisationId=" + organisation, organisation);
        using var withoutBearer = ClientRequest(HttpMethod.Get, path, organisation);
        withoutBearer.Headers.Authorization = null;
        using var withoutOrganisation = ClientRequest(HttpMethod.Get, path, organisation);
        withoutOrganisation.Headers.Remove("X-Organisation-Id");

        foreach (var (request, expectedStatus) in new[]
        {
            (withQuery, HttpStatusCode.BadRequest),
            (withoutBearer, HttpStatusCode.Unauthorized),
            (withoutOrganisation, HttpStatusCode.Forbidden)
        })
        {
            using var response = await host.Https.SendAsync(request);
            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
        Assert.Empty(host.Received);
    }

    private static void ConfigureClientTarget(Dictionary<string, string?> values) =>
        values["GatewayBrowserTransport:ClientDownstreamOrigin"] = "https://client.example.invalid:9443";

    private static HttpRequestMessage ClientRequest(HttpMethod method, string path, string organisation)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", Guid.NewGuid().ToString("N"));
        request.Headers.Add("X-Organisation-Id", organisation);
        return request;
    }
}

public abstract class GatewayTransportFixture
{
    protected const string Origin = "https://browser.example.invalid";
    protected const string CsrfPath = "/api/v1/browser-session/csrf";

    protected static async Task AssertHealthAsync(HttpClient client, string path, HttpStatusCode expected)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.Null(response.Content.Headers.ContentType);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    protected static async Task<Host> StartAsync(string environment = "LocalStack",
        Action<Dictionary<string, string?>>? configure = null, Action<FileConfiguration>? mutateRoutes = null,
        Func<HealthStatus>? dependency = null, bool throwAtDestination = false)
    {
        var certificates = new Certificates();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment, Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificates.Server));
        });
        var values = Configuration();
        configure?.Invoke(values);
        builder.Configuration.AddInMemoryCollection(values);
        BrowserTransport.Add(builder);
        if (mutateRoutes is not null) builder.Services.Configure(mutateRoutes);
        if (dependency is not null)
        {
            builder.Services.AddHealthChecks().AddCheck("fixture-ready",
                () => new HealthCheckResult(dependency(), "private dependency detail"), tags: ["ready"]);
            builder.Services.AddHealthChecks().AddCheck("fixture-not-ready-tagged",
                () => HealthCheckResult.Unhealthy("private detail that must not change ready"), tags: ["other"]);
        }
        var app = builder.Build();
        var routes = app.Services.GetRequiredService<IOptions<FileConfiguration>>().Value;
        var received = new List<Received>();
        app.UseLocalStackHealthChecks();
        app.UseBrowserTransport();
        app.Run(context =>
        {
            if (!context.Request.Path.StartsWithSegments("/api/v1"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }
            if (throwAtDestination) throw new InvalidOperationException("private destination details");
            received.Add(new Received(context.Request.Path.Value!, context.Request.Headers["X-Forwarded-For"].ToString(),
                context.Request.Headers.Authorization.ToString(), context.Request.Headers["X-Organisation-Id"].ToString(),
                context.Request.Headers.Cookie.ToString(), context.Request.Headers["Idempotency-Key"].ToString()));
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StartAsync(timeout.Token);
            var addresses = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses;
            var httpAddress = addresses.Single(address => address.StartsWith("http://", StringComparison.Ordinal));
            var tlsPort = new Uri(addresses.Single(address => address.StartsWith("https://", StringComparison.Ordinal))).Port;
            return new Host(app, routes, received, certificates,
                new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = new Uri(httpAddress), Timeout = TimeSpan.FromSeconds(5) },
                CreateHttpsClient(certificates.Root, tlsPort));
        }
        catch
        {
            await app.DisposeAsync();
            certificates.Dispose();
            throw;
        }
    }

    protected static HttpClient CreateHttpsClient(X509Certificate2 root, int tlsPort)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    RevocationMode = X509RevocationMode.NoCheck,
                    CustomTrustStore = { root }
                }
            },
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, tlsPort, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        return new HttpClient(handler) { BaseAddress = new Uri(Origin), Timeout = TimeSpan.FromSeconds(5) };
    }

    private static Dictionary<string, string?> Configuration()
    {
        var values = new Dictionary<string, string?>
        {
            ["GatewayBrowserTransport:Origin"] = Origin,
            ["GatewayBrowserTransport:DownstreamOrigin"] = "https://auth.example.invalid",
            ["GatewayBrowserTransport:ClientPeers:0"] = "127.0.0.1"
        };
        var routes = new[]
        {
            ("GET", CsrfPath), ("POST", "/api/v1/browser-session/sign-in"),
            ("POST", "/api/v1/browser-session/restore"), ("POST", "/api/v1/browser-session/logout"),
            ("POST", "/api/v1/browser-session/onboarding/registrations"),
            ("POST", "/api/v1/browser-session/onboarding/registrations/resend"),
            ("POST", "/api/v1/browser-session/onboarding/registrations/email-verification/exchange"),
            ("GET", "/api/v1/browser-organisations/eligible"), ("GET", "/api/v1/tenant-access/{organisationId}"),
            ("POST", "/api/v1/browser-session/organisations"),
            ("GET", "/api/v1/browser-organisations/{organisationId}/access")
        };
        for (var index = 0; index < routes.Length; index++)
        {
            var prefix = $"Routes:{index}:";
            values[prefix + "Key"] = $"GatewayBrowserTransport:{index}";
            values[prefix + "UpstreamPathTemplate"] = routes[index].Item2;
            values[prefix + "DownstreamPathTemplate"] = routes[index].Item2;
            values[prefix + "UpstreamHttpMethod:0"] = routes[index].Item1;
            values[prefix + "RouteIsCaseSensitive"] = "true";
            values[prefix + "FileCacheOptions:TtlSeconds"] = "0";
            values[prefix + "HttpHandlerOptions:AllowAutoRedirect"] = "false";
            values[prefix + "HttpHandlerOptions:UseCookieContainer"] = "false";
            values[prefix + "HttpHandlerOptions:UseTracing"] = "false";
            values[prefix + "HttpHandlerOptions:UseProxy"] = "false";
        }
        var legacy = $"Routes:{routes.Length}:";
        values[legacy + "Key"] = "legacy";
        values[legacy + "UpstreamPathTemplate"] = "/legacy";
        values[legacy + "DownstreamPathTemplate"] = "/legacy";
        values[legacy + "UpstreamHttpMethod:0"] = "GET";
        values[legacy + "DownstreamScheme"] = "https";
        values[legacy + "DownstreamHostAndPorts:0:Host"] = "legacy.example.invalid";
        values[legacy + "DownstreamHostAndPorts:0:Port"] = "443";
        return values;
    }

    protected sealed record Received(string Path, string ForwardedFor, string Authorization, string Organisation,
        string Cookie, string IdempotencyKey);

    protected sealed record Host(WebApplication App, FileConfiguration Routes, List<Received> Received,
        Certificates Certificates, HttpClient Http, HttpClient Https) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            Https.Dispose();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await App.StopAsync(timeout.Token);
            }
            finally
            {
                await App.DisposeAsync();
                Certificates.Dispose();
            }
        }
    }

    protected sealed class Certificates : IDisposable
    {
        private readonly RSA rootKey = RSA.Create(2048);
        private readonly RSA serverKey = RSA.Create(2048);
        internal X509Certificate2 Root { get; }
        internal X509Certificate2 Server { get; }

        internal Certificates(string? subprocessCertificatePath = null)
        {
            var now = DateTimeOffset.UtcNow;
            var root = new CertificateRequest("CN=W1 gateway test root", rootKey, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            root.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            Root = root.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
            var leaf = new CertificateRequest("CN=browser.example.invalid", serverKey, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            leaf.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            leaf.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("browser.example.invalid");
            leaf.CertificateExtensions.Add(names.Build());
            using var publicLeaf = leaf.Create(Root, now.AddMinutes(-1), now.AddMinutes(30),
                RandomNumberGenerator.GetBytes(16));
            using var keyedLeaf = publicLeaf.CopyWithPrivateKey(serverKey);
            // Schannel needs an imported key handle rather than the original ephemeral RSA key.
            // DefaultKeySet is temporary (no PersistKeySet); fixture disposal owns the certificate.
            var encoded = keyedLeaf.Export(X509ContentType.Pkcs12);
            try
            {
                if (subprocessCertificatePath is not null)
                    File.WriteAllBytes(subprocessCertificatePath, encoded);
                Server = new X509Certificate2(encoded, (string?)null, X509KeyStorageFlags.DefaultKeySet);
            }
            finally { CryptographicOperations.ZeroMemory(encoded); }
        }

        public void Dispose()
        {
            Server.Dispose();
            Root.Dispose();
            serverKey.Dispose();
            rootKey.Dispose();
        }
    }
}
