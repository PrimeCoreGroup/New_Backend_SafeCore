using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SafeCore.DeviceManagement.Domain;
using SafeCore.Locations.Application;
using SafeCore.RiskDetection.Application;
using SafeCore.RiskDetection.Domain;
using SafeCore.Shared.Data;

namespace SafeCore.RiskDetection.API;

/// <summary>
/// Recepción de eventos sísmicos clasificados por el gateway Edge.
///
/// - Idempotente: el mismo (DeviceId, EventId) devuelve 200 con la alerta existente.
/// - Agrupa detecciones repetidas del mismo dispositivo dentro de la ventana
///   EdgeEvents:MergeWindowSeconds (60 s por defecto) en una sola alerta abierta;
///   si el nivel sube de leve a fuerte, la alerta se escala y se vuelve a notificar.
/// - Un token de dispositivo solo puede informar eventos de su propio DeviceId.
/// </summary>
[ApiController]
[Route("api/edge/events")]
public sealed class EdgeEventsController(
    SafeCoreDbContext db,
    LocationAccessService access,
    CriticalAlertNotifier notifier,
    IConfiguration configuration,
    ILogger<EdgeEventsController> logger) : ControllerBase
{
    [HttpPost]
    [Authorize(Policy = "DeviceOrOperator")]
    public async Task<ActionResult<EdgeEventResponse>> Create(EdgeEventDto dto, CancellationToken ct)
    {
        var deviceClaim = User.FindFirstValue("device_id");
        if (deviceClaim is not null && (!Guid.TryParse(deviceClaim, out var authenticatedDeviceId) || authenticatedDeviceId != dto.DeviceId))
            return Forbid();
        var device = await db.Devices.SingleOrDefaultAsync(item => item.Id == dto.DeviceId, ct);
        if (device is null)
            return BadRequest(new ValidationProblemDetails(new Dictionary<string, string[]> { [nameof(dto.DeviceId)] = ["DeviceId does not identify a registered device."] }));
        // Simulación manual (operador/administrador): solo sobre dispositivos de sus inmuebles.
        if (deviceClaim is null && !User.IsInRole("Administrator") && !(await access.DeviceIdsAsync(User, ct)).Contains(dto.DeviceId))
            return Forbid();

        var eventId = dto.EventId.Trim();
        var existing = await db.RiskSituations.AsNoTracking()
            .SingleOrDefaultAsync(item => item.DeviceId == dto.DeviceId && item.SourceEventId == eventId, ct);
        if (existing is not null)
            return Ok(new EdgeEventResponse(existing.Id, Duplicate: true, Merged: false, Escalated: false, NotifiedUsers: 0));

        // Un componentId mal configurado en el gateway no debe impedir la alerta.
        Guid? componentId = null;
        if (dto.ComponentId is { } requestedComponent)
        {
            var component = await db.DeviceComponents.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == requestedComponent && item.DeviceId == dto.DeviceId && item.Kind == "Sensor", ct);
            if (component is not null) componentId = component.Id;
            else logger.LogWarning("Edge event {EventId} referenced component {ComponentId} that is not a sensor of device {DeviceId}; stored without component.", eventId, requestedComponent, dto.DeviceId);
        }

        var detectedAt = dto.DetectedAt.UtcDateTime;
        var severity = EdgeEventDto.SeverityForLevel(dto.Level);
        var window = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("EdgeEvents:MergeWindowSeconds", 60), 5, 3600));
        MarkDeviceOnline(device);

        var open = await db.RiskSituations
            .Where(item => item.DeviceId == dto.DeviceId && item.Origin == "Edge" && item.RiskType == "Earthquake" && item.Status != "Resolved")
            .OrderByDescending(item => item.DetectedAt)
            .FirstOrDefaultAsync(ct);
        if (open is not null && open.AlertUntil is { } until && detectedAt <= until && detectedAt >= open.DetectedAt.AddSeconds(-5))
        {
            var escalated = Rank(severity) > Rank(open.Severity);
            open.PeakAcceleration = Math.Max(open.PeakAcceleration ?? 0, dto.PeakAcceleration);
            open.RmsAcceleration = Math.Max(open.RmsAcceleration ?? 0, dto.RmsAcceleration);
            var extended = detectedAt.Add(window);
            open.AlertUntil = extended > until ? extended : until;
            if (escalated)
            {
                open.Severity = severity;
                open.Description = Describe(dto.Level, open.RmsAcceleration.Value, open.PeakAcceleration.Value, dto.DurationMs, device.Name);
            }
            await db.SaveChangesAsync(ct);
            var notified = escalated ? await notifier.NotifyAsync(open, escalation: true, ct) : 0;
            return StatusCode(StatusCodes.Status201Created, new EdgeEventResponse(open.Id, Duplicate: false, Merged: true, Escalated: escalated, NotifiedUsers: notified));
        }

        var risk = new RiskSituation
        {
            DeviceId = dto.DeviceId,
            ComponentId = componentId,
            Origin = "Edge",
            RiskType = "Earthquake",
            Status = "Open",
            Severity = severity,
            DetectedAt = detectedAt,
            AlertUntil = detectedAt.Add(window),
            SourceEventId = eventId,
            PeakAcceleration = dto.PeakAcceleration,
            RmsAcceleration = dto.RmsAcceleration,
            ZoneId = device.ZoneId,
            Description = Describe(dto.Level, dto.RmsAcceleration, dto.PeakAcceleration, dto.DurationMs, device.Name)
        };
        db.RiskSituations.Add(risk);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Reintento concurrente con el mismo EventId: el índice único lo impidió.
            db.ChangeTracker.Clear();
            var duplicate = await db.RiskSituations.AsNoTracking()
                .SingleOrDefaultAsync(item => item.DeviceId == dto.DeviceId && item.SourceEventId == eventId, ct);
            if (duplicate is null) throw;
            return Ok(new EdgeEventResponse(duplicate.Id, Duplicate: true, Merged: false, Escalated: false, NotifiedUsers: 0));
        }

        var count = await notifier.NotifyAsync(risk, escalation: false, ct);
        logger.LogInformation("Edge earthquake {Level} from device {DeviceId} stored as alert {AlertId}.", dto.Level, dto.DeviceId, risk.Id);
        return StatusCode(StatusCodes.Status201Created, new EdgeEventResponse(risk.Id, Duplicate: false, Merged: false, Escalated: false, NotifiedUsers: count));
    }

    private static int Rank(string severity) => severity switch { "Critical" => 2, "High" => 1, _ => 0 };

    private static string Describe(string level, double rms, double peak, int durationMs, string deviceName) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Movimiento {(level == "Strong" ? "fuerte" : "leve")} detectado por {deviceName}: RMS {rms:0.00} m/s², pico {peak:0.00} m/s², duración {durationMs} ms.");

    private void MarkDeviceOnline(Device device)
    {
        device.LastSeenAt = DateTime.UtcNow;
        if (device.ConnectivityStatus == "Online") return;
        device.ConnectivityStatus = "Online";
        db.DeviceConnectivityEvents.Add(new DeviceConnectivityEvent { DeviceId = device.Id, ConnectivityStatus = "Online" });
    }
}
