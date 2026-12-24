using System.Globalization;
using System.Text.Json;
using AdminAreaManagement.API.Services;
using AdminAreaManagement.Application.Staffs.Commands;
using Microsoft.AspNetCore.Mvc;

namespace AdminAreaManagement.API.Controllers;

public sealed class CaseWorkerActivationController : ApiControllerBase
{
    [HttpPost("/api/v1/case-workers/{membershipId:guid}/activation")]
    [TenantRequestPolicy(typeof(ActivateCaseWorkerCommand))]
    [RequestSizeLimit(64)]
    public async Task<IActionResult> Activate(Guid membershipId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (membershipId == Guid.Empty) return BadRequest();
        if (!Request.HasJsonContentType()) return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        try
        {
            using var body = await JsonDocument.ParseAsync(Request.Body, new JsonDocumentOptions { MaxDepth = 1 },
                cancellationToken);
            if (body.RootElement.ValueKind != JsonValueKind.Object || body.RootElement.EnumerateObject().Any())
                return BadRequest();
        }
        catch (JsonException)
        {
            return BadRequest();
        }

        var projectionVersion = await Mediator.Send(new ActivateCaseWorkerCommand(membershipId), cancellationToken);
        return Accepted(new
        {
            Status = "pendingProjection",
            ProjectionVersion = projectionVersion.ToString(CultureInfo.InvariantCulture)
        });
    }
}
