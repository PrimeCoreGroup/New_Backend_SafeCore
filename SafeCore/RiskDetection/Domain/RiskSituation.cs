using System;
using SafeCore.Shared.Kernel;

namespace SafeCore.RiskDetection.Domain;

public class RiskSituation : Entity
{
    public Guid? DeviceId { get; set; }
    public Guid? ComponentId { get; set; }
    public string Origin { get; set; } = "Manual";
    public string RiskType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public DateTime DetectedAt { get; set; }
    public DateTime? AlertUntil { get; set; }
    public DateTime? ResolvedAt { get; set; }

    /// <summary>Identificador del evento en el Edge (event_id); único por dispositivo para evitar duplicados.</summary>
    public string? SourceEventId { get; set; }

    /// <summary>Descripción legible del evento para las aplicaciones.</summary>
    public string? Description { get; set; }

    /// <summary>Pico de aceleración dinámica informado por el Edge (m/s²).</summary>
    public double? PeakAcceleration { get; set; }

    /// <summary>RMS de aceleración dinámica informado por el Edge (m/s²).</summary>
    public double? RmsAcceleration { get; set; }

    /// <summary>Zona del dispositivo en el momento de la detección (se conserva aunque el dispositivo cambie de inmueble).</summary>
    public Guid? ZoneId { get; set; }
}
