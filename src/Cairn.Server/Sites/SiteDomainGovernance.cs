using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.Sites;

internal sealed record SiteGovernanceError(int StatusCode, string ErrorCode, string Message, string? Field = null);

internal static class SiteDomainGovernance
{
    public static async Task UpsertReservationAsync(
        CairnDbContext db,
        string? subdomain,
        Guid? siteId,
        Guid actorUserId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subdomain)) return;
        var normalized = subdomain.Trim().ToLowerInvariant();
        var cooldownUntil = now.Add(SiteSubdomainValidator.CooldownDuration);
        var existing = await db.SiteSubdomainReservations
            .SingleOrDefaultAsync(item => item.Subdomain == normalized, cancellationToken);
        if (existing is null)
        {
            db.SiteSubdomainReservations.Add(new SiteSubdomainReservation
            {
                Subdomain = normalized,
                SiteId = siteId,
                ReleasedByUserId = actorUserId,
                ReleasedAt = now,
                CooldownUntil = cooldownUntil
            });
        }
        else
        {
            existing.SiteId = siteId;
            existing.ReleasedByUserId = actorUserId;
            existing.ReleasedAt = now;
            existing.CooldownUntil = cooldownUntil;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public static async Task<(SiteGovernanceError? Error, string? CustomSubdomain)> SetCustomSubdomainAsync(
        CairnDbContext db,
        Site site,
        long expectedVersion,
        string? rawSubdomain,
        Guid actorUserId,
        SiteHostPolicy hosts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawSubdomain))
        {
            await using var clearTx = await db.Database.BeginTransactionAsync(cancellationToken);
            var changed = await db.Sites
                .Where(item => item.Id == site.Id && item.MetadataVersion == expectedVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.CustomSubdomain, (string?)null)
                    .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1),
                    cancellationToken);
            if (changed != 1)
                return (new SiteGovernanceError(412, "revision_conflict", "Site metadata changed concurrently."), null);

            await UpsertReservationAsync(db, site.CustomSubdomain, site.Id, actorUserId, now, cancellationToken);
            await clearTx.CommitAsync(cancellationToken);
            return (null, null);
        }


        if (!hosts.WildcardEnabled || hosts.BaseUrl is null)
            return (new SiteGovernanceError(409, "subdomain_host_unconfigured", "Configure a wildcard site origin to assign a subdomain."), null);

        if (!site.IsPublic || site.PublicLinksOnly)
            return (new SiteGovernanceError(409, "public_access_required", "Direct public access must be enabled before binding a custom subdomain."), null);

        if (!SiteSubdomainValidator.NormalizeAndValidate(rawSubdomain, out var normalized, out var validationError))
            return (new SiteGovernanceError(422, validationError!, "Invalid or reserved subdomain."), null);

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var taken = await db.Sites.AsNoTracking()
            .AnyAsync(item => item.CustomSubdomain == normalized && item.Id != site.Id, cancellationToken);
        if (taken)
            return (new SiteGovernanceError(409, "subdomain_taken", "This custom subdomain is already in use."), null);

        var reservation = await db.SiteSubdomainReservations.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Subdomain == normalized, cancellationToken);
        if (reservation is not null && reservation.CooldownUntil > now
            && reservation.SiteId != site.Id)
        {
            return (new SiteGovernanceError(409, "subdomain_in_cooldown", "This subdomain was recently released and is in cooldown."), null);
        }

        try
        {
            var changed = await db.Sites
                .Where(item => item.Id == site.Id && item.MetadataVersion == expectedVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.CustomSubdomain, normalized)
                    .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1),
                    cancellationToken);
            if (changed != 1)
                return (new SiteGovernanceError(412, "revision_conflict", "Site metadata changed concurrently."), null);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: "23505" })
        {
            return (new SiteGovernanceError(409, "subdomain_taken", "This custom subdomain is already in use."), null);
        }
        catch (PostgresException exception) when (exception.SqlState == "23505")
        {
            return (new SiteGovernanceError(409, "subdomain_taken", "This custom subdomain is already in use."), null);
        }

        await db.SiteSubdomainReservations
            .Where(item => item.Subdomain == normalized)
            .ExecuteDeleteAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(site.CustomSubdomain)
            && !string.Equals(site.CustomSubdomain, normalized, StringComparison.Ordinal))
        {
            await UpsertReservationAsync(db, site.CustomSubdomain, site.Id, actorUserId, now, cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return (null, normalized);
    }

    public static async Task<(SiteGovernanceError? Error, SiteCspPolicy Policy)> SetCspPolicyAsync(
        CairnDbContext db,
        Site site,
        long expectedVersion,
        SiteCspPolicy input,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {

        var forbidden = SiteHostPolicy.GetForbiddenExternalCspHosts(configuration);
        if (!SiteCspPolicy.TryValidateAndNormalize(input, forbidden, out var normalized, out var errorCode, out var field))
            return (new SiteGovernanceError(422, errorCode!, "Invalid CSP origin configuration.", field), SiteCspPolicy.Default);

        var serialized = SiteCspPolicy.Serialize(normalized);
        var changed = await db.Sites
            .Where(item => item.Id == site.Id && item.MetadataVersion == expectedVersion)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.CspPolicyJson, serialized)
                .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1),
                cancellationToken);
        if (changed != 1)
            return (new SiteGovernanceError(412, "revision_conflict", "Site metadata changed concurrently."), SiteCspPolicy.Default);

        return (null, normalized);
    }
}
