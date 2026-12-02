using SafeCore.Shared.Kernel;

namespace SafeCore.RiskDetection.Domain;

/// <summary>
/// Confirmación individual de recepción de una alerta. No cambia el estado
/// global de la alerta: los demás destinatarios la siguen viendo activa.
/// </summary>
public sealed class AlertAcknowledgement : Entity
{
    public Guid RiskSituationId { get; set; }
    public Guid UserId { get; set; }
    public DateTime AcknowledgedAt { get; set; } = DateTime.UtcNow;
}
