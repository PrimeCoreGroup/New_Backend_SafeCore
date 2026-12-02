using SafeCore.Shared.Kernel;

namespace SafeCore.Notifications.Domain;

/// <summary>Token de Firebase Cloud Messaging de un teléfono con sesión iniciada.</summary>
public sealed class PushDeviceToken : Entity
{
    public Guid UserId { get; set; }
    public string Token { get; set; } = string.Empty;
    public string Platform { get; set; } = "android";
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;
}
