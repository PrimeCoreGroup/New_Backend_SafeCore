using Microsoft.EntityFrameworkCore;
using SafeCore.IdentityAccess.Domain;
using SafeCore.Shared.Data;

namespace SafeCore.RiskDetection.Application;

/// <summary>
/// Resuelve los destinatarios de una alerta a partir de las asignaciones
/// vigentes (UserAssignments) del inmueble y la zona donde está el dispositivo.
///
/// Reglas (mismas que LocationAccessService usa para la visibilidad):
/// - Residente: asignado a la zona exacta del dispositivo.
/// - Operador: asignado al inmueble completo (ZoneId nulo) o a esa zona.
/// - Respondedor: asignado al inmueble (cualquier zona), si NotifyResponders está activo.
/// - Administrador: solo si tiene una asignación en ese inmueble; sin asignación ve la
///   alerta en el panel web, pero no recibe avisos de todos los inmuebles.
/// - Si el dispositivo no tiene zona (o el riesgo es manual sin dispositivo), se avisa a los
///   administradores y respondedores activos para que la alerta no quede sin destinatario.
/// Solo se consideran cuentas activas.
/// </summary>
public sealed class AlertRecipientResolver(SafeCoreDbContext db)
{
    public sealed record AlertLocation(Guid? ZoneId, string? ZoneName, Guid? PropertyId, string? PropertyName);

    public async Task<AlertLocation> LocateAsync(Guid? deviceId, Guid? zoneSnapshot, CancellationToken ct = default)
    {
        var zoneId = zoneSnapshot;
        if (zoneId is null && deviceId is { } id)
            zoneId = await db.Devices.Where(device => device.Id == id).Select(device => device.ZoneId).SingleOrDefaultAsync(ct);
        if (zoneId is null) return new AlertLocation(null, null, null, null);
        var zone = await db.Zones.AsNoTracking().SingleOrDefaultAsync(item => item.Id == zoneId, ct);
        if (zone is null) return new AlertLocation(zoneId, null, null, null);
        var property = await db.Properties.AsNoTracking().SingleOrDefaultAsync(item => item.Id == zone.PropertyId, ct);
        return new AlertLocation(zone.Id, zone.Name, zone.PropertyId, property?.Name);
    }

    public async Task<IReadOnlyCollection<Guid>> ResolveAsync(AlertLocation location, bool includeResponders, bool includeResidents, CancellationToken ct = default)
    {
        if (location.ZoneId is null || location.PropertyId is null)
        {
            // Sin inmueble asociado (dispositivo sin zona o riesgo manual): administradores y,
            // como hacía la versión anterior, respondedores si NotifyResponders está activo.
            var fallback = new HashSet<Guid>(await UsersInRoleAsync("Administrator", ct));
            if (includeResponders) fallback.UnionWith(await UsersInRoleAsync("Responder", ct));
            return fallback;
        }

        var zoneId = location.ZoneId.Value;
        var propertyId = location.PropertyId.Value;
        var assignments = await db.UserAssignments.AsNoTracking()
            .Where(item => item.PropertyId == propertyId)
            .Select(item => new { item.UserId, item.ZoneId })
            .ToListAsync(ct);
        if (assignments.Count == 0) return [];

        var userIds = assignments.Select(item => item.UserId).Distinct().ToList();
        var activeIds = await db.Users.AsNoTracking()
            .Where(user => userIds.Contains(user.Id) && user.Status == UserStatuses.Active)
            .Select(user => user.Id)
            .ToListAsync(ct);
        var roles = await (from userRole in db.UserRoles
                           join role in db.Roles on userRole.RoleId equals role.Id
                           where activeIds.Contains(userRole.UserId)
                           select new { userRole.UserId, role.Name })
            .ToListAsync(ct);

        var recipients = new HashSet<Guid>();
        foreach (var userId in activeIds)
        {
            var userRoles = roles.Where(item => item.UserId == userId).Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
            var userAssignments = assignments.Where(item => item.UserId == userId).ToList();
            var exactZone = userAssignments.Any(item => item.ZoneId == zoneId);
            var wholeProperty = userAssignments.Any(item => item.ZoneId == null);
            if ((includeResidents && userRoles.Contains("Resident") && exactZone)
                || (userRoles.Contains("Operator") && (exactZone || wholeProperty))
                || (includeResponders && userRoles.Contains("Responder"))
                || userRoles.Contains("Administrator"))
                recipients.Add(userId);
        }
        return recipients;
    }

    private async Task<IReadOnlyCollection<Guid>> UsersInRoleAsync(string roleName, CancellationToken ct) =>
        await (from userRole in db.UserRoles
               join role in db.Roles on userRole.RoleId equals role.Id
               join user in db.Users on userRole.UserId equals user.Id
               where role.Name == roleName && user.Status == UserStatuses.Active
               select user.Id)
            .Distinct()
            .ToListAsync(ct);
}
