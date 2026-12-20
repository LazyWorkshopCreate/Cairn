using Cairn.Server.Audit;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

public sealed record AuthSessionPolicy(TimeSpan SessionLifetime, TimeSpan RefreshTokenLifetime,
    int SessionLifetimeHours, int RefreshTokenLifetimeDays, DateTimeOffset? UpdatedAt);

public sealed class AuthSessionPolicyService(CairnDbContext db, TimeProvider clock)
{
    public async Task<AuthSessionPolicy> GetAsync(CancellationToken cancellationToken)
    {
        var setting = await db.AuthPolicySettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);
        var sessionHours = setting is { SessionLifetimeHours: >= AuthPolicySetting.MinSessionLifetimeHours and <= AuthPolicySetting.MaxSessionLifetimeHours }
            ? setting.SessionLifetimeHours : AuthPolicySetting.DefaultSessionLifetimeHours;
        var refreshDays = setting is { RefreshTokenLifetimeDays: >= AuthPolicySetting.MinRefreshTokenLifetimeDays and <= AuthPolicySetting.MaxRefreshTokenLifetimeDays }
            ? setting.RefreshTokenLifetimeDays : AuthPolicySetting.DefaultRefreshTokenLifetimeDays;
        return new AuthSessionPolicy(
            TimeSpan.FromHours(sessionHours),
            TimeSpan.FromDays(refreshDays),
            sessionHours,
            refreshDays,
            setting?.UpdatedAt);
    }

    public async Task<AuthSessionPolicy?> UpdateAsync(
        Guid actorUserId,
        int sessionLifetimeHours,
        int refreshTokenLifetimeDays,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (sessionLifetimeHours is < AuthPolicySetting.MinSessionLifetimeHours or > AuthPolicySetting.MaxSessionLifetimeHours
            || refreshTokenLifetimeDays is < AuthPolicySetting.MinRefreshTokenLifetimeDays or > AuthPolicySetting.MaxRefreshTokenLifetimeDays)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var setting = await db.AuthPolicySettings.SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);
        if (setting is null)
        {
            setting = new AuthPolicySetting
            {
                Id = 1,
                SessionLifetimeHours = sessionLifetimeHours,
                RefreshTokenLifetimeDays = refreshTokenLifetimeDays,
                UpdatedAt = now
            };
            db.AuthPolicySettings.Add(setting);
        }
        else
        {
            setting.SessionLifetimeHours = sessionLifetimeHours;
            setting.RefreshTokenLifetimeDays = refreshTokenLifetimeDays;
            setting.UpdatedAt = now;
        }

        db.AuditEvents.Add(new AuditEvent
        {
            ActorUserId = actorUserId,
            AuthMethod = "cookie",
            Method = "PUT",
            Path = "/v1/admin/system-settings/session-policy",
            StatusCode = 200,
            TraceId = traceId,
            OccurredAt = now
        });
        await db.SaveChangesAsync(cancellationToken);

        return new AuthSessionPolicy(
            TimeSpan.FromHours(sessionLifetimeHours),
            TimeSpan.FromDays(refreshTokenLifetimeDays),
            sessionLifetimeHours,
            refreshTokenLifetimeDays,
            now);
    }
}
