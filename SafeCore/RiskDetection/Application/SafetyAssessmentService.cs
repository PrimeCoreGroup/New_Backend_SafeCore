using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SafeCore.MonitoringConfiguration.Application;
using SafeCore.RiskDetection.Domain;
using SafeCore.Shared.Contracts;
using SafeCore.Shared.Data;

namespace SafeCore.RiskDetection.Application;

public sealed class SafetyAssessmentService(
    IRepository<RiskSituation> risks,
    SafetyConfigurationStore configurationStore,
    CriticalAlertNotifier notifier,
    SafeCoreDbContext db,
    IOptions<SafetyThresholds> defaults) : ISafetyAssessmentService
{
    public async Task AssessAsync(SensorSignal reading, SensorSignal? previousReading, CancellationToken cancellationToken = default)
    {
        var thresholds = await configurationStore.GetAsync(cancellationToken);
        var riskType = DetermineRisk(reading, previousReading, thresholds, defaults.Value.LegacyAccelerometerDeltaRule);
        if (riskType is null)
        {
            await ResolveClearedRisksAsync(reading, cancellationToken);
            return;
        }

        DateTime? alertUntil = riskType == "Earthquake"
            ? reading.CapturedAtUtc.AddMilliseconds(thresholds.ImpactAlertMilliseconds)
            : null;
        var openRisks = await risks.ListWhereAsync(
            risk => risk.DeviceId == reading.DeviceId && risk.ComponentId == reading.ComponentId && risk.Origin == "Sensor" && risk.RiskType == riskType && risk.Status != "Resolved",
            page: 1,
            pageSize: 250,
            cancellationToken);

        if (riskType == "Earthquake")
        {
            var currentAlert = openRisks.FirstOrDefault(risk => risk.AlertUntil > reading.CapturedAtUtc);
            if (currentAlert is not null)
            {
                currentAlert.AlertUntil = alertUntil;
                await risks.SaveChangesAsync(cancellationToken);
                return;
            }
        }
        else if (openRisks.Count > 0)
        {
            return;
        }

        var risk = new RiskSituation
        {
            DeviceId = reading.DeviceId,
            ComponentId = reading.ComponentId,
            Origin = "Sensor",
            RiskType = riskType,
            Status = "Open",
            Severity = "Critical",
            DetectedAt = reading.CapturedAtUtc,
            AlertUntil = alertUntil,
            ZoneId = await db.Devices.Where(device => device.Id == reading.DeviceId).Select(device => device.ZoneId).SingleOrDefaultAsync(cancellationToken),
            Description = Describe(riskType, reading, thresholds)
        };
        risks.Add(risk);
        await risks.SaveChangesAsync(cancellationToken);
        await notifier.NotifyAsync(risk, escalation: false, cancellationToken);
    }

    private async Task ResolveClearedRisksAsync(SensorSignal reading, CancellationToken cancellationToken)
    {
        var typesToResolve = reading.SensorType switch
        {
            "Gas" => new[] { "GasOrSmoke" },
            "Temperature" => new[] { "Fire", "SensorFault" },
            "Accelerometer" => new[] { "Earthquake" },
            _ => Array.Empty<string>()
        };
        if (typesToResolve.Length == 0)
            return;

        var activeRisks = await risks.ListWhereAsync(
            risk => risk.DeviceId == reading.DeviceId && risk.ComponentId == reading.ComponentId && risk.Origin == "Sensor" && risk.Status != "Resolved" && typesToResolve.Contains(risk.RiskType),
            page: 1,
            pageSize: 250,
            cancellationToken);

        var changed = false;
        foreach (var risk in activeRisks)
        {
            if (risk.RiskType == "Earthquake" && risk.AlertUntil > reading.CapturedAtUtc)
                continue;
            risk.Status = "Resolved";
            risk.ResolvedAt = DateTime.UtcNow;
            changed = true;
        }
        if (changed)
            await risks.SaveChangesAsync(cancellationToken);
    }

    private static string Describe(string riskType, SensorSignal reading, SafeCore.MonitoringConfiguration.Domain.SafetyConfiguration thresholds)
    {
        var value = reading.MeasuredValue?.ToString("0.##", CultureInfo.InvariantCulture) ?? "-";
        return riskType switch
        {
            "Fire" => $"Temperatura de {value} °C (umbral {thresholds.TemperatureCelsius.ToString("0.##", CultureInfo.InvariantCulture)} °C).",
            "GasOrSmoke" => reading.DigitalAlarm == true
                ? $"Salida digital del MQ-2 activa (ADC {value})."
                : $"Subida rápida del MQ-2 (ADC {value}).",
            "SensorFault" => "El sensor de temperatura no responde o reporta un valor fuera de rango.",
            "Earthquake" => "Cambio brusco de aceleración entre lecturas consecutivas (regla anterior).",
            _ => riskType
        };
    }

    private static string? DetermineRisk(SensorSignal reading, SensorSignal? previousReading, SafeCore.MonitoringConfiguration.Domain.SafetyConfiguration thresholds, bool legacyAccelerometerRule)
    {
        if (reading.SensorType == "Temperature")
        {
            if (reading.MeasuredValue is null or < -55 or > 125)
                return "SensorFault";
            return reading.MeasuredValue >= thresholds.TemperatureCelsius ? "Fire" : null;
        }

        if (reading.SensorType == "Gas")
        {
            var digitalAlarmActive = reading.DigitalAlarm == true;
            var rapidRise = previousReading?.MeasuredValue is { } previousValue
                && reading.MeasuredValue is { } currentValue
                && currentValue - previousValue > thresholds.GasAdcRiseCounts;
            return digitalAlarmActive || rapidRise ? "GasOrSmoke" : null;
        }

        if (legacyAccelerometerRule && reading.SensorType == "Accelerometer" && previousReading is not null
            && reading.AxisX is { } x && reading.AxisY is { } y && reading.AxisZ is { } z
            && previousReading.AxisX is { } previousX && previousReading.AxisY is { } previousY && previousReading.AxisZ is { } previousZ)
        {
            var currentMagnitude = Math.Sqrt((double)(x * x + y * y + z * z));
            var previousMagnitude = Math.Sqrt((double)(previousX * previousX + previousY * previousY + previousZ * previousZ));
            return Math.Abs(currentMagnitude - previousMagnitude) > thresholds.AccelerationMagnitudeDeltaCounts
                ? "Earthquake"
                : null;
        }

        return null;
    }
}
