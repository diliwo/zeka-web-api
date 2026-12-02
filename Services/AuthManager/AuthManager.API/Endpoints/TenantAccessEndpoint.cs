using System.Security.Claims;
using AuthManager.Application.Authorization;
using AuthManager.Application.Authentication;

namespace AuthManager.API.Endpoints;

public static class TenantAccessEndpoint
{
    public static void MapTenantAccess(this WebApplication app)
    {
        app.MapGet("/api/v1/tenant-access/{organisationId:guid}/memberships/{membershipId:guid}", async (
            Guid organisationId, Guid membershipId, ClaimsPrincipal caller, ICurrentTenantAccess resolver,
            IActiveOrganisationMembership memberships, HttpContext http, bool? includeInactive) =>
        {
            var subject = AuthenticatedSubject(caller);
            if (!Guid.TryParse(subject, out var subjectId)) return Results.Unauthorized();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                var session = await SessionOutcomeAsync(caller, subjectId, http, deadline.Token);
                if (session != BrowserSessionOutcome.Success) return SessionFailure(session);
                var decision = await resolver.ResolveAsync(subjectId, organisationId, deadline.Token);
                if (decision.Outcome == TenantAccessOutcome.Unavailable) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                if (decision.Outcome != TenantAccessOutcome.Authorized
                    || !decision.EffectivePermissionCodes.Contains("TeamConfiguration.ManageStaffProfiles"))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return await memberships.ExistsAsync(organisationId, membershipId, deadline.Token, requireActive: includeInactive != true)
                    ? Results.NoContent() : Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
            { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
            catch (System.Data.Common.DbException)
            { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        }).RequireAuthorization(new Microsoft.AspNetCore.Authorization.AuthorizeAttribute
        { AuthenticationSchemes = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme });
        app.MapGet("/api/v1/tenant-access/{organisationId:guid}", async (
            Guid organisationId, ClaimsPrincipal caller, ICurrentTenantAccess resolver, HttpContext http) =>
        {
            var subject = AuthenticatedSubject(caller);
            if (!Guid.TryParse(subject, out var subjectId)) return Results.Unauthorized();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                var session = await SessionOutcomeAsync(caller, subjectId, http, deadline.Token);
                if (session != BrowserSessionOutcome.Success) return SessionFailure(session);
                var result = await resolver.ResolveAsync(subjectId, organisationId, deadline.Token);
                if (result.Outcome == TenantAccessOutcome.Unavailable) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                return result.Outcome == TenantAccessOutcome.Authorized
                    ? Results.Ok(new { ContractVersion = 1, SubjectId = subject,
                        result.OrganisationId, result.OrganisationMembershipId,
                        result.EffectivePermissionCodes, result.DecisionVersion, result.ObservedAtUtc })
                    : Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
            { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
            catch (System.Data.Common.DbException)
            { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        }).RequireAuthorization(new Microsoft.AspNetCore.Authorization.AuthorizeAttribute
        { AuthenticationSchemes = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme });
        MapCaseWorkerDirectory(app);
    }

    private static void MapCaseWorkerDirectory(WebApplication app)
    {
        app.MapGet("/api/v1/case-workers/activation-candidates", async (
            ClaimsPrincipal caller, ICurrentTenantAccess resolver, HttpContext http) =>
        {
            var selected = http.Request.Headers["X-Organisation-Id"];
            if (selected.Count != 1 || !Guid.TryParseExact(selected[0], "D", out var organisation)
                || organisation == Guid.Empty)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            return await WithCaseWorkerAuthorityAsync(caller, resolver, organisation, http, async cancellationToken =>
                Results.Ok(await http.RequestServices.GetRequiredService<ICaseWorkerMembershipDirectory>()
                    .ListAsync(organisation, cancellationToken)));
        }).RequireAuthorization(BearerOnly());

        // The Gateway admits only the candidate listing, never this internal membership profile.
        app.MapGet("/api/v1/tenant-access/{organisationId:guid}/memberships/{membershipId:guid}/case-worker-profile", async (
            Guid organisationId, Guid membershipId, ClaimsPrincipal caller, ICurrentTenantAccess resolver, HttpContext http) =>
            await WithCaseWorkerAuthorityAsync(caller, resolver, organisationId, http, async cancellationToken =>
            {
                var profile = await http.RequestServices.GetRequiredService<ICaseWorkerMembershipDirectory>()
                    .ReadAsync(organisationId, membershipId, cancellationToken);
                return profile is not null ? Results.Ok(profile) : Results.StatusCode(StatusCodes.Status403Forbidden);
            })).RequireAuthorization(BearerOnly());
    }

    private static Microsoft.AspNetCore.Authorization.AuthorizeAttribute BearerOnly() => new()
    {
        AuthenticationSchemes = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme
    };

    private static async Task<IResult> WithCaseWorkerAuthorityAsync(ClaimsPrincipal caller, ICurrentTenantAccess resolver,
        Guid organisation, HttpContext http, Func<CancellationToken, Task<IResult>> authorized)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParse(AuthenticatedSubject(caller), out var subject)) return Results.Unauthorized();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var session = await SessionOutcomeAsync(caller, subject, http, deadline.Token);
            if (session != BrowserSessionOutcome.Success) return SessionFailure(session);
            var grant = await resolver.ResolveAsync(subject, organisation, deadline.Token);
            if (grant.Outcome == TenantAccessOutcome.Unavailable)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (grant.Outcome != TenantAccessOutcome.Authorized
                || !grant.EffectivePermissionCodes.Contains("Clients.ManageAssignments")
                || !grant.EffectivePermissionCodes.Contains("TeamConfiguration.ManageStaffProfiles"))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            return await authorized(deadline.Token);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        catch (System.Data.Common.DbException)
        { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    private static async Task<BrowserSessionOutcome> SessionOutcomeAsync(ClaimsPrincipal caller, Guid subject,
        HttpContext http, CancellationToken cancellationToken)
    {
        var values = caller.Identities.Where(identity => identity.IsAuthenticated).SelectMany(identity => identity.Claims)
            .Where(claim => claim.Type == "sid").Select(claim => claim.Value).ToArray();
        if (values.Length != 1 || !Guid.TryParse(values[0], out var sessionId) || sessionId == Guid.Empty)
            return BrowserSessionOutcome.Unauthenticated;
        return await http.RequestServices.GetRequiredService<IBrowserSessions>().CheckActiveAsync(subject, sessionId, cancellationToken);
    }
    private static IResult SessionFailure(BrowserSessionOutcome outcome) => outcome == BrowserSessionOutcome.Unavailable
        ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Unauthorized();
    private static string? AuthenticatedSubject(ClaimsPrincipal caller)
    {
        var subjects = caller.Identities.Where(identity => identity.IsAuthenticated).SelectMany(identity => identity.Claims)
            .Where(claim => claim.Type is ClaimTypes.NameIdentifier or "sub")
            .Select(claim => claim.Value).Distinct(StringComparer.Ordinal).ToArray();
        return subjects.Length == 1 ? subjects[0] : null;
    }}
