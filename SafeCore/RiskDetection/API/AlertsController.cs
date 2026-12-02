using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SafeCore.Locations.Application;
using SafeCore.RiskDetection.Application;
using SafeCore.RiskDetection.Domain;
using SafeCore.Shared.Data;

namespace SafeCore.RiskDetection.API;

/// <summary>
/// Vista de alertas para todos los roles (incluido Resident), filtrada por las
/// asignaciones vigentes del usuario. Separa:
/// - reconocer (POST acknowledge): confirmación individual, no cambia la alerta para los demás;
/// - resolver (POST resolve): acción autorizada (Administrador/Operador) que cierra la alerta.
/// </summary>
[ApiController]
[Route("api/alerts")]
[Authorize(Roles = "Administrator,Operator,Responder,Resident")]
public sealed class AlertsController(SafeCoreDbContext db, LocationAccessService access) : ControllerBase
{
    private static readonly string[] ResidentRiskTypes = ["Earthquake", "Fire", "GasOrSmoke"];

    [HttpGet]
    public async Task<ActionResult<IReadOnlyCollection<AlertResponse>>> GetAll(bool activeOnly = false, int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        var query = await VisibleAsync(ct);
        if (activeOnly) query = query.Where(item => item.Status != "Resolved");
        var safePage = Math.Max(page, 1);
        var safeSize = Math.Clamp(pageSize, 1, 100);
        var items = await query.OrderByDescending(item => item.DetectedAt)
            .Skip((int)Math.Min((long)(safePage - 1) * safeSize, int.MaxValue)).Take(safeSize)
            .ToListAsync(ct);
        return Ok(await ToResponsesAsync(items, ct));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<AlertResponse>> GetById(Guid id, CancellationToken ct)
    {
        var risk = await (await VisibleAsync(ct)).SingleOrDefaultAsync(item => item.Id == id, ct);
        if (risk is null) return await MissingAsync(id, ct);
        return Ok((await ToResponsesAsync([risk], ct))[0]);
    }

    /// <summary>El usuario confirma que recibió el aviso. Idempotente.</summary>
    [HttpPost("{id:guid}/acknowledge")]
    public async Task<ActionResult<AlertResponse>> Acknowledge(Guid id, CancellationToken ct)
    {
        var userId = LocationAccessService.UserId(User);
        if (userId is null) return Unauthorized();
        var risk = await (await VisibleAsync(ct)).SingleOrDefaultAsync(item => item.Id == id, ct);
        if (risk is null) return await MissingAsync(id, ct);
        if (!await db.AlertAcknowledgements.AnyAsync(item => item.RiskSituationId == id && item.UserId == userId, ct))
        {
            db.AlertAcknowledgements.Add(new AlertAcknowledgement { RiskSituationId = id, UserId = userId.Value, AcknowledgedAt = DateTime.UtcNow });
            // Las notificaciones de esta alerta quedan leídas para este usuario.
            var notifications = await db.Notifications.Where(item => item.RiskSituationId == id && item.RecipientUserId == userId && item.ReadAt == null).ToListAsync(ct);
            foreach (var notification in notifications) notification.ReadAt = DateTime.UtcNow;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { db.ChangeTracker.Clear(); } // Doble toque simultáneo: ya quedó registrado.
        }
        return Ok((await ToResponsesAsync([risk], ct))[0]);
    }

    [HttpGet("{id:guid}/acknowledgements")]
    [Authorize(Roles = "Administrator,Operator,Responder")]
    public async Task<ActionResult<IReadOnlyCollection<AlertAcknowledgementResponse>>> GetAcknowledgements(Guid id, CancellationToken ct)
    {
        var risk = await (await VisibleAsync(ct)).SingleOrDefaultAsync(item => item.Id == id, ct);
        if (risk is null) return await MissingAsync(id, ct);
        var rows = await (from ack in db.AlertAcknowledgements.AsNoTracking()
                          join user in db.Users.AsNoTracking() on ack.UserId equals user.Id
                          where ack.RiskSituationId == id
                          orderby ack.AcknowledgedAt
                          select new { ack.UserId, user.FirstName, user.LastName, user.Email, ack.AcknowledgedAt })
            .ToListAsync(ct);
        return Ok(rows.Select(row => new AlertAcknowledgementResponse(row.UserId, $"{row.FirstName} {row.LastName}".Trim(), row.Email ?? string.Empty, Utc(row.AcknowledgedAt))).ToArray());
    }

    /// <summary>Cierre autorizado de la alerta (cambia el estado para todos y conserva el historial).</summary>
    [HttpPost("{id:guid}/resolve")]
    [Authorize(Roles = "Administrator,Operator")]
    public async Task<ActionResult<AlertResponse>> Resolve(Guid id, CancellationToken ct)
    {
        var risk = await (await VisibleAsync(ct)).SingleOrDefaultAsync(item => item.Id == id, ct);
        if (risk is null) return await MissingAsync(id, ct);
        var tracked = await db.RiskSituations.SingleAsync(item => item.Id == id, ct);
        if (tracked.Status != "Resolved")
        {
            tracked.Status = "Resolved";
            tracked.ResolvedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return Ok((await ToResponsesAsync([tracked], ct))[0]);
    }

    private async Task<ActionResult> MissingAsync(Guid id, CancellationToken ct) =>
        await db.RiskSituations.AnyAsync(item => item.Id == id, ct) ? (ActionResult)Forbid() : NotFound();

    private async Task<IQueryable<RiskSituation>> VisibleAsync(CancellationToken ct)
    {
        var query = db.RiskSituations.AsNoTracking();
        if (User.IsInRole("Administrator")) return query;
        var zoneIds = await access.ZoneIdsAsync(User, ct);
        var deviceIds = await access.DeviceIdsAsync(User, ct);
        var staff = User.IsInRole("Operator") || User.IsInRole("Responder");
        query = query.Where(item =>
            (item.ZoneId != null && zoneIds.Contains(item.ZoneId.Value))
            || (item.ZoneId == null && item.DeviceId != null && deviceIds.Contains(item.DeviceId.Value))
            || (staff && item.ZoneId == null && item.DeviceId == null));
        if (!staff) query = query.Where(item => ResidentRiskTypes.Contains(item.RiskType));
        return query;
    }

    private async Task<IReadOnlyList<AlertResponse>> ToResponsesAsync(IReadOnlyCollection<RiskSituation> risks, CancellationToken ct)
    {
        var userId = LocationAccessService.UserId(User) ?? Guid.Empty;
        var ids = risks.Select(item => item.Id).ToArray();
        var deviceIds = risks.Where(item => item.DeviceId.HasValue).Select(item => item.DeviceId!.Value).Distinct().ToArray();
        var devices = await db.Devices.AsNoTracking().Where(item => deviceIds.Contains(item.Id))
            .Select(item => new { item.Id, item.Name, item.SerialNumber, item.ZoneId }).ToDictionaryAsync(item => item.Id, ct);
        var zoneIds = risks.Select(item => item.ZoneId ?? (item.DeviceId is { } d && devices.TryGetValue(d, out var dev) ? dev.ZoneId : (Guid?)null))
            .Where(item => item.HasValue).Select(item => item!.Value).Distinct().ToArray();
        var zones = await db.Zones.AsNoTracking().Where(item => zoneIds.Contains(item.Id)).ToDictionaryAsync(item => item.Id, ct);
        var propertyIds = zones.Values.Select(item => item.PropertyId).Distinct().ToArray();
        var properties = await db.Properties.AsNoTracking().Where(item => propertyIds.Contains(item.Id)).ToDictionaryAsync(item => item.Id, ct);
        var acknowledgements = await db.AlertAcknowledgements.AsNoTracking().Where(item => ids.Contains(item.RiskSituationId))
            .Select(item => new { item.RiskSituationId, item.UserId, item.AcknowledgedAt }).ToListAsync(ct);

        return risks.Select(risk =>
        {
            var device = risk.DeviceId is { } deviceId && devices.TryGetValue(deviceId, out var found) ? found : null;
            var zoneId = risk.ZoneId ?? device?.ZoneId;
            var zone = zoneId is { } z && zones.TryGetValue(z, out var zoneFound) ? zoneFound : null;
            var property = zone is not null && properties.TryGetValue(zone.PropertyId, out var propertyFound) ? propertyFound : null;
            var mine = acknowledgements.FirstOrDefault(item => item.RiskSituationId == risk.Id && item.UserId == userId);
            return new AlertResponse(
                risk.Id,
                risk.RiskType,
                CriticalAlertNotifier.EventLabel(risk),
                risk.Severity,
                risk.RiskType == "Earthquake" ? (risk.Severity == "Critical" ? "Strong" : "Light") : null,
                risk.Status,
                risk.Status != "Resolved",
                risk.Origin,
                Utc(risk.DetectedAt),
                risk.ResolvedAt is { } resolved ? Utc(resolved) : (DateTime?)null,
                risk.Description,
                risk.PeakAcceleration,
                risk.RmsAcceleration,
                risk.DeviceId,
                device?.Name,
                device?.SerialNumber,
                zone?.Id,
                zone?.Name,
                property?.Id,
                property?.Name,
                mine is not null,
                mine is null ? (DateTime?)null : Utc(mine.AcknowledgedAt),
                acknowledgements.Count(item => item.RiskSituationId == risk.Id));
        }).ToArray();
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

public sealed record AlertResponse(
    Guid Id,
    string RiskType,
    string EventLabel,
    string Severity,
    string? Level,
    string Status,
    bool IsActive,
    string Origin,
    DateTime DetectedAt,
    DateTime? ResolvedAt,
    string? Description,
    double? PeakAcceleration,
    double? RmsAcceleration,
    Guid? DeviceId,
    string? DeviceName,
    string? DeviceSerialNumber,
    Guid? ZoneId,
    string? ZoneName,
    Guid? PropertyId,
    string? PropertyName,
    bool AcknowledgedByMe,
    DateTime? AcknowledgedAt,
    int AcknowledgementCount);

public sealed record AlertAcknowledgementResponse(Guid UserId, string Name, string Email, DateTime AcknowledgedAt);
