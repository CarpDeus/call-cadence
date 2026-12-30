using CallCadence.API.Auth;
using CallCadence.Application.OAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CallCadence.API.Controllers;

/// <summary>
/// Manages reusable OAuth2/OIDC configurations. Any signed-in user may list them (to assign
/// one to an API call); only administrators may change them.
/// </summary>
[ApiController]
[Authorize]
[Route("api/[controller]")]
public sealed class OAuthConfigurationsController : ControllerBase
{
    private readonly IOAuthConfigurationService _service;

    public OAuthConfigurationsController(IOAuthConfigurationService service)
    {
        _service = service;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<OAuthConfigurationDto>>> GetAll()
    {
        return Ok(await _service.GetAllAsync());
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<OAuthConfigurationDto>> GetById(Guid id)
    {
        var configuration = await _service.GetByIdAsync(id);
        return configuration is null ? NotFound() : Ok(configuration);
    }

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<ActionResult<OAuthConfigurationDto>> Create([FromBody] UpsertOAuthConfigurationRequest request)
    {
        try
        {
            var created = await _service.CreateAsync(request);
            return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPut("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<ActionResult<OAuthConfigurationDto>> Update(Guid id, [FromBody] UpsertOAuthConfigurationRequest request)
    {
        try
        {
            var updated = await _service.UpdateAsync(id, request);
            return updated is null ? NotFound() : Ok(updated);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<ActionResult> Delete(Guid id)
    {
        return await _service.DeleteAsync(id) switch
        {
            OAuthDeleteResult.Deleted => NoContent(),
            OAuthDeleteResult.InUse => Conflict("This OAuth configuration is used by one or more API calls."),
            _ => NotFound()
        };
    }
}
