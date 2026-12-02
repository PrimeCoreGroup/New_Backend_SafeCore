using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SafeCore.Shared.Data;

namespace SafeCore.Notifications.Application;

/// <summary>
/// Configuración opcional de Firebase Cloud Messaging (sección "Push:Fcm").
/// Desactivada por defecto: sin estas variables el backend sigue guardando las
/// notificaciones y la app las recibe por sondeo mientras está abierta.
/// Variables: Push__Fcm__Enabled=true, Push__Fcm__ProjectId, Push__Fcm__ServiceAccountJson
/// (contenido del JSON de la cuenta de servicio; nunca en el repositorio).
/// </summary>
public sealed record FcmOptions
{
    public const string SectionName = "Push:Fcm";
    public bool Enabled { get; init; }
    public string ProjectId { get; init; } = string.Empty;
    public string ServiceAccountJson { get; init; } = string.Empty;

    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(ProjectId) && !string.IsNullOrWhiteSpace(ServiceAccountJson);
}

public sealed record PushMessage(string Title, string Body, IReadOnlyDictionary<string, string> Data, string AndroidChannelId, string AndroidSound);

public enum PushSendResult { Sent, InvalidToken, Failed }

public interface IPushSender
{
    bool IsEnabled { get; }
    Task<PushSendResult> SendAsync(string token, PushMessage message, CancellationToken ct);
}

/// <summary>Cola en memoria de notificaciones a entregar por push.</summary>
public sealed class PushDispatchQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    public void Enqueue(Guid notificationId) => _channel.Writer.TryWrite(notificationId);
    public ChannelReader<Guid> Reader => _channel.Reader;
}

