using SafeCore.Shared.Contracts;

namespace SafeCore.RiskDetection.Application;

public sealed record SafetyThresholds
{
    public const string SectionName = "SafetyThresholds";
    public decimal TemperatureCelsius { get; init; } = 40m;
    public decimal GasAdcRiseCounts { get; init; } = 100m;
    public double AccelerationMagnitudeDeltaCounts { get; init; } = 200d;
    public int ImpactAlertMilliseconds { get; init; } = 1500;

    /// <summary>
    /// Regla anterior: "sismo" si la magnitud cruda cambia más de AccelerationMagnitudeDeltaCounts
    /// entre dos lecturas consecutivas. Con lecturas periódicas cada 10 s producía falsos
    /// positivos (inclinar la maqueta) y duplicaba las alertas del Edge. Desactivada por defecto:
    /// los sismos llegan como eventos clasificados por el Edge (POST /api/edge/events).
    /// </summary>
    public bool LegacyAccelerometerDeltaRule { get; init; }
}

public interface ISafetyAssessmentService
{
    Task AssessAsync(SensorSignal reading, SensorSignal? previousReading, CancellationToken cancellationToken = default);
}
