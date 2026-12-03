using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using ClientManagement.API.Filters;
using ClientManagement.API.Services;
using ClientManagement.Application.Clients.Queries.GetBeneficiaryIdentity;
using ClientManagement.Application.Clients.Queries.LookupBeneficiaries;
using ClientManagement.Application.Clients.Queries.MyClients;
using Microsoft.AspNetCore.Mvc;

namespace ClientManagement.API.Controllers;

[ApiExceptionFilter]
public sealed class BeneficiariesController : ApiControllerBase
{
    private static readonly JsonSerializerOptions ContactsResponseJson = new(JsonSerializerDefaults.Web);

    [HttpPost("/api/v1/beneficiaries/lookup")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [TenantRequestPolicy(typeof(LookupBeneficiariesQuery))]
    [ProducesResponseType(typeof(BeneficiaryLookupDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<BeneficiaryLookupDto>> Lookup(
        [FromBody, Required] LookupBeneficiariesQuery query, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || query is null) return BadRequest();
        return Ok(await Mediator.Send(query, cancellationToken));
    }

    [HttpGet("/api/v1/beneficiaries/my-clients/pages/{page}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [TenantRequestPolicy(typeof(GetMyClientsPageQuery))]
    [ProducesResponseType(typeof(MyClientsPageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MyClientsPageDto>> GetMyClients(
        [FromRoute] string page, CancellationToken cancellationToken)
    {
        if (Request.QueryString.HasValue || !TryGetPositiveId(page, out var number)
            || !MyClientsPagination.TryGetOffset(number, out _))
            return NotFound();
        return Ok(await Mediator.Send(new GetMyClientsPageQuery(number), cancellationToken));
    }

    [HttpGet("/api/v1/beneficiaries/my-clients/{beneficiaryId}/contacts")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [TenantRequestPolicy(typeof(GetMyClientContactsQuery))]
    [ProducesResponseType(typeof(MyClientContactsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MyClientContactsDto>> GetMyClientContacts(
        [FromRoute] string beneficiaryId, CancellationToken cancellationToken)
    {
        if (Request.QueryString.HasValue || !TryGetPositiveId(beneficiaryId, out var id))
            return NotFound();
        var contacts = await Mediator.Send(new GetMyClientContactsQuery(id), cancellationToken);
        if (contacts is null) return NotFound();

        // Apply the DTO's optional-field annotations without changing the app-wide MVC serializer.
        return Content(JsonSerializer.Serialize(contacts, ContactsResponseJson), "application/json");
    }

    [HttpGet("/api/v1/beneficiaries/{beneficiaryId}/case-history")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [TenantRequestPolicy(typeof(GetMyClientCaseHistoryQuery))]
    [ProducesResponseType(typeof(MyClientCaseHistoryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MyClientCaseHistoryDto>> GetCaseHistory(
        [FromRoute] string beneficiaryId, CancellationToken cancellationToken)
    {
        if (Request.QueryString.HasValue || !TryGetPositiveId(beneficiaryId, out var id))
            return NotFound();
        var history = await Mediator.Send(new GetMyClientCaseHistoryQuery(id), cancellationToken);
        return history is null ? NotFound() : Ok(history);
    }

    private static bool TryGetPositiveId(string input, out int id) =>
        int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0
            && string.Equals(input, id.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    [HttpGet("/api/v1/beneficiaries/{beneficiaryId:int}/identity")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [TenantRequestPolicy(typeof(GetBeneficiaryIdentityQuery))]
    [ProducesResponseType(typeof(BeneficiaryIdentityDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BeneficiaryIdentityDto>> GetIdentity(
        [FromRoute] int beneficiaryId, CancellationToken cancellationToken)
    {
        var identity = await Mediator.Send(new GetBeneficiaryIdentityQuery(beneficiaryId), cancellationToken);
        return identity is null ? NotFound() : Ok(identity);
    }
}
