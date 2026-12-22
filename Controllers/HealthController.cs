using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

/// <summary>
/// Endpoint de disponibilidad del proceso para plataformas de hosting.
/// La comprobación de vida no consulta PostgreSQL ni servicios externos.
/// </summary>
[AllowAnonymous]
public sealed class HealthController : BaseApiController
{
    [HttpGet("/health/live")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Live() =>
        Ok(new { status = "healthy" });
}
