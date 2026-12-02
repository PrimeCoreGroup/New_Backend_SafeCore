using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SafeCore.Locations.Application;
using SafeCore.Notifications.Domain;
using SafeCore.Shared.Data;

namespace SafeCore.Notifications.API;

/// <summary>
/// Registro de tokens FCM de la app móvil. Un token pertenece a un solo usuario:
/// si otra cuenta inicia sesión en el mismo teléfono, el token se reasigna para que
/// el usuario anterior deje de recibir alertas en ese equipo.
/// </summary>
[ApiController]
[Route("api/push-tokens")]
[Authorize(Roles = "Administrator,Operator,Responder,Resident")]
public sealed class PushTokensController(SafeCoreDbContext db) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Register(PushTokenDto dto, CancellationToken ct)
    {
        var userId = LocationAccessService.UserId(User);
        if (userId is null) return Unauthorized();
        var token = dto.Token.Trim();
        var existing = await db.PushDeviceTokens.SingleOrDefaultAsync(item => item.Token == token, ct);
        if (existing is null)
            db.PushDeviceTokens.Add(new PushDeviceToken { UserId = userId.Value, Token = token, Platform = dto.Platform, LastSeenAt = DateTime.UtcNow });
        else
        {
            existing.UserId = userId.Value;
            existing.Platform = dto.Platform;
            existing.LastSeenAt = DateTime.UtcNow;
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Conflict(new ProblemDetails { Title = "The token was registered concurrently; retry." }); }
        return NoContent();
    }

    /// <summary>Se llama al cerrar sesión para no seguir recibiendo alertas en el teléfono.</summary>
    [HttpPost("unregister")]
    public async Task<IActionResult> Unregister(PushTokenDto dto, CancellationToken ct)
    {
        var userId = LocationAccessService.UserId(User);
        var token = dto.Token.Trim();
        var existing = await db.PushDeviceTokens.SingleOrDefaultAsync(item => item.Token == token && item.UserId == userId, ct);
        if (existing is not null)
        {
            db.PushDeviceTokens.Remove(existing);
            await db.SaveChangesAsync(ct);
        }
        return NoContent();
    }
}

public sealed class PushTokenDto
{
    [Required, StringLength(512, MinimumLength = 20)] public string Token { get; set; } = string.Empty;
    [Required, RegularExpression("^(android|ios)$")] public string Platform { get; set; } = "android";
}
