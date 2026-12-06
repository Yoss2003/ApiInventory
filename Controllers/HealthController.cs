using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

/// <summary>
/// Endpoints de disponibilidad del proceso para plataformas de hosting.
/// La comprobación de vida no consulta PostgreSQL ni servicios externos.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("health")]
public sealed class HealthController : ControllerBase
{
    [HttpGet("live")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Live() =>
        Ok(new { status = "healthy" });
}
