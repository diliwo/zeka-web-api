using System.Globalization;
using ClientManagement.API.Services;
using ClientManagement.Application.Common.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ClientManagement.API.Controllers;

public sealed class CaseWorkerActivationStatusController : ApiControllerBase
{
    [HttpGet("/api/v1/case-workers/{membershipId:guid}/activation/{projectionVersion}")]
    [TenantRequestPolicy(typeof(CaseWorkerActivationStatus))]
    public async Task<IActionResult> Status(Guid membershipId, string projectionVersion, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (membershipId == Guid.Empty || !long.TryParse(projectionVersion, NumberStyles.None,
            CultureInfo.InvariantCulture, out var version) || version <= 0
            || version.ToString(CultureInfo.InvariantCulture) != projectionVersion)
            return BadRequest();

        var active = await Mediator.Send(new CaseWorkerActivationStatus(membershipId, version), cancellationToken);
        return Ok(new { Status = active ? "active" : "pendingProjection" });
    }
}
