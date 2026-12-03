using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using ClientManagement.API.Services;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Infrastructure.Authorization;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Zeka.Extensions.MultiTenancy.Abstractions;

namespace Infrastructure.IntegrationTests;

[Trait("Issue", "46")]
[Trait("Evidence", "ApplicationConformance")]
public sealed class TenantHttpTests
{
    [Theory]
    [InlineData("issuer")] [InlineData("audience")] [InlineData("signature")] [InlineData("expiry")]
    public async Task Authentication_requires_a_valid_signature_issuer_audience_and_lifetime(string invalid)
    {
        using var fixture = new Zeka.Authentication.Tests.AuthenticationFixture();
        var services = new ServiceCollection().AddLogging();
        ClientManagement.API.TenantAuthentication.AddTenantAuthentication(services, fixture.Configuration());
        services.AddSingleton<Zeka.Authentication.IJwksDocumentSource>(new Zeka.Authentication.Tests.DocumentSource(fixture.Jwks()));
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>>()
            .Get(Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme);
        var handler = Assert.Single(options.TokenHandlers);
        Assert.True((await handler.ValidateTokenAsync(fixture.Token(), options.TokenValidationParameters)).IsValid);
        Assert.False((await handler.ValidateTokenAsync(fixture.Token(invalid), options.TokenValidationParameters)).IsValid);
    }

