using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Warranties;
using Kintsugi.Application.Warranties.Commands.UpdateWarrantySettings;
using Kintsugi.Application.Warranties.Queries.GetWarrantySettings;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The credentials the warranty lookup asks HP and Microsoft with, and how the last run went.
/// </summary>
/// <remarks>
/// <c>[RequireAdminSession]</c> on the class: nothing here is an agent route, and the PUT stores vendor secrets. The
/// path is under <c>/api/admin/</c>, so nginx serves it from its general <c>/api</c> location and it can never match
/// the agent-certificate regex.
/// </remarks>
[ApiController]
[Route("api/admin/warranty-settings")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminWarrantySettingsController : ControllerBase
{
    private readonly ISender _sender;

    public AdminWarrantySettingsController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet]
    [ProducesResponseType(typeof(WarrantySettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<WarrantySettingsDto>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetWarrantySettingsQuery(), cancellationToken));

    [HttpPut]
    [ProducesResponseType(typeof(WarrantySettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<WarrantySettingsDto>> Update(UpdateWarrantySettingsCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));
}
