using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SafeCore.Shared.Serialization;

/// <summary>
/// El backend guarda todas las fechas en UTC, pero MySQL las devuelve con
/// <see cref="DateTimeKind.Unspecified"/> y System.Text.Json las serializaba sin
/// zona ("2026-12-02T17:00:00"). Los navegadores y Flutter interpretan ese texto
/// como hora local y mostraban las alertas desplazadas cinco horas en Lima.
/// Este convertidor escribe siempre ISO 8601 con sufijo Z y, al leer, convierte a UTC.
/// </summary>
public sealed class UtcDateTimeJsonConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString();
        if (string.IsNullOrWhiteSpace(text))
            throw new JsonException("A date-time value is required.");
        var parsed = DateTime.Parse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Local => value.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value
        };
        writer.WriteStringValue(utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
    }
}