    [Fact]
    public void Application_and_domain_do_not_reference_transport_or_postgresql_assemblies()
    {
        foreach (var assembly in new[] { typeof(TenantOperation).Assembly, typeof(ClientManagement.Core.Common.Entity).Assembly })
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference =>
                reference.Name!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
                || reference.Name.StartsWith("Npgsql", StringComparison.Ordinal)
                || reference.Name.StartsWith("Grpc", StringComparison.Ordinal));
    }

    [Fact]
    public void Http_metadata_derives_the_same_application_policy_for_request_parameters()
    {
        var controllers = typeof(TenantRequestIdentity).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t));
        var policies = 0;
        foreach (var action in controllers.SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)))
        {
            var metadata = action.GetCustomAttribute<TenantRequestPolicyAttribute>();
            var parameters = action.GetParameters().Where(p => typeof(IBaseRequest).IsAssignableFrom(p.ParameterType)).ToArray();
            if (parameters.Length != 0) Assert.Equal(Assert.Single(parameters).ParameterType, metadata?.RequestType);
            if (metadata is null) continue;
            var policy = metadata.RequestType.GetCustomAttribute<RequiresTenantPermissionAttribute>()!;
            Assert.Equal(policy.Permission, metadata.Policy.Permission);
            Assert.Equal(policy.AssignedAlternative, metadata.Policy.AssignedAlternative);
            policies++;
        }
        Assert.True(policies > 0);
    }

    [Fact]
    public void Unauthenticated_subject_and_conflicting_or_duplicate_selection_fail_closed()
    {
        var http = new DefaultHttpContext(); var organisation = Guid.NewGuid();
        http.Request.Headers["X-Organisation-Id"] = organisation.ToString();
        var identity = new TenantRequestIdentity(new HttpContextAccessor { HttpContext = http });
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "forged") }));
        Assert.Empty(identity.SubjectId);
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "subject"), new Claim("org_id", Guid.NewGuid().ToString()) }, "validated"));
        Assert.Equal(Guid.Empty, identity.SelectedOrganisationId);
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "subject") }, "validated"));
        http.Request.Headers.Append("X-Organisation-Id", organisation.ToString());
        Assert.Equal(Guid.Empty, identity.SelectedOrganisationId);
    }

    [Theory]
    [InlineData(AccessFailure.Unauthenticated, 401)]
    [InlineData(AccessFailure.Denied, 403)]
    [InlineData(AccessFailure.Unavailable, 503)]
    public async Task Http_failure_translation_is_explicit(AccessFailure failure, int status)
    {
        var http = new DefaultHttpContext();
        await new TenantAccessMiddleware(_ => throw new TenantAccessException(failure)).InvokeAsync(http);
        Assert.Equal(status, http.Response.StatusCode);
    }

    [Theory]
    [InlineData(401, TenantAccessOutcome.Unauthenticated)] [InlineData(403, TenantAccessOutcome.Denied)]
    [InlineData(500, TenantAccessOutcome.Unavailable)] [InlineData(503, TenantAccessOutcome.Unavailable)]
    public async Task Adapter_has_no_success_fallback_for_failed_current_access(int status, TenantAccessOutcome expected)
    {
        using var http = new HttpClient(new ResponseHandler(_ => new((HttpStatusCode)status))) { BaseAddress = new("https://auth.invalid/") };
        var adapter = new CurrentTenantAccessClient(http, new Credential());
        Assert.Equal(expected, (await adapter.ResolveAsync("subject", Guid.NewGuid(), default)).Outcome);
    }

    [Theory]
    [InlineData("subject")] [InlineData("organisation")] [InlineData("version")]
    public async Task Adapter_rejects_conflicting_identity_or_unsupported_version(string invalid)
    {
        var organisation = Guid.NewGuid();
        using var http = new HttpClient(new ResponseHandler(_ => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { ContractVersion = invalid == "version" ? 2 : 1,
                SubjectId = invalid == "subject" ? "other" : "subject",
                OrganisationId = invalid == "organisation" ? Guid.NewGuid() : organisation,
                OrganisationMembershipId = Guid.NewGuid(), DecisionVersion = "1", ObservedAtUtc = DateTimeOffset.UtcNow,
                EffectivePermissionCodes = new[] { "ReferenceData.View" } })
        })) { BaseAddress = new("https://auth.invalid/") };
        Assert.Equal(TenantAccessOutcome.Unavailable,
            (await new CurrentTenantAccessClient(http, new Credential()).ResolveAsync("subject", organisation, default)).Outcome);
    }

    [Fact]
    public async Task Adapter_filters_unknown_extra_grant_without_authorizing_missing_permission()
    {
        var organisation = Guid.NewGuid();
        using var http = new HttpClient(new ResponseHandler(_ => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                ContractVersion = 1,
                SubjectId = "subject",
                OrganisationId = organisation,
                OrganisationMembershipId = Guid.NewGuid(),
                DecisionVersion = "1",
                ObservedAtUtc = DateTimeOffset.UtcNow,
                EffectivePermissionCodes = new[] { "ReferenceData.View", "Future.Permission" }
            })
        })) { BaseAddress = new("https://auth.invalid/") };
        var adapter = new CurrentTenantAccessClient(http, new Credential());

        var decision = await adapter.ResolveAsync("subject", organisation, default);

        Assert.Equal(TenantAccessOutcome.Authorized, decision.Outcome);
        var membership = Assert.IsType<AuthorizedTenantMembership>(decision.Membership);
        Assert.Equal("ReferenceData.View", Assert.Single(membership.EffectivePermissionCodes));

        var scope = new TenantContextScope();
        var operation = new TenantOperation(adapter, new Identity("subject", organisation), scope, scope);
        var error = await Assert.ThrowsAsync<TenantAccessException>(() =>
            operation.AuthorizeAsync(new("Clients.ViewAll"), default));
        Assert.Equal(AccessFailure.Denied, error.Failure);
        Assert.ThrowsAny<InvalidOperationException>(() => scope.Current);
    }

    [Theory]
    [InlineData("Clients.ManageAssignments", true)]
    [InlineData("Clients.EditAll", false)]
    [InlineData("Clients.manageAssignments", false)]
    public async Task Assignment_permission_requires_the_exact_effective_Auth_grant(string code, bool authorized)
    {
        var organisation = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var calls = 0;
        using var http = new HttpClient(new ResponseHandler(request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/v1/tenant-access/{organisation:D}", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    ContractVersion = 1,
                    SubjectId = "subject",
                    OrganisationId = organisation,
                    OrganisationMembershipId = membership,
                    DecisionVersion = "1",
                    ObservedAtUtc = DateTimeOffset.UtcNow,
                    EffectivePermissionCodes = new[] { code }
                })
            };
        })) { BaseAddress = new("https://auth.invalid/") };
        var scope = new TenantContextScope();
        var operation = new TenantOperation(new CurrentTenantAccessClient(http, new Credential()),
            new Identity("subject", organisation), scope, scope);
        var permission = new RequiresTenantPermissionAttribute("Clients.ManageAssignments");

        if (authorized)
        {
            await operation.AuthorizeAsync(permission, default);
            Assert.Equal(membership, operation.MembershipId);
            Assert.Equal(organisation, scope.Current.OrganisationId.Value);
            Assert.Equal("subject", scope.Current.SubjectId);
            Assert.False(operation.CanEditAll);
            Assert.False(operation.CanEditAssigned);
        }
        else
        {
            var denied = await Assert.ThrowsAsync<TenantAccessException>(() =>
                operation.AuthorizeAsync(permission, default));
            Assert.Equal(AccessFailure.Denied, denied.Failure);
            Assert.ThrowsAny<InvalidOperationException>(() => scope.Current);
        }

        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("Clients.Create,Clients.ViewAssigned", true, true, false)]
    [InlineData("Clients.Create,Clients.ViewAll", true, true, true)]
    [InlineData("Clients.Create", true, false, false)]
    [InlineData("Clients.ViewAssigned", true, false, false)]
    [InlineData("Clients.Create,Clients.EditAll", true, false, false)]
    [InlineData("Clients.create,Clients.ViewAll", true, false, false)]
    [InlineData("Clients.ViewAssigned", false, true, false)]
    [InlineData("Clients.EditAll", false, false, false)]
    public async Task Beneficiary_creation_requires_current_create_and_read_while_receipts_require_current_read(
        string permissions, bool requireCreate, bool authorized, bool viewAll)
    {
        var subject = Guid.NewGuid();
        var organisation = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var scope = new TenantContextScope();
        var calls = 0;
        using var http = new HttpClient(new ResponseHandler(request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/v1/tenant-access/{organisation:D}", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    ContractVersion = 1,
                    SubjectId = subject.ToString("D"),
                    OrganisationId = organisation,
                    OrganisationMembershipId = membership,
                    DecisionVersion = "1",
                    ObservedAtUtc = DateTimeOffset.UtcNow,
                    EffectivePermissionCodes = permissions.Split(',')
                })
            };
        })) { BaseAddress = new("https://auth.invalid/") };
        var operation = new TenantOperation(new CurrentTenantAccessClient(http, new Credential()),
            new Identity(subject.ToString("D"), organisation), scope, scope);

        if (authorized)
        {
            var actor = await operation.AuthorizeBeneficiaryCreationAsync(requireCreate, default);
            Assert.Equal(subject, actor.SubjectId);
            Assert.Equal(organisation, actor.OrganisationId);
            Assert.Equal(membership, actor.MembershipId);
            Assert.Equal(viewAll, actor.CanViewAll);
            Assert.Equal(!viewAll, operation.AssignedOnly);
            Assert.Equal(organisation, scope.Current.OrganisationId.Value);
        }
        else
        {
            var denied = await Assert.ThrowsAsync<TenantAccessException>(() =>
                operation.AuthorizeBeneficiaryCreationAsync(requireCreate, default));
            Assert.Equal(AccessFailure.Denied, denied.Failure);
            Assert.ThrowsAny<InvalidOperationException>(() => scope.Current);
        }
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Overall_deadline_exhaustion_prevents_another_attempt()
    {
        var handler = new TimeoutHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://auth.invalid/") };
        var started = System.Diagnostics.Stopwatch.StartNew();
        var decision = await new CurrentTenantAccessClient(http, new Credential()).ResolveAsync("subject", Guid.NewGuid(), default);
        Assert.Equal(TenantAccessOutcome.Unavailable, decision.Outcome);
        Assert.Equal(1, handler.Calls);
        Assert.InRange(started.Elapsed.TotalSeconds, 1, 5);
    }
    private sealed record Identity(string SubjectId, Guid SelectedOrganisationId) : IOperationIdentity;
    private sealed class Credential : ITenantAccessCredential { public string BearerToken => "synthetic-test-token"; }
    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response(request));
    }
    private sealed class TimeoutHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Calls++; await Task.Delay(Timeout.Infinite, cancellationToken); throw new InvalidOperationException(); }
    }
}
