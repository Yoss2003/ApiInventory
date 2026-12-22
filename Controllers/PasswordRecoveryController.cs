using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace InventoryAPI.Controllers;

[Route("api/password-recovery")]
public sealed class PasswordRecoveryController(IPasswordRecoveryService recoveryService) : BaseApiController
{
    private bool IsValidDeveloper => EsDesarrollador && ObtenerUsuarioSeguro() > 0;

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("request")]
    public async Task<IActionResult> RequestReset([FromBody] PasswordRecoveryRequestDto input) =>
        FromServiceResult(await recoveryService.RequestResetAsync(input));

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("branding")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Branding([FromBody] PasswordRecoveryBrandingRequestDto input)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);

        var branding = await recoveryService.GetBrandingAsync(input.Token);
        return branding is null
            ? NotFound(new { error = "El enlace de recuperación no es válido o ya expiró." })
            : Ok(branding);
    }

    [HttpGet("pending")]
    public async Task<IActionResult> Pending()
    {
        if (!IsValidDeveloper) return Forbid();
        return Ok(await recoveryService.GetPendingAsync());
    }

    [HttpPost("{id:int}/approve")]
    public async Task<IActionResult> Approve(int id)
    {
        if (!IsValidDeveloper) return Forbid();
        return FromServiceResult(await recoveryService.ApproveAsync(id, ObtenerUsuarioSeguro()));
    }

    [HttpPost("{id:int}/reject")]
    public async Task<IActionResult> Reject(int id)
    {
        if (!IsValidDeveloper) return Forbid();
        return FromServiceResult(await recoveryService.RejectAsync(id));
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("complete")]
    public async Task<IActionResult> Complete([FromBody] PasswordRecoveryCompleteDto input) =>
        FromServiceResult(await recoveryService.CompleteAsync(input));
}