/// <summary>Envía las notificaciones encoladas y actualiza su estado (Delivered / Failed).</summary>
public sealed class PushDispatchWorker(PushDispatchQueue queue, IServiceScopeFactory scopes, ILogger<PushDispatchWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var notificationId in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await DispatchAsync(notificationId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Push dispatch failed for notification {NotificationId}", notificationId);
            }
        }
    }

    private async Task DispatchAsync(Guid notificationId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SafeCoreDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<IPushSender>();
        var notification = await db.Notifications.SingleOrDefaultAsync(item => item.Id == notificationId, ct);
        if (notification is null || !sender.IsEnabled) return;
        var tokens = await db.PushDeviceTokens.Where(item => item.UserId == notification.RecipientUserId).ToListAsync(ct);
        if (tokens.Count == 0) return; // Se entregará por sondeo cuando la app esté abierta.

        string riskType = "", severity = "";
        if (notification.RiskSituationId is { } riskId)
        {
            var risk = await db.RiskSituations.AsNoTracking().SingleOrDefaultAsync(item => item.Id == riskId, ct);
            riskType = risk?.RiskType ?? "";
            severity = risk?.Severity ?? "";
        }
        var (channel, sound) = AlertSounds.ForRiskType(riskType);
        var message = new PushMessage(notification.Title, notification.Body, new Dictionary<string, string>
        {
            ["type"] = "alert",
            ["notificationId"] = notification.Id.ToString(),
            ["alertId"] = notification.RiskSituationId?.ToString() ?? "",
            ["riskType"] = riskType,
            ["severity"] = severity
        }, channel, sound);

        var delivered = false;
        foreach (var token in tokens)
        {
            var result = await sender.SendAsync(token.Token, message, ct);
            if (result == PushSendResult.Sent) delivered = true;
            else if (result == PushSendResult.InvalidToken) db.PushDeviceTokens.Remove(token);
        }
        notification.Status = delivered ? "Delivered" : "Failed";
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>Canal y sonido Android de cada tipo de alerta (deben existir en la app).</summary>
public static class AlertSounds
{
    public const string SeismicChannel = "safecore_seismic";
    public const string FireGasChannel = "safecore_fire_gas";
    public const string GeneralChannel = "safecore_alerts";

    public static (string Channel, string Sound) ForRiskType(string riskType) => riskType switch
    {
        "Earthquake" => (SeismicChannel, "alarma_sismo"),
        "Fire" or "GasOrSmoke" => (FireGasChannel, "alarma_fuego_gas"),
        _ => (GeneralChannel, "default")
    };
}

public sealed class NoOpPushSender : IPushSender
{
    public bool IsEnabled => false;
    public Task<PushSendResult> SendAsync(string token, PushMessage message, CancellationToken ct) => Task.FromResult(PushSendResult.Failed);
}

/// <summary>Cliente mínimo de la API HTTP v1 de FCM con cuenta de servicio (OAuth 2.0 JWT bearer).</summary>
public sealed class FcmPushSender(IHttpClientFactory httpClients, IOptions<FcmOptions> options, ILogger<FcmPushSender> logger) : IPushSender
{
    private static readonly SemaphoreSlim TokenLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, (string Token, DateTime ExpiresAt)> AccessTokens = new();

    public bool IsEnabled => options.Value.IsConfigured;

    public async Task<PushSendResult> SendAsync(string token, PushMessage message, CancellationToken ct)
    {
        if (!IsEnabled) return PushSendResult.Failed;
        var accessToken = await GetAccessTokenAsync(ct);
        var client = httpClients.CreateClient("fcm");
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://fcm.googleapis.com/v1/projects/{Uri.EscapeDataString(options.Value.ProjectId)}/messages:send");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = JsonContent.Create(new
        {
            message = new
            {
                token,
                notification = new { title = message.Title, body = message.Body },
                data = message.Data,
                android = new
                {
                    priority = "high",
                    notification = new { channel_id = message.AndroidChannelId, sound = message.AndroidSound }
                }
            }
        });
        using var response = await client.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return PushSendResult.Sent;
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.NotFound || detail.Contains("UNREGISTERED", StringComparison.Ordinal)
            || (response.StatusCode == HttpStatusCode.BadRequest && detail.Contains("registration token", StringComparison.OrdinalIgnoreCase)))
            return PushSendResult.InvalidToken;
        if (response.StatusCode == HttpStatusCode.Unauthorized) AccessTokens.Clear();
        logger.LogWarning("FCM rejected a message with HTTP {Status}", (int)response.StatusCode);
        return PushSendResult.Failed;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        if (AccessTokens.TryGetValue("fcm", out var cached) && cached.ExpiresAt > DateTime.UtcNow.AddMinutes(1))
            return cached.Token;
        await TokenLock.WaitAsync(ct);
        try
        {
            if (AccessTokens.TryGetValue("fcm", out cached) && cached.ExpiresAt > DateTime.UtcNow.AddMinutes(1))
                return cached.Token;
            using var account = JsonDocument.Parse(options.Value.ServiceAccountJson);
            var clientEmail = account.RootElement.GetProperty("client_email").GetString() ?? throw new InvalidOperationException("client_email is missing.");
            var privateKey = account.RootElement.GetProperty("private_key").GetString() ?? throw new InvalidOperationException("private_key is missing.");
            var tokenUri = account.RootElement.TryGetProperty("token_uri", out var uri) ? uri.GetString() ?? "https://oauth2.googleapis.com/token" : "https://oauth2.googleapis.com/token";

            using var rsa = RSA.Create();
            rsa.ImportFromPem(privateKey);
            // Sin caché de proveedores: la instancia RSA se libera al terminar este bloque.
            var signingKey = new RsaSecurityKey(rsa) { CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false } };
            var now = DateTime.UtcNow;
            var assertion = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                issuer: clientEmail,
                audience: tokenUri,
                claims: [new Claim("scope", "https://www.googleapis.com/auth/firebase.messaging")],
                notBefore: now,
                expires: now.AddMinutes(55),
                signingCredentials: new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)));

            var client = httpClients.CreateClient("fcm");
            using var response = await client.PostAsync(tokenUri, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion
            }), ct);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var accessToken = body.RootElement.GetProperty("access_token").GetString() ?? throw new InvalidOperationException("access_token is missing.");
            var expiresIn = body.RootElement.TryGetProperty("expires_in", out var expires) ? expires.GetInt32() : 3600;
            AccessTokens["fcm"] = (accessToken, now.AddSeconds(expiresIn));
            return accessToken;
        }
        finally
        {
            TokenLock.Release();
        }
    }
}
