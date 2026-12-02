using InventoryAPI.Models.DTO;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace InventoryAPI.Controllers;

public sealed class EmailController(
    IEmailSender emailSender,
    ILogger<EmailController> logger) : BaseApiController
{
    [HttpGet("status")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Status()
    {
        if (!EsDesarrollador) return Forbid();
        return Ok(new { configured = emailSender.IsConfigured });
    }

    [HttpPost("test")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Test([FromBody] EmailTestRequest request, CancellationToken cancellationToken)
    {
        if (!EsDesarrollador) return Forbid();
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        if (!emailSender.IsConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "El servicio global de correo no está configurado en el servidor." });

        try
        {
            await emailSender.SendAsync(new OutboundEmail(
                request.Email.Trim(),
                "Prueba del servicio de correo - OmniStock",
                "El servicio global de correo de OmniStock está enviando mensajes correctamente."), cancellationToken);

            return Ok(new { message = "El servidor SMTP aceptó el correo de prueba." });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Falló la prueba del correo global (tipo {ErrorType}).",
                ex.GetType().Name);
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = "No se pudo enviar el correo de prueba. Revisa la configuración y los registros de la API." });
        }
    }
}
