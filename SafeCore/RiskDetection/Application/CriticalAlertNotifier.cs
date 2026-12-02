using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SafeCore.MonitoringConfiguration.Application;
using SafeCore.Notifications.Application;
using SafeCore.Notifications.Domain;
using SafeCore.RiskDetection.Domain;
using SafeCore.Shared.Data;

namespace SafeCore.RiskDetection.Application;

/// <summary>
/// Genera las notificaciones de una alerta para los usuarios asignados al
/// inmueble/zona del dispositivo (ver <see cref="AlertRecipientResolver"/>).
///
/// Antes solo se avisaba a los usuarios con rol Responder, por lo que los
/// residentes nunca recibían las alertas sísmicas de su inmueble.
/// </summary>
public sealed class CriticalAlertNotifier(
    SafetyConfigurationStore settings,
    SafeCoreDbContext db,
    AlertRecipientResolver recipients,
    PushDispatchQueue pushQueue,
    IPushSender pushSender,
    ILogger<CriticalAlertNotifier> logger)
{
    private static readonly HashSet<string> NotifiableSeverities = new(StringComparer.Ordinal) { "High", "Critical" };

    /// <summary>Compatibilidad con los llamadores existentes.</summary>
    public Task NotifyRespondersAsync(RiskSituation risk, CancellationToken ct = default) => NotifyAsync(risk, escalation: false, ct);

    /// <returns>Cantidad de notificaciones creadas.</returns>
    public async Task<int> NotifyAsync(RiskSituation risk, bool escalation, CancellationToken ct = default)
    {
        if (!NotifiableSeverities.Contains(risk.Severity) || risk.Status == "Resolved") return 0;
        var configuration = await settings.GetAsync(ct);
        if (!configuration.CriticalAlertsEnabled) return 0;

        var location = await recipients.LocateAsync(risk.DeviceId, risk.ZoneId, ct);
        // Las fallas de sensor son técnicas: no se notifican a los residentes.
        var userIds = await recipients.ResolveAsync(location, configuration.NotifyResponders, includeResidents: risk.RiskType != "SensorFault", ct);
        if (userIds.Count == 0)
        {
            logger.LogWarning("Alert {AlertId} ({RiskType}) has no assigned recipients.", risk.Id, risk.RiskType);
            return 0;
        }

        // Un usuario recibe una sola notificación por alerta; una escalada (leve -> fuerte) genera otra.
        var alreadyNotified = escalation
            ? new HashSet<Guid>()
            : (await db.Notifications.Where(item => item.RiskSituationId == risk.Id).Select(item => item.RecipientUserId).ToListAsync(ct)).ToHashSet();

        var deviceName = risk.DeviceId is { } deviceId
            ? await db.Devices.Where(device => device.Id == deviceId).Select(device => device.Name).SingleOrDefaultAsync(ct)
            : null;
        var title = Title(risk, escalation);
        var body = Body(risk, location, deviceName, configuration.TimeZone);

        var created = new List<Notification>();
        foreach (var userId in userIds.Where(id => !alreadyNotified.Contains(id)))
        {
            var notification = new Notification
            {
                RecipientUserId = userId,
                RiskSituationId = risk.Id,
                Title = title,
                Body = body,
                Channel = "Push",
                Status = "Pending"
            };
            db.Notifications.Add(notification);
            created.Add(notification);
        }
        if (created.Count == 0) return 0;
        await db.SaveChangesAsync(ct);
        if (pushSender.IsEnabled)
            foreach (var notification in created)
                pushQueue.Enqueue(notification.Id);
        logger.LogInformation("Alert {AlertId} ({RiskType}/{Severity}) notified to {Count} assigned users.", risk.Id, risk.RiskType, risk.Severity, created.Count);
        return created.Count;
    }

    public static string EventLabel(RiskSituation risk) => risk.RiskType switch
    {
        "Earthquake" => risk.Severity == "Critical" ? "Sismo fuerte" : "Sismo leve",
        "Fire" => "Incendio",
        "GasOrSmoke" => "Gas o humo",
        "SensorFault" => "Falla de sensor",
        _ => risk.RiskType
    };

    private static string Title(RiskSituation risk, bool escalation) => risk.RiskType switch
    {
        "Earthquake" when escalation => "Sismo fuerte: la alerta subió de nivel",
        "Earthquake" => risk.Severity == "Critical" ? "Sismo fuerte detectado" : "Sismo detectado",
        "Fire" => "Alerta de incendio",
        "GasOrSmoke" => "Gas o humo detectado",
        "SensorFault" => "Falla de sensor",
        _ => $"Alerta: {risk.RiskType}"
    };

    private static string Body(RiskSituation risk, AlertRecipientResolver.AlertLocation location, string? deviceName, string timeZoneId)
    {
        var place = location.PropertyName is null
            ? "Ubicación sin asignar"
            : location.ZoneName is null ? location.PropertyName : $"{location.PropertyName} · {location.ZoneName}";
        var device = deviceName is null ? "" : $" Dispositivo: {deviceName}.";
        var detectedUtc = DateTime.SpecifyKind(risk.DetectedAt, DateTimeKind.Utc);
        var local = detectedUtc;
        var zoneSuffix = "";
        try { local = TimeZoneInfo.ConvertTimeFromUtc(detectedUtc, TimeZoneInfo.FindSystemTimeZoneById(timeZoneId)); }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException) { zoneSuffix = " UTC"; }
        var advice = risk.RiskType switch
        {
            "Earthquake" => "Mantén la calma y dirígete a una zona segura.",
            "Fire" => "Evacúa la zona y sigue el protocolo de emergencia.",
            "GasOrSmoke" => "Ventila el ambiente, no enciendas fuego y evacúa si es necesario.",
            _ => "Revisa el estado del nodo."
        };
        return $"{EventLabel(risk)} en {place}.{device} {local.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)}{zoneSuffix}. {advice}";
    }
}
