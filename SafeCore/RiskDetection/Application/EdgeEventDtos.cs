using System.ComponentModel.DataAnnotations;

namespace SafeCore.RiskDetection.Application;

/// <summary>
/// Evento sísmico ya clasificado por el gateway Edge (POST /api/edge/events).
/// Las aceleraciones son RMS y pico de la aceleración dinámica en m/s².
/// </summary>
public sealed class EdgeEventDto : IValidatableObject
{
    [Required] public Guid DeviceId { get; set; }
    public Guid? ComponentId { get; set; }
    [Required, StringLength(128, MinimumLength = 1), RegularExpression("^[\\x21-\\x7E]+$")] public string EventId { get; set; } = string.Empty;
    [Required, RegularExpression("^Earthquake$")] public string EventType { get; set; } = "Earthquake";
    [Required, RegularExpression("^(Light|Strong)$")] public string Level { get; set; } = string.Empty;
    [RegularExpression("^(High|Critical)$")] public string? Severity { get; set; }
    [Required] public DateTimeOffset DetectedAt { get; set; }
    [Range(0d, 100d)] public double RmsAcceleration { get; set; }
    [Range(0d, 100d)] public double PeakAcceleration { get; set; }
    [Range(0, 600000)] public int DurationMs { get; set; }
    [Range(1, 100000)] public int SampleCount { get; set; } = 1;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (DeviceId == Guid.Empty)
            yield return new ValidationResult("DeviceId is required.", [nameof(DeviceId)]);
        if (DetectedAt == default)
            yield return new ValidationResult("DetectedAt is required.", [nameof(DetectedAt)]);
        if (DetectedAt > DateTimeOffset.UtcNow.AddMinutes(5))
            yield return new ValidationResult("DetectedAt cannot be more than five minutes in the future.", [nameof(DetectedAt)]);
        if (PeakAcceleration + 1e-6 < RmsAcceleration)
            yield return new ValidationResult("PeakAcceleration cannot be lower than RmsAcceleration.", [nameof(PeakAcceleration)]);
        if (Severity is not null && Severity != SeverityForLevel(Level))
            yield return new ValidationResult("Severity does not match Level (Light = High, Strong = Critical).", [nameof(Severity)]);
    }

    public static string SeverityForLevel(string level) => level == "Strong" ? "Critical" : "High";
}

public sealed record EdgeEventResponse(Guid AlertId, bool Duplicate, bool Merged, bool Escalated, int NotifiedUsers);
