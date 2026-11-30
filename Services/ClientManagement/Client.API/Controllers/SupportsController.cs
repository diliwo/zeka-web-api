using ClientManagement.Application.Common.Models;
using ClientManagement.API.Filters;
using ClientManagement.Application.Supports.Commands.CloseTrack;
using ClientManagement.Application.Supports.Commands.DeleteSupport;
using ClientManagement.Application.Supports.Commands.UpsertSupport;
using ClientManagement.Application.Supports.Queries;
using ClientManagement.Application.Supports.Queries.GetSupportsByReferents;
using ClientManagement.Core.Common.Dto;
using ClientManagement.Core.Interfaces;
using ClientManagement.Core.ValueObjects;
using Microsoft.AspNetCore.Mvc;

namespace ClientManagement.API.Controllers
{
    public class SupportsController : ApiControllerBase
    {
        [HttpGet]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(GetSupportsListByClientQuery))]
        public async Task<PaginatedList<SupportDto>> GetAllByBeneficiaryId([FromQuery] GetSupportsListByClientQuery query)
        {
            return  await Mediator.Send(query);

        }

        [HttpGet("mysupports")]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(GetSupportsBySocialWorkersQuery))]
        public async Task<PaginatedList<MySupportDto>> GetSupportsByReferent([FromQuery] GetSupportsBySocialWorkersQuery query)
        {
            return await Mediator.Send(query);
        }


        [HttpPost]
        [ApiExceptionFilter]
        [RequestSizeLimit(8192)]
        [ProducesResponseType<int>(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(UpsertSupportCommand))]
        public async Task<IActionResult> Upsert(CancellationToken cancellationToken)
        {
            if (!Request.HasJsonContentType())
                return StatusCode(StatusCodes.Status415UnsupportedMediaType);

            var command = await SupportNoteRequest.ReadAsync(Request.Body, cancellationToken);
            if (command is null)
                return BadRequest(new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "The support note request is invalid."
                });

            return Ok(await Mediator.Send(command, cancellationToken));
        }

        [HttpPut("close")]
        [ApiExceptionFilter]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(CloseSupportCommand))]
        public async Task<IActionResult> Close(CancellationToken cancellationToken)
        {
            await Mediator.Send(new CloseSupportCommand(), cancellationToken);
            return NoContent();
        }

        [HttpDelete("{id}")]
        [ApiExceptionFilter]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(DeleteSupportCommand))]
        public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
        {
            await Mediator.Send(new DeleteSupportCommand { Id = id }, cancellationToken);
            return NoContent();
        }

        [HttpGet("reasons")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(GetSupportClosureReasonsQuery))]
        public async Task<IActionResult> GetRewards() => Ok(await Mediator.Send(new GetSupportClosureReasonsQuery()));
    }
}
