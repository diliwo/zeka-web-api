using System.Reflection;
using System.Text.Json;
using ClientManagement.Application.BeneficiaryCreation;
using ClientManagement.API.Filters;
using System.ComponentModel.DataAnnotations;
using ClientManagement.Application.Clients.Commands.UpdateNativeLanguage;
using ClientManagement.Application.Clients.Queries.GetClientDetail;
using ClientManagement.Application.Clients.Queries.GetClients;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace ClientManagement.API.Controllers
{
    [ApiExceptionFilter]
    public class ClientsController : ApiControllerBase
    {
        private static readonly JsonSerializerOptions DetailResponseJson = new(JsonSerializerDefaults.Web);

        [HttpGet]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(GetClientsQuery))]
        public async Task<ActionResult<ClientsDto>> GetAll()
        {
            var vm = await Mediator.Send(new GetClientsQuery());
            return Ok(vm);
        }


        [HttpPost("search")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(GetClientsBySearchTextQuery))]
        public async Task<ActionResult> GetBySearchText([FromBody, Required] GetClientsBySearchTextQuery query)
        {
            if (!ModelState.IsValid || query is null)
                return BadRequest();

            var vm = await Mediator.Send(query);
            return Ok(vm);
        }

        [HttpGet("{clientid}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(GetClientDetailQuery))]
        public async Task<ActionResult<ClientsDto>> Get(int clientid)
        {
            var vm = await Mediator.Send(new GetClientDetailQuery() { ClientId = clientid });
            if (vm is null) return NotFound();

            // Keep the legacy shape when the optional new dossier fields are absent.
            return Content(JsonSerializer.Serialize(vm, DetailResponseJson), "application/json");
        }

        [HttpPost]
        [BeneficiaryCreationEndpoint]
        [Consumes("application/json")]
        [RequestSizeLimit(BeneficiaryCreationRequest.MaximumBodyBytes)]
        [ProducesResponseType(typeof(BeneficiaryCreatedV1), StatusCodes.Status201Created)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<ActionResult<BeneficiaryCreatedV1>> CreateBeneficiary(
            [FromServices] BeneficiaryCreationService creation, [FromServices] TimeProvider clock,
            CancellationToken cancellationToken)
        {
            if (!BeneficiaryCreationRequest.TryReadKey(Request.Headers, out var key))
                return BadRequest();
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            var input = await BeneficiaryCreationRequest.ParseAsync(Request.Body, today, cancellationToken);
            if (input is null) return BadRequest();

            try
            {
                var clientId = await creation.CreateAsync(input, key, cancellationToken);
                return StatusCode(StatusCodes.Status201Created, new BeneficiaryCreatedV1(clientId));
            }
            catch (BeneficiaryCreationConflictException)
            {
                return Conflict(new { code = BeneficiaryCreationConflictException.Code });
            }
            catch (BeneficiaryCreationWorkerUnavailableException)
            {
                return Conflict(new { code = BeneficiaryCreationWorkerUnavailableException.Code });
            }
            catch (BeneficiaryCreationOutcomeUnconfirmedException)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new { code = BeneficiaryCreationOutcomeUnconfirmedException.Code });
            }
        }

        [HttpGet("creation-eligibility")]
        [BeneficiaryCreationEndpoint]
        [ProducesResponseType(typeof(BeneficiaryCreationEligibility), StatusCodes.Status200OK)]
        public async Task<ActionResult<BeneficiaryCreationEligibility>> GetCreationEligibility(
            [FromServices] BeneficiaryCreationService creation, CancellationToken cancellationToken)
        {
            if (HasRequestBody()) return BadRequest();
            return Ok(await creation.EligibilityAsync(cancellationToken));
        }

        [HttpGet("creation-receipt")]
        [BeneficiaryCreationEndpoint]
        [ProducesResponseType(typeof(BeneficiaryCreatedV1), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<BeneficiaryCreatedV1>> GetCreationReceipt(
            [FromServices] BeneficiaryCreationService creation, CancellationToken cancellationToken)
        {
            if (HasRequestBody() || !BeneficiaryCreationRequest.TryReadKey(Request.Headers, out var key))
                return BadRequest();
            var clientId = await creation.ReadReceiptAsync(key, cancellationToken);
            return clientId is { } saved ? Ok(new BeneficiaryCreatedV1(saved)) : NotFound();
        }

        // Require the HTTP server to confirm that this request cannot carry a body.
        private bool HasRequestBody() => Request.ContentLength > 0
            || HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != false;

        [HttpPatch("native-language")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ClientManagement.API.Services.TenantRequestPolicy(typeof(UpdateNativeLanguageCommand))]
        public async Task<ActionResult> UpdateLanguage([FromBody, Required] UpdateNativeLanguageCommand command)
        {
            if (!ModelState.IsValid || command is null)
                return BadRequest();

            var vm = await Mediator.Send(command);

            return Ok(vm);
        }

        [AllowAnonymous]
        [HttpGet]
        [Route("/api/version")]
        public IActionResult Get()
        {
            var attribute = Assembly.GetExecutingAssembly()
                .GetCustomAttributes<AssemblyInformationalVersionAttribute>()
                .FirstOrDefault();

            if (attribute == null)
            {
                return NotFound("Version information is not available.");
            }

            var version = attribute.InformationalVersion;
            return Ok(version);

        }

    }
}
